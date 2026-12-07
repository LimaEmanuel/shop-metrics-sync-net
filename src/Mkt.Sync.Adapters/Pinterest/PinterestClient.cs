using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using Mkt.Sync.Core.Connections;
using Mkt.Sync.Core.Limits;
using Mkt.Sync.Core.Pinterest;
using Mkt.Sync.Core.Threading;

namespace Mkt.Sync.Adapters.Pinterest;

/// <summary>
/// Analytics v5. 429 espera e repete a mesma consulta. O terceiro seguido
/// para o run. Volume, parâmetro e token não se repetem.
/// </summary>
public sealed class PinterestClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly string _accessToken;
    private readonly RateGate _gate;
    private readonly bool _ownsGate;
    private readonly SemaphoreSlim _inFlight = new(PinterestRules.AnalyticsConcurrency, PinterestRules.AnalyticsConcurrency);
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly object _pause = new();
    private DateTime _pausedUntil = DateTime.MinValue;

    public PinterestClient(
        HttpClient http,
        string accessToken,
        RateGate? gate = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        _http = http;
        _accessToken = accessToken;
        _ownsGate = gate is null;
        _gate = gate ?? new RateGate(new RateLimits(
            PinterestRules.Burst,
            PinterestRules.RefillPerSecond,
            PinterestRules.MaxPerMinute,
            PinterestRules.Safety));
        _delay = delay ?? ((wait, token) => Task.Delay(wait, token));
    }

    public async Task<PinterestProfile> ProfileAsync(string adAccountId, CancellationToken cancellationToken)
    {
        var body = await SendAsync(HttpMethod.Get, PinterestRules.AccountUrl(adAccountId), null, "conta", cancellationToken);
        return PinterestRules.ReadProfile(body);
    }

    public async Task<IReadOnlyList<PinterestCampaign>> ListCampaignsAsync(string adAccountId, CancellationToken cancellationToken)
    {
        var pages = await TaskMap.All(PinterestRules.CampaignStatuses, PinterestRules.CampaignStatuses.Length, async (status, _) =>
        {
            var rows = new List<PinterestCampaign>();
            string? bookmark = null;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (var page = 1; page <= PinterestRules.MaxPages; page++)
            {
                var body = await SendAsync(
                    HttpMethod.Get,
                    PinterestRules.CampaignListUrl(adAccountId, status, bookmark),
                    null,
                    "campanhas " + status.ToLowerInvariant(),
                    cancellationToken);
                var got = PinterestRules.ReadCampaignPage(body);
                rows.AddRange(got.Items);
                if (string.IsNullOrEmpty(got.Bookmark))
                    return rows;
                if (!seen.Add(got.Bookmark))
                    throw new PinterestIncompleteException("Bookmark de campanhas " + status + " repetiu.");
                bookmark = got.Bookmark;
            }

            throw new PinterestIncompleteException("Campanhas " + status + " passaram de " + PinterestRules.MaxPages.ToString(CultureInfo.InvariantCulture) + " páginas.");
        }, cancellationToken);

        var unique = new Dictionary<string, PinterestCampaign>(StringComparer.Ordinal);
        foreach (var page in pages)
        {
            foreach (var campaign in page)
            {
                if (!unique.ContainsKey(campaign.Id))
                    unique[campaign.Id] = campaign;
            }
        }

        return unique.Values.ToArray();
    }

    public async Task<IReadOnlyList<PinterestRawRow>> AnalyticsAsync(PinterestQuery query, CancellationToken cancellationToken)
    {
        var body = await SendAsync(HttpMethod.Get, PinterestRules.AnalyticsUrl(query), null, query.Label, cancellationToken);
        return PinterestRules.ReadAnalytics(body);
    }

    public async Task<IReadOnlyList<PinterestAccountTotal>> AccountAnalyticsAsync(PinterestQuery query, CancellationToken cancellationToken)
    {
        var body = await SendAsync(HttpMethod.Get, PinterestRules.AnalyticsUrl(query), null, query.Label, cancellationToken);
        return PinterestRules.ReadAccountTotals(body);
    }

    public async Task<IReadOnlyList<PinterestRawRow>> AsyncAnalyticsAsync(PinterestReportRequest request, CancellationToken cancellationToken)
    {
        var created = await SendAsync(
            HttpMethod.Post,
            PinterestRules.ReportUrl(request.AdAccountId, null),
            PinterestRules.ReportBody(request),
            request.Label + " relatório",
            cancellationToken);
        var token = ReadToken(created);
        for (var poll = 0; poll < PinterestRules.AsyncPolls; poll++)
        {
            var status = await SendAsync(
                HttpMethod.Get,
                PinterestRules.ReportUrl(request.AdAccountId, token),
                null,
                request.Label + " status",
                cancellationToken);
            var (state, url) = ReadReportStatus(status);
            if (state.Equals("FINISHED", StringComparison.OrdinalIgnoreCase))
            {
                if (string.IsNullOrWhiteSpace(url))
                    throw new PinterestIncompleteException(request.Label + " terminou sem link.");
                var download = await SendAsync(HttpMethod.Get, url, null, request.Label + " download", cancellationToken, Authorize(url));
                return PinterestRules.ReadAnalytics(download);
            }

            if (state.Equals("IN_PROGRESS", StringComparison.OrdinalIgnoreCase))
            {
                await _delay(PinterestRules.AsyncPoll, cancellationToken);
                continue;
            }

            throw new PinterestIncompleteException(request.Label + " relatório " + state + ".");
        }

        throw new PinterestIncompleteException(request.Label + " relatório não terminou.");
    }

    public void Dispose()
    {
        _inFlight.Dispose();
        if (_ownsGate)
            _gate.Dispose();
    }

    private async Task<string> SendAsync(
        HttpMethod method,
        string url,
        string? json,
        string label,
        CancellationToken cancellationToken,
        bool authorize = true)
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
                    timeout.CancelAfter(PinterestRules.RequestTimeout);
                    using var request = new HttpRequestMessage(method, url);
                    if (authorize)
                        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _accessToken);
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

            var failure = PinterestRules.Classify(status, text);
            if (failure.Kind == PinterestFailureKind.None)
            {
                _gate.NoteSuccess();
                return text;
            }

            if (failure.Kind == PinterestFailureKind.Volume)
                throw new PinterestVolumeException(Failure(label, status, failure));
            if (failure.Kind == PinterestFailureKind.Auth)
                throw new PinterestAuthException(Failure(label, status, failure));
            if (failure.Kind == PinterestFailureKind.Permission)
                throw new PinterestPermissionException(Failure(label, status, failure));
            if (failure.Kind == PinterestFailureKind.Parameter)
                throw new PinterestParameterException(Failure(label, status, failure));
            if (failure.Kind == PinterestFailureKind.RateLimit)
            {
                strikes++;
                if (strikes >= PinterestRules.RateStrikes)
                    throw new PinterestQuotaException(Failure(label, status, failure) + " Três limites seguidos.");
                var wait = PinterestRules.RateWait(RetrySeconds(retryAfter), strikes);
                _gate.NoteThrottled(null);
                Pause(wait);
                Console.Error.WriteLine("[Pinterest] limite em " + label + "; espera " + wait + ".");
                continue;
            }

            if (failure.Kind == PinterestFailureKind.Transient)
            {
                ReleaseAndWait(ref transientAttempt, label, failure.Message);
                continue;
            }

            throw new PinterestPermanentException(Failure(label, status, failure));
        }
    }

    private void ReleaseAndWait(ref int transientAttempt, string label, string detail)
    {
        transientAttempt++;
        if (transientAttempt > PinterestRules.TransientAttempts)
            throw new PinterestPermanentException("Pinterest " + label + " não respondeu.");
        var wait = PinterestRules.RateWait(null, transientAttempt);
        _gate.NoteThrottled(null);
        Pause(wait);
        var message = ConnectionIds.Redact(detail);
        if (message.Length > 180)
            message = message[..180];
        Console.Error.WriteLine("[Pinterest] rede em " + label + "; espera " + wait + ". " + message);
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

    private static bool Authorize(string url)
        => url.Contains("api.pinterest.com", StringComparison.OrdinalIgnoreCase);

    private static string ReadToken(string json)
    {
        using var document = System.Text.Json.JsonDocument.Parse(json);
        if (document.RootElement.TryGetProperty("token", out var token) && token.ValueKind == System.Text.Json.JsonValueKind.String)
        {
            var value = token.GetString();
            if (!string.IsNullOrWhiteSpace(value))
                return value;
        }

        throw new PinterestIncompleteException("Relatório sem token.");
    }

    private static (string Status, string? Url) ReadReportStatus(string json)
    {
        using var document = System.Text.Json.JsonDocument.Parse(json);
        var root = document.RootElement;
        var status = root.TryGetProperty("report_status", out var state) && state.ValueKind == System.Text.Json.JsonValueKind.String
            ? state.GetString() ?? ""
            : "";
        string? url = null;
        if (root.TryGetProperty("url", out var link) && link.ValueKind == System.Text.Json.JsonValueKind.String)
            url = link.GetString();
        if (status.Length == 0)
            throw new PinterestIncompleteException("Relatório sem status.");
        return (status, url);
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

    private static string Failure(string label, int status, PinterestFailure failure)
    {
        var message = ConnectionIds.Redact(failure.Message);
        if (message.Length > 240)
            message = message[..240];
        return "Pinterest " + label + " HTTP " + status.ToString(CultureInfo.InvariantCulture) + (message.Length == 0 ? "" : ": " + message);
    }
}
