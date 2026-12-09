using System.Net;
using System.Security.Cryptography;
using System.Text;
using Mkt.Sync.Adapters.Probes;
using Mkt.Sync.Core.AppsFlyer;
using Mkt.Sync.Core.Connections;

namespace Mkt.Sync.Tests;

public class ConnectionProbeTests
{
    [Fact]
    public void Normalizes_platform_ids()
    {
        Assert.Equal("act_123", ConnectionIds.MetaAdAccount("123"));
        Assert.Equal("act_123", ConnectionIds.MetaAdAccount("act_123"));
        Assert.Equal("1234567890", ConnectionIds.GoogleCustomer("123-456-7890"));
        Assert.Equal("123", ConnectionIds.Ga4Property("properties/123"));
        Assert.Equal("loja.myshopify.com", ConnectionIds.ShopifyDomain("https://Loja.myshopify.com/admin"));
        Assert.Equal("minhaloja", ConnectionIds.VtexAccount(" Minha_Loja "));
    }

    [Fact]
    public void Redacts_secrets_in_error_text()
    {
        var text = ConnectionIds.Redact("falha access_token=abc123&x=1 Bearer eyJhbGci");
        Assert.DoesNotContain("abc123", text);
        Assert.DoesNotContain("eyJhbGci", text);
        Assert.Contains("access_token=***", text);
    }

    [Theory]
    [InlineData(200, nameof(VtexDecision.Up))]
    [InlineData(404, nameof(VtexDecision.Up))]
    [InlineData(401, nameof(VtexDecision.Down))]
    [InlineData(403, nameof(VtexDecision.Next))]
    [InlineData(500, nameof(VtexDecision.Down))]
    public void Vtex_status_follows_the_existing_probe(int status, string decision)
    {
        Assert.Equal(decision, VtexProbe.Interpret(status).ToString());
    }

    [Fact]
    public void Apple_client_secret_is_a_signed_es256_jwt()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var pem = key.ExportPkcs8PrivateKeyPem();
        var jwt = AppleAdsProbe.CreateClientSecret("client", "team", "key", pem, DateTimeOffset.UnixEpoch);
        var parts = jwt.Split('.');
        Assert.Equal(3, parts.Length);

        var signed = Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]);
        var signature = Base64UrlDecode(parts[2]);
        using var publicKey = ECDsa.Create();
        publicKey.ImportSubjectPublicKeyInfo(key.ExportSubjectPublicKeyInfo(), out _);
        Assert.True(publicKey.VerifyData(signed, signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));
    }

    [Fact]
    public void Microsoft_envelope_escapes_the_developer_token()
    {
        var xml = MicrosoftProbe.BuildGetAccountEnvelope("dev&token", "access", "99", "55");
        Assert.Contains("dev&amp;token", xml);
        Assert.Contains("<AccountId>55</AccountId>", xml);
        Assert.DoesNotContain("dev&token", xml.Replace("dev&amp;token", "", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AppsFlyer_lists_apps_once_and_marks_each_linked_app()
    {
        var calls = 0;
        var handler = new StubHandler(_ =>
        {
            Interlocked.Increment(ref calls);
            return Json("""{"data":[{"id":"app.one","attributes":{"name":"Um"}},{"attributes":{"app_id":"app.two"}}]}""");
        });
        using var http = new HttpClient(handler);
        var probe = new AccountConnectionProbe(http);
        var checks = await probe.ProbeAllAsync(
            [
                Target("app.one", "conn-1"),
                Target("app.two", "conn-1"),
                Target("app.missing", "conn-1"),
            ],
            CancellationToken.None);

        Assert.Equal(1, calls);
        Assert.Equal("https://hq1.appsflyer.com/api/mng/apps", handler.Urls.Single());
        Assert.Equal("Bearer token-v2", handler.Authorizations.Single());
        Assert.Equal(ConnectionStates.Up, checks.Single(check => check.Target == "app.one").State);
        Assert.Equal(ConnectionStates.Up, checks.Single(check => check.Target == "app.two").State);
        var missing = checks.Single(check => check.Target == "app.missing");
        Assert.Equal(ConnectionStates.Down, missing.State);
        Assert.Contains("app.missing", missing.Message);
        Assert.DoesNotContain("token-v2", missing.Message);
    }

    [Fact]
    public async Task AppsFlyer_refuses_a_rejected_token_without_a_second_call()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized)
        {
            Content = new StringContent("""{"message":"unauthorized"}""", Encoding.UTF8, "application/json"),
        });
        using var http = new HttpClient(handler);
        var probe = new AccountConnectionProbe(http);
        var checks = await probe.ProbeAllAsync([Target("app.one", "conn-1"), Target("app.two", "conn-1")], CancellationToken.None);

        Assert.Equal(2, checks.Count);
        Assert.All(checks, check => Assert.Equal(ConnectionStates.Down, check.State));
        Assert.All(checks, check => Assert.Equal(401, check.StatusCode));
        Assert.All(checks, check => Assert.Contains("API token V2", check.Message));
        Assert.Single(handler.Urls);
    }

    [Fact]
    public async Task AppsFlyer_rejects_a_token_that_lists_no_apps()
    {
        var handler = new StubHandler(_ => Json("[]"));
        using var http = new HttpClient(handler);
        var probe = new AccountConnectionProbe(http);
        var check = Assert.Single(await probe.ProbeAllAsync([Target("app.one", "conn-1")], CancellationToken.None));

        Assert.Equal(ConnectionStates.Down, check.State);
        Assert.Contains("não listou apps", check.Message);
    }

    [Fact]
    public async Task AppsFlyer_does_not_call_when_the_token_or_the_app_is_missing()
    {
        var handler = new StubHandler(_ => Json("[]"));
        using var http = new HttpClient(handler);
        var probe = new AccountConnectionProbe(http);
        var checks = await probe.ProbeAllAsync(
            [Target("app.one", "conn-1", token: null), Target("", "conn-2")],
            CancellationToken.None);

        Assert.Empty(handler.Urls);
        Assert.Contains("API token", checks.Single(check => check.Target == "app.one").Message);
        Assert.Contains("sem app", checks.Single(check => check.Target == "").Message);
    }

    [Fact]
    public void AppsFlyer_is_a_known_connection_platform()
    {
        Assert.Equal(AppsFlyerRules.Platform, ConnectionPlatforms.AppsFlyer);
        Assert.Contains(ConnectionPlatforms.AppsFlyer, ConnectionPlatforms.All);
    }

    private static ConnectionTarget Target(string appId, string connectionId, string? token = "token-v2") => new()
    {
        AccountId = "conta",
        AccountName = "Conta",
        AccountStatus = "active",
        Platform = ConnectionPlatforms.AppsFlyer,
        Target = appId,
        ConnectionId = connectionId,
        Fields = token is null
            ? new Dictionary<string, string>()
            : new Dictionary<string, string> { ["apiToken"] = token },
    };

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json"),
    };

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<string> Urls { get; } = [];
        public List<string> Authorizations { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Urls.Add(request.RequestUri!.ToString());
            Authorizations.Add(request.Headers.Authorization?.ToString() ?? "");
            return Task.FromResult(respond(request));
        }
    }

    private static byte[] Base64UrlDecode(string value)
    {
        var padded = value.Replace('-', '+').Replace('_', '/');
        padded = padded.PadRight(padded.Length + (4 - padded.Length % 4) % 4, '=');
        return Convert.FromBase64String(padded);
    }
}
