using System.Globalization;
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Text;
using Mkt.Sync.Core.Connections;
using Mkt.Sync.Core.Limits;
using Mkt.Sync.Core.MicrosoftAds;

namespace Mkt.Sync.Adapters.MicrosoftAds;

/// <summary>
/// Reporting SOAP v13. O access token fica em memória. 401 renova uma vez
/// na mesma chamada. O terceiro limite seguido para o run. Dois relatórios
/// em geração por vez.
/// </summary>
public sealed class MicrosoftAdsClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly MicrosoftAdsCredential _credential;
    private readonly RateGate _gate;
    private readonly bool _ownsGate;
    private readonly SemaphoreSlim _reports = new(MicrosoftAdsRules.ReportConcurrency, MicrosoftAdsRules.ReportConcurrency);
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly object _pause = new();
    private string _accessToken = "";
    private DateTime _pausedUntil = DateTime.MinValue;

    public MicrosoftAdsClient(
        HttpClient http,
        MicrosoftAdsCredential credential,
        RateGate? gate = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        _http = http;
        _credential = credential;
        _ownsGate = gate is null;
        _gate = gate ?? new RateGate(new RateLimits(
            MicrosoftAdsRules.Burst,
            MicrosoftAdsRules.RefillPerSecond,
            MicrosoftAdsRules.MaxPerMinute,
            MicrosoftAdsRules.Safety));
        _delay = delay ?? ((wait, token) => Task.Delay(wait, token));
    }

    public async Task<IReadOnlyList<Dictionary<string, string>>> ReportAsync(MicrosoftAdsReport report, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(_credential.AccountId))
            throw new MicrosoftAdsIncompleteException("Conta sem anúncio Microsoft.");

        await _reports.WaitAsync(cancellationToken);
        try
        {
            var requestXml = MicrosoftAdsRules.BuildReportRequest(report, _credential.AccountId.Trim());
            var submit = "<SubmitGenerateReportRequest xmlns=\"" + MicrosoftAdsRules.ReportingNamespace + "\">"
                + requestXml
                + "</SubmitGenerateReportRequest>";
            var submitted = await SendSoapAsync("SubmitGenerateReport", submit, report.Name, cancellationToken);
            var requestId = MicrosoftAdsRules.ExtractXmlValue(submitted, "ReportRequestId");
            if (string.IsNullOrWhiteSpace(requestId))
                throw new MicrosoftAdsIncompleteException(report.Name + " não devolveu ReportRequestId.");

            var url = await PollAsync(requestId, report.Name, cancellationToken);
            if (url.Length == 0)
                return [];
            return await DownloadAsync(url, report.Name, cancellationToken);
        }
        finally
        {
            _reports.Release();
        }
    }

    public void Dispose()
    {
        _reports.Dispose();
        _tokenLock.Dispose();
        if (_ownsGate)
            _gate.Dispose();
    }

    private async Task<string> PollAsync(string requestId, string label, CancellationToken cancellationToken)
    {
        var body = "<PollGenerateReportRequest xmlns=\"" + MicrosoftAdsRules.ReportingNamespace + "\">"
            + "<ReportRequestId>" + MicrosoftAdsRules.EscapeXml(requestId) + "</ReportRequestId>"
            + "</PollGenerateReportRequest>";
        for (var attempt = 0; attempt < MicrosoftAdsRules.PollAttempts; attempt++)
        {
            var xml = await SendSoapAsync("PollGenerateReport", body, label + " status", cancellationToken);
            var status = MicrosoftAdsRules.ExtractXmlValue(xml, "Status");
            if (string.Equals(status, "Success", StringComparison.OrdinalIgnoreCase))
                return MicrosoftAdsRules.UnescapeXml(MicrosoftAdsRules.ExtractXmlValue(xml, "ReportDownloadUrl") ?? "");
            if (string.Equals(status, "Error", StringComparison.OrdinalIgnoreCase))
                throw new MicrosoftAdsIncompleteException(label + " falhou ao gerar o relatório.");
            if (string.IsNullOrWhiteSpace(status))
                throw new MicrosoftAdsIncompleteException(label + " voltou sem status.");
            await _delay(MicrosoftAdsRules.PollInterval, cancellationToken);
        }

        throw new MicrosoftAdsIncompleteException(label + " não concluiu o relatório.");
    }

    private async Task<IReadOnlyList<Dictionary<string, string>>> DownloadAsync(string url, string label, CancellationToken cancellationToken)
    {
        var bytes = await SendAsync(HttpMethod.Get, url, null, null, label + " download", authorize: false, MicrosoftAdsRules.DownloadTimeout, cancellationToken);
        try
        {
            using var stream = new MemoryStream(bytes);
            using var zip = new ZipArchive(stream, ZipArchiveMode.Read);
            var entry = zip.Entries.FirstOrDefault(item => item.Name.EndsWith(".csv", StringComparison.OrdinalIgnoreCase));
            if (entry is null)
                return [];
            using var reader = new StreamReader(entry.Open(), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            return MicrosoftAdsRules.ReadCsv(reader.ReadToEnd());
        }
        catch (InvalidDataException)
        {
            throw new MicrosoftAdsIncompleteException(label + " não veio em ZIP.");
        }
    }

    private async Task<string> SendSoapAsync(string action, string bodyXml, string label, CancellationToken cancellationToken)
    {
        var envelope = MicrosoftAdsRules.BuildEnvelope(
            action,
            _credential.DeveloperToken,
            await TokenAsync(force: false, cancellationToken),
            _credential.CustomerId,
            _credential.AccountId.Trim(),
            bodyXml);
        var bytes = await SendAsync(
            HttpMethod.Post,
            MicrosoftAdsRules.ReportingEndpoint,
            envelope,
            action,
            label,
            authorize: true,
            MicrosoftAdsRules.RequestTimeout,
            cancellationToken);
        return Encoding.UTF8.GetString(bytes);
    }

    private async Task<byte[]> SendAsync(
        HttpMethod method,
        string url,
        string? xml,
        string? soapAction,
        string label,
        bool authorize,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var strikes = 0;
        var transientAttempt = 0;
        var refreshed = false;
        for (;;)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (authorize)
                await TokenAsync(force: false, cancellationToken);
            await HonorPauseAsync(cancellationToken);
            await _gate.AcquireAsync(cancellationToken);
            int status;
            byte[] body;
            string? retryAfter;
            try
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                linked.CancelAfter(timeout);
                using var request = new HttpRequestMessage(method, url);
                if (xml is not null)
                {
                    if (authorize)
                        xml = RefreshEnvelope(xml);
                    request.Content = new StringContent(xml, Encoding.UTF8, "text/xml");
                    request.Content.Headers.ContentType = new MediaTypeHeaderValue("text/xml") { CharSet = "utf-8" };
                    if (!string.IsNullOrEmpty(soapAction))
                        request.Headers.TryAddWithoutValidation("SOAPAction", soapAction);
                }

                using var response = await _http.SendAsync(request, linked.Token);
                status = (int)response.StatusCode;
                body = await response.Content.ReadAsByteArrayAsync(linked.Token);
                retryAfter = Header(response, "Retry-After");
            }
            catch (HttpRequestException ex)
            {
                ReleaseAndWait(ref transientAttempt, label, ex.Message);
                continue;
            }
            catch (InvalidOperationException ex)
            {
                ReleaseAndWait(ref transientAttempt, label, ex.Message);
                continue;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                ReleaseAndWait(ref transientAttempt, label, "timeout");
                continue;
            }

            var text = Encoding.UTF8.GetString(body);
            var failure = MicrosoftAdsRules.Classify(status, text);
            if (failure.Kind == MicrosoftAdsFailureKind.None)
            {
                _gate.NoteSuccess();
                return body;
            }

            if (failure.Kind == MicrosoftAdsFailureKind.Auth)
            {
                if (!authorize)
                    throw new MicrosoftAdsIncompleteException(Failure(label, status, failure));
                if (!failure.Refreshable || refreshed)
                    throw new MicrosoftAdsAuthException(Failure(label, status, failure));
                refreshed = true;
                await TokenAsync(force: true, cancellationToken);
                continue;
            }

            if (failure.Kind == MicrosoftAdsFailureKind.RateLimit)
            {
                strikes++;
                if (strikes >= MicrosoftAdsRules.RateStrikes)
                    throw new MicrosoftAdsQuotaException(Failure(label, status, failure) + " Três limites seguidos.");
                var wait = MicrosoftAdsRules.RateWait(RetrySeconds(retryAfter), strikes);
                _gate.NoteThrottled(null);
                Pause(wait);
                Console.Error.WriteLine("[Microsoft] limite em " + label + "; espera " + wait + ".");
                continue;
            }

            if (failure.Kind == MicrosoftAdsFailureKind.Transient)
            {
                ReleaseAndWait(ref transientAttempt, label, failure.Message);
                continue;
            }

            throw new MicrosoftAdsPermanentException(Failure(label, status, failure));
        }
    }

    private string RefreshEnvelope(string xml)
    {
        var current = MicrosoftAdsRules.ExtractXmlValue(xml, "AuthenticationToken");
        if (string.IsNullOrEmpty(current) || current == _accessToken)
            return xml;
        return xml.Replace(
            ">" + current + "<",
            ">" + MicrosoftAdsRules.EscapeXml(_accessToken) + "<",
            StringComparison.Ordinal);
    }

    private async Task<string> TokenAsync(bool force, CancellationToken cancellationToken)
    {
        if (!force && _accessToken.Length > 0)
            return _accessToken;

        await _tokenLock.WaitAsync(cancellationToken);
        try
        {
            if (!force && _accessToken.Length > 0)
                return _accessToken;

            await _gate.AcquireAsync(cancellationToken);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            linked.CancelAfter(MicrosoftAdsRules.RequestTimeout);
            using var request = new HttpRequestMessage(HttpMethod.Post, MicrosoftAdsRules.TokenEndpoint)
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["client_id"] = _credential.ClientId,
                    ["client_secret"] = _credential.ClientSecret,
                    ["grant_type"] = "refresh_token",
                    ["refresh_token"] = _credential.RefreshToken,
                    ["scope"] = MicrosoftAdsRules.OAuthScope,
                }),
            };
            using var response = await _http.SendAsync(request, linked.Token);
            var text = await response.Content.ReadAsStringAsync(linked.Token);
            if ((int)response.StatusCode is < 200 or >= 300)
                throw new MicrosoftAdsAuthException("A Microsoft não renovou o access token.");
            string token;
            try
            {
                token = ReadAccessToken(text);
            }
            catch (System.Text.Json.JsonException)
            {
                throw new MicrosoftAdsAuthException("A Microsoft não devolveu um access token.");
            }
            if (string.IsNullOrWhiteSpace(token))
                throw new MicrosoftAdsAuthException("A Microsoft não devolveu um access token.");
            _accessToken = token;
            _gate.NoteSuccess();
            return _accessToken;
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    private void ReleaseAndWait(ref int transientAttempt, string label, string detail)
    {
        transientAttempt++;
        if (transientAttempt >= MicrosoftAdsRules.TransientAttempts)
            throw new MicrosoftAdsIncompleteException("Microsoft " + label + " não respondeu.");
        var wait = MicrosoftAdsRules.RateWait(null, transientAttempt);
        _gate.NoteThrottled(null);
        Pause(wait);
        var message = ConnectionIds.Redact(detail);
        if (message.Length > 180)
            message = message[..180];
        Console.Error.WriteLine("[Microsoft] rede em " + label + "; espera " + wait + ". " + message);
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

    private static string ReadAccessToken(string json)
    {
        using var document = System.Text.Json.JsonDocument.Parse(json);
        if (document.RootElement.TryGetProperty("access_token", out var token) && token.ValueKind == System.Text.Json.JsonValueKind.String)
            return token.GetString() ?? "";
        return "";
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

    private static string Failure(string label, int status, MicrosoftAdsFailure failure)
    {
        var message = ConnectionIds.Redact(failure.Message);
        if (message.Length > 240)
            message = message[..240];
        return "Microsoft " + label + " HTTP " + status.ToString(CultureInfo.InvariantCulture) + (message.Length == 0 ? "" : ": " + message);
    }
}
