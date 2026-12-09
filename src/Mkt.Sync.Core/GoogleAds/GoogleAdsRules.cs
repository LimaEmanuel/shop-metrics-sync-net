using System.Globalization;
using Mkt.Sync.Core.Integrity;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Mkt.Sync.Core.GoogleAds;

/// <summary>
/// Regras puras da coleta Google Ads. Espelha adapters/google-ads.ts:
/// quatro consultas por bloco, campanha descoberta só quando o anúncio não a
/// cobriu, e horário somado a partir de ad_group.
/// </summary>
public static class GoogleAdsRules
{
    public const string Platform = "google_ads";
    public const string Currency = "BRL";
    public const int DailyRangeDays = 7;
    public const int HourlyRangeDays = 1;
    public const int QueriesPerBlock = 4;
    public const int BlockConcurrency = 2;
    public const int InFlight = 8;
    public const int OpsBudget = 2_000;
    public const int CreativeChunkSize = 120;
    public const int InsertChunk = 500;
    public const int DailyHour = -1;
    public const int MaxAttempts = 3;

    public static readonly TimeSpan TokenLifetime = TimeSpan.FromMinutes(40);
    public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(90);

    public static int RangeDays(GoogleAdsGranularity granularity)
        => granularity == GoogleAdsGranularity.Hourly ? HourlyRangeDays : DailyRangeDays;

    public static bool Fits(int used, int needed, int budget = OpsBudget)
        => used >= 0 && needed > 0 && used + needed <= budget;

    /// <summary>
    /// Ontem e hoje ficam partial. Dois dias atrás, ou mais, fica complete.
    /// É o ramo default de resolveCompletionStatus, o do Google Ads.
    /// </summary>
    public static string CompletionStatus(string ymd, DateTime nowUtc)
    {
        var now = nowUtc.Kind == DateTimeKind.Utc ? nowUtc : nowUtc.ToUniversalTime();
        var today = DateOnly.FromDateTime(now);
        var day = DateOnly.ParseExact(ymd, "yyyy-MM-dd", CultureInfo.InvariantCulture);
        return today.DayNumber - day.DayNumber >= 2 ? "complete" : "partial";
    }

    public static IReadOnlyList<IReadOnlyList<string>> Blocks(IReadOnlyList<string> days, GoogleAdsGranularity granularity)
        => Chunks(days, RangeDays(granularity));

    public static IReadOnlyList<GoogleAdsQuery> Queries(GoogleAdsGranularity granularity, string from, string to)
    {
        var fromCompact = Compact(from);
        var toCompact = Compact(to);
        var dateBetween = "segments.date BETWEEN '" + fromCompact + "' AND '" + toCompact + "'";
        var withDelivery = dateBetween + " AND metrics.impressions > 0";
        var segments = granularity == GoogleAdsGranularity.Hourly
            ? "segments.date, segments.hour"
            : "segments.date";
        var video = granularity == GoogleAdsGranularity.Hourly ? "" : "        metrics.video_trueview_views,\n";

        var primary = granularity == GoogleAdsGranularity.Hourly
            ? new GoogleAdsQuery("ad_group_hourly", AdGroupHourlyQuery(segments, video, withDelivery))
            : new GoogleAdsQuery("ad_group_ad", AdQuery(segments, dateBetween));

        return
        [
            primary,
            new GoogleAdsQuery("campaign_metrics", CampaignQuery(segments, video, withDelivery)),
            new GoogleAdsQuery("campaign_conversions", ConversionQuery(segments, dateBetween)),
            new GoogleAdsQuery("customer_spend", SpendQuery(dateBetween)),
        ];
    }

    public static IReadOnlyList<IReadOnlyList<string>> CreativeChunks(IEnumerable<string> adIds)
    {
        var ids = adIds
            .Select(id => id.Trim())
            .Where(id => id.Length > 0 && id.All(char.IsDigit))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var chunks = new List<IReadOnlyList<string>>();
        for (var offset = 0; offset < ids.Length; offset += CreativeChunkSize)
        {
            var count = Math.Min(CreativeChunkSize, ids.Length - offset);
            var chunk = new string[count];
            Array.Copy(ids, offset, chunk, 0, count);
            chunks.Add(chunk);
        }

        return chunks;
    }

    public static string CreativeQuery(IReadOnlyList<string> adIds)
    {
        if (adIds.Count == 0)
            throw new ArgumentException("Lote de criativo sem anúncio.");
        if (adIds.Any(id => id.Length == 0 || !id.All(char.IsDigit)))
            throw new ArgumentException("Id de anúncio fora do lote numérico.");

        return """
            SELECT
              ad_group_ad.ad.id,
              ad_group_ad.ad.final_urls,
              ad_group_ad.ad.image_ad.image_url,
              ad_group_ad.ad.responsive_search_ad.headlines,
              ad_group_ad.ad.responsive_search_ad.descriptions,
              ad_group_ad.ad.expanded_text_ad.headline_part1,
              ad_group_ad.ad.expanded_text_ad.headline_part2,
              ad_group_ad.ad.expanded_text_ad.headline_part3,
              ad_group_ad.ad.expanded_text_ad.description,
              ad_group_ad.ad.responsive_display_ad.marketing_images
            FROM ad_group_ad
            WHERE ad_group_ad.ad.id IN (
            """ + string.Join(", ", adIds) + ")";
    }

    /// <summary>Tolerância do fechamento do gasto, em pontos percentuais.</summary>
    public const decimal SpendTolerancePct = 1m;

    /// <summary>Piso absoluto da tolerância, para o dia de gasto quase zero.</summary>
    public const decimal SpendToleranceAbs = 0.01m;

    public static bool HasSpendGap(decimal accountSpend, decimal metricSpend)
    {
        var diff = Math.Abs(accountSpend - metricSpend);
        var limit = Math.Max(Math.Abs(accountSpend) * (SpendTolerancePct / 100m), SpendToleranceAbs);
        return diff > limit;
    }

    public static GoogleAdsSlice Assemble(
        GoogleAdsGranularity granularity,
        IReadOnlyList<string> days,
        IReadOnlyList<JsonElement> primaryRows,
        IReadOnlyList<JsonElement> campaignRows,
        IReadOnlyList<JsonElement> conversionRows,
        IReadOnlyList<JsonElement> spendRows)
    {
        if (days.Count == 0)
            return GoogleAdsSlice.Empty;

        var allowed = days.ToHashSet(StringComparer.Ordinal);
        var from = days[0];
        var to = days[^1];
        var hourly = granularity == GoogleAdsGranularity.Hourly;
        var grain = hourly ? "hourly" : "daily";
        var entities = new Dictionary<string, GoogleAdsEntity>(StringComparer.Ordinal);
        List<GoogleAdsMetric> metrics;

        if (hourly)
        {
            var rolled = RollupHourly(primaryRows, entities);
            metrics = rolled;
        }
        else
        {
            metrics = [];
            foreach (var row in primaryRows)
                AddAd(row, entities, metrics);
        }

        var covered = new HashSet<string>(metrics.Select(metric => metric.CampaignPlatformId), StringComparer.Ordinal);
        foreach (var row in campaignRows)
        {
            var campaign = Child(row, "campaign");
            var id = Text(campaign, "id");
            if (id.Length == 0 || covered.Contains(id))
                continue;
            AddCampaign(row, grain, hourly, entities, metrics);
        }

        var conversions = new List<GoogleAdsConversion>();
        foreach (var row in conversionRows)
        {
            var parsed = ParseConversion(row, grain, hourly);
            if (parsed is null)
                continue;
            conversions.Add(parsed);
        }

        foreach (var metric in metrics)
        {
            if (!allowed.Contains(metric.Date))
                throw new GoogleAdsStrayDateException(from, to, metric.Date);
        }

        foreach (var conversion in conversions)
        {
            if (!allowed.Contains(conversion.Date))
                throw new GoogleAdsStrayDateException(from, to, conversion.Date);
        }

        metrics = metrics.Where(HasActivity).ToList();
        var spendByCampaign = new Dictionary<string, decimal>(StringComparer.Ordinal);
        foreach (var metric in metrics)
        {
            spendByCampaign.TryGetValue(metric.CampaignPlatformId, out var spent);
            spendByCampaign[metric.CampaignPlatformId] = spent + metric.Spend;
        }

        var priced = conversions.Select(conversion =>
        {
            spendByCampaign.TryGetValue(conversion.CampaignPlatformId, out var spent);
            return conversion with { CostPerConversion = Divide(spent, conversion.Conversions) };
        }).ToArray();

        // O controle da conta, por dia. Um dia pedido sem linha de gasto é zero:
        // a conta não gastou nele, e a soma das campanhas tem de dar zero também.
        var accountSpend = new Dictionary<string, decimal>(StringComparer.Ordinal);
        foreach (var day in allowed)
            accountSpend[day] = 0m;
        foreach (var row in spendRows)
        {
            var date = Text(Child(row, "segments"), "date");
            if (date.Length == 0 || !allowed.Contains(date))
                continue;
            accountSpend[date] = accountSpend.GetValueOrDefault(date)
                + Num(Child(row, "metrics"), "costMicros", "cost_micros") / 1_000_000m;
        }

        var control = new Dictionary<string, DayControl>(StringComparer.Ordinal);
        var validated = new HashSet<string>(StringComparer.Ordinal);
        foreach (var day in allowed)
        {
            var stored = metrics.Where(metric => metric.Date == day).Sum(metric => metric.Spend);
            var account = accountSpend.GetValueOrDefault(day);
            control[day] = new DayControl
            {
                Source = "gaql:customer.cost_micros",
                Currency = Currency,
                StoredSpend = stored,
                ControlSpend = account,
                TolerancePct = SpendTolerancePct,
                ToleranceAbs = SpendToleranceAbs,
            };
            if (!HasSpendGap(account, stored))
                validated.Add(day);
        }

        return new GoogleAdsSlice(entities.Values.ToArray(), metrics, priced, validated, control);
    }

    public static IReadOnlyList<GoogleAdsCreative> ReadCreatives(IReadOnlyList<JsonElement> rows)
    {
        var found = new Dictionary<string, GoogleAdsCreative>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            var creative = ReadCreative(row);
            if (creative is null)
                continue;
            found[creative.AdId] = creative;
        }

        return found.Values.ToArray();
    }

    public static GoogleAdsCreative? ReadCreative(JsonElement row)
    {
        var ad = Child(Child(row, "adGroupAd", "ad_group_ad"), "ad");
        var id = Text(ad, "id", "Id");
        if (id.Length == 0)
            return null;

        var texts = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        void AddText(string? value)
        {
            var text = value?.Trim() ?? "";
            if (text.Length == 0 || !seen.Add(text))
                return;
            texts.Add(text);
        }

        var rsa = Child(ad, "responsiveSearchAd", "responsive_search_ad");
        foreach (var headline in ArrayOf(rsa, "headlines", "Headlines"))
            AddText(Text(headline, "text", "Text"));
        foreach (var description in ArrayOf(rsa, "descriptions", "Descriptions"))
            AddText(Text(description, "text", "Text"));

        var eta = Child(ad, "expandedTextAd", "expanded_text_ad");
        AddText(Text(eta, "headlinePart1", "headline_part1"));
        AddText(Text(eta, "headlinePart2", "headline_part2"));
        AddText(Text(eta, "headlinePart3", "headline_part3"));
        AddText(Text(eta, "description", "Description"));

        string? url = null;
        var image = Text(Child(ad, "imageAd", "image_ad"), "imageUrl", "image_url");
        if (image.Length > 0)
            url = image;

        if (url is null)
        {
            var images = ArrayOf(Child(ad, "responsiveDisplayAd", "responsive_display_ad"), "marketingImages", "marketing_images");
            if (images.Count > 0)
            {
                var first = Text(images[0], "url", "Url");
                if (first.Length > 0)
                    url = first;
            }
        }

        if (url is null)
        {
            var finals = ArrayOf(ad, "finalUrls", "final_urls");
            if (finals.Count > 0 && finals[0].ValueKind == JsonValueKind.String)
            {
                var landing = finals[0].GetString();
                if (!string.IsNullOrEmpty(landing))
                    url = landing;
            }
        }

        var copy = texts.Count == 0 ? null : string.Join(" | ", texts);
        if (copy is null && url is null)
            return null;
        return new GoogleAdsCreative(id, copy, url);
    }

    private static string AdQuery(string segments, string dateBetween)
        => $"""
            SELECT
              campaign.id,
              campaign.name,
              campaign.status,
              campaign.advertising_channel_type,
              campaign.advertising_channel_sub_type,
              campaign.app_campaign_setting.bidding_strategy_goal_type,
              ad_group.id,
              ad_group.name,
              ad_group.status,
              ad_group_ad.ad.id,
              ad_group_ad.ad.name,
              ad_group_ad.status,
              {segments},
              metrics.impressions,
              metrics.clicks,
              metrics.cost_micros,
              metrics.conversions,
              metrics.conversions_value,
              metrics.video_trueview_views,
              metrics.video_quartile_p25_rate,
              metrics.video_quartile_p50_rate,
              metrics.video_quartile_p75_rate,
              metrics.video_quartile_p100_rate,
              metrics.interactions
            FROM ad_group_ad
            WHERE {dateBetween}
              AND metrics.impressions > 0
            ORDER BY segments.date
            """;

    private static string AdGroupHourlyQuery(string segments, string video, string where)
        => $"""
            SELECT
              campaign.id,
              campaign.name,
              campaign.status,
              campaign.advertising_channel_type,
              campaign.advertising_channel_sub_type,
              campaign.app_campaign_setting.bidding_strategy_goal_type,
              {segments},
              metrics.impressions,
              metrics.clicks,
              metrics.cost_micros,
              metrics.conversions,
              metrics.conversions_value,
            {video}  metrics.interactions
            FROM ad_group
            WHERE {where}
            ORDER BY segments.date
            """;

    private static string CampaignQuery(string segments, string video, string where)
        => $"""
            SELECT
              campaign.id,
              campaign.name,
              campaign.status,
              campaign.advertising_channel_type,
              campaign.advertising_channel_sub_type,
              campaign.app_campaign_setting.bidding_strategy_goal_type,
              {segments},
              metrics.impressions,
              metrics.clicks,
              metrics.cost_micros,
              metrics.conversions,
              metrics.conversions_value,
            {video}  metrics.interactions
            FROM campaign
            WHERE {where}
            ORDER BY segments.date
            """;

    private static string ConversionQuery(string segments, string dateBetween)
        => $"""
            SELECT
              campaign.id,
              segments.conversion_action_name,
              segments.conversion_action_category,
              {segments},
              metrics.conversions,
              metrics.conversions_value
            FROM campaign
            WHERE {dateBetween}
              AND metrics.conversions > 0
            ORDER BY segments.date
            """;

    // Sem segments.date o controle vem somado pelo bloco inteiro, e um dia podia
    // compensar o outro: o bloco fechava com um dia a mais e outro a menos.
    private static string SpendQuery(string dateBetween)
        => $"""
            SELECT
              segments.date,
              metrics.cost_micros
            FROM customer
            WHERE {dateBetween}
            ORDER BY segments.date
            """;

    private static List<GoogleAdsMetric> RollupHourly(IReadOnlyList<JsonElement> rows, Dictionary<string, GoogleAdsEntity> entities)
    {
        var buckets = new Dictionary<string, HourBucket>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            var campaign = Child(row, "campaign");
            var id = Text(campaign, "id");
            if (id.Length == 0)
                continue;
            var date = NormalizeDate(Child(row, "segments"));
            var hour = Hour(Child(row, "segments"));
            if (date.Length == 0 || hour < 0)
                continue;

            Remember(entities, CampaignEntity(campaign));
            var key = date + "\t" + hour.ToString(CultureInfo.InvariantCulture) + "\t" + id;
            if (!buckets.TryGetValue(key, out var bucket))
            {
                bucket = new HourBucket(date, hour, id, Text(campaign, "name"));
                buckets[key] = bucket;
            }

            var name = Text(campaign, "name");
            if (name.Length > 0)
                bucket.Name = name;
            var metrics = Child(row, "metrics");
            bucket.Impressions += Long(metrics, "impressions");
            bucket.Clicks += Long(metrics, "clicks");
            bucket.Micros += Num(metrics, "costMicros", "cost_micros");
            bucket.Conversions += Num(metrics, "conversions");
            bucket.ConversionValue += Num(metrics, "conversionsValue", "conversions_value");
            bucket.VideoViews += Long(metrics, "videoTrueviewViews", "video_trueview_views", "videoViews", "video_views");
            bucket.Engagements += Long(metrics, "interactions");
        }

        return buckets.Values.Select(bucket => Build(
            "hourly",
            "campaign",
            bucket.Date,
            bucket.Hour,
            bucket.CampaignId,
            bucket.Name,
            "",
            null,
            "",
            null,
            bucket.Impressions,
            bucket.Clicks,
            bucket.Micros / 1_000_000m,
            bucket.Conversions,
            bucket.ConversionValue,
            bucket.Engagements,
            bucket.VideoViews,
            0,
            0,
            0,
            0)).ToList();
    }

    private static void AddAd(JsonElement row, Dictionary<string, GoogleAdsEntity> entities, List<GoogleAdsMetric> metrics)
    {
        var campaign = Child(row, "campaign");
        var adGroup = Child(row, "adGroup", "ad_group");
        var adGroupAd = Child(row, "adGroupAd", "ad_group_ad");
        var ad = Child(adGroupAd, "ad");
        var campaignId = Text(campaign, "id");
        var adGroupId = Text(adGroup, "id");
        var adId = Text(ad, "id");
        var date = NormalizeDate(Child(row, "segments"));
        if (campaignId.Length > 0)
            Remember(entities, CampaignEntity(campaign));
        if (adGroupId.Length > 0)
        {
            Remember(entities, new GoogleAdsEntity(
                "adgroup",
                adGroupId,
                campaignId.Length == 0 ? null : campaignId,
                Text(adGroup, "name"),
                NormalizeStatus(Text(adGroup, "status")),
                null,
                null));
        }

        if (adId.Length > 0)
        {
            var status = Text(adGroupAd, "status");
            if (status.Length == 0)
                status = Text(adGroup, "status");
            Remember(entities, new GoogleAdsEntity(
                "ad",
                adId,
                adGroupId.Length == 0 ? null : adGroupId,
                Text(ad, "name"),
                NormalizeStatus(status),
                null,
                null));
        }

        var metric = Child(row, "metrics");
        var impressions = Long(metric, "impressions");
        metrics.Add(Build(
            "daily",
            "ad",
            date,
            DailyHour,
            campaignId,
            Text(campaign, "name"),
            adGroupId,
            Text(adGroup, "name"),
            adId,
            Text(ad, "name"),
            impressions,
            Long(metric, "clicks"),
            Num(metric, "costMicros", "cost_micros") / 1_000_000m,
            Num(metric, "conversions"),
            Num(metric, "conversionsValue", "conversions_value"),
            Long(metric, "interactions"),
            Long(metric, "videoTrueviewViews", "video_trueview_views", "videoViews", "video_views"),
            Quartile(Num(metric, "videoQuartileP25Rate", "video_quartile_p25_rate"), impressions),
            Quartile(Num(metric, "videoQuartileP50Rate", "video_quartile_p50_rate"), impressions),
            Quartile(Num(metric, "videoQuartileP75Rate", "video_quartile_p75_rate"), impressions),
            Quartile(Num(metric, "videoQuartileP100Rate", "video_quartile_p100_rate"), impressions)));
    }

    private static void AddCampaign(
        JsonElement row,
        string grain,
        bool hourly,
        Dictionary<string, GoogleAdsEntity> entities,
        List<GoogleAdsMetric> metrics)
    {
        var campaign = Child(row, "campaign");
        var id = Text(campaign, "id");
        if (id.Length == 0)
            return;
        var date = NormalizeDate(Child(row, "segments"));
        var hour = hourly ? Hour(Child(row, "segments")) : DailyHour;
        if (hourly && hour < 0)
            return;

        Remember(entities, CampaignEntity(campaign));
        var metric = Child(row, "metrics");
        var impressions = Long(metric, "impressions");
        metrics.Add(Build(
            grain,
            "campaign",
            date,
            hour,
            id,
            Text(campaign, "name"),
            "",
            null,
            "",
            null,
            impressions,
            Long(metric, "clicks"),
            Num(metric, "costMicros", "cost_micros") / 1_000_000m,
            Num(metric, "conversions"),
            Num(metric, "conversionsValue", "conversions_value"),
            Long(metric, "interactions"),
            Long(metric, "videoTrueviewViews", "video_trueview_views", "videoViews", "video_views"),
            0,
            0,
            0,
            0));
    }

    private static GoogleAdsConversion? ParseConversion(JsonElement row, string grain, bool hourly)
    {
        var segments = Child(row, "segments");
        var hour = DailyHour;
        if (hourly)
        {
            hour = Hour(segments);
            if (hour < 0)
                return null;
        }

        var category = Text(segments, "conversionActionCategory", "conversion_action_category").ToLowerInvariant();
        var kind = category.Contains("purchase", StringComparison.Ordinal) || category.Contains("add_to_cart", StringComparison.Ordinal)
            ? "funnel"
            : "primary";
        var action = Text(segments, "conversionActionName", "conversion_action_name");
        if (action.Length == 0)
            action = "unknown";
        var metric = Child(row, "metrics");
        return new GoogleAdsConversion(
            grain,
            NormalizeDate(segments),
            hour,
            Text(Child(row, "campaign"), "id"),
            action,
            kind,
            Num(metric, "conversions"),
            Num(metric, "conversionsValue", "conversions_value"),
            null);
    }

    private static GoogleAdsEntity? CampaignEntity(JsonElement campaign)
    {
        var id = Text(campaign, "id");
        if (id.Length == 0)
            return null;
        var subType = EnumOrNull(campaign, "advertisingChannelSubType", "advertising_channel_sub_type");
        var goal = EnumOrNull(
            Child(campaign, "appCampaignSetting", "app_campaign_setting"),
            "biddingStrategyGoalType",
            "bidding_strategy_goal_type");
        string? platformData = null;
        if (subType is not null || goal is not null)
        {
            var data = new JsonObject();
            if (subType is not null)
                data["channelSubType"] = subType;
            if (goal is not null)
                data["appBiddingGoal"] = goal;
            platformData = data.ToJsonString();
        }

        var channel = Text(campaign, "advertisingChannelType", "advertising_channel_type");
        return new GoogleAdsEntity(
            "campaign",
            id,
            null,
            Text(campaign, "name"),
            NormalizeStatus(Text(campaign, "status")),
            channel.Length == 0 ? null : channel,
            platformData);
    }

    private static void Remember(Dictionary<string, GoogleAdsEntity> entities, GoogleAdsEntity? entity)
    {
        if (entity is null)
            return;
        var key = entity.EntityType + ":" + entity.PlatformEntityId;
        entities.TryAdd(key, entity);
    }

    private static bool HasActivity(GoogleAdsMetric metric)
        => metric.Impressions > 0 || metric.Spend > 0 || metric.Clicks > 0;

    private static GoogleAdsMetric Build(
        string granularity,
        string level,
        string date,
        int hour,
        string campaignId,
        string campaignName,
        string adGroupId,
        string? adGroupName,
        string adId,
        string? adName,
        long impressions,
        long clicks,
        decimal spend,
        decimal conversions,
        decimal conversionValue,
        long engagements,
        long videoViews,
        long videoP25,
        long videoP50,
        long videoP75,
        long videoP100)
        => new(
            granularity,
            level,
            date,
            hour,
            campaignId,
            campaignName,
            adGroupId,
            adGroupName,
            adId,
            adName,
            impressions,
            clicks,
            spend,
            conversions,
            conversionValue,
            engagements,
            videoViews,
            videoP25,
            videoP50,
            videoP75,
            videoP100,
            Divide(spend, clicks),
            Divide(spend * 1000m, impressions),
            Divide(clicks, impressions),
            Divide(spend, conversions),
            Divide(conversionValue, spend));

    private static decimal? Divide(decimal numerator, decimal denominator)
        => denominator == 0 ? null : numerator / denominator;

    private static long Quartile(decimal rate, long impressions)
        => (long)Math.Round(rate * impressions, MidpointRounding.AwayFromZero);

    private static string NormalizeStatus(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return "unknown";
        return raw.Trim().ToUpperInvariant() switch
        {
            "ENABLED" => "active",
            "PAUSED" => "paused",
            "REMOVED" => "removed",
            _ => raw.Trim().ToLowerInvariant(),
        };
    }

    private static string? EnumOrNull(JsonElement parent, params string[] names)
    {
        var text = Text(parent, names).Trim().ToUpperInvariant();
        if (text.Length == 0 || text is "UNSPECIFIED" or "UNKNOWN")
            return null;
        return text;
    }

    private static string Compact(string ymd)
        => ymd.Replace("-", "", StringComparison.Ordinal);

    private static string NormalizeDate(JsonElement segments)
    {
        var raw = Prop(segments, "date");
        if (raw.ValueKind == JsonValueKind.Object
            && raw.TryGetProperty("year", out var yearNode)
            && raw.TryGetProperty("month", out var monthNode)
            && raw.TryGetProperty("day", out var dayNode)
            && yearNode.TryGetInt32(out var year)
            && monthNode.TryGetInt32(out var month)
            && dayNode.TryGetInt32(out var day))
        {
            return year.ToString("0000", CultureInfo.InvariantCulture)
                + "-"
                + month.ToString("00", CultureInfo.InvariantCulture)
                + "-"
                + day.ToString("00", CultureInfo.InvariantCulture);
        }

        var text = raw.ValueKind switch
        {
            JsonValueKind.String => raw.GetString() ?? "",
            JsonValueKind.Number => raw.GetRawText(),
            _ => "",
        };
        if (text.Length == 8 && text.All(char.IsDigit))
            return text[..4] + "-" + text[4..6] + "-" + text[6..8];
        return text.Length >= 10 ? text[..10] : text;
    }

    private static int Hour(JsonElement segments)
    {
        var raw = Prop(segments, "hour", "Hour");
        if (raw.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
            return -1;
        if (!TryDecimal(raw, out var number))
            return -1;
        var hour = (int)Math.Floor(number);
        return hour is >= 0 and <= 23 ? hour : -1;
    }

    private static IReadOnlyList<IReadOnlyList<string>> Chunks(IReadOnlyList<string> days, int size)
    {
        var chunks = new List<IReadOnlyList<string>>();
        var current = new List<string>();
        DateOnly? previous = null;
        foreach (var day in days)
        {
            var date = DateOnly.ParseExact(day, "yyyy-MM-dd", CultureInfo.InvariantCulture);
            var contiguous = previous is not null && date.DayNumber - previous.Value.DayNumber == 1;
            if (current.Count > 0 && (!contiguous || current.Count >= size))
            {
                chunks.Add(current);
                current = [];
            }

            current.Add(day);
            previous = date;
        }

        if (current.Count > 0)
            chunks.Add(current);
        return chunks;
    }

    private static JsonElement Child(JsonElement parent, params string[] names)
        => parent.ValueKind == JsonValueKind.Object ? Prop(parent, names) : default;

    private static JsonElement Prop(JsonElement parent, params string[] names)
    {
        if (parent.ValueKind != JsonValueKind.Object)
            return default;
        foreach (var name in names)
        {
            if (parent.TryGetProperty(name, out var value))
                return value;
        }

        return default;
    }

    private static string Text(JsonElement parent, params string[] names)
    {
        var value = Prop(parent, names);
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString() ?? "",
            JsonValueKind.Number => value.GetRawText(),
            _ => "",
        };
    }

    private static decimal Num(JsonElement parent, params string[] names)
    {
        var value = Prop(parent, names);
        return TryDecimal(value, out var number) ? number : 0m;
    }

    private static long Long(JsonElement parent, params string[] names)
    {
        var number = Num(parent, names);
        if (number <= 0)
            return 0;
        if (number >= long.MaxValue)
            return long.MaxValue;
        return (long)decimal.Round(number, 0, MidpointRounding.AwayFromZero);
    }

    private static bool TryDecimal(JsonElement value, out decimal number)
    {
        number = 0m;
        if (value.ValueKind == JsonValueKind.Number)
            return value.TryGetDecimal(out number);
        if (value.ValueKind == JsonValueKind.String)
            return decimal.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out number);
        return false;
    }

    private static List<JsonElement> ArrayOf(JsonElement parent, params string[] names)
    {
        var value = Prop(parent, names);
        if (value.ValueKind != JsonValueKind.Array)
            return [];
        return value.EnumerateArray().ToList();
    }

    private sealed class HourBucket(string date, int hour, string campaignId, string name)
    {
        public string Date { get; } = date;
        public int Hour { get; } = hour;
        public string CampaignId { get; } = campaignId;
        public string Name { get; set; } = name;
        public long Impressions { get; set; }
        public long Clicks { get; set; }
        public decimal Micros { get; set; }
        public decimal Conversions { get; set; }
        public decimal ConversionValue { get; set; }
        public long VideoViews { get; set; }
        public long Engagements { get; set; }
    }
}
