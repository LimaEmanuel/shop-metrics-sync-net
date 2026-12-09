using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using Mkt.Sync.Core.Limits;
using Mkt.Sync.Core.OpenAiAds;

namespace Mkt.Sync.Adapters.OpenAiAds;

/// <summary>
/// Advertiser API. 429 espera e repete a mesma consulta. O terceiro seguido
/// para o run. 400 de insight não se repete. 401 para na hora.
/// A quarta resposta 5xx encerra a consulta.
/// </summary>
public sealed class OpenAiAdsClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly string _apiKey;
    private readonly RateGate _gate;
    private readonly bool _ownsGate;
    private readonly SemaphoreSlim _inFlight = new(4, 4);
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly object _pause = new();
    private DateTime _pausedUntil = DateTime.MinValue;

    public OpenAiAdsClient(
        HttpClient http,
        string apiKey,
        RateGate? gate = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        _http = http;
        _apiKey = apiKey;
        _ownsGate = gate is null;
        _gate = gate ?? new RateGate(new RateLimits(
            OpenAiAdsRules.Burst,
            OpenAiAdsRules.RefillPerSecond,
            OpenAiAdsRules.MaxPerMinute,
            OpenAiAdsRules.Safety));
        _delay = delay ?? ((wait, token) => Task.Delay(wait, token));
    }

    public async Task<OpenAiAdsProfile> AccountAsync(CancellationToken cancellationToken)
    {
        var body = await SendAsync(HttpMethod.Get, OpenAiAdsRules.AccountUrl(), null, "conta", cancellationToken);
        var profile = OpenAiAdsRules.ReadProfile(body);
        if (string.IsNullOrWhiteSpace(profile.Id))
            throw new OpenAiAdsIncompleteException("A OpenAI Ads não confirmou a conta.");
        return profile;
    }

    public Task<IReadOnlyList<OpenAiAdsCampaign>> ListCampaignsAsync(CancellationToken cancellationToken)
        => ListAsync("/campaigns", "campanhas", OpenAiAdsRules.ReadCampaigns, cancellationToken);

    public Task<IReadOnlyList<OpenAiAdsAdGroup>> ListAdGroupsAsync(CancellationToken cancellationToken)
        => ListAsync("/ad_groups", "grupos", OpenAiAdsRules.ReadAdGroups, cancellationToken);

    public Task<IReadOnlyList<OpenAiAdsAd>> ListAdsAsync(CancellationToken cancellationToken)
        => ListAsync("/ads", "anúncios", OpenAiAdsRules.ReadAds, cancellationToken);

    public Task<IReadOnlyList<OpenAiAdsInsightRow>> InsightsAsync(
        string level,
        string timeGranularity,
        string since,
        string until,
        CancellationToken cancellationToken)
        => PagesAsync(
            level,
            timeGranularity,
            since,
            until,
            OpenAiAdsRules.InsightFields(level, timeGranularity),
            "insights " + level + " " + timeGranularity,
            cancellationToken);

    /// <summary>
    /// 403 e 404 significam endpoint indisponível. 400 com ids tenta uma vez sem eles.
    /// O segundo 400 também deixa a conversão de fora.
    /// </summary>
    public async Task<IReadOnlyList<OpenAiAdsConversionRow>?> ConversionsAsync(
        string since,
        string until,
        IReadOnlyList<string> entityIds,
        CancellationToken cancellationToken)
    {
        try
        {
            return await ConversionPagesAsync(since, until, entityIds, cancellationToken);
        }
        catch (Exception ex) when (ex is OpenAiAdsUnavailableException or OpenAiAdsPermissionException)
        {
            return null;
        }
        catch (OpenAiAdsParameterException) when (entityIds.Count > 0)
        {
            try
            {
                return await ConversionPagesAsync(since, until, [], cancellationToken);
            }
            catch (Exception ex) when (ex is OpenAiAdsUnavailableException or OpenAiAdsPermissionException or OpenAiAdsParameterException)
            {
                return null;
            }
        }
    }

    public void Dispose()
    {
        _inFlight.Dispose();
        if (_ownsGate)
            _gate.Dispose();
    }

    private async Task<IReadOnlyList<T>> ListAsync<T>(
        string path,
        string label,
        Func<string, OpenAiAdsPage<T>> read,
        CancellationToken cancellationToken)
    {
        var items = new List<T>();
        string? after = null;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var page = 1; page <= OpenAiAdsRules.MaxPages; page++)
        {
            var body = await SendAsync(HttpMethod.Get, OpenAiAdsRules.ListUrl(path, after), null, label, cancellationToken);
            var got = read(body);
            items.AddRange(got.Items);
            if (!got.HasMore)
                return items;
            if (string.IsNullOrEmpty(got.LastId))
                throw new OpenAiAdsIncompleteException("Cursor sem last_id em " + label + ".");
            if (!seen.Add(got.LastId))
                throw new OpenAiAdsIncompleteException("Cursor de " + label + " repetiu.");
            after = got.LastId;
        }

        throw new OpenAiAdsIncompleteException(label + " passaram de " + OpenAiAdsRules.MaxPages.ToString(CultureInfo.InvariantCulture) + " páginas.");
    }

    private async Task<IReadOnlyList<OpenAiAdsInsightRow>> PagesAsync(
        string level,
        string timeGranularity,
        string since,
        string until,
        IReadOnlyList<string> fields,
        string label,
        CancellationToken cancellationToken)
    {
        var items = new List<OpenAiAdsInsightRow>();
        string? after = null;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var page = 1; page <= OpenAiAdsRules.MaxPages; page++)
        {
            var body = await SendAsync(
                HttpMethod.Get,
                OpenAiAdsRules.InsightsUrl(level, timeGranularity, since, until, fields, after),
                null,
                label,
                cancellationToken);
            var got = OpenAiAdsRules.ReadInsights(body);
            items.AddRange(got.Items);
            if (!got.HasMore)
                return items;
            if (string.IsNullOrEmpty(got.LastId))
                throw new OpenAiAdsIncompleteException("Cursor sem last_id em " + label + ".");
            if (!seen.Add(got.LastId))
                throw new OpenAiAdsIncompleteException("Cursor de " + label + " repetiu.");
            after = got.LastId;
        }

        throw new OpenAiAdsIncompleteException(label + " passaram de " + OpenAiAdsRules.MaxPages.ToString(CultureInfo.InvariantCulture) + " páginas.");
    }

    private async Task<IReadOnlyList<OpenAiAdsConversionRow>> ConversionPagesAsync(
        string since,
        string until,
        IReadOnlyList<string> entityIds,
        CancellationToken cancellationToken)
    {
        var items = new List<OpenAiAdsConversionRow>();
        string? after = null;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var page = 1; page <= OpenAiAdsRules.MaxPages; page++)
        {
            var body = await SendAsync(
                HttpMethod.Post,
                OpenAiAdsRules.ApiBase + "/conversions/insights",
                OpenAiAdsRules.ConversionBody(since, until, entityIds, after),
                "conversões",
                cancellationToken);
            var got = OpenAiAdsRules.ReadConversions(body);
            items.AddRange(got.Items);
            if (!got.HasMore)
                return items;
            if (string.IsNullOrEmpty(got.LastId))
                throw new OpenAiAdsIncompleteException("Cursor sem last_id em conversões.");
            if (!seen.Add(got.LastId))
                throw new OpenAiAdsIncompleteException("Cursor de conversões repetiu.");
            after = got.LastId;
        }

        throw new OpenAiAdsIncompleteException("Conversões passaram de " + OpenAiAdsRules.MaxPages.ToString(CultureInfo.InvariantCulture) + " páginas.");
    }

    private async Task<string> SendAsync(
        HttpMethod method,
        string url,
        string? json,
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
            await _inFlight.WaitAsync(cancellationToken);
            int status;
            string text;
            string? retryAfter;
            try
            {
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    timeout.CancelAfter(OpenAiAdsRules.RequestTimeout);
                    using var request = new HttpRequestMessage(method, url);
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);
                    request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                    if (json is not null)
                        request.Content = new StringContent(json, Encoding.UTF8, "application/json");
                    using var response = await _http.SendAsync(request, timeout.Token);
                    status = (int)response.StatusCode;
                    text = await response.Content.ReadAsStringAsync(timeout.Token);
                    retryAfter = Header(response, "Retry-After");
                }
                catch (HttpRequestException ex)
                {
                    ReleaseAndWait(ref transientAttempt, label, ex.Message);
                    continue;
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    ReleaseAndWait(ref transientAttempt, label, "timeout");
                    continue;
                }
            }
            finally
            {
                _inFlight.Release();
            }

            var failure = OpenAiAdsRules.Classify(status, text);
            if (failure.Kind == OpenAiAdsFailureKind.None)
            {
                _gate.NoteSuccess();
                return text;
            }

            if (failure.Kind == OpenAiAdsFailureKind.Auth)
                throw new OpenAiAdsAuthException(Failure(label, status, failure));
            if (failure.Kind == OpenAiAdsFailureKind.Permission)
                throw new OpenAiAdsPermissionException(Failure(label, status, failure));
            if (failure.Kind == OpenAiAdsFailureKind.Unavailable)
                throw new OpenAiAdsUnavailableException(Failure(label, status, failure));
            if (failure.Kind == OpenAiAdsFailureKind.Parameter)
                throw new OpenAiAdsParameterException(Failure(label, status, failure));
            if (failure.Kind == OpenAiAdsFailureKind.RateLimit)
            {
                strikes++;
                if (strikes >= OpenAiAdsRules.RateStrikes)
                    throw new OpenAiAdsQuotaException(Failure(label, status, failure) + " Três limites seguidos.");
                var wait = OpenAiAdsRules.RateWait(RetrySeconds(retryAfter), strikes);
                _gate.NoteThrottled(null);
                Pause(wait);
                Console.Error.WriteLine("[OpenAI Ads] limite em " + label + "; espera " + wait + ".");
                continue;
            }

            if (failure.Kind == OpenAiAdsFailureKind.Transient)
            {
                ReleaseAndWait(ref transientAttempt, label, failure.Message);
                continue;
            }

            throw new OpenAiAdsPermanentException(Failure(label, status, failure));
        }
    }

    private void ReleaseAndWait(ref int transientAttempt, string label, string detail)
    {
        transientAttempt++;
        if (transientAttempt > OpenAiAdsRules.TransientAttempts)
            throw new OpenAiAdsPermanentException("OpenAI Ads " + label + " não respondeu.");
        var wait = OpenAiAdsRules.RateWait(null, transientAttempt);
        _gate.NoteThrottled(null);
        Pause(wait);
        var message = ConnectionIds.Redact(detail);
        if (message.Length > 180)
            message = message[..180];
        Console.Error.WriteLine("[OpenAI Ads] rede em " + label + "; espera " + wait + ". " + message);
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

    private static string Failure(string label, int status, OpenAiAdsFailure failure)
    {
        var message = ConnectionIds.Redact(failure.Message);
        if (message.Length > 240)
            message = message[..240];
        return "OpenAI Ads " + label + " HTTP " + status.ToString(CultureInfo.InvariantCulture) + (message.Length == 0 ? "" : ": " + message);
    }
}
