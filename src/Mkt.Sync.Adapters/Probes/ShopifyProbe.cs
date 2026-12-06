using Mkt.Sync.Core.Connections;

namespace Mkt.Sync.Adapters.Probes;

internal static class ShopifyProbe
{
    public const string ApiVersion = "2026-10";

    public static async Task<ConnectionCheck> Run(HttpClient http, ConnectionTarget target, CancellationToken cancellationToken)
    {
        var token = target.Field("accessToken");
        var domain = ConnectionIds.ShopifyDomain(target.Target);
        if (domain is null)
            return ProbeResults.Down(target, null, "Domínio Shopify inválido.");
        if (string.IsNullOrWhiteSpace(token))
            return ProbeResults.Down(target, null, "Admin API access token da Shopify ausente.");

        using var request = ProbeHeaders.Json(
            HttpMethod.Post,
            "https://" + domain + "/admin/api/" + ApiVersion + "/graphql.json",
            json: """{"query":"query { shop { id } }"}""");
        request.Headers.TryAddWithoutValidation("X-Shopify-Access-Token", token);
        var result = await ProbeHttp.SendAsync(http, request, cancellationToken);
        if (result.Status is < 200 or >= 300)
            return ProbeResults.FromHttp(target, result);

        var shopId = ProbeHttp.JsonString(result.Body, "data", "shop", "id");
        if (!string.IsNullOrWhiteSpace(shopId))
            return ProbeResults.Up(target, result.Status);

        var error = ProbeHttp.FirstArrayMessage(result.Body, "errors");
        return ProbeResults.Down(target, result.Status, error ?? "A Shopify não confirmou a loja.");
    }
}
