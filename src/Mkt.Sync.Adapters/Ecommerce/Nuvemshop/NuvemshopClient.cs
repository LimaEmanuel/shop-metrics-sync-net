using System.Globalization;
using System.Net;
using System.Text.Json;
using Mkt.Sync.Core.Ecommerce;
using Mkt.Sync.Core.Limits;

namespace Mkt.Sync.Adapters.Ecommerce.Nuvemshop;

internal readonly record struct NuvemshopResponse(JsonElement Body, string? NextUrl);

/// <summary>
/// REST v1. O token não rotaciona. O balde de 40, com recarga de 2/s, é da loja.
/// </summary>
internal sealed class NuvemshopClient : IAsyncDisposable
{
    private readonly HttpClient _http;
    private readonly string _baseUrl;
    private readonly string _token;
    private readonly string _userAgent;
    private readonly RateGate _rate = new(new RateLimits(
        Capacity: NuvemshopRules.BucketCapacity,
        RefillPerSecond: NuvemshopRules.RefillPerSecond));

    public NuvemshopClient(HttpClient http, string baseUrl, string token, string userAgent)
    {
        _http = http;
        _baseUrl = baseUrl.TrimEnd('/');
        _token = token.Trim();
        _userAgent = string.IsNullOrWhiteSpace(userAgent) ? NuvemshopRules.DefaultUserAgent : userAgent.Trim();
        if (_token.Length == 0)
            throw new InvalidOperationException("Access token da Nuvemshop ausente.");
        if (_baseUrl.Length == 0)
            throw new InvalidOperationException("Base da API Nuvemshop ausente.");
    }

    public async Task<NuvemshopResponse> GetAsync(string path, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < NuvemshopRules.MaxRetries; attempt++)
        {
            try
            {
                await _rate.AcquireAsync(cancellationToken);
                var exchanged = await ExchangeAsync(path, cancellationToken);
                NoteBudget(exchanged);

                if (exchanged.Status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                {
                    throw new InvalidOperationException(
                        "Credenciais Nuvemshop inválidas ou sem permissão (HTTP " + (int)exchanged.Status + ")." + Suffix(exchanged.Body));
                }

                if (IsSuccess(exchanged.Status))
                {
                    _rate.NoteSuccess();
                    return new NuvemshopResponse(ParseJson(exchanged.Body), exchanged.NextUrl);
                }

                var tooMany = (int)exchanged.Status == 429;
                var retryable = exchanged.Status == HttpStatusCode.RequestTimeout || tooMany || (int)exchanged.Status >= 500;
                if (!retryable || attempt == NuvemshopRules.MaxRetries - 1)
                {
                    throw new InvalidOperationException(
                        "Nuvemshop respondeu HTTP " + (int)exchanged.Status + "." + Suffix(exchanged.Body));
                }

                await Task.Delay(NuvemshopRules.RetryWait(tooMany, exchanged.RetryAfter, attempt), cancellationToken);
            }
            catch (Exception error) when (ShouldRetry(error, cancellationToken))
            {
                if (attempt == NuvemshopRules.MaxRetries - 1)
                {
                    var aborted = error is OperationCanceledException;
                    throw new InvalidOperationException(
                        aborted
                            ? "Tempo esgotado ao consultar a API da Nuvemshop."
                            : "Falha ao contatar a Nuvemshop: " + error.Message,
                        error);
                }

                await Task.Delay(NuvemshopRules.RetryWait(tooManyRequests: false, retryAfter: null, attempt), cancellationToken);
            }
        }

        throw new InvalidOperationException("Falha inesperada ao consultar a Nuvemshop.");
    }

    public async ValueTask DisposeAsync()
    {
        _rate.Dispose();
        await ValueTask.CompletedTask;
    }

    /// <summary>
    /// A Nuvemshop publica o estado do balde em <c>x-rate-limit-remaining</c> e
    /// <c>x-rate-limit-reset</c>. O gate só aperta com isso, nunca afrouxa.
    /// </summary>
    private void NoteBudget(Exchange exchanged)
    {
        var reset = exchanged.ResetMilliseconds is int ms && ms > 0
            ? TimeSpan.FromMilliseconds(ms)
            : (TimeSpan?)null;
        _rate.NoteBudget(exchanged.Remaining, reset);

        if (IsSuccess(exchanged.Status))
            return;

        if (exchanged.RetryAfter is { } retry && retry > TimeSpan.Zero)
            _rate.NoteThrottled(retry);
        else if ((int)exchanged.Status == 429)
            _rate.NoteThrottled(null);
    }

    private async Task<Exchange> ExchangeAsync(string path, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(NuvemshopRules.RequestTimeout);
        var url = path.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? path : _baseUrl + path;
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("Accept", "application/json");
        request.Headers.TryAddWithoutValidation("Authentication", "bearer " + _token);
        request.Headers.TryAddWithoutValidation("User-Agent", _userAgent);
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        var body = await response.Content.ReadAsStringAsync(timeout.Token);
        return new Exchange(
            response.StatusCode,
            body,
            response.Headers.RetryAfter?.Delta,
            NuvemshopRules.ParseNextLink(Header(response, "Link")),
            HeaderInt(response, "x-rate-limit-remaining"),
            HeaderInt(response, "x-rate-limit-reset"));
    }

    private static string? Header(HttpResponseMessage response, string name)
    {
        if (response.Headers.TryGetValues(name, out var values))
            return string.Join(", ", values);
        if (response.Content.Headers.TryGetValues(name, out values))
            return string.Join(", ", values);
        return null;
    }

    private static int? HeaderInt(HttpResponseMessage response, string name)
    {
        var raw = Header(response, name);
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var integer))
            return integer;
        if (double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
            return (int)Math.Truncate(number);
        return null;
    }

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

    private readonly record struct Exchange(
        HttpStatusCode Status,
        string Body,
        TimeSpan? RetryAfter,
        string? NextUrl,
        int? Remaining,
        int? ResetMilliseconds);
}
