using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Mkt.Sync.Core.Merchant;

namespace Mkt.Sync.Adapters.Merchant;

/// <summary>
/// Merchant API v1. Relatórios em reports/v1 e saúde do feed em issueresolution/v1.
/// 401 renova o access token, exceto quando o GCP não está registrado na conta.
/// </summary>
public sealed class MerchantClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly Func<bool, CancellationToken, Task<string>> _token;
    private readonly string _merchantId;
    private readonly SemaphoreSlim _gate = new(MerchantRules.InFlight, MerchantRules.InFlight);

    public MerchantClient(HttpClient http, Func<bool, CancellationToken, Task<string>> token, string merchantId)
    {
        _http = http;
        _token = token;
        _merchantId = merchantId.Trim();
    }

    public async Task<IReadOnlyList<MerchantMetricRow>> TotalsAsync(string from, string to, CancellationToken cancellationToken)
    {
        var results = await SearchAsync(
            "performance",
            MerchantRules.PerformanceQuery(from, to, products: false),
            MerchantRules.PageSize,
            MerchantRules.MaxPages,
            failIfMore: true,
            cancellationToken);
        return MerchantRules.ParseTotals(results);
    }

    public async Task<IReadOnlyList<MerchantProductRow>> ProductsAsync(string from, string to, CancellationToken cancellationToken)
    {
        var results = await SearchAsync(
            "produtos",
            MerchantRules.PerformanceQuery(from, to, products: true),
            MerchantRules.PageSize,
            MerchantRules.MaxPages,
            failIfMore: true,
            cancellationToken);
        return MerchantRules.ParseProducts(results);
    }

    public async Task<IReadOnlyList<MerchantPriceRow>> PricesAsync(CancellationToken cancellationToken)
    {
        var results = await SearchAsync(
            "preço",
            MerchantRules.PriceQuery(),
            MerchantRules.PageSize,
            MerchantRules.MaxPages,
            failIfMore: true,
            cancellationToken);
        return MerchantRules.ParsePrices(results);
    }

    public async Task<IReadOnlyList<MerchantBestSellerRow>> BestSellersAsync(CancellationToken cancellationToken)
    {
        var results = await SearchAsync(
            "best sellers",
            MerchantRules.BestSellersQuery(),
            MerchantRules.BestSellerPageSize,
            maxPages: 1,
            failIfMore: false,
            cancellationToken);
        return MerchantRules.ParseBestSellers(results);
    }

    public async Task<MerchantFeedHealth> FeedHealthAsync(CancellationToken cancellationToken)
    {
        var statuses = await AggregateAsync(cancellationToken);
        var samples = await SearchAsync(
            "issues",
            MerchantRules.DisapprovedProductsQuery(),
            MerchantRules.SamplePageSize,
            maxPages: 1,
            failIfMore: false,
            cancellationToken);
        return MerchantRules.BuildFeedHealth(statuses, samples);
    }

    public void Dispose() => _gate.Dispose();

    private async Task<JsonElement> AggregateAsync(CancellationToken cancellationToken)
    {
        var rows = new List<JsonElement>();
        string? pageToken = null;
        for (var page = 0; page < 10; page++)
        {
            var url = "https://merchantapi.googleapis.com/issueresolution/v1/accounts/"
                + Uri.EscapeDataString(_merchantId)
                + "/aggregateProductStatuses?pageSize=250";
            if (!string.IsNullOrEmpty(pageToken))
                url += "&pageToken=" + Uri.EscapeDataString(pageToken);

            using var document = await SendAsync(HttpMethod.Get, url, null, cancellationToken);
            if (document.RootElement.TryGetProperty("aggregateProductStatuses", out var statuses) && statuses.ValueKind == JsonValueKind.Array)
            {
                foreach (var status in statuses.EnumerateArray())
                    rows.Add(status.Clone());
            }

            pageToken = document.RootElement.TryGetProperty("nextPageToken", out var token) && token.ValueKind == JsonValueKind.String
                ? token.GetString()
                : null;
            if (string.IsNullOrEmpty(pageToken))
                return ArrayOf(rows);
        }

        throw new MerchantPageCapException("saúde do feed");
    }

    private async Task<JsonElement> SearchAsync(
        string label,
        string query,
        int pageSize,
        int maxPages,
        bool failIfMore,
        CancellationToken cancellationToken)
    {
        var rows = new List<JsonElement>();
        string? pageToken = null;
        for (var page = 0; page < maxPages; page++)
        {
            var body = new Dictionary<string, object?>
            {
                ["query"] = query,
                ["pageSize"] = pageSize,
            };
            if (!string.IsNullOrEmpty(pageToken))
                body["pageToken"] = pageToken;

            var url = "https://merchantapi.googleapis.com/reports/v1/accounts/"
                + Uri.EscapeDataString(_merchantId)
                + "/reports:search";
            using var document = await SendAsync(HttpMethod.Post, url, JsonSerializer.Serialize(body), cancellationToken);
            if (document.RootElement.TryGetProperty("results", out var results) && results.ValueKind == JsonValueKind.Array)
            {
                foreach (var row in results.EnumerateArray())
                    rows.Add(row.Clone());
            }

            pageToken = document.RootElement.TryGetProperty("nextPageToken", out var token) && token.ValueKind == JsonValueKind.String
                ? token.GetString()
                : null;
            if (string.IsNullOrEmpty(pageToken))
                return ArrayOf(rows);
        }

        if (failIfMore)
            throw new MerchantPageCapException(label);
        return ArrayOf(rows);
    }

    private async Task<JsonDocument> SendAsync(HttpMethod method, string url, string? body, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            await _gate.WaitAsync(cancellationToken);
            var holds = true;
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(MerchantRules.RequestTimeout);
                using var request = new HttpRequestMessage(method, url);
                if (body is not null)
                    request.Content = new StringContent(body, Encoding.UTF8, "application/json");
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await _token(false, cancellationToken));
                using var response = await _http.SendAsync(request, timeout.Token);
                var text = await response.Content.ReadAsStringAsync(timeout.Token);
                var message = Failure((int)response.StatusCode, text);
                if (MerchantRules.IsGcpNotRegistered(message))
                    throw new MerchantGcpNotRegisteredException(message);

                if (response.StatusCode == HttpStatusCode.Unauthorized && attempt == 1)
                {
                    _gate.Release();
                    holds = false;
                    await _token(true, cancellationToken);
                    continue;
                }

                if (response.StatusCode == HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500)
                {
                    if (attempt >= MerchantRules.MaxAttempts)
                        throw new InvalidOperationException(message);
                    _gate.Release();
                    holds = false;
                    await Task.Delay(TimeSpan.FromSeconds(15 * attempt), cancellationToken);
                    continue;
                }

                if (!response.IsSuccessStatusCode)
                    throw new InvalidOperationException(message);

                return JsonDocument.Parse(string.IsNullOrWhiteSpace(text) ? "{}" : text);
            }
            catch (MerchantGcpNotRegisteredException)
            {
                throw;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && attempt < MerchantRules.MaxAttempts)
            {
                _gate.Release();
                holds = false;
                await Task.Delay(TimeSpan.FromSeconds(15 * attempt), cancellationToken);
            }
            finally
            {
                if (holds)
                    _gate.Release();
            }
        }
    }

    private static JsonElement ArrayOf(IReadOnlyList<JsonElement> rows)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartArray();
            foreach (var row in rows)
                row.WriteTo(writer);
            writer.WriteEndArray();
        }

        stream.Position = 0;
        using var document = JsonDocument.Parse(stream);
        return document.RootElement.Clone();
    }

    private static string Failure(int status, string body)
    {
        try
        {
            using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(body) ? "{}" : body);
            if (document.RootElement.TryGetProperty("error", out var error)
                && error.TryGetProperty("message", out var message)
                && message.ValueKind == JsonValueKind.String)
            {
                var text = message.GetString() ?? "";
                return text.Length == 0 ? status.ToString() : text;
            }
        }
        catch (JsonException)
        {
        }

        var trimmed = body.Trim();
        if (trimmed.Length > 500)
            trimmed = trimmed[..500];
        return trimmed.Length == 0 ? status.ToString() : status + " " + trimmed;
    }
}
