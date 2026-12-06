using System.Text.Json;

namespace Mkt.Sync.Adapters.Probes;

internal static class UappiProbe
{
    public static async Task<ConnectionCheck> Run(HttpClient http, ConnectionTarget target, CancellationToken cancellationToken)
    {
        var apiBase = target.Field("apiBase");
        var apiKey = target.Field("apiKey");
        var secretKey = target.Field("secretKey");
        if (string.IsNullOrWhiteSpace(apiBase))
            return ProbeResults.Down(target, null, "URL base da API Uappi ausente.");
        if (string.IsNullOrWhiteSpace(apiKey) || string.IsNullOrWhiteSpace(secretKey))
            return ProbeResults.Down(target, null, "apiKey ou secretKey da Uappi ausente.");

        var baseUrl = apiBase.TrimEnd('/');
        using var auth = ProbeHeaders.Json(
            HttpMethod.Post,
            baseUrl + "/v2/auth",
            json: JsonSerializer.Serialize(new { apiKey, secretKey }));
        auth.Headers.TryAddWithoutValidation("App-Token", "wapstore");
        var authResult = await ProbeHttp.SendAsync(http, auth, cancellationToken);
        if (authResult.Status is < 200 or >= 300)
            return ProbeResults.FromHttp(target, authResult);

        var jwt = ProbeHttp.JsonString(authResult.Body, "token")
            ?? ProbeHttp.JsonString(authResult.Body, "accessToken")
            ?? ProbeHttp.JsonString(authResult.Body, "access_token")
            ?? ProbeHttp.JsonString(authResult.Body, "data", "token");
        if (string.IsNullOrWhiteSpace(jwt))
            return ProbeResults.Down(target, authResult.Status, "A Uappi não devolveu um token.");

        using var orders = ProbeHeaders.Json(HttpMethod.Get, baseUrl + "/v2/orders?offset=0&limit=1", jwt);
        orders.Headers.TryAddWithoutValidation("App-Token", "wapstore");
        var result = await ProbeHttp.SendAsync(http, orders, cancellationToken);
        return ProbeResults.FromHttp(target, result);
    }
}
