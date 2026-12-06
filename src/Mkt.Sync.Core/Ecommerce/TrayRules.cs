using System.Globalization;
using System.Text.RegularExpressions;

namespace Mkt.Sync.Core.Ecommerce;

/// <summary>
/// Regras puras da coleta Tray. Espelha tray.ts e tray-orders.ts.
/// O par de tokens não é renovado: GET /auth rotaciona o refresh que o Next ainda usa.
/// </summary>
public static partial class TrayRules
{
    public const int PageSize = 50;
    public const int MaxPages = 2000;
    /// <summary>
    /// Detalhes em voo. Quem define o ritmo é o balde de 150/min; este número só
    /// garante que a latência não deixe a coleta abaixo do teto. Com RTT de 2 s,
    /// 4 em voo davam 2 req/s — abaixo dos 2,5 req/s que o balde permite.
    /// </summary>
    public const int DetailConcurrency = 8;

    /// <summary>Páginas de listagem em voo, sob o mesmo balde de 150/min.</summary>
    public const int PageConcurrency = 4;

    /// <summary>
    /// A Tray publica 10 mil requisições por dia por loja, e esse teto é dividido
    /// com o sync do Next. O motor para em 9 mil, com margem, em vez de descobrir
    /// o estouro como uma parede de 429.
    /// </summary>
    public const int DailyRequestBudget = 9_000;
    public const int DayConcurrency = 2;
    public const int RequestsPerMinute = 150;
    public const int MaxRetries = 6;

    public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(40);
    public static readonly TimeSpan RefreshSkew = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan RateWindow = TimeSpan.FromMinutes(1);

    public static string? NormalizeApiAddress(string? raw)
    {
        var value = raw?.Trim() ?? "";
        if (value.Length == 0)
            return null;
        if (!value.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            && !value.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            value = "https://" + value;
        value = value.TrimEnd('/');
        if (!value.EndsWith("/web_api", StringComparison.OrdinalIgnoreCase))
            value += "/web_api";
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || string.IsNullOrEmpty(uri.Host))
            return null;

        var path = uri.AbsolutePath.TrimEnd('/');
        return uri.GetLeftPart(UriPartial.Authority) + path;
    }

    public static string? Hostname(string? apiAddress)
    {
        var normalized = NormalizeApiAddress(apiAddress);
        if (normalized is null || !Uri.TryCreate(normalized, UriKind.Absolute, out var uri))
            return null;
        return string.IsNullOrEmpty(uri.Host) ? null : uri.Host;
    }

    /// <summary>
    /// Mensagem quando a chamada não pode sair. Null libera o access token já gravado.
    /// </summary>
    public static string? CallBlock(DateTime? accessExpiresAt, DateTime? refreshExpiresAt, DateTime nowUtc)
    {
        var now = AsUtc(nowUtc);
        if (refreshExpiresAt is DateTime refresh && AsUtc(refresh) < now)
            return "O refresh_token da Tray expirou. Reautorize o aplicativo na loja.";
        if (accessExpiresAt is not DateTime access || AsUtc(access) - now < RefreshSkew)
            return "Access token da Tray vencido ou dentro da folga de 10 minutos. O motor não renova o token.";
        return null;
    }

    public static string DateFilter(string ymd) => ymd + " 00:00:00," + ymd + " 23:59:59";

    public static string OrdersPath(string dateFilter, int page)
        => "/orders?date=" + Uri.EscapeDataString(dateFilter)
            + "&limit=" + PageSize.ToString(CultureInfo.InvariantCulture)
            + "&page=" + page.ToString(CultureInfo.InvariantCulture)
            + "&sort=id_asc";

    public static string CompletePath(string orderId)
        => "/orders/" + Uri.EscapeDataString(orderId) + "/complete";

    public static Uri RequestUri(string apiAddress, string pathAndQuery, string accessToken)
    {
        var baseAddress = NormalizeApiAddress(apiAddress)
            ?? throw new InvalidOperationException("api_address da Tray ausente.");
        var path = pathAndQuery.StartsWith('/') ? pathAndQuery : "/" + pathAndQuery;
        if (path.StartsWith("/auth", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("A coleta da Tray não chama /auth.");

        var separator = path.Contains('?') ? "&" : "?";
        return new Uri(baseAddress + path + separator + "access_token=" + Uri.EscapeDataString(accessToken));
    }

    /// <summary>
    /// Última página quando <c>paging.total</c> é conhecido. É o mesmo ponto de
    /// parada do laço sequencial, que encerra em <c>page * PageSize &gt;= total</c>.
    /// </summary>
    public static int PageCount(int? total)
    {
        if (total is not int count || count <= 0)
            return 1;
        var pages = (count + PageSize - 1) / PageSize;
        return Math.Clamp(pages, 1, MaxPages);
    }

    public static bool HasAnotherPage(int page, int rowCount, int? total)
        => page < MaxPages && PageContinues(rowCount, page, total);

    public static bool TruncatedAtCap(int page, int rowCount, int? total)
        => page >= MaxPages && PageContinues(rowCount, page, total);

    public static bool IsBlankDate(string? raw)
    {
        var text = BlankToNull(raw);
        return text is not null && BlankDatePattern().IsMatch(text);
    }

    public static DateTime? ParseInstant(string? raw, string? iana)
    {
        var text = BlankToNull(raw);
        if (text is null || IsBlankDate(text))
            return null;

        if (OffsetAtEnd().IsMatch(text))
        {
            var normalized = CompactOffset().Replace(WithTimeSeparator(text), "$1:$2");
            if (DateTimeOffset.TryParse(normalized, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var instant))
                return DateTime.SpecifyKind(instant.UtcDateTime, DateTimeKind.Utc);
            return null;
        }

        if (!DateTime.TryParseExact(
                WithTimeSeparator(text),
                NaiveFormats,
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out var local))
            return null;

        try
        {
            var zone = TimeZoneInfo.FindSystemTimeZoneById(AccountTime.NormalizeTimeZone(iana));
            var utc = TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), zone);
            return DateTime.SpecifyKind(utc, DateTimeKind.Utc);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    public static DateTime? ParseOrderedAt(string? date, string? hour, string? iana)
    {
        if (BlankToNull(date) is null || IsBlankDate(date))
            return null;
        var clock = BlankToNull(hour);
        return ParseInstant(clock is null ? date : date!.Trim() + " " + clock, iana);
    }

    public static bool IsFlagOn(string? value)
        => value == "1" || value == "true";

    public static string? NonZeroId(params string?[] values)
    {
        foreach (var value in values)
        {
            var text = BlankToNull(value);
            if (text is not null && text != "0")
                return text;
        }

        return null;
    }

    public static string? CustomerKey(string? customerId, string? email, string? document, string? phone)
    {
        if (BlankToNull(customerId) is { } id)
            return "trayCustomer:" + id;
        if (BlankToNull(email) is { } mail)
            return "email:" + mail.ToLowerInvariant();
        if (BlankToNull(document) is { } doc)
            return "doc:" + doc;
        if (BlankToNull(phone) is { } number)
            return "phone:" + number;
        return null;
    }

    public static string? CustomerName(string? type, string? companyName, string? name)
        => type == "1"
            ? BlankToNull(companyName) ?? BlankToNull(name)
            : BlankToNull(name) ?? BlankToNull(companyName);

    public static bool IsCancelled(string? statusType, string? status, string? orderStatus, string? displayName)
    {
        var type = BlankToNull(statusType)?.ToLowerInvariant();
        if (type is "canceled" or "cancelled")
            return true;

        var blob = string.Join(
            " ",
            new[] { status, orderStatus, displayName }.Select(BlankToNull).Where(part => part is not null));
        return blob.Length > 0 && CancelledPattern().IsMatch(blob.ToLowerInvariant());
    }

    public static string? PaymentLabel(string? baseLabel, string? methodType, decimal? installment)
    {
        var basis = BlankToNull(baseLabel);
        if (basis is null)
            return null;

        var extras = new List<string>();
        var type = BlankToNull(methodType);
        if (type is not null && !basis.Contains(type, StringComparison.OrdinalIgnoreCase))
            extras.Add(type);
        if (installment is > 1)
            extras.Add(installment.Value.ToString(CultureInfo.InvariantCulture) + "x");
        return extras.Count == 0 ? basis : basis + " (" + string.Join(", ", extras) + ")";
    }

    public static EcommerceCoupon? Coupon(string? code, decimal? discount)
    {
        var text = BlankToNull(code);
        if (text is null)
            return null;
        return new EcommerceCoupon(text, "code", discount, null);
    }

    public static EcommerceCoupon? CouponFromSlash(string? raw)
    {
        var text = BlankToNull(raw);
        if (text is null)
            return null;
        var parts = text.Split('/');
        return Coupon(parts[0], parts.Length > 1 ? ParseDecimal(parts[1]) : null);
    }

    public static (decimal? Discount, decimal? Total) LineAmounts(
        decimal? explicitDiscount,
        decimal? listPrice,
        decimal? unitPrice,
        decimal quantity)
    {
        var multiplier = quantity > 0 ? quantity : 1;
        decimal? priceGap = listPrice is not null && unitPrice is not null && listPrice > unitPrice
            ? (listPrice.Value - unitPrice.Value) * multiplier
            : null;
        var discount = explicitDiscount ?? priceGap;
        decimal? gross = unitPrice is null ? null : unitPrice.Value * multiplier;
        decimal? total = gross is null ? null : gross.Value - (discount ?? 0);
        return (discount, total);
    }

    public static string? StorefrontSlug(string? raw)
    {
        var text = BlankToNull(raw);
        if (text is null)
            return null;
        if (text.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            if (!Uri.TryCreate(text, UriKind.Absolute, out var uri))
                return null;
            var path = uri.AbsolutePath.TrimStart('/');
            return path.Length == 0 ? null : path;
        }

        var stripped = text.TrimStart('/');
        return stripped.Length == 0 ? null : stripped;
    }

    public static string? JoinStatus(params string?[] parts)
    {
        var present = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var part in parts)
        {
            var text = BlankToNull(part);
            if (text is not null && seen.Add(text))
                present.Add(text);
        }

        return present.Count == 0 ? null : string.Join(" / ", present);
    }

    public static decimal? SumPresent(params decimal?[] values)
    {
        decimal total = 0;
        var found = false;
        foreach (var value in values)
        {
            if (value is null)
                continue;
            total += value.Value;
            found = true;
        }

        return found ? total : null;
    }

    public static IReadOnlyList<string>? Distinct(IEnumerable<string?> values)
    {
        var unique = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var value in values)
        {
            var text = BlankToNull(value);
            if (text is not null && seen.Add(text))
                unique.Add(text);
        }

        return unique.Count == 0 ? null : unique;
    }

    public static int? Whole(decimal? value)
        => value is null ? null : (int)Math.Round(value.Value, MidpointRounding.AwayFromZero);

    public static TimeSpan RetryWait(bool tooManyRequests, TimeSpan? retryAfter, int attempt)
    {
        if (retryAfter is { } delay && delay > TimeSpan.Zero)
            return delay;
        var baseMs = tooManyRequests ? 5_000d : 500d;
        return TimeSpan.FromMilliseconds(baseMs * Math.Pow(2, attempt));
    }

    public static EcommerceUtm EmptyUtm() => new(null, null, null, null, null);

    public static string? BlankToNull(string? value)
    {
        var trimmed = value?.Trim();
        return string.IsNullOrEmpty(trimmed) ? null : trimmed;
    }

    public static decimal? ParseDecimal(string? raw)
    {
        var text = BlankToNull(raw)?.Replace(',', '.');
        if (text is null)
            return null;
        return decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
            ? number
            : null;
    }

    private static bool PageContinues(int rowCount, int page, int? total)
    {
        if (rowCount < PageSize)
            return false;
        return total is not int count || (long)page * PageSize < count;
    }

    private static string WithTimeSeparator(string text)
    {
        var index = text.IndexOf(' ');
        return index < 0 ? text : string.Concat(text.AsSpan(0, index), "T", text.AsSpan(index + 1));
    }

    private static DateTime AsUtc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc),
    };

    private static readonly string[] NaiveFormats =
    [
        "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF",
        "yyyy-MM-dd'T'HH:mm:ss",
        "yyyy-MM-dd",
    ];

    [GeneratedRegex(@"^0{4}-0{2}-0{2}", RegexOptions.CultureInvariant)]
    private static partial Regex BlankDatePattern();

    [GeneratedRegex(@"(?:[zZ]|[+-]\d{2}:?\d{2})$", RegexOptions.CultureInvariant)]
    private static partial Regex OffsetAtEnd();

    [GeneratedRegex(@"([+-]\d{2})(\d{2})$", RegexOptions.CultureInvariant)]
    private static partial Regex CompactOffset();

    [GeneratedRegex(@"cancelad|cancelled|canceled|reprovad|anulad|estornad", RegexOptions.CultureInvariant)]
    private static partial Regex CancelledPattern();
}
