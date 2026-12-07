using System.Globalization;
using System.Text.Json;

namespace Mkt.Sync.Core.AppleAds;

/// <summary>
/// Regras da Apple Ads Platform API v1. O dia só fecha quando o detalhe
/// soma o relatório sem granularidade. <c>viewInstalls</c> não entra.
/// O gasto fica na moeda da ad account.
/// </summary>
public static class AppleAdsRules
{
    public const string Platform = "apple_ads";
    public const string ApiBase = "https://api.ads.apple.com/v1";
    public const string TokenUrl = "https://appleid.apple.com/auth/oauth2/token";
    public const string TimeZone = "ORTZ";

    public const int DailyRangeDays = 7;
    public const int HourlyRangeDays = 1;
    public const int DailyLookbackDays = 90;
    public const int HourlyLookbackDays = 365;
    public const int HourlySpanDays = 7;
    public const int BlockConcurrency = 2;
    public const int PageConcurrency = 2;
    public const int PageSize = 1000;
    public const int MaxPages = 50;
    public const int MetricIdMax = 80;
    public const int InsertChunk = 500;
    public const int DailyHour = -1;
    public const int RateStrikes = 3;
    public const int TransientAttempts = 4;
    public const int RemainingFloor = 5;
    public const int MaxRateWaitSeconds = 120;
    public const double Burst = 2;
    public const int MaxPerMinute = 20;

    public static readonly TimeSpan Safety = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan ReportTimeout = TimeSpan.FromSeconds(90);
    public static readonly TimeSpan EntityTimeout = TimeSpan.FromSeconds(45);
    public static readonly TimeSpan TokenTimeout = TimeSpan.FromSeconds(20);

    public static int RangeDays(AppleAdsGranularity granularity)
        => granularity == AppleAdsGranularity.Hourly ? HourlyRangeDays : DailyRangeDays;

    public static string ReportPath(AppleAdsFamily family)
        => family == AppleAdsFamily.Brands
            ? "/reports/business-brands/campaigns/query"
            : "/reports/apps/campaigns/query";

    public static IReadOnlyList<AppleAdsFamily> FamiliesOf(string? raw)
    {
        switch (raw?.Trim().ToLowerInvariant())
        {
            case "apps":
                return [AppleAdsFamily.Apps];
            case "brands":
                return [AppleAdsFamily.Brands];
            case "both":
                return [AppleAdsFamily.Apps, AppleAdsFamily.Brands];
            default:
                throw new InvalidOperationException("Família de relatório da Apple Ads ausente ou inválida.");
        }
    }

    public static bool ZonesDiffer(string reportingTimezone, string storeTimezone)
        => !string.Equals(reportingTimezone.Trim(), storeTimezone.Trim(), StringComparison.OrdinalIgnoreCase);

    /// <summary>Ontem e hoje no fuso da ad account ficam partial. Dois dias atrás, ou mais, fica complete.</summary>
    public static string CompletionStatus(string ymd, DateTime nowUtc, string reportingTimezone)
    {
        var now = nowUtc.Kind == DateTimeKind.Utc ? nowUtc : nowUtc.ToUniversalTime();
        var zone = TimeZoneInfo.FindSystemTimeZoneById(reportingTimezone);
        var local = TimeZoneInfo.ConvertTimeFromUtc(now, zone);
        var today = DateOnly.FromDateTime(local);
        var day = ParseDay(ymd);
        return today.DayNumber - day.DayNumber >= 2 ? "complete" : "partial";
    }

    public static int DaysBefore(string ymd, DateTime nowUtc)
    {
        var now = nowUtc.Kind == DateTimeKind.Utc ? nowUtc : nowUtc.ToUniversalTime();
        var today = DateOnly.FromDateTime(now);
        return today.DayNumber - ParseDay(ymd).DayNumber;
    }

    public static void RequireWindow(IReadOnlyList<string> days, AppleAdsGranularity granularity, DateTime nowUtc)
    {
        var limit = granularity == AppleAdsGranularity.Hourly ? HourlyLookbackDays : DailyLookbackDays;
        var label = granularity == AppleAdsGranularity.Hourly ? "horário" : "diário";
        foreach (var day in days)
        {
            var age = DaysBefore(day, nowUtc);
            if (age < 0 || age > limit)
                throw new AppleAdsLookbackException("Apple Ads não entrega " + label + " para " + day + ".");
        }
    }

    /// <summary>No horário com fusos diferentes, a busca cobre a véspera e o dia seguinte em ORTZ.</summary>
    public static IReadOnlyList<string> SourceDays(string storeDay, bool zonesDiffer)
    {
        var day = ParseDay(storeDay).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        if (!zonesDiffer)
            return [day];
        var date = ParseDay(day);
        return [Shift(date, -1), day, Shift(date, 1)];
    }

    public static IReadOnlyList<IReadOnlyList<string>> Blocks(IReadOnlyList<string> days, AppleAdsGranularity granularity)
    {
        var size = RangeDays(granularity);
        var chunks = new List<IReadOnlyList<string>>();
        var current = new List<string>();
        DateOnly? previous = null;
        foreach (var day in days)
        {
            var date = ParseDay(day);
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

    public static bool HasMoneyGap(decimal control, decimal detail)
    {
        var diff = Math.Abs(control - detail);
        var limit = Math.Max(Math.Abs(control) * 0.01m, 0.05m);
        return diff > limit;
    }

    public static string NormalizeStatus(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return "unknown";
        var status = raw.Trim().ToUpperInvariant();
        if (status is "ENABLED" or "RUNNING" or "ACTIVE")
            return "active";
        if (status == "PAUSED")
            return "paused";
        return raw.Trim().ToLowerInvariant();
    }

    public static TimeSpan RateWait(int? retryAfterSeconds, int? resetSeconds)
    {
        var asked = retryAfterSeconds ?? resetSeconds ?? 60;
        if (asked > MaxRateWaitSeconds)
            throw new AppleAdsQuotaException("A Apple pediu espera de " + asked.ToString(CultureInfo.InvariantCulture) + "s.");
        return TimeSpan.FromSeconds(Math.Max(0, asked)) + Safety;
    }

    public static TimeSpan BudgetWait(int? remaining, int? resetSeconds)
    {
        if (remaining is not < RemainingFloor || resetSeconds is not int reset || reset <= 0)
            return TimeSpan.Zero;
        if (reset > MaxRateWaitSeconds)
            throw new AppleAdsQuotaException("A Apple pediu espera de " + reset.ToString(CultureInfo.InvariantCulture) + "s.");
        return TimeSpan.FromSeconds(reset);
    }

    public static TimeSpan TransientWait(int attempt)
        => TimeSpan.FromSeconds(Math.Pow(2, Math.Max(1, attempt)));

    public static AppleAdsFailure Classify(int status)
    {
        if (status == 429)
            return new AppleAdsFailure(AppleAdsFailureKind.RateLimit, "limite");
        if (status is 401 or 403)
            return new AppleAdsFailure(AppleAdsFailureKind.Auth, "acesso recusado");
        if (status == 400)
            return new AppleAdsFailure(AppleAdsFailureKind.Validation, "pedido recusado");
        if (status is >= 500 and <= 599)
            return new AppleAdsFailure(AppleAdsFailureKind.Transient, "erro transitório");
        if (status is >= 200 and < 300)
            return new AppleAdsFailure(AppleAdsFailureKind.None, "");
        return new AppleAdsFailure(AppleAdsFailureKind.Permanent, "resposta recusada");
    }

    public static AppleAdsPage ReadReportPage(string json)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            throw new AppleAdsIncompleteException("Relatório da Apple Ads ilegível.");
        }

        using (document)
        {
            var root = document.RootElement;
            var total = ReadTotalCount(root);
            var result = Prop(root, "result");
            if (result is null || result.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
                return new AppleAdsPage(total, 0, []);

            var rows = ResultRows(result.Value);
            var parsed = new List<AppleAdsReportRow>(rows.Count);
            foreach (var row in rows)
                if (ReadRow(row) is { } reportRow)
                    parsed.Add(reportRow);
            return new AppleAdsPage(total, rows.Count, parsed);
        }
    }

    public static IReadOnlyList<AppleAdsCampaign> ReadCampaignPage(string json)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            throw new AppleAdsIncompleteException("Lista de campanhas da Apple Ads ilegível.");
        }

        using (document)
        {
            var root = document.RootElement;
            var result = Prop(root, "result");
            if (result is null || result.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
                return [];
            return ResultRows(result.Value).Select(ReadCampaign).ToArray();
        }
    }

    public static bool Intersects(AppleAdsCampaign campaign, string from, string to)
    {
        var windowStart = ParseDay(from);
        var windowEnd = ParseDay(to);
        if (windowEnd < windowStart)
            (windowStart, windowEnd) = (windowEnd, windowStart);
        var start = TryDay(campaign.Start);
        var end = TryDay(campaign.End);
        if (start is null || end is null)
            return true;
        return start.Value <= windowEnd && end.Value >= windowStart;
    }

    public static IReadOnlyList<AppleAdsCampaign> MissingDeleted(
        IReadOnlyList<AppleAdsCampaign> campaigns,
        IReadOnlySet<string> seen,
        string from,
        string to)
        => campaigns
            .Where(campaign => campaign.Deleted && !seen.Contains(campaign.Id) && Intersects(campaign, from, to))
            .ToArray();

    /// <summary>
    /// Soma do detalhe contra o total da própria linha e contra o relatório sem granularidade.
    /// Linha só com instalação por toque permanece.
    /// </summary>
    public static IReadOnlyList<AppleAdsMetric> CloseFamily(
        AppleAdsGranularity granularity,
        IReadOnlyList<string> days,
        string currency,
        AppleAdsReport detail,
        AppleAdsReport control)
    {
        var accountCurrency = RequireCurrency(currency);
        var window = days.ToHashSet(StringComparer.Ordinal);
        if (window.Count != days.Count)
            throw new AppleAdsIncompleteException("O bloco repetiu um dia.");

        var detailRows = Index(detail.Rows, "detalhe");
        var controlRows = Index(control.Rows, "controle");
        if (detailRows.Count != controlRows.Count
            || detailRows.Keys.Any(id => !controlRows.ContainsKey(id))
            || controlRows.Keys.Any(id => !detailRows.ContainsKey(id)))
        {
            throw new AppleAdsIncompleteException("O detalhe e o controle não têm as mesmas campanhas.");
        }

        var label = granularity == AppleAdsGranularity.Hourly ? "hourly" : "daily";
        var hourSentinel = granularity == AppleAdsGranularity.Hourly ? 0 : DailyHour;
        var metrics = new List<AppleAdsMetric>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (id, row) in detailRows)
        {
            var controlRow = controlRows[id];
            var summed = Sum(row.Granular, accountCurrency, window, granularity, id, seen);
            RequireMatch("O total da campanha " + id, row.Total, summed, accountCurrency);
            RequireMatch("O controle da campanha " + id, controlRow.Total, summed, accountCurrency);
            foreach (var point in summed.Points)
            {
                if (!HasActivity(point))
                    continue;
                metrics.Add(ToMetric(label, point, hourSentinel, row.CampaignName, accountCurrency));
            }
        }

        return metrics;
    }

    public static AppleAdsSlice Merge(
        IReadOnlyList<string> days,
        IReadOnlyList<AppleAdsCampaign> campaigns,
        IReadOnlyList<IReadOnlyList<AppleAdsMetric>> families)
    {
        if (families.Count == 0)
            throw new AppleAdsIncompleteException("Conta sem família de relatório da Apple Ads.");

        var metrics = new List<AppleAdsMetric>();
        var owners = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var index = 0; index < families.Count; index++)
        {
            foreach (var metric in families[index])
            {
                if (owners.TryGetValue(metric.CampaignPlatformId, out var owner) && owner != index)
                    throw new AppleAdsIncompleteException("A campanha " + metric.CampaignPlatformId + " apareceu nas duas famílias.");
                owners[metric.CampaignPlatformId] = index;
                metrics.Add(metric);
            }
        }

        return new AppleAdsSlice(
            BuildEntities(campaigns, metrics),
            metrics,
            days.ToHashSet(StringComparer.Ordinal),
            new Dictionary<string, string>(StringComparer.Ordinal));
    }

    public static IReadOnlyList<AppleAdsEntity> BuildEntities(
        IReadOnlyList<AppleAdsCampaign> campaigns,
        IEnumerable<AppleAdsMetric> metrics)
    {
        var byId = new Dictionary<string, AppleAdsEntity>(StringComparer.Ordinal);
        foreach (var campaign in campaigns)
        {
            if (campaign.Id.Length == 0 || campaign.Id.Length > MetricIdMax)
                continue;
            byId[campaign.Id] = new AppleAdsEntity(
                "campaign",
                campaign.Id,
                campaign.Name.Length == 0 ? campaign.Id : campaign.Name,
                NormalizeStatus(campaign.Status));
        }

        foreach (var metric in metrics)
        {
            if (byId.ContainsKey(metric.CampaignPlatformId))
                continue;
            byId[metric.CampaignPlatformId] = new AppleAdsEntity(
                "campaign",
                metric.CampaignPlatformId,
                metric.CampaignName.Length == 0 ? metric.CampaignPlatformId : metric.CampaignName,
                "unknown");
        }

        return byId.Values.ToArray();
    }

    /// <summary>
    /// Leva a hora do fuso da ad account para o fuso da loja.
    /// Hora inválida ou ambígua derruba o dia. O diário não passa por aqui.
    /// </summary>
    public static IReadOnlyList<AppleAdsMetric> RebaseHourly(
        IReadOnlyList<AppleAdsMetric> metrics,
        string storeDay,
        string reportingTimezone,
        string storeTimezone)
    {
        var target = ParseDay(storeDay).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        if (!ZonesDiffer(reportingTimezone, storeTimezone))
        {
            foreach (var metric in metrics)
            {
                if (!string.Equals(metric.Date, target, StringComparison.Ordinal))
                    throw new AppleAdsIncompleteException("Hora fora do dia " + target + ".");
            }

            return metrics;
        }

        var from = TimeZoneInfo.FindSystemTimeZoneById(reportingTimezone);
        var to = TimeZoneInfo.FindSystemTimeZoneById(storeTimezone);
        var kept = new List<AppleAdsMetric>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var metric in metrics)
        {
            if (metric.Hour is < 0 or > 23)
                throw new AppleAdsIncompleteException("Hora ilegível na campanha " + metric.CampaignPlatformId + ".");
            var local = new DateTime(
                ParseDay(metric.Date).Year,
                ParseDay(metric.Date).Month,
                ParseDay(metric.Date).Day,
                metric.Hour,
                0,
                0,
                DateTimeKind.Unspecified);
            if (from.IsInvalidTime(local))
                throw new AppleAdsIncompleteException("Hora inválida no fuso " + reportingTimezone + ".");
            if (from.IsAmbiguousTime(local))
                throw new AppleAdsIncompleteException("Hora ambígua no fuso " + reportingTimezone + ".");
            var utc = TimeZoneInfo.ConvertTimeToUtc(local, from);
            var projected = TimeZoneInfo.ConvertTimeFromUtc(utc, to);
            var date = projected.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            if (!string.Equals(date, target, StringComparison.Ordinal))
                continue;
            var key = metric.CampaignPlatformId + "|" + date + "|" + projected.Hour.ToString(CultureInfo.InvariantCulture);
            if (!seen.Add(key))
                throw new AppleAdsIncompleteException("Hora repetida na campanha " + metric.CampaignPlatformId + ".");
            kept.Add(metric with { Date = date, Hour = projected.Hour });
        }

        return kept;
    }

    private sealed record Summed(long Impressions, long Taps, long TapInstalls, decimal Spend, IReadOnlyList<Point> Points);

    private sealed record Point(
        string CampaignId,
        string Date,
        int? Hour,
        long Impressions,
        long Taps,
        long TapInstalls,
        decimal Spend,
        string Currency);

    private static Dictionary<string, AppleAdsReportRow> Index(IReadOnlyList<AppleAdsReportRow> rows, string label)
    {
        var map = new Dictionary<string, AppleAdsReportRow>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            if (!map.TryAdd(row.CampaignId, row))
                throw new AppleAdsIncompleteException("Id repetido no " + label + ": " + row.CampaignId + ".");
        }

        return map;
    }

    private static Summed Sum(
        IReadOnlyList<AppleAdsGrain> grains,
        string currency,
        IReadOnlySet<string> window,
        AppleAdsGranularity granularity,
        string campaignId,
        HashSet<string> seen)
    {
        long impressions = 0;
        long taps = 0;
        long installs = 0;
        decimal spend = 0;
        var points = new List<Point>(grains.Count);
        foreach (var grain in grains)
        {
            if (!window.Contains(grain.Date))
                throw new AppleAdsIncompleteException("A campanha " + campaignId + " trouxe a data " + grain.Date + " fora do bloco.");
            int? hour = grain.Hour;
            if (granularity == AppleAdsGranularity.Hourly)
            {
                if (hour is not (>= 0 and <= 23))
                    throw new AppleAdsIncompleteException("Hora ilegível na campanha " + campaignId + ".");
            }
            else
            {
                hour = null;
            }

            var key = campaignId + "|" + grain.Date + "|" + (hour?.ToString(CultureInfo.InvariantCulture) ?? "-");
            if (!seen.Add(key))
                throw new AppleAdsIncompleteException("Linha repetida na campanha " + campaignId + ".");
            var money = NormalizeSpend(grain.SpendPresent, grain.Spend, grain.Currency, currency);
            impressions += grain.Impressions;
            taps += grain.Taps;
            installs += grain.TapInstalls;
            spend += money;
            points.Add(new Point(campaignId, grain.Date, hour, grain.Impressions, grain.Taps, grain.TapInstalls, money, currency));
        }

        return new Summed(impressions, taps, installs, spend, points);
    }

    private static void RequireMatch(string label, AppleAdsTotals totals, Summed summed, string currency)
    {
        var spend = NormalizeSpend(totals.SpendPresent, totals.Spend, totals.Currency, currency);
        if (totals.Impressions != summed.Impressions || totals.Taps != summed.Taps || totals.TapInstalls != summed.TapInstalls)
            throw new AppleAdsIncompleteException(label + " não fecha a contagem.");
        if (HasMoneyGap(spend, summed.Spend))
            throw new AppleAdsIncompleteException(label + " não fecha o gasto.");
    }

    private static decimal NormalizeSpend(bool present, decimal amount, string? currency, string accountCurrency)
    {
        if (!present)
            return 0;
        var code = string.IsNullOrWhiteSpace(currency) ? accountCurrency : currency.Trim().ToUpperInvariant();
        if (!string.Equals(code, accountCurrency, StringComparison.Ordinal))
            throw new AppleAdsIncompleteException("Moeda " + code + " diferente da conta " + accountCurrency + ".");
        return amount;
    }

    private static bool HasActivity(Point point)
        => point.Impressions > 0 || point.Taps > 0 || point.TapInstalls > 0 || point.Spend > 0;

    private static AppleAdsMetric ToMetric(string granularity, Point point, int dailyHour, string name, string currency)
    {
        var hour = point.Hour ?? dailyHour;
        var clicks = point.Taps;
        decimal? cpc = clicks > 0 ? decimal.Round(point.Spend / clicks, 4, MidpointRounding.AwayFromZero) : null;
        decimal? cpm = point.Impressions > 0
            ? decimal.Round(point.Spend / point.Impressions * 1000m, 4, MidpointRounding.AwayFromZero)
            : null;
        decimal? ctr = point.Impressions > 0 ? clicks / (decimal)point.Impressions : null;
        decimal? cpa = point.TapInstalls > 0
            ? decimal.Round(point.Spend / point.TapInstalls, 4, MidpointRounding.AwayFromZero)
            : null;
        return new AppleAdsMetric(
            granularity,
            "campaign",
            point.Date,
            hour,
            point.CampaignId,
            name.Length == 0 ? point.CampaignId : name,
            point.Impressions,
            clicks,
            point.Spend,
            point.TapInstalls,
            currency,
            cpc,
            cpm,
            ctr,
            cpa);
    }

    private static string RequireCurrency(string currency)
    {
        var code = currency.Trim().ToUpperInvariant();
        if (code.Length != 3 || code.Any(letter => letter is < 'A' or > 'Z'))
            throw new AppleAdsIncompleteException("Moeda da conta Apple Ads inválida.");
        return code;
    }

    private static AppleAdsReportRow? ReadRow(JsonElement row)
    {
        if (row.ValueKind != JsonValueKind.Object)
            throw new AppleAdsIncompleteException("Linha de relatório ilegível.");
        var metadata = Prop(row, "metadata");
        var other = IsTrue(Prop(row, "other")) || (metadata is not null && IsTrue(Prop(metadata.Value, "other")));
        var total = ReadTotals(Prop(row, "totalMetrics"));
        var granular = ReadGrains(Prop(row, "granularMetrics"));
        if (other)
        {
            if (HasNumbers(total) || granular.Any(HasNumbers))
                throw new AppleAdsIncompleteException("Linha other com número.");
            return null;
        }

        var id = RequireCampaignId(
            Text(metadata, "id") ?? Text(row, "id"),
            Text(metadata, "campaignId") ?? Text(row, "campaignId"));
        var name = Text(metadata, "name") ?? Text(metadata, "campaignName") ?? Text(row, "name") ?? id;
        var status = Text(metadata, "displayStatus") ?? Text(metadata, "status") ?? Text(row, "status");
        return new AppleAdsReportRow(id, name, status, total, granular);
    }

    private static AppleAdsCampaign ReadCampaign(JsonElement row)
    {
        if (row.ValueKind != JsonValueKind.Object)
            throw new AppleAdsIncompleteException("Campanha ilegível.");
        var metadata = Prop(row, "metadata");
        var id = RequireCampaignId(
            Text(metadata, "id") ?? Text(row, "id"),
            Text(metadata, "campaignId") ?? Text(row, "campaignId"));
        var name = Text(metadata, "name") ?? Text(metadata, "campaignName") ?? Text(row, "name") ?? id;
        var status = Text(metadata, "displayStatus") ?? Text(metadata, "status") ?? Text(row, "status");
        var deleted = IsTrue(Prop(row, "deleted")) || (metadata is not null && IsTrue(Prop(metadata.Value, "deleted")));
        var start = Text(metadata, "startTime") ?? Text(row, "startTime");
        var end = Text(metadata, "endTime") ?? Text(row, "endTime");
        return new AppleAdsCampaign(id, name, status, deleted, start, end);
    }

    private static string RequireCampaignId(string? id, string? campaignId)
    {
        var primary = id?.Trim() ?? "";
        var alternate = campaignId?.Trim() ?? "";
        if (primary.Length > 0 && alternate.Length > 0 && !string.Equals(primary, alternate, StringComparison.Ordinal))
            throw new AppleAdsIncompleteException("metadata.id e campaignId divergem.");
        var value = primary.Length > 0 ? primary : alternate;
        if (value.Length == 0)
            throw new AppleAdsIncompleteException("Campanha sem id.");
        if (value.Length > MetricIdMax || value.Any(letter => letter is < '0' or > '9'))
            throw new AppleAdsIncompleteException("Id de campanha inválido.");
        return value;
    }

    private static AppleAdsTotals ReadTotals(JsonElement? metrics)
    {
        if (metrics is null || metrics.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return new AppleAdsTotals(0, 0, 0, 0, null, false);
        if (metrics.Value.ValueKind != JsonValueKind.Object)
            throw new AppleAdsIncompleteException("totalMetrics ilegível.");
        return ReadTotals(metrics.Value);
    }

    private static AppleAdsTotals ReadTotals(JsonElement metrics)
    {
        var money = ReadMoney(Prop(metrics, "localSpend"));
        return new AppleAdsTotals(
            ReadCount(metrics, "impressions"),
            ReadCount(metrics, "taps"),
            ReadCount(metrics, "tapInstalls"),
            money.Amount,
            money.Currency,
            money.Present);
    }

    private static IReadOnlyList<AppleAdsGrain> ReadGrains(JsonElement? node)
    {
        if (node is null || node.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return [];
        if (node.Value.ValueKind != JsonValueKind.Array)
            throw new AppleAdsIncompleteException("granularMetrics ilegível.");
        var grains = new List<AppleAdsGrain>();
        foreach (var item in node.Value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
                throw new AppleAdsIncompleteException("Ponto do relatório ilegível.");
            var stamp = ReadStamp(item);
            var totals = ReadTotals(item);
            grains.Add(new AppleAdsGrain(
                stamp.Date,
                stamp.Hour,
                totals.Impressions,
                totals.Taps,
                totals.TapInstalls,
                totals.Spend,
                totals.Currency,
                totals.SpendPresent));
        }

        return grains;
    }

    private static (string Date, int? Hour) ReadStamp(JsonElement row)
    {
        var raw = Text(row, "date") ?? Text(row, "startTime") ?? "";
        var date = raw.Length >= 10 && DateOnly.TryParseExact(raw.AsSpan(0, 10), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)
            ? raw[..10]
            : "";
        if (date.Length == 0)
            throw new AppleAdsIncompleteException("Data ilegível no relatório.");
        var hourNode = Prop(row, "hour");
        if (TryCount(hourNode, out var hour) && hour is >= 0 and <= 23)
            return (date, (int)hour);
        if (hourNode is not null && hourNode.Value.ValueKind is not JsonValueKind.Null and not JsonValueKind.Undefined)
            throw new AppleAdsIncompleteException("Hora ilegível no relatório.");
        var match = System.Text.RegularExpressions.Regex.Match(raw, @"[T ](\d{2})");
        if (match.Success && int.TryParse(match.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed is >= 0 and <= 23)
            return (date, parsed);
        return (date, null);
    }

    private static bool HasNumbers(AppleAdsTotals totals)
        => totals.Impressions != 0 || totals.Taps != 0 || totals.TapInstalls != 0 || totals.Spend != 0;

    private static bool HasNumbers(AppleAdsGrain grain)
        => grain.Impressions != 0 || grain.Taps != 0 || grain.TapInstalls != 0 || grain.Spend != 0;

    private readonly record struct Money(bool Present, decimal Amount, string? Currency);

    private static Money ReadMoney(JsonElement? node)
    {
        if (node is null || node.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return new Money(false, 0, null);
        var value = node.Value;
        if (value.ValueKind == JsonValueKind.Object)
        {
            var amountNode = Prop(value, "amount");
            if (amountNode is null || amountNode.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
                return new Money(false, 0, Text(value, "currency"));
            return new Money(true, ReadDecimal(amountNode.Value), Text(value, "currency"));
        }

        if (value.ValueKind is JsonValueKind.Number or JsonValueKind.String)
            return new Money(true, ReadDecimal(value), null);
        throw new AppleAdsIncompleteException("localSpend ilegível.");
    }

    private static decimal ReadDecimal(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var number))
            return number;
        if (value.ValueKind == JsonValueKind.String
            && decimal.TryParse(value.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }

        throw new AppleAdsIncompleteException("Valor ilegível.");
    }

    private static long ReadCount(JsonElement metrics, string name)
    {
        var node = Prop(metrics, name);
        if (node is null || node.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return 0;
        if (!TryCount(node, out var count))
            throw new AppleAdsIncompleteException("Número não inteiro em " + name + ".");
        return count;
    }

    private static bool TryCount(JsonElement? node, out long count)
    {
        count = 0;
        if (node is null)
            return false;
        var value = node.Value;
        if (value.ValueKind == JsonValueKind.Number)
        {
            if (value.TryGetInt64(out count))
                return true;
            if (value.TryGetDecimal(out var number) && number == decimal.Truncate(number) && number >= long.MinValue && number <= long.MaxValue)
            {
                count = (long)number;
                return true;
            }

            return false;
        }

        if (value.ValueKind == JsonValueKind.String
            && long.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out count))
        {
            return true;
        }

        return false;
    }

    private static int? ReadTotalCount(JsonElement root)
    {
        var pagination = Prop(root, "pagination");
        if (pagination is null)
            return null;
        foreach (var name in new[] { "totalCount", "totalResults", "total" })
        {
            var node = Prop(pagination.Value, name);
            if (node is not null && TryCount(node, out var count) && count >= 0 && count <= int.MaxValue)
                return (int)count;
        }

        return null;
    }

    private static List<JsonElement> ResultRows(JsonElement result)
    {
        if (result.ValueKind == JsonValueKind.Array)
            return result.EnumerateArray().ToList();
        if (result.ValueKind != JsonValueKind.Object)
            return [];
        var rows = Prop(result, "rows") ?? Prop(result, "data") ?? Prop(result, "items");
        if (rows is null || rows.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return [];
        if (rows.Value.ValueKind != JsonValueKind.Array)
            throw new AppleAdsIncompleteException("Página de relatório ilegível.");
        return rows.Value.EnumerateArray().ToList();
    }

    private static JsonElement? Prop(JsonElement? element, string name)
        => element is null ? null : Prop(element.Value, name);

    private static JsonElement? Prop(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object)
            return null;
        foreach (var property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                return property.Value;
        }

        return null;
    }

    private static string? Text(JsonElement? element, string name)
    {
        var node = Prop(element, name);
        if (node is null)
            return null;
        if (node.Value.ValueKind == JsonValueKind.String)
        {
            var text = node.Value.GetString()?.Trim();
            return string.IsNullOrEmpty(text) ? null : text;
        }

        if (node.Value.ValueKind == JsonValueKind.Number)
            return node.Value.ToString();
        return null;
    }

    private static string? Text(JsonElement element, string name)
        => Text((JsonElement?)element, name);

    private static bool IsTrue(JsonElement? node)
        => node is not null && (
            (node.Value.ValueKind == JsonValueKind.True)
            || (node.Value.ValueKind == JsonValueKind.String && string.Equals(node.Value.GetString(), "true", StringComparison.OrdinalIgnoreCase)));

    private static DateOnly ParseDay(string ymd)
        => DateOnly.ParseExact(RequireYmd(ymd), "yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static DateOnly? TryDay(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        var text = raw.Trim();
        if (text.Length >= 10)
            text = text[..10];
        return DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
            ? day
            : null;
    }

    private static string Shift(DateOnly day, int days)
        => day.AddDays(days).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static string RequireYmd(string ymd)
    {
        if (ymd is null || !DateOnly.TryParseExact(ymd.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
            throw new ArgumentException("Data inválida: " + ymd);
        return ymd.Trim();
    }
}
