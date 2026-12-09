using System.Globalization;
using Mkt.Sync.Core.Integrity;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Mkt.Sync.Core.Meta;

/// <summary>
/// Regras puras da Graph API de anúncios. Espelha o que o adapter do Next grava,
/// sem aceitar página pela metade, campo de vídeo omitido ou gasto que não fecha.
/// </summary>
public static class MetaRules
{
    public const string Platform = "meta";
    public const string Currency = "BRL";
    public const string GraphVersion = "v25.0";
    public const string GraphBase = "https://graph.facebook.com/" + GraphVersion;
    public const string ConversionSource = "meta_pixel";

    public const int DailyRangeDays = 7;
    public const int HourlyRangeDays = 1;
    public const int BlockConcurrency = 2;
    public const int EntityBatch = 50;
    public const int EntityConcurrency = 4;
    public const int CreativeBatch = 40;
    public const int PageLimit = 100;
    public const int MaxPages = 500;
    public const int InsertChunk = 500;
    public const int DailyHour = -1;
    public const int Burst = 4;
    public const int MaxPerMinute = 40;
    public const int HeavyInFlight = 2;
    public const double RefillPerSecond = 2;
    public const double CutPct = 60;
    public const double StopPct = 80;

    public static readonly TimeSpan Safety = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan MinRateWait = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan MaxRateWait = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan AsyncPoll = TimeSpan.FromSeconds(2);
    public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(90);

    public const string DailyFields =
        "ad_id,ad_name,adset_id,adset_name,campaign_id,campaign_name,impressions,reach,frequency,clicks,inline_link_clicks,spend,actions,action_values,video_p25_watched_actions,video_p50_watched_actions,video_p75_watched_actions,video_p100_watched_actions";

    public const string HourlyFields =
        "campaign_id,campaign_name,impressions,reach,frequency,clicks,inline_link_clicks,spend";

    public const string HourlyActionFields = "campaign_id,actions,action_values";
    public const string ThruPlayFields = "ad_id,video_thruplay_watched_actions";
    public const string CampaignIdFields = "campaign_id";
    public const string AdSetIdFields = "adset_id";
    public const string CampaignEntityFields =
        "name,status,objective,smart_promotion_type,promoted_object{product_catalog_id}";

    public const string AdEntityFields = "name,status,adset_id";

    private static readonly string[] PurchaseActions =
    [
        "omni_purchase",
        "purchase",
        "offsite_conversion.fb_pixel_purchase",
        "offsite_conversion.fb_pixel_lead",
        "lead",
        "contact",
    ];

    private static readonly string[] PurchaseValues =
    [
        "omni_purchase",
        "purchase",
        "offsite_conversion.fb_pixel_purchase",
    ];

    private static readonly (string Fields, bool HasAttribution)[] AdSetAttempts =
    [
        ("name,status,campaign_id,promoted_object,attribution_spec", true),
        ("name,status,campaign_id,attribution_spec", true),
        ("name,status,campaign_id,promoted_object", false),
        ("name,status,campaign_id", false),
    ];

    private const string CreativeBody =
        "title,body,name,thumbnail_url,link_url,object_story_spec,asset_feed_spec,effective_object_story_id,instagram_permalink_url";

    private static readonly string[] CreativeAttempts =
    [
        "preview_shareable_link,creative{" + CreativeBody + "}",
        "creative{" + CreativeBody + "}",
        "creative{title,body,name,thumbnail_url,object_story_spec,effective_object_story_id,instagram_permalink_url}",
        "creative{title,body,name,thumbnail_url,object_story_spec}",
        "creative{title,body,name,thumbnail_url}",
        "creative{title,body,name}",
    ];

    public static int RangeDays(MetaGranularity granularity)
        => granularity == MetaGranularity.Hourly ? HourlyRangeDays : DailyRangeDays;

    /// <summary>Ontem e hoje ficam partial. Dois dias atrás, ou mais, fica complete.</summary>
    public static string CompletionStatus(string ymd, DateTime nowUtc)
    {
        var now = nowUtc.Kind == DateTimeKind.Utc ? nowUtc : nowUtc.ToUniversalTime();
        var today = DateOnly.FromDateTime(now);
        var day = DateOnly.ParseExact(RequireYmd(ymd), "yyyy-MM-dd", CultureInfo.InvariantCulture);
        return today.DayNumber - day.DayNumber >= 2 ? "complete" : "partial";
    }

    public static IReadOnlyList<IReadOnlyList<string>> Blocks(IReadOnlyList<string> days, MetaGranularity granularity)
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

    public static string ActId(string raw)
    {
        var value = raw.Trim();
        if (value.Length == 0)
            throw new ArgumentException("Conta de anúncio Meta vazia.");
        return value.StartsWith("act_", StringComparison.OrdinalIgnoreCase) ? "act_" + value[4..] : "act_" + value;
    }

    public static string NumericId(string raw)
    {
        var value = raw.Trim();
        return value.StartsWith("act_", StringComparison.OrdinalIgnoreCase) ? value[4..] : value;
    }

    public static TimeSpan RateWait(TimeSpan? announced, TimeSpan? retryAfter, int attempt)
    {
        var told = TimeSpan.Zero;
        if (announced is { } announcedWait && announcedWait > told)
            told = announcedWait;
        if (retryAfter is { } retry && retry > told)
            told = retry;
        if (told > TimeSpan.Zero)
            return (told > MinRateWait ? told : MinRateWait) + Safety;

        var shift = Math.Min(10, Math.Max(0, attempt - 1));
        var seconds = Math.Min(MaxRateWait.TotalSeconds, MinRateWait.TotalSeconds * Math.Pow(2, shift));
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

    public static MetaInsightsQuery DeliveryQuery(
        string objectId,
        MetaGranularity granularity,
        string since,
        string until,
        bool activityFilter)
        => new(
            ActId(objectId),
            granularity == MetaGranularity.Hourly ? HourlyFields : DailyFields,
            granularity == MetaGranularity.Hourly ? "campaign" : "ad",
            RequireYmd(since),
            RequireYmd(until),
            PageLimit,
            granularity == MetaGranularity.Hourly,
            activityFilter,
            "insights-" + (granularity == MetaGranularity.Hourly ? "hourly" : "ad"));

    public static MetaInsightsQuery AccountSpendQuery(string actId, string since, string until)
        => new(ActId(actId), "spend", "account", RequireYmd(since), RequireYmd(until), PageLimit, false, false, "account-spend");

    public static MetaInsightsQuery HourlyActionsQuery(string actId, string since, string until)
        => new(ActId(actId), HourlyActionFields, "campaign", RequireYmd(since), RequireYmd(until), PageLimit, true, false, "insights-hourly-actions");

    public static MetaInsightsQuery ThruPlayQuery(string objectId, string since, string until)
        => new(objectId, ThruPlayFields, "ad", RequireYmd(since), RequireYmd(until), PageLimit, false, true, "insights-thruplay");

    public static MetaInsightsQuery CampaignIdQuery(string actId, string since, string until)
        => new(ActId(actId), CampaignIdFields, "campaign", RequireYmd(since), RequireYmd(until), 200, false, true, "insights-campaign-ids");

    public static MetaInsightsQuery AdSetIdQuery(string campaignId, string since, string until)
        => new(campaignId, AdSetIdFields, "adset", RequireYmd(since), RequireYmd(until), 200, false, true, "insights-adset-ids");

    public static MetaInsightsQuery ForObject(MetaInsightsQuery query, string objectId, string label)
        => query with { ObjectId = objectId, Label = label };

    public static string InsightsUrl(MetaInsightsQuery query)
    {
        var timeRange = "{\"since\":\"" + query.Since + "\",\"until\":\"" + query.Until + "\"}";
        var url = GraphBase
            + "/"
            + Uri.EscapeDataString(query.ObjectId)
            + "/insights?fields="
            + Uri.EscapeDataString(query.Fields)
            + "&level="
            + Uri.EscapeDataString(query.Level)
            + "&time_range="
            + Uri.EscapeDataString(timeRange)
            + "&time_increment=1&limit="
            + query.Limit.ToString(CultureInfo.InvariantCulture);
        if (query.ActivityFilter)
        {
            url += "&filtering=" + Uri.EscapeDataString(
                "[{\"field\":\"impressions\",\"operator\":\"GREATER_THAN\",\"value\":\"0\"}]");
        }

        if (query.Hourly)
            url += "&breakdowns=hourly_stats_aggregated_by_advertiser_time_zone";
        return url;
    }

    public static string BatchUrl(IReadOnlyList<string> ids, string fields)
    {
        if (ids.Count == 0)
            throw new ArgumentException("Lote de entidades vazio.");
        return GraphBase
            + "/?ids="
            + string.Join(",", ids.Select(Uri.EscapeDataString))
            + "&fields="
            + Uri.EscapeDataString(fields);
    }

    public static string ReportStatusUrl(string reportId)
        => GraphBase + "/" + Uri.EscapeDataString(reportId) + "?fields=" + Uri.EscapeDataString("async_status,async_percent_completion");

    public static string ReportResultUrl(string reportId)
        => GraphBase + "/" + Uri.EscapeDataString(reportId) + "/insights?limit=500";

    public static IReadOnlyList<IReadOnlyList<string>> Batches(IEnumerable<string> ids, int size)
    {
        var distinct = ids
            .Select(id => id.Trim())
            .Where(id => id.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var batches = new List<IReadOnlyList<string>>();
        for (var offset = 0; offset < distinct.Length; offset += size)
        {
            var count = Math.Min(size, distinct.Length - offset);
            var chunk = new string[count];
            Array.Copy(distinct, offset, chunk, 0, count);
            batches.Add(chunk);
        }

        return batches;
    }

    public static IReadOnlyList<(string Fields, bool HasAttribution)> AdSetFieldAttempts()
        => AdSetAttempts;

    public static IReadOnlyList<string> CreativeFieldAttempts()
        => CreativeAttempts;

    public static string AsyncBody(MetaInsightsQuery query)
    {
        var payload = new JsonObject
        {
            ["fields"] = query.Fields,
            ["level"] = query.Level,
            ["time_increment"] = "1",
            ["time_range"] = new JsonObject
            {
                ["since"] = query.Since,
                ["until"] = query.Until,
            },
        };
        if (query.ActivityFilter)
        {
            payload["filtering"] = new JsonArray
            {
                new JsonObject
                {
                    ["field"] = "impressions",
                    ["operator"] = "GREATER_THAN",
                    ["value"] = "0",
                },
            };
        }

        if (query.Hourly)
            payload["breakdowns"] = "hourly_stats_aggregated_by_advertiser_time_zone";
        return payload.ToJsonString();
    }

    public static MetaUsage ReadUsage(string? header)
    {
        if (string.IsNullOrWhiteSpace(header))
            return MetaUsage.Empty;

        try
        {
            using var document = JsonDocument.Parse(header);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return MetaUsage.Empty;

            var worst = 0d;
            var regainMinutes = 0;
            foreach (var business in document.RootElement.EnumerateObject())
            {
                if (business.Value.ValueKind != JsonValueKind.Array)
                    continue;
                foreach (var entry in business.Value.EnumerateArray())
                {
                    worst = Math.Max(worst, Number(entry, "call_count"));
                    worst = Math.Max(worst, Number(entry, "total_cputime"));
                    worst = Math.Max(worst, Number(entry, "total_time"));
                    regainMinutes = Math.Max(regainMinutes, (int)Number(entry, "estimated_time_to_regain_access"));
                }
            }

            var regain = regainMinutes > 0 ? TimeSpan.FromMinutes(regainMinutes) : TimeSpan.Zero;
            return new MetaUsage(worst, regain);
        }
        catch (JsonException)
        {
            return MetaUsage.Empty;
        }
    }

    public static TimeSpan? RetryAfter(string? header)
    {
        if (string.IsNullOrWhiteSpace(header))
            return null;
        if (int.TryParse(header.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds) && seconds > 0)
            return TimeSpan.FromSeconds(seconds);
        return null;
    }

    public static MetaFailureInfo Classify(int status, string body)
    {
        int? code = null;
        var transient = false;
        var message = "";
        if (TryError(body, out var error))
        {
            if (error.TryGetProperty("code", out var codeElement) && codeElement.TryGetInt32(out var parsed))
                code = parsed;
            if (error.TryGetProperty("is_transient", out var transientElement) && transientElement.ValueKind == JsonValueKind.True)
                transient = true;
            if (error.TryGetProperty("message", out var messageElement) && messageElement.ValueKind == JsonValueKind.String)
                message = messageElement.GetString() ?? "";
        }

        if (message.Contains("reduce the amount of data", StringComparison.OrdinalIgnoreCase))
            return new MetaFailureInfo(MetaFailureKind.Volume, code, message);

        if (code == 190 || status == 401)
            return new MetaFailureInfo(MetaFailureKind.Auth, code, message);

        if (message.Contains("nonexisting field", StringComparison.OrdinalIgnoreCase))
            return new MetaFailureInfo(MetaFailureKind.Field, code, message);

        if (code is 10 or 200 or 294)
            return new MetaFailureInfo(MetaFailureKind.Permission, code, message);

        if (code is 4 or 17 or 32 or 613 or 80000 or 80003 or 80004 or 80014
            || transient
            || status is 429 or 403
            || status >= 500)
            return new MetaFailureInfo(MetaFailureKind.RateLimit, code, message);

        if (status >= 400 || code is not null)
            return new MetaFailureInfo(MetaFailureKind.Permanent, code, message);

        return new MetaFailureInfo(MetaFailureKind.None, null, "");
    }

    public static string? NextUrl(JsonElement page)
    {
        if (!page.TryGetProperty("paging", out var paging) || paging.ValueKind != JsonValueKind.Object)
            return null;
        if (!paging.TryGetProperty("next", out var next) || next.ValueKind != JsonValueKind.String)
            return null;
        var url = next.GetString();
        return string.IsNullOrWhiteSpace(url) ? null : StripAccessToken(url);
    }

    public static string StripAccessToken(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return url;

        var pairs = uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries);
        var kept = pairs.Where(pair => !pair.StartsWith("access_token=", StringComparison.OrdinalIgnoreCase)).ToArray();
        var builder = new UriBuilder(uri) { Query = string.Join("&", kept) };
        return builder.Uri.ToString();
    }

    public static string AsyncStatus(JsonElement body)
    {
        if (body.TryGetProperty("async_status", out var status) && status.ValueKind == JsonValueKind.String)
            return status.GetString() ?? "";
        return "";
    }

    public static string? ReportId(JsonElement body)
    {
        foreach (var name in new[] { "report_run_id", "id" })
        {
            if (body.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String)
            {
                var id = value.GetString();
                if (!string.IsNullOrWhiteSpace(id))
                    return id;
            }
        }

        return null;
    }

    public static bool IsComplete(string asyncStatus)
        => asyncStatus.Equals("Job Completed", StringComparison.OrdinalIgnoreCase);

    public static bool IsFailed(string asyncStatus)
        => asyncStatus.Equals("Job Failed", StringComparison.OrdinalIgnoreCase)
            || asyncStatus.Equals("Job Skipped", StringComparison.OrdinalIgnoreCase);

    public static IReadOnlyDictionary<string, decimal> ReadAccountSpend(IReadOnlyList<JsonElement> rows)
    {
        var spend = new Dictionary<string, decimal>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            var day = Text(row, "date_start");
            if (day.Length == 0)
                continue;
            spend[day] = spend.GetValueOrDefault(day) + Decimal(row, "spend");
        }

        return spend;
    }

    public static IReadOnlyList<string> SpendGapDays(
        MetaGranularity granularity,
        IReadOnlyList<string> days,
        IReadOnlyList<JsonElement> insights,
        IReadOnlyDictionary<string, decimal> accountSpend)
    {
        var bad = new List<string>();
        foreach (var day in days)
        {
            var metric = insights
                .Where(row => Text(row, "date_start") == day)
                .Sum(row => Decimal(row, "spend"));
            var account = accountSpend.GetValueOrDefault(day);
            if (HasSpendGap(account, metric))
                bad.Add(day);
        }

        return bad;
    }

    public static string SpendGapMessage(
        string day,
        decimal accountSpend,
        decimal metricSpend)
        => "Gasto de "
            + day
            + " não fecha: conta "
            + accountSpend.ToString("0.00", CultureInfo.InvariantCulture)
            + ", anúncios "
            + metricSpend.ToString("0.00", CultureInfo.InvariantCulture)
            + ".";

    public static bool NeedsThruPlay(IReadOnlyList<JsonElement> insights)
    {
        foreach (var row in insights)
        {
            if (ActionCount(row, "video_view") > 0)
                return true;
            if (VideoCount(row, "video_p25_watched_actions") > 0
                || VideoCount(row, "video_p50_watched_actions") > 0
                || VideoCount(row, "video_p75_watched_actions") > 0
                || VideoCount(row, "video_p100_watched_actions") > 0)
                return true;
        }

        return false;
    }

    public static IReadOnlyList<JsonElement> MergeHourlyActions(
        IReadOnlyList<JsonElement> delivery,
        IReadOnlyList<JsonElement> actions)
    {
        var byKey = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var row in actions)
            byKey[HourlyKey(row)] = row;

        var merged = new List<JsonElement>(delivery.Count);
        foreach (var row in delivery)
        {
            if (!byKey.TryGetValue(HourlyKey(row), out var extra))
            {
                merged.Add(row.Clone());
                continue;
            }

            var copy = JsonNode.Parse(row.GetRawText()) as JsonObject ?? new JsonObject();
            if (extra.TryGetProperty("actions", out var actionList))
                copy["actions"] = JsonNode.Parse(actionList.GetRawText());
            if (extra.TryGetProperty("action_values", out var values))
                copy["action_values"] = JsonNode.Parse(values.GetRawText());
            using var document = JsonDocument.Parse(copy.ToJsonString());
            merged.Add(document.RootElement.Clone());
        }

        return merged;
    }

    public static IReadOnlyDictionary<string, long> ReadThruPlay(IReadOnlyList<JsonElement> rows)
    {
        var map = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            var adId = Text(row, "ad_id");
            var day = Text(row, "date_start");
            if (adId.Length == 0 || day.Length == 0)
                continue;
            map[adId + "|" + day] = VideoCount(row, "video_thruplay_watched_actions");
        }

        return map;
    }

    public static MetaReferencedIds ReferencedIds(IReadOnlyList<JsonElement> insights, bool hourly)
    {
        var campaigns = new HashSet<string>(StringComparer.Ordinal);
        var adSets = new HashSet<string>(StringComparer.Ordinal);
        var ads = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in insights)
        {
            Add(campaigns, Text(row, "campaign_id"));
            if (hourly)
                continue;
            Add(adSets, Text(row, "adset_id"));
            Add(ads, Text(row, "ad_id"));
        }

        return new MetaReferencedIds(campaigns, adSets, ads);
    }

    public static void ReadBatch(
        JsonElement body,
        IDictionary<string, JsonElement> found,
        ISet<string> permanent,
        ISet<string> retry)
    {
        if (body.ValueKind != JsonValueKind.Object)
            throw new MetaIncompleteException("Lote de entidades sem objeto.");

        foreach (var property in body.EnumerateObject())
        {
            if (property.NameEquals("paging") || property.NameEquals("error"))
                continue;
            var value = property.Value;
            if (value.ValueKind == JsonValueKind.Object && value.TryGetProperty("error", out var error))
            {
                var info = Classify(400, error.GetRawText().StartsWith('{') ? "{\"error\":" + error.GetRawText() + "}" : "");
                if (info.Kind == MetaFailureKind.RateLimit)
                    retry.Add(property.Name);
                else
                    permanent.Add(property.Name);
                continue;
            }

            found[property.Name] = value.Clone();
        }
    }

    public static IReadOnlyList<string> DistinctIds(IReadOnlyList<JsonElement> rows, string field)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in rows)
            Add(ids, Text(row, field));
        return ids.ToArray();
    }

    public static MetaSlice Assemble(
        MetaGranularity granularity,
        IReadOnlyList<string> days,
        IReadOnlyList<MetaAccountDraft> accounts)
    {
        if (days.Count == 0)
            return MetaSlice.Empty;

        var allowed = new HashSet<string>(days.Select(RequireYmd), StringComparer.Ordinal);
        var hourly = granularity == MetaGranularity.Hourly;
        var grain = hourly ? "hourly" : "daily";
        var entities = new Dictionary<string, MetaEntity>(StringComparer.Ordinal);
        var metrics = new List<MetaMetric>();
        var conversions = new List<MetaConversion>();
        // Somado sobre as contas de anúncio: é o controle que vai para a evidência.
        var control = new Dictionary<string, DayControl>(StringComparer.Ordinal);

        foreach (var account in accounts)
        {
            var act = ActId(account.ActId);
            foreach (var row in account.Insights)
            {
                var day = Text(row, "date_start");
                if (!allowed.Contains(day))
                    throw new MetaIncompleteException("Recorte " + days[0] + ".." + days[^1] + " trouxe linha fora do período (" + day + ").");
            }

            if (hourly && account.Insights.Count > 0 && !account.ActionsComplete)
                throw new MetaIncompleteException("Actions horárias não voltaram. O dia não foi substituído.");

            foreach (var day in days)
            {
                var metricSpend = account.Insights.Where(row => Text(row, "date_start") == day).Sum(row => Decimal(row, "spend"));
                var accountSpend = account.AccountSpend.GetValueOrDefault(day);
                if (HasSpendGap(accountSpend, metricSpend))
                    throw new MetaIncompleteException(SpendGapMessage(day, accountSpend, metricSpend));

                var running = control.GetValueOrDefault(day);
                control[day] = new DayControl
                {
                    Source = "insights:account_spend",
                    Currency = Currency,
                    StoredSpend = (running?.StoredSpend ?? 0m) + metricSpend,
                    ControlSpend = (running?.ControlSpend ?? 0m) + accountSpend,
                    TolerancePct = SpendTolerancePct,
                    ToleranceAbs = SpendToleranceAbs,
                };
            }

            if (!hourly && NeedsThruPlay(account.Insights) && account.ThruPlay is null)
                throw new MetaIncompleteException("ThruPlay não voltou. O dia não foi substituído.");

            RequireEntities(account, hourly);

            foreach (var row in account.Insights)
                ReadInsight(account, row, act, grain, hourly, entities, metrics, conversions);
        }

        var spendByCampaign = new Dictionary<string, decimal>(StringComparer.Ordinal);
        foreach (var metric in metrics)
            spendByCampaign[metric.CampaignPlatformId] = spendByCampaign.GetValueOrDefault(metric.CampaignPlatformId) + metric.Spend;

        var priced = conversions
            .Select(conversion => conversion with
            {
                CostPerConversion = Ratio(spendByCampaign.GetValueOrDefault(conversion.CampaignPlatformId), conversion.Conversions),
            })
            .ToArray();

        return new MetaSlice(
            entities.Values.ToArray(),
            DedupeMetrics(metrics),
            DedupeConversions(priced),
            allowed,
            control);
    }

    public static MetaCreative? ReadCreative(string adId, JsonElement row)
    {
        if (row.ValueKind != JsonValueKind.Object)
            return null;

        var creative = row.TryGetProperty("creative", out var creativeElement) && creativeElement.ValueKind == JsonValueKind.Object
            ? creativeElement
            : default;
        var texts = new List<string>();
        string? creativeUrl = null;
        string? story = null;
        string? instagram = null;
        if (creative.ValueKind == JsonValueKind.Object)
        {
            Push(texts, Text(creative, "title"));
            Push(texts, Text(creative, "body"));
            Push(texts, Text(creative, "name"));
            if (creative.TryGetProperty("object_story_spec", out var spec) && spec.ValueKind == JsonValueKind.Object)
            {
                if (spec.TryGetProperty("link_data", out var link) && link.ValueKind == JsonValueKind.Object)
                {
                    Push(texts, Text(link, "message"));
                    Push(texts, Text(link, "name"));
                    Push(texts, Text(link, "description"));
                    Push(texts, Text(link, "caption"));
                    creativeUrl ??= HttpUrl(Text(link, "picture")) ?? HttpUrl(Text(link, "image_url"));
                }

                if (spec.TryGetProperty("video_data", out var video) && video.ValueKind == JsonValueKind.Object)
                {
                    Push(texts, Text(video, "message"));
                    Push(texts, Text(video, "title"));
                    creativeUrl ??= HttpUrl(Text(video, "thumbnail_url")) ?? HttpUrl(Text(video, "image_url"));
                }
            }

            PushFeed(texts, creative, "asset_feed_spec");
            creativeUrl ??= HttpUrl(Text(creative, "thumbnail_url"));
            creativeUrl ??= AssetFeedThumbnail(creative);
            story = Text(creative, "effective_object_story_id");
            instagram = HttpUrl(Text(creative, "instagram_permalink_url"));
        }

        if (creativeUrl is not null && !IsRenderableImage(creativeUrl))
            creativeUrl = null;

        var preview = CommentPreview(story, HttpUrl(Text(row, "preview_shareable_link")));
        var unique = texts.Distinct(StringComparer.Ordinal).ToArray();
        return new MetaCreative(
            adId,
            unique.Length == 0 ? null : string.Join("\n", unique),
            creativeUrl,
            preview,
            instagram,
            true);
    }

    private static void ReadInsight(
        MetaAccountDraft account,
        JsonElement row,
        string actId,
        string grain,
        bool hourly,
        IDictionary<string, MetaEntity> entities,
        ICollection<MetaMetric> metrics,
        ICollection<MetaConversion> conversions)
    {
        var day = Text(row, "date_start");
        var campaignId = Text(row, "campaign_id");
        if (campaignId.Length == 0)
            throw new MetaIncompleteException("Linha de " + day + " sem campanha.");

        var hour = DailyHour;
        if (hourly)
            hour = Hour(row);

        var adSetId = hourly ? "" : Text(row, "adset_id");
        var adId = hourly ? "" : Text(row, "ad_id");
        if (!hourly && (adSetId.Length == 0 || adId.Length == 0))
            throw new MetaIncompleteException("Linha de " + day + " sem anúncio.");

        RememberEntity(account, entities, actId, "campaign", campaignId, null, Text(row, "campaign_name"), account.Campaigns);
        if (!hourly)
        {
            RememberEntity(account, entities, actId, "adgroup", adSetId, campaignId, Text(row, "adset_name"), account.AdSets);
            RememberEntity(account, entities, actId, "ad", adId, adSetId, Text(row, "ad_name"), account.Ads);
        }

        var impressions = Whole(row, "impressions");
        var clicks = Whole(row, "clicks");
        var spend = Decimal(row, "spend");
        var conversionCount = ActionValue(row, "actions", PurchaseActions);
        var conversionValue = ActionValue(row, "action_values", PurchaseValues);
        var video3 = ActionCount(row, "video_view");
        long thru = 0;
        if (!hourly && account.ThruPlay is not null)
            account.ThruPlay.TryGetValue(adId + "|" + day, out thru);

        if (impressions <= 0 && clicks <= 0 && spend <= 0)
            return;

        metrics.Add(new MetaMetric(
            grain,
            hourly ? "campaign" : "ad",
            day,
            hour,
            campaignId,
            FirstName(account.Campaigns, campaignId, Text(row, "campaign_name")),
            adSetId,
            hourly ? null : EmptyToNull(FirstName(account.AdSets, adSetId, Text(row, "adset_name"))),
            adId,
            hourly ? null : EmptyToNull(FirstName(account.Ads, adId, Text(row, "ad_name"))),
            impressions,
            Whole(row, "reach"),
            Decimal(row, "frequency"),
            clicks,
            Whole(row, "inline_link_clicks"),
            spend,
            conversionCount,
            conversionValue,
            ActionCount(row, "post_engagement"),
            FirstAction(row, "post", "share"),
            FirstAction(row, "comment"),
            FirstAction(row, "post_reaction", "like"),
            FirstAction(row, "onsite_conversion.post_save"),
            video3,
            VideoCount(row, "video_p25_watched_actions"),
            VideoCount(row, "video_p50_watched_actions"),
            VideoCount(row, "video_p75_watched_actions"),
            VideoCount(row, "video_p100_watched_actions"),
            video3,
            thru,
            Ratio(spend, clicks),
            Ratio(spend * 1000m, impressions),
            Ratio(clicks, impressions),
            Ratio(spend, conversionCount),
            Ratio(conversionValue, spend)));

        if (!row.TryGetProperty("actions", out var actions) || actions.ValueKind != JsonValueKind.Array)
            return;

        var values = new Dictionary<string, decimal>(StringComparer.Ordinal);
        if (row.TryGetProperty("action_values", out var actionValues) && actionValues.ValueKind == JsonValueKind.Array)
        {
            foreach (var value in actionValues.EnumerateArray())
            {
                var type = Text(value, "action_type");
                if (type.Length > 0)
                    values[type] = Decimal(value, "value");
            }
        }

        foreach (var action in actions.EnumerateArray())
        {
            var type = Text(action, "action_type");
            var count = Decimal(action, "value");
            if (type.Length == 0 || count <= 0)
                continue;
            conversions.Add(new MetaConversion(
                grain,
                day,
                hour,
                campaignId,
                adSetId,
                adId,
                type,
                Category(type),
                count,
                values.GetValueOrDefault(type),
                null));
        }
    }

    private static void RequireEntities(MetaAccountDraft account, bool hourly)
    {
        foreach (var row in account.Insights)
        {
            Require(account, Text(row, "campaign_id"), account.Campaigns, "campanha");
            if (hourly)
                continue;
            Require(account, Text(row, "adset_id"), account.AdSets, "conjunto");
            Require(account, Text(row, "ad_id"), account.Ads, "anúncio");
        }
    }

    private static void Require(
        MetaAccountDraft account,
        string id,
        IReadOnlyDictionary<string, JsonElement> found,
        string label)
    {
        if (id.Length == 0)
            return;
        if (found.ContainsKey(id) || account.PermanentMisses.Contains(id))
            return;
        throw new MetaIncompleteException("A " + label + " " + id + " não voltou no lote de entidades.");
    }

    private static void RememberEntity(
        MetaAccountDraft account,
        IDictionary<string, MetaEntity> entities,
        string actId,
        string type,
        string id,
        string? parent,
        string insightName,
        IReadOnlyDictionary<string, JsonElement> found)
    {
        var key = type + "|" + id;
        if (entities.ContainsKey(key))
            return;

        if (!found.TryGetValue(id, out var row))
        {
            entities[key] = new MetaEntity(type, id, parent, insightName, "unknown", null, null);
            return;
        }

        var name = Text(row, "name");
        if (name.Length == 0)
            name = insightName;
        string? data = null;
        string? objective = null;
        if (type == "campaign")
        {
            objective = EmptyToNull(Text(row, "objective"));
            data = CampaignData(actId, row);
        }
        else if (type == "adgroup")
        {
            data = AdSetData(row, account.AdSetsHaveAttribution);
        }

        entities[key] = new MetaEntity(
            type,
            id,
            parent ?? EmptyToNull(Text(row, type == "ad" ? "adset_id" : "campaign_id")),
            name,
            NormalizeStatus(Text(row, "status")),
            objective,
            data);
    }

    private static string? CampaignData(string actId, JsonElement row)
    {
        var data = new JsonObject { ["adAccountId"] = NumericId(actId) };
        var catalog = "";
        if (row.TryGetProperty("promoted_object", out var promoted) && promoted.ValueKind == JsonValueKind.Object)
            catalog = Text(promoted, "product_catalog_id");
        if (catalog.Length > 0)
            data["productCatalogId"] = catalog;
        var smart = Text(row, "smart_promotion_type");
        if (smart.Length > 0)
            data["smartPromotionType"] = smart;
        return data.ToJsonString();
    }

    private static string? AdSetData(JsonElement row, bool hasAttribution)
    {
        var data = new JsonObject();
        var productSet = Text(row, "product_set_id");
        if (productSet.Length == 0
            && row.TryGetProperty("promoted_object", out var promoted)
            && promoted.ValueKind == JsonValueKind.Object)
            productSet = Text(promoted, "product_set_id");
        if (productSet.Length > 0)
            data["productSetId"] = productSet;

        if (hasAttribution)
        {
            JsonArray spec;
            if (row.TryGetProperty("attribution_spec", out var attribution)
                && attribution.ValueKind == JsonValueKind.Array
                && attribution.GetArrayLength() > 0)
                spec = JsonNode.Parse(attribution.GetRawText()) as JsonArray ?? DefaultAttribution();
            else
                spec = DefaultAttribution();
            data["attributionSpec"] = spec;
        }

        return data.Count == 0 ? null : data.ToJsonString();
    }

    private static JsonArray DefaultAttribution()
        => new()
        {
            new JsonObject { ["event_type"] = "CLICK_THROUGH", ["window_days"] = 7 },
            new JsonObject { ["event_type"] = "VIEW_THROUGH", ["window_days"] = 1 },
        };

    private static List<MetaMetric> DedupeMetrics(List<MetaMetric> metrics)
    {
        var map = new Dictionary<string, MetaMetric>(StringComparer.Ordinal);
        foreach (var metric in metrics)
        {
            var key = string.Join(
                "|",
                metric.Granularity,
                metric.EntityLevel,
                metric.Date,
                metric.Hour.ToString(CultureInfo.InvariantCulture),
                metric.CampaignPlatformId,
                metric.AdGroupPlatformId,
                metric.AdPlatformId);
            if (!map.TryGetValue(key, out var current))
            {
                map[key] = metric;
                continue;
            }

            map[key] = current with
            {
                Impressions = current.Impressions + metric.Impressions,
                Reach = current.Reach + metric.Reach,
                Clicks = current.Clicks + metric.Clicks,
                LinkClicks = current.LinkClicks + metric.LinkClicks,
                Spend = current.Spend + metric.Spend,
                Conversions = current.Conversions + metric.Conversions,
                ConversionValue = current.ConversionValue + metric.ConversionValue,
                Engagements = current.Engagements + metric.Engagements,
                Shares = current.Shares + metric.Shares,
                Comments = current.Comments + metric.Comments,
                Likes = current.Likes + metric.Likes,
                Saves = current.Saves + metric.Saves,
                VideoViews = current.VideoViews + metric.VideoViews,
                VideoP25 = current.VideoP25 + metric.VideoP25,
                VideoP50 = current.VideoP50 + metric.VideoP50,
                VideoP75 = current.VideoP75 + metric.VideoP75,
                VideoP100 = current.VideoP100 + metric.VideoP100,
                Video3Sec = current.Video3Sec + metric.Video3Sec,
                VideoThruPlay = current.VideoThruPlay + metric.VideoThruPlay,
            };
        }

        return map.Values
            .Select(metric => metric with
            {
                Cpc = Ratio(metric.Spend, metric.Clicks),
                Cpm = Ratio(metric.Spend * 1000m, metric.Impressions),
                Ctr = Ratio(metric.Clicks, metric.Impressions),
                Cpa = Ratio(metric.Spend, metric.Conversions),
                Roas = Ratio(metric.ConversionValue, metric.Spend),
            })
            .ToList();
    }

    private static List<MetaConversion> DedupeConversions(IReadOnlyList<MetaConversion> conversions)
    {
        var map = new Dictionary<string, MetaConversion>(StringComparer.Ordinal);
        foreach (var conversion in conversions)
        {
            var key = string.Join(
                "|",
                conversion.Granularity,
                conversion.Date,
                conversion.Hour.ToString(CultureInfo.InvariantCulture),
                conversion.CampaignPlatformId,
                conversion.AdGroupPlatformId,
                conversion.AdPlatformId,
                conversion.ConversionAction);
            if (!map.TryGetValue(key, out var current))
            {
                map[key] = conversion;
                continue;
            }

            map[key] = current with
            {
                Conversions = current.Conversions + conversion.Conversions,
                ConversionValue = current.ConversionValue + conversion.ConversionValue,
            };
        }

        return map.Values.ToList();
    }

    private static int Hour(JsonElement row)
    {
        var raw = Text(row, "hourly_stats_aggregated_by_advertiser_time_zone");
        var colon = raw.IndexOf(':');
        if (colon <= 0
            || !int.TryParse(raw[..colon], NumberStyles.Integer, CultureInfo.InvariantCulture, out var hour)
            || hour is < 0 or > 23)
            throw new MetaIncompleteException("Faixa horária inválida: " + raw + ".");
        return hour;
    }

    private static string HourlyKey(JsonElement row)
        => Text(row, "campaign_id") + "|" + Text(row, "date_start") + "|" + Text(row, "hourly_stats_aggregated_by_advertiser_time_zone");

    private static string Category(string actionType)
    {
        if (actionType.Contains("purchase", StringComparison.OrdinalIgnoreCase)
            || actionType.Contains("lead", StringComparison.OrdinalIgnoreCase)
            || actionType.Contains("contact", StringComparison.OrdinalIgnoreCase)
            || actionType.Contains("complete_registration", StringComparison.OrdinalIgnoreCase))
            return "primary";
        if (actionType.Contains("add_to_cart", StringComparison.OrdinalIgnoreCase)
            || actionType.Contains("initiate_checkout", StringComparison.OrdinalIgnoreCase)
            || actionType.Contains("add_payment_info", StringComparison.OrdinalIgnoreCase))
            return "funnel";
        return "secondary";
    }

    private static decimal ActionValue(JsonElement row, string field, IReadOnlyList<string> types)
    {
        if (!row.TryGetProperty(field, out var list) || list.ValueKind != JsonValueKind.Array)
            return 0;
        foreach (var type in types)
        {
            foreach (var item in list.EnumerateArray())
            {
                if (Text(item, "action_type") == type)
                    return Decimal(item, "value");
            }
        }

        return 0;
    }

    private static long ActionCount(JsonElement row, string type)
    {
        if (!row.TryGetProperty("actions", out var list) || list.ValueKind != JsonValueKind.Array)
            return 0;
        foreach (var item in list.EnumerateArray())
        {
            if (Text(item, "action_type") == type)
                return Whole(item, "value");
        }

        return 0;
    }

    private static long FirstAction(JsonElement row, params string[] types)
    {
        foreach (var type in types)
        {
            var count = ActionCount(row, type);
            if (count > 0)
                return count;
        }

        return 0;
    }

    private static long VideoCount(JsonElement row, string field)
    {
        if (!row.TryGetProperty(field, out var list) || list.ValueKind != JsonValueKind.Array || list.GetArrayLength() == 0)
            return 0;
        return Whole(list[0], "value");
    }

    private static string NormalizeStatus(string raw)
    {
        if (raw is "1" or "ACTIVE")
            return "active";
        if (raw is "2" or "PAUSED")
            return "paused";
        if (raw is "3" or "DELETED")
            return "removed";
        if (raw is "7" or "ARCHIVED")
            return "archived";
        return raw.Length == 0 ? "unknown" : raw.ToLowerInvariant();
    }

    private static string FirstName(IReadOnlyDictionary<string, JsonElement> found, string id, string fallback)
    {
        if (found.TryGetValue(id, out var row))
        {
            var name = Text(row, "name");
            if (name.Length > 0)
                return name;
        }

        return fallback;
    }

    private static string? CommentPreview(string? story, string? shareable)
    {
        if (!string.IsNullOrWhiteSpace(story))
        {
            var split = story.IndexOf('_');
            if (split > 0 && split < story.Length - 1)
                return "https://www.facebook.com/" + story[..split] + "/posts/" + story[(split + 1)..];
            return "https://www.facebook.com/" + story;
        }

        return shareable;
    }

    private static bool IsRenderableImage(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return false;
        if (uri.Scheme is not "http" and not "https")
            return false;
        var lower = url.ToLowerInvariant();
        if (lower.Contains("fbcdn.net", StringComparison.Ordinal)
            || lower.Contains("cdninstagram.com", StringComparison.Ordinal)
            || lower.Contains("facebook.com/ads/image", StringComparison.Ordinal)
            || lower.Contains("scontent", StringComparison.Ordinal))
            return true;
        return lower.Contains(".jpg", StringComparison.Ordinal)
            || lower.Contains(".jpeg", StringComparison.Ordinal)
            || lower.Contains(".png", StringComparison.Ordinal)
            || lower.Contains(".gif", StringComparison.Ordinal)
            || lower.Contains(".webp", StringComparison.Ordinal)
            || lower.Contains(".avif", StringComparison.Ordinal)
            || lower.Contains(".bmp", StringComparison.Ordinal);
    }

    private static void PushFeed(List<string> texts, JsonElement creative, string field)
    {
        if (!creative.TryGetProperty(field, out var feed) || feed.ValueKind != JsonValueKind.Object)
            return;
        foreach (var key in new[] { "bodies", "titles", "descriptions" })
        {
            if (!feed.TryGetProperty(key, out var list) || list.ValueKind != JsonValueKind.Array)
                continue;
            foreach (var item in list.EnumerateArray())
                Push(texts, Text(item, "text"));
        }
    }

    private static string? AssetFeedThumbnail(JsonElement creative)
    {
        if (!creative.TryGetProperty("asset_feed_spec", out var feed) || feed.ValueKind != JsonValueKind.Object)
            return null;
        if (!feed.TryGetProperty("images", out var images) || images.ValueKind != JsonValueKind.Array)
            return null;
        foreach (var image in images.EnumerateArray())
        {
            var url = HttpUrl(Text(image, "url")) ?? HttpUrl(Text(image, "permalink_url"));
            if (url is not null && IsRenderableImage(url))
                return url;
        }

        return null;
    }

    private static void Push(List<string> texts, string value)
    {
        if (value.Length > 0)
            texts.Add(value);
    }

    private static string? HttpUrl(string value)
    {
        if (value.Length == 0)
            return null;
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri))
            return null;
        return uri.Scheme is "http" or "https" ? value : null;
    }

    private static decimal? Ratio(decimal numerator, decimal denominator)
        => denominator == 0 ? null : numerator / denominator;

    private static string? EmptyToNull(string value)
        => value.Length == 0 ? null : value;

    private static void Add(ISet<string> ids, string id)
    {
        if (id.Length > 0)
            ids.Add(id);
    }

    private static bool TryError(string body, out JsonElement error)
    {
        error = default;
        if (string.IsNullOrWhiteSpace(body))
            return false;
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("error", out var found)
                && found.ValueKind == JsonValueKind.Object)
            {
                error = found.Clone();
                return true;
            }
        }
        catch (JsonException)
        {
            return false;
        }

        return false;
    }

    private static double Number(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value))
            return 0;
        return value.ValueKind switch
        {
            JsonValueKind.Number => value.GetDouble(),
            JsonValueKind.String when double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) => parsed,
            _ => 0,
        };
    }

    private static string Text(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var value))
            return "";
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString() ?? "",
            JsonValueKind.Number => value.ToString(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => "",
        };
    }

    private static decimal Decimal(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var value))
            return 0;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var number))
            return number;
        if (value.ValueKind == JsonValueKind.String
            && decimal.TryParse(value.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed))
            return parsed;
        return 0;
    }

    private static long Whole(JsonElement element, string name)
    {
        var number = Decimal(element, name);
        if (number <= 0)
            return 0;
        return (long)decimal.Round(number, 0, MidpointRounding.AwayFromZero);
    }

    private static string RequireYmd(string ymd)
    {
        if (!DateOnly.TryParseExact(ymd, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
            throw new ArgumentException("Data inválida: " + ymd + ".");
        return ymd;
    }
}

public readonly record struct MetaInsightsQuery(
    string ObjectId,
    string Fields,
    string Level,
    string Since,
    string Until,
    int Limit,
    bool Hourly,
    bool ActivityFilter,
    string Label);

public readonly record struct MetaUsage(double WorstPct, TimeSpan Regain)
{
    public static MetaUsage Empty { get; } = new(0, TimeSpan.Zero);
}

public enum MetaFailureKind
{
    None,
    RateLimit,
    Auth,
    Permission,
    Volume,
    Field,
    Permanent,
}

public readonly record struct MetaFailureInfo(MetaFailureKind Kind, int? Code, string Message);

public sealed record MetaReferencedIds(
    IReadOnlySet<string> Campaigns,
    IReadOnlySet<string> AdSets,
    IReadOnlySet<string> Ads);

public sealed record MetaAccountDraft(
    string ActId,
    IReadOnlyList<JsonElement> Insights,
    IReadOnlyDictionary<string, JsonElement> Campaigns,
    IReadOnlyDictionary<string, JsonElement> AdSets,
    IReadOnlyDictionary<string, JsonElement> Ads,
    IReadOnlyDictionary<string, decimal> AccountSpend,
    bool ActionsComplete,
    bool AdSetsHaveAttribution,
    IReadOnlyDictionary<string, long>? ThruPlay,
    IReadOnlySet<string> PermanentMisses);
