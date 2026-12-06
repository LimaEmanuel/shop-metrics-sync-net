using Mkt.Sync.Core.Connections;

namespace Mkt.Sync.Adapters.Probes;

internal static class GoogleProbe
{
    public static async Task<string> RefreshAsync(
        HttpClient http,
        ConnectionTarget target,
        CancellationToken cancellationToken)
    {
        var clientId = target.Field("clientId");
        var clientSecret = target.Field("clientSecret");
        var refreshToken = target.Field("refreshToken");
        if (string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(clientSecret) || string.IsNullOrWhiteSpace(refreshToken))
            throw new InvalidOperationException("Credencial Google incompleta.");

        using var request = new HttpRequestMessage(HttpMethod.Post, "https://oauth2.googleapis.com/token")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["client_id"] = clientId,
                ["client_secret"] = clientSecret,
                ["grant_type"] = "refresh_token",
                ["refresh_token"] = refreshToken,
            }),
        };
        var result = await ProbeHttp.SendAsync(http, request, cancellationToken);
        if (result.Status is < 200 or >= 300)
            throw new InvalidOperationException(ProbeHttp.DescribeFailure(result.Status, result.Body));

        var token = ProbeHttp.JsonString(result.Body, "access_token");
        if (string.IsNullOrWhiteSpace(token))
            throw new InvalidOperationException("O Google não retornou um access token.");
        return token;
    }

    public static async Task<ConnectionCheck> Ads(
        HttpClient http,
        ConnectionTarget target,
        string accessToken,
        CancellationToken cancellationToken)
    {
        var developerToken = target.Field("developerToken");
        if (string.IsNullOrWhiteSpace(developerToken))
            return ProbeResults.Down(target, null, "Developer token do Google Ads ausente.");

        var customerId = ConnectionIds.GoogleCustomer(target.Target);
        using var request = ProbeHeaders.Json(
            HttpMethod.Post,
            "https://googleads.googleapis.com/v23/customers/" + customerId + "/googleAds:search",
            accessToken,
            """{"query":"SELECT customer.id FROM customer LIMIT 1"}""");
        request.Headers.TryAddWithoutValidation("developer-token", developerToken);
        var login = target.Field("loginCustomerId");
        if (!string.IsNullOrWhiteSpace(login))
            request.Headers.TryAddWithoutValidation("login-customer-id", ConnectionIds.GoogleCustomer(login));

        var result = await ProbeHttp.SendAsync(http, request, cancellationToken);
        return ProbeResults.FromHttp(target, result);
    }

    public static async Task<ConnectionCheck> Ga4(
        HttpClient http,
        ConnectionTarget target,
        string accessToken,
        CancellationToken cancellationToken)
    {
        var propertyId = Uri.EscapeDataString(ConnectionIds.Ga4Property(target.Target));
        using var request = ProbeHeaders.Json(
            HttpMethod.Get,
            "https://analyticsadmin.googleapis.com/v1beta/properties/" + propertyId,
            accessToken);
        var result = await ProbeHttp.SendAsync(http, request, cancellationToken);
        return ProbeResults.FromHttp(target, result);
    }
}
