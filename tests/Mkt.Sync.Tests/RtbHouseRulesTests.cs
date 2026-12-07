using System.Globalization;
using Mkt.Sync.Core.RtbHouse;

namespace Mkt.Sync.Tests;

public class RtbHouseRulesTests
{
    private static readonly RtbHouseAdvertiserScope Primary = new("adv", "Loja", false);
    private static readonly RtbHouseAdvertiserScope Extra = new("extra", "App", true);

    [Fact]
    public void Daily_blocks_are_seven_days_and_recent_days_stay_partial()
    {
        var days = Enumerable.Range(0, 8)
            .Select(offset => new DateOnly(2026, 1, 1).AddDays(offset).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))
            .ToArray();
        var now = new DateTime(2026, 1, 10, 12, 0, 0, DateTimeKind.Utc);

        var daily = RtbHouseRules.Blocks(days, RtbHouseGranularity.Daily);
        var hourly = RtbHouseRules.Blocks(days, RtbHouseGranularity.Hourly);
        var gapped = RtbHouseRules.Blocks(["2026-01-01", "2026-01-02", "2026-01-04"], RtbHouseGranularity.Daily);

        Assert.Equal(2, daily.Count);
        Assert.Equal(7, daily[0].Count);
        Assert.Equal(["2026-01-08"], daily[1]);
        Assert.Equal(8, hourly.Count);
        Assert.Equal(["2026-01-01", "2026-01-02"], gapped[0]);
        Assert.Equal("partial", RtbHouseRules.CompletionStatus("2026-01-10", now));
        Assert.Equal("partial", RtbHouseRules.CompletionStatus("2026-01-09", now));
        Assert.Equal("complete", RtbHouseRules.CompletionStatus("2026-01-08", now));
    }

    [Fact]
    public void Stats_url_is_utc_and_attributed_and_the_usage_window_is_the_exhausted_one()
    {
        var url = RtbHouseRules.DetailUrl("adv", RtbHouseGranularity.Daily, "2026-01-02", "2026-01-08", null);
        var hourly = RtbHouseRules.DetailUrl("adv", RtbHouseGranularity.Hourly, "2026-01-02", "2026-01-02", "camp");

        Assert.Contains("rtb-stats", url, StringComparison.Ordinal);
        Assert.Contains("groupBy=day-subcampaign-creative", url, StringComparison.Ordinal);
        Assert.Contains("countConvention=ATTRIBUTED", url, StringComparison.Ordinal);
        Assert.Contains("utcOffsetHours=0", url, StringComparison.Ordinal);
        Assert.Contains("campaignCost-impsCount-clicksCount-conversionsCount-conversionsValue", url, StringComparison.Ordinal);
        Assert.DoesNotContain("conversions?", url, StringComparison.Ordinal);
        Assert.Contains("groupBy=hour-subcampaign-creative", hourly, StringComparison.Ordinal);
        Assert.Contains("subcampaigns=camp", hourly, StringComparison.Ordinal);
        Assert.Contains("utcOffsetHours=0", RtbHouseRules.SummaryUrl("adv", "2026-01-02", "2026-01-02"), StringComparison.Ordinal);

        Assert.Equal(60, RtbHouseRules.WindowSeconds("WORKER_TIME-60=10/10"));
        Assert.Equal(3600, RtbHouseRules.WindowSeconds("WORKER_TIME-60=1/10;BQ_TB_BILLED-3600=2/1"));
        Assert.Equal(60, RtbHouseRules.WindowSeconds(null));
        Assert.Equal(60, RtbHouseRules.WindowSeconds("lixo"));
        Assert.Equal(TimeSpan.FromSeconds(75), RtbHouseRules.RateWait("WORKER_TIME-60=10/10"));
        Assert.Equal(TimeSpan.FromSeconds(2), RtbHouseRules.TransientWait(1));
        Assert.Equal(TimeSpan.FromSeconds(8), RtbHouseRules.TransientWait(3));

        Assert.Equal(RtbHouseFailureKind.GroupBy, RtbHouseRules.Classify(400, """{"status":"error","message":"Not all combinations are possible"}""").Kind);
        Assert.Equal(RtbHouseFailureKind.Parameter, RtbHouseRules.Classify(400, """{"status":"error","message":"invalid hash"}""").Kind);
        Assert.Equal(RtbHouseFailureKind.Auth, RtbHouseRules.Classify(401, """{"message":"no"}""").Kind);
        Assert.Equal(RtbHouseFailureKind.Auth, RtbHouseRules.Classify(403, """{"message":"no"}""").Kind);
        Assert.Equal(RtbHouseFailureKind.RateLimit, RtbHouseRules.Classify(429, """{"message":"limit"}""").Kind);
        Assert.Equal(RtbHouseFailureKind.Transient, RtbHouseRules.Classify(503, """{"message":"later"}""").Kind);
        Assert.Equal(RtbHouseFailureKind.None, RtbHouseRules.Classify(200, """{"status":"ok","data":[]}""").Kind);
    }

    [Fact]
    public void Currency_must_be_three_letters_and_the_same_on_every_advertiser()
    {
        Assert.Equal("BRL", RtbHouseRules.RequireCurrency([Info("a", "brl"), Info("b", "BRL")]));
        Assert.Throws<RtbHousePermanentException>(() => RtbHouseRules.RequireCurrency([Info("a", "BR")]));
        Assert.Throws<RtbHousePermanentException>(() => RtbHouseRules.RequireCurrency([Info("a", null)]));
        Assert.Throws<RtbHousePermanentException>(() => RtbHouseRules.RequireCurrency([Info("a", "BRL"), Info("b", "USD")]));
    }

    [Fact]
    public void Extra_ids_are_prefixed_and_an_id_that_does_not_fit_fails()
    {
        Assert.Equal("camp", RtbHouseRules.ScopedId(Primary, "camp"));
        Assert.Equal("extra:camp", RtbHouseRules.ScopedId(Extra, "camp"));
        Assert.Equal("extra:camp:cr", RtbHouseRules.ScopedId(Extra, "camp:cr"));
        var wide = new RtbHouseAdvertiserScope(new string('a', 40), null, true);
        Assert.Throws<RtbHouseIncompleteException>(() => RtbHouseRules.ScopedId(wide, new string('b', 40)));
    }

    [Fact]
    public void A_closed_day_keeps_spend_without_a_creative_and_does_not_invent_an_ad()
    {
        var summary = new[] { Row("2026-01-02", null, null, null, 2m, 10, 1, 1m, 5m) };
        var detail = new[]
        {
            Row("2026-01-02", null, "camp", "cr", 1m, 10, 1, 1m, 5m),
            Row("2026-01-02", null, "camp", null, 1m, 0, 0, 0m, 0m),
        };

        var closed = RtbHouseRules.Close(
            RtbHouseGranularity.Daily,
            ["2026-01-02"],
            Primary,
            "BRL",
            summary,
            detail,
            [new RtbHouseCampaign("camp", "Campanha", "ACTIVE", "PERFORMANCE", ["cr"])],
            [new RtbHouseCreative("cr", "READY", "Banner", null, null, [])]);

        Assert.Equal(["2026-01-02"], closed.ClosedDays);
        Assert.Empty(closed.OpenDays);
        var campaign = Assert.Single(closed.Metrics, metric => metric.EntityLevel == "campaign");
        var ad = Assert.Single(closed.Metrics, metric => metric.EntityLevel == "ad");
        Assert.Equal(2m, campaign.Spend);
        Assert.Equal(10, campaign.Impressions);
        Assert.Equal("camp", campaign.CampaignPlatformId);
        Assert.Equal("", campaign.AdPlatformId);
        Assert.Equal(1m, ad.Spend);
        Assert.Equal("camp:cr", ad.AdPlatformId);
        Assert.Equal("Banner", ad.AdName);
        var conversion = Assert.Single(closed.Conversions);
        Assert.Equal("purchase", conversion.ConversionAction);
        Assert.Equal("primary", conversion.ConversionCategory);
        Assert.Equal("camp", conversion.CampaignPlatformId);
        Assert.Equal(1m, conversion.Conversions);
        Assert.Equal(5m, conversion.ConversionValue);
        Assert.Equal(-1, conversion.Hour);
    }

    [Fact]
    public void Spend_inside_the_tolerance_closes_and_a_count_or_a_wider_gap_does_not()
    {
        var closed = RtbHouseRules.Close(
            RtbHouseGranularity.Daily,
            ["2026-01-02"],
            Primary,
            "BRL",
            [Row("2026-01-02", null, null, null, 10m, 10, 1, 1m, 8m)],
            [Row("2026-01-02", null, "camp", "cr", 10.06m, 10, 1, 1m, 8m)],
            [],
            []);
        Assert.Contains("2026-01-02", closed.ClosedDays);

        var money = RtbHouseRules.Close(
            RtbHouseGranularity.Daily,
            ["2026-01-02"],
            Primary,
            "BRL",
            [Row("2026-01-02", null, null, null, 10m, 10, 1, 1m, 8m)],
            [Row("2026-01-02", null, "camp", "cr", 10.11m, 10, 1, 1m, 8m)],
            [],
            []);
        Assert.Empty(money.ClosedDays);
        Assert.Contains("2026-01-02", money.OpenDays.Keys);

        var counts = RtbHouseRules.Close(
            RtbHouseGranularity.Daily,
            ["2026-01-02"],
            Primary,
            "BRL",
            [Row("2026-01-02", null, null, null, 1m, 10, 1, 1m, 8m)],
            [Row("2026-01-02", null, "camp", "cr", 1m, 9, 1, 1m, 8m)],
            [],
            []);
        Assert.Empty(counts.ClosedDays);
    }

    [Fact]
    public void A_zero_day_closes_empty_and_a_bad_row_does_not_become_hour_zero()
    {
        var empty = RtbHouseRules.Close(
            RtbHouseGranularity.Daily,
            ["2026-01-02"],
            Primary,
            "BRL",
            [],
            [],
            [],
            []);
        Assert.Contains("2026-01-02", empty.ClosedDays);
        Assert.Empty(empty.Metrics);

        var hour = RtbHouseRules.Close(
            RtbHouseGranularity.Hourly,
            ["2026-01-02"],
            Primary,
            "BRL",
            [Row("2026-01-02", null, null, null, 1m, 10, 1, 0m, 0m)],
            [Row("2026-01-02", 0, "camp", "cr", 1m, 10, 1, 0m, 0m)],
            [],
            []);
        Assert.All(hour.Metrics, metric => Assert.Equal(0, metric.Hour));
        Assert.Contains(hour.Metrics, metric => metric.EntityLevel == "campaign");
        Assert.Empty(hour.Conversions);

        Assert.Throws<RtbHouseIncompleteException>(() => RtbHouseRules.Close(
            RtbHouseGranularity.Hourly,
            ["2026-01-02"],
            Primary,
            "BRL",
            [Row("2026-01-02", null, null, null, 1m, 1, 1, 0m, 0m)],
            [Row("2026-01-02", 24, "camp", null, 1m, 1, 1, 0m, 0m)],
            [],
            []));
        Assert.Throws<RtbHouseIncompleteException>(() => RtbHouseRules.Close(
            RtbHouseGranularity.Hourly,
            ["2026-01-02"],
            Primary,
            "BRL",
            [Row("2026-01-02", null, null, null, 1m, 1, 1, 0m, 0m)],
            [Row("2026-01-02", null, "camp", null, 1m, 1, 1, 0m, 0m)],
            [],
            []));
    }

    [Fact]
    public void A_duplicate_a_missing_subcampaign_or_a_stray_day_fails_the_block()
    {
        Assert.Throws<RtbHouseIncompleteException>(() => RtbHouseRules.Close(
            RtbHouseGranularity.Daily,
            ["2026-01-02"],
            Primary,
            "BRL",
            [],
            [
                Row("2026-01-02", null, "camp", "cr", 1m, 1, 1, 0m, 0m),
                Row("2026-01-02", null, "camp", "cr", 1m, 1, 1, 0m, 0m),
            ],
            [],
            []));
        Assert.Throws<RtbHouseIncompleteException>(() => RtbHouseRules.Close(
            RtbHouseGranularity.Daily,
            ["2026-01-02"],
            Primary,
            "BRL",
            [],
            [Row("2026-01-02", null, null, null, 1m, 1, 0, 0m, 0m)],
            [],
            []));
        Assert.Throws<RtbHouseIncompleteException>(() => RtbHouseRules.Close(
            RtbHouseGranularity.Daily,
            ["2026-01-02"],
            Primary,
            "BRL",
            [],
            [Row("2026-01-09", null, "camp", null, 1m, 1, 0, 0m, 0m)],
            [],
            []));
    }

    [Fact]
    public void A_missing_day_in_a_block_asks_for_the_day_again_and_one_open_advertiser_holds_the_store()
    {
        Assert.Throws<RtbHouseCoverageException>(() => RtbHouseRules.Close(
            RtbHouseGranularity.Daily,
            ["2026-01-02", "2026-01-03"],
            Primary,
            "BRL",
            [
                Row("2026-01-02", null, null, null, 1m, 1, 1, 0m, 0m),
                Row("2026-01-03", null, null, null, 1m, 1, 1, 0m, 0m),
            ],
            [Row("2026-01-02", null, "camp", "cr", 1m, 1, 1, 0m, 0m)],
            [],
            []));

        var open = RtbHouseRules.Close(
            RtbHouseGranularity.Daily,
            ["2026-01-02"],
            Extra,
            "BRL",
            [Row("2026-01-02", null, null, null, 9m, 1, 1, 0m, 0m)],
            [Row("2026-01-02", null, "camp", "cr", 1m, 1, 1, 0m, 0m)],
            [],
            []);
        var closed = RtbHouseRules.Close(
            RtbHouseGranularity.Daily,
            ["2026-01-02"],
            Primary,
            "BRL",
            [Row("2026-01-02", null, null, null, 1m, 1, 1, 0m, 0m)],
            [Row("2026-01-02", null, "camp", "cr", 1m, 1, 1, 0m, 0m)],
            [],
            []);
        var merged = RtbHouseRules.Merge(["2026-01-02"], [], [closed, open]);
        Assert.Empty(merged.ValidatedDays);
        Assert.Empty(merged.Metrics);
        Assert.Contains("2026-01-02", merged.OpenDays.Keys);
    }

    [Fact]
    public void Entities_stamp_the_advertiser_and_do_not_drop_a_prefix_that_does_not_fit()
    {
        var entities = RtbHouseRules.BuildEntities(
            Extra,
            [new RtbHouseCampaign("camp", "Campanha", "NEW", "PERFORMANCE", ["cr"])],
            [new RtbHouseCreative("cr", "PAUSED", null, null, "Pack", [new RtbHousePreview("https://cdn.example/a.png", 300, 250)])]);
        var campaign = Assert.Single(entities, entity => entity.EntityType == "campaign");
        var ad = Assert.Single(entities, entity => entity.EntityType == "ad");
        Assert.Equal("extra:camp", campaign.PlatformEntityId);
        Assert.Equal("paused", campaign.Status);
        Assert.Contains("\"advertiserHash\":\"extra\"", campaign.PlatformDataJson, StringComparison.Ordinal);
        Assert.Equal("extra:camp:cr", ad.PlatformEntityId);
        Assert.Equal("extra:camp", ad.ParentPlatformId);
        Assert.Equal("Pack", ad.Name);
        Assert.Contains("https://cdn.example/a.png", ad.PlatformDataJson, StringComparison.Ordinal);

        var wide = new RtbHouseAdvertiserScope(new string('a', 40), null, true);
        Assert.Throws<RtbHouseIncompleteException>(() => RtbHouseRules.BuildEntities(
            wide,
            [new RtbHouseCampaign(new string('b', 40), "Campanha", "ACTIVE", null, [])],
            []));
    }

    private static RtbHouseAdvertiserInfo Info(string hash, string? currency)
        => new(hash, hash, currency);

    private static RtbHouseStatsRow Row(
        string? day,
        int? hour,
        string? subcampaign,
        string? creative,
        decimal cost,
        long impressions,
        long clicks,
        decimal conversions,
        decimal value)
        => new(day, hour, subcampaign, creative, cost, impressions, clicks, conversions, value);
}
