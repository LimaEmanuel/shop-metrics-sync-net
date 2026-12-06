using System.Globalization;
using System.Text.RegularExpressions;

namespace Mkt.Sync.Core.Ecommerce;

public readonly record struct UappiDiscountLine(decimal Gross, decimal ExplicitDiscount);

public readonly record struct UappiDiscountPool(
    decimal Coupon,
    decimal Boleto,
    decimal Reseller,
    decimal Voucher,
    decimal Additional,
    decimal Promotion,
    bool PromotionIsFreight);

/// <summary>
/// Regras puras da coleta Uappi. Espelha uappi.ts, uappi-orders.ts e uappi-item-discount.ts.
/// </summary>
public static partial class UappiRules
{
    public const int OrdersPageSize = 100;
    public const int MaxPages = 5000;
    public const int MaxProductLookups = 250;
    public const int ProductLookupConcurrency = 2;

    /// <summary>Páginas de listagem em voo. Quem manda no ritmo é o balde de
    /// 120/min; isto só impede que a latência deixe a coleta abaixo do teto.</summary>
    public const int PageConcurrency = 6;

    /// <summary>Dias em paralelo. Mesmo valor que estava solto no CLI.</summary>
    public const int DayConcurrency = 3;
    public const int MaxRetries = 6;
    public const string DefaultAppToken = "wapstore";

    public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(40);
    public static readonly TimeSpan TokenTtl = TimeSpan.FromMinutes(28);
    public static readonly TimeSpan ListInterval = TimeSpan.FromMilliseconds(500);
    public static readonly TimeSpan DetailInterval = TimeSpan.FromSeconds(1);

    // Os mesmos tetos que os intervalos acima representavam (500 ms = 120/min,
    // 1 s = 60/min), agora como balde: a rajada absorve o RTT sem passar do teto.
    public const int ListRequestsPerMinute = 120;
    public const int DetailRequestsPerMinute = 60;
    public const int ListBurst = 20;
    public const int DetailBurst = 10;

    private static readonly string[] FreightPromotions =
        ["frete_fixo", "porcentagem_desconto_frete", "valor_desconto_frete"];

    public static string AppToken(string? configured)
    {
        var token = configured?.Trim();
        return string.IsNullOrEmpty(token) ? DefaultAppToken : token;
    }

    public static string? NormalizeApiBase(string? raw)
    {
        var value = raw?.Trim() ?? "";
        if (value.Length == 0)
            return null;
        if (!value.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            && !value.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            value = "https://" + value;
        return value.TrimEnd('/');
    }

    /// <summary>
    /// Filtro dataEmissao. A API só aceita YYYY-MM-DD, um dia ou de|ate.
    /// </summary>
    public static string DataEmissao(string fromYmd, string toYmd)
    {
        if (!AccountTime.TryParseYmd(fromYmd, out _, out _, out _)
            || !AccountTime.TryParseYmd(toYmd, out _, out _, out _))
            throw new ArgumentException("O filtro dataEmissao da Uappi aceita somente YYYY-MM-DD.");
        return fromYmd == toYmd ? fromYmd : fromYmd + "|" + toYmd;
    }

    /// <summary>
    /// Data sem offset é hora local da loja. Offset ou Z explícito é respeitado.
    /// </summary>
    public static DateTime? ParseInstant(string? raw, string? iana)
    {
        var text = raw?.Trim();
        if (string.IsNullOrEmpty(text))
            return null;

        var hasOffset = OffsetAtEnd().IsMatch(text);
        var iso = NaiveDateTime().IsMatch(text) ? ReplaceFirstSpace(text) : text;
        if (hasOffset)
        {
            if (!DateTimeOffset.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var offset))
                return null;
            return DateTime.SpecifyKind(offset.UtcDateTime, DateTimeKind.Utc);
        }

        if (!DateTime.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out var wall))
            return null;

        var zoneId = string.IsNullOrWhiteSpace(iana) ? "UTC" : iana.Trim();
        TimeZoneInfo zone;
        try
        {
            zone = TimeZoneInfo.FindSystemTimeZoneById(zoneId);
        }
        catch (TimeZoneNotFoundException)
        {
            return null;
        }
        catch (InvalidTimeZoneException)
        {
            return null;
        }

        var unspecified = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        try
        {
            return DateTime.SpecifyKind(TimeZoneInfo.ConvertTimeToUtc(unspecified, zone), DateTimeKind.Utc);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    public static string? ExternalOrderId(string? idPedido, string? subpedido)
    {
        var id = BlankToNull(idPedido);
        if (id is null)
            return null;
        var sub = BlankToNull(subpedido);
        return sub is not null && !string.Equals(sub, id, StringComparison.Ordinal) ? id + ":" + sub : id;
    }

    /// <summary>
    /// idAtributoSimples 0 significa produto sem variação. "0" não cai no idSku.
    /// </summary>
    public static string? VariantId(string? idAtributoSimples, string? idSku)
    {
        var value = BlankToNull(idAtributoSimples) ?? BlankToNull(idSku);
        return value is null || value == "0" ? null : value;
    }

    public static bool IsCancelledStatus(string? descricao, string? painel, string? site, string? id)
    {
        var blob = string.Join(' ', new[] { descricao, painel, site, id }.Where(static part => !string.IsNullOrWhiteSpace(part)));
        return blob.Length > 0 && CancelledStatus().IsMatch(blob);
    }

    public static bool IsBonificado(string? paymentLabel)
        => paymentLabel is not null && paymentLabel.Contains("bonific", StringComparison.OrdinalIgnoreCase);

    public static bool IsFreightPromotion(string? tipo)
    {
        var value = tipo?.Trim().ToLowerInvariant();
        return value is not null && FreightPromotions.Contains(value);
    }

    public static bool IsCatalogProductId(string? id)
    {
        var value = id?.Trim();
        return value is not null && CatalogId().IsMatch(value);
    }

    public static string? NormalizeStorefrontUrl(string? raw)
    {
        var text = raw?.Trim() ?? "";
        if (text.Length == 0 || LooksLikeAssetUrl(text))
            return null;

        if (text.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            if (!Uri.TryCreate(text, UriKind.Absolute, out var uri))
                return null;
            if (!uri.Host.Contains('.') || uri.Host.StartsWith('.'))
                return null;
            var builder = new UriBuilder(uri)
            {
                Scheme = "https",
                Port = -1,
                Fragment = "",
            };
            return builder.Uri.AbsoluteUri;
        }

        var path = text.TrimStart('/');
        return path.Length == 0 ? null : path;
    }

    public static string? FirstStorefrontUrl(IEnumerable<string?> values)
    {
        foreach (var value in values)
        {
            var normalized = NormalizeStorefrontUrl(value);
            if (normalized is not null)
                return normalized;
        }

        return null;
    }

    public static TimeSpan RetryWait(bool tooManyRequests, TimeSpan? retryAfter, int attempt)
    {
        if (retryAfter is { } delay && delay > TimeSpan.Zero)
            return delay;
        var baseMs = tooManyRequests ? 3_000d : 500d;
        return TimeSpan.FromMilliseconds(baseMs * Math.Pow(2, attempt));
    }

    public static IReadOnlyList<decimal?> AllocateProductDiscounts(
        IReadOnlyList<UappiDiscountLine> lines,
        UappiDiscountPool order)
    {
        var poolCents = ToCents(
            Positive(order.Coupon)
            + Positive(order.Boleto)
            + Positive(order.Reseller)
            + Positive(order.Voucher)
            + Positive(order.Additional)
            + (order.PromotionIsFreight ? 0 : Positive(order.Promotion)));
        var explicitCents = lines.Select(line => ToCents(line.ExplicitDiscount)).ToArray();
        var explicitSum = explicitCents.Sum();
        var weights = lines.Select(line => line.Gross > 0 ? line.Gross : 0).ToArray();

        long[] lineCents;
        if (explicitSum > 0 && Math.Abs(explicitSum - poolCents) <= 1)
            lineCents = explicitCents;
        else if (explicitSum == 0)
            lineCents = AllocateCents(weights, poolCents);
        else
        {
            var extra = Math.Max(poolCents - explicitSum, 0);
            var allocated = AllocateCents(weights, extra);
            lineCents = explicitCents.Select((value, index) => value + allocated[index]).ToArray();
        }

        return lineCents.Select(cents => cents > 0 ? cents / 100m : (decimal?)null).ToArray();
    }

    public static string? BlankToNull(string? value)
    {
        var trimmed = value?.Trim();
        return string.IsNullOrEmpty(trimmed) ? null : trimmed;
    }

    private static bool LooksLikeAssetUrl(string raw)
        => raw.Contains("/upload/produto/", StringComparison.OrdinalIgnoreCase) || AssetExtension().IsMatch(raw);

    private static long ToCents(decimal value)
    {
        if (value <= 0)
            return 0;
        return (long)Math.Round(value * 100m, 0, MidpointRounding.AwayFromZero);
    }

    private static decimal Positive(decimal value) => value > 0 ? value : 0;

    private static long[] AllocateCents(decimal[] weights, long totalCents)
    {
        if (weights.Length == 0 || totalCents <= 0)
            return new long[weights.Length];

        var safe = weights.Select(weight => weight > 0 ? weight : 0).ToArray();
        var sum = safe.Sum();
        if (sum <= 0)
        {
            var onlyFirst = new long[safe.Length];
            onlyFirst[0] = totalCents;
            return onlyFirst;
        }

        var raw = safe.Select(weight => totalCents * weight / sum).ToArray();
        var floors = raw.Select(value => (long)Math.Floor(value)).ToArray();
        var leftover = totalCents - floors.Sum();
        var order = raw
            .Select((value, index) => (Index: index, Fraction: value - floors[index]))
            .OrderByDescending(entry => entry.Fraction)
            .ThenByDescending(entry => safe[entry.Index])
            .ThenBy(entry => entry.Index)
            .ToArray();
        foreach (var entry in order)
        {
            if (leftover <= 0)
                break;
            floors[entry.Index]++;
            leftover--;
        }

        return floors;
    }

    private static string ReplaceFirstSpace(string text)
    {
        var index = text.IndexOf(' ');
        return index < 0 ? text : string.Concat(text.AsSpan(0, index), "T", text.AsSpan(index + 1));
    }

    [GeneratedRegex(@"(?:[zZ]|[+-]\d{2}:?\d{2})$", RegexOptions.CultureInvariant)]
    private static partial Regex OffsetAtEnd();

    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2} \d{2}:\d{2}", RegexOptions.CultureInvariant)]
    private static partial Regex NaiveDateTime();

    [GeneratedRegex(@"cancelad|canceled|cancelled|reprovad|anulad|voided", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CancelledStatus();

    [GeneratedRegex(@"^\d+$", RegexOptions.CultureInvariant)]
    private static partial Regex CatalogId();

    [GeneratedRegex(@"\.(jpe?g|png|webp|gif|avif|svg|pdf|xlsx|zip)(\?|#|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AssetExtension();
}
