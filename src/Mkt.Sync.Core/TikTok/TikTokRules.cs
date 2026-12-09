using System.Globalization;
using Mkt.Sync.Core.Integrity;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Mkt.Sync.Core.TikTok;

/// <summary>
/// Regras puras do relatório síncrono v1.3. Espelha o que o adapter do Next grava,
/// sem aceitar a primeira página, o corte de 20 mil anúncios ou um gasto que não fecha.
/// </summary>
public static partial class TikTokRules
{
    public const string Platform = "tiktok";
    public const string DefaultCurrency = "BRL";
    public const string ConversionSource = "tiktok_pixel";
    public const string ApiBase = "https://business-api.tiktok.com/open_api/v1.3";

    public const int DailyRangeDays = 7;
    public const int HourlyRangeDays = 1;
    public const int BlockConcurrency = 2;
    public const int PageSize = 1000;
    public const int PageConcurrency = 4;
    public const int CampaignBatch = 100;
    public const int MaxPages = 200;
    public const int InsertChunk = 500;
    public const int DailyHour = -1;
    public const int QpmStrikes = 3;
    public const double Burst = 8;
    public const double RefillPerSecond = 8;
    public const int MaxPerMinute = 500;

    public static readonly TimeSpan Safety = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan AppWait = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan AdvertiserWait = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(90);

    public static readonly string[] MetricFields =
    [
        "campaign_name",
        "spend",
        "impressions",
        "reach",
        "frequency",
        "clicks",
        "conversion",
        "complete_payment",
        "total_complete_payment_rate",
        "value_per_complete_payment",
        "total_purchase_value",
        "video_views_p25",
        "video_views_p50",
        "video_views_p75",
        "video_views_p100",
        "likes",
        "comments",
        "shares",
        "profile_visits",
    ];

    public static readonly string[] ConversionFields =
    [
        "conversion",
        "complete_payment",
        "total_complete_payment_rate",
        "value_per_complete_payment",
        "total_purchase_value",
        "web_event_add_to_cart",
        "initiate_checkout",
    ];

    public static int RangeDays(TikTokGranularity granularity)
        => granularity == TikTokGranularity.Hourly ? HourlyRangeDays : DailyRangeDays;

    /// <summary>Ontem e hoje ficam partial. Dois dias atrás, ou mais, fica complete.</summary>
    public static string CompletionStatus(string ymd, DateTime nowUtc)
    {
        var now = nowUtc.Kind == DateTimeKind.Utc ? nowUtc : nowUtc.ToUniversalTime();
        var today = DateOnly.FromDateTime(now);
        var day = DateOnly.ParseExact(RequireYmd(ymd), "yyyy-MM-dd", CultureInfo.InvariantCulture);
        return today.DayNumber - day.DayNumber >= 2 ? "complete" : "partial";
    }

    public static IReadOnlyList<IReadOnlyList<string>> Blocks(IReadOnlyList<string> days, TikTokGranularity granularity)
    {
        var size = RangeDays(granularity);
        var chunks = new List<IReadOnlyList<string>>();
        var current = new List<string>();
        DateOnly? previous = null;
        foreach (var day in days)
        {
            var date = DateOnly.ParseExact(RequireYmd(day), "yyyy-MM-dd", CultureInfo.InvariantCulture);
            var contiguous = previous is not null && date.DayNumber - previous.Value.DayNumber == 1;
            if (current.Count > 0 && (!contiguous || current.Count >= size))
            {
                chunks.Add(current);
                current = [];
            }

            current.Add(date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            previous = date;
        }

        if (current.Count > 0)
            chunks.Add(current);
        return chunks;
    }

    public static IReadOnlyList<IReadOnlyList<string>> Batches(IReadOnlyList<string> ids, int size)
    {
        var chunks = new List<IReadOnlyList<string>>();
        var current = new List<string>();
        foreach (var id in ids)
        {
            if (current.Count >= size)
            {
                chunks.Add(current);
                current = [];
            }

            current.Add(id);
        }

        if (current.Count > 0)
            chunks.Add(current);
        return chunks;
    }

    public static TimeSpan RateWait(int? code, int attempt)
    {
        if (code is 40016 or 40100)
            return AppWait + Safety;
        if (code is 40133 or 40132)
            return AdvertiserWait + Safety;

        var shift = Math.Min(4, Math.Max(0, attempt - 1));
        var seconds = Math.Min(TimeSpan.FromMinutes(5).TotalSeconds, 2 * Math.Pow(2, shift));
        return TimeSpan.FromSeconds(seconds);
    }

    /// <summary>Tolerância do fechamento do gasto, em pontos percentuais.</summary>
    public const decimal SpendTolerancePct = 1m;

    /// <summary>Piso absoluto da tolerância, para o dia de gasto quase zero.</summary>
    public const decimal SpendToleranceAbs = 0.05m;

    public static bool HasSpendGap(decimal accountSpend, decimal metricSpend)
    {
        var diff = Math.Abs(accountSpend - metricSpend);
        var limit = Math.Max(Math.Abs(accountSpend) * (SpendTolerancePct / 100m), SpendToleranceAbs);
        return diff > limit;
    }

    public static bool IsTruncated(string? header)
    {
        if (string.IsNullOrWhiteSpace(header))
            return false;
        return header.Contains("20k", StringComparison.OrdinalIgnoreCase)
            || header.Contains("20,000", StringComparison.Ordinal)
            || header.Contains("20000", StringComparison.Ordinal)
            || header.Contains("truncat", StringComparison.OrdinalIgnoreCase);
    }

    public static string CurrencyOrDefault(string? currency)
    {
        if (string.IsNullOrWhiteSpace(currency))
            return DefaultCurrency;
        var value = currency.Trim().ToUpperInvariant();
        return value.Length == 3 && value.All(char.IsLetter) ? value : DefaultCurrency;
    }

    public static decimal WebsitePurchaseValue(IReadOnlyDictionary<string, string> metrics)
    {
        var totalWebsite = Decimal(metrics, "total_complete_payment_rate");
        if (totalWebsite > 0)
            return totalWebsite;

        var perPayment = Decimal(metrics, "value_per_complete_payment");
        var payments = Decimal(metrics, "complete_payment");
        if (perPayment > 0 && payments > 0)
            return perPayment * payments;

        return Decimal(metrics, "total_purchase_value");
    }

    public static string NormalizeStatus(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return "unknown";
        return raw.Trim().ToUpperInvariant() switch
        {
            "STATUS_ENABLE" or "CAMPAIGN_STATUS_ENABLE" or "ENABLE" => "active",
            "STATUS_DISABLE" or "CAMPAIGN_STATUS_DISABLE" or "DISABLE" => "paused",
            "STATUS_DELETE" or "CAMPAIGN_STATUS_DELETE" or "DELETE" => "removed",
            _ => raw.Trim().ToLowerInvariant(),
        };
    }

    public static TikTokQuery AdvertiserSpendQuery(string advertiserId, string since, string until)
        => new(
            RequireId(advertiserId, "anunciante"),
            "AUCTION_ADVERTISER",
            ["advertiser_id", "stat_time_day"],
            ["spend"],
            RequireYmd(since),
            RequireYmd(until),
            false,
            null,
            "gasto");

    public static TikTokQuery CampaignMetricsQuery(
        string advertiserId,
        TikTokGranularity granularity,
        string since,
        string until,
        IReadOnlyList<string>? campaignIds)
        => new(
            RequireId(advertiserId, "anunciante"),
            "AUCTION_CAMPAIGN",
            granularity == TikTokGranularity.Hourly
                ? ["campaign_id", "stat_time_hour"]
                : ["campaign_id", "stat_time_day"],
            MetricFields,
            RequireYmd(since),
            RequireYmd(until),
            true,
            NormalizeIds(campaignIds),
            "métricas");

    public static TikTokQuery ConversionQuery(
        string advertiserId,
        string since,
        string until,
        IReadOnlyList<string>? campaignIds)
        => new(
            RequireId(advertiserId, "anunciante"),
            "AUCTION_CAMPAIGN",
            ["campaign_id", "stat_time_day"],
            ConversionFields,
            RequireYmd(since),
            RequireYmd(until),
            true,
            NormalizeIds(campaignIds),
            "conversões");

    public static string ReportUrl(TikTokQuery query, int page, bool totals)
    {
        var builder = new StringBuilder(ApiBase);
        builder.Append("/report/integrated/get/?advertiser_id=");
        builder.Append(Uri.EscapeDataString(query.AdvertiserId));
        builder.Append("&service_type=AUCTION&report_type=BASIC&data_level=");
        builder.Append(query.DataLevel);
        builder.Append("&dimensions=");
        builder.Append(Uri.EscapeDataString(JsonArray(query.Dimensions)));
        builder.Append("&metrics=");
        builder.Append(Uri.EscapeDataString(JsonArray(query.Metrics)));
        builder.Append("&start_date=");
        builder.Append(query.Since);
        builder.Append("&end_date=");
        builder.Append(query.Until);
        builder.Append("&page=");
        builder.Append(page.ToString(CultureInfo.InvariantCulture));
        builder.Append("&page_size=");
        builder.Append(PageSize.ToString(CultureInfo.InvariantCulture));
        if (totals && page == 1)
            builder.Append("&enable_total_metrics=true");

        var filtering = Filtering(query.IncludeStatusAll, query.CampaignIds);
        if (filtering is not null)
        {
            builder.Append("&filtering=");
            builder.Append(Uri.EscapeDataString(filtering));
        }

        return builder.ToString();
    }

    public static string CampaignUrl(string advertiserId, int page, IReadOnlyList<string>? campaignIds)
    {
        var filtering = new StringBuilder();
        filtering.Append("{\"primary_status\":\"STATUS_ALL\"");
        var ids = NormalizeIds(campaignIds);
        if (ids is { Count: > 0 })
        {
            filtering.Append(",\"campaign_ids\":");
            filtering.Append(JsonArray(ids));
        }

        filtering.Append('}');
        return ApiBase
            + "/campaign/get/?advertiser_id="
            + Uri.EscapeDataString(RequireId(advertiserId, "anunciante"))
            + "&page="
            + page.ToString(CultureInfo.InvariantCulture)
            + "&page_size="
            + PageSize.ToString(CultureInfo.InvariantCulture)
            + "&filtering="
            + Uri.EscapeDataString(filtering.ToString());
    }

    public static string AdvertiserInfoUrl(string advertiserId)
        => ApiBase
            + "/advertiser/info/?advertiser_ids="
            + Uri.EscapeDataString("[\"" + RequireId(advertiserId, "anunciante") + "\"]")
            + "&fields="
            + Uri.EscapeDataString("[\"currency\"]");

    public static string? Filtering(bool statusAll, IReadOnlyList<string>? campaignIds)
    {
        var parts = new List<string>();
        if (statusAll)
            parts.Add("""{"field_name":"campaign_status","filter_type":"IN","filter_value":"[\"STATUS_ALL\"]"}""");
        if (campaignIds is { Count: > 0 })
        {
            parts.Add(
                "{\"field_name\":\"campaign_ids\",\"filter_type\":\"IN\",\"filter_value\":\"["
                + string.Join(",", campaignIds.Select(id => "\\\"" + id + "\\\""))
                + "]\""
                + "}");
        }

        return parts.Count == 0 ? null : "[" + string.Join(",", parts) + "]";
    }

    public static TikTokFailure Classify(int httpStatus, string body, string? throttle)
    {
        int? code = null;
        var message = "";
        if (TryRoot(body, out var root))
        {
            if (root.TryGetProperty("code", out var codeElement) && codeElement.TryGetInt32(out var parsed))
                code = parsed;
            if (root.TryGetProperty("message", out var messageElement) && messageElement.ValueKind == JsonValueKind.String)
                message = messageElement.GetString() ?? "";
        }

        if (httpStatus == 429 && code is null)
            code = 40100;

        if (IsTruncated(throttle) && code is null or 0)
            return new TikTokFailure(TikTokFailureKind.Volume, code, string.IsNullOrWhiteSpace(throttle) ? "corte de 20 mil" : throttle!);

        if (VolumeMessage(message) && code is not 0)
            return new TikTokFailure(TikTokFailureKind.Volume, code, message);

        switch (code)
        {
            case 0 when httpStatus is >= 200 and < 300:
                return new TikTokFailure(TikTokFailureKind.None, code, message);
            case 20001:
                return new TikTokFailure(TikTokFailureKind.Incomplete, code, message);
            case 40016 or 40100 or 40132 or 40133:
                return new TikTokFailure(TikTokFailureKind.RateLimit, code, message);
            case 40001 or 40102 or 40104 or 40105 or 40106:
                return new TikTokFailure(TikTokFailureKind.Auth, code, message);
            case 40118 or 40119 or 40125:
                return new TikTokFailure(TikTokFailureKind.Permission, code, message);
            case 40000 or 40002 or 40006 or 40010:
                return new TikTokFailure(TikTokFailureKind.Parameter, code, message);
            case 40011 or 40067:
                return new TikTokFailure(TikTokFailureKind.Volume, code, message);
        }

        if (code is >= 50000 and < 60000 || httpStatus >= 500)
            return new TikTokFailure(TikTokFailureKind.Transient, code, message);
        if (httpStatus == 401)
            return new TikTokFailure(TikTokFailureKind.Auth, code, message);
        if (!TryRoot(body, out _))
            return new TikTokFailure(TikTokFailureKind.Permanent, code, "JSON inválido");
        return new TikTokFailure(TikTokFailureKind.Permanent, code, message);
    }

    public static TikTokPage ReadReportPage(string body, string? throttle)
    {
        if (!TryRoot(body, out var root) || !root.TryGetProperty("data", out var data))
            throw new TikTokIncompleteException("O TikTok devolveu um relatório sem dados.");

        var (page, totalPage, totalNumber) = ReadPageInfo(data);
        var rows = new List<TikTokRawRow>();
        if (data.TryGetProperty("list", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in list.EnumerateArray())
                rows.Add(ReadReportRow(item));
        }

        return new TikTokPage(page, totalPage, totalNumber, ReadTotalSpend(data), IsTruncated(throttle), rows);
    }

    public static (int Page, int TotalPage, int TotalNumber, IReadOnlyList<TikTokCampaign> Rows) ReadCampaignPage(string body)
    {
        if (!TryRoot(body, out var root) || !root.TryGetProperty("data", out var data))
            throw new TikTokIncompleteException("O TikTok devolveu campanhas sem dados.");

        var (page, totalPage, totalNumber) = ReadPageInfo(data);
        var rows = new List<TikTokCampaign>();
        if (data.TryGetProperty("list", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in list.EnumerateArray())
            {
                var id = Text(item, "campaign_id");
                if (id.Length == 0)
                    continue;
                var status = Text(item, "operation_status");
                if (status.Length == 0)
                    status = Text(item, "status");
                rows.Add(new TikTokCampaign(id, Text(item, "campaign_name"), status.Length == 0 ? null : status, EmptyToNull(Text(item, "objective_type"))));
            }
        }

        return (page, totalPage, totalNumber, rows);
    }

    public static string? ReadCurrency(string body)
    {
        if (!TryRoot(body, out var root) || !root.TryGetProperty("data", out var data))
            return null;
        if (data.TryGetProperty("list", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in list.EnumerateArray())
            {
                var currency = Text(item, "currency");
                if (currency.Length > 0)
                    return currency;
            }
        }

        var direct = Text(data, "currency");
        return direct.Length == 0 ? null : direct;
    }

    public static void RequireClosed(TikTokReport report, bool checkSpend)
    {
        if (report.Truncated)
            throw new TikTokVolumeException("O TikTok cortou o relatório em 20 mil anúncios.");
        if (report.Rows.Count != report.TotalNumber)
            throw new TikTokIncompleteException(
                "Páginas incompletas: "
                + report.Rows.Count.ToString(CultureInfo.InvariantCulture)
                + " de "
                + report.TotalNumber.ToString(CultureInfo.InvariantCulture)
                + ".");
        if (!checkSpend)
            return;

        var total = report.TotalSpend ?? (report.TotalNumber == 0 ? 0m : throw new TikTokIncompleteException("O relatório não trouxe o total de gasto."));
        var sum = SumSpend(report.Rows);
        if (HasSpendGap(total, sum))
            throw new TikTokIncompleteException(
                "O gasto das linhas ("
                + sum.ToString(CultureInfo.InvariantCulture)
                + ") não fecha com o total ("
                + total.ToString(CultureInfo.InvariantCulture)
                + ").");
    }

    public static IReadOnlyDictionary<string, decimal> ReadAdvertiserSpend(TikTokReport report, IReadOnlyList<string> days)
    {
        RequireClosed(report, checkSpend: true);
        var allowed = new HashSet<string>(days, StringComparer.Ordinal);
        var map = new Dictionary<string, decimal>(StringComparer.Ordinal);
        foreach (var row in report.Rows)
        {
            if (!TryDay(row.StatTime, out var day))
            {
                if (days.Count != 1)
                    throw new TikTokIncompleteException("Gasto do anunciante sem data.");
                day = days[0];
            }

            if (!allowed.Contains(day))
                throw new TikTokIncompleteException("Gasto do anunciante fora do período (" + day + ").");
            if (!map.TryAdd(day, Decimal(row.Metrics, "spend")))
                throw new TikTokIncompleteException("Gasto do anunciante repetiu o dia " + day + ".");
        }

        return map;
    }

    public static TikTokSlice Assemble(
        TikTokGranularity granularity,
        IReadOnlyList<string> days,
        string currency,
        string advertiserId,
        TikTokReport metrics,
        TikTokReport? conversions,
        IReadOnlyDictionary<string, decimal> advertiserSpend,
        IReadOnlyList<TikTokCampaign> campaigns)
    {
        RequireClosed(metrics, checkSpend: true);
        if (granularity == TikTokGranularity.Daily)
            RequireClosed(conversions ?? TikTokReport.Empty, checkSpend: false);
        else if (conversions is { Rows.Count: > 0 })
            throw new TikTokIncompleteException("O horário não grava conversão.");

        var money = CurrencyOrDefault(currency);
        var allowed = new HashSet<string>(days, StringComparer.Ordinal);
        var hourly = granularity == TikTokGranularity.Hourly;
        var parsed = new List<ParsedMetric>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in metrics.Rows)
        {
            var metric = ReadMetric(row, hourly, money, allowed);
            var key = metric.CampaignPlatformId + "|" + metric.Date + "|" + metric.Hour.ToString(CultureInfo.InvariantCulture);
            if (!seen.Add(key))
                throw new TikTokIncompleteException("Campanha " + metric.CampaignPlatformId + " repetida em " + metric.Date + ".");
            parsed.Add(new ParsedMetric(row, metric));
        }

        // O controle que a conferência abaixo usa, guardado para a evidência.
        var control = new Dictionary<string, DayControl>(StringComparer.Ordinal);
        foreach (var day in days)
        {
            var sum = parsed.Where(item => item.Metric.Date == day).Sum(item => item.Metric.Spend);
            var account = advertiserSpend.TryGetValue(day, out var spend) ? spend : 0m;
            control[day] = new DayControl
            {
                Source = "report:advertiser_spend",
                Currency = money,
                StoredSpend = sum,
                ControlSpend = account,
                TolerancePct = SpendTolerancePct,
                ToleranceAbs = SpendToleranceAbs,
            };
            if (HasSpendGap(account, sum))
                throw new TikTokIncompleteException(
                    "O gasto de "
                    + day
                    + " não fecha: conta "
                    + account.ToString(CultureInfo.InvariantCulture)
                    + ", campanhas "
                    + sum.ToString(CultureInfo.InvariantCulture)
                    + ".");
        }

        var spendByCampaign = new Dictionary<string, decimal>(StringComparer.Ordinal);
        foreach (var item in parsed)
            spendByCampaign[item.Metric.CampaignPlatformId] = spendByCampaign.GetValueOrDefault(item.Metric.CampaignPlatformId) + item.Metric.Spend;

        var stored = parsed
            .Select(item => item.Metric)
            .Where(metric => metric.Impressions > 0 || metric.Spend > 0 || metric.Clicks > 0)
            .ToArray();

        var funnel = hourly
            ? Array.Empty<TikTokConversion>()
            : ReadConversions(conversions ?? TikTokReport.Empty, allowed, spendByCampaign);

        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var item in parsed)
        {
            if (item.Metric.CampaignName.Length > 0)
                names[item.Metric.CampaignPlatformId] = item.Metric.CampaignName;
        }

        var entities = EntitiesFor(stored.Select(metric => metric.CampaignPlatformId).Concat(funnel.Select(row => row.CampaignPlatformId)), campaigns, names, advertiserId);
        return new TikTokSlice(entities, stored, funnel, allowed, control);
    }

    private static TikTokMetric ReadMetric(TikTokRawRow row, bool hourly, string currency, IReadOnlySet<string> allowed)
    {
        var campaignId = row.CampaignId?.Trim() ?? "";
        if (campaignId.Length == 0)
            throw new TikTokIncompleteException("Linha de métrica sem campanha.");

        var hour = DailyHour;
        var dayKnown = TryDay(row.StatTime, out var day);
        if (hourly)
        {
            if (!TryHour(row.StatTime, out hour) || !dayKnown)
                throw new TikTokIncompleteException("Hora ilegível (" + (row.StatTime ?? "") + ").");
        }
        else if (!dayKnown)
        {
            throw new TikTokIncompleteException("Linha fora do período (" + (row.StatTime ?? "") + ").");
        }

        if (!allowed.Contains(day))
            throw new TikTokIncompleteException("Linha fora do período (" + day + ").");

        var metrics = row.Metrics;
        var impressions = Whole(metrics, "impressions");
        var clicks = Whole(metrics, "clicks");
        var spend = Decimal(metrics, "spend");
        var conversionCount = Decimal(metrics, "conversion");
        var conversionValue = WebsitePurchaseValue(metrics);
        var name = TextMetric(metrics, "campaign_name");
        return new TikTokMetric(
            hourly ? "hourly" : "daily",
            "campaign",
            day,
            hour,
            campaignId,
            name,
            impressions,
            Whole(metrics, "reach"),
            Decimal(metrics, "frequency"),
            clicks,
            spend,
            conversionCount,
            conversionValue,
            Whole(metrics, "profile_visits"),
            Whole(metrics, "shares"),
            Whole(metrics, "comments"),
            Whole(metrics, "likes"),
            Whole(metrics, "video_views_p25"),
            Whole(metrics, "video_views_p50"),
            Whole(metrics, "video_views_p75"),
            Whole(metrics, "video_views_p100"),
            Ratio(spend, clicks),
            Ratio(spend * 1000m, impressions),
            Ratio(clicks, impressions),
            Ratio(spend, conversionCount),
            Ratio(conversionValue, spend),
            currency);
    }

    private static TikTokConversion[] ReadConversions(
        TikTokReport report,
        IReadOnlySet<string> allowed,
        IReadOnlyDictionary<string, decimal> spendByCampaign)
    {
        var rows = new List<TikTokConversion>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in report.Rows)
        {
            var campaignId = row.CampaignId?.Trim() ?? "";
            if (campaignId.Length == 0)
                throw new TikTokIncompleteException("Linha de conversão sem campanha.");
            if (!TryDay(row.StatTime, out var day) || !allowed.Contains(day))
                throw new TikTokIncompleteException("Conversão fora do período (" + (row.StatTime ?? "") + ").");

            var value = WebsitePurchaseValue(row.Metrics);
            var spend = spendByCampaign.GetValueOrDefault(campaignId);
            var actions = new (string Action, string Category, decimal Count, decimal Value)[]
            {
                ("add_to_cart", "funnel", Decimal(row.Metrics, "web_event_add_to_cart"), 0m),
                ("initiate_checkout", "funnel", Decimal(row.Metrics, "initiate_checkout"), 0m),
                ("purchase", "primary", Decimal(row.Metrics, "complete_payment"), value),
            };
            foreach (var action in actions)
            {
                if (action.Count <= 0)
                    continue;
                var key = campaignId + "|" + day + "|" + action.Action;
                if (!seen.Add(key))
                    throw new TikTokIncompleteException("Conversão " + action.Action + " repetida na campanha " + campaignId + ".");
                rows.Add(new TikTokConversion(
                    "daily",
                    day,
                    DailyHour,
                    campaignId,
                    action.Action,
                    action.Category,
                    action.Count,
                    action.Value,
                    Ratio(spend, action.Count)));
            }
        }

        return rows.ToArray();
    }

    private static TikTokEntity[] EntitiesFor(
        IEnumerable<string> campaignIds,
        IReadOnlyList<TikTokCampaign> campaigns,
        IReadOnlyDictionary<string, string> names,
        string advertiserId)
    {
        var byId = new Dictionary<string, TikTokCampaign>(StringComparer.Ordinal);
        foreach (var campaign in campaigns)
            byId[campaign.Id] = campaign;

        var data = "{\"advertiserId\":\"" + advertiserId + "\"}";
        var rows = new Dictionary<string, TikTokEntity>(StringComparer.Ordinal);
        foreach (var id in campaignIds)
        {
            if (id.Length == 0 || rows.ContainsKey(id) || !byId.TryGetValue(id, out var campaign))
                continue;
            var name = campaign.Name.Length > 0 ? campaign.Name : names.GetValueOrDefault(id) ?? "";
            rows[id] = new TikTokEntity("campaign", id, name, NormalizeStatus(campaign.Status), campaign.Objective, data);
        }

        return rows.Values.ToArray();
    }

    private static decimal SumSpend(IReadOnlyList<TikTokRawRow> rows)
    {
        var sum = 0m;
        foreach (var row in rows)
            sum += Decimal(row.Metrics, "spend");
        return sum;
    }

    private static TikTokRawRow ReadReportRow(JsonElement item)
    {
        string? campaignId = null;
        string? stat = null;
        if (item.TryGetProperty("dimensions", out var dimensions) && dimensions.ValueKind == JsonValueKind.Object)
        {
            campaignId = EmptyToNull(Text(dimensions, "campaign_id"));
            stat = EmptyToNull(Text(dimensions, "stat_time_hour"));
            stat ??= EmptyToNull(Text(dimensions, "stat_time_day"));
        }

        var metrics = new Dictionary<string, string>(StringComparer.Ordinal);
        if (item.TryGetProperty("metrics", out var metricElement) && metricElement.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in metricElement.EnumerateObject())
                metrics[property.Name] = JsonText(property.Value);
        }

        return new TikTokRawRow(campaignId, stat, metrics);
    }

    private static (int Page, int TotalPage, int TotalNumber) ReadPageInfo(JsonElement data)
    {
        if (!data.TryGetProperty("page_info", out var info) || info.ValueKind != JsonValueKind.Object)
            throw new TikTokIncompleteException("O TikTok devolveu um relatório sem page_info.");

        var page = Int(info, "page");
        var totalPage = Int(info, "total_page");
        var totalNumber = Int(info, "total_number");
        if (page < 1 || totalPage < 0 || totalNumber < 0)
            throw new TikTokIncompleteException("page_info ilegível.");
        if (totalNumber == 0)
            return (page, totalPage, 0);
        if (totalPage < 1)
            throw new TikTokIncompleteException("page_info sem páginas.");
        return (page, totalPage, totalNumber);
    }

    private static decimal? ReadTotalSpend(JsonElement data)
    {
        if (!data.TryGetProperty("total_metrics", out var totals) || totals.ValueKind != JsonValueKind.Object)
            return null;
        if (!totals.TryGetProperty("spend", out var spend))
            return null;
        var text = JsonText(spend);
        if (text.Length == 0 || text == "-")
            return null;
        return decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out var value) ? value : null;
    }

    private static bool TryDay(string? statTime, out string day)
    {
        day = "";
        if (statTime is null || statTime.Length < 10)
            return false;
        day = statTime[..10];
        return DateOnly.TryParseExact(day, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _);
    }

    private static bool TryHour(string? statTime, out int hour)
    {
        hour = -1;
        var match = HourPattern().Match(statTime ?? "");
        if (!match.Success)
            return false;
        hour = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
        return hour is >= 0 and <= 23;
    }

    private static string JsonArray(IReadOnlyList<string> values)
        => "[" + string.Join(",", values.Select(value => "\"" + value + "\"")) + "]";

    private static IReadOnlyList<string>? NormalizeIds(IReadOnlyList<string>? campaignIds)
    {
        if (campaignIds is null || campaignIds.Count == 0)
            return null;
        return campaignIds.Select(id => RequireId(id, "campanha")).ToArray();
    }

    private static string RequireId(string raw, string label)
    {
        var value = raw.Trim();
        if (value.Length == 0 || value.Any(ch => !char.IsDigit(ch)))
            throw new ArgumentException("Id de " + label + " TikTok inválido.");
        return value;
    }

    private static string RequireYmd(string value)
    {
        if (!DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            throw new ArgumentException("Data TikTok inválida: " + value);
        return date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    }

    private static bool VolumeMessage(string message)
    {
        if (message.Length == 0)
            return false;
        return message.Contains("too large", StringComparison.OrdinalIgnoreCase)
            || message.Contains("20k", StringComparison.OrdinalIgnoreCase)
            || message.Contains("20,000", StringComparison.Ordinal)
            || message.Contains("reduce the amount", StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryRoot(string body, out JsonElement root)
    {
        root = default;
        if (string.IsNullOrWhiteSpace(body))
            return false;
        try
        {
            using var document = JsonDocument.Parse(body);
            root = document.RootElement.Clone();
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static int Int(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value))
            return 0;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number))
            return number;
        return value.ValueKind == JsonValueKind.String
            && int.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : 0;
    }

    private static string Text(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value))
            return "";
        return JsonText(value);
    }

    private static string JsonText(JsonElement value)
        => value.ValueKind switch
        {
            JsonValueKind.String => value.GetString() ?? "",
            JsonValueKind.Number => value.GetRawText(),
            JsonValueKind.Null or JsonValueKind.Undefined => "",
            _ => value.GetRawText(),
        };

    private static string TextMetric(IReadOnlyDictionary<string, string> metrics, string name)
    {
        if (!metrics.TryGetValue(name, out var value))
            return "";
        var text = value.Trim();
        return text is "-" or "" ? "" : text;
    }

    private static decimal Decimal(IReadOnlyDictionary<string, string> metrics, string name)
    {
        if (!metrics.TryGetValue(name, out var value) || value.Length == 0 || value == "-")
            return 0m;
        return decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed) ? parsed : 0m;
    }

    private static long Whole(IReadOnlyDictionary<string, string> metrics, string name)
    {
        var value = Decimal(metrics, name);
        if (value <= 0)
            return 0;
        return value >= long.MaxValue ? long.MaxValue : (long)decimal.Truncate(value);
    }

    private static decimal? Ratio(decimal numerator, decimal denominator)
        => denominator == 0 ? null : numerator / denominator;

    private static string? EmptyToNull(string value)
        => value.Length == 0 ? null : value;

    [GeneratedRegex(@"\d{4}-\d{2}-\d{2}[ T](\d{2}):\d{2}:\d{2}", RegexOptions.CultureInvariant)]
    private static partial Regex HourPattern();

    private sealed record ParsedMetric(TikTokRawRow Row, TikTokMetric Metric);
}
