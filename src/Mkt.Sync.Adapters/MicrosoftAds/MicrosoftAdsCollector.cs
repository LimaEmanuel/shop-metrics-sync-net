using Mkt.Sync.Core.MicrosoftAds;

namespace Mkt.Sync.Adapters.MicrosoftAds;

/// <summary>
/// Uma fatia só substitui o dia que fechou. Dois blocos podem estar em busca.
/// Dentro do bloco, o cliente segura dois relatórios em geração. Bloco que não
/// fecha cai para um dia.
/// </summary>
public sealed class MicrosoftAdsCollector
{
    private readonly MicrosoftAdsClient _client;

    public MicrosoftAdsCollector(MicrosoftAdsClient client)
    {
        _client = client;
    }

    public async Task<MicrosoftAdsRunResult> RunAsync(
        MicrosoftAdsGranularity granularity,
        IReadOnlyList<string> days,
        string? accountTimeZone,
        Func<MicrosoftAdsSlice, IReadOnlyList<string>, CancellationToken, Task> persist,
        Func<IReadOnlyList<string>, string, CancellationToken, Task> fail,
        CancellationToken cancellationToken)
    {
        if (days.Count == 0)
            return new MicrosoftAdsRunResult(0, false);

        var blocks = MicrosoftAdsRules.Blocks(days, granularity);
        using var run = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var window = new SemaphoreSlim(MicrosoftAdsRules.BlockConcurrency, MicrosoftAdsRules.BlockConcurrency);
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
            running.Add(AcceptAsync(
                granularity,
                captured,
                accountTimeZone,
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

        return new MicrosoftAdsRunResult(failed, stopped == 1);
    }

    private async Task AcceptAsync(
        MicrosoftAdsGranularity granularity,
        IReadOnlyList<string> days,
        string? accountTimeZone,
        Func<MicrosoftAdsSlice, IReadOnlyList<string>, CancellationToken, Task> persist,
        Func<IReadOnlyList<string>, string, CancellationToken, Task> fail,
        SemaphoreSlim? window,
        CancellationTokenSource run,
        Action countFailure,
        Action stop,
        CancellationToken userCancellation)
    {
        try
        {
            MicrosoftAdsAssembly assembly;
            try
            {
                assembly = await CollectAsync(granularity, days, accountTimeZone, run.Token);
            }
            catch (OperationCanceledException) when (userCancellation.IsCancellationRequested || run.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (ex is MicrosoftAdsAuthException or MicrosoftAdsQuotaException)
            {
                stop();
                run.Cancel();
                foreach (var _ in days)
                    countFailure();
                await SafeFail(fail, days, ex.Message, CancellationToken.None);
                return;
            }
            catch (Exception ex) when (ex is MicrosoftAdsIncompleteException && days.Count > 1)
            {
                foreach (var day in days)
                {
                    if (run.IsCancellationRequested && !userCancellation.IsCancellationRequested)
                        break;
                    await AcceptAsync(
                        granularity,
                        [day],
                        accountTimeZone,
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

            foreach (var day in assembly.OpenDays.Keys.ToArray())
            {
                if (run.IsCancellationRequested && !userCancellation.IsCancellationRequested)
                    break;
                try
                {
                    var again = await CollectAsync(granularity, [day], accountTimeZone, run.Token);
                    await PersistClosed(again, persist);
                    if (again.OpenDays.TryGetValue(day, out var reason))
                    {
                        countFailure();
                        await SafeFail(fail, [day], reason, CancellationToken.None);
                    }
                }
                catch (OperationCanceledException) when (userCancellation.IsCancellationRequested || run.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex) when (ex is MicrosoftAdsAuthException or MicrosoftAdsQuotaException)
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
        MicrosoftAdsAssembly assembly,
        Func<MicrosoftAdsSlice, IReadOnlyList<string>, CancellationToken, Task> persist)
    {
        if (assembly.Slice.ValidatedDays.Count == 0)
            return;
        var days = assembly.Slice.ValidatedDays.Order(StringComparer.Ordinal).ToArray();
        await persist(assembly.Slice, days, CancellationToken.None);
    }

    private async Task<MicrosoftAdsAssembly> CollectAsync(
        MicrosoftAdsGranularity granularity,
        IReadOnlyList<string> days,
        string? accountTimeZone,
        CancellationToken cancellationToken)
    {
        var reports = Reports(granularity, days, accountTimeZone);
        var tasks = reports.ToDictionary(
            report => report.Name,
            report => _client.ReportAsync(report, cancellationToken));
        try
        {
            await Task.WhenAll(tasks.Values);
        }
        catch (Exception)
        {
            throw Prefer(tasks.Values);
        }

        IReadOnlyList<Dictionary<string, string>> Rows(string name)
            => tasks[name].Result;

        if (granularity == MicrosoftAdsGranularity.Hourly)
        {
            return MicrosoftAdsRules.Assemble(
                granularity,
                days,
                Rows("mkt-campaign-hourly"),
                null,
                null,
                null,
                Rows("mkt-summary"));
        }

        return MicrosoftAdsRules.Assemble(
            granularity,
            days,
            Rows("mkt-campaign"),
            Rows("mkt-adgroup"),
            Rows("mkt-ad"),
            Rows("mkt-goals"),
            Rows("mkt-summary"));
    }

    private static IReadOnlyList<MicrosoftAdsReport> Reports(
        MicrosoftAdsGranularity granularity,
        IReadOnlyList<string> days,
        string? accountTimeZone)
    {
        var start = days[0];
        var end = days[^1];
        if (granularity == MicrosoftAdsGranularity.Hourly)
        {
            var zone = MicrosoftAdsRules.ReportTimeZone(accountTimeZone);
            return
            [
                new MicrosoftAdsReport(MicrosoftAdsReportKind.Campaign, "Hourly", start, end, zone, "mkt-campaign-hourly"),
                new MicrosoftAdsReport(MicrosoftAdsReportKind.Summary, "Summary", start, end, zone, "mkt-summary"),
            ];
        }

        return
        [
            new MicrosoftAdsReport(MicrosoftAdsReportKind.Campaign, "Daily", start, end, null, "mkt-campaign"),
            new MicrosoftAdsReport(MicrosoftAdsReportKind.AdGroup, "Daily", start, end, null, "mkt-adgroup"),
            new MicrosoftAdsReport(MicrosoftAdsReportKind.Ad, "Daily", start, end, null, "mkt-ad"),
            new MicrosoftAdsReport(MicrosoftAdsReportKind.Goals, "Daily", start, end, null, "mkt-goals"),
            new MicrosoftAdsReport(MicrosoftAdsReportKind.Summary, "Summary", start, end, null, "mkt-summary"),
        ];
    }

    private static Exception Prefer(IEnumerable<Task> tasks)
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

        return found ?? new MicrosoftAdsIncompleteException("A consulta da Microsoft falhou.");
    }

    private static Exception Unwrap(Exception exception)
    {
        if (exception is MicrosoftAdsIncompleteException or MicrosoftAdsAuthException or MicrosoftAdsQuotaException or MicrosoftAdsPermanentException)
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
            MicrosoftAdsAuthException => 0,
            MicrosoftAdsQuotaException => 1,
            MicrosoftAdsIncompleteException => 2,
            _ => 3,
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
            Console.Error.WriteLine("[Microsoft] Falha não registrada: " + ex.Message);
        }
    }
}
