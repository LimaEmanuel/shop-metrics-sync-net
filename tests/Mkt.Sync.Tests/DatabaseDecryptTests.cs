using System.Security.Cryptography;
using System.Text;
using Mkt.Sync.Core.Crypto;
using Mkt.Sync.Persistence;

namespace Mkt.Sync.Tests;

public class DatabaseDecryptTests
{
    [Fact]
    public async Task Stored_secrets_match_node_decrypt()
    {
        var env = DashboardEnvironment.LoadFrom(AppContext.BaseDirectory);
        var key = env.GetValueOrDefault("ENCRYPTION_KEY") ?? "";
        var databaseUrl = env.GetValueOrDefault("DATABASE_URL") ?? "";
        Assert.False(string.IsNullOrWhiteSpace(key), "ENCRYPTION_KEY ausente no .env do dashboard.");
        Assert.False(string.IsNullOrWhiteSpace(databaseUrl), "DATABASE_URL ausente em mkt-sync/.env.");

        var database = new SyncDatabase(databaseUrl);
        await database.PingAsync(CancellationToken.None);
        var samples = await database.ReadSecretSamplesAsync(CancellationToken.None);
        Assert.NotEmpty(samples);

        var opened = 0;
        foreach (var sample in samples)
        {
            var plain = TokenCipher.Decrypt(sample.CipherText, key);
            var (nodeHash, nodeLength) = await NodeDecrypt.HashAsync(key, sample.CipherText);
            var same = Sha256(plain) == nodeHash && plain.Length == nodeLength;
            Assert.True(same, "Decrypt divergiu do Node em " + sample.Source + ".");
            if (plain.Length > 0)
                opened++;
        }

        Assert.True(opened > 0, "Nenhum ciphertext abriu com texto.");
    }

    private static string Sha256(string value)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }
}
