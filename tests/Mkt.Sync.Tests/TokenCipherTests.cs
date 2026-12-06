using System.Security.Cryptography;
using System.Text;
using Mkt.Sync.Core.Crypto;

namespace Mkt.Sync.Tests;

public class TokenCipherTests
{
    private const string Key = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    // Vetores gerados com crypto.createCipheriv("aes-256-gcm") do Node, IV fixo.
    private const string AsciiVector = "00112233445566778899aabb:3e7af9cb418774fbceb745b939bbb156:ce3f42f22584d128f29dc5";
    private const string Utf8Vector = "aabbccddeeff001122334455:5b89d95c84991cc1528797182f2844f0:bab4255ce0ab";
    private const string EmptyVector = "0102030405060708090a0b0c:b70ded4289ecc5b4e12cb55e9b6291a5:";

    [Fact]
    public void Decrypts_node_vectors()
    {
        Assert.Equal("sync-engine", TokenCipher.Decrypt(AsciiVector, Key));
        Assert.Equal("ação", TokenCipher.Decrypt(Utf8Vector, Key));
        Assert.Equal("", TokenCipher.Decrypt(EmptyVector, Key));
    }

    [Fact]
    public void Accepts_uppercase_hex()
    {
        Assert.Equal("sync-engine", TokenCipher.Decrypt(AsciiVector.ToUpperInvariant(), Key));
    }

    [Fact]
    public void Rejects_a_tampered_tag()
    {
        var tampered = AsciiVector.Replace("3e7af9cb", "3e7af9cc", StringComparison.Ordinal);
        Assert.ThrowsAny<CryptographicException>(() => TokenCipher.Decrypt(tampered, Key));
    }

    [Fact]
    public async Task Encrypt_matches_node_decrypt()
    {
        const string plain = "sync-engine-ação";
        var cipher = TokenCipher.Encrypt(plain, Key);

        Assert.Equal(3, cipher.Split(':').Length);
        Assert.Equal(cipher, cipher.ToLowerInvariant());
        Assert.Equal(plain, TokenCipher.Decrypt(cipher, Key));

        var (hash, length) = await NodeDecrypt.HashAsync(Key, cipher);
        Assert.Equal(Sha256(plain), hash);
        Assert.Equal(plain.Length, length);
    }

    private static string Sha256(string value)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }
}
