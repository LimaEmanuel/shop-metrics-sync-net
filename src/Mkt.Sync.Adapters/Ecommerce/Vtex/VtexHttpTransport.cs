using System.Net;
using System.Text.Json;

namespace Mkt.Sync.Adapters.Ecommerce.Vtex;

internal interface IVtexTransport
{
    Task<JsonElement> GetAsync(string path, CancellationToken cancellationToken);

    /// <summary>
    /// Lê a resposta e projeta dentro do escopo do <c>JsonDocument</c>, sem clonar.
    /// A listagem só precisa de <c>orderId</c> e <c>paging.pages</c>; clonar o
    /// documento inteiro para descartá-lo era cópia profunda pura.
    /// </summary>
    Task<T> GetAsync<T>(string path, Func<JsonElement, T> project, CancellationToken cancellationToken);

    Task<JsonElement?> TryGetOnceAsync(string path, TimeSpan timeout, CancellationToken cancellationToken);
}

internal sealed class VtexHttpTransport : IVtexTransport
{
    public const int MaxRetries = 6;
    public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(40);

    private readonly HttpClient _http;
    private readonly string _baseUrl;
    private readonly string _appKey;
    private readonly string _appToken;

    public VtexHttpTransport(HttpClient http, string baseUrl, string appKey, string appToken)
    {
        _http = http;
        _baseUrl = baseUrl.TrimEnd('/');
        _appKey = appKey;
        _appToken = appToken;
    }

    public Task<JsonElement> GetAsync(string path, CancellationToken cancellationToken)
        => GetAsync(path, static element => element.Clone(), cancellationToken);

    public async Task<T> GetAsync<T>(string path, Func<JsonElement, T> project, CancellationToken cancellationToken)
    {
        var url = _baseUrl + path;
        for (var attempt = 0; attempt < MaxRetries; attempt++)
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(RequestTimeout);
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.TryAddWithoutValidation("Accept", "application/json");
                request.Headers.TryAddWithoutValidation("X-VTEX-API-AppKey", _appKey);
                request.Headers.TryAddWithoutValidation("X-VTEX-API-AppToken", _appToken);
                using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                if (response.IsSuccessStatusCode)
                    return await ReadJson(response, project, cancellationToken);

                if (response.StatusCode == HttpStatusCode.NotFound)
                    return project(Empty());

                var retryable = response.StatusCode is HttpStatusCode.RequestTimeout
                    or HttpStatusCode.Conflict
                    or (HttpStatusCode)425
                    or HttpStatusCode.TooManyRequests
                    or >= HttpStatusCode.InternalServerError;

                if (!retryable || attempt == MaxRetries - 1)
                    throw new InvalidOperationException($"VTEX respondeu {(int)response.StatusCode} para {path}");

                var retryAfter = response.Headers.RetryAfter?.Delta;
                var delay = retryAfter is { } delta
                    ? TimeSpan.FromMilliseconds(Math.Max(delta.TotalMilliseconds, 1000))
                    : response.StatusCode == HttpStatusCode.TooManyRequests
                        ? TimeSpan.FromMilliseconds(3_000 * Math.Pow(2, attempt))
                        : TimeSpan.FromMilliseconds(400 * Math.Pow(2, attempt));
                await Task.Delay(delay, cancellationToken);
                continue;
            }
            catch (Exception error) when (error is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                if (attempt == MaxRetries - 1)
                {
                    var aborted = error is OperationCanceledException;
                    throw new InvalidOperationException(
                        aborted ? $"Tempo esgotado ao consultar {path}" : error.Message,
                        error);
                }
            }

            await Task.Delay(TimeSpan.FromMilliseconds(500 * Math.Pow(2, attempt)), cancellationToken);
        }

        throw new InvalidOperationException($"Falha inesperada ao consultar {path}");
    }

    public async Task<JsonElement?> TryGetOnceAsync(string path, TimeSpan timeout, CancellationToken cancellationToken)
    {
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(timeout);
            using var request = new HttpRequestMessage(HttpMethod.Get, _baseUrl + path);
            request.Headers.TryAddWithoutValidation("Accept", "application/json");
            request.Headers.TryAddWithoutValidation("X-VTEX-API-AppKey", _appKey);
            request.Headers.TryAddWithoutValidation("X-VTEX-API-AppToken", _appToken);
            using var response = await _http.SendAsync(request, limit.Token);
            if (!response.IsSuccessStatusCode)
                return null;
            return await ReadJson(response, static element => element.Clone(), cancellationToken);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private static async Task<T> ReadJson<T>(
        HttpResponseMessage response,
        Func<JsonElement, T> project,
        CancellationToken cancellationToken)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        return project(document.RootElement);
    }

    private static JsonElement Empty()
    {
        using var document = JsonDocument.Parse("{}");
        return document.RootElement.Clone();
    }
}
