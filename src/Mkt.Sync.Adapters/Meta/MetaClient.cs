using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Mkt.Sync.Core.Connections;
using Mkt.Sync.Core.Meta;

namespace Mkt.Sync.Adapters.Meta;

/// <summary>
/// Graph v25. Limite de uso não vira dado: a mesma consulta espera o tempo
/// anunciado e repete até voltar, ou até o cancelamento. Volume, token e
/// permissão não se repetem.
/// </summary>
public sealed class MetaClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly string _accessToken;
    private readonly MetaPace _pace;
    private readonly bool _ownsPace;

    public MetaClient(HttpClient http, string accessToken, MetaPace? pace = null)
    {
        _http = http;
        _accessToken = accessToken;
        _ownsPace = pace is null;
        _pace = pace ?? new MetaPace();
    }

    public Task<JsonElement> GetAsync(string url, string label, bool heavy, CancellationToken cancellationToken)
        => SendAsync(HttpMethod.Get, url, null, label, heavy, cancellationToken);

    public Task<JsonElement> PostAsync(string url, string json, string label, bool heavy, CancellationToken cancellationToken)
        => SendAsync(HttpMethod.Post, url, json, label, heavy, cancellationToken);

    public async Task<IReadOnlyList<JsonElement>> GetPagesAsync(
        string url,
        string label,
        bool heavy,
        CancellationToken cancellationToken)
    {
        var rows = new List<JsonElement>();
        var next = url;
        var pages = 0;
        while (!string.IsNullOrWhiteSpace(next))
        {
            pages++;
            if (pages > MetaRules.MaxPages)
                throw new MetaIncompleteException(label + " passou de " + MetaRules.MaxPages.ToString(System.Globalization.CultureInfo.InvariantCulture) + " páginas.");

            var page = await GetAsync(next, label + " p" + pages.ToString(System.Globalization.CultureInfo.InvariantCulture), heavy, cancellationToken);
            if (page.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
            {
                foreach (var row in data.EnumerateArray())
                    rows.Add(row.Clone());
            }

            var following = MetaRules.NextUrl(page);
            if (following is not null && string.Equals(following, next, StringComparison.Ordinal))
                throw new MetaIncompleteException(label + " repetiu a mesma página.");
            next = following ?? "";
        }

        return rows;
    }

    public void NoteRateLimit(TimeSpan wait) => _pace.NoteRateLimit(wait);

    public Task DelayAsync(TimeSpan wait, CancellationToken cancellationToken)
        => _pace.DelayAsync(wait, cancellationToken);

    public void Dispose()
    {
        if (_ownsPace)
            _pace.Dispose();
    }

    private async Task<JsonElement> SendAsync(
        HttpMethod method,
        string url,
        string? json,
        string label,
        bool heavy,
        CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            await _pace.AcquireAsync(heavy, cancellationToken);
            try
            {
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    timeout.CancelAfter(MetaRules.RequestTimeout);
                    using var request = new HttpRequestMessage(method, MetaRules.StripAccessToken(url));
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _accessToken);
                    request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                    if (json is not null)
                        request.Content = new StringContent(json, Encoding.UTF8, "application/json");

                    using var response = await _http.SendAsync(request, timeout.Token);
                    var text = await response.Content.ReadAsStringAsync(timeout.Token);
                    var status = (int)response.StatusCode;
                    var usage = MetaRules.ReadUsage(Header(response, "x-business-use-case-usage"));
                    var retryAfter = MetaRules.RetryAfter(Header(response, "Retry-After"));
                    var failure = MetaRules.Classify(status, text);
                    if (failure.Kind == MetaFailureKind.None)
                    {
                        _pace.NoteUsage(usage.WorstPct, usage.Regain);
                        return Parse(text, label);
                    }

                    if (failure.Kind == MetaFailureKind.Volume)
                        throw new MetaVolumeException(Failure(label, status, failure));
                    if (failure.Kind == MetaFailureKind.Auth)
                        throw new MetaAuthException(Failure(label, status, failure));
                    if (failure.Kind == MetaFailureKind.Permission)
                        throw new MetaPermissionException(Failure(label, status, failure));
                    if (failure.Kind == MetaFailureKind.Field)
                        throw new MetaFieldException(Failure(label, status, failure));
                    if (failure.Kind == MetaFailureKind.RateLimit)
                    {
                        var wait = MetaRules.RateWait(usage.Regain > TimeSpan.Zero ? usage.Regain : null, retryAfter, attempt);
                        _pace.NoteRateLimit(wait);
                        Console.Error.WriteLine("[Meta] limite em " + label + "; espera " + wait.ToString());
                        await _pace.DelayAsync(wait, cancellationToken);
                        continue;
                    }

                    throw new MetaPermanentException(Failure(label, status, failure));
                }
                catch (HttpRequestException ex)
                {
                    var wait = MetaRules.RateWait(null, null, attempt);
                    _pace.NoteRateLimit(wait);
                    Console.Error.WriteLine("[Meta] rede em " + label + "; espera " + wait.ToString() + ". " + ex.Message);
                    await _pace.DelayAsync(wait, cancellationToken);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    var wait = MetaRules.RateWait(null, null, attempt);
                    _pace.NoteRateLimit(wait);
                    Console.Error.WriteLine("[Meta] timeout em " + label + "; espera " + wait.ToString());
                    await _pace.DelayAsync(wait, cancellationToken);
                }
            }
            finally
            {
                if (heavy)
                    _pace.ReleaseHeavy();
            }
        }
    }

    private static string? Header(HttpResponseMessage response, string name)
        => response.Headers.TryGetValues(name, out var values) ? values.FirstOrDefault()
            : response.Content.Headers.TryGetValues(name, out var content) ? content.FirstOrDefault() : null;

    private static string Failure(string label, int status, MetaFailureInfo failure)
    {
        var message = ConnectionIds.Redact(failure.Message);
        if (message.Length > 240)
            message = message[..240];
        var code = failure.Code is int value ? " código " + value.ToString(System.Globalization.CultureInfo.InvariantCulture) : "";
        return "Meta " + label + " HTTP " + status.ToString(System.Globalization.CultureInfo.InvariantCulture) + code + (message.Length == 0 ? "" : ": " + message);
    }

    private static JsonElement Parse(string text, string label)
    {
        if (string.IsNullOrWhiteSpace(text))
            throw new MetaPermanentException("Meta " + label + " devolveu corpo vazio.");
        try
        {
            using var document = JsonDocument.Parse(text);
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            throw new MetaPermanentException("Meta " + label + " devolveu JSON inválido.");
        }
    }
}
