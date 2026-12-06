using System.Diagnostics;

namespace Mkt.Sync.Tests;

internal static class NodeDecrypt
{
    private const string Script = """
        import crypto from "crypto";
        const key = Buffer.from(process.env.ENCRYPTION_KEY, "hex");
        const [ivHex, authTagHex, cipherTextHex] = process.env.CIPHER.split(":");
        const decipher = crypto.createDecipheriv("aes-256-gcm", key, Buffer.from(ivHex, "hex"), { authTagLength: 16 });
        decipher.setAuthTag(Buffer.from(authTagHex, "hex"));
        let decrypted = decipher.update(cipherTextHex, "hex", "utf8");
        decrypted += decipher.final("utf8");
        const hash = crypto.createHash("sha256").update(decrypted, "utf8").digest("hex");
        process.stdout.write(hash + " " + decrypted.length);
        """;

    public static async Task<(string Hash, int Length)> HashAsync(string keyHex, string cipherText)
    {
        var start = new ProcessStartInfo
        {
            FileName = "node",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        start.ArgumentList.Add("--input-type=module");
        start.ArgumentList.Add("-e");
        start.ArgumentList.Add(Script);
        start.Environment["ENCRYPTION_KEY"] = keyHex;
        start.Environment["CIPHER"] = cipherText;

        using var process = new Process { StartInfo = start };
        if (!process.Start())
            throw new InvalidOperationException("Não foi possível iniciar o Node.");

        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        var stdout = (await stdoutTask).Trim();
        var stderr = (await stderrTask).Trim();
        if (process.ExitCode != 0)
            throw new InvalidOperationException("Node decrypt falhou: " + stderr);

        var parts = stdout.Split(' ', 2);
        if (parts.Length != 2 || !int.TryParse(parts[1], out var length))
            throw new InvalidOperationException("Resposta inesperada do Node.");

        return (parts[0], length);
    }
}
