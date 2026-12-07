using Mkt.Sync.Core.AppsFlyer;
using Mkt.Sync.Core.Threading;

namespace Mkt.Sync.Adapters.AppsFlyer;

/// <summary>
/// O detalhe e o controle da Master API saem juntos, no mesmo modo de KPI.
/// Dois blocos podem estar em busca. O raw de hoje e ontem é serial e só
/// substitui a compra quando os três relatórios voltam abaixo do teto.
/// </summary>
public sealed class AppsFlyerCollector
{
    private readonly AppsFlyerClient _client;
    private readonly IReadOnlyList<AppsFlyerAppRef> _apps;
    private readonly string _timeZone;
    private readonly string _currency;
    private readonly string _purchaseEvent;
    private readonly bool _metricsOnly;
    private readonly int _rawRowCap;
    private readonly Func<DateTime> _utcNow;
    private readonly Func<string, string, CancellationToken, Task<IReadOnlyDictionary<string, DateTime>>>? _readPulls;
    private readonly SemaphoreSlim _raw = new(1, 1);
    private int _rawBlocked;
    private string? _rawBlockedReason;

    public AppsFlyerCollector(
        AppsFlyerClient client,
        IReadOnlyList<AppsFlyerAppRef> apps,
        string timeZone,
        string currency,
        string purchaseEvent,
        bool metricsOnly,
        Func<DateTime>? utcNow = null,
        Func<string, string, CancellationToken, Task<IReadOnlyDictionary<string, DateTime>>>? readPulls = null,
        int? rawRowCap = null)
    {
        _client = client;
        _apps = apps;
        _timeZone = timeZone;
        _currency = currency;
        _purchaseEvent = purchaseEvent;
        _metricsOnly = metricsOnly;
        _rawRowCap = rawRowCap ?? AppsFlyerRules.MaxRawRows;
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
        _readPulls = readPulls;
    }

    public async Task<AppsFlyerRunResult> RunAsync(
        IReadOnlyList<string> days,
        Func<AppsFlyerMasterSlice, IReadOnlyList<string>, CancellationToken, Task> persistMetrics,
        Func<AppsFlyerRawResult, CancellationToken, Task> persistRaw,
        Func<string, string?, CancellationToken, Task> finish,
        Func<IReadOnlyList<string>, string, CancellationToken, Task> fail,
        CancellationToken cancellationToken)
    {
        if (_apps.Count == 0)
            throw new AppsFlyerIncompleteException("Conta sem app da AppsFlyer.");

        var blocks = AppsFlyerRules.Blocks(days);
        using var run = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var window = new SemaphoreSlim(AppsFlyerRules.BlockConcurrency, AppsFlyerRules.BlockConcurrency);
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
                captured,
                persistMetrics,
                persistRaw,
                finish,
                fail,
                window,
                run,
                () => Interlocked.Increment(ref failed),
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

        return new AppsFlyerRunResult(failed, stopped == 1);
    }

    private async Task AcceptAsync(
        IReadOnlyList<string> days,
        Func<AppsFlyerMasterSlice, IReadOnlyList<string>, CancellationToken, Task> persistMetrics,
        Func<AppsFlyerRawResult, CancellationToken, Task> persistRaw,
        Func<string, string?, CancellationToken, Task> finish,
        Func<IReadOnlyList<string>, string, CancellationToken, Task> fail,
        SemaphoreSlim? window,
        CancellationTokenSource run,
        Action countFailure,
        Action stop,
        CancellationToken userCancellation)
    {
        try
        {
            IReadOnlyList<AppsFlyerAppPull> pulls;
            try
            {
                pulls = await PullMasterAsync(days, run.Token);
            }
            catch (OperationCanceledException) when (userCancellation.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var error = Unwrap(ex);
                if (error is AppsFlyerAuthException or AppsFlyerPermissionException or AppsFlyerRateException)
                {
                    stop();
                    run.Cancel();
                    foreach (var _ in days)
                        countFailure();
                    await SafeFail(fail, days, error.Message, CancellationToken.None);
                    return;
                }

                if (error is AppsFlyerIncompleteException && days.Count > 1)
                {
                    await SplitAsync(days, persistMetrics, persistRaw, finish, fail, run, countFailure, stop, userCancellation);
                    return;
                }

                foreach (var _ in days)
                    countFailure();
                await SafeFail(fail, days, error.Message, CancellationToken.None);
                return;
            }

            var open = new Dictionary<string, string>(StringComparer.Ordinal);
            var metrics = new List<AppsFlyerDailyMetric>();
            foreach (var day in days)
            {
                var closed = new List<AppsFlyerDailyMetric>();
                string? reason = null;
                foreach (var pull in pulls)
                {
                    if (!AppsFlyerRules.TryCloseDay(pull, day, _currency, out var rows, out var dayReason))
                    {
                        reason = pull.AppId + ": " + dayReason;
                        break;
                    }

                    closed.AddRange(rows);
                }

                if (reason is not null)
                    open[day] = reason;
                else
                    metrics.AddRange(closed);
            }

            if (open.Count > 0 && days.Count > 1)
            {
                await SplitAsync(days, persistMetrics, persistRaw, finish, fail, run, countFailure, stop, userCancellation);
                return;
            }

            var validated = days.Where(day => !open.ContainsKey(day)).ToArray();
            if (validated.Length > 0)
            {
                await persistMetrics(
                    new AppsFlyerMasterSlice(metrics, new HashSet<string>(validated, StringComparer.Ordinal)),
                    validated,
                    CancellationToken.None);
                await FinishRawAsync(validated, persistRaw, finish, stop, run, countFailure, userCancellation);
            }

            foreach (var day in open)
            {
                countFailure();
                await SafeFail(fail, [day.Key], day.Value, CancellationToken.None);
            }
        }
        finally
        {
            window?.Release();
        }
    }

    private async Task<IReadOnlyList<AppsFlyerAppPull>> PullMasterAsync(IReadOnlyList<string> days, CancellationToken cancellationToken)
    {
        var from = days[0];
        var to = days[^1];
        return await TaskMap.All(_apps, AppsFlyerRules.AppConcurrency, async (app, _) =>
        {
            var (detail, control) = await FetchPairAsync(app.AppId, from, to, cancellationToken);
            var pull = AppsFlyerRules.ReadMaster(app.AppId, detail, control, days, _purchaseEvent);
            if (pull.BlockReason is not null && days.Count > 1)
                throw new AppsFlyerIncompleteException(app.AppId + ": " + pull.BlockReason);
            return pull;
        }, cancellationToken);
    }

    private async Task<(string Detail, string Control)> FetchPairAsync(string appId, string from, string to, CancellationToken cancellationToken)
    {
        var mode = AppsFlyerKpiMode.Activity;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                return await FetchModeAsync(appId, from, to, mode, cancellationToken);
            }
            catch (AppsFlyerKpiRejectedException ex)
            {
                var next = AppsFlyerRules.NextMode(mode, ex.Body, _purchaseEvent);
                if (next is null || next == mode)
                    throw new AppsFlyerParameterException(ex.Message);
                mode = next.Value;
            }
        }

        throw new AppsFlyerParameterException("AppsFlyer " + appId + " recusou os KPIs.");
    }

    private async Task<(string Detail, string Control)> FetchModeAsync(
        string appId,
        string from,
        string to,
        AppsFlyerKpiMode mode,
        CancellationToken cancellationToken)
    {
        var detail = _client.MasterCsvAsync(Request(appId, from, to, mode, control: false), cancellationToken);
        var control = _client.MasterCsvAsync(Request(appId, from, to, mode, control: true), cancellationToken);
        try
        {
            await Task.WhenAll(detail, control);
        }
        catch
        {
            throw Pick(detail, control);
        }

        return (detail.Result, control.Result);
    }

    private AppsFlyerMasterRequest Request(string appId, string from, string to, AppsFlyerKpiMode mode, bool control)
        => new(appId, from, to, _timeZone, _currency, _purchaseEvent, mode, control);

    private async Task FinishRawAsync(
        IReadOnlyList<string> days,
        Func<AppsFlyerRawResult, CancellationToken, Task> persistRaw,
        Func<string, string?, CancellationToken, Task> finish,
        Action stop,
        CancellationTokenSource run,
        Action countFailure,
        CancellationToken userCancellation)
    {
        foreach (var day in days)
        {
            if (_metricsOnly || !AppsFlyerRules.IsRecentDay(day, _utcNow(), _timeZone))
            {
                await finish(day, null, CancellationToken.None);
                continue;
            }

            if (Volatile.Read(ref _rawBlocked) == 1)
            {
                await finish(day, _rawBlockedReason, CancellationToken.None);
                continue;
            }

            var reasons = new List<string>();
            foreach (var app in _apps)
            {
                if (userCancellation.IsCancellationRequested)
                    return;

                IReadOnlyDictionary<string, DateTime> pulls = new Dictionary<string, DateTime>(StringComparer.Ordinal);
                if (_readPulls is not null)
                    pulls = await _readPulls(app.AppId, day, CancellationToken.None);
                if (AppsFlyerRules.RawSetFresh(pulls, _utcNow()))
                {
                    await persistRaw(AppsFlyerRawResult.MatchOnly(app.AppId, day), CancellationToken.None);
                    continue;
                }

                var acquired = false;
                AppsFlyerRawResult? result = null;
                Exception? error = null;
                try
                {
                    await _raw.WaitAsync(run.Token);
                    acquired = true;
                    result = await DownloadRawAsync(app.AppId, day, run.Token);
                }
                catch (OperationCanceledException) when (userCancellation.IsCancellationRequested)
                {
                    return;
                }
                catch (OperationCanceledException)
                {
                    error = new AppsFlyerIncompleteException("Coleta interrompida.");
                }
                catch (Exception ex) when (ex is AppsFlyerAuthException or AppsFlyerPermissionException or AppsFlyerRateException or AppsFlyerQuotaException)
                {
                    error = ex;
                }
                catch (Exception ex)
                {
                    error = ex;
                }
                finally
                {
                    if (acquired)
                        _raw.Release();
                }

                if (error is AppsFlyerAuthException or AppsFlyerPermissionException or AppsFlyerRateException)
                {
                    stop();
                    run.Cancel();
                    countFailure();
                    await finish(day, error.Message, CancellationToken.None);
                    foreach (var rest in days)
                    {
                        if (!string.Equals(rest, day, StringComparison.Ordinal))
                            await finish(rest, error.Message, CancellationToken.None);
                    }

                    return;
                }

                if (error is AppsFlyerQuotaException)
                {
                    _rawBlockedReason = error.Message;
                    Volatile.Write(ref _rawBlocked, 1);
                    reasons.Add(error.Message);
                    break;
                }

                if (error is not null)
                {
                    reasons.Add(app.AppId + ": " + error.Message);
                    continue;
                }

                await persistRaw(result!, CancellationToken.None);
            }

            await finish(day, reasons.Count == 0 ? null : string.Join(" ", reasons), CancellationToken.None);
        }
    }

    private async Task<AppsFlyerRawResult> DownloadRawAsync(string appId, string day, CancellationToken cancellationToken)
    {
        var accepted = new Dictionary<string, AppsFlyerPurchase>(StringComparer.Ordinal);
        var stamps = new List<AppsFlyerRawPullStamp>(AppsFlyerRules.RawReports.Length);
        foreach (var report in AppsFlyerRules.RawReports)
        {
            var csv = await _client.RawCsvAsync(new AppsFlyerRawRequest(appId, report, day, _timeZone, _purchaseEvent), cancellationToken);
            var file = AppsFlyerRules.ReadRaw(csv);
            if (!file.Closed)
                throw new AppsFlyerIncompleteException(report + " terminou com aspas abertas.");
            if (file.Capped || file.Rows.Count >= _rawRowCap)
                throw new AppsFlyerIncompleteException(report + " cortado em " + _rawRowCap.ToString(System.Globalization.CultureInfo.InvariantCulture) + " linhas.");

            foreach (var row in file.Rows)
                AcceptPurchase(appId, day, row, accepted);
            stamps.Add(new AppsFlyerRawPullStamp(appId, report, day));
        }

        return new AppsFlyerRawResult(appId, day, true, accepted.Values.ToArray(), stamps);
    }

    private void AcceptPurchase(string appId, string day, IReadOnlyDictionary<string, string> row, Dictionary<string, AppsFlyerPurchase> accepted)
    {
        var eventTime = AppsFlyerRules.ParseEventTime(AppsFlyerRules.Cell(row, "Event Time", "event_time")) ?? AppsFlyerRules.DayStartUtc(day);
        var orderId = AppsFlyerRules.OrderIdFromEventValue(AppsFlyerRules.Cell(row, "Event Value", "event_value"));
        var revenue = AppsFlyerRules.NumericCell(row, "Event Revenue", "event_revenue");
        var appsflyerId = AppsFlyerRules.Cell(row, "AppsFlyer ID", "appsflyer_id");
        var key = AppsFlyerRules.EventKey(appId, appsflyerId, eventTime, _purchaseEvent, orderId, revenue);
        var inside = AppsFlyerRules.InAppleWindow(
            AppsFlyerRules.Cell(row, "Media Source", "media_source"),
            AppsFlyerRules.Cell(row, "Attributed Touch Type", "attributed_touch_type"),
            AppsFlyerRules.ParseEventTime(AppsFlyerRules.Cell(row, "Attributed Touch Time", "attributed_touch_time")),
            AppsFlyerRules.ParseEventTime(AppsFlyerRules.Cell(row, "Install Time", "install_time")),
            AppsFlyerRules.Truth(AppsFlyerRules.Cell(row, "Is Retargeting", "is_retargeting")),
            AppsFlyerRules.Cell(row, "Retargeting Conversion Type", "retargeting_conversion_type"));
        if (!inside)
            return;

        accepted[key] = new AppsFlyerPurchase(
            appId,
            key,
            eventTime,
            day,
            orderId,
            revenue,
            AppsFlyerRules.ClipOrNull(AppsFlyerRules.Cell(row, "Event Revenue Currency", "event_revenue_currency"), 3),
            AppsFlyerRules.ClipOrNull(AppsFlyerRules.Cell(row, "Media Source", "media_source"), 191),
            AppsFlyerRules.ClipOrNull(AppsFlyerRules.Cell(row, "Campaign", "campaign"), 512),
            AppsFlyerRules.ClipOrNull(AppsFlyerRules.Cell(row, "Campaign ID", "campaign_id"), 191),
            AppsFlyerRules.ClipOrNull(AppsFlyerRules.Cell(row, "Adset", "adset"), 191),
            AppsFlyerRules.ClipOrNull(AppsFlyerRules.Cell(row, "Ad", "ad"), 191),
            AppsFlyerRules.Truth(AppsFlyerRules.Cell(row, "Is Retargeting", "is_retargeting")),
            AppsFlyerRules.ClipOrNull(AppsFlyerRules.Cell(row, "Customer User ID", "customer_user_id"), 191));
    }

    private async Task SplitAsync(
        IReadOnlyList<string> days,
        Func<AppsFlyerMasterSlice, IReadOnlyList<string>, CancellationToken, Task> persistMetrics,
        Func<AppsFlyerRawResult, CancellationToken, Task> persistRaw,
        Func<string, string?, CancellationToken, Task> finish,
        Func<IReadOnlyList<string>, string, CancellationToken, Task> fail,
        CancellationTokenSource run,
        Action countFailure,
        Action stop,
        CancellationToken userCancellation)
    {
        foreach (var day in days)
        {
            if (run.Token.IsCancellationRequested && !userCancellation.IsCancellationRequested)
                break;
            await AcceptAsync([day], persistMetrics, persistRaw, finish, fail, window: null, run, countFailure, stop, userCancellation);
        }
    }

    private static Exception Unwrap(Exception error)
    {
        if (error is AggregateException aggregate)
        {
            var inner = aggregate.Flatten().InnerExceptions;
            if (inner.Count > 0)
                return Unwrap(inner[0]);
        }

        return error;
    }

    private static Exception Pick(Task detail, Task control)
    {
        var errors = new List<Exception>();
        if (detail.IsFaulted)
            errors.AddRange(detail.Exception!.InnerExceptions);
        if (control.IsFaulted)
            errors.AddRange(control.Exception!.InnerExceptions);
        if (errors.Count == 0)
            return new AppsFlyerIncompleteException("Master API sem resposta.");

        Exception? First(Func<Exception, bool> test)
            => errors.FirstOrDefault(test);

        if (First(error => error is AppsFlyerAuthException or AppsFlyerPermissionException or AppsFlyerRateException) is { } stop)
            return stop;
        if (First(error => error is AppsFlyerQuotaException) is { } quota)
            return quota;
        if (First(error => error is AppsFlyerParameterException) is { } parameter)
            return parameter;
        if (errors.All(error => error is AppsFlyerKpiRejectedException))
        {
            var rejected = errors.Cast<AppsFlyerKpiRejectedException>().ToArray();
            return new AppsFlyerKpiRejectedException(
                string.Join("\n", rejected.Select(error => error.Body)),
                rejected[0].Mode,
                rejected[0].Message);
        }

        return errors[0];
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
            Console.Error.WriteLine("[AppsFlyer] " + ex.Message);
        }
    }
}
