using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using Mkt.Sync.Core.Ecommerce;
using Mkt.Sync.Core.Limits;

namespace Mkt.Sync.Adapters.Ecommerce.Uappi;

internal enum UappiCallKind
{
    List,
    Detail,
}

/// <summary>
/// Um JWT por processo. POST /v2/auth revoga o token anterior da loja.
/// </summary>
internal sealed class UappiClient : IAsyncDisposable
{
    private readonly HttpClient _http;
    private readonly string _baseUrl;
    private readonly string _apiKey;
    private readonly string _secretKey;
    private readonly string _appToken;
    private readonly SemaphoreSlim _auth = new(1, 1);
    private readonly RateGate _listRate = new(new RateLimits(
        Capacity: UappiRules.ListBurst,
        RefillPerSecond: UappiRules.ListRequestsPerMinute / 60.0,
        MaxPerMinute: UappiRules.ListRequestsPerMinute));
    private readonly RateGate _detailRate = new(new RateLimits(
        Capacity: UappiRules.DetailBurst,
        RefillPerSecond: UappiRules.DetailRequestsPerMinute / 60.0,
        MaxPerMinute: UappiRules.DetailRequestsPerMinute));
    private readonly ConcurrentDictionary<string, string?> _productUrls = new(StringComparer.Ordinal);
    private string? _token;
    private DateTime _expiresAt;
    private int _generation;

    public UappiClient(HttpClient http, string apiBase, string apiKey, string secretKey, string appToken)
    {
        _http = http;
        _baseUrl = apiBase.TrimEnd('/');
        _apiKey = apiKey;
        _secretKey = secretKey;
        _appToken = appToken;
    }

    public async Task<JsonElement> GetAsync(string path, UappiCallKind kind, CancellationToken cancellationToken)
    {
        var refreshed = false;
        for (var attempt = 0; attempt < UappiRules.MaxRetries; attempt++)
        {
            try
            {
                var rate = RateFor(kind);
                await rate.AcquireAsync(cancellationToken);
                var (token, generation) = await TokenAsync(force: false, usedGeneration: 0, cancellationToken);
                var (status, body, retryAfter) = await ExchangeAsync(HttpMethod.Get, path, token, json: null, cancellationToken);
                NoteOutcome(rate, status, retryAfter);
                if (status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                {
                    if (!refreshed)
                    {
                        refreshed = true;
                        await TokenAsync(force: true, generation, cancellationToken);
                        continue;
                    }

                    throw new InvalidOperationException(
                        "Credenciais Uappi inválidas ou sem permissão (HTTP " + (int)status + ")." + Suffix(body));
                }

                if (IsSuccess(status))
                    return ParseJson(body);

                var retryable = status == HttpStatusCode.RequestTimeout || (int)status == 429 || (int)status >= 500;
                if (!retryable || attempt == UappiRules.MaxRetries - 1)
                    throw new InvalidOperationException("Uappi respondeu HTTP " + (int)status + " para " + path + "." + Suffix(body));

                await Task.Delay(UappiRules.RetryWait((int)status == 429, retryAfter, attempt), cancellationToken);
            }
            catch (Exception error) when (ShouldRetry(error, cancellationToken))
            {
                if (attempt == UappiRules.MaxRetries - 1)
                {
                    var aborted = error is OperationCanceledException;
                    throw new InvalidOperationException(
                        aborted ? "Tempo esgotado ao consultar a API da Uappi." : "Falha ao contatar a Uappi: " + error.Message,
                        error);
                }

                await Task.Delay(UappiRules.RetryWait(tooManyRequests: false, retryAfter: null, attempt), cancellationToken);
            }
        }

        throw new InvalidOperationException("Falha inesperada ao consultar a Uappi.");
    }

    public bool TryProductUrl(string productId, out string? url)
    {
        var id = productId.Trim();
        return _productUrls.TryGetValue(_baseUrl + "|" + _apiKey + "|" + id, out url);
    }

    public async Task<string?> ProductUrlAsync(string productId, CancellationToken cancellationToken)
    {
        var id = productId.Trim();
        if (!UappiRules.IsCatalogProductId(id))
            return null;

        var key = _baseUrl + "|" + _apiKey + "|" + id;
        if (_productUrls.TryGetValue(key, out var cached))
            return cached;

        string? url = null;
        try
        {
            var body = await GetAsync(
                "/v2/products/" + Uri.EscapeDataString(id) + "?identificador=id",
                UappiCallKind.Detail,
                cancellationToken);
            url = CatalogUrl(body);
        }
        catch (InvalidOperationException)
        {
            url = null;
        }

        _productUrls[key] = url;
        return url;
    }

    public static string? CatalogUrl(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object)
            return null;

        var values = new List<string?>
        {
            UappiJson.AsString(UappiJson.Child(body, "url")),
            UappiJson.AsString(UappiJson.Child(body, "urlProduto")),
            UappiJson.AsString(UappiJson.Child(body, "link")),
            UappiJson.AsString(UappiJson.Child(body, "linkProduto")),
        };
        foreach (var name in new[] { "produto", "data", "product" })
        {
            var nested = UappiJson.Object(body, name);
            if (nested is null)
                continue;
            values.Add(UappiJson.AsString(UappiJson.Child(nested, "url")));
            values.Add(UappiJson.AsString(UappiJson.Child(nested, "urlProduto")));
            values.Add(UappiJson.AsString(UappiJson.Child(nested, "link")));
            values.Add(UappiJson.AsString(UappiJson.Child(nested, "linkProduto")));
        }

        return UappiRules.FirstStorefrontUrl(values);
    }

    public async ValueTask DisposeAsync()
    {
        _auth.Dispose();
        _listRate.Dispose();
        _detailRate.Dispose();
        await ValueTask.CompletedTask;
    }

    private async Task<(string Token, int Generation)> TokenAsync(bool force, int usedGeneration, CancellationToken cancellationToken)
    {
        await _auth.WaitAsync(cancellationToken);
        try
        {
            if (!force && IsValid)
                return (_token!, _generation);
            if (force && _generation != usedGeneration && IsValid)
                return (_token!, _generation);

            var token = await RequestTokenAsync(cancellationToken);
            _token = token;
            _expiresAt = DateTime.UtcNow.Add(UappiRules.TokenTtl);
            _generation++;
            return (_token, _generation);
        }
        finally
        {
            _auth.Release();
        }
    }

    private bool IsValid => _token is not null && _expiresAt > DateTime.UtcNow;

    private async Task<string> RequestTokenAsync(CancellationToken cancellationToken)
    {
        var json = JsonSerializer.Serialize(new { apiKey = _apiKey, secretKey = _secretKey });
        var (status, body, _) = await ExchangeAsync(HttpMethod.Post, "/v2/auth", token: null, json, cancellationToken);
        if (!IsSuccess(status))
            throw new InvalidOperationException("Falha ao autenticar na Uappi (HTTP " + (int)status + ")." + Suffix(body));

        var payload = ParseJson(body);
        if (payload.ValueKind == JsonValueKind.String)
        {
            var plain = payload.GetString()?.Trim();
            if (!string.IsNullOrEmpty(plain))
                return plain;
        }

        var token = UappiJson.AsString(UappiJson.Child(payload, "token"))
            ?? UappiJson.AsString(UappiJson.Child(payload, "accessToken"))
            ?? UappiJson.AsString(UappiJson.Child(payload, "access_token"))
            ?? UappiJson.AsString(UappiJson.Child(payload, "jwt"))
            ?? UappiJson.FirstString(UappiJson.Object(payload, "data"), "token", "accessToken");
        if (string.IsNullOrWhiteSpace(token))
            throw new InvalidOperationException("Resposta de autenticação da Uappi não trouxe um token reconhecível.");
        return token;
    }

    private async Task<(HttpStatusCode Status, string Body, TimeSpan? RetryAfter)> ExchangeAsync(
        HttpMethod method,
        string path,
        string? token,
        string? json,
        CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(UappiRules.RequestTimeout);
        using var request = new HttpRequestMessage(method, _baseUrl + path);
        request.Headers.TryAddWithoutValidation("Accept", "application/json");
        request.Headers.TryAddWithoutValidation("App-Token", _appToken);
        if (token is not null)
            request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);
        if (json is not null)
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");

        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        var body = await response.Content.ReadAsStringAsync(timeout.Token);
        return (response.StatusCode, body, response.Headers.RetryAfter?.Delta);
    }

    private RateGate RateFor(UappiCallKind kind)
        => kind == UappiCallKind.Detail ? _detailRate : _listRate;

    private static void NoteOutcome(RateGate rate, HttpStatusCode status, TimeSpan? retryAfter)
    {
        if (IsSuccess(status))
        {
            rate.NoteSuccess();
            return;
        }

        if (retryAfter is { } retry && retry > TimeSpan.Zero)
            rate.NoteThrottled(retry);
        else if ((int)status == 429)
            rate.NoteThrottled(null);
    }

    /// <summary>
    /// Corpo malformado vira <c>null</c> em vez de subir como exceção: antes o
    /// <c>JsonException</c> caía no catch de retentativa e o mesmo corpo quebrado
    /// era buscado seis vezes.
    /// </summary>
    private static JsonElement ParseJson(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(body) ? "null" : body);
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            using var document = JsonDocument.Parse("null");
            return document.RootElement.Clone();
        }
    }

    private static bool IsSuccess(HttpStatusCode status) => (int)status is >= 200 and <= 299;

    private static string Suffix(string body)
    {
        var text = body.Trim();
        if (text.Length == 0)
            return "";
        return " " + (text.Length <= 300 ? text : text[..300]);
    }

    private static bool ShouldRetry(Exception error, CancellationToken cancellationToken)
    {
        if (error is InvalidOperationException)
            return false;
        if (error is OperationCanceledException && cancellationToken.IsCancellationRequested)
            return false;
        return true;
    }
}
