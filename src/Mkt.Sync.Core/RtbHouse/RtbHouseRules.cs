using System.Globalization;
using Mkt.Sync.Core.Integrity;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Mkt.Sync.Core.RtbHouse;

/// <summary>
/// Regras da Panel API v5. O dia só fecha quando o detalhe soma o summary,
/// na mesma convenção e no mesmo fuso. A lista de conversions não entra.
/// </summary>
public static class RtbHouseRules
{
    public const string Platform = "rtb_house";
    public const string ConversionSource = "rtb_house";
    public const string ConversionAction = "purchase";
    public const string ConversionCategory = "primary";
    public const string CountConvention = "ATTRIBUTED";
    public const string Metrics =
        "campaignCost-impsCount-clicksCount-conversionsCount-conversionsValue";

    public const string ApiBase = "https://api.panel.rtbhouse.com/v5";
    public const int DailyRangeDays = 7;
    public const int HourlyRangeDays = 1;
    public const int BlockConcurrency = 2;
    public const int MetricIdMax = 80;
    public const int InsertChunk = 500;
    public const int DailyHour = -1;
    public const int RateStrikes = 3;
    public const int TransientAttempts = 4;
    public const double Burst = 2;
    public const int MaxPerMinute = 20;

    public static readonly TimeSpan Safety = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan StatsTimeout = TimeSpan.FromSeconds(90);
    public static readonly TimeSpan EntityTimeout = TimeSpan.FromSeconds(45);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static int RangeDays(RtbHouseGranularity granularity)
        => granularity == RtbHouseGranularity.Hourly ? HourlyRangeDays : DailyRangeDays;

    public static string GroupBy(RtbHouseGranularity granularity)
        => granularity == RtbHouseGranularity.Hourly
            ? "hour-subcampaign-creative"
            : "day-subcampaign-creative";

    /// <summary>Ontem e hoje ficam partial. Dois dias atrás, ou mais, fica complete.</summary>
    public static string CompletionStatus(string ymd, DateTime nowUtc)
    {
        var now = nowUtc.Kind == DateTimeKind.Utc ? nowUtc : nowUtc.ToUniversalTime();
        var today = DateOnly.FromDateTime(now);
        var day = DateOnly.ParseExact(RequireYmd(ymd), "yyyy-MM-dd", CultureInfo.InvariantCulture);
        return today.DayNumber - day.DayNumber >= 2 ? "complete" : "partial";
    }

    public static IReadOnlyList<IReadOnlyList<string>> Blocks(IReadOnlyList<string> days, RtbHouseGranularity granularity)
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

    public static string RequireCurrency(IReadOnlyList<RtbHouseAdvertiserInfo> advertisers)
    {
        if (advertisers.Count == 0)
            throw new RtbHousePermanentException("Conta sem advertiser RTB House.");

        string? currency = null;
        foreach (var advertiser in advertisers)
        {
            var value = advertiser.Currency?.Trim().ToUpperInvariant() ?? "";
            if (value.Length != 3 || value.Any(letter => letter is < 'A' or > 'Z'))
                throw new RtbHousePermanentException("Moeda ausente ou inválida no advertiser " + advertiser.Hash + ".");
            if (currency is null)
                currency = value;
            else if (!string.Equals(currency, value, StringComparison.Ordinal))
                throw new RtbHousePermanentException("Advertisers com moedas diferentes (" + currency + " e " + value + ").");
        }

        return currency ?? throw new RtbHousePermanentException("Moeda ausente.");
    }

    public static string ScopedId(RtbHouseAdvertiserScope scope, string id)
    {
        var raw = id.Trim();
        if (raw.Length == 0)
            throw new RtbHouseIncompleteException("Id vazio no advertiser " + scope.Hash + ".");

        var scoped = scope.ScopeIds ? scope.Hash + ":" + raw : raw;
        if (scoped.Length > MetricIdMax)
            throw new RtbHouseIncompleteException(
                "O id do advertiser " + scope.Hash + " não cabe em " + MetricIdMax.ToString(CultureInfo.InvariantCulture) + " caracteres.");
        return scoped;
    }

    public static string NormalizeStatus(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return "unknown";
        var status = raw.Trim().ToUpperInvariant();
        if (status is "ACTIVE" or "READY")
            return "active";
        if (status is "PAUSED" or "NEW")
            return "paused";
        return raw.Trim().ToLowerInvariant();
    }

    public static string CreativeName(RtbHouseCreative creative)
        => First(creative.Business, creative.Family, creative.PackBusiness, creative.Hash);

    /// <summary>Tolerância do fechamento do dinheiro, em pontos percentuais.</summary>
    public const decimal MoneyTolerancePct = 1m;

    /// <summary>Piso absoluto da tolerância, para o dia de custo quase zero.</summary>
    public const decimal MoneyToleranceAbs = 0.05m;

    public static bool HasMoneyGap(decimal summary, decimal detail)
    {
        var diff = Math.Abs(summary - detail);
        var limit = Math.Max(Math.Abs(summary) * (MoneyTolerancePct / 100m), MoneyToleranceAbs);
        return diff > limit;
    }

    /// <summary>Janela do header <c>X-Resource-Usage</c>, em segundos, mais a folga. Sem header, 60s.</summary>
    public static TimeSpan RateWait(string? usageHeader)
        => TimeSpan.FromSeconds(WindowSeconds(usageHeader)) + Safety;

    public static TimeSpan TransientWait(int attempt)
        => TimeSpan.FromSeconds(Math.Pow(2, Math.Max(1, attempt)));

    public static int WindowSeconds(string? usageHeader)
    {
        if (string.IsNullOrWhiteSpace(usageHeader))
            return 60;

        var exhausted = 0;
        var any = 0;
        foreach (var part in usageHeader.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var eq = part.IndexOf('=');
            var dash = part.IndexOf('-');
            if (eq <= 0 || dash <= 0 || dash >= eq)
                continue;
            if (!int.TryParse(part.AsSpan(dash + 1, eq - dash - 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out var window) || window <= 0)
                continue;
            var ratio = part[(eq + 1)..];
            var slash = ratio.IndexOf('/');
            if (slash <= 0)
                continue;
            if (!decimal.TryParse(ratio[..slash], NumberStyles.Number, CultureInfo.InvariantCulture, out var used))
                continue;
            if (!decimal.TryParse(ratio[(slash + 1)..], NumberStyles.Number, CultureInfo.InvariantCulture, out var limit))
                continue;
            any = Math.Max(any, window);
            if (used >= limit)
                exhausted = Math.Max(exhausted, window);
        }

        if (exhausted > 0)
            return exhausted;
        return any > 0 ? any : 60;
    }

    public static RtbHouseFailure Classify(int status, string body)
    {
        if (status == 429)
            return new RtbHouseFailure(RtbHouseFailureKind.RateLimit, Message(body) ?? "limite de recurso");
        if (status is 401 or 403)
            return new RtbHouseFailure(RtbHouseFailureKind.Auth, Message(body) ?? "acesso recusado");
        if (status is >= 500 and <= 599)
            return new RtbHouseFailure(RtbHouseFailureKind.Transient, Message(body) ?? "erro transitório");

        var error = IsErrorBody(body, out var message);
        if (status is 400 or 422 || error)
        {
            var text = message ?? Message(body) ?? "parâmetro recusado";
            var kind = IsGroupByRefusal(text) ? RtbHouseFailureKind.GroupBy : RtbHouseFailureKind.Parameter;
            return new RtbHouseFailure(kind, text);
        }

        if (status is >= 200 and < 300)
            return new RtbHouseFailure(RtbHouseFailureKind.None, "");
        return new RtbHouseFailure(RtbHouseFailureKind.Permanent, Message(body) ?? "resposta recusada");
    }

    public static string AdvertiserUrl(string hash)
        => ApiBase + "/advertisers/" + Uri.EscapeDataString(hash.Trim()) + "?fields=hash,name,status,currency";

    public static string CampaignsUrl(string hash)
        => ApiBase + "/advertisers/" + Uri.EscapeDataString(hash.Trim()) + "/campaigns?excludeArchived=false";

    public static string CreativesUrl(string hash)
        => ApiBase + "/advertisers/" + Uri.EscapeDataString(hash.Trim()) + "/rtb-creatives?activeOnly=false";

    public static string SummaryUrl(string hash, string from, string to)
        => StatsUrl(hash, "summary-stats", "day", from, to, null);

    public static string DetailUrl(string hash, RtbHouseGranularity granularity, string from, string to, string? subcampaign)
        => StatsUrl(hash, "rtb-stats", GroupBy(granularity), from, to, subcampaign);

    public static RtbHouseAdvertiserInfo ReadAdvertiser(string body)
    {
        var data = RequireData(body);
        var item = data.ValueKind == JsonValueKind.Array
            ? data.EnumerateArray().FirstOrDefault()
            : data;
        if (item.ValueKind != JsonValueKind.Object)
            throw new RtbHouseIncompleteException("A RTB House não devolveu o advertiser.");
        var hash = Text(item, "hash");
        if (hash.Length == 0)
            throw new RtbHouseIncompleteException("Advertiser sem hash.");
        var name = Text(item, "name");
        var currency = Text(item, "currency");
        return new RtbHouseAdvertiserInfo(hash, name.Length == 0 ? null : name, currency.Length == 0 ? null : currency);
    }

    public static IReadOnlyList<RtbHouseCampaign> ReadCampaigns(string body)
    {
        var rows = new List<RtbHouseCampaign>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in RequireArray(body))
        {
            var hash = Text(item, "hash");
            if (hash.Length == 0 || !seen.Add(hash))
                throw new RtbHouseIncompleteException("Campanha sem hash ou repetida.");
            var ids = new List<string>();
            if (item.TryGetProperty("creativeIds", out var creatives) && creatives.ValueKind == JsonValueKind.Array)
            {
                foreach (var creative in creatives.EnumerateArray())
                {
                    var id = JsonText(creative);
                    if (id.Length > 0)
                        ids.Add(id);
                }
            }

            var name = Text(item, "name");
            var status = Text(item, "status");
            var type = Text(item, "campaignType");
            rows.Add(new RtbHouseCampaign(
                hash,
                name.Length == 0 ? hash : name,
                status.Length == 0 ? null : status,
                type.Length == 0 ? null : type,
                ids));
        }

        return rows;
    }

    public static IReadOnlyList<RtbHouseCreative> ReadCreatives(string body)
    {
        var rows = new List<RtbHouseCreative>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in RequireArray(body))
        {
            var hash = Text(item, "hash");
            if (hash.Length == 0 || !seen.Add(hash))
                throw new RtbHouseIncompleteException("Criativo sem hash ou repetido.");
            string? business = null;
            string? family = null;
            string? pack = null;
            if (item.TryGetProperty("names", out var names) && names.ValueKind == JsonValueKind.Object)
            {
                business = EmptyToNull(Text(names, "business"));
                family = EmptyToNull(Text(names, "family"));
                pack = EmptyToNull(Text(names, "packBusiness"));
            }

            var previews = new List<RtbHousePreview>();
            if (item.TryGetProperty("previews", out var list) && list.ValueKind == JsonValueKind.Array)
            {
                foreach (var preview in list.EnumerateArray())
                {
                    if (preview.ValueKind != JsonValueKind.Object)
                        continue;
                    var url = Text(preview, "previewUrl");
                    if (!IsHttp(url))
                        continue;
                    previews.Add(new RtbHousePreview(url, Whole(preview, "width"), Whole(preview, "height")));
                }
            }

            var status = Text(item, "status");
            rows.Add(new RtbHouseCreative(hash, status.Length == 0 ? null : status, business, family, pack, previews));
        }

        return rows;
    }

    public static IReadOnlyList<RtbHouseStatsRow> ReadStats(string body)
    {
        var rows = new List<RtbHouseStatsRow>();
        foreach (var item in RequireArray(body))
            rows.Add(ReadStatsRow(item));
        return rows;
    }

    public static IReadOnlyList<RtbHouseEntity> BuildEntities(
        RtbHouseAdvertiserScope scope,
        IReadOnlyList<RtbHouseCampaign> campaigns,
        IReadOnlyList<RtbHouseCreative> creatives)
    {
        var creativeByHash = new Dictionary<string, RtbHouseCreative>(StringComparer.Ordinal);
        foreach (var creative in creatives)
            creativeByHash[creative.Hash] = creative;

        var rows = new Dictionary<string, RtbHouseEntity>(StringComparer.Ordinal);
        var attached = new HashSet<string>(StringComparer.Ordinal);
        foreach (var campaign in campaigns)
        {
            var campaignId = ScopedId(scope, campaign.Hash);
            rows[campaignId] = new RtbHouseEntity(
                "campaign",
                campaignId,
                null,
                campaign.Name,
                NormalizeStatus(campaign.Status),
                campaign.CampaignType,
                CampaignJson(scope, campaign));

            foreach (var creativeHash in campaign.CreativeIds)
            {
                attached.Add(creativeHash);
                creativeByHash.TryGetValue(creativeHash, out var creative);
                var adId = ScopedId(scope, campaign.Hash + ":" + creativeHash);
                rows[adId] = new RtbHouseEntity(
                    "ad",
                    adId,
                    campaignId,
                    creative is null ? creativeHash : CreativeName(creative),
                    NormalizeStatus(creative?.Status),
                    null,
                    CreativeJson(scope, creative, creativeHash));
            }
        }

        foreach (var creative in creatives)
        {
            if (attached.Contains(creative.Hash))
                continue;
            var id = ScopedId(scope, creative.Hash);
            rows[id] = new RtbHouseEntity(
                "ad",
                id,
                null,
                CreativeName(creative),
                NormalizeStatus(creative.Status),
                null,
                CreativeJson(scope, creative, creative.Hash));
        }

        return rows.Values.ToArray();
    }

    /// <summary>
    /// Fecha cada dia do bloco. Linha ilegível derruba o bloco. Dia que não soma
    /// o summary fica em <see cref="RtbHouseCloseResult.OpenDays"/> e não gera métrica.
    /// </summary>
    public static RtbHouseCloseResult Close(
        RtbHouseGranularity granularity,
        IReadOnlyList<string> days,
        RtbHouseAdvertiserScope scope,
        string currency,
        IReadOnlyList<RtbHouseStatsRow> summary,
        IReadOnlyList<RtbHouseStatsRow> detail,
        IReadOnlyList<RtbHouseCampaign> campaigns,
        IReadOnlyList<RtbHouseCreative> creatives)
    {
        var money = currency.Trim().ToUpperInvariant();
        if (money.Length != 3)
            throw new RtbHouseIncompleteException("Moeda inválida.");

        var allowed = new HashSet<string>(days, StringComparer.Ordinal);
        var hourly = granularity == RtbHouseGranularity.Hourly;
        var summaryByDay = ReadSummary(summary, days, allowed);
        var parsed = ReadDetail(detail, days, allowed, hourly);

        foreach (var day in days)
        {
            var hasDetail = parsed.Any(row => row.Day == day);
            if (!hasDetail && summaryByDay.TryGetValue(day, out var announced) && announced.NonZero && days.Count > 1)
                throw new RtbHouseCoverageException("O detalhe não trouxe " + day + ".");
        }

        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var campaign in campaigns)
            names[campaign.Hash] = campaign.Name.Length == 0 ? campaign.Hash : campaign.Name;
        var creativeNames = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var creative in creatives)
            creativeNames[creative.Hash] = CreativeName(creative);

        var label = hourly ? "hourly" : "daily";
        var metrics = new List<RtbHouseMetric>();
        var conversions = new List<RtbHouseConversion>();
        var closed = new HashSet<string>(StringComparer.Ordinal);
        var open = new Dictionary<string, string>(StringComparer.Ordinal);
        // O controle que a conferência abaixo usa, guardado para a evidência.
        var control = new Dictionary<string, DayControl>(StringComparer.Ordinal);

        foreach (var day in days)
        {
            var rows = parsed.Where(row => row.Day == day).ToArray();
            var actual = Totals.Sum(rows.Select(row => row.Totals));
            var expected = summaryByDay.TryGetValue(day, out var announced) ? announced : Totals.Zero;
            control[day] = new DayControl
            {
                Source = "stats:summary",
                Currency = money,
                StoredSpend = actual.Cost,
                ControlSpend = expected.Cost,
                StoredImpressions = actual.Impressions,
                ControlImpressions = expected.Impressions,
                StoredClicks = actual.Clicks,
                ControlClicks = expected.Clicks,
                TolerancePct = MoneyTolerancePct,
                ToleranceAbs = MoneyToleranceAbs,
            };
            if (!CountsMatch(expected, actual) || HasMoneyGap(expected.Cost, actual.Cost) || HasMoneyGap(expected.Value, actual.Value))
            {
                open[day] = GapMessage(day, expected, actual);
                continue;
            }

            closed.Add(day);
            if (!actual.NonZero && rows.Length == 0)
                continue;

            var byCampaign = new Dictionary<string, CampaignBucket>(StringComparer.Ordinal);
            foreach (var row in rows)
            {
                var campaignId = ScopedId(scope, row.Subcampaign);
                var campaignName = names.TryGetValue(row.Subcampaign, out var known) ? known : row.Subcampaign;
                if (!byCampaign.TryGetValue(campaignId + "|" + row.Hour.ToString(CultureInfo.InvariantCulture), out var bucket))
                {
                    bucket = new CampaignBucket(campaignId, campaignName, row.Hour);
                    byCampaign[bucket.Key] = bucket;
                }

                bucket.Add(row.Totals);
                if (row.Creative.Length == 0)
                    continue;

                var adId = ScopedId(scope, row.Subcampaign + ":" + row.Creative);
                if (row.Totals.NonZero)
                {
                    metrics.Add(Metric(
                        label,
                        "ad",
                        day,
                        row.Hour,
                        campaignId,
                        campaignName,
                        adId,
                        creativeNames.TryGetValue(row.Creative, out var adName) ? adName : row.Creative,
                        row.Totals,
                        money));
                }
            }

            foreach (var bucket in byCampaign.Values)
            {
                if (!bucket.Totals.NonZero)
                    continue;
                metrics.Add(Metric(label, "campaign", day, bucket.Hour, bucket.CampaignId, bucket.CampaignName, "", null, bucket.Totals, money));
                if (bucket.Totals.Conversions != 0 || bucket.Totals.Value != 0)
                {
                    conversions.Add(new RtbHouseConversion(
                        label,
                        day,
                        bucket.Hour,
                        bucket.CampaignId,
                        ConversionAction,
                        ConversionCategory,
                        bucket.Totals.Conversions,
                        bucket.Totals.Value,
                        Ratio(bucket.Totals.Cost, bucket.Totals.Conversions)));
                }
            }
        }

        return new RtbHouseCloseResult(metrics, conversions, closed, open, control);
    }

    public static RtbHouseSlice Merge(
        IReadOnlyList<string> days,
        IReadOnlyList<RtbHouseEntity> entities,
        IReadOnlyList<RtbHouseCloseResult> parts)
    {
        var closed = new HashSet<string>(days, StringComparer.Ordinal);
        var reasons = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var part in parts)
        {
            foreach (var day in days)
            {
                if (part.ClosedDays.Contains(day))
                    continue;
                closed.Remove(day);
                if (!reasons.ContainsKey(day))
                    reasons[day] = part.OpenDays.TryGetValue(day, out var why) ? why : "O dia não fechou.";
            }
        }

        var metrics = new List<RtbHouseMetric>();
        var conversions = new List<RtbHouseConversion>();
        // A conta tem um advertiser por parte; o controle do dia é a soma de todas.
        var control = new Dictionary<string, DayControl>(StringComparer.Ordinal);
        foreach (var part in parts)
        {
            metrics.AddRange(part.Metrics.Where(metric => closed.Contains(metric.Date)));
            conversions.AddRange(part.Conversions.Where(conversion => closed.Contains(conversion.Date)));
            foreach (var pair in part.Control)
            {
                control[pair.Key] = control.TryGetValue(pair.Key, out var prior)
                    ? prior with
                    {
                        StoredSpend = (prior.StoredSpend ?? 0m) + (pair.Value.StoredSpend ?? 0m),
                        ControlSpend = (prior.ControlSpend ?? 0m) + (pair.Value.ControlSpend ?? 0m),
                        StoredImpressions = (prior.StoredImpressions ?? 0) + (pair.Value.StoredImpressions ?? 0),
                        ControlImpressions = (prior.ControlImpressions ?? 0) + (pair.Value.ControlImpressions ?? 0),
                        StoredClicks = (prior.StoredClicks ?? 0) + (pair.Value.StoredClicks ?? 0),
                        ControlClicks = (prior.ControlClicks ?? 0) + (pair.Value.ControlClicks ?? 0),
                    }
                    : pair.Value;
            }
        }

        return new RtbHouseSlice(entities, metrics, conversions, closed, reasons, control);
    }

    private static string StatsUrl(string hash, string path, string groupBy, string from, string to, string? subcampaign)
    {
        var url = new StringBuilder(ApiBase);
        url.Append("/advertisers/");
        url.Append(Uri.EscapeDataString(hash.Trim()));
        url.Append('/');
        url.Append(path);
        url.Append("?dayFrom=");
        url.Append(Uri.EscapeDataString(RequireYmd(from)));
        url.Append("&dayTo=");
        url.Append(Uri.EscapeDataString(RequireYmd(to)));
        url.Append("&groupBy=");
        url.Append(Uri.EscapeDataString(groupBy));
        url.Append("&metrics=");
        url.Append(Metrics);
        url.Append("&countConvention=");
        url.Append(CountConvention);
        url.Append("&utcOffsetHours=0");
        if (!string.IsNullOrWhiteSpace(subcampaign))
        {
            url.Append("&subcampaigns=");
            url.Append(Uri.EscapeDataString(subcampaign.Trim()));
        }

        return url.ToString();
    }

    private static Dictionary<string, Totals> ReadSummary(
        IReadOnlyList<RtbHouseStatsRow> rows,
        IReadOnlyList<string> days,
        IReadOnlySet<string> allowed)
    {
        var map = new Dictionary<string, Totals>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            var day = ResolveDay(row.Day, days);
            if (!allowed.Contains(day))
                throw new RtbHouseIncompleteException("Summary fora do período (" + day + ").");
            if (!map.TryAdd(day, Totals.From(row)))
                throw new RtbHouseIncompleteException("Summary repetiu o dia " + day + ".");
        }

        return map;
    }

    private static List<ParsedRow> ReadDetail(
        IReadOnlyList<RtbHouseStatsRow> rows,
        IReadOnlyList<string> days,
        IReadOnlySet<string> allowed,
        bool hourly)
    {
        var parsed = new List<ParsedRow>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            var day = ResolveDay(row.Day, days);
            if (!allowed.Contains(day))
                throw new RtbHouseIncompleteException("Linha fora do período (" + day + ").");

            var hour = DailyHour;
            if (hourly)
            {
                if (row.Hour is not int value || value is < 0 or > 23)
                {
                    if (Totals.From(row).NonZero)
                        throw new RtbHouseIncompleteException("Hora ilegível em " + day + ".");
                    continue;
                }

                hour = value;
            }

            var subcampaign = row.Subcampaign?.Trim() ?? "";
            if (subcampaign.Length == 0)
            {
                if (Totals.From(row).NonZero)
                    throw new RtbHouseIncompleteException("Linha sem subcampanha em " + day + ".");
                continue;
            }

            var creative = row.Creative?.Trim() ?? "";
            var key = subcampaign + "|" + creative + "|" + day + "|" + hour.ToString(CultureInfo.InvariantCulture);
            if (!seen.Add(key))
                throw new RtbHouseIncompleteException("Chave repetida em " + day + " (" + subcampaign + ").");
            parsed.Add(new ParsedRow(day, hour, subcampaign, creative, Totals.From(row)));
        }

        return parsed;
    }

    private static string ResolveDay(string? raw, IReadOnlyList<string> days)
    {
        if (TryDay(raw, out var day))
            return day;
        if (days.Count == 1)
            return days[0];
        throw new RtbHouseIncompleteException("Linha sem data num bloco de vários dias.");
    }

    private static bool TryDay(string? raw, out string day)
    {
        day = "";
        if (raw is null || raw.Length < 10)
            return false;
        day = raw[..10];
        return DateOnly.TryParseExact(day, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _);
    }

    private static bool CountsMatch(Totals expected, Totals actual)
        => expected.Impressions == actual.Impressions
            && expected.Clicks == actual.Clicks
            && expected.Conversions == actual.Conversions;

    private static string GapMessage(string day, Totals expected, Totals actual)
        => "O dia "
            + day
            + " não fecha: summary custo "
            + expected.Cost.ToString(CultureInfo.InvariantCulture)
            + " imps "
            + expected.Impressions.ToString(CultureInfo.InvariantCulture)
            + " cliques "
            + expected.Clicks.ToString(CultureInfo.InvariantCulture)
            + " conv "
            + expected.Conversions.ToString(CultureInfo.InvariantCulture)
            + " valor "
            + expected.Value.ToString(CultureInfo.InvariantCulture)
            + "; detalhe custo "
            + actual.Cost.ToString(CultureInfo.InvariantCulture)
            + " imps "
            + actual.Impressions.ToString(CultureInfo.InvariantCulture)
            + " cliques "
            + actual.Clicks.ToString(CultureInfo.InvariantCulture)
            + " conv "
            + actual.Conversions.ToString(CultureInfo.InvariantCulture)
            + " valor "
            + actual.Value.ToString(CultureInfo.InvariantCulture)
            + ".";

    private static RtbHouseMetric Metric(
        string granularity,
        string level,
        string day,
        int hour,
        string campaignId,
        string campaignName,
        string adId,
        string? adName,
        Totals totals,
        string currency)
        => new(
            granularity,
            level,
            day,
            hour,
            campaignId,
            campaignName,
            adId,
            adName,
            totals.Impressions,
            totals.Clicks,
            totals.Cost,
            totals.Conversions,
            totals.Value,
            Ratio(totals.Cost, totals.Clicks),
            Ratio(totals.Cost * 1000m, totals.Impressions),
            Ratio(totals.Clicks, totals.Impressions),
            Ratio(totals.Cost, totals.Conversions),
            Ratio(totals.Value, totals.Cost),
            currency);

    private static RtbHouseStatsRow ReadStatsRow(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object)
            throw new RtbHouseIncompleteException("Linha de stats ilegível.");
        return new RtbHouseStatsRow(
            EmptyToNull(FirstText(item, "day", "Day", "date", "DAY")),
            ReadHour(item),
            EmptyToNull(ReadRef(item, "subcampaign", "subcampaignHash", "campaign", "campaignHash")),
            EmptyToNull(ReadRef(item, "creative", "creativeHash", "creativeId")),
            Decimal(item, "campaignCost", "cost"),
            Count(item, "impsCount", "impressions"),
            Count(item, "clicksCount", "clicks"),
            Decimal(item, "conversionsCount", "conversions"),
            Decimal(item, "conversionsValue", "conversionValue"));
    }

    private static int? ReadHour(JsonElement item)
    {
        foreach (var key in new[] { "hour", "Hour", "HOUR" })
        {
            if (!item.TryGetProperty(key, out var value))
                continue;
            if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var hour) && hour is >= 0 and <= 23)
                return hour;
            var text = JsonText(value);
            if (text.Length == 0)
                return null;
            if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out hour) && hour is >= 0 and <= 23)
                return hour;
            var marker = text.IndexOf('T');
            if (marker >= 0 && marker + 2 < text.Length
                && int.TryParse(text.AsSpan(marker + 1, 2), NumberStyles.Integer, CultureInfo.InvariantCulture, out hour)
                && hour is >= 0 and <= 23)
                return hour;
            return null;
        }

        return null;
    }

    private static string ReadRef(JsonElement item, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (!item.TryGetProperty(key, out var value))
                continue;
            if (value.ValueKind == JsonValueKind.Object)
            {
                var hash = FirstText(value, "hash", "id", "name");
                if (hash.Length > 0)
                    return hash;
            }

            var text = JsonText(value);
            if (text.Length > 0)
                return text;
        }

        return "";
    }

    private static JsonElement RequireData(string body)
    {
        if (!TryRoot(body, out var root))
            throw new RtbHouseIncompleteException("Resposta da RTB House ilegível.");
        if (root.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.String
            && !string.Equals(status.GetString(), "ok", StringComparison.OrdinalIgnoreCase))
            throw new RtbHouseIncompleteException(Message(body) ?? "A RTB House recusou a consulta.");
        if (!root.TryGetProperty("data", out var data))
            throw new RtbHouseIncompleteException("Resposta sem data.");
        return data;
    }

    private static IEnumerable<JsonElement> RequireArray(string body)
    {
        var data = RequireData(body);
        if (data.ValueKind != JsonValueKind.Array)
            throw new RtbHouseIncompleteException("A RTB House não devolveu uma lista.");
        return data.EnumerateArray();
    }

    private static bool TryRoot(string body, out JsonElement root)
    {
        root = default;
        try
        {
            using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(body) ? "{}" : body);
            root = document.RootElement.Clone();
            return root.ValueKind == JsonValueKind.Object;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool IsErrorBody(string body, out string? message)
    {
        message = null;
        if (!TryRoot(body, out var root))
            return false;
        if (!root.TryGetProperty("status", out var status) || status.ValueKind != JsonValueKind.String)
            return false;
        if (string.Equals(status.GetString(), "ok", StringComparison.OrdinalIgnoreCase))
            return false;
        message = Message(body);
        return true;
    }

    private static bool IsGroupByRefusal(string message)
        => message.Contains("combination", StringComparison.OrdinalIgnoreCase)
            || message.Contains("groupBy", StringComparison.OrdinalIgnoreCase)
            || message.Contains("group by", StringComparison.OrdinalIgnoreCase)
            || message.Contains("dimension", StringComparison.OrdinalIgnoreCase);

    private static string? Message(string body)
    {
        if (!TryRoot(body, out var root))
            return null;
        var text = FirstText(root, "message", "error");
        return text.Length == 0 ? null : text;
    }

    private static string CampaignJson(RtbHouseAdvertiserScope scope, RtbHouseCampaign campaign)
        => JsonSerializer.Serialize(new CampaignData(campaign.CampaignType, campaign.CreativeIds, scope.Hash, scope.Name), JsonOptions);

    private static string CreativeJson(RtbHouseAdvertiserScope scope, RtbHouseCreative? creative, string hash)
    {
        var picked = creative is null ? null : PickPreview(creative.Previews);
        var names = creative is null ? null : new CreativeNames(creative.Business, creative.Family, creative.PackBusiness);
        if (names is { Business: null, Family: null, PackBusiness: null })
            names = null;
        var previews = creative?.Previews.Select(preview => new PreviewData(preview.Width, preview.Height, preview.Url)).ToArray()
            ?? [];
        return JsonSerializer.Serialize(
            new CreativeData(hash, names, previews, picked?.Url, scope.Hash, scope.Name),
            JsonOptions);
    }

    public static RtbHousePreview? PickPreview(IReadOnlyList<RtbHousePreview> previews)
    {
        RtbHousePreview? best = null;
        var bestScore = long.MinValue;
        foreach (var preview in previews)
        {
            if (!IsHttp(preview.Url))
                continue;
            var size = preview.Width is >= 200 and <= 480 ? 2 : preview.Width > 0 ? 1 : 0;
            var score = (size * 1_000_000L) + ((long)preview.Width * preview.Height);
            if (score > bestScore)
            {
                best = preview;
                bestScore = score;
            }
        }

        return best;
    }

    private static bool IsHttp(string url)
        => Uri.TryCreate(url, UriKind.Absolute, out var parsed)
            && (parsed.Scheme == Uri.UriSchemeHttp || parsed.Scheme == Uri.UriSchemeHttps);

    private static decimal? Ratio(decimal numerator, decimal denominator)
        => denominator == 0 ? null : numerator / denominator;

    private static string RequireYmd(string ymd)
    {
        if (!DateOnly.TryParseExact(ymd, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            throw new ArgumentException("Data inválida: " + ymd);
        return date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    }

    private static string First(params string?[] values)
    {
        foreach (var value in values)
        {
            var trimmed = value?.Trim();
            if (!string.IsNullOrEmpty(trimmed))
                return trimmed;
        }

        return "";
    }

    private static string? EmptyToNull(string value)
        => value.Length == 0 ? null : value;

    private static string Text(JsonElement item, string name)
        => item.TryGetProperty(name, out var value) ? JsonText(value) : "";

    private static string FirstText(JsonElement item, params string[] names)
    {
        foreach (var name in names)
        {
            var text = Text(item, name);
            if (text.Length > 0)
                return text;
        }

        return "";
    }

    private static string JsonText(JsonElement value)
        => value.ValueKind switch
        {
            JsonValueKind.String => value.GetString()?.Trim() ?? "",
            JsonValueKind.Number => value.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => "",
        };

    private static decimal Decimal(JsonElement item, params string[] names)
    {
        foreach (var name in names)
        {
            if (!item.TryGetProperty(name, out var value))
                continue;
            if (value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var number))
                return number;
            var text = JsonText(value);
            if (text.Length > 0 && decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out number))
                return number;
        }

        return 0m;
    }

    private static long Count(JsonElement item, params string[] names)
    {
        var number = Decimal(item, names);
        if (number != decimal.Truncate(number))
            throw new RtbHouseIncompleteException("Contagem fracionária em " + names[0] + ".");
        return (long)number;
    }

    private static int Whole(JsonElement item, string name)
    {
        var number = Decimal(item, name);
        if (number != decimal.Truncate(number) || number is < int.MinValue or > int.MaxValue)
            return 0;
        return (int)number;
    }

    private readonly record struct Totals(decimal Cost, long Impressions, long Clicks, decimal Conversions, decimal Value)
    {
        public static Totals Zero => new(0m, 0, 0, 0m, 0m);

        public bool NonZero => Cost != 0 || Impressions != 0 || Clicks != 0 || Conversions != 0 || Value != 0;

        public static Totals From(RtbHouseStatsRow row)
            => new(row.Cost, row.Impressions, row.Clicks, row.Conversions, row.ConversionValue);

        public static Totals Sum(IEnumerable<Totals> rows)
        {
            var cost = 0m;
            long impressions = 0;
            long clicks = 0;
            var conversions = 0m;
            var value = 0m;
            foreach (var row in rows)
            {
                cost += row.Cost;
                impressions += row.Impressions;
                clicks += row.Clicks;
                conversions += row.Conversions;
                value += row.Value;
            }

            return new Totals(cost, impressions, clicks, conversions, value);
        }
    }

    private sealed class ParsedRow(string day, int hour, string subcampaign, string creative, Totals totals)
    {
        public string Day { get; } = day;
        public int Hour { get; } = hour;
        public string Subcampaign { get; } = subcampaign;
        public string Creative { get; } = creative;
        public Totals Totals { get; } = totals;
    }

    private sealed class CampaignBucket(string campaignId, string campaignName, int hour)
    {
        public string CampaignId { get; } = campaignId;
        public string CampaignName { get; } = campaignName;
        public int Hour { get; } = hour;
        public string Key => CampaignId + "|" + Hour.ToString(CultureInfo.InvariantCulture);
        public Totals Totals { get; private set; } = Totals.Zero;

        public void Add(Totals row)
            => Totals = new Totals(
                Totals.Cost + row.Cost,
                Totals.Impressions + row.Impressions,
                Totals.Clicks + row.Clicks,
                Totals.Conversions + row.Conversions,
                Totals.Value + row.Value);
    }

    private sealed record CampaignData(
        [property: JsonPropertyName("campaignType")] string? CampaignType,
        [property: JsonPropertyName("creativeIds")] IReadOnlyList<string> CreativeIds,
        [property: JsonPropertyName("advertiserHash")] string AdvertiserHash,
        [property: JsonPropertyName("advertiserName")] string? AdvertiserName);

    private sealed record CreativeNames(
        [property: JsonPropertyName("business")] string? Business,
        [property: JsonPropertyName("family")] string? Family,
        [property: JsonPropertyName("packBusiness")] string? PackBusiness);

    private sealed record PreviewData(
        [property: JsonPropertyName("width")] int Width,
        [property: JsonPropertyName("height")] int Height,
        [property: JsonPropertyName("previewUrl")] string PreviewUrl);

    private sealed record CreativeData(
        [property: JsonPropertyName("hash")] string Hash,
        [property: JsonPropertyName("names")] CreativeNames? Names,
        [property: JsonPropertyName("previews")] IReadOnlyList<PreviewData> Previews,
        [property: JsonPropertyName("creativeUrl")] string? CreativeUrl,
        [property: JsonPropertyName("advertiserHash")] string AdvertiserHash,
        [property: JsonPropertyName("advertiserName")] string? AdvertiserName);
}

public sealed record RtbHouseCloseResult(
    IReadOnlyList<RtbHouseMetric> Metrics,
    IReadOnlyList<RtbHouseConversion> Conversions,
    IReadOnlySet<string> ClosedDays,
    IReadOnlyDictionary<string, string> OpenDays,
    IReadOnlyDictionary<string, DayControl> Control);
