using System.Globalization;
using System.Text.Json;

namespace Mkt.Sync.Core.Merchant;

/// <summary>
/// Regras puras da Merchant API v1. Relatórios em
/// <c>reports/v1</c>, saúde do feed em <c>issueresolution/v1</c>.
/// Conversões de <c>product_performance_view</c> só existem para ORGANIC.
/// </summary>
public static class MerchantRules
{
    public const string Platform = "merchant";
    public const string Country = "BR";
    public const int PageSize = 5_000;
    public const int MaxPages = 20;
    public const int TopLimit = 20;
    public const int PricePageSize = 1_000;
    public const int SamplePageSize = 250;
    public const int BestSellerPageSize = 100;
    public const int MaxAttempts = 3;
    public const int InFlight = 4;
    public const int MaxSamples = 3;

    public static readonly TimeSpan TokenLifetime = TimeSpan.FromMinutes(40);
    public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(90);

    private static readonly string[] ReportingContextPriority =
    [
        "FREE_LISTINGS_AND_SHOPPING_ADS",
        "FREE_LISTINGS",
        "SHOPPING_ADS",
        "FREE_LOCAL_LISTINGS",
        "LOCAL_INVENTORY_ADS",
        "DISCOVERY_ADS",
        "DEMAND_GEN_ADS",
    ];

    public static string NormalizeSort(string? sortBy)
    {
        var sort = string.IsNullOrWhiteSpace(sortBy) ? "clicks" : sortBy.Trim().ToLowerInvariant();
        return sort is "clicks" or "impressions" or "ctr"
            ? sort
            : throw new ArgumentException("sortBy inválido. Use clicks, impressions ou ctr.");
    }

    public static string PerformanceQuery(string from, string to)
    {
        var start = RequireYmd(from);
        var end = RequireYmd(to);
        return "SELECT date, marketing_method, impressions, clicks, click_through_rate, conversions, conversion_value "
            + "FROM product_performance_view WHERE date BETWEEN '" + start + "' AND '" + end + "'";
    }

    public static string TopProductsQuery(string from, string to, string sortBy)
    {
        var start = RequireYmd(from);
        var end = RequireYmd(to);
        var order = NormalizeSort(sortBy) switch
        {
            "impressions" => "impressions",
            "ctr" => "click_through_rate",
            _ => "clicks",
        };
        return "SELECT offer_id, title, impressions, clicks, click_through_rate, conversions, conversion_value "
            + "FROM product_performance_view WHERE date BETWEEN '" + start + "' AND '" + end + "' "
            + "ORDER BY " + order + " DESC";
    }

    public static string PriceQuery()
        => """
           SELECT id, offer_id, title, brand, category_l1, price, benchmark_price, report_country_code
           FROM price_competitiveness_product_view
           WHERE report_country_code = 'BR'
           """;

    public static string BestSellersQuery()
        => """
           SELECT report_date, report_granularity, report_country_code, report_category_id, rank, previous_rank,
                  relative_demand, previous_relative_demand, relative_demand_change, title, brand,
                  category_l1, category_l2, inventory_status, brand_inventory_status
           FROM best_sellers_product_cluster_view
           WHERE report_granularity = 'WEEKLY' AND report_country_code = 'BR'
           ORDER BY rank
           """;

    public static string DisapprovedProductsQuery()
        => """
           SELECT id, offer_id, title, aggregated_reporting_context_status, item_issues
           FROM product_view
           WHERE aggregated_reporting_context_status = 'NOT_ELIGIBLE_OR_DISAPPROVED'
           """;

    public static bool IsGcpNotRegistered(string? message)
        => message is not null
           && message.Contains("is not registered with the merchant account", StringComparison.OrdinalIgnoreCase);

    public static IReadOnlyList<MerchantMetricRow> ParseTotals(JsonElement results)
        => ParsePerformance(results)
            .GroupBy(row => row.Date + "\u001f" + row.MarketingMethod, StringComparer.Ordinal)
            .Select(group => SumTotals(group))
            .ToArray();

    public static IReadOnlyList<MerchantDailyPoint> Daily(IReadOnlyList<MerchantMetricRow> rows)
        => rows
            .Where(row => row.Date.Length > 0)
            .GroupBy(row => row.Date, StringComparer.Ordinal)
            .Select(group => Point(group.Key, group))
            .OrderBy(point => point.Date, StringComparer.Ordinal)
            .ToArray();

    public static MerchantPerformanceTotals Sum(IReadOnlyList<MerchantDailyPoint> days)
    {
        long impressions = 0;
        long clicks = 0;
        decimal conversions = 0;
        decimal value = 0;
        foreach (var day in days)
        {
            impressions += day.Impressions;
            clicks += day.Clicks;
            conversions += day.Conversions;
            value += day.ConversionValue;
        }

        return new MerchantPerformanceTotals(impressions, clicks, Percent(clicks, impressions), conversions, value);
    }

    public static IReadOnlyList<MerchantTopProduct> Top(JsonElement results, string sortBy)
    {
        var sort = NormalizeSort(sortBy);
        var grouped = new Dictionary<string, MutableOffer>(StringComparer.Ordinal);
        foreach (var element in Items(results))
        {
            var view = View(element, "productPerformanceView");
            if (view.ValueKind != JsonValueKind.Object)
                continue;
            var offer = Text(view, "offerId");
            if (offer.Length == 0)
                continue;
            if (!grouped.TryGetValue(offer, out var row))
            {
                row = new MutableOffer(offer);
                grouped[offer] = row;
            }

            var title = Text(view, "title");
            if (row.Title.Length == 0 && title.Length > 0)
                row.Title = title;
            row.Impressions += Long(view, "impressions");
            row.Clicks += Long(view, "clicks");
            var conversions = OptionalDecimal(view, "conversions");
            var price = ReadPrice(view, "conversionValue");
            if (conversions is not null)
                row.Conversions = (row.Conversions ?? 0) + conversions.Value;
            if (price.Amount is not null)
                row.ConversionValue = (row.ConversionValue ?? 0) + price.Amount.Value;
        }

        return grouped.Values
            .Where(row => row.Impressions > 0 || row.Clicks > 0)
            .Select(row => new MerchantTopProduct(
                row.OfferId,
                row.Title.Length == 0 ? row.OfferId : row.Title,
                row.Impressions,
                row.Clicks,
                Percent(row.Clicks, row.Impressions),
                row.Conversions ?? 0,
                row.ConversionValue ?? 0,
                Percent(row.Conversions ?? 0, row.Clicks)))
            .OrderByDescending(row => sort switch
            {
                "impressions" => row.Impressions,
                "ctr" => row.Ctr,
                _ => row.Clicks,
            })
            .Take(TopLimit)
            .ToArray();
    }

    public static IReadOnlyList<MerchantPriceView> PriceViews(IReadOnlyList<MerchantPriceRow> rows)
        => rows
            .Select(row =>
            {
                var diff = row.BenchmarkPrice > 0
                    ? (row.Price - row.BenchmarkPrice) / row.BenchmarkPrice * 100m
                    : 0m;
                var status = diff < -5m ? "competitive" : diff > 5m ? "above" : "average";
                return new MerchantPriceView(
                    row.OfferId,
                    row.Title,
                    row.Brand,
                    row.CategoryL1,
                    row.Price,
                    row.CurrencyCode,
                    row.BenchmarkPrice,
                    row.BenchmarkCurrencyCode,
                    diff,
                    status);
            })
            .OrderByDescending(row => row.DiffPct)
            .ToArray();

    public static MerchantPriceSummary PriceSummary(IReadOnlyList<MerchantPriceView> rows)
    {
        var below = rows.Count(row => row.Status == "competitive");
        var at = rows.Count(row => row.Status == "average");
        var above = rows.Count(row => row.Status == "above");
        var monitored = rows.Count;
        decimal Share(int count) => monitored > 0 ? count * 100m / monitored : 0m;
        return new MerchantPriceSummary(monitored, below, at, above, Share(below), Share(at), Share(above));
    }

    public static IReadOnlyList<MerchantIssueView> IssueViews(MerchantFeedHealth health)
        => health.Issues
            .Select(issue => new MerchantIssueView(
                issue.Description,
                issue.Severity is "DISAPPROVED" or "CRITICAL" or "ERROR" ? "critical" : "warning",
                issue.AffectedCount,
                health.Total > 0 ? issue.AffectedCount * 100d / health.Total : 0d,
                issue.SampleProducts))
            .OrderByDescending(issue => issue.AffectedCount)
            .ToArray();

    public static MerchantLiveReport Report(
        string sortBy,
        IReadOnlyList<MerchantMetricRow> totals,
        JsonElement topProducts,
        MerchantFeedHealth health,
        IReadOnlyList<MerchantPriceRow> prices,
        IReadOnlyList<MerchantBestSellerRow> bestSellers)
    {
        var sort = NormalizeSort(sortBy);
        var daily = Daily(totals);
        var priced = PriceViews(prices);
        return new MerchantLiveReport(
            Feed(health, "ok"),
            IssueViews(health),
            Sum(daily),
            daily,
            Top(topProducts, sort),
            sort,
            bestSellers.Select(row => new MerchantBestSellerView(
                row.Title,
                row.Brand,
                row.CategoryL1,
                row.CategoryL2,
                row.Rank,
                row.PreviousRank,
                row.RelativeDemand,
                row.PreviousRelativeDemand,
                row.RelativeDemandChange,
                row.InventoryStatus,
                row.BrandInventoryStatus)).ToArray(),
            priced,
            PriceSummary(priced));
    }

    public static MerchantLiveReport Unregistered(string sortBy)
    {
        var sort = NormalizeSort(sortBy);
        var emptyHealth = new MerchantFeedHealth(0, 0, 0, 0, 0, "", false, [], []);
        return new MerchantLiveReport(
            Feed(emptyHealth, "missing"),
            [],
            new MerchantPerformanceTotals(0, 0, 0, 0, 0),
            [],
            [],
            sort,
            [],
            [],
            new MerchantPriceSummary(0, 0, 0, 0, 0, 0, 0));
    }

    private static MerchantFeedHealthView Feed(MerchantFeedHealth health, string registrationStatus)
        => new(
            health.Total,
            health.Approved,
            health.Disapproved,
            health.Pending,
            health.WithWarnings,
            health.ByDestination,
            health.PrimaryReportingContext,
            health.HasIssuesWithoutStats,
            registrationStatus);

    private static MerchantDailyPoint Point(string date, IEnumerable<MerchantMetricRow> rows)
    {
        long impressions = 0;
        long clicks = 0;
        decimal conversions = 0;
        decimal value = 0;
        foreach (var row in rows)
        {
            impressions += row.Impressions;
            clicks += row.Clicks;
            conversions += row.Conversions ?? 0;
            value += row.ConversionValue ?? 0;
        }

        return new MerchantDailyPoint(date, impressions, clicks, Percent(clicks, impressions), conversions, value);
    }

    private static decimal Percent(long part, long whole)
        => whole > 0 ? decimal.Round(part * 100m / whole, 4, MidpointRounding.AwayFromZero) : 0m;

    private static decimal Percent(decimal part, long whole)
        => whole > 0 ? decimal.Round(part * 100m / whole, 4, MidpointRounding.AwayFromZero) : 0m;

    public static IReadOnlyList<MerchantPriceRow> ParsePrices(JsonElement results)
    {
        var rows = new List<MerchantPriceRow>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var element in Items(results))
        {
            var view = View(element, "priceCompetitivenessProductView");
            if (view.ValueKind != JsonValueKind.Object)
                continue;
            var country = Text(view, "reportCountryCode");
            if (!country.Equals(Country, StringComparison.OrdinalIgnoreCase))
                continue;
            var offer = Text(view, "offerId");
            if (offer.Length == 0 || !seen.Add(offer))
                continue;
            var price = ReadPrice(view, "price");
            var benchmark = ReadPrice(view, "benchmarkPrice");
            if (price.Amount is null || benchmark.Amount is null)
                continue;
            rows.Add(new MerchantPriceRow(
                offer,
                Text(view, "title"),
                Text(view, "brand"),
                Text(view, "categoryL1"),
                price.Amount.Value,
                price.Currency ?? "BRL",
                benchmark.Amount.Value,
                benchmark.Currency ?? price.Currency ?? "BRL",
                Country));
        }

        return rows;
    }

    public static IReadOnlyList<MerchantBestSellerRow> ParseBestSellers(JsonElement results)
    {
        var rows = new List<MerchantBestSellerRow>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var element in Items(results))
        {
            var view = View(element, "bestSellersProductClusterView");
            if (view.ValueKind != JsonValueKind.Object)
                continue;
            var date = ReadDate(view, "reportDate");
            var country = Text(view, "reportCountryCode");
            if (date.Length == 0 || !country.Equals(Country, StringComparison.OrdinalIgnoreCase))
                continue;
            var category = Text(view, "reportCategoryId");
            var rank = (int)Long(view, "rank");
            var key = date + "\u001f" + category + "\u001f" + rank.ToString(CultureInfo.InvariantCulture);
            if (!seen.Add(key))
                continue;
            var previous = view.TryGetProperty("previousRank", out var previousRank) && previousRank.ValueKind is not JsonValueKind.Null and not JsonValueKind.Undefined
                ? (int?)Long(view, "previousRank")
                : null;
            rows.Add(new MerchantBestSellerRow(
                date,
                Country,
                category,
                rank,
                previous,
                Text(view, "relativeDemand"),
                Text(view, "previousRelativeDemand"),
                Text(view, "relativeDemandChange"),
                Text(view, "title"),
                Text(view, "brand"),
                Text(view, "categoryL1"),
                Text(view, "categoryL2"),
                Text(view, "inventoryStatus"),
                Text(view, "brandInventoryStatus")));
        }

        return rows;
    }

    public static MerchantFeedHealth BuildFeedHealth(JsonElement aggregateStatuses, JsonElement productViews)
    {
        var statuses = Items(aggregateStatuses).ToArray();
        var byDestination = new List<MerchantDestination>();
        var totalsByContext = new Dictionary<string, (int Approved, int Pending, int Disapproved)>(StringComparer.Ordinal);
        var issues = new Dictionary<string, MutableIssue>(StringComparer.Ordinal);

        foreach (var entry in statuses)
        {
            var context = Text(entry, "reportingContext");
            if (context.Length == 0)
                context = "UNKNOWN";
            var stats = entry.TryGetProperty("stats", out var statsElement) ? statsElement : default;
            var approved = Count(stats, "activeCount");
            var pending = Count(stats, "pendingCount");
            var disapproved = Count(stats, "disapprovedCount");
            byDestination.Add(new MerchantDestination(context, Text(entry, "country"), approved, pending, disapproved));
            totalsByContext.TryGetValue(context, out var acc);
            totalsByContext[context] = (acc.Approved + approved, acc.Pending + pending, acc.Disapproved + disapproved);

            if (!entry.TryGetProperty("itemLevelIssues", out var itemIssues) || itemIssues.ValueKind != JsonValueKind.Array)
                continue;
            foreach (var issue in itemIssues.EnumerateArray())
            {
                var description = Text(issue, "description");
                var code = Text(issue, "code");
                var key = description.Length > 0 ? description : code;
                if (key.Length == 0)
                    key = "unknown";
                var count = (int)Long(issue, "productCount");
                if (!issues.TryGetValue(key, out var existing))
                {
                    existing = new MutableIssue(key, Text(issue, "severity"), code);
                    issues[key] = existing;
                }

                if (count > existing.AffectedCount)
                    existing.AffectedCount = count;
            }
        }

        var primary = "";
        foreach (var context in ReportingContextPriority)
        {
            if (totalsByContext.TryGetValue(context, out var totals) && totals.Approved + totals.Pending + totals.Disapproved > 0)
            {
                primary = context;
                break;
            }
        }

        if (primary.Length == 0)
        {
            var best = 0;
            foreach (var (context, totals) in totalsByContext)
            {
                var sum = totals.Approved + totals.Pending + totals.Disapproved;
                if (sum > best)
                {
                    best = sum;
                    primary = context;
                }
            }
        }

        totalsByContext.TryGetValue(primary, out var primaryTotals);
        var total = primaryTotals.Approved + primaryTotals.Pending + primaryTotals.Disapproved;
        AttachSamples(issues, productViews);

        var built = issues.Values
            .Select(issue => new MerchantIssue(issue.Description, issue.Severity.Length == 0 ? "NOT_IMPACTED" : issue.Severity, issue.AffectedCount, issue.Samples))
            .ToArray();
        return new MerchantFeedHealth(
            total,
            primaryTotals.Approved,
            primaryTotals.Disapproved,
            primaryTotals.Pending,
            WarningCount(built),
            primary,
            total == 0 && built.Length > 0,
            byDestination,
            built);
    }

    /// <summary>
    /// A amostra de produtos é só de reprovados, então não dá para extrapolar
    /// um percentual. O número gravado é o maior productCount entre issues que
    /// não reprovam o produto.
    /// </summary>
    public static int WarningCount(IReadOnlyList<MerchantIssue> issues)
    {
        var max = 0;
        foreach (var issue in issues)
        {
            if (issue.Severity is "DISAPPROVED" or "CRITICAL" or "ERROR")
                continue;
            if (issue.AffectedCount > max)
                max = issue.AffectedCount;
        }

        return max;
    }

    public static string RequireYmd(string value)
    {
        if (value is null
            || value.Length != 10
            || !DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
            throw new ArgumentException("Data inválida. Use YYYY-MM-DD.");
        return value;
    }

    private static void AttachSamples(Dictionary<string, MutableIssue> issues, JsonElement productViews)
    {
        var byCode = new Dictionary<string, MutableIssue>(StringComparer.Ordinal);
        foreach (var issue in issues.Values)
        {
            if (issue.Code.Length > 0)
                byCode.TryAdd(issue.Code, issue);
        }

        foreach (var element in Items(productViews))
        {
            var view = View(element, "productView");
            if (view.ValueKind != JsonValueKind.Object)
                continue;
            var label = Text(view, "title");
            if (label.Length == 0)
                label = Text(view, "offerId");
            if (label.Length == 0 || !view.TryGetProperty("itemIssues", out var itemIssues) || itemIssues.ValueKind != JsonValueKind.Array)
                continue;

            foreach (var issue in itemIssues.EnumerateArray())
            {
                var code = issue.TryGetProperty("type", out var type) ? Text(type, "code") : Text(issue, "code");
                var description = Text(issue, "description");
                MutableIssue? target = null;
                if (code.Length > 0)
                    byCode.TryGetValue(code, out target);
                if (target is null && description.Length > 0)
                    issues.TryGetValue(description, out target);
                if (target is null)
                {
                    var key = description.Length > 0 ? description : code;
                    if (key.Length == 0)
                        continue;
                    var severity = issue.TryGetProperty("severity", out var severityElement)
                        ? Text(severityElement, "aggregatedSeverity")
                        : "";
                    target = new MutableIssue(key, severity, code) { AffectedCount = 1 };
                    issues[key] = target;
                    if (code.Length > 0)
                        byCode.TryAdd(code, target);
                }

                if (target.Samples.Count < MaxSamples && !target.Samples.Contains(label, StringComparer.Ordinal))
                    target.Samples.Add(label);
            }
        }
    }

    private static IReadOnlyList<MerchantMetricRow> ParsePerformance(JsonElement results)
    {
        var rows = new List<MerchantMetricRow>();
        foreach (var element in Items(results))
        {
            var view = View(element, "productPerformanceView");
            if (view.ValueKind != JsonValueKind.Object)
                continue;
            var date = ReadDate(view, "date");
            if (date.Length == 0)
                continue;
            var price = ReadPrice(view, "conversionValue");
            rows.Add(new MerchantMetricRow(
                date,
                Method(view),
                Long(view, "impressions"),
                Long(view, "clicks"),
                Ratio(view, "clickThroughRate"),
                OptionalDecimal(view, "conversions"),
                price.Amount,
                price.Currency));
        }

        return rows;
    }

    private static MerchantMetricRow SumTotals(IEnumerable<MerchantMetricRow> rows)
    {
        long impressions = 0;
        long clicks = 0;
        decimal? conversions = null;
        decimal? value = null;
        string? currency = null;
        string date = "";
        string method = "";
        foreach (var row in rows)
        {
            date = row.Date;
            method = row.MarketingMethod;
            impressions += row.Impressions;
            clicks += row.Clicks;
            if (row.Conversions is not null)
                conversions = (conversions ?? 0m) + row.Conversions.Value;
            if (row.ConversionValue is not null)
                value = (value ?? 0m) + row.ConversionValue.Value;
            if (currency is null && row.Currency is not null)
                currency = row.Currency;
        }

        return new MerchantMetricRow(date, method, impressions, clicks, Rate(clicks, impressions), conversions, value, currency);
    }

    private static decimal? Rate(long clicks, long impressions)
        => impressions > 0 ? decimal.Round((decimal)clicks / impressions, 6, MidpointRounding.AwayFromZero) : null;

    private static IEnumerable<JsonElement> Items(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
                yield return item;
            yield break;
        }

        if (element.ValueKind == JsonValueKind.Object && element.TryGetProperty("results", out var results) && results.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in results.EnumerateArray())
                yield return item;
            yield break;
        }

        if (element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty("aggregateProductStatuses", out var statuses)
            && statuses.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in statuses.EnumerateArray())
                yield return item;
        }
    }

    private static JsonElement View(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object)
            return default;
        if (element.TryGetProperty(name, out var view))
            return view;
        return element;
    }

    private static string Method(JsonElement view)
    {
        var method = Text(view, "marketingMethod");
        return method.Length == 0 ? "UNSPECIFIED" : method;
    }

    private static string ReadDate(JsonElement parent, string name)
    {
        if (!parent.TryGetProperty(name, out var value))
            return "";
        if (value.ValueKind == JsonValueKind.String)
        {
            var text = value.GetString() ?? "";
            return text.Length >= 10 && DateOnly.TryParseExact(text[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
                ? parsed.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                : "";
        }

        if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty("year", out var yearElement))
            return "";
        var year = (int)Long(value, "year");
        var month = (int)Long(value, "month");
        var day = (int)Long(value, "day");
        if (year < 1 || month is < 1 or > 12 || day is < 1 or > 31)
            return "";
        try
        {
            return new DateOnly(year, month, day).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }
        catch (ArgumentOutOfRangeException)
        {
            return "";
        }
    }

    private readonly record struct Price(decimal? Amount, string? Currency);

    private static Price ReadPrice(JsonElement parent, string name)
    {
        if (!parent.TryGetProperty(name, out var value) || value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return new Price(null, null);
        if (value.ValueKind != JsonValueKind.Object)
            return new Price(Decimal(value), null);
        var currency = Text(value, "currencyCode");
        if (!value.TryGetProperty("amountMicros", out var micros) || micros.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return new Price(null, currency.Length == 0 ? null : currency);
        var amount = Decimal(micros);
        return new Price(
            amount is null ? null : decimal.Round(amount.Value / 1_000_000m, 4, MidpointRounding.AwayFromZero),
            currency.Length == 0 ? null : currency);
    }

    private static decimal? OptionalDecimal(JsonElement parent, string name)
    {
        if (!parent.TryGetProperty(name, out var value) || value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return null;
        return Decimal(value);
    }

    private static decimal? Ratio(JsonElement parent, string name)
    {
        var value = OptionalDecimal(parent, name);
        return value is null ? null : decimal.Round(value.Value, 6, MidpointRounding.AwayFromZero);
    }

    private static decimal? Decimal(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var number))
            return number;
        if (value.ValueKind == JsonValueKind.String
            && decimal.TryParse(value.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed))
            return parsed;
        return null;
    }

    /// <summary>
    /// A Merchant API manda -1 quando a contagem não existe. Isso não é um produto pendente.
    /// </summary>
    private static int Count(JsonElement parent, string name)
    {
        var value = (int)Long(parent, name);
        return value < 0 ? 0 : value;
    }

    private static long Long(JsonElement parent, string name)
    {
        if (parent.ValueKind != JsonValueKind.Object || !parent.TryGetProperty(name, out var value))
            return 0;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number))
            return number;
        if (value.ValueKind == JsonValueKind.String
            && long.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
            return parsed;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var decimalNumber))
            return (long)decimal.Truncate(decimalNumber);
        return 0;
    }

    private static string Text(JsonElement parent, string name)
    {
        if (parent.ValueKind != JsonValueKind.Object || !parent.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String)
            return "";
        return (value.GetString() ?? "").Trim();
    }

    private sealed class MutableOffer
    {
        public MutableOffer(string offerId) => OfferId = offerId;

        public string OfferId { get; }
        public string Title { get; set; } = "";
        public long Impressions { get; set; }
        public long Clicks { get; set; }
        public decimal? Conversions { get; set; }
        public decimal? ConversionValue { get; set; }
    }

    private sealed class MutableIssue
    {
        public MutableIssue(string description, string severity, string code)
        {
            Description = description;
            Severity = severity;
            Code = code;
        }

        public string Description { get; }
        public string Severity { get; }
        public string Code { get; }
        public int AffectedCount { get; set; }
        public List<string> Samples { get; } = [];
    }
}
