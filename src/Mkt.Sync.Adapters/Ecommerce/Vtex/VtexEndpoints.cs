using System.Text.RegularExpressions;

namespace Mkt.Sync.Adapters.Ecommerce.Vtex;

public static class VtexEndpoints
{
    public static string BaseUrl(string accountName, string? environment)
    {
        var account = Regex.Replace(accountName.Trim().ToLowerInvariant(), "[^a-z0-9-]", "");
        if (account.Length == 0)
            throw new InvalidOperationException("Nome da conta VTEX inválido");
        return string.Equals(environment, "global", StringComparison.OrdinalIgnoreCase)
            ? "https://" + account + ".myvtex.com"
            : "https://" + account + ".vtexcommercestable.com.br";
    }
}
