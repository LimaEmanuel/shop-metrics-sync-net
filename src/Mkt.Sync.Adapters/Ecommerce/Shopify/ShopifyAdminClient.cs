using System.Net;
using System.Text;
using System.Text.Json;
using Mkt.Sync.Adapters.Probes;
using Mkt.Sync.Core.Ecommerce;

namespace Mkt.Sync.Adapters.Ecommerce.Shopify;

internal sealed class ShopifyGraphqlException : Exception
{
    public int? Status { get; }

    public ShopifyGraphqlException(string message, int? status = null)
        : base(ConnectionIds.Redact(message))
    {
        Status = status;
    }
}

internal sealed class ShopifyAdminClient
{
    public const int MaxRetries = 6;
    public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(30);

    private readonly HttpClient _http;
    private readonly string _url;
    private readonly string _accessToken;
    private readonly ShopifyPointsBudget _budget = new();

    public ShopifyAdminClient(HttpClient http, string domain, string accessToken)
    {
        var host = ConnectionIds.ShopifyDomain(domain)
            ?? throw new InvalidOperationException("Domínio Shopify inválido. Use o formato loja.myshopify.com.");
        _http = http;
        _url = "https://" + host + "/admin/api/" + ShopifyProbe.ApiVersion + "/graphql.json";
        _accessToken = accessToken;
    }

    public async Task<JsonElement> QueryAsync(string query, object? variables, CancellationToken cancellationToken)
    {
        var body = JsonSerializer.Serialize(new { query, variables });
        for (var attempt = 0; attempt < MaxRetries; attempt++)
        {
            try
            {
                await _budget.WaitAsync(cancellationToken);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(RequestTimeout);
                using var request = new HttpRequestMessage(HttpMethod.Post, _url);
                request.Headers.TryAddWithoutValidation("Accept", "application/json");
                request.Headers.TryAddWithoutValidation("X-Shopify-Access-Token", _accessToken);
                request.Content = new StringContent(body, Encoding.UTF8, "application/json");
                using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                var text = await response.Content.ReadAsStringAsync(timeout.Token);

                if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                {
                    throw new ShopifyGraphqlException(
                        "Credenciais Shopify inválidas ou sem permissão (HTTP " + (int)response.StatusCode + ").",
                        (int)response.StatusCode);
                }

                if (response.StatusCode == HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500)
                {
                    if (attempt == MaxRetries - 1)
                    {
                        throw new ShopifyGraphqlException(
                            "Shopify respondeu HTTP " + (int)response.StatusCode + ": " + Trim(text),
                            (int)response.StatusCode);
                    }

                    await Task.Delay(ShopifyRules.HttpRetryWait(response.Headers.RetryAfter?.Delta, attempt), cancellationToken);
                    continue;
                }

                JsonDocument? document;
                try
                {
                    document = string.IsNullOrWhiteSpace(text) ? null : JsonDocument.Parse(text);
                }
                catch (JsonException)
                {
                    document = null;
                }

                if (document is null)
                {
                    throw new ShopifyGraphqlException(
                        "Resposta inválida da Shopify (" + (int)response.StatusCode + ").",
                        (int)response.StatusCode);
                }

                using (document)
                {
                    var root = document.RootElement;
                    var errors = ReadErrors(root);
                    if (errors.Count > 0)
                    {
                        if (errors.Any(error => ShopifyRules.IsThrottled(error.Code, error.Message)) && attempt < MaxRetries - 1)
                        {
                            var (rate, cost) = ReadCost(root);
                            await Task.Delay(ShopifyRules.ThrottleWait(rate, cost, attempt), cancellationToken);
                            continue;
                        }

                        throw new ShopifyGraphqlException(
                            "Shopify GraphQL: " + string.Join("; ", errors.Select(error => error.Message)),
                            (int)response.StatusCode);
                    }

                    if (!root.TryGetProperty("data", out var data) || data.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
                    {
                        throw new ShopifyGraphqlException(
                            "A Shopify devolveu uma resposta sem `data`.",
                            (int)response.StatusCode);
                    }

                    NoteBudget(root);
                    return data.Clone();
                }
            }
            catch (ShopifyGraphqlException)
            {
                throw;
            }
            catch (Exception error) when (error is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                if (attempt == MaxRetries - 1)
                {
                    var aborted = error is OperationCanceledException;
                    throw new ShopifyGraphqlException(
                        aborted
                            ? "Tempo esgotado ao consultar a Admin API da Shopify."
                            : "Falha ao contatar a Shopify: " + error.Message);
                }

                await Task.Delay(TimeSpan.FromMilliseconds(500 * Math.Pow(2, attempt)), cancellationToken);
            }
        }

        throw new ShopifyGraphqlException("Falha inesperada ao consultar a Shopify.");
    }

    private static List<(string Message, string? Code)> ReadErrors(JsonElement root)
    {
        var errors = new List<(string Message, string? Code)>();
        if (!root.TryGetProperty("errors", out var list) || list.ValueKind != JsonValueKind.Array)
            return errors;

        foreach (var error in list.EnumerateArray())
        {
            var message = ShopifyJson.AsString(ShopifyJson.Child(error, "message")) ?? "Erro GraphQL da Shopify.";
            string? code = null;
            var extensions = ShopifyJson.Child(error, "extensions");
            if (extensions is not null && extensions.Value.TryGetProperty("code", out var codeElement))
                code = ShopifyJson.AsString(codeElement);
            errors.Add((message, code));
        }

        return errors;
    }

    private void NoteBudget(JsonElement root)
    {
        var cost = ShopifyJson.Child(ShopifyJson.Child(root, "extensions"), "cost");
        if (cost is null)
            return;
        var throttle = ShopifyJson.Child(cost, "throttleStatus");
        _budget.Note(
            Decimal(ShopifyJson.Child(throttle, "currentlyAvailable")),
            Decimal(ShopifyJson.Child(throttle, "restoreRate")),
            Decimal(ShopifyJson.Child(throttle, "maximumAvailable")),
            Decimal(ShopifyJson.Child(cost, "actualQueryCost"))
                ?? Decimal(ShopifyJson.Child(cost, "requestedQueryCost")));
    }

    private static (double? RestoreRate, double? RequestedCost) ReadCost(JsonElement root)
    {
        var cost = ShopifyJson.Child(ShopifyJson.Child(root, "extensions"), "cost");
        var throttle = ShopifyJson.Child(cost, "throttleStatus");
        return (
            Decimal(ShopifyJson.Child(throttle, "restoreRate")),
            Decimal(ShopifyJson.Child(cost, "requestedQueryCost")));
    }

    private static double? Decimal(JsonElement? element)
    {
        var value = ShopifyJson.AsDecimal(element);
        return value is null ? null : (double)value.Value;
    }

    private static string Trim(string text) => text.Length <= 500 ? text : text[..500];
}
