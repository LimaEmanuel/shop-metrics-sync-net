using System.Globalization;
using System.Text.Json;
using Mkt.Sync.Core.Meta;
using Mkt.Sync.Core.Threading;

namespace Mkt.Sync.Adapters.Meta;

/// <summary>
/// Uma fatia só sai daqui quando todas as contas, páginas, entidades e o gasto
/// fecharam. Contas do mesmo app não disparam blocos pesados juntas: a cota é
/// compartilhada. Dois blocos podem estar em busca; quem limita é o MetaPace.
/// </summary>
public sealed class MetaCollector
{
    private readonly MetaClient _client;
    private readonly IReadOnlyList<string> _adAccounts;

    public MetaCollector(MetaClient client, IReadOnlyList<string> adAccounts)
    {
        _client = client;
        _adAccounts = adAccounts.Select(MetaRules.ActId).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public Task<MetaSlice> CollectAsync(
        MetaGranularity granularity,
        IReadOnlyList<string> days,
        CancellationToken cancellationToken)
        => CollectRangeAsync(granularity, days, cancellationToken);

    public async Task<MetaRunResult> RunAsync(
        MetaGranularity granularity,
        IReadOnlyList<string> days,
        Func<MetaSlice, IReadOnlyList<string>, CancellationToken, Task> persist,
        Func<IReadOnlyList<string>, string, CancellationToken, Task> fail,
        CancellationToken cancellationToken)
    {
        if (_adAccounts.Count == 0)
            throw new MetaIncompleteException("Conta sem conta de anúncio Meta.");

        var blocks = MetaRules.Blocks(days, granularity);
        using var run = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var window = new SemaphoreSlim(MetaRules.BlockConcurrency, MetaRules.BlockConcurrency);
        var running = new List<Task>();
        var failed = 0;
        var stopped = 0;

        foreach (var block in blocks)
        {
            try
            {
                await window.WaitAsync(run.Token);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            if (run.Token.IsCancellationRequested || Volatile.Read(ref stopped) == 1)
            {
                window.Release();
                break;
            }

            var captured = block;
            running.Add(ProcessAsync(
                granularity,
                captured,
                persist,
                fail,
                window,
                run,
                () => Interlocked.Add(ref failed, 1),
                () => Interlocked.Exchange(ref stopped, 1),
                cancellationToken));
        }

        try
        {
            await Task.WhenAll(running);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }

        return new MetaRunResult(failed, stopped == 1);
    }

    public async Task<IReadOnlyList<MetaCreative>> CreativesAsync(
        IReadOnlyList<string> adIds,
        CancellationToken cancellationToken)
    {
        var chunks = MetaRules.Batches(adIds, MetaRules.CreativeBatch);
        if (chunks.Count == 0)
            return [];

        var parts = await TaskMap.All(chunks, MetaRules.EntityConcurrency, async (chunk, index) =>
        {
            MetaFieldException? field = null;
            foreach (var fields in MetaRules.CreativeFieldAttempts())
            {
                try
                {
                    var body = await _client.GetAsync(
                        MetaRules.BatchUrl(chunk, fields),
                        "creative " + index.ToString(CultureInfo.InvariantCulture),
                        heavy: false,
                        cancellationToken);
                    return ReadCreatives(chunk, body);
                }
                catch (MetaFieldException ex)
                {
                    field = ex;
                }
            }

            throw new MetaCreativeException(field?.Message ?? "Criativo indisponível.");
        }, cancellationToken);

        return parts.SelectMany(part => part).ToArray();
    }

    private async Task ProcessAsync(
        MetaGranularity granularity,
        IReadOnlyList<string> days,
        Func<MetaSlice, IReadOnlyList<string>, CancellationToken, Task> persist,
        Func<IReadOnlyList<string>, string, CancellationToken, Task> fail,
        SemaphoreSlim window,
        CancellationTokenSource run,
        Action countFailure,
        Action stop,
        CancellationToken userCancellation)
    {
        try
        {
            MetaSlice slice;
            try
            {
                slice = await CollectRangeAsync(granularity, days, run.Token);
            }
            catch (MetaIncompleteException) when (days.Count > 1)
            {
                foreach (var day in days)
                {
                    if (run.Token.IsCancellationRequested && !userCancellation.IsCancellationRequested)
                        break;
                    try
                    {
                        var one = await CollectRangeAsync(granularity, [day], run.Token);
                        await persist(one, [day], CancellationToken.None);
                    }
                    catch (OperationCanceledException) when (userCancellation.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (MetaAuthException ex)
                    {
                        stop();
                        run.Cancel();
                        countFailure();
                        await SafeFail(fail, [day], ex.Message);
                        return;
                    }
                    catch (MetaPermissionException ex)
                    {
                        stop();
                        run.Cancel();
                        countFailure();
                        await SafeFail(fail, [day], ex.Message);
                        return;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        countFailure();
                        await SafeFail(fail, [day], ex.Message);
                    }
                }

                return;
            }

            await persist(slice, days, CancellationToken.None);
        }
        catch (OperationCanceledException) when (userCancellation.IsCancellationRequested)
        {
        }
        catch (MetaAuthException ex)
        {
            stop();
            run.Cancel();
            countFailure();
            await SafeFail(fail, days, ex.Message);
        }
        catch (MetaPermissionException ex)
        {
            stop();
            run.Cancel();
            countFailure();
            await SafeFail(fail, days, ex.Message);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            foreach (var _ in days)
                countFailure();
            await SafeFail(fail, days, ex.Message);
        }
        finally
        {
            window.Release();
        }
    }

    private async Task<MetaSlice> CollectRangeAsync(
        MetaGranularity granularity,
        IReadOnlyList<string> days,
        CancellationToken cancellationToken)
    {
        var drafts = new List<MetaAccountDraft>(_adAccounts.Count);
        foreach (var act in _adAccounts)
        {
            cancellationToken.ThrowIfCancellationRequested();
            drafts.Add(await CollectAccountAsync(act, granularity, days, cancellationToken));
        }

        var slice = MetaRules.Assemble(granularity, days, drafts);
        foreach (var day in days)
        {
            if (!slice.ValidatedDays.Contains(day))
                throw new MetaIncompleteException("O dia " + day + " não fechou.");
        }

        return slice;
    }

    private async Task<MetaAccountDraft> CollectAccountAsync(
        string actId,
        MetaGranularity granularity,
        IReadOnlyList<string> days,
        CancellationToken cancellationToken)
    {
        var since = days[0];
        var until = days[^1];
        var spendRows = await PagesAsync(MetaRules.AccountSpendQuery(actId, since, until), 0, cancellationToken);
        var spend = MetaRules.ReadAccountSpend(spendRows);
        var delivery = MetaRules.DeliveryQuery(actId, granularity, since, until, activityFilter: true);
        var insights = await PagesAsync(delivery, 0, cancellationToken);
        if (MetaRules.SpendGapDays(granularity, days, insights, spend).Count > 0)
        {
            insights = await PagesAsync(delivery with { ActivityFilter = false, Label = delivery.Label + "-sem-filtro" }, 0, cancellationToken);
            var gaps = MetaRules.SpendGapDays(granularity, days, insights, spend);
            if (gaps.Count > 0)
            {
                var day = gaps[0];
                var metric = insights.Where(row => Text(row, "date_start") == day).Sum(row => Spend(row));
                throw new MetaIncompleteException(MetaRules.SpendGapMessage(day, spend.GetValueOrDefault(day), metric));
            }
        }

        var actionsComplete = true;
        if (granularity == MetaGranularity.Hourly && insights.Count > 0)
        {
            var actions = await PagesAsync(MetaRules.HourlyActionsQuery(actId, since, until), 0, cancellationToken);
            insights = MetaRules.MergeHourlyActions(insights, actions).ToList();
        }
        else if (granularity == MetaGranularity.Hourly)
        {
            actionsComplete = true;
        }

        IReadOnlyDictionary<string, long>? thru = null;
        if (granularity == MetaGranularity.Daily && MetaRules.NeedsThruPlay(insights))
        {
            var rows = await PagesAsync(MetaRules.ThruPlayQuery(actId, since, until), 0, cancellationToken);
            thru = MetaRules.ReadThruPlay(rows);
        }

        var ids = MetaRules.ReferencedIds(insights, granularity == MetaGranularity.Hourly);
        var campaigns = await BatchAsync(ids.Campaigns, MetaRules.CampaignEntityFields, "campaigns", cancellationToken);
        var ads = granularity == MetaGranularity.Hourly
            ? (Found: new Dictionary<string, JsonElement>(StringComparer.Ordinal), Permanent: new HashSet<string>(StringComparer.Ordinal))
            : await BatchAsync(ids.Ads, MetaRules.AdEntityFields, "ads", cancellationToken);
        var adSets = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        var adSetsHaveAttribution = false;
        var permanent = new HashSet<string>(campaigns.Permanent, StringComparer.Ordinal);
        permanent.UnionWith(ads.Permanent);
        if (granularity != MetaGranularity.Hourly)
        {
            var adSetBatch = await BatchWithFallbackAsync(ids.AdSets, MetaRules.AdSetFieldAttempts(), "adsets", cancellationToken);
            adSets = adSetBatch.Found;
            adSetsHaveAttribution = adSetBatch.HasAttribution;
            permanent.UnionWith(adSetBatch.Permanent);
        }

        return new MetaAccountDraft(
            actId,
            insights,
            campaigns.Found,
            adSets,
            ads.Found,
            spend,
            actionsComplete,
            adSetsHaveAttribution,
            thru,
            permanent);
    }

    private async Task<List<JsonElement>> PagesAsync(MetaInsightsQuery query, int depth, CancellationToken cancellationToken)
    {
        try
        {
            var rows = await _client.GetPagesAsync(MetaRules.InsightsUrl(query), query.Label, heavy: true, cancellationToken);
            return rows.ToList();
        }
        catch (MetaVolumeException) when (query.Hourly || query.Level != "ad" || depth >= 2)
        {
            return await AsyncReportAsync(query, cancellationToken);
        }
        catch (MetaVolumeException) when (depth == 0)
        {
            return await SplitCampaignsAsync(query, cancellationToken);
        }
        catch (MetaVolumeException)
        {
            return await SplitAdSetsAsync(query, cancellationToken);
        }
    }

    private async Task<List<JsonElement>> SplitCampaignsAsync(MetaInsightsQuery query, CancellationToken cancellationToken)
    {
        var idRows = await PagesAsync(MetaRules.CampaignIdQuery(query.ObjectId, query.Since, query.Until), 2, cancellationToken);
        var ids = MetaRules.DistinctIds(idRows, "campaign_id");
        if (ids.Count == 0)
            return [];

        var parts = await TaskMap.All(ids, MetaRules.HeavyInFlight, async (id, _) =>
        {
            var child = MetaRules.ForObject(query, id, query.Label + " camp " + id);
            return await PagesAsync(child, 1, cancellationToken);
        }, cancellationToken);
        return parts.SelectMany(part => part).ToList();
    }

    private async Task<List<JsonElement>> SplitAdSetsAsync(MetaInsightsQuery query, CancellationToken cancellationToken)
    {
        var idRows = await PagesAsync(MetaRules.AdSetIdQuery(query.ObjectId, query.Since, query.Until), 2, cancellationToken);
        var ids = MetaRules.DistinctIds(idRows, "adset_id");
        if (ids.Count == 0)
            throw new MetaIncompleteException("Conjunto não voltou para repartir " + query.ObjectId + ".");

        var parts = await TaskMap.All(ids, MetaRules.HeavyInFlight, async (id, _) =>
        {
            var child = MetaRules.ForObject(query, id, query.Label + " adset " + id);
            return await PagesAsync(child, 2, cancellationToken);
        }, cancellationToken);
        return parts.SelectMany(part => part).ToList();
    }

    private async Task<List<JsonElement>> AsyncReportAsync(MetaInsightsQuery query, CancellationToken cancellationToken)
    {
        JsonElement started;
        try
        {
            started = await _client.PostAsync(
                MetaRules.GraphBase + "/" + Uri.EscapeDataString(query.ObjectId) + "/insights",
                MetaRules.AsyncBody(query),
                query.Label + " async",
                heavy: true,
                cancellationToken);
        }
        catch (MetaVolumeException ex)
        {
            throw new MetaIncompleteException("Relatório assíncrono recusado: " + ex.Message);
        }

        var reportId = MetaRules.ReportId(started);
        if (reportId is null)
            throw new MetaIncompleteException("Relatório assíncrono sem id.");

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var statusBody = await _client.GetAsync(
                MetaRules.ReportStatusUrl(reportId),
                query.Label + " async-status",
                heavy: false,
                cancellationToken);
            var status = MetaRules.AsyncStatus(statusBody);
            if (MetaRules.IsComplete(status))
                break;
            if (MetaRules.IsFailed(status))
                throw new MetaIncompleteException("Relatório assíncrono não completou (" + status + ").");
            await _client.DelayAsync(MetaRules.AsyncPoll, cancellationToken);
        }

        var rows = await _client.GetPagesAsync(
            MetaRules.ReportResultUrl(reportId),
            query.Label + " async-result",
            heavy: true,
            cancellationToken);
        return rows.ToList();
    }

    private async Task<(Dictionary<string, JsonElement> Found, HashSet<string> Permanent)> BatchAsync(
        IReadOnlyCollection<string> ids,
        string fields,
        string label,
        CancellationToken cancellationToken)
    {
        var found = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        var permanent = new HashSet<string>(StringComparer.Ordinal);
        var pending = ids.Where(id => id.Length > 0).Distinct(StringComparer.Ordinal).ToList();
        var attempt = 1;
        while (pending.Count > 0)
        {
            var chunks = MetaRules.Batches(pending, MetaRules.EntityBatch);
            var bodies = await TaskMap.All(chunks, MetaRules.EntityConcurrency, async (chunk, index) =>
                await _client.GetAsync(
                    MetaRules.BatchUrl(chunk, fields),
                    label + " " + index.ToString(CultureInfo.InvariantCulture),
                    heavy: false,
                    cancellationToken), cancellationToken);

            pending.Clear();
            foreach (var body in bodies)
            {
                var retry = new HashSet<string>(StringComparer.Ordinal);
                MetaRules.ReadBatch(body, found, permanent, retry);
                pending.AddRange(retry);
            }

            if (pending.Count == 0)
                break;

            var wait = MetaRules.RateWait(null, null, attempt++);
            _client.NoteRateLimit(wait);
            await _client.DelayAsync(wait, cancellationToken);
        }

        return (found, permanent);
    }

    private async Task<(Dictionary<string, JsonElement> Found, HashSet<string> Permanent, bool HasAttribution)> BatchWithFallbackAsync(
        IReadOnlyCollection<string> ids,
        IReadOnlyList<(string Fields, bool HasAttribution)> attempts,
        string label,
        CancellationToken cancellationToken)
    {
        if (ids.Count == 0)
            return (new Dictionary<string, JsonElement>(StringComparer.Ordinal), new HashSet<string>(StringComparer.Ordinal), false);

        MetaFieldException? last = null;
        foreach (var attempt in attempts)
        {
            try
            {
                var batch = await BatchAsync(ids, attempt.Fields, label, cancellationToken);
                return (batch.Found, batch.Permanent, attempt.HasAttribution);
            }
            catch (MetaFieldException ex)
            {
                last = ex;
            }
        }

        throw last ?? new MetaFieldException("Campos do conjunto indisponíveis.");
    }

    private static IReadOnlyList<MetaCreative> ReadCreatives(IReadOnlyList<string> ids, JsonElement body)
    {
        var found = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        var permanent = new HashSet<string>(StringComparer.Ordinal);
        var retry = new HashSet<string>(StringComparer.Ordinal);
        MetaRules.ReadBatch(body, found, permanent, retry);
        if (retry.Count > 0)
            throw new MetaIncompleteException("Lote de criativo voltou com limite.");

        var creatives = new List<MetaCreative>();
        foreach (var id in ids)
        {
            if (found.TryGetValue(id, out var row))
            {
                var creative = MetaRules.ReadCreative(id, row);
                if (creative is not null)
                    creatives.Add(creative);
                continue;
            }

            if (permanent.Contains(id))
                creatives.Add(new MetaCreative(id, null, null, null, null, true));
        }

        return creatives;
    }

    private static string Text(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value))
            return "";
        return value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : value.ToString();
    }

    private static decimal Spend(JsonElement element)
    {
        if (!element.TryGetProperty("spend", out var value))
            return 0;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var number))
            return number;
        return value.ValueKind == JsonValueKind.String
            && decimal.TryParse(value.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : 0;
    }

    private static async Task SafeFail(
        Func<IReadOnlyList<string>, string, CancellationToken, Task> fail,
        IReadOnlyList<string> days,
        string message)
    {
        try
        {
            await fail(days, message, CancellationToken.None);
        }
        catch (Exception error)
        {
            Console.Error.WriteLine("[Meta] Ledger não atualizado: " + error.Message);
        }
    }
}
