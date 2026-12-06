using System.Text.RegularExpressions;

namespace Mkt.Sync.Core.Ecommerce;

public static class VtexRules
{
    public static readonly string[] MarketplacePrefixes = ["MZN", "CTR", "MGZ", "NTS"];

    public const int IdentityClockToleranceMs = 1000;

    private static readonly Regex MarketplacePrefix = new(
        "^(MZN|CTR|MGZ|NTS)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex RepeatedDigits = new(@"^(\d)\1+$", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public static bool IsMarketplaceOrder(string? externalOrderId)
    {
        var id = externalOrderId?.Trim();
        return !string.IsNullOrEmpty(id) && MarketplacePrefix.IsMatch(id);
    }

    public static string? NormalizeHostname(string? hostname)
    {
        var trimmed = hostname?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(trimmed))
            return null;
        if (trimmed.StartsWith("https://", StringComparison.Ordinal))
            trimmed = trimmed["https://".Length..];
        else if (trimmed.StartsWith("http://", StringComparison.Ordinal))
            trimmed = trimmed["http://".Length..];
        return trimmed.TrimEnd('/');
    }

    /// <summary>CPF (11) ou CNPJ (14). Descarta placeholder com todos os dígitos iguais.</summary>
    public static string? NormalizeDocument(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        var digits = new string(value.Where(char.IsDigit).ToArray());
        if (digits.Length is not (11 or 14))
            return null;
        if (RepeatedDigits.IsMatch(digits))
            return null;
        return digits;
    }

    public static bool BelongsToStore(string? orderId, string? hostname, string? targetHostname)
    {
        var id = orderId?.Trim();
        if (string.IsNullOrEmpty(id))
            return false;
        if (IsMarketplaceOrder(id))
            return false;
        if (targetHostname is null)
            return true;
        return NormalizeHostname(hostname) == targetHostname;
    }

    public static bool CanReusePlatformFirst(DateTime? platformFirstAt, DateTime batchEarliest)
    {
        return platformFirstAt is not null
            && platformFirstAt.Value.Ticks <= batchEarliest.Ticks + IdentityClockToleranceMs * TimeSpan.TicksPerMillisecond;
    }

    public static bool HasOlderLocalOrder(DateTime? earliestOrderedAt, DateTime batchEarliest)
    {
        return earliestOrderedAt is not null && earliestOrderedAt.Value.Ticks < batchEarliest.Ticks;
    }

    public static (bool? PlatformFirstOrder, DateTime? CustomerFirstOrderAt, int? CustomerOrdersCount) IdentityFromFirstOrder(
        string externalOrderId,
        string? firstOrderId,
        DateTime? firstCreatedAt,
        int? totalOrders)
    {
        if (string.IsNullOrWhiteSpace(firstOrderId))
            return (null, null, null);

        return (
            firstOrderId.Trim() == externalOrderId.Trim(),
            firstCreatedAt,
            totalOrders);
    }

    public static bool SameInstant(DateTime left, DateTime right)
    {
        return Math.Abs(left.Ticks - right.Ticks) <= IdentityClockToleranceMs * TimeSpan.TicksPerMillisecond;
    }

    public static string? StorefrontSlug(string? raw)
    {
        var text = raw?.Trim();
        if (string.IsNullOrEmpty(text))
            return null;

        if (text.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            if (!Uri.TryCreate(text, UriKind.Absolute, out var uri))
                return null;
            return StorefrontSlug(uri.AbsolutePath);
        }

        var path = text.StartsWith('/') ? text : "/" + text;
        var segs = path.Split('/', StringSplitOptions.RemoveEmptyEntries).ToList();
        if (segs.Count == 0)
            return null;
        if (segs[^1].Equals("p", StringComparison.OrdinalIgnoreCase))
            segs.RemoveAt(segs.Count - 1);
        if (segs.Count == 0)
            return null;

        try
        {
            return string.Join("/", segs.Select(Uri.UnescapeDataString));
        }
        catch (UriFormatException)
        {
            return null;
        }
    }
}
