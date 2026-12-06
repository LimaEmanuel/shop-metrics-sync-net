using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Mkt.Sync.Core.Ecommerce;

/// <summary>
/// Regras puras da coleta Nuvemshop. Espelha nuvemshop.ts e nuvemshop-orders.ts.
/// </summary>
public static partial class NuvemshopRules
{
    public const int OrdersPageSize = 200;
    public const int MaxPages = 1000;
    public const int MaxRetries = 6;
    public const int BucketCapacity = 40;
    public const int DayConcurrency = 3;

    /// <summary>
    /// Páginas em voo no caminho sem cursor <c>Link</c>, onde o número da próxima
    /// página é determinístico. Cabe na rajada de 40 do balde da loja.
    /// </summary>
    public const int PageConcurrency = 4;
    public const double RefillPerSecond = 2;
    public const string DefaultApiBase = "https://api.tiendanube.com";
    public const string DefaultUserAgent = "mkt-dashboard (emanuel@increase.com.br)";

    public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(40);

    public static string ResolveApiBase(string? envBase)
    {
        var value = BlankToNull(envBase)?.TrimEnd('/');
        return value ?? DefaultApiBase;
    }

    public static string UserAgent(string? envValue)
        => BlankToNull(envValue) ?? DefaultUserAgent;

    public static string NormalizeStoreId(string? raw) => raw?.Trim() ?? "";

    public static bool IsValidStoreId(string? raw)
        => StoreIdPattern().IsMatch(NormalizeStoreId(raw));

    public static string BaseUrl(string? envBase, string storeId)
    {
        var id = NormalizeStoreId(storeId);
        if (!IsValidStoreId(id))
            throw new InvalidOperationException("store_id da Nuvemshop inválido (use o ID numérico).");
        return ResolveApiBase(envBase) + "/v1/" + id;
    }

    public static (string Min, string Max) CreatedAtWindow(string timeZone, string ymd)
    {
        var bounds = AccountTime.DayBounds(timeZone, ymd);
        return (AccountTime.ToJsIso(bounds.From), AccountTime.ToJsIso(bounds.To));
    }

    public static string OrdersPath(string createdAtMin, string createdAtMax, int page)
    {
        return "/orders?created_at_min=" + Uri.EscapeDataString(createdAtMin)
            + "&created_at_max=" + Uri.EscapeDataString(createdAtMax)
            + "&per_page=" + OrdersPageSize.ToString(CultureInfo.InvariantCulture)
            + "&page=" + page.ToString(CultureInfo.InvariantCulture)
            + "&status=any&sort_by=created-at-ascending";
    }

    /// <summary>
    /// Segue o cursor do header Link. Sem cursor, só avança quando a página veio cheia.
    /// </summary>
    public static string? NextRequest(string? linkNext, int rowCount, int pageFetched, string createdAtMin, string createdAtMax)
    {
        var link = BlankToNull(linkNext);
        if (link is not null)
            return link;
        if (rowCount == OrdersPageSize && pageFetched < MaxPages)
            return OrdersPath(createdAtMin, createdAtMax, pageFetched + 1);
        return null;
    }

    public static string? ParseNextLink(string? linkHeader)
    {
        if (string.IsNullOrWhiteSpace(linkHeader))
            return null;
        foreach (var part in linkHeader.Split(','))
        {
            var match = NextLinkPattern().Match(part);
            if (match.Success)
                return match.Groups[1].Value;
        }

        return null;
    }

    public static string? Localized(JsonElement? element, string? preferred)
    {
        if (element is null)
            return null;
        var value = element.Value;
        if (value.ValueKind == JsonValueKind.String)
            return BlankToNull(value.GetString());
        if (value.ValueKind != JsonValueKind.Object)
            return null;

        var preferredKey = BlankToNull(preferred);
        if (preferredKey is not null
            && value.TryGetProperty(preferredKey, out var preferredValue)
            && preferredValue.ValueKind == JsonValueKind.String
            && BlankToNull(preferredValue.GetString()) is { } found)
            return found;

        foreach (var property in value.EnumerateObject())
        {
            if (property.Value.ValueKind == JsonValueKind.String
                && BlankToNull(property.Value.GetString()) is { } text)
                return text;
        }

        return null;
    }

    /// <summary>
    /// 0 é falso no JavaScript. A string "0" é verdadeira e vira app:0.
    /// </summary>
    public static string? SalesChannel(JsonElement? appId)
    {
        if (appId is null)
            return null;
        var value = appId.Value;
        switch (value.ValueKind)
        {
            case JsonValueKind.Number:
                if (value.TryGetInt64(out var integer))
                    return integer == 0 ? null : "app:" + integer.ToString(CultureInfo.InvariantCulture);
                if (value.TryGetDecimal(out var number) && number != 0)
                    return "app:" + number.ToString(CultureInfo.InvariantCulture);
                return null;
            case JsonValueKind.String:
                var text = value.GetString();
                if (string.IsNullOrEmpty(text))
                    return null;
                var channel = ("app:" + text).Trim();
                return channel.Length == 0 ? null : channel;
            case JsonValueKind.True:
                return "app:true";
            default:
                return null;
        }
    }

    public static string? CustomerKey(string? customerId, string? email, string? document, string? phone)
    {
        if (BlankToNull(customerId) is { } id)
            return "nuvemshopCustomer:" + id;
        if (BlankToNull(email) is { } mail)
            return "email:" + mail.ToLowerInvariant();
        if (BlankToNull(document) is { } doc)
            return "doc:" + doc;
        if (BlankToNull(phone) is { } number)
            return "phone:" + number;
        return null;
    }

    public static string? JoinStatus(string? payment, string? shipping)
    {
        var parts = new List<string>(2);
        if (BlankToNull(payment) is { } paid)
            parts.Add(paid);
        if (BlankToNull(shipping) is { } sent)
            parts.Add(sent);
        return parts.Count == 0 ? null : string.Join(" / ", parts);
    }

    public static decimal? ShippingTotal(decimal? customerCost, decimal? shipping)
        => customerCost ?? shipping;

    /// <summary>
    /// Quantidade positiva multiplica o preço. Zero ou negativa deixa o preço unitário.
    /// </summary>
    public static decimal? LineTotal(decimal quantity, decimal? unitPrice)
        => quantity > 0 && unitPrice is not null ? unitPrice * quantity : unitPrice;

    public static EcommerceUtm UtmFromNote(string? note)
    {
        var text = BlankToNull(note);
        if (text is null)
            return EmptyUtm();
        return new EcommerceUtm(
            UtmValue(text, "utm_source"),
            UtmValue(text, "utm_medium"),
            UtmValue(text, "utm_campaign"),
            UtmValue(text, "utm_term"),
            UtmValue(text, "utm_content"));
    }

    public static IReadOnlyList<string> DistinctCodes(IEnumerable<string?> codes)
    {
        var unique = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var code in codes)
        {
            var text = BlankToNull(code);
            if (text is not null && seen.Add(text))
                unique.Add(text);
        }

        return unique;
    }

    /// <summary>
    /// Data com offset vale como veio. Data pura é meia-noite UTC.
    /// Hora sem offset também fica em UTC: o sync do Next usa <c>new Date</c>
    /// e o worker de produção roda na Vercel, em UTC.
    /// </summary>
    public static DateTime? ParseInstant(string? raw)
    {
        var text = BlankToNull(raw);
        if (text is null)
            return null;

        if (OffsetAtEnd().IsMatch(text))
        {
            var normalized = CompactOffset().Replace(ReplaceFirstSpace(text), "$1:$2");
            if (DateTimeOffset.TryParse(
                    normalized,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind,
                    out var instant))
                return DateTime.SpecifyKind(instant.UtcDateTime, DateTimeKind.Utc);
            return null;
        }

        if (DateOnlyPattern().IsMatch(text)
            && DateTime.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var date))
            return DateTime.SpecifyKind(date, DateTimeKind.Utc);

        var naive = ReplaceFirstSpace(text);
        if (!DateTime.TryParseExact(
                naive,
                NaiveFormats,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var utc))
            return null;

        return DateTime.SpecifyKind(utc, DateTimeKind.Utc);
    }

    public static TimeSpan RetryWait(bool tooManyRequests, TimeSpan? retryAfter, int attempt)
    {
        if (retryAfter is { } delay && delay > TimeSpan.Zero)
            return delay;
        var baseMs = tooManyRequests ? 3_000d : 500d;
        return TimeSpan.FromMilliseconds(baseMs * Math.Pow(2, attempt));
    }

    public static string? BlankToNull(string? value)
    {
        var trimmed = value?.Trim();
        return string.IsNullOrEmpty(trimmed) ? null : trimmed;
    }

    private static EcommerceUtm EmptyUtm() => new(null, null, null, null, null);

    private static string? UtmValue(string note, string key)
    {
        var match = Regex.Match(
            note,
            key + @"\s*[=:]\s*([^&\n;,]+)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return match.Success ? BlankToNull(match.Groups[1].Value) : null;
    }

    private static string ReplaceFirstSpace(string text)
    {
        var index = text.IndexOf(' ');
        return index < 0 ? text : string.Concat(text.AsSpan(0, index), "T", text.AsSpan(index + 1));
    }

    private static readonly string[] NaiveFormats =
    [
        "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF",
        "yyyy-MM-dd'T'HH:mm:ss",
    ];

    [GeneratedRegex(@"^\d+$", RegexOptions.CultureInvariant)]
    private static partial Regex StoreIdPattern();

    [GeneratedRegex(@"<([^>]+)>\s*;\s*rel=""?next""?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NextLinkPattern();

    [GeneratedRegex(@"(?:[zZ]|[+-]\d{2}:?\d{2})$", RegexOptions.CultureInvariant)]
    private static partial Regex OffsetAtEnd();

    [GeneratedRegex(@"([+-]\d{2})(\d{2})$", RegexOptions.CultureInvariant)]
    private static partial Regex CompactOffset();

    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}$", RegexOptions.CultureInvariant)]
    private static partial Regex DateOnlyPattern();
}
