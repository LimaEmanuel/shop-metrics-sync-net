using System.Globalization;
using System.Text.Json.Nodes;
using Mkt.Sync.Core.GoogleAds;
using Mkt.Sync.Core.Integrity;
using Mkt.Sync.Persistence.Ecommerce;
using Mkt.Sync.Persistence.Integrity;
using MySqlConnector;

namespace Mkt.Sync.Persistence.GoogleAds;

public sealed class GoogleAdsDayStore
{
    private readonly SyncDatabase _database;
    private readonly DayEvidenceStore _evidence;
    private readonly SyncLedgerStore _ledger;

    public GoogleAdsDayStore(SyncDatabase database)
    {
        _database = database;
        _evidence = new DayEvidenceStore(database);
        _ledger = new SyncLedgerStore(database);
    }

    /// <summary>A evidência tem de ser a deste dia; trocá-la gravaria um dia sob o estado de outro.</summary>
    private static void RequireMatch(DayEvidence evidence, string accountId, string day, string granularity)
    {
        if (evidence.AccountId != accountId
            || evidence.Platform != GoogleAdsRules.Platform
            || evidence.Ymd != day
            || evidence.Granularity != granularity)
        {
            throw new ArgumentException("A evidência não é deste dia.", nameof(evidence));
        }
    }

    /// <summary>
    /// Troca a granularidade do dia inteira. Os dois deletes são incondicionais:
    /// quando eram condicionais, um dia cuja consulta de conversões voltava vazia
    /// guardava as conversões da coleta anterior ao lado das métricas da nova, e
    /// commitava como sucesso. Dia validado sem linha também apaga, para um gasto
    /// que zerou não permanecer.
    /// </summary>
    public async Task ReplaceAsync(
        string accountId,
        string day,
        string granularity,
        IReadOnlyList<GoogleAdsMetric> metrics,
        IReadOnlyList<GoogleAdsConversion> conversions,
        bool replaceWhenEmpty,
        DayEvidence evidence,
        CancellationToken cancellationToken)
    {
        RequireMatch(evidence, accountId, day, granularity);
        if (!replaceWhenEmpty && metrics.Count == 0 && conversions.Count == 0)
            return;

        await Sql.RetryAsync(async () =>
        {
            await using var connection = await _database.OpenWriteAsync(cancellationToken);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            await Sql.ExecAsync(
                connection,
                transaction,
                "DELETE FROM ad_metrics WHERE account_id = @p0 AND platform = @p1 AND date = @p2 AND granularity = @p3",
                [accountId, GoogleAdsRules.Platform, day, granularity],
                cancellationToken);
            await Sql.ExecAsync(
                connection,
                transaction,
                "DELETE FROM ad_conversion_metrics WHERE account_id = @p0 AND platform = @p1 AND date = @p2 AND granularity = @p3",
                [accountId, GoogleAdsRules.Platform, day, granularity],
                cancellationToken);
            if (metrics.Count > 0)
                await InsertMetricsAsync(connection, transaction, accountId, metrics, evidence.WrittenAt, cancellationToken);
            if (conversions.Count > 0)
                await InsertConversionsAsync(connection, transaction, accountId, conversions, evidence.WrittenAt, cancellationToken);
            await _evidence.UpsertInTransactionAsync(connection, transaction, evidence, cancellationToken);
            await _ledger.ProjectInTransactionAsync(connection, transaction, evidence, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }, cancellationToken);
    }

    public async Task UpsertEntitiesAsync(
        string accountId,
        IReadOnlyList<GoogleAdsEntity> entities,
        CancellationToken cancellationToken)
    {
        if (entities.Count == 0)
            return;

        var unique = new Dictionary<string, GoogleAdsEntity>(StringComparer.Ordinal);
        foreach (var entity in entities)
        {
            if (string.IsNullOrWhiteSpace(entity.PlatformEntityId))
                continue;
            unique.TryAdd(entity.EntityType + ":" + entity.PlatformEntityId, entity);
        }

        var rows = unique.Values.ToArray();
        if (rows.Length == 0)
            return;

        await Sql.RetryAsync(async () =>
        {
            await using var connection = await _database.OpenWriteAsync(cancellationToken);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            for (var offset = 0; offset < rows.Length; offset += GoogleAdsRules.InsertChunk)
            {
                var count = Math.Min(GoogleAdsRules.InsertChunk, rows.Length - offset);
                var args = new List<object?>(count * 10);
                var groups = new string[count];
                for (var index = 0; index < count; index++)
                {
                    var entity = rows[offset + index];
                    var start = args.Count;
                    args.Add(Guid.NewGuid().ToString("N"));
                    args.Add(accountId);
                    args.Add(GoogleAdsRules.Platform);
                    args.Add(Cut(entity.EntityType, 20));
                    args.Add(Cut(entity.PlatformEntityId, 100));
                    args.Add(Cut(entity.ParentPlatformId, 100));
                    args.Add(Cut(entity.Name, 191));
                    args.Add(Cut(entity.Status, 20));
                    args.Add(Cut(entity.Objective, 191));
                    args.Add(entity.PlatformDataJson);
                    groups[index] = "(" + Sql.InClause(start, 9) + ", CAST(" + At(start + 9) + " AS JSON), UTC_TIMESTAMP(3), UTC_TIMESTAMP(3))";
                }

                await Sql.ExecAsync(
                    connection,
                    transaction,
                    """
                    INSERT INTO ad_entities
                      (id, account_id, platform, entity_type, platform_entity_id, parent_platform_id,
                       name, status, objective, platform_data, created_at, updated_at)
                    VALUES
                    """
                    + string.Join(", ", groups)
                    + """
                     AS new
                    ON DUPLICATE KEY UPDATE
                      name = new.name,
                      status = new.status,
                      objective = new.objective,
                      parent_platform_id = new.parent_platform_id,
                      platform_data = COALESCE(new.platform_data, ad_entities.platform_data),
                      updated_at = UTC_TIMESTAMP(3)
                    """,
                    args,
                    cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
        }, cancellationToken);
    }

    public async Task MergeCreativesAsync(
        string accountId,
        IReadOnlyList<GoogleAdsCreative> creatives,
        CancellationToken cancellationToken)
    {
        var pending = creatives.Where(creative => creative.AdCopy is not null || creative.CreativeUrl is not null).ToArray();
        if (pending.Length == 0)
            return;

        await Sql.RetryAsync(async () =>
        {
            await using var connection = await _database.OpenWriteAsync(cancellationToken);
            for (var offset = 0; offset < pending.Length; offset += 150)
            {
                var chunk = pending.Skip(offset).Take(150).ToArray();
                var args = new List<object?> { accountId, GoogleAdsRules.Platform, "ad" };
                args.AddRange(chunk.Select(creative => creative.AdId));
                var rows = await Sql.QueryAsync(
                    connection,
                    """
                    SELECT id, platform_entity_id, platform_data
                    FROM ad_entities
                    WHERE account_id = @p0 AND platform = @p1 AND entity_type = @p2
                      AND platform_entity_id IN (
                    """
                    + Sql.InClause(3, chunk.Length)
                    + ")",
                    args,
                    reader => new EntityData(
                        reader.GetString(0),
                        reader.GetString(1),
                        reader.IsDBNull(2) ? null : reader.GetString(2)),
                    cancellationToken);
                var byId = chunk.ToDictionary(creative => creative.AdId, StringComparer.Ordinal);
                foreach (var row in rows)
                {
                    if (!byId.TryGetValue(row.PlatformEntityId, out var creative))
                        continue;
                    var merged = Merge(row.PlatformData, creative);
                    if (merged is null)
                        continue;
                    await Sql.ExecAsync(
                        connection,
                        null,
                        "UPDATE ad_entities SET platform_data = CAST(@p0 AS JSON), updated_at = UTC_TIMESTAMP(3) WHERE id = @p1",
                        [merged, row.Id],
                        cancellationToken);
                }
            }
        }, cancellationToken);
    }

    public async Task RenameCampaignsAsync(string accountId, CancellationToken cancellationToken)
    {
        await Sql.RetryAsync(async () =>
        {
            await using var connection = await _database.OpenWriteAsync(cancellationToken);
            await Sql.ExecAsync(
                connection,
                null,
                """
                UPDATE ad_metrics m
                INNER JOIN ad_entities e
                  ON e.account_id = m.account_id
                 AND e.platform = m.platform
                 AND e.entity_type = 'campaign'
                 AND e.platform_entity_id = m.campaign_platform_id
                SET m.campaign_name = e.name
                WHERE m.account_id = @p0
                  AND m.platform = @p1
                  AND e.name <> ''
                  AND m.campaign_name <> e.name
                """,
                [accountId, GoogleAdsRules.Platform],
                cancellationToken);
        }, cancellationToken);
    }

    private static async Task InsertMetricsAsync(
        MySqlConnection connection,
        MySqlTransaction transaction,
        string accountId,
        IReadOnlyList<GoogleAdsMetric> rows,
        DateTime writtenAt,
        CancellationToken cancellationToken)
    {
        const int width = 41;
        for (var offset = 0; offset < rows.Count; offset += GoogleAdsRules.InsertChunk)
        {
            var count = Math.Min(GoogleAdsRules.InsertChunk, rows.Count - offset);
            var args = new List<object?>(count * width);
            var groups = new string[count];
            for (var index = 0; index < count; index++)
            {
                var row = rows[offset + index];
                var start = args.Count;
                args.Add(Guid.NewGuid().ToString("N"));
                args.Add(accountId);
                args.Add(GoogleAdsRules.Platform);
                args.Add(Cut(row.Granularity, 10));
                args.Add(Cut(row.EntityLevel, 20));
                args.Add(row.Date);
                args.Add(row.Hour);
                args.Add(Cut(row.CampaignPlatformId, 80));
                args.Add(Cut(row.CampaignName, 191));
                args.Add(Cut(row.AdGroupPlatformId, 80) ?? "");
                args.Add(Cut(row.AdGroupName, 191));
                args.Add(Cut(row.AdPlatformId, 80) ?? "");
                args.Add(Cut(row.AdName, 191));
                args.Add(row.Impressions);
                args.Add(0L);
                args.Add(0m);
                args.Add(row.Clicks);
                args.Add(0L);
                args.Add(Sql.Money(row.Spend));
                args.Add(Sql.Money(row.Conversions));
                args.Add(Sql.Money(row.ConversionValue));
                args.Add(row.Engagements);
                args.Add(0L);
                args.Add(0L);
                args.Add(0L);
                args.Add(0L);
                args.Add(row.VideoViews);
                args.Add(row.VideoP25);
                args.Add(row.VideoP50);
                args.Add(row.VideoP75);
                args.Add(row.VideoP100);
                args.Add(Sql.Money(row.Cpc));
                args.Add(Sql.Money(row.Cpm));
                args.Add(Scale6(row.Ctr));
                args.Add(null);
                args.Add(Sql.Money(row.Cpa));
                args.Add(Sql.Money(row.Roas));
                args.Add(GoogleAdsRules.Currency);
                args.Add(0L);
                args.Add(0L);
                // Mesmo instante do `written_at` da evidência.
                args.Add(Sql.ForDb(writtenAt));
                groups[index] = "(" + Sql.InClause(start, width) + ")";
            }

            await Sql.ExecAsync(
                connection,
                transaction,
                """
                INSERT INTO ad_metrics
                  (id, account_id, platform, granularity, entity_level, date, hour,
                   campaign_platform_id, campaign_name, adgroup_platform_id, adgroup_name,
                   ad_platform_id, ad_name, impressions, reach, frequency, clicks, link_clicks,
                   spend, conversions, conversion_value, engagements, shares, comments, likes, saves,
                   video_views, video_p25, video_p50, video_p75, video_p100,
                   cpc, cpm, ctr, cpl, cpa, roas, currency, video_3s, video_thruplay, created_at)
                VALUES
                """
                + string.Join(", ", groups),
                args,
                cancellationToken);
        }
    }

    private static async Task InsertConversionsAsync(
        MySqlConnection connection,
        MySqlTransaction transaction,
        string accountId,
        IReadOnlyList<GoogleAdsConversion> rows,
        DateTime writtenAt,
        CancellationToken cancellationToken)
    {
        const int width = 16;
        for (var offset = 0; offset < rows.Count; offset += GoogleAdsRules.InsertChunk)
        {
            var count = Math.Min(GoogleAdsRules.InsertChunk, rows.Count - offset);
            var args = new List<object?>(count * width);
            var groups = new string[count];
            for (var index = 0; index < count; index++)
            {
                var row = rows[offset + index];
                var start = args.Count;
                args.Add(Guid.NewGuid().ToString("N"));
                args.Add(accountId);
                args.Add(GoogleAdsRules.Platform);
                args.Add(Cut(row.Granularity, 10));
                args.Add(row.Date);
                args.Add(row.Hour);
                args.Add(Cut(row.CampaignPlatformId, 80));
                args.Add("");
                args.Add("");
                args.Add(Cut(row.ConversionAction, 100));
                args.Add(GoogleAdsRules.Platform);
                args.Add(Cut(row.ConversionCategory, 20));
                args.Add(Sql.Money(row.Conversions));
                args.Add(Sql.Money(row.ConversionValue));
                args.Add(Sql.Money(row.CostPerConversion));
                // Mesmo instante do `written_at` da evidência.
                args.Add(Sql.ForDb(writtenAt));
                groups[index] = "(" + Sql.InClause(start, width) + ")";
            }

            await Sql.ExecAsync(
                connection,
                transaction,
                """
                INSERT INTO ad_conversion_metrics
                  (id, account_id, platform, granularity, date, hour,
                   campaign_platform_id, adgroup_platform_id, ad_platform_id,
                   conversion_action, conversion_source, conversion_category,
                   conversions, conversion_value, cost_per_conversion, created_at)
                VALUES
                """
                + string.Join(", ", groups),
                args,
                cancellationToken);
        }
    }

    private static string? Merge(string? existing, GoogleAdsCreative creative)
    {
        JsonObject data;
        if (string.IsNullOrWhiteSpace(existing))
            data = new JsonObject();
        else
        {
            try
            {
                data = JsonNode.Parse(existing) as JsonObject ?? new JsonObject();
            }
            catch (System.Text.Json.JsonException)
            {
                return null;
            }
        }

        if (creative.AdCopy is not null)
            data["adCopy"] = creative.AdCopy;
        if (creative.CreativeUrl is not null)
            data["creativeUrl"] = creative.CreativeUrl;
        return data.ToJsonString();
    }

    private static string? Scale6(decimal? value)
        => value is null
            ? null
            : decimal.Round(value.Value, 6, MidpointRounding.AwayFromZero).ToString("0.000000", CultureInfo.InvariantCulture);

    private static string? Cut(string? value, int max)
        => Sql.Cut(value, max);

    private static string At(int index)
        => "@p" + index.ToString(CultureInfo.InvariantCulture);

    private sealed record EntityData(string Id, string PlatformEntityId, string? PlatformData);
}
