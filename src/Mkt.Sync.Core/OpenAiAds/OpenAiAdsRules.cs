using System.Globalization;
using Mkt.Sync.Core.Integrity;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Mkt.Sync.Core.OpenAiAds;

/// <summary>
/// Regras da Advertiser API. O dia só fecha quando o gasto, as vendas do diário,
/// as impressões e os cliques do detalhe batem com o insight da conta.
/// O horário não pede venda e não cai para o diário.
/// </summary>
public static partial class OpenAiAdsRules
{
    public const string Platform = "openai_ads";
    public const string ConversionSource = "openai_ads";
    public const string PurchaseEvent = "order_created";
    public const string ApiBase = "https://api.ads.openai.com/v1";

    public const int DailyRangeDays = 7;
    public const int HourlyRangeDays = 1;
    public const int BlockConcurrency = 2;
    public const int ListLimit = 100;
    public const int InsightLimit = 1000;
    public const int MaxPages = 200;
    public const int InsertChunk = 500;
    public const int DailyHour = -1;
    public const int CampaignIdLimit = 80;
    public const int EntityIdLimit = 100;
    public const int RateStrikes = 3;

    /// <summary>A quarta resposta 5xx encerra a consulta. As três primeiras esperam.</summary>
    public const int TransientAttempts = 3;

    public const double Burst = 4;
    public const double RefillPerSecond = 4;
    public const int MaxPerMinute = 240;

    public static readonly TimeSpan Safety = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(90);

    private static readonly HashSet<string> PurchaseEvents = new(StringComparer.Ordinal)
    {
        PurchaseEvent,
        "purchase",
        "conversion",
    };

    public static int RangeDays(OpenAiAdsGranularity granularity)
        => granularity == OpenAiAdsGranularity.Hourly ? HourlyRangeDays : DailyRangeDays;

    public static string RequireCurrency(string? currency)
    {
        var value = currency?.Trim().ToUpperInvariant() ?? "";
        if (value.Length != 3 || value.Any(letter => !char.IsLetter(letter)))
            throw new ArgumentException("Moeda do OpenAI Ads ausente ou inválida.");
        return value;
    }

    /// <summary>Hoje e ontem, no fuso informado, ficam partial. Dois dias atrás fica complete.</summary>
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

    public static IReadOnlyList<IReadOnlyList<string>> Blocks(IReadOnlyList<string> days, OpenAiAdsGranularity granularity)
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

    /// <summary>Tolerância do fechamento, em pontos percentuais.</summary>
    public const decimal GapTolerancePct = 1m;

    /// <summary>Piso absoluto da tolerância, para o dia de gasto quase zero.</summary>
    public const decimal GapToleranceAbs = 0.05m;

    public static bool HasGap(decimal left, decimal right)
    {
        var diff = Math.Abs(left - right);
        var limit = Math.Max(Math.Abs(left) * (GapTolerancePct / 100m), GapToleranceAbs);
        return diff > limit;
    }

    public static OpenAiAdsFailure Classify(int status, string body)
    {
        var message = ReadMessage(body);
        if (status is >= 200 and < 300)
            return new OpenAiAdsFailure(OpenAiAdsFailureKind.None, message);
        if (status == 401)
            return new OpenAiAdsFailure(OpenAiAdsFailureKind.Auth, message);
        if (status == 403)
            return new OpenAiAdsFailure(OpenAiAdsFailureKind.Permission, message);
        if (status == 404)
            return new OpenAiAdsFailure(OpenAiAdsFailureKind.Unavailable, message);
        if (status == 429)
            return new OpenAiAdsFailure(OpenAiAdsFailureKind.RateLimit, message);
        if (status == 400)
            return new OpenAiAdsFailure(OpenAiAdsFailureKind.Parameter, message);
        if (status is 408 or 500 or 502 or 503 or 504)
            return new OpenAiAdsFailure(OpenAiAdsFailureKind.Transient, message);
        return new OpenAiAdsFailure(OpenAiAdsFailureKind.Permanent, message);
    }

    /// <summary>
    /// <c>readable_time</c> só existe em bucket. Venda de <c>order_created</c> só no diário:
    /// a API rejeita o campo no horário.
    /// </summary>
    public static IReadOnlyList<string> InsightFields(string level, string timeGranularity)
    {
        var fields = new List<string>();
        if (timeGranularity == "none")
            fields.Add("metadata.timezone");
        else
        {
            fields.Add("metadata.readable_time");
            fields.Add("metadata.timezone");
        }

        if (level == "ad")
        {
            fields.Add("ad.impressions");
            fields.Add("ad.clicks");
            fields.Add("ad.spend");
            fields.Add("ad.ctr");
            fields.Add("ad.cpc");
            fields.Add("ad.cpm");
            fields.Add("ad.id");
            fields.Add("ad.name");
            fields.Add("ad_group.id");
            fields.Add("ad_group.name");
            fields.Add("campaign.id");
            fields.Add("campaign.name");
        }
        else if (level == "ad_account")
        {
            fields.Add("ad_account.impressions");
            fields.Add("ad_account.clicks");
            fields.Add("ad_account.spend");
            fields.Add("ad_account.id");
            fields.Add("ad_account.name");
        }
        else
        {
            throw new ArgumentException("Nível de insight inválido.");
        }

        if (timeGranularity is "daily" or "monthly")
            fields.Add("order_created_attributed_sales");
        return fields;
    }

    public static string EncodeDateRange(string since, string until)
        => JsonSerializer.Serialize(new DateRangePayload("date_range", RequireYmd(since), RequireYmd(until)));

    public static string AccountUrl()
        => ApiBase + "/ad_account";

    public static string ListUrl(string path, string? after)
    {
        var url = ApiBase + path
            + "?limit=" + ListLimit.ToString(CultureInfo.InvariantCulture)
            + "&order=desc";
        if (!string.IsNullOrEmpty(after))
            url += "&after=" + Uri.EscapeDataString(after);
        return url;
    }

    public static string InsightsUrl(
        string level,
        string timeGranularity,
        string since,
        string until,
        IReadOnlyList<string> fields,
        string? after)
    {
        var parts = new List<string>
        {
            "time_granularity=" + timeGranularity,
            "aggregation_level=" + level,
            "limit=" + InsightLimit.ToString(CultureInfo.InvariantCulture),
            "time_ranges[]=" + Uri.EscapeDataString(EncodeDateRange(since, until)),
        };
        foreach (var field in fields)
            parts.Add("fields[]=" + Uri.EscapeDataString(field));
        if (!string.IsNullOrEmpty(after))
            parts.Add("after=" + Uri.EscapeDataString(after));
        return ApiBase + "/ad_account/insights?" + string.Join("&", parts);
    }

    public static string ConversionBody(string since, string until, IReadOnlyList<string>? entityIds, string? after)
    {
        var payload = new Dictionary<string, object?>
        {
            ["time_ranges"] = new[] { EncodeDateRange(since, until) },
            ["time_granularity"] = "daily",
            ["aggregation_level"] = "campaign",
        };
        if (entityIds is { Count: > 0 })
            payload["entity_ids"] = entityIds.ToArray();
        if (!string.IsNullOrEmpty(after))
            payload["after"] = after;
        return JsonSerializer.Serialize(payload);
    }

    public static int HourOf(long startUnix, string? timeZone)
    {
        var utc = DateTimeOffset.FromUnixTimeSeconds(startUnix);
        if (string.IsNullOrWhiteSpace(timeZone))
            return utc.Hour;
        if (!TimeZoneInfo.TryFindSystemTimeZoneById(timeZone.Trim(), out var zone))
            return utc.Hour;
        return TimeZoneInfo.ConvertTime(utc, zone).Hour;
    }

    public static string NormalizeStatus(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return "unknown";
        return raw.Trim().ToLowerInvariant() switch
        {
            "active" => "active",
            "paused" => "paused",
            "archived" => "archived",
            "deleted" => "removed",
            "removed" => "removed",
            var other => other,
        };
    }

    public static OpenAiAdsProfile ReadProfile(string json)
    {
        using var document = Parse(json);
        var root = document.RootElement;
        return new OpenAiAdsProfile(
            Text(root, "id") ?? "",
            Text(root, "name") ?? "",
            Text(root, "currency_code") ?? Text(root, "currency"),
            Text(root, "timezone") ?? Text(root, "time_zone"));
    }

    public static OpenAiAdsPage<OpenAiAdsCampaign> ReadCampaigns(string json)
        => ReadList(json, item =>
        {
            var id = Text(item, "id");
            if (string.IsNullOrWhiteSpace(id))
                return null;
            return new OpenAiAdsCampaign(id, Text(item, "name") ?? "", Text(item, "status"), Text(item, "bidding_type"));
        });

    public static OpenAiAdsPage<OpenAiAdsAdGroup> ReadAdGroups(string json)
        => ReadList(json, item =>
        {
            var id = Text(item, "id");
            if (string.IsNullOrWhiteSpace(id))
                return null;
            return new OpenAiAdsAdGroup(id, Text(item, "campaign_id"), Text(item, "name") ?? "", Text(item, "status"));
        });

    public static OpenAiAdsPage<OpenAiAdsAd> ReadAds(string json)
        => ReadList(json, item =>
        {
            var id = Text(item, "id");
            if (string.IsNullOrWhiteSpace(id))
                return null;
            return new OpenAiAdsAd(
                id,
                Text(item, "ad_group_id"),
                Text(item, "campaign_id"),
                Text(item, "name") ?? "",
                Text(item, "status"));
        });

    public static OpenAiAdsPage<OpenAiAdsInsightRow> ReadInsights(string json)
        => ReadList(json, item => ReadInsight(item));

    public static OpenAiAdsPage<OpenAiAdsConversionRow> ReadConversions(string json)
        => ReadList(json, item => ReadConversion(item));

    public static OpenAiAdsAssembly Assemble(
        OpenAiAdsGranularity granularity,
        IReadOnlyList<string> days,
        string currency,
        IReadOnlyList<OpenAiAdsInsightRow> detail,
        IReadOnlyList<OpenAiAdsInsightRow> account,
        IReadOnlyList<OpenAiAdsConversionRow>? conversions,
        IReadOnlyList<OpenAiAdsCampaign> campaigns,
        IReadOnlyList<OpenAiAdsAdGroup> adGroups,
        IReadOnlyList<OpenAiAdsAd> ads)
    {
        var requested = new HashSet<string>(days.Select(RequireYmd), StringComparer.Ordinal);
        var hourly = granularity == OpenAiAdsGranularity.Hourly;
        var delivery = new Dictionary<string, Bucket>(StringComparer.Ordinal);
        foreach (var row in detail)
            AddDetail(hourly, requested, delivery, row);

        var totals = new Dictionary<string, Total>(StringComparer.Ordinal);
        foreach (var row in account)
            AddAccount(hourly, requested, totals, row);

        var validated = new HashSet<string>(StringComparer.Ordinal);
        var open = new Dictionary<string, string>(StringComparer.Ordinal);
        // O controle que a conferência abaixo usa, guardado para a evidência.
        var control = new Dictionary<string, DayControl>(StringComparer.Ordinal);
        foreach (var day in requested)
        {
            decimal spend = 0;
            long impressions = 0;
            long clicks = 0;
            decimal sales = 0;
            foreach (var bucket in delivery.Values)
            {
                if (bucket.Date != day)
                    continue;
                spend += bucket.Spend;
                impressions += bucket.Impressions;
                clicks += bucket.Clicks;
                sales += bucket.Sales;
            }

            if (!totals.TryGetValue(day, out var total))
            {
                if (spend == 0 && impressions == 0 && clicks == 0 && sales == 0)
                {
                    validated.Add(day);
                    continue;
                }

                open[day] = day + " não fecha: total da conta ausente.";
                continue;
            }

            control[day] = new DayControl
            {
                Source = "insights:account",
                Currency = currency,
                StoredSpend = spend,
                ControlSpend = total.Spend,
                StoredImpressions = impressions,
                ControlImpressions = total.Impressions,
                StoredClicks = clicks,
                ControlClicks = total.Clicks,
                TolerancePct = GapTolerancePct,
                ToleranceAbs = GapToleranceAbs,
            };
            var salesGap = !hourly && HasGap(total.Sales, sales);
            if (HasGap(total.Spend, spend) || impressions != total.Impressions || clicks != total.Clicks || salesGap)
            {
                open[day] = day
                    + " não fecha: conta="
                    + total.Spend.ToString(CultureInfo.InvariantCulture)
                    + " anúncios="
                    + spend.ToString(CultureInfo.InvariantCulture)
                    + " impressões "
                    + impressions.ToString(CultureInfo.InvariantCulture)
                    + "/"
                    + total.Impressions.ToString(CultureInfo.InvariantCulture)
                    + " cliques "
                    + clicks.ToString(CultureInfo.InvariantCulture)
                    + "/"
                    + total.Clicks.ToString(CultureInfo.InvariantCulture)
                    + (hourly
                        ? "."
                        : " vendas "
                            + total.Sales.ToString(CultureInfo.InvariantCulture)
                            + "/"
                            + sales.ToString(CultureInfo.InvariantCulture)
                            + ".");
                continue;
            }

            validated.Add(day);
        }

        var knownCampaigns = Index(campaigns, campaign => campaign.Id);
        var knownGroups = Index(adGroups, group => group.Id);
        var knownAds = Index(ads, ad => ad.Id);
        var metrics = new List<OpenAiAdsMetric>();
        var kept = new List<Bucket>();
        foreach (var bucket in delivery.Values)
        {
            if (!validated.Contains(bucket.Date))
                continue;
            if (bucket.Spend == 0 && bucket.Impressions == 0 && bucket.Clicks == 0 && bucket.Sales == 0 && bucket.Conversions == 0)
                continue;

            knownCampaigns.TryGetValue(bucket.CampaignId, out var campaign);
            var name = bucket.Name.Length > 0 ? bucket.Name : campaign?.Name ?? "";
            if (name.Length == 0)
                name = bucket.CampaignId;
            var spend = bucket.Spend;
            var value = hourly ? 0m : bucket.Sales;
            metrics.Add(new OpenAiAdsMetric(
                hourly ? "hourly" : "daily",
                bucket.Date,
                bucket.Hour,
                bucket.CampaignId,
                name,
                bucket.Impressions,
                bucket.Clicks,
                spend,
                bucket.Conversions,
                value,
                bucket.Clicks > 0 ? Round4(spend / bucket.Clicks) : null,
                bucket.Impressions > 0 ? Round4(spend / bucket.Impressions * 1000m) : null,
                bucket.Impressions > 0 ? Round6((decimal)bucket.Clicks / bucket.Impressions) : null,
                bucket.Conversions > 0 ? Round4(spend / bucket.Conversions) : null,
                spend > 0 ? Round4(value / spend) : null,
                currency));
            kept.Add(bucket);
        }

        var conversionRows = hourly || conversions is null
            ? []
            : BuildConversions(requested, validated, kept, conversions);
        var entities = BuildEntities(kept, conversionRows, knownCampaigns, knownGroups, knownAds);
        return new OpenAiAdsAssembly(new OpenAiAdsSlice(entities, metrics, conversionRows, validated, control), open);
    }

    private static List<OpenAiAdsConversion> BuildConversions(
        HashSet<string> requested,
        HashSet<string> validated,
        List<Bucket> buckets,
        IReadOnlyList<OpenAiAdsConversionRow> rows)
    {
        var merged = new Dictionary<string, ConversionBucket>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            if (row.Conversions <= 0)
                continue;
            var date = ResolveDate(row.ReadableTime, requested);
            if (!validated.Contains(date))
                continue;
            var campaignId = Fit(row.CampaignId, CampaignIdLimit, "Campanha");
            if (campaignId.Length == 0)
                throw new OpenAiAdsIncompleteException("Conversão sem campanha.");
            var action = string.IsNullOrWhiteSpace(row.EventName) ? PurchaseEvent : row.EventName.Trim();
            var key = campaignId + "|" + date + "|" + action;
            if (!merged.TryGetValue(key, out var bucket))
            {
                bucket = new ConversionBucket { CampaignId = campaignId, Date = date, Action = action };
                merged[key] = bucket;
            }

            bucket.Conversions += row.Conversions;
            bucket.Value += row.Value;
        }

        var sales = new Dictionary<string, decimal>(StringComparer.Ordinal);
        var spend = new Dictionary<string, decimal>(StringComparer.Ordinal);
        foreach (var bucket in buckets)
        {
            var key = bucket.CampaignId + "|" + bucket.Date;
            sales[key] = (sales.TryGetValue(key, out var priorSales) ? priorSales : 0) + bucket.Sales;
            spend[key] = (spend.TryGetValue(key, out var priorSpend) ? priorSpend : 0) + bucket.Spend;
        }

        var result = new List<OpenAiAdsConversion>();
        foreach (var bucket in merged.Values)
        {
            var key = bucket.CampaignId + "|" + bucket.Date;
            var value = bucket.Value;
            if (value <= 0 && PurchaseEvents.Contains(bucket.Action) && sales.TryGetValue(key, out var attributed) && attributed > 0)
                value = attributed;
            var cost = bucket.Conversions > 0 && spend.TryGetValue(key, out var campaignSpend)
                ? Round4(campaignSpend / bucket.Conversions)
                : null;
            result.Add(new OpenAiAdsConversion(bucket.Date, bucket.CampaignId, bucket.Action, bucket.Conversions, value, cost));
        }

        return result;
    }

    private static List<OpenAiAdsEntity> BuildEntities(
        List<Bucket> buckets,
        List<OpenAiAdsConversion> conversions,
        Dictionary<string, OpenAiAdsCampaign> campaigns,
        Dictionary<string, OpenAiAdsAdGroup> adGroups,
        Dictionary<string, OpenAiAdsAd> ads)
    {
        var campaignIds = new HashSet<string>(StringComparer.Ordinal);
        var groupIds = new HashSet<string>(StringComparer.Ordinal);
        var adIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var bucket in buckets)
        {
            campaignIds.Add(bucket.CampaignId);
            foreach (var groupId in bucket.AdGroupIds)
                groupIds.Add(groupId);
            foreach (var adId in bucket.AdIds)
                adIds.Add(adId);
        }

        foreach (var conversion in conversions)
            campaignIds.Add(conversion.CampaignPlatformId);

        var entities = new List<OpenAiAdsEntity>();
        foreach (var id in campaignIds)
        {
            campaigns.TryGetValue(id, out var campaign);
            var name = campaign?.Name;
            if (string.IsNullOrWhiteSpace(name))
            {
                name = "";
                foreach (var bucket in buckets)
                {
                    if (bucket.CampaignId == id && bucket.Name.Length > 0)
                    {
                        name = bucket.Name;
                        break;
                    }
                }
            }

            if (name.Length == 0)
                name = id;
            entities.Add(new OpenAiAdsEntity(
                "campaign",
                id,
                null,
                name,
                campaign is null ? "unknown" : NormalizeStatus(campaign.Status),
                campaign?.BiddingType,
                JsonSerializer.Serialize(new Dictionary<string, string?>
                {
                    ["biddingType"] = campaign?.BiddingType,
                })));
        }

        foreach (var id in groupIds)
        {
            adGroups.TryGetValue(id, out var group);
            var name = string.IsNullOrWhiteSpace(group?.Name) ? id : group.Name;
            entities.Add(new OpenAiAdsEntity(
                "adgroup",
                Fit(id, EntityIdLimit, "Grupo"),
                Fit(group?.CampaignId ?? "", EntityIdLimit, "Campanha do grupo") is { Length: > 0 } parent ? parent : null,
                name,
                group is null ? "unknown" : NormalizeStatus(group.Status),
                null,
                JsonSerializer.Serialize(new Dictionary<string, string?>
                {
                    ["campaignId"] = group?.CampaignId,
                })));
        }

        foreach (var id in adIds)
        {
            ads.TryGetValue(id, out var ad);
            var name = string.IsNullOrWhiteSpace(ad?.Name) ? id : ad.Name;
            string? parent = null;
            if (!string.IsNullOrWhiteSpace(ad?.AdGroupId))
                parent = Fit(ad.AdGroupId, EntityIdLimit, "Grupo do anúncio");
            entities.Add(new OpenAiAdsEntity(
                "ad",
                Fit(id, EntityIdLimit, "Anúncio"),
                parent,
                name,
                ad is null ? "unknown" : NormalizeStatus(ad.Status),
                null,
                JsonSerializer.Serialize(new Dictionary<string, string?>
                {
                    ["adGroupId"] = ad?.AdGroupId,
                    ["campaignId"] = ad?.CampaignId,
                })));
        }

        return entities;
    }

    private static void AddDetail(
        bool hourly,
        HashSet<string> requested,
        Dictionary<string, Bucket> delivery,
        OpenAiAdsInsightRow row)
    {
        if (!HasActivity(row) && string.IsNullOrWhiteSpace(row.ReadableTime) && row.StartUnix is null)
            return;

        var date = ResolveDate(row.ReadableTime, requested);
        var hour = hourly ? RequireHour(row) : DailyHour;
        if (!HasActivity(row))
            return;
        if (string.IsNullOrWhiteSpace(row.CampaignId))
            throw new OpenAiAdsIncompleteException("Linha sem campanha.");

        var campaignId = Fit(row.CampaignId, CampaignIdLimit, "Campanha");
        var key = campaignId + "|" + date + "|" + hour.ToString(CultureInfo.InvariantCulture);
        if (!delivery.TryGetValue(key, out var bucket))
        {
            bucket = new Bucket { CampaignId = campaignId, Date = date, Hour = hour, Name = row.CampaignName ?? "" };
            delivery[key] = bucket;
        }

        if (bucket.Name.Length == 0 && !string.IsNullOrWhiteSpace(row.CampaignName))
            bucket.Name = row.CampaignName;
        bucket.Spend += row.Spend;
        bucket.Impressions += row.Impressions;
        bucket.Clicks += row.Clicks;
        bucket.Conversions += row.Conversions;
        if (!hourly)
            bucket.Sales += row.Sales;
        if (!string.IsNullOrWhiteSpace(row.AdGroupId))
            bucket.AdGroupIds.Add(Fit(row.AdGroupId, EntityIdLimit, "Grupo"));
        if (!string.IsNullOrWhiteSpace(row.AdId))
            bucket.AdIds.Add(Fit(row.AdId, EntityIdLimit, "Anúncio"));
    }

    private static void AddAccount(
        bool hourly,
        HashSet<string> requested,
        Dictionary<string, Total> totals,
        OpenAiAdsInsightRow row)
    {
        if (!HasActivity(row) && string.IsNullOrWhiteSpace(row.ReadableTime) && row.StartUnix is null)
            return;

        var date = ResolveDate(row.ReadableTime, requested);
        if (hourly)
            RequireHour(row);
        if (!totals.TryGetValue(date, out var total))
        {
            total = new Total();
            totals[date] = total;
        }

        total.Spend += row.Spend;
        total.Impressions += row.Impressions;
        total.Clicks += row.Clicks;
        if (!hourly)
            total.Sales += row.Sales;
    }

    private static bool HasActivity(OpenAiAdsInsightRow row)
        => row.Spend != 0 || row.Impressions != 0 || row.Clicks != 0 || row.Sales != 0 || row.Conversions != 0;

    private static int RequireHour(OpenAiAdsInsightRow row)
    {
        int? fromText = null;
        var match = WhenPattern().Match(row.ReadableTime?.Trim() ?? "");
        if (match.Success && match.Groups[2].Success)
        {
            if (!int.TryParse(match.Groups[2].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) || parsed is < 0 or > 23)
                throw new OpenAiAdsIncompleteException("Hora ilegível em " + row.ReadableTime + ".");
            fromText = parsed;
        }

        int? fromUnix = row.StartUnix is long unix ? HourOf(unix, row.TimeZone) : null;
        if (fromText is int clock && fromUnix is int unixHour && clock != unixHour)
            throw new OpenAiAdsIncompleteException("Hora ilegível em " + row.ReadableTime + ".");
        if (fromUnix is int resolved)
            return resolved;
        if (fromText is int text)
            return text;
        throw new OpenAiAdsIncompleteException("Hora ilegível em " + (row.ReadableTime ?? "") + ".");
    }

    private static string ResolveDate(string? readable, HashSet<string> requested)
    {
        var raw = readable?.Trim() ?? "";
        var match = WhenPattern().Match(raw);
        if (match.Success)
        {
            var date = match.Groups[1].Value;
            if (!requested.Contains(date))
                throw new OpenAiAdsIncompleteException("Linha fora do período (" + date + ").");
            return date;
        }

        if (requested.Count == 1)
        {
            foreach (var day in requested)
                return day;
        }

        throw new OpenAiAdsIncompleteException("Data ilegível em " + raw + ".");
    }

    private static string Fit(string? id, int max, string label)
    {
        var value = id?.Trim() ?? "";
        if (value.Length > max)
            throw new OpenAiAdsIncompleteException(label + " não cabe (" + value.Length.ToString(CultureInfo.InvariantCulture) + ").");
        return value;
    }

    private static OpenAiAdsInsightRow ReadInsight(JsonElement row)
    {
        var nested = Nested(row);
        var metadata = Child(row, "metadata");
        return new OpenAiAdsInsightRow(
            Text(row, "readable_time") ?? (metadata is JsonElement meta ? Text(meta, "readable_time") : null),
            StartUnix(row, metadata),
            Text(row, "timezone") ?? (metadata is JsonElement zone ? Text(zone, "timezone") : null),
            WholeDecimal(nested, row, "spend"),
            WholeLong(nested, row, "impressions"),
            WholeLong(nested, row, "clicks"),
            FirstDecimal(
                OptionalDecimal(nested, "order_created_attributed_sales"),
                OptionalDecimal(nested, "attributed_sales_amount"),
                OptionalDecimal(nested, "conversion_value"),
                OptionalDecimal(row, "order_created_attributed_sales"),
                OptionalDecimal(row, "attributed_sales_amount"),
                OptionalDecimal(row, "conversion_value")),
            FirstDecimal(OptionalDecimal(nested, "conversions"), OptionalDecimal(row, "conversions")),
            FirstText(IdOf(row, "campaign"), Text(row, "campaign_id")),
            FirstText(NameOf(row, "campaign"), Text(row, "campaign_name")),
            FirstText(IdOf(row, "ad_group"), Text(row, "ad_group_id")),
            FirstText(NameOf(row, "ad_group"), Text(row, "ad_group_name")),
            FirstText(IdOf(row, "ad"), Text(row, "ad_id")),
            FirstText(NameOf(row, "ad"), Text(row, "ad_name")));
    }

    private static OpenAiAdsConversionRow ReadConversion(JsonElement row)
    {
        var nestedCampaign = IdOf(row, "campaign");
        var entity = Text(row, "entity_id");
        var campaignId = FirstText(Text(row, "campaign_id"), nestedCampaign, entity);
        var readable = Text(row, "readable_time") ?? Text(row, "date");
        var eventName = Text(row, "event_name") ?? Text(row, "event_type");
        return new OpenAiAdsConversionRow(
            campaignId,
            readable,
            FirstDecimal(
                OptionalDecimal(row, "conversions"),
                OptionalDecimal(row, "click_through_conversions")),
            FirstDecimal(
                OptionalDecimal(row, "order_created_attributed_sales"),
                OptionalDecimal(row, "attributed_sales_amount"),
                OptionalDecimal(row, "conversion_value"),
                OptionalDecimal(row, "amount")),
            string.IsNullOrWhiteSpace(eventName) ? PurchaseEvent : eventName.Trim());
    }

    private static OpenAiAdsPage<T> ReadList<T>(string json, Func<JsonElement, T?> map)
        where T : class
    {
        using var document = Parse(json);
        var root = document.RootElement;
        var items = new List<T>();
        if (Try(root, "data", out var data) && data.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in data.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                    continue;
                var mapped = map(item);
                if (mapped is not null)
                    items.Add(mapped);
            }
        }

        var hasMore = Try(root, "has_more", out var flag) && flag.ValueKind == JsonValueKind.True;
        var last = Text(root, "last_id");
        return new OpenAiAdsPage<T>(items, hasMore, string.IsNullOrEmpty(last) ? null : last);
    }

    private static JsonDocument Parse(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            throw new OpenAiAdsIncompleteException("Resposta vazia.");
        try
        {
            return JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            throw new OpenAiAdsIncompleteException("Resposta inválida.");
        }
    }

    private static long? StartUnix(JsonElement row, JsonElement? metadata)
    {
        var direct = OptionalLong(row, "start_time");
        if (direct is not null)
            return direct;
        if (metadata is JsonElement meta)
        {
            var nested = OptionalLong(meta, "start_time");
            if (nested is not null)
                return nested;
        }

        var id = Text(row, "id");
        if (string.IsNullOrEmpty(id))
            return null;
        var match = StartInIdPattern().Match(id);
        if (!match.Success)
            return null;
        return long.TryParse(match.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var unix)
            ? unix
            : null;
    }

    private static JsonElement Nested(JsonElement row)
    {
        foreach (var name in new[] { "ad", "ad_group", "campaign", "ad_account" })
        {
            if (Child(row, name) is JsonElement nested && nested.ValueKind == JsonValueKind.Object)
                return nested;
        }

        return row;
    }

    private static string? IdOf(JsonElement row, string name)
        => Child(row, name) is JsonElement nested ? Text(nested, "id") : null;

    private static string? NameOf(JsonElement row, string name)
        => Child(row, name) is JsonElement nested ? Text(nested, "name") : null;

    private static JsonElement? Child(JsonElement element, string name)
        => Try(element, name, out var value) && value.ValueKind is not JsonValueKind.Null and not JsonValueKind.Undefined
            ? value
            : null;

    private static decimal WholeDecimal(JsonElement nested, JsonElement row, string name)
        => FirstDecimal(OptionalDecimal(nested, name), OptionalDecimal(row, name));

    private static long WholeLong(JsonElement nested, JsonElement row, string name)
    {
        var nestedValue = OptionalLong(nested, name);
        if (nestedValue is long whole)
            return whole;
        var top = OptionalLong(row, name);
        return top ?? 0;
    }

    private static decimal FirstDecimal(params decimal?[] values)
    {
        foreach (var value in values)
        {
            if (value is decimal number)
                return number;
        }

        return 0;
    }

    private static string FirstText(params string?[] values)
    {
        foreach (var value in values)
        {
            if (!string.IsNullOrWhiteSpace(value))
                return value.Trim();
        }

        return "";
    }

    private static Dictionary<string, T> Index<T>(IReadOnlyList<T> items, Func<T, string> id)
    {
        var map = new Dictionary<string, T>(StringComparer.Ordinal);
        foreach (var item in items)
        {
            var key = id(item);
            if (!string.IsNullOrWhiteSpace(key) && !map.ContainsKey(key))
                map[key] = item;
        }

        return map;
    }

    private static decimal? Round4(decimal value)
        => decimal.Round(value, 4, MidpointRounding.AwayFromZero);

    private static decimal? Round6(decimal value)
        => decimal.Round(value, 6, MidpointRounding.AwayFromZero);

    private static string ReadMessage(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
            return "";
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            return Text(root, "message") ?? Text(root, "error") ?? "";
        }
        catch (JsonException)
        {
            return body.Length > 180 ? body[..180] : body;
        }
    }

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

    private static decimal? OptionalDecimal(JsonElement element, string name)
    {
        if (!Try(element, name, out var value) || value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return null;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var number))
            return number;
        if (value.ValueKind == JsonValueKind.String
            && decimal.TryParse(value.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed))
            return parsed;
        return null;
    }

    private static long? OptionalLong(JsonElement element, string name)
    {
        if (!Try(element, name, out var value) || value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return null;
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

        return null;
    }

    private static long Truncate(string name, decimal number)
    {
        if (number != decimal.Truncate(number))
            throw new OpenAiAdsIncompleteException("Valor fracionário em " + name + ".");
        return (long)number;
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

    [GeneratedRegex(@"^(\d{4}-\d{2}-\d{2})(?:[T\s](\d{1,2}))?", RegexOptions.CultureInvariant)]
    private static partial Regex WhenPattern();

    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}$", RegexOptions.CultureInvariant)]
    private static partial Regex YmdPattern();

    [GeneratedRegex(@"(?:^|:)start=(\d+)", RegexOptions.CultureInvariant)]
    private static partial Regex StartInIdPattern();

    private sealed record DateRangePayload(string type, string since, string until);

    private sealed class Bucket
    {
        public string CampaignId { get; set; } = "";
        public string Date { get; set; } = "";
        public int Hour { get; set; }
        public string Name { get; set; } = "";
        public decimal Spend { get; set; }
        public long Impressions { get; set; }
        public long Clicks { get; set; }
        public decimal Sales { get; set; }
        public decimal Conversions { get; set; }
        public HashSet<string> AdGroupIds { get; } = new(StringComparer.Ordinal);
        public HashSet<string> AdIds { get; } = new(StringComparer.Ordinal);
    }

    private sealed class Total
    {
        public decimal Spend { get; set; }
        public long Impressions { get; set; }
        public long Clicks { get; set; }
        public decimal Sales { get; set; }
    }

    private sealed class ConversionBucket
    {
        public string CampaignId { get; set; } = "";
        public string Date { get; set; } = "";
        public string Action { get; set; } = "";
        public decimal Conversions { get; set; }
        public decimal Value { get; set; }
    }
}
