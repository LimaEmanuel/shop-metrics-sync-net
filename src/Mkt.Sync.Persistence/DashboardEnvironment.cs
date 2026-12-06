namespace Mkt.Sync.Persistence;

/// <summary>
/// Lê <c>ENCRYPTION_KEY</c> do <c>.env</c> e do <c>.env.local</c> do dashboard.
/// <c>DATABASE_URL</c> só entra por <c>mkt-sync/.env</c>. O URL do dashboard e o do processo são ignorados.
/// </summary>
public static class DashboardEnvironment
{
    public static Dictionary<string, string> LoadFrom(string startDirectory)
        => LoadFrom(startDirectory, static key => Environment.GetEnvironmentVariable(key));

    internal static Dictionary<string, string> LoadFrom(string startDirectory, Func<string, string?> readProcess)
    {
        var root = FindRepoRoot(startDirectory)
            ?? throw new InvalidOperationException("Não encontrei o .env do dashboard a partir de " + startDirectory + ".");

        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        ApplyFile(values, Path.Combine(root, ".env"), includeDatabaseUrl: false);
        ApplyFile(values, Path.Combine(root, ".env.local"), includeDatabaseUrl: false);

        var encryptionKey = readProcess("ENCRYPTION_KEY");
        if (!string.IsNullOrEmpty(encryptionKey))
            values["ENCRYPTION_KEY"] = encryptionKey;

        ApplyFile(values, Path.Combine(root, "mkt-sync", ".env"), includeDatabaseUrl: true);

        return values;
    }

    public static string? FindRepoRoot(string startDirectory)
    {
        var dir = new DirectoryInfo(startDirectory);
        while (dir is not null)
        {
            var hasPackage = File.Exists(Path.Combine(dir.FullName, "package.json"));
            var hasEnv = File.Exists(Path.Combine(dir.FullName, ".env"))
                || File.Exists(Path.Combine(dir.FullName, ".env.local"));
            if (hasPackage && hasEnv)
                return dir.FullName;
            dir = dir.Parent;
        }

        return null;
    }

    private static void ApplyFile(Dictionary<string, string> values, string path, bool includeDatabaseUrl)
    {
        if (!File.Exists(path))
            return;

        foreach (var raw in File.ReadLines(path))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] == '#')
                continue;

            var eq = line.IndexOf('=');
            if (eq <= 0)
                continue;

            var key = line[..eq].Trim();
            if (key.StartsWith("export ", StringComparison.Ordinal))
                key = key["export ".Length..].Trim();

            if (!includeDatabaseUrl && key == "DATABASE_URL")
                continue;

            var val = line[(eq + 1)..].Trim();
            if (val.Length >= 2 && ((val[0] == '"' && val[^1] == '"') || (val[0] == '\'' && val[^1] == '\'')))
                val = val[1..^1];

            values[key] = val;
        }
    }
}
