using System.Security.Cryptography;
using System.Text;
using Mkt.Sync.Adapters.Probes;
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

    private static byte[] Base64UrlDecode(string value)
    {
        var padded = value.Replace('-', '+').Replace('_', '/');
        padded = padded.PadRight(padded.Length + (4 - padded.Length % 4) % 4, '=');
        return Convert.FromBase64String(padded);
    }
}
