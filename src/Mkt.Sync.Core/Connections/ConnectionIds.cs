using System.Text.RegularExpressions;

namespace Mkt.Sync.Core.Connections;

public static partial class ConnectionIds
{
    public static string MetaAdAccount(string raw)
    {
        var value = raw.Trim();
        return value.StartsWith("act_", StringComparison.OrdinalIgnoreCase) ? value : "act_" + value;
    }

    public static string GoogleCustomer(string raw) => raw.Replace("-", "", StringComparison.Ordinal).Trim();

    public static string Ga4Property(string raw)
    {
        var value = raw.Trim();
        const string prefix = "properties/";
        return value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            ? value[prefix.Length..]
            : value;
    }

    public static string? ShopifyDomain(string raw)
    {
        var value = raw.Trim().ToLowerInvariant();
        if (value.StartsWith("https://", StringComparison.Ordinal))
            value = value["https://".Length..];
        else if (value.StartsWith("http://", StringComparison.Ordinal))
            value = value["http://".Length..];

        var slash = value.IndexOf('/');
        if (slash >= 0)
            value = value[..slash];

        if (value.Length == 0)
            return null;
        if (!value.Contains('.', StringComparison.Ordinal))
            value += ".myshopify.com";

        return ShopifyHost().IsMatch(value) ? value : null;
    }

    public static string VtexAccount(string raw) =>
        VtexName().Replace(raw.Trim().ToLowerInvariant(), "");

    public static bool LooksEncrypted(string value)
    {
        var parts = value.Split(':');
        return parts.Length == 3
            && parts[0].Length == 24
            && parts[1].Length == 32
            && parts[2].Length > 0
            && parts[2].Length % 2 == 0
            && Hex().IsMatch(parts[0])
            && Hex().IsMatch(parts[1])
            && Hex().IsMatch(parts[2]);
    }

    public static string Short(string? message)
    {
        var text = Redact(message ?? "");
        text = text.Replace('\n', ' ').Replace('\r', ' ').Trim();
        if (text.Length == 0)
            return "Falha ao testar a conexão.";
        return text.Length <= 180 ? text : text[..180];
    }

    public static string Redact(string text)
    {
        if (string.IsNullOrEmpty(text))
            return text;

        text = SecretPair().Replace(text, "$1=***");
        text = Bearer().Replace(text, "Bearer ***");
        return text;
    }

    [GeneratedRegex("^[a-zA-Z0-9][a-zA-Z0-9-]*\\.myshopify\\.com$", RegexOptions.CultureInvariant)]
    private static partial Regex ShopifyHost();

    [GeneratedRegex("[^a-z0-9-]", RegexOptions.CultureInvariant)]
    private static partial Regex VtexName();

    [GeneratedRegex("^[0-9a-fA-F]+$", RegexOptions.CultureInvariant)]
    private static partial Regex Hex();

    [GeneratedRegex("(access_token|refresh_token|client_secret|app_token|app_secret|token|secret)=([^&\\s]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SecretPair();

    [GeneratedRegex("Bearer\\s+[A-Za-z0-9\\-._~+/]+=*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Bearer();
}
