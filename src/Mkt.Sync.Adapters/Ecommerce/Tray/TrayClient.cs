using System.Globalization;
using System.Net;
using System.Text.Json;
using Mkt.Sync.Core.Ecommerce;
using Mkt.Sync.Core.Limits;

namespace Mkt.Sync.Adapters.Ecommerce.Tray;

internal sealed class TrayAuthException : InvalidOperationException
{
    public TrayAuthException(string message)
        : base(message)
    {
    }
}

/// <summary>
/// REST da web_api. O access token vai na query e não é renovado.
/// O teto local é 150 req/min por loja.
/// </summary>
internal sealed class TrayClient : IAsyncDisposable
{
    private readonly HttpClient _http;
    private readonly string _apiAddress;
    private readonly string _accessToken;
    private readonly DateTime? _accessExpiresAt;
    private readonly DateTime? _refreshExpiresAt;
    // Mesma janela de 150/min de antes: a rajada e a janela se esgotam juntas,
    // então o teto por minuto é idêntico ao do limitador anterior.
    private readonly RateGate _rate = new(new RateLimits(
        Capacity: TrayRules.RequestsPerMinute,
        RefillPerSecond: TrayRules.RequestsPerMinute / 60.0,
        MaxPerMinute: TrayRules.RequestsPerMinute));
    private int _requests;

    public TrayClient(
        HttpClient http,
        string apiAddress,
        string accessToken,
        DateTime? accessExpiresAt,
        DateTime? refreshExpiresAt)
    {
        _http = http;
        _apiAddress = TrayRules.NormalizeApiAddress(apiAddress)
            ?? throw new InvalidOperationException("api_address da Tray ausente.");
        _accessToken = accessToken.Trim();
        _accessExpiresAt = accessExpiresAt;
        _refreshExpiresAt = refreshExpiresAt;
        if (_accessToken.Length == 0)
            throw new InvalidOperationException("Access token da Tray ausente.");
    }

    public Task<JsonElement> OrdersPageAsync(string dateFilter, int page, CancellationToken cancellationToken)
        => GetAsync(TrayRules.OrdersPath(dateFilter, page), cancellationToken);

    public Task<JsonElement> CompleteAsync(string orderId, CancellationToken cancellationToken)
        => GetAsync(TrayRules.CompletePath(orderId), cancellationToken);

    /// <summary>Requisições gastas do orçamento diário da loja.</summary>
    public int RequestCount => Volatile.Read(ref _requests);

    public async ValueTask DisposeAsync()
    {
        _rate.Dispose();
        await ValueTask.CompletedTask;
    }

    private async Task<JsonElement> GetAsync(string path, CancellationToken cancellationToken)
    {
        var block = TrayRules.CallBlock(_accessExpiresAt, _refreshExpiresAt, DateTime.UtcNow);
        if (block is not null)
            throw new TrayAuthException(block);

        for (var attempt = 0; attempt < TrayRules.MaxRetries; attempt++)
        {
            try
            {
                if (Interlocked.Increment(ref _requests) > TrayRules.DailyRequestBudget)
                {
                    throw new InvalidOperationException(
                        "Orçamento diário da Tray esgotado nesta execução ("
                        + TrayRules.DailyRequestBudget.ToString(CultureInfo.InvariantCulture)
                        + " requisições). Retome o backfill em faixas menores.");
                }

                await _rate.AcquireAsync(cancellationToken);
                var exchanged = await ExchangeAsync(path, cancellationToken);
                NoteOutcome(exchanged.Status, exchanged.RetryAfter);
                if (exchanged.Status == HttpStatusCode.Unauthorized)
                    throw new TrayAuthException("A Tray recusou o access token (HTTP 401). O motor não renova o par de tokens.");

                if (IsSuccess(exchanged.Status))
                    return Parse(exchanged.Body);

                var tooMany = (int)exchanged.Status == 429;
                var retryable = exchanged.Status == HttpStatusCode.RequestTimeout || tooMany || (int)exchanged.Status >= 500;
                if (!retryable || attempt == TrayRules.MaxRetries - 1)
                    throw new InvalidOperationException("Tray respondeu HTTP " + (int)exchanged.Status + " em " + PathOnly(path) + "." + Suffix(exchanged.Body));

                await Task.Delay(TrayRules.RetryWait(tooMany, exchanged.RetryAfter, attempt), cancellationToken);
            }
            catch (Exception error) when (ShouldRetry(error, cancellationToken))
            {
                if (attempt == TrayRules.MaxRetries - 1)
                {
                    var aborted = error is OperationCanceledException && !cancellationToken.IsCancellationRequested;
                    throw new InvalidOperationException(
                        aborted ? "Tempo esgotado ao consultar a API da Tray." : "Falha ao contatar a Tray.",
                        error);
                }

                await Task.Delay(TrayRules.RetryWait(tooManyRequests: false, retryAfter: null, attempt), cancellationToken);
            }
        }

        throw new InvalidOperationException("Falha inesperada ao consultar a Tray.");
    }

    private void NoteOutcome(HttpStatusCode status, TimeSpan? retryAfter)
    {
        if (IsSuccess(status))
        {
            _rate.NoteSuccess();
            return;
        }

        if (retryAfter is { } retry && retry > TimeSpan.Zero)
            _rate.NoteThrottled(retry);
        else if ((int)status == 429)
            _rate.NoteThrottled(null);
    }

    private async Task<Exchange> ExchangeAsync(string path, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TrayRules.RequestTimeout);
        using var request = new HttpRequestMessage(HttpMethod.Get, TrayRules.RequestUri(_apiAddress, path, _accessToken));
        request.Headers.TryAddWithoutValidation("Accept", "application/json");
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        var body = await response.Content.ReadAsStringAsync(timeout.Token);
        return new Exchange(response.StatusCode, body, response.Headers.RetryAfter?.Delta);
    }

    private static JsonElement Parse(string body)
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

    private static string PathOnly(string path)
    {
        var query = path.IndexOf('?');
        return query < 0 ? path : path[..query];
    }

    private static string Suffix(string body)
    {
        if (body.Contains("access_token", StringComparison.OrdinalIgnoreCase))
            return "";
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

    private readonly record struct Exchange(HttpStatusCode Status, string Body, TimeSpan? RetryAfter);
}
