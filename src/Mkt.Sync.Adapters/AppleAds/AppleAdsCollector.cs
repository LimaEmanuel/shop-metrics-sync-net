using Mkt.Sync.Core.AppleAds;

namespace Mkt.Sync.Adapters.AppleAds;

/// <summary>
/// Um dia da loja só sai daqui quando todas as famílias fecharam com o
/// controle. Famílias e o par detalhe/controle são sequenciais. Dois blocos
/// podem estar em busca; a escrita fica com quem chama. O horário não cai
/// para o diário.
/// </summary>
public sealed class AppleAdsCollector
{
    private readonly AppleAdsClient _client;
    private readonly string _adAccountId;
    private readonly string _currency;
    private readonly string _reportingTimezone;
    private readonly string _storeTimezone;
    private readonly IReadOnlyList<AppleAdsFamily> _families;
    private readonly DateTime _nowUtc;
    private IReadOnlyList<AppleAdsCampaign> _campaigns = [];
    private IReadOnlyList<AppleAdsEntity> _entities = [];

    public AppleAdsCollector(
        AppleAdsClient client,
        string adAccountId,
        string currency,
        string reportingTimezone,
        string storeTimezone,
        IReadOnlyList<AppleAdsFamily> families,
        DateTime? nowUtc = null)
    {
        _client = client;
        _adAccountId = adAccountId;
        _currency = currency;
        _reportingTimezone = reportingTimezone;
        _storeTimezone = storeTimezone;
        _families = families;
        _nowUtc = nowUtc ?? DateTime.UtcNow;
    }

    public async Task<AppleAdsRunResult> RunAsync(
        AppleAdsGranularity granularity,
        IReadOnlyList<string> days,
        Func<IReadOnlyList<AppleAdsEntity>, CancellationToken, Task> entitiesReady,
        Func<AppleAdsSlice, IReadOnlyList<string>, CancellationToken, Task> persist,
        Func<IReadOnlyList<string>, string, CancellationToken, Task> fail,
        CancellationToken cancellationToken)
    {
        if (_families.Count == 0)
            throw new AppleAdsIncompleteException("Conta sem família de relatório da Apple Ads.");

        try
        {
            AppleAdsRules.RequireWindow(days, granularity, _nowUtc);
            await PrepareAsync(entitiesReady, cancellationToken);
        }
        catch (Exception ex) when (ex is AppleAdsAuthException or AppleAdsQuotaException or AppleAdsPermanentException)
        {
            await SafeFail(fail, days, ex.Message, CancellationToken.None);
            return new AppleAdsRunResult(days.Count, true);
        }
        catch (Exception ex) when (ex is AppleAdsIncompleteException or AppleAdsValidationException)
        {
            await SafeFail(fail, days, ex.Message, CancellationToken.None);
            return new AppleAdsRunResult(days.Count, false);
        }

        var blocks = AppleAdsRules.Blocks(days, granularity);
        using var run = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var window = new SemaphoreSlim(AppleAdsRules.BlockConcurrency, AppleAdsRules.BlockConcurrency);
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

        return new AppleAdsRunResult(failed, stopped == 1);
    }

    private async Task PrepareAsync(
        Func<IReadOnlyList<AppleAdsEntity>, CancellationToken, Task> entitiesReady,
        CancellationToken cancellationToken)
    {
        var active = await _client.ListCampaignsAsync(_adAccountId, deleted: false, cancellationToken);
        var deleted = await _client.ListCampaignsAsync(_adAccountId, deleted: true, cancellationToken);
        var byId = new Dictionary<string, AppleAdsCampaign>(StringComparer.Ordinal);
        foreach (var campaign in active)
            byId[campaign.Id] = campaign;
        foreach (var campaign in deleted)
            byId[campaign.Id] = campaign with { Deleted = true };

        _campaigns = byId.Values.ToArray();
        _entities = AppleAdsRules.BuildEntities(_campaigns, []);
        await entitiesReady(_entities, CancellationToken.None);
    }

    private async Task ProcessAsync(
        AppleAdsGranularity granularity,
        IReadOnlyList<string> days,
        Func<AppleAdsSlice, IReadOnlyList<string>, CancellationToken, Task> persist,
        Func<IReadOnlyList<string>, string, CancellationToken, Task> fail,
        SemaphoreSlim window,
        CancellationTokenSource run,
        Action countFailure,
        Action stop,
        CancellationToken userCancellation)
    {
        try
        {
            AppleAdsSlice slice;
            try
            {
                slice = await CollectRangeAsync(granularity, days, run.Token);
            }
            catch (Exception ex) when (ex is AppleAdsIncompleteException && days.Count > 1)
            {
                foreach (var day in days)
                {
                    if (run.Token.IsCancellationRequested && !userCancellation.IsCancellationRequested)
                        break;
                    try
                    {
                        var one = await CollectRangeAsync(granularity, [day], run.Token);
                        await PublishAsync(one, [day], persist, fail, countFailure, CancellationToken.None);
                    }
                    catch (OperationCanceledException) when (userCancellation.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (Exception inner) when (inner is AppleAdsAuthException or AppleAdsQuotaException or AppleAdsPermanentException)
                    {
                        stop();
                        run.Cancel();
                        countFailure();
                        await SafeFail(fail, [day], inner.Message, CancellationToken.None);
                        return;
                    }
                    catch (Exception inner) when (inner is not OperationCanceledException)
                    {
                        countFailure();
                        await SafeFail(fail, [day], inner.Message, CancellationToken.None);
                    }
                }

                return;
            }

            await PublishAsync(slice, days, persist, fail, countFailure, CancellationToken.None);
        }
        catch (OperationCanceledException) when (userCancellation.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (ex is AppleAdsAuthException or AppleAdsQuotaException or AppleAdsPermanentException)
        {
            stop();
            run.Cancel();
            foreach (var _ in days)
                countFailure();
            await SafeFail(fail, days, ex.Message, CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            foreach (var _ in days)
                countFailure();
            await SafeFail(fail, days, ex.Message, CancellationToken.None);
        }
        finally
        {
            window.Release();
        }
    }

    private async Task PublishAsync(
        AppleAdsSlice slice,
        IReadOnlyList<string> days,
        Func<AppleAdsSlice, IReadOnlyList<string>, CancellationToken, Task> persist,
        Func<IReadOnlyList<string>, string, CancellationToken, Task> fail,
        Action countFailure,
        CancellationToken cancellationToken)
    {
        var closed = days.Where(slice.ValidatedDays.Contains).ToArray();
        if (closed.Length > 0)
        {
            try
            {
                await persist(slice, closed, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                foreach (var _ in days)
                    countFailure();
                await SafeFail(fail, days, ex.Message, CancellationToken.None);
                return;
            }
        }

        foreach (var day in days)
        {
            if (slice.ValidatedDays.Contains(day))
                continue;
            countFailure();
            var why = slice.OpenDays.TryGetValue(day, out var message) ? message : "O dia não fechou.";
            await SafeFail(fail, [day], why, CancellationToken.None);
        }
    }

    private async Task<AppleAdsSlice> CollectRangeAsync(
        AppleAdsGranularity granularity,
        IReadOnlyList<string> days,
        CancellationToken cancellationToken)
    {
        if (granularity == AppleAdsGranularity.Hourly)
        {
            if (days.Count != 1)
                throw new AppleAdsIncompleteException("O horário pede um dia por bloco.");
            return await CollectHourlyAsync(days[0], cancellationToken);
        }

        return await CollectWindowAsync(granularity, days, cancellationToken);
    }

    private async Task<AppleAdsSlice> CollectHourlyAsync(string storeDay, CancellationToken cancellationToken)
    {
        var sources = AppleAdsRules.SourceDays(storeDay, AppleAdsRules.ZonesDiffer(_reportingTimezone, _storeTimezone));
        var metrics = new List<AppleAdsMetric>();
        foreach (var source in sources)
        {
            var age = AppleAdsRules.DaysBefore(source, _nowUtc);
            if (age < 0 || age > AppleAdsRules.HourlyLookbackDays)
                throw new AppleAdsLookbackException("Apple Ads não entrega horário para " + source + ".");
            var slice = await CollectWindowAsync(AppleAdsGranularity.Hourly, [source], cancellationToken);
            if (!slice.ValidatedDays.Contains(source))
                throw new AppleAdsIncompleteException("O dia " + source + " não fechou.");
            metrics.AddRange(slice.Metrics);
        }

        var rebased = AppleAdsRules.RebaseHourly(metrics, storeDay, _reportingTimezone, _storeTimezone);
        return new AppleAdsSlice(
            AppleAdsRules.BuildEntities(_campaigns, rebased),
            rebased,
            new HashSet<string>(StringComparer.Ordinal) { storeDay },
            new Dictionary<string, string>(StringComparer.Ordinal));
    }

    private async Task<AppleAdsSlice> CollectWindowAsync(
        AppleAdsGranularity granularity,
        IReadOnlyList<string> days,
        CancellationToken cancellationToken)
    {
        var from = days[0];
        var to = days[^1];
        var families = new List<IReadOnlyList<AppleAdsMetric>>(_families.Count);
        foreach (var family in _families)
        {
            var detail = await LoadAsync(family, from, to, granularity, cancellationToken);
            var control = await LoadAsync(family, from, to, null, cancellationToken);
            families.Add(AppleAdsRules.CloseFamily(granularity, days, _currency, detail, control));
        }

        return AppleAdsRules.Merge(days, _campaigns, families);
    }

    private async Task<AppleAdsReport> LoadAsync(
        AppleAdsFamily family,
        string from,
        string to,
        AppleAdsGranularity? granularity,
        CancellationToken cancellationToken)
    {
        var report = await _client.ReportAsync(_adAccountId, family, from, to, granularity, null, cancellationToken);
        var seen = report.Rows.Select(row => row.CampaignId).ToHashSet(StringComparer.Ordinal);
        var missing = AppleAdsRules.MissingDeleted(_campaigns, seen, from, to);
        if (missing.Count == 0)
            return report;

        var rows = new List<AppleAdsReportRow>(report.Rows);
        foreach (var campaign in missing)
        {
            var extra = await _client.ReportAsync(_adAccountId, family, from, to, granularity, campaign.Id, cancellationToken);
            foreach (var row in extra.Rows)
            {
                if (!string.Equals(row.CampaignId, campaign.Id, StringComparison.Ordinal))
                    throw new AppleAdsIncompleteException("A consulta da campanha " + campaign.Id + " trouxe outro id.");
                rows.Add(row);
            }
        }

        return new AppleAdsReport(rows);
    }

    private static async Task SafeFail(
        Func<IReadOnlyList<string>, string, CancellationToken, Task> fail,
        IReadOnlyList<string> days,
        string message,
        CancellationToken cancellationToken)
    {
        try
        {
            await fail(days, message, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Console.Error.WriteLine("[Apple Ads] Falha não registrada: " + ex.Message);
        }
    }
}
