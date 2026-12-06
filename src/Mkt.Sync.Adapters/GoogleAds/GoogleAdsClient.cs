using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Mkt.Sync.Core.GoogleAds;
using Mkt.Sync.Core.Limits;

namespace Mkt.Sync.Adapters.GoogleAds;

/// <summary>
/// searchStream da v23. Cada chamada conta uma operação. 401 renova o access
/// token em memória. Cota esgotada encerra o processo em vez de insistir.
/// </summary>
public sealed class GoogleAdsClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly Func<bool, CancellationToken, Task<string>> _token;
    private readonly string _customerId;
    private readonly string? _loginCustomerId;
    private readonly string _developerToken;
    private readonly RateGate _rate;
    private readonly SemaphoreSlim _inflight = new(GoogleAdsRules.InFlight, GoogleAdsRules.InFlight);
    private readonly Lock _ops = new();
    private readonly int _budget;
    private int _operations;

    public GoogleAdsClient(
        HttpClient http,
        Func<bool, CancellationToken, Task<string>> token,
        string customerId,
        string? loginCustomerId,
        string developerToken,
        int budget = GoogleAdsRules.OpsBudget)
    {
        _http = http;
        _token = token;
        _customerId = customerId;
        _loginCustomerId = string.IsNullOrWhiteSpace(loginCustomerId) ? null : loginCustomerId;
        _developerToken = developerToken;
        _budget = budget;
        _rate = new RateGate(new RateLimits(GoogleAdsRules.InFlight, 5, 300));
    }

    public int Operations
    {
        get
        {
            lock (_ops)
                return _operations;
        }
    }

    public bool BudgetExhausted { get; private set; }

    public bool TryReserve(int count)
    {
        lock (_ops)
        {
            if (!GoogleAdsRules.Fits(_operations, count, _budget))
            {
                BudgetExhausted = true;
                return false;
            }

            _operations += count;
            return true;
        }
    }

    public async Task<IReadOnlyList<JsonElement>> SearchAsync(
        string query,
        string label,
        bool reserved,
        CancellationToken cancellationToken)
    {
        if (!reserved && !TryReserve(1))
            throw new GoogleAdsBudgetException(BudgetMessage());

        for (var attempt = 1; ; attempt++)
        {
            await _rate.AcquireAsync(cancellationToken);
            await _inflight.WaitAsync(cancellationToken);
            var holds = true;
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(GoogleAdsRules.RequestTimeout);
                using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint())
                {
                    Content = new StringContent(JsonSerializer.Serialize(new { query }), Encoding.UTF8, "application/json"),
                };
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await _token(false, cancellationToken));
                request.Headers.TryAddWithoutValidation("developer-token", _developerToken);
                if (_loginCustomerId is not null)
                    request.Headers.TryAddWithoutValidation("login-customer-id", _loginCustomerId);

                using var response = await _http.SendAsync(request, timeout.Token);
                var text = await response.Content.ReadAsStringAsync(timeout.Token);
                if (!response.IsSuccessStatusCode && IsQuota(text))
                    throw new GoogleAdsQuotaException(Failure(label, (int)response.StatusCode, text));

                if (response.StatusCode == HttpStatusCode.Unauthorized && attempt == 1)
                {
                    _inflight.Release();
                    holds = false;
                    await _token(true, cancellationToken);
                    if (!TryReserve(1))
                        throw new GoogleAdsBudgetException(BudgetMessage());
                    continue;
                }

                if (response.StatusCode == HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500)
                {
                    if (attempt >= GoogleAdsRules.MaxAttempts)
                        throw new InvalidOperationException(Failure(label, (int)response.StatusCode, text));
                    _rate.NoteThrottled(TimeSpan.FromSeconds(15 * attempt));
                    _inflight.Release();
                    holds = false;
                    if (!TryReserve(1))
                        throw new GoogleAdsBudgetException(BudgetMessage());
                    continue;
                }

                if (!response.IsSuccessStatusCode)
                    throw new InvalidOperationException(Failure(label, (int)response.StatusCode, text));

                _rate.NoteSuccess();
                return Parse(text, label);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && attempt < GoogleAdsRules.MaxAttempts)
            {
                _rate.NoteThrottled(TimeSpan.FromSeconds(15 * attempt));
                if (holds)
                {
                    _inflight.Release();
                    holds = false;
                }

                if (!TryReserve(1))
                    throw new GoogleAdsBudgetException(BudgetMessage());
            }
            finally
            {
                if (holds)
                    _inflight.Release();
            }
        }
    }

    public void Dispose()
    {
        _inflight.Dispose();
        _rate.Dispose();
    }

    private Uri Endpoint()
        => new("https://googleads.googleapis.com/v23/customers/" + _customerId + "/googleAds:searchStream");

    private string BudgetMessage()
        => "Orçamento local de " + _budget.ToString(System.Globalization.CultureInfo.InvariantCulture) + " operações esgotado.";

    private static bool IsQuota(string body)
        => body.Contains("RESOURCE_EXHAUSTED", StringComparison.Ordinal)
            || body.Contains("RESOURCE_TEMPORARILY_EXHAUSTED", StringComparison.Ordinal);

    private static string Failure(string label, int status, string body)
    {
        var message = body.Length > 300 ? body[..300] : body;
        return "Google Ads GAQL:" + label + " HTTP " + status.ToString(System.Globalization.CultureInfo.InvariantCulture) + ": " + message;
    }

    private static IReadOnlyList<JsonElement> Parse(string text, string label)
    {
        using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(text) ? "[]" : text);
        var root = document.RootElement;
        var batches = root.ValueKind == JsonValueKind.Array
            ? root.EnumerateArray().ToArray()
            : [root];
        var rows = new List<JsonElement>();
        var errors = new List<string>();
        foreach (var batch in batches)
        {
            if (batch.ValueKind != JsonValueKind.Object)
                continue;
            if (batch.TryGetProperty("error", out var error) && error.ValueKind is not JsonValueKind.Null and not JsonValueKind.Undefined)
                errors.Add(error.ValueKind == JsonValueKind.String ? error.GetString() ?? error.GetRawText() : error.GetRawText());
            if (!batch.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array)
                continue;
            foreach (var row in results.EnumerateArray())
                rows.Add(row.Clone());
        }

        if (errors.Count > 0)
            throw new InvalidOperationException("Google Ads GAQL:" + label + " searchStream com erro: " + string.Join(" | ", errors));
        return rows;
    }
}
