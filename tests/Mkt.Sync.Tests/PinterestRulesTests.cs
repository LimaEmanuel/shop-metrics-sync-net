using System.Globalization;
using Mkt.Sync.Core.Pinterest;

namespace Mkt.Sync.Tests;

public class PinterestRulesTests
{
    [Fact]
    public void Daily_blocks_are_seven_days_and_the_account_zone_decides_partial()
    {
        var days = Enumerable.Range(0, 8)
            .Select(offset => new DateOnly(2026, 1, 1).AddDays(offset).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))
            .ToArray();
        var utcMorning = new DateTime(2026, 1, 10, 2, 0, 0, DateTimeKind.Utc);

        var daily = PinterestRules.Blocks(days, PinterestGranularity.Daily);
        var hourly = PinterestRules.Blocks(days, PinterestGranularity.Hourly);

        Assert.Equal(7, daily[0].Count);
        Assert.Equal(["2026-01-08"], daily[1]);
        Assert.Equal(8, hourly.Count);
        Assert.Equal("partial", PinterestRules.CompletionStatus("2026-01-09", utcMorning, "America/Sao_Paulo"));
        Assert.Equal("partial", PinterestRules.CompletionStatus("2026-01-08", utcMorning, "America/Sao_Paulo"));
        Assert.Equal("complete", PinterestRules.CompletionStatus("2026-01-07", utcMorning, "America/Sao_Paulo"));
        Assert.Equal("complete", PinterestRules.CompletionStatus("2026-01-08", utcMorning, null));
        Assert.True(PinterestRules.HourlyWindowIncludes("2026-01-02", new DateTime(2026, 1, 10, 0, 0, 0, DateTimeKind.Utc)));
        Assert.False(PinterestRules.HourlyWindowIncludes("2026-01-01", new DateTime(2026, 1, 10, 0, 0, 0, DateTimeKind.Utc)));
        Assert.Equal("AD_ACCOUNT_TIME_ZONE", PinterestRules.ReportingTimezone("America/Sao_Paulo"));
        Assert.Null(PinterestRules.ReportingTimezone("  "));
        Assert.Equal("BRL", PinterestRules.RequireCurrency("brl"));
        Assert.Throws<ArgumentException>(() => PinterestRules.RequireCurrency("US"));
    }

    [Fact]
    public void Analytics_url_pins_attribution_and_omits_timezone_when_the_account_has_none()
    {
        var pinned = Uri.UnescapeDataString(PinterestRules.AnalyticsUrl(new PinterestQuery(
            "12",
            PinterestQueryKind.Campaign,
            "DAY",
            "2026-01-02",
            "2026-01-08",
            PinterestRules.DailyMetricColumns,
            ["9", "10"],
            "AD_ACCOUNT_TIME_ZONE",
            "métricas")));
        var utc = PinterestRules.AnalyticsUrl(new PinterestQuery(
            "12",
            PinterestQueryKind.Account,
            "HOUR",
            "2026-01-02",
            "2026-01-02",
            PinterestRules.HourlyMetricColumns,
            null,
            null,
            "conta"));

        Assert.Contains("/campaigns/analytics?", pinned, StringComparison.Ordinal);
        Assert.Contains("click_window_days=30", pinned, StringComparison.Ordinal);
        Assert.Contains("engagement_window_days=30", pinned, StringComparison.Ordinal);
        Assert.Contains("view_window_days=1", pinned, StringComparison.Ordinal);
        Assert.Contains("conversion_report_time=TIME_OF_AD_ACTION", pinned, StringComparison.Ordinal);
        Assert.Contains("reporting_timezone=AD_ACCOUNT_TIME_ZONE", pinned, StringComparison.Ordinal);
        Assert.Contains("campaign_ids=9,10", pinned, StringComparison.Ordinal);
        Assert.Contains("SPEND_IN_MICRO_DOLLAR", pinned, StringComparison.Ordinal);
        Assert.Contains("/analytics?", utc, StringComparison.Ordinal);
        Assert.DoesNotContain("campaigns/analytics", utc, StringComparison.Ordinal);
        Assert.DoesNotContain("reporting_timezone", utc, StringComparison.Ordinal);
        Assert.DoesNotContain("TOTAL_CHECKOUT", utc, StringComparison.Ordinal);
        Assert.Equal(TimeSpan.FromSeconds(20), PinterestRules.RateWait(5, 1));
        Assert.Equal(TimeSpan.FromSeconds(2), PinterestRules.RateWait(null, 1));
        Assert.Equal(TimeSpan.FromSeconds(4), PinterestRules.RateWait(null, 2));
        Assert.Equal(PinterestFailureKind.Volume, PinterestRules.Classify(400, """{"message":"Please reduce the amount of data"}""").Kind);
        Assert.Equal(PinterestFailureKind.Parameter, PinterestRules.Classify(400, """{"message":"campo"}""").Kind);
        Assert.Equal(PinterestFailureKind.Auth, PinterestRules.Classify(401, """{"message":"token"}""").Kind);
        Assert.Equal(PinterestFailureKind.RateLimit, PinterestRules.Classify(429, """{"message":"slow"}""").Kind);
    }

    [Fact]
    public void Micro_spend_sums_duplicates_and_a_gap_does_not_close_the_day()
    {
        var closed = PinterestRules.Assemble(
            PinterestGranularity.Daily,
            ["2026-01-02"],
            "BRL",
            "1",
            [
                Row("9", "2026-01-02", null, 1_000_000, 6, 1),
                Row("9", "2026-01-02", null, 500_000, 4, 1),
            ],
            [Row("9", "2026-01-02", null, 0, 0, 0, checkout: 2, checkoutMicro: 8_000_000, addToCart: 1, lead: 1)],
            [Total("2026-01-02", 1_500_000, 10, 2)],
            [new PinterestCampaign("9", "Campanha", "ACTIVE", "CONSIDERATION")]);

        var metric = Assert.Single(closed.Slice.Metrics);
        Assert.Equal(1.5m, metric.Spend);
        Assert.Equal(10, metric.Impressions);
        Assert.Equal(8m, metric.ConversionValue);
        Assert.Equal("active", Assert.Single(closed.Slice.Entities).Status);
        Assert.Equal("purchase", Assert.Single(closed.Slice.Conversions, row => row.ConversionAction == "purchase").ConversionAction);
        Assert.Contains("2026-01-02", closed.Slice.ValidatedDays);
        Assert.Empty(closed.OpenDays);

        var gap = PinterestRules.Assemble(
            PinterestGranularity.Daily,
            ["2026-01-02"],
            "BRL",
            "1",
            [Row("9", "2026-01-02", null, 1_000_000, 10, 2)],
            [],
            [Total("2026-01-02", 2_000_000, 10, 2)],
            []);
        Assert.Empty(gap.Slice.ValidatedDays);
        Assert.Contains("não fecha", gap.OpenDays["2026-01-02"], StringComparison.Ordinal);

        var impressions = PinterestRules.Assemble(
            PinterestGranularity.Daily,
            ["2026-01-02"],
            "BRL",
            "1",
            [Row("9", "2026-01-02", null, 1_000_000, 10, 2)],
            [],
            [Total("2026-01-02", 1_000_000, 11, 2)],
            []);
        Assert.Contains("não fecha", impressions.OpenDays["2026-01-02"], StringComparison.Ordinal);

        var stray = Assert.Throws<PinterestIncompleteException>(() => PinterestRules.Assemble(
            PinterestGranularity.Daily,
            ["2026-01-02"],
            "BRL",
            "1",
            [Row("9", "2026-01-03", null, 1_000_000, 10, 2)],
            [],
            [Total("2026-01-02", 1_000_000, 10, 2)],
            []));
        Assert.Contains("fora do período", stray.Message, StringComparison.Ordinal);

        var hour = Assert.Throws<PinterestIncompleteException>(() => PinterestRules.Assemble(
            PinterestGranularity.Hourly,
            ["2026-01-02"],
            "BRL",
            "1",
            [Row("9", "2026-01-02", null, 1_000_000, 10, 2)],
            null,
            [Total("2026-01-02", 1_000_000, 10, 2)],
            []));
        Assert.Contains("Hora ilegível", hour.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Hourly_keeps_the_hour_and_a_closed_empty_day_is_valid()
    {
        var slice = PinterestRules.Assemble(
            PinterestGranularity.Hourly,
            ["2026-01-02"],
            "USD",
            "1",
            [Row("9", "2026-01-02T14", null, 1_000_000, 10, 2, checkout: 4)],
            [Row("9", "2026-01-02", null, 0, 0, 0, checkout: 4)],
            [Total("2026-01-02", 1_000_000, 10, 2)],
            []);
        Assert.Equal(14, Assert.Single(slice.Slice.Metrics).Hour);
        Assert.Empty(slice.Slice.Conversions);
        Assert.Equal("USD", Assert.Single(slice.Slice.Metrics).Currency);

        var empty = PinterestRules.Assemble(
            PinterestGranularity.Daily,
            ["2026-01-02"],
            "BRL",
            "1",
            [],
            [],
            [],
            []);
        Assert.Empty(empty.Slice.Metrics);
        Assert.Contains("2026-01-02", empty.Slice.ValidatedDays);

        var spent = PinterestRules.Assemble(
            PinterestGranularity.Daily,
            ["2026-01-02"],
            "BRL",
            "1",
            [],
            [],
            [Total("2026-01-02", 1_000_000, 0, 0)],
            []);
        Assert.Contains("não fecha", spent.OpenDays["2026-01-02"], StringComparison.Ordinal);

        var profile = PinterestRules.ReadProfile("""{"id":"1","currency":"BRL","time_zone":"America/Sao_Paulo","name":"Loja"}""");
        Assert.Equal("America/Sao_Paulo", profile.TimeZone);
        var page = PinterestRules.ReadCampaignPage("""{"items":[{"id":"9","name":"Campanha","status":"ACTIVE","objective_type":"CONSIDERATION"}],"bookmark":"proxima"}""");
        Assert.Equal("proxima", page.Bookmark);
        Assert.Equal("9", Assert.Single(page.Items).Id);

        var nested = PinterestRules.ReadAnalytics("""{"2026-01-02":[{"CAMPAIGN_ID":"9","SPEND_IN_MICRO_DOLLAR":1000000,"IMPRESSION_1":10,"CLICKTHROUGH_1":2}]}""");
        Assert.Equal("2026-01-02", Assert.Single(nested).Date);
        Assert.Equal(1_000_000, Assert.Single(nested).SpendMicro);
    }

    private static PinterestRawRow Row(
        string campaign,
        string date,
        string? hour,
        long spendMicro,
        long impressions,
        long clicks,
        decimal checkout = 0,
        long checkoutMicro = 0,
        decimal addToCart = 0,
        decimal lead = 0)
        => new(
            campaign,
            date,
            hour,
            "Campanha",
            spendMicro,
            impressions,
            clicks,
            1,
            0,
            0,
            0,
            checkout,
            checkoutMicro,
            addToCart,
            lead,
            0);

    private static PinterestAccountTotal Total(string date, long spendMicro, long impressions, long clicks)
        => new(date, spendMicro, impressions, clicks);
}
