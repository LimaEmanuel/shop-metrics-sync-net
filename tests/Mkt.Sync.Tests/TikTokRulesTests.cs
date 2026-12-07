using System.Globalization;
using Mkt.Sync.Core.TikTok;

namespace Mkt.Sync.Tests;

public class TikTokRulesTests
{
    [Fact]
    public void Daily_blocks_are_seven_days_and_recent_days_stay_partial()
    {
        var days = Enumerable.Range(0, 8)
            .Select(offset => new DateOnly(2026, 1, 1).AddDays(offset).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))
            .ToArray();
        var now = new DateTime(2026, 1, 10, 12, 0, 0, DateTimeKind.Utc);

        var daily = TikTokRules.Blocks(days, TikTokGranularity.Daily);
        var hourly = TikTokRules.Blocks(days, TikTokGranularity.Hourly);
        var gapped = TikTokRules.Blocks(["2026-01-01", "2026-01-02", "2026-01-04"], TikTokGranularity.Daily);

        Assert.Equal(2, daily.Count);
        Assert.Equal(7, daily[0].Count);
        Assert.Equal(["2026-01-08"], daily[1]);
        Assert.Equal(8, hourly.Count);
        Assert.Equal(["2026-01-01", "2026-01-02"], gapped[0]);
        Assert.Equal("partial", TikTokRules.CompletionStatus("2026-01-10", now));
        Assert.Equal("partial", TikTokRules.CompletionStatus("2026-01-09", now));
        Assert.Equal("complete", TikTokRules.CompletionStatus("2026-01-08", now));
    }

    [Fact]
    public void Rate_wait_holds_the_app_for_five_minutes_and_the_advertiser_for_one()
    {
        Assert.Equal(TimeSpan.FromMinutes(5) + TikTokRules.Safety, TikTokRules.RateWait(40100, 1));
        Assert.Equal(TimeSpan.FromMinutes(5) + TikTokRules.Safety, TikTokRules.RateWait(40016, 2));
        Assert.Equal(TimeSpan.FromSeconds(60) + TikTokRules.Safety, TikTokRules.RateWait(40133, 1));
        Assert.Equal(TimeSpan.FromSeconds(2), TikTokRules.RateWait(50000, 1));
        Assert.Equal(TimeSpan.FromSeconds(4), TikTokRules.RateWait(50002, 2));
    }

    [Fact]
    public void Report_asks_for_every_campaign_and_never_the_chunk_mode()
    {
        var url = Uri.UnescapeDataString(TikTokRules.ReportUrl(
            TikTokRules.CampaignMetricsQuery("12", TikTokGranularity.Daily, "2026-01-02", "2026-01-08", ["9"]),
            1,
            true));
        var second = TikTokRules.ReportUrl(
            TikTokRules.CampaignMetricsQuery("12", TikTokGranularity.Daily, "2026-01-02", "2026-01-02", null),
            2,
            false);

        Assert.Contains("STATUS_ALL", url, StringComparison.Ordinal);
        Assert.Contains("campaign_ids", url, StringComparison.Ordinal);
        Assert.Contains("video_views_p25", url, StringComparison.Ordinal);
        Assert.Contains("enable_total_metrics=true", url, StringComparison.Ordinal);
        Assert.DoesNotContain("query_mode", url, StringComparison.Ordinal);
        Assert.DoesNotContain("enable_total_metrics", second, StringComparison.Ordinal);
        Assert.Equal(TikTokFailureKind.Parameter, TikTokRules.Classify(200, """{"code":40002,"message":"campo"}""", null).Kind);
        Assert.Equal(TikTokFailureKind.RateLimit, TikTokRules.Classify(200, """{"code":40100,"message":"limit"}""", null).Kind);
        Assert.Equal(TikTokFailureKind.Auth, TikTokRules.Classify(200, """{"code":40105,"message":"token"}""", null).Kind);
        Assert.Equal(TikTokFailureKind.Volume, TikTokRules.Classify(200, """{"code":0,"message":"OK"}""", "only the top 20k").Kind);
        Assert.Equal(TikTokFailureKind.Volume, TikTokRules.Classify(200, """{"code":40067,"message":"too large"}""", null).Kind);
        Assert.Equal(TikTokFailureKind.Transient, TikTokRules.Classify(200, """{"code":50002,"message":"later"}""", null).Kind);
        Assert.Equal(TikTokFailureKind.Incomplete, TikTokRules.Classify(200, """{"code":20001,"message":"partial"}""", null).Kind);
    }

    [Fact]
    public void Website_purchase_prefers_the_pixel_and_a_bad_hour_or_spend_gap_does_not_close()
    {
        Assert.Equal(8m, TikTokRules.WebsitePurchaseValue(new Dictionary<string, string>
        {
            ["total_complete_payment_rate"] = "8",
            ["total_purchase_value"] = "99",
        }));
        Assert.Equal(8m, TikTokRules.WebsitePurchaseValue(new Dictionary<string, string>
        {
            ["value_per_complete_payment"] = "4",
            ["complete_payment"] = "2",
        }));
        Assert.Equal(3m, TikTokRules.WebsitePurchaseValue(new Dictionary<string, string>
        {
            ["total_purchase_value"] = "3",
        }));
        Assert.Equal("active", TikTokRules.NormalizeStatus("ENABLE"));

        var closed = TikTokRules.Assemble(
            TikTokGranularity.Daily,
            ["2026-01-02"],
            "BRL",
            "1",
            Report(1m, Metric("9", "stat_time_day", "2026-01-02 00:00:00", "1.00", "10", "2")),
            Report(null, Conversion("9", "2026-01-02 00:00:00", cart: "1", checkout: "1", purchase: "2", rate: "8")),
            new Dictionary<string, decimal> { ["2026-01-02"] = 1m },
            [new TikTokCampaign("9", "Campanha", "ENABLE", "TRAFFIC")]);
        var metric = Assert.Single(closed.Metrics);
        Assert.Equal(8m, metric.ConversionValue);
        Assert.Equal("active", Assert.Single(closed.Entities).Status);
        Assert.Equal("purchase", Assert.Single(closed.Conversions, row => row.ConversionCategory == "primary").ConversionAction);
        Assert.Equal(3, closed.Conversions.Count);
        Assert.Contains("2026-01-02", closed.ValidatedDays);

        var gap = Assert.Throws<TikTokIncompleteException>(() => TikTokRules.Assemble(
            TikTokGranularity.Daily,
            ["2026-01-02"],
            "BRL",
            "1",
            Report(1m, Metric("9", "stat_time_day", "2026-01-02 00:00:00", "1.00", "10", "2")),
            Report(null),
            new Dictionary<string, decimal> { ["2026-01-02"] = 10m },
            []));
        Assert.Contains("não fecha", gap.Message, StringComparison.Ordinal);

        var hour = Assert.Throws<TikTokIncompleteException>(() => TikTokRules.Assemble(
            TikTokGranularity.Hourly,
            ["2026-01-02"],
            "BRL",
            "1",
            Report(1m, Metric("9", "stat_time_hour", "ontem", "1.00", "10", "2")),
            null,
            new Dictionary<string, decimal> { ["2026-01-02"] = 1m },
            []));
        Assert.Contains("Hora ilegível", hour.Message, StringComparison.Ordinal);

        var outside = Assert.Throws<TikTokIncompleteException>(() => TikTokRules.Assemble(
            TikTokGranularity.Daily,
            ["2026-01-02"],
            "BRL",
            "1",
            Report(1m, Metric("9", "stat_time_day", "2026-01-03 00:00:00", "1.00", "10", "2")),
            Report(null),
            new Dictionary<string, decimal> { ["2026-01-02"] = 1m },
            []));
        Assert.Contains("fora do período", outside.Message, StringComparison.Ordinal);

        var duplicate = Assert.Throws<TikTokIncompleteException>(() => TikTokRules.Assemble(
            TikTokGranularity.Daily,
            ["2026-01-02"],
            "BRL",
            "1",
            Report(2m, Metric("9", "stat_time_day", "2026-01-02 00:00:00", "1.00", "10", "2"), Metric("9", "stat_time_day", "2026-01-02 00:00:00", "1.00", "10", "2")),
            Report(null),
            new Dictionary<string, decimal> { ["2026-01-02"] = 2m },
            []));
        Assert.Contains("repetida", duplicate.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Hourly_keeps_the_hour_and_a_closed_empty_day_is_valid()
    {
        var slice = TikTokRules.Assemble(
            TikTokGranularity.Hourly,
            ["2026-01-02"],
            "usd",
            "1",
            Report(1m, Metric("9", "stat_time_hour", "2026-01-02 14:00:00", "1.00", "10", "2")),
            null,
            new Dictionary<string, decimal> { ["2026-01-02"] = 1m },
            []);
        Assert.Equal(14, Assert.Single(slice.Metrics).Hour);
        Assert.Equal("USD", Assert.Single(slice.Metrics).Currency);
        Assert.Empty(slice.Conversions);

        var empty = TikTokRules.Assemble(
            TikTokGranularity.Daily,
            ["2026-01-02"],
            "",
            "1",
            Report(0m),
            Report(null),
            new Dictionary<string, decimal>(),
            []);
        Assert.Empty(empty.Metrics);
        Assert.Contains("2026-01-02", empty.ValidatedDays);

        var open = new TikTokReport([MetricRow("9", "stat_time_day", "2026-01-02 00:00:00", "1.00", "1", "1")], 1m, 2, false);
        Assert.Throws<TikTokIncompleteException>(() => TikTokRules.RequireClosed(open, checkSpend: true));
        Assert.Throws<TikTokVolumeException>(() => TikTokRules.RequireClosed(open with { Truncated = true, TotalNumber = 1 }, checkSpend: false));
    }

    private static TikTokReport Report(decimal? total, params TikTokRawRow[] rows)
        => new(rows, total, rows.Length, false);

    private static TikTokRawRow Metric(string campaign, string field, string stat, string spend, string impressions, string clicks)
        => MetricRow(campaign, field, stat, spend, impressions, clicks);

    private static TikTokRawRow MetricRow(string campaign, string field, string stat, string spend, string impressions, string clicks)
    {
        var metrics = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["campaign_name"] = "Campanha",
            ["spend"] = spend,
            ["impressions"] = impressions,
            ["clicks"] = clicks,
            ["conversion"] = "1",
            ["complete_payment"] = "1",
            ["total_complete_payment_rate"] = "8",
            ["total_purchase_value"] = "99",
        };
        return new TikTokRawRow(campaign, stat, metrics);
    }

    private static TikTokRawRow Conversion(string campaign, string stat, string cart, string checkout, string purchase, string rate)
        => new(
            campaign,
            stat,
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["web_event_add_to_cart"] = cart,
                ["initiate_checkout"] = checkout,
                ["complete_payment"] = purchase,
                ["total_complete_payment_rate"] = rate,
            });
}
