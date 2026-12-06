using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Mkt.Sync.Adapters.Probes;

internal static class AppleAdsProbe
{
    public static async Task<string> TokenAsync(HttpClient http, ConnectionTarget target, CancellationToken cancellationToken)
    {
        var clientId = target.Field("clientId");
        var teamId = target.Field("teamId");
        var keyId = target.Field("keyId");
        var privateKey = target.Field("privateKey");
        if (string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(teamId) || string.IsNullOrWhiteSpace(keyId) || string.IsNullOrWhiteSpace(privateKey))
            throw new InvalidOperationException("Credencial da Apple Ads incompleta.");

        var secret = CreateClientSecret(clientId, teamId, keyId, privateKey, DateTimeOffset.UtcNow);
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://appleid.apple.com/auth/oauth2/token")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "client_credentials",
                ["client_id"] = clientId,
                ["client_secret"] = secret,
                ["scope"] = "searchadsorg",
            }),
        };
        var result = await ProbeHttp.SendAsync(http, request, cancellationToken);
        if (result.Status is < 200 or >= 300)
            throw new InvalidOperationException(ProbeHttp.DescribeFailure(result.Status, result.Body));

        var token = ProbeHttp.JsonString(result.Body, "access_token");
        if (string.IsNullOrWhiteSpace(token))
            throw new InvalidOperationException("A Apple não devolveu um access token.");
        return token;
    }

    public static async Task<ConnectionCheck> Account(
        HttpClient http,
        ConnectionTarget target,
        string accessToken,
        CancellationToken cancellationToken)
    {
        var url = "https://api.ads.apple.com/v1/ad-accounts/" + Uri.EscapeDataString(target.Target);
        using var request = ProbeHeaders.Json(HttpMethod.Get, url, accessToken);
        request.Headers.TryAddWithoutValidation("X-AP-Context", "adAccountId=" + target.Target);
        var result = await ProbeHttp.SendAsync(http, request, cancellationToken);
        return ProbeResults.FromHttp(target, result);
    }

    internal static string CreateClientSecret(
        string clientId,
        string teamId,
        string keyId,
        string privateKeyPem,
        DateTimeOffset now)
    {
        var pem = privateKeyPem.Contains("\\n", StringComparison.Ordinal)
            ? privateKeyPem.Replace("\\n", "\n", StringComparison.Ordinal)
            : privateKeyPem;
        using var ecdsa = ECDsa.Create();
        ecdsa.ImportFromPem(pem);

        var nowSeconds = now.ToUnixTimeSeconds();
        var header = Base64Url(JsonSerializer.SerializeToUtf8Bytes(new { alg = "ES256", kid = keyId }));
        var payload = Base64Url(JsonSerializer.SerializeToUtf8Bytes(new
        {
            sub = clientId,
            iss = teamId,
            aud = "https://appleid.apple.com",
            iat = nowSeconds,
            exp = nowSeconds + 3600,
        }));
        var data = Encoding.ASCII.GetBytes(header + "." + payload);
        var signature = ecdsa.SignData(data, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return header + "." + payload + "." + Base64Url(signature);
    }

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
