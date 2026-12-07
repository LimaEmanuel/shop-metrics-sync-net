using System.Globalization;
using System.Text.Json;
using Mkt.Sync.Core.Meta;

namespace Mkt.Sync.Tests;

public class MetaRulesTests
{
    [Fact]
    public void Daily_blocks_are_seven_days_and_recent_days_stay_partial()
    {
        var days = Enumerable.Range(0, 8)
            .Select(offset => new DateOnly(2026, 1, 1).AddDays(offset).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))
            .ToArray();
        var now = new DateTime(2026, 1, 10, 12, 0, 0, DateTimeKind.Utc);

        var daily = MetaRules.Blocks(days, MetaGranularity.Daily);
        var hourly = MetaRules.Blocks(days, MetaGranularity.Hourly);
        var gapped = MetaRules.Blocks(["2026-01-01", "2026-01-02", "2026-01-04"], MetaGranularity.Daily);

        Assert.Equal(2, daily.Count);
        Assert.Equal(7, daily[0].Count);
        Assert.Equal(["2026-01-08"], daily[1]);
        Assert.Equal(8, hourly.Count);
        Assert.Equal(["2026-01-01", "2026-01-02"], gapped[0]);
        Assert.Equal("partial", MetaRules.CompletionStatus("2026-01-10", now));
        Assert.Equal("partial", MetaRules.CompletionStatus("2026-01-09", now));
        Assert.Equal("complete", MetaRules.CompletionStatus("2026-01-08", now));
    }

    [Fact]
    public void Rate_wait_uses_the_announced_time_and_backs_off_when_meta_is_silent()
    {
        Assert.Equal(TimeSpan.FromSeconds(60), MetaRules.RateWait(null, null, 1));
        Assert.Equal(TimeSpan.FromSeconds(120), MetaRules.RateWait(null, null, 2));
        Assert.Equal(TimeSpan.FromMinutes(15), MetaRules.RateWait(null, null, 12));
        Assert.Equal(TimeSpan.FromMinutes(2) + MetaRules.Safety, MetaRules.RateWait(TimeSpan.FromMinutes(2), TimeSpan.FromSeconds(10), 1));
        Assert.Equal(TimeSpan.FromSeconds(60) + MetaRules.Safety, MetaRules.RateWait(null, TimeSpan.FromSeconds(30), 1));
    }

    [Fact]
    public void Delivery_keeps_video_quartiles_when_split_onto_a_campaign()
    {
        var query = MetaRules.DeliveryQuery("act_1", MetaGranularity.Daily, "2026-01-02", "2026-01-02", true);
        var child = MetaRules.ForObject(query, "55", "camp");
        var url = MetaRules.InsightsUrl(child);
        var body = MetaRules.AsyncBody(child);

        Assert.Contains("video_p25_watched_actions", url, StringComparison.Ordinal);
        Assert.Contains("video_p50_watched_actions", url, StringComparison.Ordinal);
        Assert.Contains("video_p75_watched_actions", url, StringComparison.Ordinal);
        Assert.Contains("video_p100_watched_actions", url, StringComparison.Ordinal);
        Assert.Contains("/55/insights", url, StringComparison.Ordinal);
        Assert.Contains("GREATER_THAN", url, StringComparison.Ordinal);
        Assert.DoesNotContain("access_token", url, StringComparison.Ordinal);
        Assert.Contains("video_p25_watched_actions", body, StringComparison.Ordinal);
        Assert.DoesNotContain("GREATER_THAN", MetaRules.InsightsUrl(query with { ActivityFilter = false }), StringComparison.Ordinal);
    }

    [Fact]
    public void Usage_header_and_rate_limit_codes_are_not_data()
    {
        var usage = MetaRules.ReadUsage("""
            {"99":[{"type":"ads_insights","call_count":10,"total_cputime":80,"total_time":20,"estimated_time_to_regain_access":2}]}
            """);
        Assert.Equal(80, usage.WorstPct);
        Assert.Equal(TimeSpan.FromMinutes(2), usage.Regain);
        Assert.Equal(MetaFailureKind.RateLimit, MetaRules.Classify(400, """{"error":{"code":80004,"message":"limit"}}""").Kind);
        Assert.Equal(MetaFailureKind.RateLimit, MetaRules.Classify(403, """{"error":{"code":4,"is_transient":true,"message":"app"}}""").Kind);
        Assert.Equal(MetaFailureKind.Volume, MetaRules.Classify(500, """{"error":{"message":"Please reduce the amount of data","code":1}}""").Kind);
        Assert.Equal(MetaFailureKind.Auth, MetaRules.Classify(400, """{"error":{"code":190,"message":"expired"}}""").Kind);
        Assert.Equal(MetaFailureKind.Permission, MetaRules.Classify(403, """{"error":{"code":10,"message":"permission"}}""").Kind);
        Assert.Equal(MetaFailureKind.Field, MetaRules.Classify(400, """{"error":{"code":100,"message":"nonexisting field (preview)"}}""").Kind);
        Assert.Equal(MetaFailureKind.None, MetaRules.Classify(200, """{"data":[]}""").Kind);
    }

    [Fact]
    public void Omni_purchase_wins_and_a_spend_gap_or_missing_entity_does_not_assemble()
    {
        var row = Row("""
            {"date_start":"2026-01-02","campaign_id":"9","campaign_name":"C","adset_id":"8","adset_name":"S","ad_id":"7","ad_name":"A",
             "impressions":"10","reach":"4","frequency":"2.5","clicks":"2","inline_link_clicks":"1","spend":"1.00",
             "actions":[{"action_type":"offsite_conversion.fb_pixel_purchase","value":"9"},{"action_type":"omni_purchase","value":"2"},{"action_type":"link_click","value":"3"}],
             "action_values":[{"action_type":"omni_purchase","value":"8"}]}
            """);
        var draft = Draft("act_1", [row], Spend("2026-01-02", 1m), campaigns: true, adSets: true, ads: true, thru: new Dictionary<string, long>());
        var slice = MetaRules.Assemble(MetaGranularity.Daily, ["2026-01-02"], [draft]);
        var metric = Assert.Single(slice.Metrics);
        Assert.Equal(2m, metric.Conversions);
        Assert.Equal(8m, metric.ConversionValue);
        Assert.Equal("primary", Assert.Single(slice.Conversions, conversion => conversion.ConversionAction == "omni_purchase").ConversionCategory);
        Assert.Equal("secondary", Assert.Single(slice.Conversions, conversion => conversion.ConversionAction == "link_click").ConversionCategory);
        Assert.Contains("\"adAccountId\":\"1\"", slice.Entities.Single(entity => entity.EntityType == "campaign").PlatformDataJson, StringComparison.Ordinal);
        Assert.Contains("CLICK_THROUGH", slice.Entities.Single(entity => entity.EntityType == "adgroup").PlatformDataJson, StringComparison.Ordinal);
        Assert.Contains("2026-01-02", slice.ValidatedDays);

        var gap = Draft("act_1", [row], Spend("2026-01-02", 10m), campaigns: true, adSets: true, ads: true, thru: new Dictionary<string, long>());
        var error = Assert.Throws<MetaIncompleteException>(() => MetaRules.Assemble(MetaGranularity.Daily, ["2026-01-02"], [gap]));
        Assert.Contains("não fecha", error.Message, StringComparison.Ordinal);

        var missing = Draft("act_1", [row], Spend("2026-01-02", 1m), campaigns: false, adSets: true, ads: true, thru: new Dictionary<string, long>());
        Assert.Throws<MetaIncompleteException>(() => MetaRules.Assemble(MetaGranularity.Daily, ["2026-01-02"], [missing]));
    }

    [Fact]
    public void Hourly_without_actions_or_video_without_thruplay_is_incomplete()
    {
        var row = Row("""
            {"date_start":"2026-01-02","campaign_id":"9","campaign_name":"C","impressions":"10","spend":"1.00",
             "hourly_stats_aggregated_by_advertiser_time_zone":"14:00:00 - 14:59:59"}
            """);
        var open = Draft("act_1", [row], Spend("2026-01-02", 1m), campaigns: true, adSets: false, ads: false, thru: null, actions: false);
        Assert.Throws<MetaIncompleteException>(() => MetaRules.Assemble(MetaGranularity.Hourly, ["2026-01-02"], [open]));

        var closed = Draft("act_1", [row], Spend("2026-01-02", 1m), campaigns: true, adSets: false, ads: false, thru: null, actions: true);
        var slice = MetaRules.Assemble(MetaGranularity.Hourly, ["2026-01-02"], [closed]);
        Assert.Equal(14, Assert.Single(slice.Metrics).Hour);

        var video = Row("""
            {"date_start":"2026-01-02","campaign_id":"9","adset_id":"8","ad_id":"7","impressions":"10","spend":"1.00",
             "video_p25_watched_actions":[{"value":"4"}]}
            """);
        var noThru = Draft("act_1", [video], Spend("2026-01-02", 1m), campaigns: true, adSets: true, ads: true, thru: null);
        Assert.Throws<MetaIncompleteException>(() => MetaRules.Assemble(MetaGranularity.Daily, ["2026-01-02"], [noThru]));
    }

    [Fact]
    public void Empty_validated_day_is_closed_and_a_deleted_id_is_accepted()
    {
        var empty = Draft("act_1", [], Spend("2026-01-02", 0m), campaigns: false, adSets: false, ads: false, thru: new Dictionary<string, long>());
        var slice = MetaRules.Assemble(MetaGranularity.Daily, ["2026-01-02"], [empty]);
        Assert.Empty(slice.Metrics);
        Assert.Contains("2026-01-02", slice.ValidatedDays);

        var row = Row("""
            {"date_start":"2026-01-02","campaign_id":"9","adset_id":"8","ad_id":"7","impressions":"1","spend":"1.00"}
            """);
        var gone = Draft("act_1", [row], Spend("2026-01-02", 1m), campaigns: false, adSets: false, ads: false, thru: new Dictionary<string, long>());
        gone = gone with { PermanentMisses = new HashSet<string>(["9", "8", "7"], StringComparer.Ordinal) };
        var accepted = MetaRules.Assemble(MetaGranularity.Daily, ["2026-01-02"], [gone]);
        Assert.Equal("unknown", accepted.Entities.Single(entity => entity.PlatformEntityId == "7").Status);
    }

    [Fact]
    public void Creative_keeps_copy_and_a_renderable_image()
    {
        var creative = MetaRules.ReadCreative("7", Row("""
            {"preview_shareable_link":"https://facebook.com/share/1","creative":{"title":"Olá","body":"Mundo","thumbnail_url":"https://scontent.example/a.jpg","effective_object_story_id":"10_20"}}
            """));
        Assert.NotNull(creative);
        Assert.Equal("Olá\nMundo", creative.AdCopy);
        Assert.Equal("https://scontent.example/a.jpg", creative.CreativeUrl);
        Assert.Equal("https://www.facebook.com/10/posts/20", creative.PreviewUrl);
        Assert.True(creative.CommentPreviewResolved);
    }

    [Fact]
    public void Batch_error_splits_permanent_ids_from_rate_limit_ids()
    {
        var found = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        var permanent = new HashSet<string>(StringComparer.Ordinal);
        var retry = new HashSet<string>(StringComparer.Ordinal);
        MetaRules.ReadBatch(Row("""
            {"9":{"id":"9","name":"C"},"8":{"error":{"message":"gone","code":100}},"7":{"error":{"message":"limit","code":4}}}
            """), found, permanent, retry);
        Assert.True(found.ContainsKey("9"));
        Assert.Contains("8", permanent);
        Assert.Contains("7", retry);
    }

    private static MetaAccountDraft Draft(
        string act,
        IReadOnlyList<JsonElement> insights,
        IReadOnlyDictionary<string, decimal> spend,
        bool campaigns,
        bool adSets,
        bool ads,
        IReadOnlyDictionary<string, long>? thru,
        bool actions = true)
        => new(
            act,
            insights,
            campaigns ? new Dictionary<string, JsonElement>(StringComparer.Ordinal) { ["9"] = Row("""{"id":"9","name":"Campanha","status":"ACTIVE","objective":"OUTCOME_SALES"}""") } : new Dictionary<string, JsonElement>(),
            adSets ? new Dictionary<string, JsonElement>(StringComparer.Ordinal) { ["8"] = Row("""{"id":"8","name":"Conjunto","status":"PAUSED","campaign_id":"9"}""") } : new Dictionary<string, JsonElement>(),
            ads ? new Dictionary<string, JsonElement>(StringComparer.Ordinal) { ["7"] = Row("""{"id":"7","name":"Anúncio","status":"ACTIVE","adset_id":"8"}""") } : new Dictionary<string, JsonElement>(),
            spend,
            actions,
            adSets,
            thru,
            new HashSet<string>(StringComparer.Ordinal));

    private static Dictionary<string, decimal> Spend(string day, decimal value)
        => new(StringComparer.Ordinal) { [day] = value };

    private static JsonElement Row(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }
}
