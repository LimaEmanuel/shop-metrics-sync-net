using System.Globalization;
using System.Text.Json;
using Mkt.Sync.Core.GoogleAds;

namespace Mkt.Sync.Tests;

public class GoogleAdsRulesTests
{
    [Fact]
    public void Daily_blocks_are_seven_days_and_hourly_blocks_are_one()
    {
        var days = Enumerable.Range(0, 8)
            .Select(offset => new DateOnly(2026, 1, 1).AddDays(offset).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))
            .ToArray();

        var daily = GoogleAdsRules.Blocks(days, GoogleAdsGranularity.Daily);
        var hourly = GoogleAdsRules.Blocks(days, GoogleAdsGranularity.Hourly);
        var gapped = GoogleAdsRules.Blocks(["2026-01-01", "2026-01-02", "2026-01-04"], GoogleAdsGranularity.Daily);

        Assert.Equal(2, daily.Count);
        Assert.Equal(7, daily[0].Count);
        Assert.Equal(["2026-01-08"], daily[1]);
        Assert.Equal(8, hourly.Count);
        Assert.Equal(2, gapped.Count);
        Assert.Equal(["2026-01-01", "2026-01-02"], gapped[0]);
        Assert.False(GoogleAdsRules.Fits(1997, GoogleAdsRules.QueriesPerBlock));
        Assert.True(GoogleAdsRules.Fits(1996, GoogleAdsRules.QueriesPerBlock));
    }

    [Fact]
    public void Queries_use_a_date_range_and_hourly_skips_the_ad()
    {
        var daily = GoogleAdsRules.Queries(GoogleAdsGranularity.Daily, "2026-01-01", "2026-01-07");
        var hourly = GoogleAdsRules.Queries(GoogleAdsGranularity.Hourly, "2026-01-02", "2026-01-02");

        Assert.Equal(4, daily.Count);
        Assert.Contains("FROM ad_group_ad", daily[0].Text, StringComparison.Ordinal);
        Assert.Contains("BETWEEN '20260101' AND '20260107'", daily[0].Text, StringComparison.Ordinal);
        Assert.Contains("video_quartile_p25_rate", daily[0].Text, StringComparison.Ordinal);
        Assert.Contains("FROM ad_group", hourly[0].Text, StringComparison.Ordinal);
        Assert.Contains("segments.hour", hourly[0].Text, StringComparison.Ordinal);
        Assert.DoesNotContain("ad_group_ad", hourly[0].Text, StringComparison.Ordinal);
        Assert.DoesNotContain("video_trueview_views", hourly[1].Text, StringComparison.Ordinal);
        Assert.Contains("video_trueview_views", daily[1].Text, StringComparison.Ordinal);
        Assert.Contains("FROM customer", daily[3].Text, StringComparison.Ordinal);
    }

    [Fact]
    public void Covered_campaign_is_not_duplicated_and_pmax_stays_at_campaign_level()
    {
        var slice = GoogleAdsRules.Assemble(
            GoogleAdsGranularity.Daily,
            ["2026-01-02"],
            [
                Row("""
                    {"campaign":{"id":"1","name":"Busca","status":"ENABLED","advertisingChannelType":"SEARCH"},
                     "adGroup":{"id":"10","name":"Grupo","status":"PAUSED"},
                     "adGroupAd":{"status":"ENABLED","ad":{"id":"100","name":"Anuncio"}},
                     "metrics":{"impressions":"10","clicks":"0","costMicros":"1500000","conversions":0,"conversionsValue":0,"interactions":"1","videoQuartileP25Rate":0.5},
                     "segments":{"date":"2026-01-02"}}
                    """),
            ],
            [
                Row("""
                    {"campaign":{"id":"1","name":"Busca","status":"ENABLED","advertisingChannelType":"SEARCH"},
                     "metrics":{"impressions":"10","clicks":"0","cost_micros":"1500000"},
                     "segments":{"date":"2026-01-02"}}
                    """),
                Row("""
                    {"campaign":{"id":"2","name":"PMax","status":"ENABLED","advertisingChannelType":"PERFORMANCE_MAX","advertisingChannelSubType":"UNSPECIFIED"},
                     "metrics":{"impressions":"4","clicks":"1","costMicros":"2000000","conversions":1,"conversionsValue":8,"interactions":"1","videoTrueviewViews":"3"},
                     "segments":{"date":"20260102"}}
                    """),
            ],
            [
                Row("""
                    {"campaign":{"id":"2"},"metrics":{"conversions":2,"conversionsValue":8},
                     "segments":{"date":"2026-01-02","conversionActionName":"Compra","conversionActionCategory":"PURCHASE"}}
                    """),
                Row("""
                    {"campaign":{"id":"2"},"metrics":{"conversions":1,"conversionsValue":0},
                     "segments":{"date":"2026-01-02","conversionActionCategory":"ADD_TO_CART"}}
                    """),
                Row("""
                    {"campaign":{"id":"1"},"metrics":{"conversions":1,"conversionsValue":0},
                     "segments":{"date":"2026-01-02","conversionActionCategory":"PAGE_VIEW"}}
                    """),
            ],
            [Row("""{"segments":{"date":"2026-01-02"},"metrics":{"costMicros":"3500000"}}""")]);

        Assert.Equal(2, slice.Metrics.Count);
        var ad = Assert.Single(slice.Metrics, metric => metric.EntityLevel == "ad");
        var campaign = Assert.Single(slice.Metrics, metric => metric.EntityLevel == "campaign");
        Assert.Equal("1", ad.CampaignPlatformId);
        Assert.Equal("10", ad.AdGroupPlatformId);
        Assert.Equal("100", ad.AdPlatformId);
        Assert.Equal(-1, ad.Hour);
        Assert.Equal(1.5m, ad.Spend);
        Assert.Equal(5, ad.VideoP25);
        Assert.Null(ad.Cpc);
        Assert.Equal(150m, ad.Cpm);
        Assert.Equal(0m, ad.Ctr);
        Assert.Equal("paused", slice.Entities.Single(entity => entity.EntityType == "adgroup").Status);
        Assert.Equal("2", campaign.CampaignPlatformId);
        Assert.Equal(0, campaign.VideoP25);
        Assert.Equal(3, campaign.VideoViews);
        Assert.Equal(2m, campaign.Cpc);
        Assert.Equal(4m, campaign.Roas);
        Assert.DoesNotContain(slice.Entities, entity => entity.PlatformEntityId == "2" && entity.PlatformDataJson is not null);
        Assert.Equal(["funnel", "funnel", "primary"], slice.Conversions.Select(conversion => conversion.ConversionCategory).ToArray());
        Assert.Equal("unknown", slice.Conversions[1].ConversionAction);
        Assert.Equal(2m / 2m, slice.Conversions[0].CostPerConversion);
        // O controle agora é por dia, e o dia fecha.
        Assert.Contains("2026-01-02", slice.ValidatedDays);
        Assert.Equal(3.5m, slice.ControlFor("2026-01-02")!.ControlSpend);
    }

    [Fact]
    public void Hourly_rolls_ad_groups_up_and_drops_an_invalid_hour()
    {
        var slice = GoogleAdsRules.Assemble(
            GoogleAdsGranularity.Hourly,
            ["2026-01-02"],
            [
                Row("""
                    {"campaign":{"id":"9","name":"Hora","status":"ENABLED","advertisingChannelType":"SEARCH"},
                     "metrics":{"impressions":"10","clicks":"1","costMicros":"1000000","conversions":1,"conversionsValue":2,"interactions":"3"},
                     "segments":{"date":"2026-01-02","hour":3}}
                    """),
                Row("""
                    {"campaign":{"id":"9","name":"Hora","status":"ENABLED","advertisingChannelType":"SEARCH"},
                     "metrics":{"impressions":"5","clicks":"0","costMicros":"500000","conversions":0,"conversionsValue":0,"interactions":"1"},
                     "segments":{"date":"2026-01-02","hour":"3"}}
                    """),
                Row("""
                    {"campaign":{"id":"9","name":"Hora","status":"ENABLED","advertisingChannelType":"SEARCH"},
                     "metrics":{"impressions":"1","clicks":"1","costMicros":"1"},
                     "segments":{"date":"2026-01-02","hour":30}}
                    """),
            ],
            [
                Row("""
                    {"campaign":{"id":"9","name":"Hora","status":"ENABLED","advertisingChannelType":"SEARCH"},
                     "metrics":{"impressions":"99","clicks":"9","costMicros":"9000000"},
                     "segments":{"date":"2026-01-02","hour":3}}
                    """),
                Row("""
                    {"campaign":{"id":"8","name":"App","status":"ENABLED","advertisingChannelType":"MULTI_CHANNEL","advertisingChannelSubType":"APP_CAMPAIGN","appCampaignSetting":{"biddingStrategyGoalType":"OPTIMIZE_IN_APP_CONVERSIONS_TARGET_INSTALL_COST"}},
                     "metrics":{"impressions":"2","clicks":"1","costMicros":"1000000","videoQuartileP25Rate":1},
                     "segments":{"date":{"year":2026,"month":1,"day":2},"hour":4}}
                    """),
            ],
            [
                Row("""
                    {"campaign":{"id":"8"},"metrics":{"conversions":1,"conversionsValue":0},
                     "segments":{"date":"2026-01-02","hour":-1,"conversionActionCategory":"PURCHASE","conversionActionName":"Compra"}}
                    """),
            ],
            [Row("""{"segments":{"date":"2026-01-02"},"metrics":{"costMicros":"2500000"}}""")]);

        Assert.Equal(2, slice.Metrics.Count);
        var rolled = slice.Metrics.Single(metric => metric.CampaignPlatformId == "9");
        Assert.Equal("hourly", rolled.Granularity);
        Assert.Equal("campaign", rolled.EntityLevel);
        Assert.Equal(3, rolled.Hour);
        Assert.Equal(15, rolled.Impressions);
        Assert.Equal(1.5m, rolled.Spend);
        Assert.Equal(0, rolled.VideoP25);
        var app = slice.Metrics.Single(metric => metric.CampaignPlatformId == "8");
        Assert.Equal(4, app.Hour);
        Assert.Equal(0, app.VideoP25);
        var entity = slice.Entities.Single(item => item.PlatformEntityId == "8");
        Assert.NotNull(entity.PlatformDataJson);
        using var data = JsonDocument.Parse(entity.PlatformDataJson);
        Assert.Equal("APP_CAMPAIGN", data.RootElement.GetProperty("channelSubType").GetString());
        Assert.Equal("OPTIMIZE_IN_APP_CONVERSIONS_TARGET_INSTALL_COST", data.RootElement.GetProperty("appBiddingGoal").GetString());
        Assert.Empty(slice.Conversions);
        Assert.Contains("2026-01-02", slice.ValidatedDays);
    }

    [Fact]
    public void Zero_row_is_dropped_a_stray_date_fails_the_block_and_spend_gap_warns()
    {
        var empty = GoogleAdsRules.Assemble(
            GoogleAdsGranularity.Daily,
            ["2026-01-02"],
            [Row("""{"campaign":{"id":"1","name":"Vazio","status":"ENABLED"},"adGroup":{},"adGroupAd":{"ad":{}},"metrics":{"impressions":"0","clicks":"0","costMicros":"0"},"segments":{"date":"2026-01-02"}}""")],
            [],
            [],
            [Row("""{"segments":{"date":"2026-01-02"},"metrics":{"costMicros":"0"}}""")]);
        Assert.Empty(empty.Metrics);

        var stray = Assert.Throws<GoogleAdsStrayDateException>(() => GoogleAdsRules.Assemble(
            GoogleAdsGranularity.Daily,
            ["2026-01-02"],
            [Row("""{"campaign":{"id":"1","name":"Fora","status":"ENABLED"},"metrics":{"impressions":"1","clicks":"0","costMicros":"0"},"segments":{"date":"2026-01-03"},"adGroup":{"id":"2"},"adGroupAd":{"ad":{"id":"3"}}}""")],
            [],
            [],
            []));
        Assert.Contains("2026-01-03", stray.Message, StringComparison.Ordinal);

        // O dia que não fecha contra o gasto da conta fica de fora: o coletor não o grava.
        var gap = GoogleAdsRules.Assemble(
            GoogleAdsGranularity.Daily,
            ["2026-01-02"],
            [Row("""{"campaign":{"id":"1","name":"Meia","status":"ENABLED"},"adGroup":{"id":"2"},"adGroupAd":{"ad":{"id":"3"}},"metrics":{"impressions":"10","clicks":"1","costMicros":"1000000"},"segments":{"date":"2026-01-02"}}""")],
            [],
            [],
            [Row("""{"segments":{"date":"2026-01-02"},"metrics":{"costMicros":"2000000"}}""")]);
        Assert.DoesNotContain("2026-01-02", gap.ValidatedDays);
        Assert.Equal(2m, gap.ControlFor("2026-01-02")!.ControlSpend);
        Assert.Equal(1m, gap.ControlFor("2026-01-02")!.StoredSpend);

        Assert.True(GoogleAdsRules.HasSpendGap(100m, 90m));
        Assert.False(GoogleAdsRules.HasSpendGap(100m, 99.5m));
        Assert.Equal("partial", GoogleAdsRules.CompletionStatus("2026-01-02", new DateTime(2026, 1, 3, 12, 0, 0, DateTimeKind.Utc)));
        Assert.Equal("partial", GoogleAdsRules.CompletionStatus("2026-01-03", new DateTime(2026, 1, 3, 12, 0, 0, DateTimeKind.Utc)));
        Assert.Equal("complete", GoogleAdsRules.CompletionStatus("2026-01-01", new DateTime(2026, 1, 3, 12, 0, 0, DateTimeKind.Utc)));
    }

    [Fact]
    public void Creative_text_is_deduped_and_chunks_keep_numeric_ids()
    {
        var creative = GoogleAdsRules.ReadCreative(Row("""
            {"adGroupAd":{"ad":{"id":"55","finalUrls":["https://loja.example/p"],
              "responsiveSearchAd":{"headlines":[{"text":"Olá"},{"text":"Olá"},{"text":"Mundo"}],
              "descriptions":[{"text":"Descrição"}]}}}}
            """))!;

        Assert.Equal("55", creative.AdId);
        Assert.Equal("Olá | Mundo | Descrição", creative.AdCopy);
        Assert.Equal("https://loja.example/p", creative.CreativeUrl);

        var image = GoogleAdsRules.ReadCreative(Row("""
            {"ad_group_ad":{"ad":{"id":"7","image_ad":{"image_url":"https://cdn.example/a.jpg"},"final_urls":["https://loja.example"]}}}
            """))!;
        Assert.Equal("https://cdn.example/a.jpg", image.CreativeUrl);
        Assert.Null(image.AdCopy);

        var ids = Enumerable.Range(1, 121).Select(id => id.ToString(CultureInfo.InvariantCulture)).Append("abc").Append("1");
        var chunks = GoogleAdsRules.CreativeChunks(ids);
        Assert.Equal(2, chunks.Count);
        Assert.Equal(120, chunks[0].Count);
        Assert.Equal(["121"], chunks[1]);
        Assert.Contains("WHERE ad_group_ad.ad.id IN (1, 2)", GoogleAdsRules.CreativeQuery(["1", "2"]), StringComparison.Ordinal);
    }

    private static JsonElement Row(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }
}
