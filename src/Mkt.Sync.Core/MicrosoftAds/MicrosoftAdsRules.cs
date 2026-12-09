using System.Globalization;
using Mkt.Sync.Core.Integrity;
using System.Text;
using System.Text.RegularExpressions;

namespace Mkt.Sync.Core.MicrosoftAds;

/// <summary>
/// Regras do Reporting SOAP v13. O dia só fecha quando o summary da campanha
/// e a soma das linhas de campanha batem em gasto, impressões e cliques.
/// O diário deixa o fuso nulo, como o adapter TypeScript. O horário pede o enum da conta.
/// </summary>
public static partial class MicrosoftAdsRules
{
    public const string Platform = "microsoft_ads";
    public const string ConversionSource = "microsoft_ads";
    public const string ReportingEndpoint = "https://reporting.api.bingads.microsoft.com/Api/Advertiser/Reporting/v13/ReportingService.svc";
    public const string ReportingNamespace = "https://bingads.microsoft.com/Reporting/v13";
    public const string TokenEndpoint = "https://login.microsoftonline.com/common/oauth2/v2.0/token";
    public const string OAuthScope = "https://ads.microsoft.com/msads.manage offline_access";
    public const string ArrayNamespace = "http://schemas.microsoft.com/2003/10/Serialization/Arrays";

    public const int DailyRangeDays = 7;
    public const int HourlyRangeDays = 1;
    public const int BlockConcurrency = 2;
    public const int ReportConcurrency = 2;
    public const int InsertChunk = 500;
    public const int DailyHour = -1;
    public const int RateStrikes = 3;
    public const int TransientAttempts = 4;
    public const int PollAttempts = 60;
    public const double Burst = 2;
    public const double RefillPerSecond = 1;
    public const int MaxPerMinute = 40;

    public static readonly TimeSpan Safety = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(90);
    public static readonly TimeSpan DownloadTimeout = TimeSpan.FromMinutes(3);
    public static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(5);

    private static readonly string[] CampaignColumns =
    [
        "TimePeriod", "AccountId", "CampaignId", "CampaignName", "CampaignStatus",
        "CurrencyCode", "Impressions", "Clicks", "Spend", "Conversions", "Revenue",
    ];

    private static readonly string[] AdGroupColumns =
    [
        "TimePeriod", "CampaignId", "CampaignName", "AdGroupId", "AdGroupName", "Status",
        "CurrencyCode", "Impressions", "Clicks", "Spend", "Conversions", "Revenue",
    ];

    private static readonly string[] AdColumns =
    [
        "TimePeriod", "CampaignId", "CampaignName", "AdGroupId", "AdGroupName", "AdId",
        "AdTitle", "AdStatus", "CurrencyCode", "Impressions", "Clicks", "Spend", "Conversions", "Revenue",
    ];

    private static readonly string[] GoalColumns =
    [
        "TimePeriod", "CampaignId", "Goal", "GoalId", "AllConversions", "AllRevenue",
    ];

    private static readonly string[] SummaryColumns =
    [
        "CampaignId", "Impressions", "Clicks", "Spend", "Conversions",
    ];

    private static readonly Dictionary<string, string> TimeZones = new(StringComparer.Ordinal)
    {
        ["America/Sao_Paulo"] = "Brasilia",
        ["America/Fortaleza"] = "Brasilia",
        ["America/Recife"] = "Brasilia",
        ["America/Manaus"] = "CaracasLaPaz",
        ["America/Rio_Branco"] = "BogotaLimaQuito",
        ["America/Noronha"] = "MidAtlantic",
        ["America/New_York"] = "EasternTimeUSCanada",
        ["America/Los_Angeles"] = "PacificTimeUSCanadaTijuana",
        ["America/Mexico_City"] = "GuadalajaraMexicoCityMonterrey",
        ["America/Argentina/Buenos_Aires"] = "BuenosAiresGeorgetown",
        ["Europe/Lisbon"] = "GreenwichMeanTimeDublinEdinburghLisbonLondon",
        ["Europe/London"] = "GreenwichMeanTimeDublinEdinburghLisbonLondon",
        ["Europe/Madrid"] = "BrusselsCopenhagenMadridParis",
        ["Etc/UTC"] = "GreenwichMeanTimeDublinEdinburghLisbonLondon",
    };

    public static int RangeDays(MicrosoftAdsGranularity granularity)
        => granularity == MicrosoftAdsGranularity.Hourly ? HourlyRangeDays : DailyRangeDays;

    /// <summary>Fora do mapa, o produto usa Brasília. O diário não chama isto: o fuso do relatório fica nulo.</summary>
    public static string ReportTimeZone(string? iana)
    {
        var key = iana?.Trim() ?? "";
        return TimeZones.TryGetValue(key, out var zone) ? zone : "Brasilia";
    }

    /// <summary>Hoje e ontem, no fuso da conta, ficam partial. Dois dias atrás fica complete.</summary>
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

    public static IReadOnlyList<IReadOnlyList<string>> Blocks(IReadOnlyList<string> days, MicrosoftAdsGranularity granularity)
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

    public static bool HasCountGap(long account, long metric)
    {
        var diff = Math.Abs(account - metric);
        var limit = Math.Abs(account) * 0.01m;
        return diff > limit;
    }

    public static string NormalizeStatus(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return "unknown";
        var status = raw.Trim().ToLowerInvariant();
        return status switch
        {
            "active" or "enabled" or "running" => "active",
            "paused" or "inactive" => "paused",
            "deleted" => "removed",
            "expired" or "ended" => "archived",
            _ => status,
        };
    }

    public static string? ExtractXmlValue(string xml, string tag)
    {
        var match = XmlValue(tag).Match(xml);
        return match.Success ? match.Groups[1].Value.Trim() : null;
    }

    public static string EscapeXml(string value)
        => value.Replace("&", "&amp;", StringComparison.Ordinal)
            .Replace("<", "&lt;", StringComparison.Ordinal)
            .Replace(">", "&gt;", StringComparison.Ordinal)
            .Replace("\"", "&quot;", StringComparison.Ordinal)
            .Replace("'", "&apos;", StringComparison.Ordinal);

    public static string UnescapeXml(string value)
        => value.Replace("&lt;", "<", StringComparison.Ordinal)
            .Replace("&gt;", ">", StringComparison.Ordinal)
            .Replace("&quot;", "\"", StringComparison.Ordinal)
            .Replace("&apos;", "'", StringComparison.Ordinal)
            .Replace("&amp;", "&", StringComparison.Ordinal);

    public static string BuildEnvelope(
        string action,
        string developerToken,
        string accessToken,
        string? customerId,
        string accountId,
        string bodyXml)
    {
        var header = "<Action mustUnderstand=\"1\" xmlns=\"http://www.w3.org/2005/08/addressing\">" + EscapeXml(action) + "</Action>"
            + Element("DeveloperToken", developerToken)
            + Element("AuthenticationToken", accessToken);
        if (!string.IsNullOrWhiteSpace(customerId))
            header += Element("CustomerId", customerId);
        header += Element("CustomerAccountId", accountId);

        return "<?xml version=\"1.0\" encoding=\"utf-8\"?>"
            + "<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\" xmlns:i=\"http://www.w3.org/2001/XMLSchema-instance\">"
            + "<s:Header>" + header + "</s:Header>"
            + "<s:Body>" + bodyXml + "</s:Body>"
            + "</s:Envelope>";
    }

    public static string BuildReportRequest(MicrosoftAdsReport report, string accountId)
    {
        var (type, columnElement, columns, nilScopes) = Shape(report.Kind);
        var columnsXml = "<Columns>"
            + string.Concat(columns.Select(column => "<" + columnElement + ">" + column + "</" + columnElement + ">"))
            + "</Columns>";
        var zone = string.IsNullOrWhiteSpace(report.ReportTimeZone)
            ? "<ReportTimeZone i:nil=\"true\"/>"
            : "<ReportTimeZone>" + EscapeXml(report.ReportTimeZone) + "</ReportTimeZone>";

        return "<ReportRequest i:type=\"" + type + "\">"
            + "<ExcludeColumnHeaders>false</ExcludeColumnHeaders>"
            + "<ExcludeReportFooter>true</ExcludeReportFooter>"
            + "<ExcludeReportHeader>true</ExcludeReportHeader>"
            + "<Format>Csv</Format>"
            + "<FormatVersion>2.0</FormatVersion>"
            + "<ReportName>" + EscapeXml(report.Name) + "</ReportName>"
            + "<ReturnOnlyCompleteData>false</ReturnOnlyCompleteData>"
            + "<Aggregation>" + EscapeXml(report.Aggregation) + "</Aggregation>"
            + columnsXml
            + "<Filter i:nil=\"true\"/>"
            + Scope(accountId, nilScopes)
            + "<Time>"
            + "<CustomDateRangeEnd>" + DateXml(report.End) + "</CustomDateRangeEnd>"
            + "<CustomDateRangeStart>" + DateXml(report.Start) + "</CustomDateRangeStart>"
            + "<PredefinedTime i:nil=\"true\"/>"
            + zone
            + "</Time>"
            + "</ReportRequest>";
    }

    public static MicrosoftAdsFailure Classify(int status, string body)
    {
        var code = ExtractXmlValue(body, "ErrorCode");
        var message = FaultMessage(body, code);
        var fault = body.Contains("<Fault", StringComparison.OrdinalIgnoreCase);
        if (status == 401 || IsAuthCode(code) || ContainsTokenFault(message))
            return new MicrosoftAdsFailure(MicrosoftAdsFailureKind.Auth, message, Refreshable(status, code, message));
        if (status == 429 || code == "117")
            return new MicrosoftAdsFailure(MicrosoftAdsFailureKind.RateLimit, message, false);
        if (fault && status is >= 200 and < 300)
            return new MicrosoftAdsFailure(MicrosoftAdsFailureKind.Permanent, message, false);
        if (status is >= 200 and < 300)
            return new MicrosoftAdsFailure(MicrosoftAdsFailureKind.None, message, false);
        if (status is 408 or >= 500)
            return new MicrosoftAdsFailure(MicrosoftAdsFailureKind.Transient, message, false);
        return new MicrosoftAdsFailure(MicrosoftAdsFailureKind.Permanent, message, false);
    }

    public static IReadOnlyList<Dictionary<string, string>> ReadCsv(string csv)
    {
        var rows = ParseCsv(csv.TrimStart('\uFEFF'));
        if (rows.Count < 2)
            return [];

        var header = rows[0].Select(NormalizeHeader).ToArray();
        var records = new List<Dictionary<string, string>>(rows.Count - 1);
        for (var i = 1; i < rows.Count; i++)
        {
            var record = new Dictionary<string, string>(StringComparer.Ordinal);
            for (var column = 0; column < header.Length; column++)
            {
                if (header[column].Length == 0)
                    continue;
                record[header[column]] = column < rows[i].Count ? rows[i][column] : "";
            }

            records.Add(record);
        }

        return records;
    }

    public static string Pick(IReadOnlyDictionary<string, string> row, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (row.TryGetValue(NormalizeHeader(key), out var value) && value.Length > 0)
                return value;
        }

        return "";
    }

    public static decimal ParseDecimal(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return 0;
        var cleaned = raw.Replace("\"", "", StringComparison.Ordinal)
            .Replace("%", "", StringComparison.Ordinal)
            .Replace(",", "", StringComparison.Ordinal)
            .Trim();
        return decimal.TryParse(cleaned, NumberStyles.Number, CultureInfo.InvariantCulture, out var value) ? value : 0;
    }

    /// <summary>FormatVersion 2.0 usa <c>yyyy-mm-dd|hora</c>. A 1.0 usa <c>mm/dd/yyyy …|hora</c>.</summary>
    public static (string Date, int Hour)? ParseHourlyTimePeriod(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        var value = raw.Trim().Trim('"');
        var pipe = value.LastIndexOf('|');
        if (pipe <= 0)
            return null;
        if (!int.TryParse(value[(pipe + 1)..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var hour) || hour is < 0 or > 23)
            return null;
        var date = ParseDate(value[..pipe]);
        return date is null ? null : (date, hour);
    }

    public static MicrosoftAdsAssembly Assemble(
        MicrosoftAdsGranularity granularity,
        IReadOnlyList<string> days,
        IReadOnlyList<Dictionary<string, string>> campaigns,
        IReadOnlyList<Dictionary<string, string>>? adGroups,
        IReadOnlyList<Dictionary<string, string>>? ads,
        IReadOnlyList<Dictionary<string, string>>? goals,
        IReadOnlyList<Dictionary<string, string>> summary)
    {
        var requested = new HashSet<string>(days.Select(RequireYmd), StringComparer.Ordinal);
        string? broken = null;
        var deliveries = new List<Delivery>();

        void Break(string reason) => broken ??= reason;

        foreach (var row in campaigns)
            ReadDelivery(row, granularity, "campaign", requested, deliveries, Break);
        if (granularity == MicrosoftAdsGranularity.Daily)
        {
            foreach (var row in adGroups ?? [])
                ReadDelivery(row, MicrosoftAdsGranularity.Daily, "adgroup", requested, deliveries, Break);
            foreach (var row in ads ?? [])
                ReadDelivery(row, MicrosoftAdsGranularity.Daily, "ad", requested, deliveries, Break);
        }

        var (summarySpend, summaryImpressions, summaryClicks) = ReadSummary(summary, Break);
        if (broken is not null)
            return Open(requested, broken);

        decimal spend = 0;
        long impressions = 0;
        long clicks = 0;
        foreach (var row in deliveries)
        {
            if (row.Level != "campaign" || !requested.Contains(row.Date))
                continue;
            spend += row.Spend;
            impressions += row.Impressions;
            clicks += row.Clicks;
        }

        if (HasSpendGap(summarySpend, spend) || HasCountGap(summaryImpressions, impressions) || HasCountGap(summaryClicks, clicks))
        {
            return Open(
                requested,
                "não fecha: summary="
                + summarySpend.ToString(CultureInfo.InvariantCulture)
                + " campanhas="
                + spend.ToString(CultureInfo.InvariantCulture)
                + " impressões "
                + impressions.ToString(CultureInfo.InvariantCulture)
                + "/"
                + summaryImpressions.ToString(CultureInfo.InvariantCulture)
                + " cliques "
                + clicks.ToString(CultureInfo.InvariantCulture)
                + "/"
                + summaryClicks.ToString(CultureInfo.InvariantCulture));
        }

        var grain = granularity == MicrosoftAdsGranularity.Hourly ? "hourly" : "daily";
        var metrics = BuildMetrics(grain, deliveries);
        var conversions = granularity == MicrosoftAdsGranularity.Daily
            ? BuildConversions(goals ?? [], requested, metrics, Break)
            : [];
        if (broken is not null)
            return Open(requested, broken);

        // O Summary vem agregado pelo bloco inteiro; atribuí-lo a um dia só é
        // honesto quando o bloco tem um dia. Bloco maior fica sem controle até o
        // relatório passar a sair por dia (a mesma pendência do Google Ads).
        var control = new Dictionary<string, DayControl>(StringComparer.Ordinal);
        if (requested.Count == 1)
        {
            control[requested.First()] = new DayControl
            {
                Source = "report:summary",
                Currency = metrics.Count > 0 ? metrics[0].Currency : null,
                StoredSpend = spend,
                ControlSpend = summarySpend,
                StoredImpressions = impressions,
                ControlImpressions = summaryImpressions,
                StoredClicks = clicks,
                ControlClicks = summaryClicks,
                TolerancePct = SpendTolerancePct,
                ToleranceAbs = SpendToleranceAbs,
            };
        }

        return new MicrosoftAdsAssembly(
            new MicrosoftAdsSlice(BuildEntities(deliveries), metrics, conversions, requested, control),
            new Dictionary<string, string>(StringComparer.Ordinal));
    }

    private static MicrosoftAdsAssembly Open(IReadOnlySet<string> days, string reason)
    {
        var open = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var day in days)
            open[day] = day + " " + reason;
        return new MicrosoftAdsAssembly(MicrosoftAdsSlice.Empty, open);
    }

    private static void ReadDelivery(
        IReadOnlyDictionary<string, string> row,
        MicrosoftAdsGranularity granularity,
        string level,
        IReadOnlySet<string> requested,
        List<Delivery> deliveries,
        Action<string> broken)
    {
        var campaignId = Pick(row, "CampaignId");
        var adGroupId = level == "campaign" ? "" : Pick(row, "AdGroupId");
        var adId = level == "ad" ? Pick(row, "AdId") : "";
        var impressions = Whole(ParseDecimal(Pick(row, "Impressions")));
        var clicks = Whole(ParseDecimal(Pick(row, "Clicks")));
        var spend = ParseDecimal(Pick(row, "Spend"));
        var conversions = ParseDecimal(Pick(row, "Conversions"));
        var revenue = ParseDecimal(Pick(row, "Revenue"));
        var live = impressions != 0 || clicks != 0 || spend != 0 || conversions != 0 || revenue != 0;
        if (!NumericId().IsMatch(campaignId) || (level != "campaign" && !NumericId().IsMatch(adGroupId)) || (level == "ad" && !NumericId().IsMatch(adId)))
        {
            if (live)
                broken("tem linha sem id numérico.");
            return;
        }

        var period = Pick(row, "TimePeriod");
        string? date;
        var hour = DailyHour;
        if (granularity == MicrosoftAdsGranularity.Hourly)
        {
            var parsed = ParseHourlyTimePeriod(period);
            if (parsed is null)
            {
                if (live || period.Length > 0)
                    broken("tem TimePeriod ilegível" + (period.Length == 0 ? "." : " (\"" + period + "\")."));
                return;
            }

            date = parsed.Value.Date;
            hour = parsed.Value.Hour;
        }
        else
        {
            date = ParseDate(period);
            if (date is null)
            {
                if (live || period.Length > 0)
                    broken("tem TimePeriod ilegível" + (period.Length == 0 ? "." : " (\"" + period + "\")."));
                return;
            }
        }

        if (!requested.Contains(date))
        {
            if (live)
                broken("tem linha fora do período (" + date + ").");
            return;
        }

        var status = level switch
        {
            "adgroup" => Pick(row, "Status", "AdGroupStatus"),
            "ad" => Pick(row, "AdStatus"),
            _ => Pick(row, "CampaignStatus"),
        };
        var campaignName = Pick(row, "CampaignName");
        deliveries.Add(new Delivery(
            level,
            date,
            hour,
            campaignId,
            campaignName.Length == 0 ? campaignId : campaignName,
            adGroupId,
            Pick(row, "AdGroupName"),
            adId,
            Pick(row, "AdTitle"),
            status,
            Pick(row, "CurrencyCode"),
            impressions,
            clicks,
            spend,
            conversions,
            revenue));
    }

    private static (decimal Spend, long Impressions, long Clicks) ReadSummary(
        IReadOnlyList<Dictionary<string, string>> rows,
        Action<string> broken)
    {
        decimal spend = 0;
        long impressions = 0;
        long clicks = 0;
        foreach (var row in rows)
        {
            var impressionsRow = Whole(ParseDecimal(Pick(row, "Impressions")));
            var clicksRow = Whole(ParseDecimal(Pick(row, "Clicks")));
            var spendRow = ParseDecimal(Pick(row, "Spend"));
            var live = impressionsRow != 0 || clicksRow != 0 || spendRow != 0 || ParseDecimal(Pick(row, "Conversions")) != 0;
            if (!NumericId().IsMatch(Pick(row, "CampaignId")))
            {
                if (live)
                    broken("tem summary sem id de campanha.");
                continue;
            }

            spend += spendRow;
            impressions += impressionsRow;
            clicks += clicksRow;
        }

        return (spend, impressions, clicks);
    }

    private static List<MicrosoftAdsMetric> BuildMetrics(string granularity, List<Delivery> deliveries)
    {
        var grouped = new Dictionary<string, Delivery>(StringComparer.Ordinal);
        foreach (var row in deliveries)
        {
            var key = row.Date + "\t" + row.Hour.ToString(CultureInfo.InvariantCulture) + "\t" + row.Level + "\t" + row.CampaignId + "\t" + row.AdGroupId + "\t" + row.AdId;
            if (!grouped.TryGetValue(key, out var prior))
            {
                grouped[key] = row;
                continue;
            }

            grouped[key] = prior with
            {
                CampaignName = prior.CampaignName.Length == 0 ? row.CampaignName : prior.CampaignName,
                AdGroupName = string.IsNullOrEmpty(prior.AdGroupName) ? row.AdGroupName : prior.AdGroupName,
                AdName = string.IsNullOrEmpty(prior.AdName) ? row.AdName : prior.AdName,
                Status = string.IsNullOrEmpty(prior.Status) ? row.Status : prior.Status,
                Currency = string.IsNullOrEmpty(prior.Currency) ? row.Currency : prior.Currency,
                Impressions = prior.Impressions + row.Impressions,
                Clicks = prior.Clicks + row.Clicks,
                Spend = prior.Spend + row.Spend,
                Conversions = prior.Conversions + row.Conversions,
                Revenue = prior.Revenue + row.Revenue,
            };
        }

        var metrics = new List<MicrosoftAdsMetric>(grouped.Count);
        foreach (var row in grouped.Values)
        {
            var rates = Rates(row.Impressions, row.Clicks, row.Spend, row.Conversions, row.Revenue);
            metrics.Add(new MicrosoftAdsMetric(
                granularity,
                row.Level,
                row.Date,
                row.Hour,
                row.CampaignId,
                row.CampaignName,
                row.AdGroupId,
                row.Level == "campaign" ? null : BlankToNull(row.AdGroupName),
                row.AdId,
                row.Level == "ad" ? BlankToNull(row.AdName.Length == 0 ? row.AdId : row.AdName) : null,
                row.Impressions,
                row.Clicks,
                row.Spend,
                row.Conversions,
                row.Revenue,
                rates.Cpc,
                rates.Cpm,
                rates.Ctr,
                rates.Cpa,
                rates.Roas,
                Currency(row.Currency)));
        }

        return metrics;
    }

    private static List<MicrosoftAdsConversion> BuildConversions(
        IReadOnlyList<Dictionary<string, string>> rows,
        IReadOnlySet<string> requested,
        IReadOnlyList<MicrosoftAdsMetric> metrics,
        Action<string> broken)
    {
        var spendByCampaign = new Dictionary<string, decimal>(StringComparer.Ordinal);
        foreach (var metric in metrics)
        {
            if (metric.EntityLevel != "campaign")
                continue;
            var key = metric.Date + "\t" + metric.CampaignPlatformId;
            spendByCampaign[key] = spendByCampaign.GetValueOrDefault(key) + metric.Spend;
        }

        var grouped = new Dictionary<string, MicrosoftAdsConversion>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            var count = ParseDecimal(Pick(row, "AllConversions", "Conversions"));
            if (count <= 0)
                continue;
            var campaignId = Pick(row, "CampaignId");
            var period = Pick(row, "TimePeriod");
            var date = ParseDate(period);
            if (!NumericId().IsMatch(campaignId) || date is null || !requested.Contains(date))
            {
                broken("tem meta sem campanha ou data.");
                continue;
            }

            var action = Pick(row, "Goal");
            if (action.Length == 0)
                action = Pick(row, "GoalId");
            if (action.Length == 0)
                action = "conversion";
            var value = ParseDecimal(Pick(row, "AllRevenue", "Revenue"));
            var key = date + "\t" + campaignId + "\t" + action;
            if (!grouped.TryGetValue(key, out var prior))
            {
                grouped[key] = new MicrosoftAdsConversion("daily", date, DailyHour, campaignId, action, count, value, null);
                continue;
            }

            grouped[key] = prior with
            {
                Conversions = prior.Conversions + count,
                ConversionValue = prior.ConversionValue + value,
            };
        }

        var conversions = new List<MicrosoftAdsConversion>(grouped.Count);
        foreach (var row in grouped.Values)
        {
            var spend = spendByCampaign.GetValueOrDefault(row.Date + "\t" + row.CampaignPlatformId);
            decimal? cost = row.Conversions == 0 ? null : decimal.Round(spend / row.Conversions, 4, MidpointRounding.AwayFromZero);
            conversions.Add(row with { CostPerConversion = cost });
        }

        return conversions;
    }

    private static List<MicrosoftAdsEntity> BuildEntities(List<Delivery> deliveries)
    {
        var unique = new Dictionary<string, MicrosoftAdsEntity>(StringComparer.Ordinal);
        foreach (var row in deliveries)
        {
            var id = row.Level switch
            {
                "adgroup" => row.AdGroupId,
                "ad" => row.AdId,
                _ => row.CampaignId,
            };
            var name = row.Level switch
            {
                "adgroup" => string.IsNullOrEmpty(row.AdGroupName) ? id : row.AdGroupName,
                "ad" => string.IsNullOrEmpty(row.AdName) ? id : row.AdName,
                _ => row.CampaignName.Length == 0 ? id : row.CampaignName,
            };
            var parent = row.Level switch
            {
                "adgroup" => row.CampaignId,
                "ad" => row.AdGroupId,
                _ => null,
            };
            unique[row.Level + ":" + id] = new MicrosoftAdsEntity(row.Level, id, parent, name, NormalizeStatus(row.Status));
        }

        return unique.Values.ToList();
    }

    private static (decimal? Cpc, decimal? Cpm, decimal? Ctr, decimal? Cpa, decimal? Roas) Rates(
        long impressions,
        long clicks,
        decimal spend,
        decimal conversions,
        decimal value)
    {
        static decimal? Div(decimal numerator, decimal denominator)
            => denominator == 0 ? null : decimal.Round(numerator / denominator, 4, MidpointRounding.AwayFromZero);

        var ctr = impressions == 0 ? (decimal?)null : decimal.Round(clicks / (decimal)impressions, 6, MidpointRounding.AwayFromZero);
        return (Div(spend, clicks), Div(spend * 1000m, impressions), ctr, Div(spend, conversions), Div(value, spend));
    }

    private static string? ParseDate(string raw)
    {
        var value = raw.Trim().Trim('"');
        var pipe = value.LastIndexOf('|');
        if (pipe > 0)
            value = value[..pipe].Trim();
        var iso = IsoDate().Match(value);
        if (iso.Success)
            return iso.Groups[1].Value;
        var us = UsDate().Match(value);
        if (!us.Success)
            return null;
        var month = us.Groups[1].Value.PadLeft(2, '0');
        var day = us.Groups[2].Value.PadLeft(2, '0');
        return us.Groups[3].Value + "-" + month + "-" + day;
    }

    private static List<List<string>> ParseCsv(string text)
    {
        var rows = new List<List<string>>();
        var field = new StringBuilder();
        var row = new List<string>();
        var quoted = false;
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (quoted)
            {
                if (ch == '"')
                {
                    if (i + 1 < text.Length && text[i + 1] == '"')
                    {
                        field.Append('"');
                        i++;
                    }
                    else
                    {
                        quoted = false;
                    }
                }
                else
                {
                    field.Append(ch);
                }
            }
            else if (ch == '"')
            {
                quoted = true;
            }
            else if (ch == ',')
            {
                row.Add(field.ToString());
                field.Clear();
            }
            else if (ch is '\n' or '\r')
            {
                if (ch == '\r' && i + 1 < text.Length && text[i + 1] == '\n')
                    i++;
                row.Add(field.ToString());
                field.Clear();
                if (row.Any(cell => cell.Trim().Length > 0))
                    rows.Add(row);
                row = [];
            }
            else
            {
                field.Append(ch);
            }
        }

        if (field.Length > 0 || row.Count > 0)
        {
            row.Add(field.ToString());
            if (row.Any(cell => cell.Trim().Length > 0))
                rows.Add(row);
        }

        return rows;
    }

    private static (string Type, string Column, string[] Columns, string[] NilScopes) Shape(MicrosoftAdsReportKind kind)
        => kind switch
        {
            MicrosoftAdsReportKind.AdGroup => ("AdGroupPerformanceReportRequest", "AdGroupPerformanceReportColumn", AdGroupColumns, ["AdGroups"]),
            MicrosoftAdsReportKind.Ad => ("AdPerformanceReportRequest", "AdPerformanceReportColumn", AdColumns, ["AdGroups", "Ads"]),
            MicrosoftAdsReportKind.Goals => ("GoalsAndFunnelsReportRequest", "GoalsAndFunnelsReportColumn", GoalColumns, []),
            MicrosoftAdsReportKind.Summary => ("CampaignPerformanceReportRequest", "CampaignPerformanceReportColumn", SummaryColumns, []),
            _ => ("CampaignPerformanceReportRequest", "CampaignPerformanceReportColumn", CampaignColumns, []),
        };

    private static string Scope(string accountId, IReadOnlyList<string> nilScopes)
    {
        var xml = new StringBuilder();
        xml.Append("<Scope><AccountIds xmlns:a1=\"").Append(ArrayNamespace).Append("\"><a1:long>")
            .Append(EscapeXml(accountId))
            .Append("</a1:long></AccountIds>");
        foreach (var scope in nilScopes)
            xml.Append('<').Append(scope).Append(" i:nil=\"true\"/>");
        xml.Append("<Campaigns i:nil=\"true\"/></Scope>");
        return xml.ToString();
    }

    private static string DateXml(string ymd)
    {
        var date = DateOnly.ParseExact(RequireYmd(ymd), "yyyy-MM-dd", CultureInfo.InvariantCulture);
        return "<Day>" + date.Day.ToString(CultureInfo.InvariantCulture)
            + "</Day><Month>" + date.Month.ToString(CultureInfo.InvariantCulture)
            + "</Month><Year>" + date.Year.ToString(CultureInfo.InvariantCulture)
            + "</Year>";
    }

    private static string Element(string name, string value)
        => "<" + name + " xmlns=\"" + ReportingNamespace + "\">" + EscapeXml(value) + "</" + name + ">";

    private static string FaultMessage(string body, string? code)
    {
        var parts = new[] { ExtractXmlValue(body, "faultstring"), ExtractXmlValue(body, "Message"), code is null ? null : "(" + code + ")" };
        return string.Join(' ', parts.Where(part => !string.IsNullOrWhiteSpace(part)));
    }

    private static bool IsAuthCode(string? code)
        => code is "105" or "106" or "109" or "124";

    private static bool ContainsTokenFault(string message)
        => message.Contains("DeveloperToken", StringComparison.OrdinalIgnoreCase)
            || message.Contains("AuthenticationToken", StringComparison.OrdinalIgnoreCase)
            || message.Contains("invalid credentials", StringComparison.OrdinalIgnoreCase);

    private static bool Refreshable(int status, string? code, string message)
        => !message.Contains("DeveloperToken", StringComparison.OrdinalIgnoreCase)
            && (status == 401 || code == "109" || message.Contains("AuthenticationToken", StringComparison.OrdinalIgnoreCase));

    private static string NormalizeHeader(string header)
    {
        var value = header.Trim().TrimStart('\uFEFF').ToLowerInvariant();
        return Whitespace().Replace(value, "");
    }

    private static long Whole(decimal value)
        => (long)decimal.Round(value, 0, MidpointRounding.AwayFromZero);

    private static string Currency(string? raw)
    {
        var value = raw?.Trim().ToUpperInvariant() ?? "";
        return value.Length == 3 ? value : "BRL";
    }

    private static string? BlankToNull(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value;

    private static string RequireYmd(string ymd)
    {
        if (ymd is null || !Ymd().IsMatch(ymd))
            throw new ArgumentException("Data inválida: " + ymd);
        return ymd;
    }

    private static Regex XmlValue(string tag)
        => new(@"<(?:\w+:)?" + tag + @"(?:\s[^>]*)?>([\s\S]*?)</(?:\w+:)?" + tag + ">", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    [GeneratedRegex("^[0-9]+$", RegexOptions.CultureInvariant)]
    private static partial Regex NumericId();

    [GeneratedRegex(@"^(\d{4}-\d{2}-\d{2})", RegexOptions.CultureInvariant)]
    private static partial Regex IsoDate();

    [GeneratedRegex(@"^(\d{1,2})/(\d{1,2})/(\d{4})", RegexOptions.CultureInvariant)]
    private static partial Regex UsDate();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex Whitespace();

    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}$", RegexOptions.CultureInvariant)]
    private static partial Regex Ymd();

    private sealed record Delivery(
        string Level,
        string Date,
        int Hour,
        string CampaignId,
        string CampaignName,
        string AdGroupId,
        string AdGroupName,
        string AdId,
        string AdName,
        string Status,
        string Currency,
        long Impressions,
        long Clicks,
        decimal Spend,
        decimal Conversions,
        decimal Revenue);
}
