using System.Net.Http.Headers;
using System.Text;
using Mkt.Sync.Core.Connections;

namespace Mkt.Sync.Adapters.Probes;

internal static class MicrosoftProbe
{
    private const string Namespace = "https://bingads.microsoft.com/Customer/v13";
    private const string Endpoint = "https://clientcenter.api.bingads.microsoft.com/Api/CustomerManagement/v13/CustomerManagementService.svc";

    public static async Task<string> RefreshAsync(HttpClient http, ConnectionTarget target, CancellationToken cancellationToken)
    {
        var clientId = target.Field("clientId");
        var clientSecret = target.Field("clientSecret");
        var refreshToken = target.Field("refreshToken");
        if (string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(clientSecret) || string.IsNullOrWhiteSpace(refreshToken))
            throw new InvalidOperationException("Credencial Microsoft incompleta.");

        using var request = new HttpRequestMessage(HttpMethod.Post, "https://login.microsoftonline.com/common/oauth2/v2.0/token")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["client_id"] = clientId,
                ["client_secret"] = clientSecret,
                ["grant_type"] = "refresh_token",
                ["refresh_token"] = refreshToken,
                ["scope"] = "https://ads.microsoft.com/msads.manage offline_access",
            }),
        };
        var result = await ProbeHttp.SendAsync(http, request, cancellationToken);
        if (result.Status is < 200 or >= 300)
            throw new InvalidOperationException(ProbeHttp.DescribeFailure(result.Status, result.Body));

        var token = ProbeHttp.JsonString(result.Body, "access_token");
        if (string.IsNullOrWhiteSpace(token))
            throw new InvalidOperationException("A Microsoft não retornou um access token.");
        return token;
    }

    public static async Task<ConnectionCheck> Account(
        HttpClient http,
        ConnectionTarget target,
        string accessToken,
        CancellationToken cancellationToken)
    {
        var developerToken = target.Field("developerToken");
        if (string.IsNullOrWhiteSpace(developerToken))
            return ProbeResults.Down(target, null, "Developer token da Microsoft Advertising ausente.");

        var envelope = BuildGetAccountEnvelope(developerToken, accessToken, target.Field("customerId"), target.Target);
        using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint)
        {
            Content = new StringContent(envelope, Encoding.UTF8, "text/xml"),
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("text/xml") { CharSet = "utf-8" };
        request.Headers.TryAddWithoutValidation("SOAPAction", "GetAccount");

        var result = await ProbeHttp.SendAsync(http, request, cancellationToken);
        if (result.Status == 401)
            return ProbeResults.Down(target, 401, "Token da Microsoft Advertising rejeitado.");
        if (result.Status is < 200 or >= 300 || result.Body.Contains("<Fault", StringComparison.OrdinalIgnoreCase))
            return ProbeResults.Down(target, result.Status, ProbeHttp.DescribeFailure(result.Status, result.Body));

        return ProbeResults.Up(target, result.Status);
    }

    internal static string BuildGetAccountEnvelope(string developerToken, string accessToken, string? customerId, string accountId)
    {
        var header = "<Action mustUnderstand=\"1\" xmlns=\"http://www.w3.org/2005/08/addressing\">GetAccount</Action>"
            + Element("DeveloperToken", developerToken)
            + Element("AuthenticationToken", accessToken);
        if (!string.IsNullOrWhiteSpace(customerId))
            header += Element("CustomerId", customerId);
        header += Element("CustomerAccountId", accountId);

        return "<?xml version=\"1.0\" encoding=\"utf-8\"?>"
            + "<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\" xmlns:i=\"http://www.w3.org/2001/XMLSchema-instance\">"
            + "<s:Header>" + header + "</s:Header>"
            + "<s:Body><GetAccountRequest xmlns=\"" + Namespace + "\"><AccountId>" + Escape(accountId) + "</AccountId></GetAccountRequest></s:Body>"
            + "</s:Envelope>";
    }

    private static string Element(string name, string value) =>
        "<" + name + " xmlns=\"" + Namespace + "\">" + Escape(value) + "</" + name + ">";

    private static string Escape(string value) =>
        value.Replace("&", "&amp;", StringComparison.Ordinal)
            .Replace("<", "&lt;", StringComparison.Ordinal)
            .Replace(">", "&gt;", StringComparison.Ordinal)
            .Replace("\"", "&quot;", StringComparison.Ordinal);
}
