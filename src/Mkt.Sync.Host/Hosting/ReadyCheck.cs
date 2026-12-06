using Mkt.Sync.Core.Crypto;
using Mkt.Sync.Persistence;

namespace Mkt.Sync.Host.Hosting;

public sealed record ReadySample(string Source, int PlainLength);

public sealed record ReadyReport(string Status, string Database, string Decrypt, IReadOnlyList<ReadySample> Samples);

public static class ReadyCheck
{
    public static async Task<ReadyReport> RunAsync(
        SyncDatabase database,
        TokenProtector protector,
        CancellationToken cancellationToken)
    {
        if (!protector.HasKey)
            throw new InvalidOperationException("ENCRYPTION_KEY ausente.");

        await database.PingAsync(cancellationToken);
        var samples = await database.ReadSecretSamplesAsync(cancellationToken);
        if (samples.Count == 0)
            throw new InvalidOperationException("Nenhum segredo cifrado no formato iv:authTag:cipher.");

        var decrypted = new List<ReadySample>(samples.Count);
        foreach (var sample in samples)
        {
            var plain = protector.Decrypt(sample.CipherText);
            decrypted.Add(new ReadySample(sample.Source, plain.Length));
        }

        if (decrypted.All(sample => sample.PlainLength == 0))
            throw new InvalidOperationException("Os ciphertexts abriram, mas o texto puro ficou vazio.");

        return new ReadyReport("ok", "ok", "ok", decrypted);
    }
}
