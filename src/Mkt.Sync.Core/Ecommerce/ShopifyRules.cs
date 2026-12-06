using System.Globalization;

namespace Mkt.Sync.Core.Ecommerce;

public readonly record struct ShopifyField(string? Key, string? Value);

public sealed record ShopifyIdentity(
    string? CustomerDocument,
    bool? PlatformFirstOrder,
    DateTime? CustomerFirstOrderAt,
    int? CustomerOrdersCount);

/// <summary>
/// Regras puras da coleta Shopify. Espelha shopify-orders.ts e shopify-customer-identity.ts.
/// </summary>
public static class ShopifyRules
{
    public const int OrdersPageSize = 10;
    public const int MinPageSize = 1;
    public const int MaxPages = 1000;

    /// <summary>Itens por página na consulta complementar de um pedido grande.</summary>
    public const int LineItemsPageSize = 50;

    /// <summary>Teto de páginas de itens de um único pedido.</summary>
    public const int MaxLineItemPages = 20;

    /// <summary>Páginas limpas seguidas antes de tentar subir o pageSize de novo.</summary>
    public const int PagesBeforeGrowing = 3;
    public const string TaxCredentialBr = "TAX_CREDENTIAL_BR";

    private static readonly string[] DocumentAttributeHints =
        ["cpfcnpj", "cpf", "cnpj", "taxid", "documento", "document"];

    private static readonly Dictionary<string, string> CountryAliases = new(StringComparer.Ordinal)
    {
        ["US"] = "US",
        ["USA"] = "US",
        ["UNITED STATES"] = "US",
        ["UNITED STATES OF AMERICA"] = "US",
        ["BR"] = "BR",
        ["BRA"] = "BR",
        ["BRASIL"] = "BR",
        ["BRAZIL"] = "BR",
    };

    public static string? NormalizeDocument(string? value) => VtexRules.NormalizeDocument(value);

    public static string SearchQuery(DateTime fromUtc, DateTime toUtc)
    {
        return "status:any created_at:>='" + WholeSeconds(fromUtc) + "' created_at:<='" + WholeSeconds(toUtc) + "'";
    }

    public static int SmallerPageSize(int pageSize) => Math.Max(MinPageSize, pageSize / 2);

    /// <summary>
    /// Recuperação do pageSize depois de páginas sem estouro de custo. O teto é o
    /// valor inicial: o limite de 1000 pontos por consulta continua intocado.
    /// </summary>
    public static int LargerPageSize(int pageSize)
    {
        if (pageSize >= OrdersPageSize)
            return OrdersPageSize;
        var grown = (int)Math.Ceiling(pageSize * 1.25);
        return Math.Min(OrdersPageSize, Math.Max(pageSize + 1, grown));
    }

    /// <summary>
    /// Espera até o balde de pontos ter saldo para o custo estimado. Antes o cliente
    /// só sabia do balde quando já tinha levado THROTTLED.
    /// </summary>
    public static TimeSpan BudgetWait(double available, double restoreRate, double needed)
    {
        if (needed <= available)
            return TimeSpan.Zero;
        if (restoreRate <= 0)
            return TimeSpan.FromSeconds(1);
        var seconds = (needed - available) / restoreRate;
        return TimeSpan.FromSeconds(Math.Clamp(seconds, 0.05, 10));
    }

    public static bool IsQueryCostExceeded(string? message)
    {
        if (string.IsNullOrEmpty(message))
            return false;
        var text = message.ToLowerInvariant();
        return text.Contains("max cost limit", StringComparison.Ordinal)
            || (text.Contains("query cost", StringComparison.Ordinal) && text.Contains("exceeds", StringComparison.Ordinal));
    }

    public static bool IsAccessScopeError(string? message)
    {
        if (string.IsNullOrEmpty(message))
            return false;
        var text = message.ToLowerInvariant();
        return text.Contains("access denied", StringComparison.Ordinal)
            || text.Contains("required access", StringComparison.Ordinal)
            || text.Contains("read_all_orders", StringComparison.Ordinal)
            || text.Contains("not approved", StringComparison.Ordinal);
    }

    public static bool IsThrottled(string? code, string? message)
    {
        if (string.Equals(code, "THROTTLED", StringComparison.Ordinal))
            return true;
        return message is not null && message.Contains("throttl", StringComparison.OrdinalIgnoreCase);
    }

    public static TimeSpan ThrottleWait(double? restoreRate, double? requestedCost, int attempt)
    {
        if (restoreRate is > 0)
        {
            var need = requestedCost ?? 100;
            var milliseconds = Math.Ceiling(need / restoreRate.Value * 1000);
            return TimeSpan.FromMilliseconds(Math.Min(milliseconds, 8000));
        }

        return TimeSpan.FromMilliseconds(1500 * Math.Pow(2, attempt));
    }

    public static TimeSpan HttpRetryWait(TimeSpan? retryAfter, int attempt)
    {
        if (retryAfter is { } delay)
            return TimeSpan.FromMilliseconds(Math.Max(delay.TotalMilliseconds, 1000));
        return TimeSpan.FromMilliseconds(1500 * Math.Pow(2, attempt));
    }

    public static string? NormalizeCountry(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        var upper = raw.Trim().ToUpperInvariant();
        if (upper.Length == 0)
            return null;
        if (CountryAliases.TryGetValue(upper, out var alias))
            return alias;
        if (upper.Length == 2 && upper[0] is >= 'A' and <= 'Z' && upper[1] is >= 'A' and <= 'Z')
            return upper;
        return null;
    }

    public static string? ExtractDocument(
        IEnumerable<ShopifyField> localizationExtensions,
        IEnumerable<ShopifyField> localizedFields,
        string? metafield,
        IEnumerable<ShopifyField> customAttributes)
    {
        return FirstCredential(localizationExtensions)
            ?? FirstCredential(localizedFields)
            ?? NormalizeDocument(metafield)
            ?? DocumentFromAttributes(customAttributes);
    }

    public static ShopifyIdentity Identity(
        string? orderId,
        string? firstOrderId,
        DateTime? firstCreatedAt,
        string? ordersCountRaw,
        string? document)
    {
        var order = orderId?.Trim();
        var first = firstOrderId?.Trim();
        bool? platformFirst = string.IsNullOrEmpty(order) || string.IsNullOrEmpty(first)
            ? null
            : order == first;
        return new ShopifyIdentity(document, platformFirst, firstCreatedAt, OrdersCount(ordersCountRaw));
    }

    private static string? FirstCredential(IEnumerable<ShopifyField> fields)
    {
        foreach (var field in fields)
        {
            if (!string.Equals(field.Key, TaxCredentialBr, StringComparison.OrdinalIgnoreCase))
                continue;
            var document = NormalizeDocument(field.Value);
            if (document is not null)
                return document;
        }

        return null;
    }

    private static string? DocumentFromAttributes(IEnumerable<ShopifyField> attributes)
    {
        foreach (var attribute in attributes)
        {
            var key = Letters(attribute.Key);
            if (key.Length == 0)
                continue;
            if (!DocumentAttributeHints.Any(hint => key.Contains(hint, StringComparison.Ordinal)))
                continue;
            var document = NormalizeDocument(attribute.Value);
            if (document is not null)
                return document;
        }

        return null;
    }

    private static int? OrdersCount(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        if (!decimal.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
            return null;
        if (number < int.MinValue || number > int.MaxValue)
            return null;
        return (int)decimal.Truncate(number);
    }

    private static string Letters(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return "";
        var chars = value.ToLowerInvariant().Where(static ch => ch is >= 'a' and <= 'z').ToArray();
        return new string(chars);
    }

    private static string WholeSeconds(DateTime utc)
    {
        var value = utc.Kind == DateTimeKind.Utc ? utc : utc.ToUniversalTime();
        return value.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
    }
}
