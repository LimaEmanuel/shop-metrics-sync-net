using System.Globalization;
using Mkt.Sync.Core.Integrity;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Mkt.Sync.Core.Pinterest;

/// <summary>
/// Regras da Analytics v5. O dia só fecha quando o gasto em microunidades,
/// as impressões e os cliques das campanhas batem com o total da conta,
/// no mesmo fuso e na mesma janela de atribuição.
/// </summary>
public static partial class PinterestRules
{
    public const string Platform = "pinterest";
    public const string ConversionSource = "pinterest_tag";
    public const string ApiBase = "https://api.pinterest.com/v5";
    public const string ConversionReportTime = "TIME_OF_AD_ACTION";
    public const string AccountTimeZone = "AD_ACCOUNT_TIME_ZONE";

    public const int DailyRangeDays = 7;
    public const int HourlyRangeDays = 1;
    public const int BlockConcurrency = 2;
    public const int AnalyticsConcurrency = 4;
    public const int CampaignBatch = 250;
    public const int PageSize = 250;
    public const int MaxPages = 200;
    public const int InsertChunk = 500;
    public const int DailyHour = -1;
    public const int RateStrikes = 3;
    public const int TransientAttempts = 3;
    public const int ClickWindowDays = 30;
    public const int EngagementWindowDays = 30;
    public const int ViewWindowDays = 1;
    public const int AsyncPolls = 30;
    public const double Burst = 4;
    public const double RefillPerSecond = 4;
    public const int MaxPerMinute = 200;

    public static readonly TimeSpan Safety = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(90);
    public static readonly TimeSpan AsyncPoll = TimeSpan.FromSeconds(2);

    public const string DailyMetricColumns =
        "CAMPAIGN_ID,CAMPAIGN_NAME,SPEND_IN_MICRO_DOLLAR,IMPRESSION_1,CLICKTHROUGH_1,TOTAL_CONVERSIONS,TOTAL_ENGAGEMENT,REPIN_1,TOTAL_VIDEO_MRC_VIEWS";

    public const string DailyConversionColumns =
        "CAMPAIGN_ID,TOTAL_CHECKOUT,TOTAL_CHECKOUT_VALUE_IN_MICRO_DOLLAR,TOTAL_CLICK_ADD_TO_CART,TOTAL_VIEW_ADD_TO_CART,TOTAL_LEAD,TOTAL_SIGNUP";

    public const string AccountColumns = "SPEND_IN_MICRO_DOLLAR,IMPRESSION_1,CLICKTHROUGH_1";

    public const string HourlyMetricColumns =
        "CAMPAIGN_ID,CAMPAIGN_NAME,SPEND_IN_MICRO_DOLLAR,IMPRESSION_1,CLICKTHROUGH_1";

    public static readonly string[] CampaignStatuses = ["ACTIVE", "PAUSED", "ARCHIVED"];

    public static int RangeDays(PinterestGranularity granularity)
        => granularity == PinterestGranularity.Hourly ? HourlyRangeDays : DailyRangeDays;

    public static string? ReportingTimezone(string? timeZone)
        => string.IsNullOrWhiteSpace(timeZone) ? null : AccountTimeZone;

    public static string RequireCurrency(string? currency)
    {
        var value = currency?.Trim().ToUpperInvariant() ?? "";
        if (value.Length != 3 || value.Any(letter => !char.IsLetter(letter)))
            throw new ArgumentException("Moeda do Pinterest ausente ou inválida.");
        return value;
    }

    /// <summary>Hoje e ontem, no fuso do relatório, ficam partial. Dois dias atrás fica complete.</summary>
    public static string CompletionStatus(string ymd, DateTime nowUtc, string? iana)
    {
        var now = nowUtc.Kind == DateTimeKind.Utc ? nowUtc : nowUtc.ToUniversalTime();
        DateOnly today;
        if (!string.IsNullOrWhiteSpace(iana) && TimeZoneInfo.TryFindSystemTimeZoneById(iana.Trim(), out var zone))
        {
            var local = TimeZoneInfo.ConvertTimeFromUtc(now, zone);
            today = DateOnly.FromDateTime(local);
        }
        else
        {
            today = DateOnly.FromDateTime(now);
        }

        var day = DateOnly.ParseExact(RequireYmd(ymd), "yyyy-MM-dd", CultureInfo.InvariantCulture);
        return today.DayNumber - day.DayNumber >= 2 ? "complete" : "partial";
    }

    /// <summary>HOUR só existe até 8 dias antes de hoje em UTC, inclusive as duas pontas.</summary>
    public static bool HourlyWindowIncludes(string ymd, DateTime nowUtc)
    {
        var now = nowUtc.Kind == DateTimeKind.Utc ? nowUtc : nowUtc.ToUniversalTime();
        var today = DateOnly.FromDateTime(now);
        var day = DateOnly.ParseExact(RequireYmd(ymd), "yyyy-MM-dd", CultureInfo.InvariantCulture);
        var ago = today.DayNumber - day.DayNumber;
        return ago >= 0 && ago <= 8;
    }

    public static IReadOnlyList<IReadOnlyList<string>> Blocks(IReadOnlyList<string> days, PinterestGranularity granularity)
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

    public static TimeSpan RateWait(int? retryAfterSeconds, int attempt)
    {
        if (retryAfterSeconds is int seconds && seconds >= 0)
            return TimeSpan.FromSeconds(seconds) + Safety;

        var shift = Math.Min(5, Math.Max(0, attempt - 1));
        var backoff = Math.Min(60d, 2d * Math.Pow(2, shift));
        return TimeSpan.FromSeconds(backoff);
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

    public static decimal FromMicro(long micro)
        => micro / 1_000_000m;

    public static PinterestFailure Classify(int status, string body)
    {
        var message = ReadMessage(body);
        if (status is >= 200 and < 300)
            return new PinterestFailure(PinterestFailureKind.None, message);
        if (status == 401)
            return new PinterestFailure(PinterestFailureKind.Auth, message);
        if (status == 403)
            return new PinterestFailure(PinterestFailureKind.Permission, message);
        if (status == 429)
            return new PinterestFailure(PinterestFailureKind.RateLimit, message);
        if (status == 400)
            return new PinterestFailure(IsVolume(message) ? PinterestFailureKind.Volume : PinterestFailureKind.Parameter, message);
        if (status is 408 or 500 or 502 or 503 or 504)
            return new PinterestFailure(PinterestFailureKind.Transient, message);
        return new PinterestFailure(PinterestFailureKind.Permanent, message);
    }

    public static string AccountUrl(string adAccountId)
        => ApiBase + "/ad_accounts/" + Escape(adAccountId);

    public static string CampaignListUrl(string adAccountId, string status, string? bookmark)
    {
        var url = AccountUrl(adAccountId)
            + "/campaigns?page_size="
            + PageSize.ToString(CultureInfo.InvariantCulture)
            + "&entity_statuses="
            + Uri.EscapeDataString(status);
        if (!string.IsNullOrEmpty(bookmark))
            url += "&bookmark=" + Uri.EscapeDataString(bookmark);
        return url;
    }

    public static string AnalyticsUrl(PinterestQuery query)
    {
        var path = query.Kind == PinterestQueryKind.Campaign
            ? AccountUrl(query.AdAccountId) + "/campaigns/analytics"
            : AccountUrl(query.AdAccountId) + "/analytics";
        var parts = new List<string>
        {
            "start_date=" + RequireYmd(query.Start),
            "end_date=" + RequireYmd(query.End),
            "columns=" + Uri.EscapeDataString(query.Columns),
            "granularity=" + query.Granularity,
            "click_window_days=" + ClickWindowDays.ToString(CultureInfo.InvariantCulture),
            "engagement_window_days=" + EngagementWindowDays.ToString(CultureInfo.InvariantCulture),
            "view_window_days=" + ViewWindowDays.ToString(CultureInfo.InvariantCulture),
            "conversion_report_time=" + ConversionReportTime,
        };
        if (query.Kind == PinterestQueryKind.Campaign)
        {
            if (query.CampaignIds is null || query.CampaignIds.Count == 0)
                throw new PinterestParameterException("Analytics de campanha sem ids.");
            parts.Add("campaign_ids=" + string.Join(",", query.CampaignIds.Select(RequireId)));
        }

        if (!string.IsNullOrWhiteSpace(query.ReportingTimezone))
            parts.Add("reporting_timezone=" + query.ReportingTimezone);
        return path + "?" + string.Join("&", parts);
    }

    public static string ReportUrl(string adAccountId, string? token)
    {
        var url = AccountUrl(adAccountId) + "/reports";
        if (!string.IsNullOrEmpty(token))
            url += "?token=" + Uri.EscapeDataString(token);
        return url;
    }

    public static string ReportBody(PinterestReportRequest request)
    {
        var payload = new Dictionary<string, object?>
        {
            ["start_date"] = RequireYmd(request.Start),
            ["end_date"] = RequireYmd(request.End),
            ["granularity"] = request.Granularity,
            ["click_window_days"] = ClickWindowDays,
            ["engagement_window_days"] = EngagementWindowDays,
            ["view_window_days"] = ViewWindowDays,
            ["conversion_report_time"] = ConversionReportTime,
            ["level"] = "CAMPAIGN",
            ["columns"] = request.Columns,
            ["report_format"] = "JSON",
            ["primary_sort"] = "BY_DATE",
        };
        if (!string.IsNullOrWhiteSpace(request.ReportingTimezone))
            payload["reporting_timezone"] = request.ReportingTimezone;
        return JsonSerializer.Serialize(payload);
    }

    public static PinterestProfile ReadProfile(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        return new PinterestProfile(
            Text(root, "id") ?? "",
            Text(root, "name") ?? "",
            Text(root, "currency"),
            Text(root, "time_zone"));
    }

    public static PinterestCampaignPage ReadCampaignPage(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var items = new List<PinterestCampaign>();
        if (Try(root, "items", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in list.EnumerateArray())
            {
                var id = Text(item, "id");
                if (string.IsNullOrWhiteSpace(id))
                    continue;
                items.Add(new PinterestCampaign(
                    id,
                    Text(item, "name") ?? "",
                    Text(item, "status"),
                    Text(item, "objective_type")));
            }
        }

        var bookmark = Text(root, "bookmark");
        return new PinterestCampaignPage(items, string.IsNullOrEmpty(bookmark) ? null : bookmark);
    }

    public static IReadOnlyList<PinterestRawRow> ReadAnalytics(string json)
    {
        using var document = JsonDocument.Parse(json);
        var rows = new List<PinterestRawRow>();
        CollectRows(document.RootElement, rows, null);
        return rows;
    }

    public static IReadOnlyList<PinterestAccountTotal> ReadAccountTotals(string json)
    {
        var totals = new List<PinterestAccountTotal>();
        foreach (var row in ReadAnalytics(json))
        {
            var date = ParseWhen(row.Date, null, PinterestGranularity.Daily).Date;
            totals.Add(new PinterestAccountTotal(date, row.SpendMicro, row.Impressions, row.Clicks));
        }

        return totals;
    }

    public static PinterestAssembly Assemble(
        PinterestGranularity granularity,
        IReadOnlyList<string> days,
        string currency,
        string adAccountId,
        IReadOnlyList<PinterestRawRow> metricRows,
        IReadOnlyList<PinterestRawRow>? conversionRows,
        IReadOnlyList<PinterestAccountTotal> accountTotals,
        IReadOnlyList<PinterestCampaign> campaigns)
    {
        var requested = new HashSet<string>(days.Select(RequireYmd), StringComparer.Ordinal);
        var known = new Dictionary<string, PinterestCampaign>(StringComparer.Ordinal);
        foreach (var campaign in campaigns)
        {
            if (!string.IsNullOrWhiteSpace(campaign.Id))
                known[campaign.Id] = campaign;
        }

        var delivery = new Dictionary<string, Bucket>(StringComparer.Ordinal);
        foreach (var row in metricRows)
            AddDelivery(granularity, requested, delivery, row);

        var funnels = new Dictionary<string, Funnel>(StringComparer.Ordinal);
        if (granularity == PinterestGranularity.Daily && conversionRows is not null)
        {
            foreach (var row in conversionRows)
                AddFunnel(requested, funnels, row);
        }

        var accounts = new Dictionary<string, PinterestAccountTotal>(StringComparer.Ordinal);
        foreach (var total in accountTotals)
        {
            var date = RequireYmd(total.Date);
            if (!requested.Contains(date))
                throw new PinterestIncompleteException("Total da conta fora do período (" + date + ").");
            accounts[date] = accounts.TryGetValue(date, out var prior)
                ? new PinterestAccountTotal(date, prior.SpendMicro + total.SpendMicro, prior.Impressions + total.Impressions, prior.Clicks + total.Clicks)
                : total with { Date = date };
        }

        var validated = new HashSet<string>(StringComparer.Ordinal);
        var open = new Dictionary<string, string>(StringComparer.Ordinal);
        // O controle que a conferência abaixo usa, guardado para a evidência.
        var control = new Dictionary<string, DayControl>(StringComparer.Ordinal);
        foreach (var day in requested)
        {
            long spend = 0;
            long impressions = 0;
            long clicks = 0;
            foreach (var bucket in delivery.Values)
            {
                if (bucket.Date != day)
                    continue;
                spend += bucket.SpendMicro;
                impressions += bucket.Impressions;
                clicks += bucket.Clicks;
            }

            if (!accounts.TryGetValue(day, out var account))
            {
                if (spend == 0 && impressions == 0 && clicks == 0)
                {
                    validated.Add(day);
                    continue;
                }

                open[day] = day + " não fecha: total da conta ausente.";
                continue;
            }

            var accountSpend = FromMicro(account.SpendMicro);
            var metricSpend = FromMicro(spend);
            control[day] = new DayControl
            {
                Source = "analytics:ad_account",
                Currency = currency,
                StoredSpend = metricSpend,
                ControlSpend = accountSpend,
                StoredImpressions = impressions,
                ControlImpressions = account.Impressions,
                StoredClicks = clicks,
                ControlClicks = account.Clicks,
                TolerancePct = SpendTolerancePct,
                ToleranceAbs = SpendToleranceAbs,
            };
            if (HasSpendGap(accountSpend, metricSpend) || impressions != account.Impressions || clicks != account.Clicks)
            {
                open[day] = day
                    + " não fecha: conta="
                    + accountSpend.ToString(CultureInfo.InvariantCulture)
                    + " campanhas="
                    + metricSpend.ToString(CultureInfo.InvariantCulture)
                    + " impressões "
                    + impressions.ToString(CultureInfo.InvariantCulture)
                    + "/"
                    + account.Impressions.ToString(CultureInfo.InvariantCulture)
                    + " cliques "
                    + clicks.ToString(CultureInfo.InvariantCulture)
                    + "/"
                    + account.Clicks.ToString(CultureInfo.InvariantCulture)
                    + ".";
                continue;
            }

            validated.Add(day);
        }

        var metrics = new List<PinterestMetric>();
        var conversions = new List<PinterestConversion>();
        var entityIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var bucket in delivery.Values)
        {
            if (!validated.Contains(bucket.Date))
                continue;
            if (bucket.SpendMicro == 0 && bucket.Impressions == 0 && bucket.Clicks == 0)
                continue;

            var funnelKey = bucket.CampaignId + "|" + bucket.Date;
            funnels.TryGetValue(funnelKey, out var funnel);
            var spend = FromMicro(bucket.SpendMicro);
            var value = granularity == PinterestGranularity.Daily ? FromMicro(funnel?.CheckoutMicro ?? 0) : 0m;
            known.TryGetValue(bucket.CampaignId, out var campaign);
            metrics.Add(new PinterestMetric(
                granularity == PinterestGranularity.Hourly ? "hourly" : "daily",
                "campaign",
                bucket.Date,
                bucket.Hour,
                bucket.CampaignId,
                NameOf(bucket, campaign),
                bucket.Impressions,
                bucket.Clicks,
                spend,
                bucket.Conversions,
                value,
                bucket.Engagements,
                bucket.Saves,
                bucket.VideoViews,
                bucket.Clicks > 0 ? decimal.Round(spend / bucket.Clicks, 4, MidpointRounding.AwayFromZero) : null,
                bucket.Impressions > 0 ? decimal.Round(spend / bucket.Impressions * 1000m, 4, MidpointRounding.AwayFromZero) : null,
                bucket.Impressions > 0 ? decimal.Round((decimal)bucket.Clicks / bucket.Impressions, 6, MidpointRounding.AwayFromZero) : null,
                funnel is not null && funnel.Checkout > 0 ? decimal.Round(spend / funnel.Checkout, 4, MidpointRounding.AwayFromZero) : null,
                spend > 0 ? decimal.Round(value / spend, 4, MidpointRounding.AwayFromZero) : null,
                currency));
            entityIds.Add(bucket.CampaignId);
        }

        if (granularity == PinterestGranularity.Daily)
        {
            foreach (var pair in funnels)
            {
                var split = pair.Key.Split('|', 2);
                var campaignId = split[0];
                var date = split[1];
                if (!validated.Contains(date))
                    continue;
                var spend = SpendOf(delivery, campaignId, date);
                AddConversion(conversions, date, campaignId, "add_to_cart", "funnel", pair.Value.AddToCart, 0m, spend);
                AddConversion(conversions, date, campaignId, "purchase", "primary", pair.Value.Checkout, FromMicro(pair.Value.CheckoutMicro), spend);
                AddConversion(conversions, date, campaignId, "lead", "primary", pair.Value.Lead, 0m, spend);
                AddConversion(conversions, date, campaignId, "signup", "secondary", pair.Value.Signup, 0m, spend);
                if (pair.Value.Checkout > 0 || pair.Value.AddToCart > 0 || pair.Value.Lead > 0 || pair.Value.Signup > 0)
                    entityIds.Add(campaignId);
            }
        }

        var entities = new List<PinterestEntity>();
        foreach (var id in entityIds)
        {
            known.TryGetValue(id, out var campaign);
            var name = campaign?.Name ?? "";
            foreach (var metric in metrics)
            {
                if (metric.CampaignPlatformId == id && metric.CampaignName.Length > 0)
                {
                    name = metric.CampaignName;
                    break;
                }
            }

            entities.Add(new PinterestEntity(
                "campaign",
                id,
                name,
                campaign is null ? "unknown" : NormalizeStatus(campaign.Status),
                campaign?.Objective,
                "{\"adAccountId\":" + JsonSerializer.Serialize(adAccountId) + "}"));
        }

        return new PinterestAssembly(new PinterestSlice(entities, metrics, conversions, validated, control), open);
    }

    public static string NormalizeStatus(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return "unknown";
        return raw.Trim().ToUpperInvariant() switch
        {
            "ACTIVE" => "active",
            "PAUSED" => "paused",
            "ARCHIVED" => "archived",
            _ => raw.Trim().ToLowerInvariant(),
        };
    }

    private static void AddDelivery(
        PinterestGranularity granularity,
        HashSet<string> requested,
        Dictionary<string, Bucket> delivery,
        PinterestRawRow row)
    {
        var when = ParseWhen(row.Date, row.Hour, granularity);
        if (!requested.Contains(when.Date))
            throw new PinterestIncompleteException("Linha fora do período (" + when.Date + ").");
        if (string.IsNullOrWhiteSpace(row.CampaignId))
        {
            if (row.SpendMicro != 0 || row.Impressions != 0 || row.Clicks != 0)
                throw new PinterestIncompleteException("Linha sem campanha.");
            return;
        }

        var hour = granularity == PinterestGranularity.Hourly ? when.Hour!.Value : DailyHour;
        var key = row.CampaignId + "|" + when.Date + "|" + hour.ToString(CultureInfo.InvariantCulture);
        if (!delivery.TryGetValue(key, out var bucket))
        {
            bucket = new Bucket
            {
                CampaignId = row.CampaignId,
                Date = when.Date,
                Hour = hour,
                Name = row.CampaignName ?? "",
            };
            delivery[key] = bucket;
        }

        if (bucket.Name.Length == 0 && !string.IsNullOrWhiteSpace(row.CampaignName))
            bucket.Name = row.CampaignName;
        bucket.SpendMicro += row.SpendMicro;
        bucket.Impressions += row.Impressions;
        bucket.Clicks += row.Clicks;
        bucket.Conversions += row.Conversions;
        bucket.Engagements += row.Engagements;
        bucket.Saves += row.Saves;
        bucket.VideoViews += row.VideoViews;
    }

    private static void AddFunnel(HashSet<string> requested, Dictionary<string, Funnel> funnels, PinterestRawRow row)
    {
        var when = ParseWhen(row.Date, row.Hour, PinterestGranularity.Daily);
        if (!requested.Contains(when.Date))
            throw new PinterestIncompleteException("Conversão fora do período (" + when.Date + ").");
        if (string.IsNullOrWhiteSpace(row.CampaignId))
        {
            if (row.Checkout > 0 || row.AddToCart > 0 || row.Lead > 0 || row.Signup > 0)
                throw new PinterestIncompleteException("Conversão sem campanha.");
            return;
        }

        var key = row.CampaignId + "|" + when.Date;
        if (!funnels.TryGetValue(key, out var funnel))
        {
            funnel = new Funnel();
            funnels[key] = funnel;
        }

        funnel.Checkout += row.Checkout;
        funnel.CheckoutMicro += row.CheckoutValueMicro;
        funnel.AddToCart += row.AddToCart;
        funnel.Lead += row.Lead;
        funnel.Signup += row.Signup;
    }

    private static (string Date, int? Hour) ParseWhen(string? dateRaw, string? hourRaw, PinterestGranularity granularity)
    {
        int? hour = null;
        if (!string.IsNullOrWhiteSpace(hourRaw))
        {
            if (!int.TryParse(hourRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var explicitHour) || explicitHour is < 0 or > 23)
                throw new PinterestIncompleteException("Hora ilegível em " + dateRaw + ".");
            hour = explicitHour;
        }

        var raw = dateRaw?.Trim() ?? "";
        var match = WhenPattern().Match(raw);
        if (!match.Success)
            throw new PinterestIncompleteException("Data ilegível em " + raw + ".");
        if (hour is null && match.Groups[2].Success)
        {
            var parsed = int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
            if (parsed is < 0 or > 23)
                throw new PinterestIncompleteException("Hora ilegível em " + raw + ".");
            hour = parsed;
        }

        if (granularity == PinterestGranularity.Hourly && hour is null)
            throw new PinterestIncompleteException("Hora ilegível em " + raw + ".");
        return (match.Groups[1].Value, hour);
    }

    private static void AddConversion(
        List<PinterestConversion> conversions,
        string date,
        string campaignId,
        string action,
        string category,
        decimal count,
        decimal value,
        decimal spend)
    {
        if (count <= 0)
            return;
        conversions.Add(new PinterestConversion(
            "daily",
            date,
            DailyHour,
            campaignId,
            action,
            category,
            count,
            value,
            decimal.Round(spend / count, 4, MidpointRounding.AwayFromZero)));
    }

    private static decimal SpendOf(Dictionary<string, Bucket> delivery, string campaignId, string date)
    {
        long micro = 0;
        foreach (var bucket in delivery.Values)
        {
            if (bucket.CampaignId == campaignId && bucket.Date == date)
                micro += bucket.SpendMicro;
        }

        return FromMicro(micro);
    }

    private static string NameOf(Bucket bucket, PinterestCampaign? campaign)
    {
        if (bucket.Name.Length > 0)
            return bucket.Name;
        return campaign?.Name ?? "";
    }

    private static void CollectRows(JsonElement element, List<PinterestRawRow> rows, string? inheritedDate)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                    CollectRows(item, rows, inheritedDate);
                break;
            case JsonValueKind.Object:
                if (LooksLikeRow(element))
                    rows.Add(ReadRow(element, inheritedDate));
                else
                {
                    foreach (var property in element.EnumerateObject())
                    {
                        var next = YmdPattern().IsMatch(property.Name) ? property.Name : inheritedDate;
                        CollectRows(property.Value, rows, next);
                    }
                }

                break;
        }
    }

    private static bool LooksLikeRow(JsonElement element)
        => Has(element, "CAMPAIGN_ID")
            || Has(element, "SPEND_IN_MICRO_DOLLAR")
            || Has(element, "DATE")
            || Has(element, "IMPRESSION_1");

    private static PinterestRawRow ReadRow(JsonElement element, string? inheritedDate)
    {
        var date = Text(element, "DATE") ?? inheritedDate;
        var hour = Text(element, "HOUR") ?? Text(element, "HOUR_OF_DAY");
        return new PinterestRawRow(
            Text(element, "CAMPAIGN_ID"),
            date,
            hour,
            Text(element, "CAMPAIGN_NAME"),
            Whole(element, "SPEND_IN_MICRO_DOLLAR"),
            Whole(element, "IMPRESSION_1"),
            Whole(element, "CLICKTHROUGH_1"),
            Amount(element, "TOTAL_CONVERSIONS"),
            Whole(element, "TOTAL_ENGAGEMENT"),
            Whole(element, "REPIN_1"),
            Whole(element, "TOTAL_VIDEO_MRC_VIEWS"),
            Amount(element, "TOTAL_CHECKOUT"),
            Whole(element, "TOTAL_CHECKOUT_VALUE_IN_MICRO_DOLLAR"),
            Amount(element, "TOTAL_CLICK_ADD_TO_CART") + Amount(element, "TOTAL_VIEW_ADD_TO_CART"),
            Amount(element, "TOTAL_LEAD"),
            Amount(element, "TOTAL_SIGNUP"));
    }

    private static bool IsVolume(string message)
    {
        var text = message.ToLowerInvariant();
        return text.Contains("reduce the amount", StringComparison.Ordinal)
            || text.Contains("too much", StringComparison.Ordinal)
            || text.Contains("too large", StringComparison.Ordinal)
            || text.Contains("timed out", StringComparison.Ordinal)
            || text.Contains("timeout", StringComparison.Ordinal);
    }

    private static string ReadMessage(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
            return "";
        try
        {
            using var document = JsonDocument.Parse(body);
            return Text(document.RootElement, "message") ?? Text(document.RootElement, "code") ?? "";
        }
        catch (JsonException)
        {
            return body.Length > 180 ? body[..180] : body;
        }
    }

    private static bool Has(JsonElement element, string name)
        => Try(element, name, out _);

    private static string? Text(JsonElement element, string name)
    {
        if (!Try(element, name, out var value) || value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return null;
        if (value.ValueKind == JsonValueKind.String)
            return value.GetString();
        if (value.ValueKind == JsonValueKind.Number)
            return value.GetRawText();
        return null;
    }

    private static long Whole(JsonElement element, string name)
    {
        if (!Try(element, name, out var value) || value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return 0;
        if (value.ValueKind == JsonValueKind.Number)
        {
            if (value.TryGetInt64(out var whole))
                return whole;
            if (value.TryGetDecimal(out var number))
                return Truncate(name, number);
        }

        if (value.ValueKind == JsonValueKind.String)
        {
            var text = value.GetString() ?? "";
            if (long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var whole))
                return whole;
            if (decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out var number))
                return Truncate(name, number);
        }

        return 0;
    }

    private static long Truncate(string name, decimal number)
    {
        if (number != decimal.Truncate(number))
            throw new PinterestIncompleteException("Valor fracionário em " + name + ".");
        return (long)number;
    }

    private static decimal Amount(JsonElement element, string name)
    {
        if (!Try(element, name, out var value) || value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return 0;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var number))
            return number;
        if (value.ValueKind == JsonValueKind.String
            && decimal.TryParse(value.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed))
            return parsed;
        return 0;
    }

    private static bool Try(JsonElement element, string name, out JsonElement value)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                if (property.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                {
                    value = property.Value;
                    return true;
                }
            }
        }

        value = default;
        return false;
    }

    private static string RequireYmd(string ymd)
    {
        if (ymd is null || !YmdPattern().IsMatch(ymd))
            throw new ArgumentException("Data inválida: " + ymd);
        return ymd;
    }

    private static string RequireId(string id)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Any(letter => !char.IsDigit(letter)))
            throw new PinterestParameterException("Id de campanha inválido.");
        return id;
    }

    private static string Escape(string value)
        => Uri.EscapeDataString(value.Trim());

    [GeneratedRegex(@"^(\d{4}-\d{2}-\d{2})(?:[T\s](\d{1,2}))?", RegexOptions.CultureInvariant)]
    private static partial Regex WhenPattern();

    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}$", RegexOptions.CultureInvariant)]
    private static partial Regex YmdPattern();

    private sealed class Bucket
    {
        public string CampaignId { get; set; } = "";
        public string Date { get; set; } = "";
        public int Hour { get; set; }
        public string Name { get; set; } = "";
        public long SpendMicro { get; set; }
        public long Impressions { get; set; }
        public long Clicks { get; set; }
        public decimal Conversions { get; set; }
        public long Engagements { get; set; }
        public long Saves { get; set; }
        public long VideoViews { get; set; }
    }

    private sealed class Funnel
    {
        public decimal Checkout { get; set; }
        public long CheckoutMicro { get; set; }
        public decimal AddToCart { get; set; }
        public decimal Lead { get; set; }
        public decimal Signup { get; set; }
    }
}
