using Mkt.Sync.Core.AppsFlyer;
using Mkt.Sync.Core.Integrity;
using Mkt.Sync.Persistence.Ecommerce;
using Mkt.Sync.Persistence.Integrity;
using MySqlConnector;

namespace Mkt.Sync.Persistence.AppsFlyer;

public sealed class AppsFlyerDayStore
{
    private readonly SyncDatabase _database;
    private readonly DayEvidenceStore _evidence;
    private readonly SyncLedgerStore _ledger;

    public AppsFlyerDayStore(SyncDatabase database)
    {
        _database = database;
        _evidence = new DayEvidenceStore(database);
        _ledger = new SyncLedgerStore(database);
    }

    /// <summary>
    /// Troca as métricas dos apps ligados naquele dia. Dia validado sem linha também apaga.
    /// Outro dia e app de fora da lista ficam.
    /// </summary>
    public async Task ReplaceMetricsAsync(
        string accountId,
        string day,
        IReadOnlyList<string> appIds,
        IReadOnlyList<AppsFlyerDailyMetric> metrics,
        DayEvidence evidence,
        CancellationToken cancellationToken)
    {
        RequireMatch(evidence, accountId, day);
        if (appIds.Count == 0)
            return;

        await Sql.RetryAsync(async () =>
        {
            await using var connection = await _database.OpenWriteAsync(cancellationToken);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            var args = new List<object?> { accountId, day };
            args.AddRange(appIds);
            await Sql.ExecAsync(
                connection,
                transaction,
                "DELETE FROM appsflyer_daily_metrics WHERE account_id = @p0 AND date = @p1 AND app_id IN (" + Sql.InClause(2, appIds.Count) + ")",
                args,
                cancellationToken);
            if (metrics.Count > 0)
                await InsertMetricsAsync(connection, transaction, accountId, metrics, cancellationToken);
            await _evidence.UpsertInTransactionAsync(connection, transaction, evidence, cancellationToken);
            await _ledger.ProjectInTransactionAsync(connection, transaction, evidence, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }, cancellationToken);
    }

    /// <summary>A evidência tem de ser a deste dia; trocá-la gravaria um dia sob o estado de outro.</summary>
    private static void RequireMatch(DayEvidence evidence, string accountId, string day)
    {
        if (evidence.AccountId != accountId
            || evidence.Platform != AppsFlyerRules.Platform
            || evidence.Ymd != day
            || evidence.Granularity != DayStates.Daily)
        {
            throw new ArgumentException("A evidência não é deste dia.", nameof(evidence));
        }
    }

    public async Task<IReadOnlyDictionary<string, DateTime>> ReadPullsAsync(
        string accountId,
        string appId,
        string day,
        CancellationToken cancellationToken)
    {
        var rows = await _database.ReadAsync(async (connection, token) =>
        {
            return await Sql.QueryAsync(
                connection,
                """
                SELECT report, pulled_at
                FROM appsflyer_raw_pulls
                WHERE account_id = @p0 AND app_id = @p1 AND date = @p2
                """,
                [accountId, appId, day],
                reader => new PullRow(reader.GetString(0), DateTime.SpecifyKind(reader.GetDateTime(1), DateTimeKind.Utc)),
                token);
        }, cancellationToken);

        var pulls = new Dictionary<string, DateTime>(StringComparer.Ordinal);
        foreach (var row in rows)
            pulls[row.Report] = row.PulledAt;
        return pulls;
    }

    /// <summary>
    /// Com <see cref="AppsFlyerRawResult.Replace"/>, apaga e reinsere as compras do app no dia
    /// e carimba os três relatórios. Sem a troca, só casa pedido que ainda está solto.
    /// </summary>
    public async Task ApplyRawAsync(string accountId, AppsFlyerRawResult result, CancellationToken cancellationToken)
    {
        await Sql.RetryAsync(async () =>
        {
            await using var connection = await _database.OpenWriteAsync(cancellationToken);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            if (result.Replace)
            {
                await Sql.ExecAsync(
                    connection,
                    transaction,
                    "DELETE FROM appsflyer_purchases WHERE account_id = @p0 AND app_id = @p1 AND event_date = @p2",
                    [accountId, result.AppId, result.Day],
                    cancellationToken);
                if (result.Purchases.Count > 0)
                    await InsertPurchasesAsync(connection, transaction, accountId, result.Purchases, cancellationToken);
                if (result.Stamps.Count > 0)
                    await StampAsync(connection, transaction, accountId, result.Stamps, cancellationToken);
            }

            await MatchAsync(connection, transaction, accountId, result.AppId, result.Day, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }, cancellationToken);
    }

    private static async Task InsertMetricsAsync(
        MySqlConnection connection,
        MySqlTransaction transaction,
        string accountId,
        IReadOnlyList<AppsFlyerDailyMetric> rows,
        CancellationToken cancellationToken)
    {
        const int width = 15;
        for (var offset = 0; offset < rows.Count; offset += AppsFlyerRules.InsertChunk)
        {
            var count = Math.Min(AppsFlyerRules.InsertChunk, rows.Count - offset);
            var args = new List<object?>(count * width);
            var groups = new string[count];
            for (var index = 0; index < count; index++)
            {
                var row = rows[offset + index];
                var start = args.Count;
                args.Add(Guid.NewGuid().ToString("N"));
                args.Add(accountId);
                args.Add(Cut(row.AppId, 128));
                args.Add(row.Date);
                args.Add(Cut(row.MediaSource, 128));
                args.Add(Cut(row.CampaignId, 128));
                args.Add(Cut(row.CampaignName, 512));
                args.Add(row.Impressions);
                args.Add(row.Clicks);
                args.Add(row.Installs);
                args.Add(row.Sessions);
                args.Add(row.Purchases);
                args.Add(Sql.Money(row.Cost));
                args.Add(Sql.Money(row.Revenue));
                args.Add(Cut(row.Currency, 3));
                groups[index] = "(" + Sql.InClause(start, width) + ")";
            }

            await Sql.ExecAsync(
                connection,
                transaction,
                """
                INSERT INTO appsflyer_daily_metrics
                  (id, account_id, app_id, date, media_source, campaign_id, campaign_name,
                   impressions, clicks, installs, sessions, purchases, cost, revenue, currency)
                VALUES
                """
                + string.Join(", ", groups),
                args,
                cancellationToken);
        }
    }

    private static async Task InsertPurchasesAsync(
        MySqlConnection connection,
        MySqlTransaction transaction,
        string accountId,
        IReadOnlyList<AppsFlyerPurchase> rows,
        CancellationToken cancellationToken)
    {
        const int width = 16;
        for (var offset = 0; offset < rows.Count; offset += AppsFlyerRules.InsertChunk)
        {
            var count = Math.Min(AppsFlyerRules.InsertChunk, rows.Count - offset);
            var args = new List<object?>(count * width);
            var groups = new string[count];
            for (var index = 0; index < count; index++)
            {
                var row = rows[offset + index];
                var start = args.Count;
                args.Add(Guid.NewGuid().ToString("N"));
                args.Add(accountId);
                args.Add(Cut(row.AppId, 128));
                args.Add(Cut(row.EventKey, 64));
                args.Add(Sql.ForDb(row.EventTimeUtc));
                args.Add(row.EventDate);
                args.Add(Cut(row.OrderId, 191));
                args.Add(Sql.Money(row.Revenue));
                args.Add(Cut(row.Currency, 3));
                args.Add(Cut(row.MediaSource, 191));
                args.Add(Cut(row.CampaignName, 512));
                args.Add(Cut(row.CampaignId, 191));
                args.Add(Cut(row.AdsetName, 191));
                args.Add(Cut(row.AdName, 191));
                args.Add(row.IsRetargeting);
                args.Add(Cut(row.CustomerUserId, 191));
                groups[index] = "(" + Sql.InClause(start, width) + ")";
            }

            await Sql.ExecAsync(
                connection,
                transaction,
                """
                INSERT INTO appsflyer_purchases
                  (id, account_id, app_id, event_key, event_time, event_date, order_id, event_revenue,
                   currency, media_source, campaign_name, campaign_id, adset_name, ad_name,
                   is_retargeting, customer_user_id)
                VALUES
                """
                + string.Join(", ", groups),
                args,
                cancellationToken);
        }
    }

    private static async Task StampAsync(
        MySqlConnection connection,
        MySqlTransaction transaction,
        string accountId,
        IReadOnlyList<AppsFlyerRawPullStamp> stamps,
        CancellationToken cancellationToken)
    {
        const int width = 5;
        var args = new List<object?>(stamps.Count * width);
        var groups = new string[stamps.Count];
        for (var index = 0; index < stamps.Count; index++)
        {
            var stamp = stamps[index];
            var start = args.Count;
            args.Add(Guid.NewGuid().ToString("N"));
            args.Add(accountId);
            args.Add(Cut(stamp.AppId, 128));
            args.Add(Cut(stamp.Report, 64));
            args.Add(stamp.Day);
            groups[index] = "(" + Sql.InClause(start, width) + ", UTC_TIMESTAMP(3))";
        }

        await Sql.ExecAsync(
            connection,
            transaction,
            """
            INSERT INTO appsflyer_raw_pulls
              (id, account_id, app_id, report, date, pulled_at)
            VALUES
            """
            + string.Join(", ", groups)
            + """
             AS new
            ON DUPLICATE KEY UPDATE pulled_at = UTC_TIMESTAMP(3)
            """,
            args,
            cancellationToken);
    }

    private static async Task MatchAsync(
        MySqlConnection connection,
        MySqlTransaction transaction,
        string accountId,
        string appId,
        string day,
        CancellationToken cancellationToken)
    {
        var pending = await Sql.QueryAsync(
            connection,
            transaction,
            """
            SELECT id, order_id
            FROM appsflyer_purchases
            WHERE account_id = @p0 AND app_id = @p1 AND event_date = @p2
              AND ecommerce_order_id IS NULL AND order_id IS NOT NULL AND order_id <> ''
            """,
            [accountId, appId, day],
            reader => new PendingPurchase(reader.GetString(0), reader.GetString(1)),
            cancellationToken);
        if (pending.Count == 0)
            return;

        var orderIds = pending.Select(row => row.OrderId).Distinct(StringComparer.Ordinal).ToArray();
        var args = new List<object?> { accountId };
        args.AddRange(orderIds);
        var clause = Sql.InClause(1, orderIds.Length);
        var orders = await Sql.QueryAsync(
            connection,
            transaction,
            "SELECT id, external_order_id, order_number FROM ecommerce_orders WHERE account_id = @p0 AND (external_order_id IN ("
            + clause
            + ") OR order_number IN ("
            + clause
            + "))",
            args,
            reader => new StoreOrder(
                reader.GetString(0),
                reader.IsDBNull(1) ? "" : reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2)),
            cancellationToken);

        var byExternal = orders
            .Where(order => order.ExternalOrderId.Length > 0)
            .GroupBy(order => order.ExternalOrderId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Select(order => order.Id).ToArray(), StringComparer.Ordinal);
        var byNumber = orders
            .Where(order => !string.IsNullOrEmpty(order.OrderNumber))
            .GroupBy(order => order.OrderNumber!, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Select(order => order.Id).ToArray(), StringComparer.Ordinal);

        foreach (var purchase in pending)
        {
            string? ecommerceOrderId = null;
            if (byExternal.TryGetValue(purchase.OrderId, out var external))
            {
                if (external.Length == 1)
                    ecommerceOrderId = external[0];
            }
            else if (byNumber.TryGetValue(purchase.OrderId, out var numbers) && numbers.Length == 1)
            {
                ecommerceOrderId = numbers[0];
            }

            if (ecommerceOrderId is null)
                continue;

            await Sql.ExecAsync(
                connection,
                transaction,
                "UPDATE appsflyer_purchases SET ecommerce_order_id = @p0 WHERE id = @p1",
                [ecommerceOrderId, purchase.Id],
                cancellationToken);
        }
    }

    private static string? Cut(string? value, int max)
        => Sql.Cut(value, max);

    private sealed record PullRow(string Report, DateTime PulledAt);

    private sealed record PendingPurchase(string Id, string OrderId);

    private sealed record StoreOrder(string Id, string ExternalOrderId, string? OrderNumber);
}
