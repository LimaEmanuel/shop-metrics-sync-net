using System.Globalization;
using Mkt.Sync.Core.AppleAds;

namespace Mkt.Sync.Tests;

public class AppleAdsRulesTests
{
    private static readonly DateTime Now = new(2026, 4, 1, 0, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Daily_blocks_are_seven_days_and_hourly_blocks_are_one_day()
    {
        var days = Enumerable.Range(0, 8)
            .Select(offset => new DateOnly(2026, 1, 1).AddDays(offset).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))
            .ToArray();

        var daily = AppleAdsRules.Blocks(days, AppleAdsGranularity.Daily);
        var hourly = AppleAdsRules.Blocks(days.Take(3).ToArray(), AppleAdsGranularity.Hourly);

        Assert.Equal(7, daily[0].Count);
        Assert.Equal(["2026-01-08"], daily[1]);
        Assert.Equal(3, hourly.Count);
        Assert.All(hourly, block => Assert.Single(block));
        Assert.Equal(7, AppleAdsRules.DailyRangeDays);
        Assert.Equal(1, AppleAdsRules.HourlyRangeDays);
        Assert.True(AppleAdsRules.HourlyRangeDays <= AppleAdsRules.HourlySpanDays);
        Assert.Equal(90, AppleAdsRules.DailyLookbackDays);
        Assert.Equal(365, AppleAdsRules.HourlyLookbackDays);
    }

    [Fact]
    public void Lookback_rejects_a_day_outside_the_api_window()
    {
        Assert.Equal(90, AppleAdsRules.DaysBefore("2026-01-01", Now));
        AppleAdsRules.RequireWindow(["2026-01-01"], AppleAdsGranularity.Daily, Now);
        Assert.Throws<AppleAdsLookbackException>(() =>
            AppleAdsRules.RequireWindow(["2025-12-31"], AppleAdsGranularity.Daily, Now));

        var hourlyNow = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        Assert.Equal(365, AppleAdsRules.DaysBefore("2025-01-01", hourlyNow));
        AppleAdsRules.RequireWindow(["2025-01-01"], AppleAdsGranularity.Hourly, hourlyNow);
        Assert.Throws<AppleAdsLookbackException>(() =>
            AppleAdsRules.RequireWindow(["2024-12-31"], AppleAdsGranularity.Hourly, hourlyNow));
    }

    [Fact]
    public void Completion_uses_the_ad_account_timezone()
    {
        var now = new DateTime(2026, 1, 3, 2, 0, 0, DateTimeKind.Utc);
        Assert.Equal("partial", AppleAdsRules.CompletionStatus("2026-01-01", now, "America/Sao_Paulo"));
        Assert.Equal("complete", AppleAdsRules.CompletionStatus("2025-12-31", now, "America/Sao_Paulo"));
    }

    [Fact]
    public void Spend_tolerance_is_one_percent_or_five_cents()
    {
        Assert.False(AppleAdsRules.HasMoneyGap(1.00m, 1.04m));
        Assert.True(AppleAdsRules.HasMoneyGap(1.00m, 1.06m));
        Assert.False(AppleAdsRules.HasMoneyGap(100m, 101m));
        Assert.True(AppleAdsRules.HasMoneyGap(100m, 101.01m));
    }

    [Fact]
    public void A_closed_day_keeps_tap_installs_and_ignores_view_installs()
    {
        var metrics = AppleAdsRules.CloseFamily(
            AppleAdsGranularity.Daily,
            ["2026-01-02"],
            "MXN",
            Report("123", "2026-01-02", null, 10, 2, 1, "1.50"),
            Report("123", "2026-01-02", null, 10, 2, 1, "1.50"));

        var metric = Assert.Single(metrics);
        Assert.Equal("123", metric.CampaignPlatformId);
        Assert.Equal(-1, metric.Hour);
        Assert.Equal("2026-01-02", metric.Date);
        Assert.Equal(2, metric.Clicks);
        Assert.Equal(1, metric.Conversions);
        Assert.Equal(1.50m, metric.Spend);
        Assert.Equal("MXN", metric.Currency);
        Assert.Equal("daily", metric.Granularity);
        Assert.Equal("campaign", metric.EntityLevel);
    }

    [Fact]
    public void An_install_without_a_tap_stays_and_a_spend_gap_does_not_close()
    {
        var metrics = AppleAdsRules.CloseFamily(
            AppleAdsGranularity.Daily,
            ["2026-01-02"],
            "MXN",
            Report("123", "2026-01-02", null, 0, 0, 1, "0.00"),
            Report("123", "2026-01-02", null, 0, 0, 1, "0.00"));
        Assert.Equal(1, Assert.Single(metrics).Conversions);

        Assert.Throws<AppleAdsIncompleteException>(() => AppleAdsRules.CloseFamily(
            AppleAdsGranularity.Daily,
            ["2026-01-02"],
            "MXN",
            Report("123", "2026-01-02", null, 10, 2, 1, "1.50"),
            Report("123", "2026-01-02", null, 10, 2, 1, "10.00")));
    }

    [Fact]
    public void Other_with_numbers_a_bad_id_and_a_bad_hour_do_not_parse()
    {
        Assert.Throws<AppleAdsIncompleteException>(() => AppleAdsRules.ReadReportPage(
            "{\"result\":{\"rows\":[{\"other\":true,\"totalMetrics\":{\"impressions\":1},\"granularMetrics\":[]}]},\"pagination\":{\"totalCount\":1}}"));
        Assert.Throws<AppleAdsIncompleteException>(() => AppleAdsRules.ReadReportPage(
            "{\"result\":{\"rows\":[{\"metadata\":{\"id\":\"1\",\"campaignId\":\"2\",\"name\":\"A\"},\"totalMetrics\":{},\"granularMetrics\":[]}]}}"));
        Assert.Throws<AppleAdsIncompleteException>(() => AppleAdsRules.ReadReportPage(
            "{\"result\":{\"rows\":[{\"metadata\":{\"id\":\"abc\"},\"totalMetrics\":{},\"granularMetrics\":[]}]}}"));
        Assert.Throws<AppleAdsIncompleteException>(() => AppleAdsRules.ReadReportPage(
            "{\"result\":{\"rows\":[{\"metadata\":{\"id\":\"1\"},\"totalMetrics\":{\"impressions\":1.5},\"granularMetrics\":[]}]}}"));

        var quiet = AppleAdsRules.ReadReportPage(
            "{\"result\":{\"rows\":[{\"other\":true,\"totalMetrics\":{\"impressions\":0,\"taps\":0,\"tapInstalls\":0},\"granularMetrics\":[]}]},\"pagination\":{\"totalCount\":1}}");
        Assert.Equal(1, quiet.RawCount);
        Assert.Empty(quiet.Rows);

        Assert.Throws<AppleAdsIncompleteException>(() => AppleAdsRules.CloseFamily(
            AppleAdsGranularity.Hourly,
            ["2026-01-02"],
            "MXN",
            Report("123", "2026-01-02", null, 4, 1, 0, "1.00"),
            Report("123", "2026-01-02", null, 4, 1, 0, "1.00")));
    }

    [Fact]
    public void The_same_campaign_in_both_families_does_not_merge()
    {
        var row = AppleAdsRules.CloseFamily(
            AppleAdsGranularity.Daily,
            ["2026-01-02"],
            "MXN",
            Report("123", "2026-01-02", null, 4, 1, 0, "1.00"),
            Report("123", "2026-01-02", null, 4, 1, 0, "1.00"));
        Assert.Throws<AppleAdsIncompleteException>(() =>
            AppleAdsRules.Merge(["2026-01-02"], [], [row, row]));
    }

    [Fact]
    public void Hourly_rebase_moves_the_hour_and_daily_stays_on_the_ortz_date()
    {
        var hourly = AppleAdsRules.CloseFamily(
            AppleAdsGranularity.Hourly,
            ["2026-01-02"],
            "MXN",
            Report("123", "2026-01-02", 15, 4, 1, 0, "1.00"),
            Report("123", "2026-01-02", 15, 4, 1, 0, "1.00"));
        var moved = Assert.Single(AppleAdsRules.RebaseHourly(hourly, "2026-01-02", "UTC", "America/Sao_Paulo"));
        Assert.Equal("2026-01-02", moved.Date);
        Assert.Equal(12, moved.Hour);

        var early = AppleAdsRules.CloseFamily(
            AppleAdsGranularity.Hourly,
            ["2026-01-02"],
            "MXN",
            Report("123", "2026-01-02", 2, 4, 1, 0, "1.00"),
            Report("123", "2026-01-02", 2, 4, 1, 0, "1.00"));
        Assert.Empty(AppleAdsRules.RebaseHourly(early, "2026-01-02", "UTC", "America/Sao_Paulo"));

        var daily = AppleAdsRules.CloseFamily(
            AppleAdsGranularity.Daily,
            ["2026-01-02"],
            "MXN",
            Report("123", "2026-01-02", null, 4, 1, 0, "1.00"),
            Report("123", "2026-01-02", null, 4, 1, 0, "1.00"));
        Assert.Equal(("2026-01-02", -1), (Assert.Single(daily).Date, Assert.Single(daily).Hour));

        Assert.Throws<AppleAdsIncompleteException>(() => AppleAdsRules.RebaseHourly(
            [hourly[0] with { Date = "2026-03-08", Hour = 2 }],
            "2026-03-08",
            "America/New_York",
            "UTC"));
    }

    [Fact]
    public void A_foreign_currency_fails_and_a_missing_amount_is_zero_in_the_account_currency()
    {
        Assert.Throws<AppleAdsIncompleteException>(() => AppleAdsRules.CloseFamily(
            AppleAdsGranularity.Daily,
            ["2026-01-02"],
            "MXN",
            Report("123", "2026-01-02", null, 4, 1, 0, "1.00", "USD"),
            Report("123", "2026-01-02", null, 4, 1, 0, "1.00", "USD")));

        var metrics = AppleAdsRules.CloseFamily(
            AppleAdsGranularity.Daily,
            ["2026-01-02"],
            "MXN",
            Page(GrainWithoutSpend("123", "2026-01-02", 4)),
            Page(GrainWithoutSpend("123", "2026-01-02", 4)));
        var metric = Assert.Single(metrics);
        Assert.Equal(0m, metric.Spend);
        Assert.Equal("MXN", metric.Currency);
        Assert.Equal(4, metric.Impressions);
    }

    [Fact]
    public void A_deleted_campaign_outside_the_window_is_not_fetched_again()
    {
        var campaigns = new[]
        {
            new AppleAdsCampaign("20", "Apagada", "PAUSED", true, "2025-01-01", "2025-01-02"),
            new AppleAdsCampaign("21", "Aberta", "ENABLED", true, null, null),
        };
        var missing = AppleAdsRules.MissingDeleted(campaigns, new HashSet<string>(), "2026-01-02", "2026-01-02");
        Assert.Equal("21", Assert.Single(missing).Id);
    }

    private static AppleAdsReport Report(
        string id,
        string date,
        int? hour,
        long impressions,
        long taps,
        long installs,
        string spend,
        string currency = "MXN")
        => Page(Grain(id, date, hour, impressions, taps, installs, spend, currency));

    private static AppleAdsReport Page(string row)
        => new(AppleAdsRules.ReadReportPage("{\"result\":{\"rows\":[" + row + "]},\"pagination\":{\"totalCount\":1}}").Rows);

    private static string Grain(
        string id,
        string date,
        int? hour,
        long impressions,
        long taps,
        long installs,
        string spend,
        string currency)
    {
        var hourJson = hour is null ? "" : ",\"hour\":" + hour.Value.ToString(CultureInfo.InvariantCulture);
        var money = "\"localSpend\":{\"amount\":\"" + spend + "\",\"currency\":\"" + currency + "\"}";
        var point = "{\"date\":\"" + date + "\"" + hourJson
            + ",\"impressions\":" + impressions.ToString(CultureInfo.InvariantCulture)
            + ",\"taps\":" + taps.ToString(CultureInfo.InvariantCulture)
            + ",\"tapInstalls\":" + installs.ToString(CultureInfo.InvariantCulture)
            + "," + money + ",\"viewInstalls\":9}";
        return "{\"metadata\":{\"id\":\"" + id + "\",\"name\":\"Campanha\",\"status\":\"ENABLED\"},\"totalMetrics\":{"
            + "\"impressions\":" + impressions.ToString(CultureInfo.InvariantCulture)
            + ",\"taps\":" + taps.ToString(CultureInfo.InvariantCulture)
            + ",\"tapInstalls\":" + installs.ToString(CultureInfo.InvariantCulture)
            + "," + money + ",\"viewInstalls\":9},\"granularMetrics\":[" + point + "]}";
    }

    private static string GrainWithoutSpend(string id, string date, long impressions)
        => "{\"metadata\":{\"id\":\"" + id + "\",\"name\":\"Campanha\"},\"totalMetrics\":{\"impressions\":"
            + impressions.ToString(CultureInfo.InvariantCulture)
            + ",\"taps\":0,\"tapInstalls\":0},\"granularMetrics\":[{\"date\":\"" + date
            + "\",\"impressions\":" + impressions.ToString(CultureInfo.InvariantCulture)
            + ",\"taps\":0,\"tapInstalls\":0}]}";
}
