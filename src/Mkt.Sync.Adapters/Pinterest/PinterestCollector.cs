using Mkt.Sync.Core.Pinterest;
using Mkt.Sync.Core.Threading;

namespace Mkt.Sync.Adapters.Pinterest;

/// <summary>
/// Uma fatia só substitui o dia que fechou. Dois blocos podem estar em busca;
/// a escrita fica com quem chama. O relatório assíncrono só entra quando o
/// síncrono recusa o volume de um dia.
/// </summary>
public sealed class PinterestCollector
{
    private readonly PinterestClient _client;
    private readonly string _adAccountId;
    private readonly Func<DateTime> _utcNow;

    public PinterestCollector(PinterestClient client, string adAccountId, Func<DateTime>? utcNow = null)
    {
        _client = client;
        _adAccountId = adAccountId.Trim();
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
    }

    public string? AdAccountTimeZone { get; private set; }

    public async Task<PinterestRunResult> RunAsync(
        PinterestGranularity granularity,
        IReadOnlyList<string> days,
        string? dashboardTimeZone,
        Func<PinterestSlice, IReadOnlyList<string>, CancellationToken, Task> persist,
        Func<IReadOnlyList<string>, string, CancellationToken, Task> fail,
        CancellationToken cancellationToken)
    {
        if (_adAccountId.Length == 0)
            throw new PinterestIncompleteException("Conta sem anúncio Pinterest.");

        PinterestProfile profile;
        try
        {
            profile = await _client.ProfileAsync(_adAccountId, cancellationToken);
        }
        catch (Exception ex) when (ex is PinterestAuthException or PinterestPermissionException or PinterestQuotaException)
        {
            await SafeFail(fail, days, ex.Message, CancellationToken.None);
            return new PinterestRunResult(days.Count, true);
        }

        string currency;
        try
        {
            currency = PinterestRules.RequireCurrency(profile.Currency);
        }
        catch (ArgumentException ex)
        {
            await SafeFail(fail, days, ex.Message, CancellationToken.None);
            return new PinterestRunResult(days.Count, false);
        }

        AdAccountTimeZone = string.IsNullOrWhiteSpace(profile.TimeZone) ? null : profile.TimeZone.Trim();
        var reporting = PinterestRules.ReportingTimezone(AdAccountTimeZone);
        Console.WriteLine(
            "[Pinterest] fuso da conta de anúncio="
            + (AdAccountTimeZone ?? "UTC")
            + "; fuso do dashboard="
            + (string.IsNullOrWhiteSpace(dashboardTimeZone) ? "UTC" : dashboardTimeZone.Trim())
            + "; moeda="
            + currency
            + ".");

        var active = days.ToArray();
        if (granularity == PinterestGranularity.Hourly)
        {
            var now = _utcNow();
            var kept = new List<string>();
            foreach (var day in days)
            {
                if (PinterestRules.HourlyWindowIncludes(day, now))
                    kept.Add(day);
                else
                    Console.WriteLine("[Pinterest] " + day + " hourly fora da janela de 8 dias UTC; o dia não foi substituído.");
            }

            active = kept.ToArray();
            if (active.Length == 0)
                return new PinterestRunResult(0, false);
        }

        IReadOnlyList<PinterestCampaign> campaigns;
        try
        {
            campaigns = await _client.ListCampaignsAsync(_adAccountId, cancellationToken);
        }
        catch (Exception ex) when (ex is PinterestAuthException or PinterestPermissionException or PinterestQuotaException)
        {
            await SafeFail(fail, active, ex.Message, CancellationToken.None);
            return new PinterestRunResult(active.Length, true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await SafeFail(fail, active, ex.Message, CancellationToken.None);
            return new PinterestRunResult(active.Length, false);
        }

        var blocks = PinterestRules.Blocks(active, granularity);
        using var run = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var window = new SemaphoreSlim(PinterestRules.BlockConcurrency, PinterestRules.BlockConcurrency);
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
            var listed = campaigns;
            running.Add(AcceptAsync(
                granularity,
                captured,
                currency,
                reporting,
                listed,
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

        return new PinterestRunResult(failed, stopped == 1);
    }

    private async Task AcceptAsync(
        PinterestGranularity granularity,
        IReadOnlyList<string> days,
        string currency,
        string? reporting,
        IReadOnlyList<PinterestCampaign> campaigns,
        Func<PinterestSlice, IReadOnlyList<string>, CancellationToken, Task> persist,
        Func<IReadOnlyList<string>, string, CancellationToken, Task> fail,
        SemaphoreSlim? window,
        CancellationTokenSource run,
        Action countFailure,
        Action stop,
        CancellationToken userCancellation)
    {
        try
        {
            PinterestAssembly assembly;
            try
            {
                assembly = await CollectAsync(granularity, days, currency, reporting, campaigns, run.Token);
            }
            catch (OperationCanceledException) when (userCancellation.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (ex is PinterestAuthException or PinterestPermissionException or PinterestQuotaException)
            {
                stop();
                run.Cancel();
                foreach (var _ in days)
                    countFailure();
                await SafeFail(fail, days, ex.Message, CancellationToken.None);
                return;
            }
            catch (Exception ex) when ((ex is PinterestIncompleteException or PinterestVolumeException) && days.Count > 1)
            {
                foreach (var day in days)
                {
                    if (run.Token.IsCancellationRequested && !userCancellation.IsCancellationRequested)
                        break;
                    await AcceptAsync(
                        granularity,
                        [day],
                        currency,
                        reporting,
                        campaigns,
                        persist,
                        fail,
                        window: null,
                        run,
                        countFailure,
                        stop,
                        userCancellation);
                }

                return;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                foreach (var _ in days)
                    countFailure();
                await SafeFail(fail, days, ex.Message, CancellationToken.None);
                return;
            }

            await PersistClosed(assembly, persist);
            if (assembly.OpenDays.Count == 0)
                return;

            IReadOnlyList<PinterestCampaign> refreshed;
            try
            {
                refreshed = await _client.ListCampaignsAsync(_adAccountId, run.Token);
            }
            catch (Exception ex) when (ex is PinterestAuthException or PinterestPermissionException or PinterestQuotaException)
            {
                stop();
                run.Cancel();
                foreach (var _ in assembly.OpenDays)
                    countFailure();
                await SafeFail(fail, assembly.OpenDays.Keys.ToArray(), ex.Message, CancellationToken.None);
                return;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                foreach (var day in assembly.OpenDays.Keys)
                {
                    countFailure();
                    await SafeFail(fail, [day], ex.Message, CancellationToken.None);
                }

                return;
            }

            foreach (var day in assembly.OpenDays.Keys.ToArray())
            {
                if (run.Token.IsCancellationRequested && !userCancellation.IsCancellationRequested)
                    break;
                try
                {
                    var again = await CollectAsync(granularity, [day], currency, reporting, refreshed, run.Token);
                    await PersistClosed(again, persist);
                    if (again.OpenDays.TryGetValue(day, out var reason))
                    {
                        countFailure();
                        await SafeFail(fail, [day], reason, CancellationToken.None);
                    }
                }
                catch (OperationCanceledException) when (userCancellation.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex) when (ex is PinterestAuthException or PinterestPermissionException or PinterestQuotaException)
                {
                    stop();
                    run.Cancel();
                    countFailure();
                    await SafeFail(fail, [day], ex.Message, CancellationToken.None);
                    return;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    countFailure();
                    await SafeFail(fail, [day], ex.Message, CancellationToken.None);
                }
            }
        }
        finally
        {
            window?.Release();
        }
    }

    private async Task PersistClosed(
        PinterestAssembly assembly,
        Func<PinterestSlice, IReadOnlyList<string>, CancellationToken, Task> persist)
    {
        if (assembly.Slice.ValidatedDays.Count == 0)
            return;
        var days = assembly.Slice.ValidatedDays.Order(StringComparer.Ordinal).ToArray();
        await persist(assembly.Slice, days, CancellationToken.None);
    }

    private async Task<PinterestAssembly> CollectAsync(
        PinterestGranularity granularity,
        IReadOnlyList<string> days,
        string currency,
        string? reporting,
        IReadOnlyList<PinterestCampaign> campaigns,
        CancellationToken cancellationToken)
    {
        var since = days[0];
        var until = days[^1];
        var grain = granularity == PinterestGranularity.Hourly ? "HOUR" : "DAY";
        var ids = campaigns.Select(campaign => campaign.Id).Distinct(StringComparer.Ordinal).ToArray();
        var account = _client.AccountAnalyticsAsync(AccountQuery(since, until, reporting), cancellationToken);
        var metrics = CampaignRowsAsync(
            days,
            grain,
            granularity == PinterestGranularity.Hourly ? PinterestRules.HourlyMetricColumns : PinterestRules.DailyMetricColumns,
            ids,
            reporting,
            "métricas",
            cancellationToken);
        var conversions = granularity == PinterestGranularity.Daily
            ? CampaignRowsAsync(days, "DAY", PinterestRules.DailyConversionColumns, ids, reporting, "conversões", cancellationToken)
            : Task.FromResult<IReadOnlyList<PinterestRawRow>>([]);

        try
        {
            await Task.WhenAll(account, metrics, conversions);
        }
        catch (Exception)
        {
            throw Prefer(account, metrics, conversions);
        }

        return PinterestRules.Assemble(
            granularity,
            days,
            currency,
            _adAccountId,
            metrics.Result,
            granularity == PinterestGranularity.Daily ? conversions.Result : null,
            account.Result,
            campaigns);
    }

    private async Task<IReadOnlyList<PinterestRawRow>> CampaignRowsAsync(
        IReadOnlyList<string> days,
        string grain,
        string columns,
        IReadOnlyList<string> ids,
        string? reporting,
        string label,
        CancellationToken cancellationToken)
    {
        if (ids.Count == 0)
            return [];

        var since = days[0];
        var until = days[^1];
        var batches = PinterestRules.Batches(ids, PinterestRules.CampaignBatch);
        try
        {
            var parts = await TaskMap.All(batches, PinterestRules.AnalyticsConcurrency, async (batch, _) =>
            {
                return await _client.AnalyticsAsync(
                    new PinterestQuery(_adAccountId, PinterestQueryKind.Campaign, grain, since, until, columns, batch, reporting, label),
                    cancellationToken);
            }, cancellationToken);
            var rows = new List<PinterestRawRow>();
            foreach (var part in parts)
                rows.AddRange(part);
            return rows;
        }
        catch (Exception ex) when (Unwrap(ex) is PinterestVolumeException volume)
        {
            if (days.Count != 1)
                throw volume;
            return await _client.AsyncAnalyticsAsync(
                new PinterestReportRequest(
                    _adAccountId,
                    grain,
                    since,
                    until,
                    columns.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
                    reporting,
                    label),
                cancellationToken);
        }
    }

    private PinterestQuery AccountQuery(string since, string until, string? reporting)
        => new(
            _adAccountId,
            PinterestQueryKind.Account,
            "DAY",
            since,
            until,
            PinterestRules.AccountColumns,
            null,
            reporting,
            "conta");

    private static Exception Prefer(params Task[] tasks)
    {
        Exception? found = null;
        var rank = int.MaxValue;
        foreach (var task in tasks)
        {
            var error = task.Exception is null ? null : Unwrap(task.Exception);
            if (error is null)
                continue;
            var next = Rank(error);
            if (next < rank)
            {
                rank = next;
                found = error;
            }
        }

        return found ?? new PinterestIncompleteException("A consulta do Pinterest falhou.");
    }

    private static Exception Unwrap(Exception exception)
    {
        if (exception is PinterestVolumeException or PinterestIncompleteException or PinterestAuthException
            or PinterestPermissionException or PinterestQuotaException or PinterestParameterException or PinterestPermanentException)
            return exception;
        if (exception is AggregateException aggregate)
        {
            foreach (var inner in aggregate.Flatten().InnerExceptions)
                return Unwrap(inner);
        }

        if (exception.InnerException is Exception innerException)
            return Unwrap(innerException);
        return exception;
    }

    private static int Rank(Exception error)
        => error switch
        {
            PinterestAuthException => 0,
            PinterestPermissionException => 1,
            PinterestQuotaException => 2,
            PinterestVolumeException => 3,
            PinterestIncompleteException => 4,
            PinterestParameterException => 5,
            _ => 6,
        };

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
            Console.Error.WriteLine("[Pinterest] Falha não registrada: " + ex.Message);
        }
    }
}
