using System.Globalization;
using System.Net.Http.Headers;
using Mkt.Sync.Core.AppsFlyer;
using Mkt.Sync.Core.Limits;

namespace Mkt.Sync.Adapters.AppsFlyer;

/// <summary>
/// Master API e raw data no mesmo token V2. 429 espera e repete a mesma
/// chamada. O terceiro seguido para o run. Cota diária, 400 e token não se repetem.
/// </summary>
public sealed class AppsFlyerClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly string _token;
    private readonly RateGate _gate;
    private readonly bool _ownsGate;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly object _pause = new();
    private DateTime _pausedUntil = DateTime.MinValue;

    public AppsFlyerClient(
        HttpClient http,
        string token,
        RateGate? gate = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        _http = http;
        _token = token;
        _ownsGate = gate is null;
        _gate = gate ?? new RateGate(new RateLimits(
            AppsFlyerRules.Burst,
            AppsFlyerRules.MaxPerMinute / 60d,
            AppsFlyerRules.MaxPerMinute,
            AppsFlyerRules.Safety));
        _delay = delay ?? ((wait, cancellationToken) => Task.Delay(wait, cancellationToken));
    }

    public Task<string> MasterCsvAsync(AppsFlyerMasterRequest request, CancellationToken cancellationToken)
        => SendAsync(AppsFlyerRules.MasterUrl(request), AppsFlyerRules.MasterTimeout, request.Mode, request.PurchaseEvent, "master " + request.AppId, cancellationToken);

    public Task<string> RawCsvAsync(AppsFlyerRawRequest request, CancellationToken cancellationToken)
        => SendAsync(AppsFlyerRules.RawUrl(request), AppsFlyerRules.RawTimeout, mode: null, request.PurchaseEvent, request.Report + " " + request.AppId, cancellationToken);

    public void Dispose()
    {
        if (_ownsGate)
            _gate.Dispose();
    }

    private async Task<string> SendAsync(
        string url,
        TimeSpan timeout,
        AppsFlyerKpiMode? mode,
        string purchaseEvent,
        string label,
        CancellationToken cancellationToken)
    {
        var strikes = 0;
        var transientAttempt = 0;
        for (;;)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await HonorPauseAsync(cancellationToken);
            await _gate.AcquireAsync(cancellationToken);
            int status;
            string text;
            string? retryAfter;
            try
            {
                using var limited = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                limited.CancelAfter(timeout);
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/csv"));
                using var response = await _http.SendAsync(request, limited.Token);
                status = (int)response.StatusCode;
                text = await response.Content.ReadAsStringAsync(limited.Token);
                retryAfter = Header(response, "Retry-After");
            }
            catch (HttpRequestException ex)
            {
                transientAttempt = await WaitTransientAsync(transientAttempt, label, ex.Message, cancellationToken);
                continue;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                transientAttempt = await WaitTransientAsync(transientAttempt, label, "timeout", cancellationToken);
                continue;
            }

            var failure = AppsFlyerRules.Classify(status, text, mode, purchaseEvent);
            if (failure.Kind == AppsFlyerFailureKind.None)
            {
                _gate.NoteSuccess();
                return text;
            }

            if (failure.Kind == AppsFlyerFailureKind.Auth)
                throw new AppsFlyerAuthException(Failure(label, status, failure));
            if (failure.Kind == AppsFlyerFailureKind.Permission)
                throw new AppsFlyerPermissionException(Failure(label, status, failure));
            if (failure.Kind == AppsFlyerFailureKind.Parameter)
                throw new AppsFlyerParameterException(Failure(label, status, failure));
            if (failure.Kind == AppsFlyerFailureKind.KpiRejected)
                throw new AppsFlyerKpiRejectedException(text, mode ?? AppsFlyerKpiMode.Activity, Failure(label, status, failure));
            if (failure.Kind == AppsFlyerFailureKind.Quota)
                throw new AppsFlyerQuotaException(Failure(label, status, failure));
            if (failure.Kind == AppsFlyerFailureKind.RateLimit)
            {
                strikes++;
                if (strikes >= AppsFlyerRules.RateStrikes)
                    throw new AppsFlyerRateException(Failure(label, status, failure) + " Três limites seguidos.");
                var wait = AppsFlyerRules.RateWait(RetrySeconds(retryAfter));
                _gate.NoteThrottled(null);
                Pause(wait);
                Console.Error.WriteLine("[AppsFlyer] limite em " + label + "; espera " + wait + ".");
                await HonorPauseAsync(cancellationToken);
                continue;
            }

            if (failure.Kind == AppsFlyerFailureKind.Transient)
            {
                transientAttempt = await WaitTransientAsync(transientAttempt, label, failure.Message, cancellationToken);
                continue;
            }

            throw new AppsFlyerIncompleteException(Failure(label, status, failure));
        }
    }

    private async Task<int> WaitTransientAsync(int transientAttempt, string label, string detail, CancellationToken cancellationToken)
    {
        transientAttempt++;
        if (transientAttempt >= AppsFlyerRules.TransientAttempts)
            throw new AppsFlyerIncompleteException("AppsFlyer " + label + " não respondeu.");
        var wait = AppsFlyerRules.TransientWait(transientAttempt);
        _gate.NoteThrottled(null);
        Pause(wait);
        var message = ConnectionIds.Redact(detail);
        if (message.Length > 180)
            message = message[..180];
        Console.Error.WriteLine("[AppsFlyer] rede em " + label + "; espera " + wait + ". " + message);
        await HonorPauseAsync(cancellationToken);
        return transientAttempt;
    }

    private async Task HonorPauseAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            TimeSpan wait;
            DateTime until;
            lock (_pause)
            {
                until = _pausedUntil;
                wait = until - DateTime.UtcNow;
            }

            if (wait <= TimeSpan.Zero)
                return;

            await _delay(wait, cancellationToken);
            lock (_pause)
            {
                if (_pausedUntil <= until)
                    _pausedUntil = DateTime.UtcNow;
            }
        }
    }

    private void Pause(TimeSpan wait)
    {
        var until = DateTime.UtcNow + wait;
        lock (_pause)
        {
            if (until > _pausedUntil)
                _pausedUntil = until;
        }
    }

    private static int? RetrySeconds(string? header)
    {
        if (string.IsNullOrWhiteSpace(header))
            return null;
        if (int.TryParse(header.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds))
            return Math.Max(0, seconds);
        if (DateTimeOffset.TryParse(header, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var when))
        {
            var delta = (int)Math.Ceiling((when - DateTimeOffset.UtcNow).TotalSeconds);
            return Math.Max(0, delta);
        }

        return null;
    }

    private static string? Header(HttpResponseMessage response, string name)
        => response.Headers.TryGetValues(name, out var values) ? values.FirstOrDefault()
            : response.Content.Headers.TryGetValues(name, out var content) ? content.FirstOrDefault() : null;

    private static string Failure(string label, int status, AppsFlyerFailure failure)
    {
        var message = ConnectionIds.Redact(failure.Message);
        if (message.Length > 240)
            message = message[..240];
        return "AppsFlyer " + label + " HTTP " + status.ToString(CultureInfo.InvariantCulture) + (message.Length == 0 ? "" : ": " + message);
    }
}
