using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Mkt.Sync.Core.Ecommerce;

public readonly record struct UoouPaymentSlice(string? MethodType, string? State, decimal? AmountCents);

/// <summary>
/// Regras puras da coleta Uoou. Espelha uoou.ts, uoou-orders.ts e uoou-exchange-credit.ts.
/// </summary>
public static partial class UoouRules
{
    public const int OrdersPageSize = 50;
    public const int MaxPages = 5000;
    public const int MaxProductLookups = 250;
    public const int ProductLookupConcurrency = 2;

    /// <summary>Páginas em voo. O teto de verdade é o limitador de 3 req/s; isto só
    /// garante que a latência da rede não deixe a coleta abaixo dele.</summary>
    public const int PageConcurrency = 3;

    /// <summary>Dias em paralelo. Mesmo valor que estava solto no CLI.</summary>
    public const int DayConcurrency = 2;
    public const int MaxTaxonPages = 20;

    /// <summary>A listagem de taxonomias também pagina: parar na primeira página
    /// descartava em silêncio tudo que passasse de 100 taxonomias.</summary>
    public const int MaxTaxonomyPages = 20;
    public const int TaxonomyPageSize = 100;
    public const int MaxRetries = 6;
    public const int MaxRequestsPerSecond = 3;
    public const int MaxRequestsPerMinute = 180;
    public const string DefaultApiBase = "https://api.uoou.com.br/api/v1";

    public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(40);
    public static readonly TimeSpan RateSafety = TimeSpan.FromMilliseconds(40);
    public static readonly TimeSpan TaxonCacheTtl = TimeSpan.FromMinutes(30);

    public static string ResolveApiBase(string? configBase, string? envBase)
        => NormalizeApiBase(configBase) ?? NormalizeApiBase(envBase) ?? DefaultApiBase;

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

    public static string NormalizeToken(string? raw) => raw?.Trim() ?? "";

    public static string NormalizeChannelCode(string? raw) => raw?.Trim() ?? "";

    /// <summary>
    /// O header autentica, mas a lista traz todos os canais. Vazio na conta não recorta.
    /// Pedido sem código sai quando a conta tem canal.
    /// </summary>
    public static bool MatchesConfiguredChannel(string? orderChannelCode, string? configuredChannelCode)
    {
        var wanted = NormalizeChannelCode(configuredChannelCode).ToLowerInvariant();
        if (wanted.Length == 0)
            return true;
        var code = BlankToNull(orderChannelCode);
        return code is not null && string.Equals(code, wanted, StringComparison.OrdinalIgnoreCase);
    }

    public static string? SalesChannel(string? marketplaceName, string? channelName, string? channelCode)
        => BlankToNull(marketplaceName) ?? BlankToNull(channelName) ?? BlankToNull(channelCode);

    public static bool ExcludeExchangeCredit(string? orderFiltersJson)
    {
        if (string.IsNullOrWhiteSpace(orderFiltersJson))
            return false;
        try
        {
            using var document = JsonDocument.Parse(orderFiltersJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("excludeExchangeCredit", out var flag))
                return false;
            return flag.ValueKind == JsonValueKind.True;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// Crédito de troca deste pedido, em centavos. Zero sem credit_return.
    /// Só pagamentos method_type credit e state completed, nunca acima do total.
    /// </summary>
    public static long AppliedExchangeCreditCents(
        decimal? orderTotalCents,
        IEnumerable<string?> creditTypes,
        IEnumerable<UoouPaymentSlice> payments)
    {
        var hasReturn = false;
        foreach (var type in creditTypes)
        {
            if (string.Equals(BlankToNull(type), "credit_return", StringComparison.OrdinalIgnoreCase))
            {
                hasReturn = true;
                break;
            }
        }

        if (!hasReturn)
            return 0;

        var cap = PositiveCents(orderTotalCents);
        long paid = 0;
        foreach (var payment in payments)
        {
            var method = BlankToNull(payment.MethodType);
            var state = BlankToNull(payment.State);
            if (!string.Equals(method, "credit", StringComparison.OrdinalIgnoreCase)
                || !string.Equals(state, "completed", StringComparison.OrdinalIgnoreCase))
                continue;
            paid += PositiveCents(payment.AmountCents);
        }

        return Math.Min(cap, paid);
    }

    /// <summary>
    /// Rateia o crédito pelo total de cada linha. O que cobriu frete não deixa item negativo.
    /// Null permanece null.
    /// </summary>
    public static IReadOnlyList<decimal?> SubtractExchangeCreditFromLines(
        IReadOnlyList<decimal?> lineTotals,
        long creditCents)
    {
        var weights = lineTotals.Select(value =>
        {
            if (value is null || value <= 0)
                return 0L;
            return (long)Math.Round(value.Value * 100m, MidpointRounding.AwayFromZero);
        }).ToArray();
        var sum = weights.Sum();
        var deduction = Math.Min(Math.Max(0L, creditCents), sum);
        var taken = new long[weights.Length];
        if (deduction > 0 && sum > 0)
        {
            var raw = weights.Select(weight => deduction * (decimal)weight / sum).ToArray();
            var floors = raw.Select(value => (long)Math.Floor(value)).ToArray();
            var leftover = deduction - floors.Sum();
            var order = raw
                .Select((value, index) => (
                    Index: index,
                    Fraction: value - floors[index],
                    Room: weights[index] - floors[index]))
                .OrderByDescending(entry => entry.Fraction)
                .ThenByDescending(entry => entry.Room)
                .ToArray();
            foreach (var entry in order)
            {
                if (leftover <= 0)
                    break;
                if (entry.Room <= 0)
                    continue;
                floors[entry.Index]++;
                leftover--;
            }

            for (var index = 0; index < floors.Length; index++)
                taken[index] = Math.Min(floors[index], weights[index]);
        }

        return lineTotals.Select((value, index) =>
        {
            if (value is null)
                return (decimal?)null;
            return (weights[index] - taken[index]) / 100m;
        }).ToArray();
    }

    public static decimal? CentsToAmount(decimal? cents)
        => cents is null ? null : cents.Value / 100m;

    public static long PositiveCents(decimal? value)
    {
        if (value is null || value <= 0)
            return 0;
        return (long)Math.Round(value.Value, MidpointRounding.AwayFromZero);
    }

    public static decimal? DiscountsTotal(decimal? promotionCents, decimal? paymentCents)
    {
        if (promotionCents is null && paymentCents is null)
            return null;
        var promotion = CentsToAmount(promotionCents) ?? 0;
        var payment = CentsToAmount(paymentCents) ?? 0;
        return Math.Max(0, -promotion) + Math.Max(0, -payment);
    }

    /// <summary>
    /// Data com offset vale como veio. Data sem offset é hora local da loja.
    /// </summary>
    public static DateTime? ParseInstant(string? raw, string? iana)
    {
        var text = raw?.Trim();
        if (string.IsNullOrEmpty(text))
            return null;

        var hasOffset = OffsetAtEnd().IsMatch(text);
        var iso = NaiveDateTime().IsMatch(text) ? ReplaceFirstSpace(text) : text;
        if (CompactOffset().IsMatch(iso))
            iso = CompactOffset().Replace(iso, "$1:$2");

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

    public static bool HasMorePages(int page, int itemsLength, int? pages, int? limit)
    {
        if (itemsLength == 0)
            return false;
        if (pages is int totalPages)
            return page < totalPages;
        var effective = limit ?? OrdersPageSize;
        return itemsLength >= effective;
    }

    public static string OrdersPath(string fromYmd, string toYmd, int page)
    {
        return "/orders/?page=" + page.ToString(CultureInfo.InvariantCulture)
            + "&limit=" + OrdersPageSize.ToString(CultureInfo.InvariantCulture)
            + "&criteria%5BcompletedAtFrom%5D=" + Uri.EscapeDataString(fromYmd)
            + "&criteria%5BcompletedAtTo%5D=" + Uri.EscapeDataString(toYmd);
    }

    public static string? StoreHostname(string? storeUrl)
    {
        var raw = storeUrl?.Trim();
        if (string.IsNullOrEmpty(raw))
            return null;
        var withScheme = raw.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || raw.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            ? raw
            : "https://" + raw;
        return Uri.TryCreate(withScheme, UriKind.Absolute, out var uri) && !string.IsNullOrEmpty(uri.Host)
            ? uri.Host
            : null;
    }

    public static string? ProductSlug(string? preferredLocale, IReadOnlyList<(string Locale, string? Slug)> translations)
    {
        var preferred = BlankToNull(preferredLocale);
        if (preferred is not null)
        {
            foreach (var (locale, slug) in translations)
            {
                if (string.Equals(locale, preferred, StringComparison.Ordinal) && BlankToNull(slug) is { } found)
                    return found;
            }
        }

        foreach (var (locale, slug) in translations)
        {
            if (string.Equals(locale, "pt_BR", StringComparison.Ordinal) && BlankToNull(slug) is { } found)
                return found;
        }

        foreach (var (_, slug) in translations)
        {
            if (BlankToNull(slug) is { } found)
                return found;
        }

        return null;
    }

    public static string? ProductBrand(IEnumerable<(string? Code, string? Name, string? Value)> attributes)
    {
        foreach (var (code, name, value) in attributes)
        {
            var key = $"{code?.Trim() ?? ""} {name?.Trim() ?? ""}".Trim().ToLowerInvariant();
            if (key.Length == 0 || (!BrandExact().IsMatch(key) && !BrandWord().IsMatch(key)))
                continue;
            var text = BlankToNull(value);
            if (text is not null)
                return text;
        }

        return null;
    }

    public static bool Within(DateTime instant, DateTime from, DateTime to)
        => instant >= from && instant <= to;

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

    private static string ReplaceFirstSpace(string text)
    {
        var index = text.IndexOf(' ');
        return index < 0 ? text : string.Concat(text.AsSpan(0, index), "T", text.AsSpan(index + 1));
    }

    [GeneratedRegex(@"(?:[zZ]|[+-]\d{2}:?\d{2})$", RegexOptions.CultureInvariant)]
    private static partial Regex OffsetAtEnd();

    [GeneratedRegex(@"([+-]\d{2})(\d{2})$", RegexOptions.CultureInvariant)]
    private static partial Regex CompactOffset();

    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2} \d{2}:\d{2}", RegexOptions.CultureInvariant)]
    private static partial Regex NaiveDateTime();

    [GeneratedRegex(@"^(marca|brand|fabricante)$", RegexOptions.CultureInvariant)]
    private static partial Regex BrandExact();

    [GeneratedRegex(@"\b(marca|brand)\b", RegexOptions.CultureInvariant)]
    private static partial Regex BrandWord();
}
