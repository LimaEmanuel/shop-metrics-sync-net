using System.Globalization;
using Mkt.Sync.Core.OpenAiAds;

namespace Mkt.Sync.Tests;

public class OpenAiAdsRulesTests
{
    [Fact]
    public void Daily_blocks_are_seven_days_and_fields_keep_sales_off_the_hour()
    {
        var days = Enumerable.Range(0, 8)
            .Select(offset => new DateOnly(2026, 1, 1).AddDays(offset).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))
            .ToArray();
        var utcMorning = new DateTime(2026, 1, 10, 2, 0, 0, DateTimeKind.Utc);

        var daily = OpenAiAdsRules.Blocks(days, OpenAiAdsGranularity.Daily);
        var hourly = OpenAiAdsRules.Blocks(days, OpenAiAdsGranularity.Hourly);
        Assert.Equal(7, daily[0].Count);
        Assert.Equal(["2026-01-08"], daily[1]);
        Assert.Equal(8, hourly.Count);
        Assert.Equal("partial", OpenAiAdsRules.CompletionStatus("2026-01-09", utcMorning, "America/Sao_Paulo"));
        Assert.Equal("partial", OpenAiAdsRules.CompletionStatus("2026-01-08", utcMorning, "America/Sao_Paulo"));
        Assert.Equal("complete", OpenAiAdsRules.CompletionStatus("2026-01-07", utcMorning, "America/Sao_Paulo"));
        Assert.Equal("complete", OpenAiAdsRules.CompletionStatus("2026-01-08", utcMorning, null));
        Assert.Equal("BRL", OpenAiAdsRules.RequireCurrency("brl"));
        Assert.Throws<ArgumentException>(() => OpenAiAdsRules.RequireCurrency("US"));
        Assert.Equal(TimeSpan.FromSeconds(20), OpenAiAdsRules.RateWait(5, 1));
        Assert.Equal(TimeSpan.FromSeconds(2), OpenAiAdsRules.RateWait(null, 1));
        Assert.Equal(TimeSpan.FromSeconds(4), OpenAiAdsRules.RateWait(null, 2));
        Assert.Equal(OpenAiAdsFailureKind.Auth, OpenAiAdsRules.Classify(401, """{"message":"token"}""").Kind);
        Assert.Equal(OpenAiAdsFailureKind.Permission, OpenAiAdsRules.Classify(403, """{"message":"negado"}""").Kind);
        Assert.Equal(OpenAiAdsFailureKind.Unavailable, OpenAiAdsRules.Classify(404, """{"message":"ausente"}""").Kind);
        Assert.Equal(OpenAiAdsFailureKind.Parameter, OpenAiAdsRules.Classify(400, """{"message":"campo"}""").Kind);
        Assert.Equal(OpenAiAdsFailureKind.RateLimit, OpenAiAdsRules.Classify(429, """{"message":"slow"}""").Kind);
        Assert.Equal(OpenAiAdsFailureKind.Transient, OpenAiAdsRules.Classify(500, """{"message":"down"}""").Kind);

        var dailyFields = OpenAiAdsRules.InsightFields("ad", "daily");
        var hourlyFields = OpenAiAdsRules.InsightFields("ad", "hourly");
        var noneFields = OpenAiAdsRules.InsightFields("ad", "none");
        Assert.Contains("metadata.readable_time", dailyFields);
        Assert.Contains("order_created_attributed_sales", dailyFields);
        Assert.Contains("ad.spend", dailyFields);
        Assert.Contains("metadata.readable_time", hourlyFields);
        Assert.DoesNotContain("order_created_attributed_sales", hourlyFields);
        Assert.Contains("metadata.timezone", noneFields);
        Assert.DoesNotContain("metadata.readable_time", noneFields);
        Assert.DoesNotContain("order_created_attributed_sales", noneFields);

        var url = Uri.UnescapeDataString(OpenAiAdsRules.InsightsUrl(
            "ad",
            "daily",
            "2026-01-02",
            "2026-01-08",
            dailyFields,
            null));
        Assert.Contains("aggregation_level=ad", url, StringComparison.Ordinal);
        Assert.Contains("time_granularity=daily", url, StringComparison.Ordinal);
        Assert.Contains("\"type\":\"date_range\"", url, StringComparison.Ordinal);
        Assert.Contains("\"since\":\"2026-01-02\"", url, StringComparison.Ordinal);
        Assert.Contains("\"until\":\"2026-01-08\"", url, StringComparison.Ordinal);
        Assert.Contains("order_created_attributed_sales", url, StringComparison.Ordinal);

        var hourUrl = Uri.UnescapeDataString(OpenAiAdsRules.InsightsUrl("ad", "hourly", "2026-01-02", "2026-01-02", hourlyFields, "cursor"));
        Assert.DoesNotContain("order_created_attributed_sales", hourUrl, StringComparison.Ordinal);
        Assert.Contains("after=cursor", hourUrl, StringComparison.Ordinal);

        var withIds = OpenAiAdsRules.ConversionBody("2026-01-02", "2026-01-02", ["c1"], null);
        var withoutIds = OpenAiAdsRules.ConversionBody("2026-01-02", "2026-01-02", [], null);
        Assert.Contains("entity_ids", withIds, StringComparison.Ordinal);
        Assert.Contains("date_range", withIds, StringComparison.Ordinal);
        Assert.DoesNotContain("entity_ids", withoutIds, StringComparison.Ordinal);
        Assert.Equal("removed", OpenAiAdsRules.NormalizeStatus("deleted"));
        Assert.Equal("active", OpenAiAdsRules.NormalizeStatus("ACTIVE"));
    }

    [Fact]
    public void Rollup_fills_order_created_sales_and_a_gap_does_not_close_the_day()
    {
        var unix = new DateTimeOffset(2026, 1, 2, 14, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds();
        Assert.Equal(14, OpenAiAdsRules.HourOf(unix, null));
        Assert.Equal(11, OpenAiAdsRules.HourOf(unix, "America/Sao_Paulo"));

        var closed = OpenAiAdsRules.Assemble(
            OpenAiAdsGranularity.Daily,
            ["2026-01-02"],
            "BRL",
            [
                Row("c1", "a1", "g1", 1m, 6, 1, 3),
                Row("c1", "a2", "g1", 0.5m, 4, 1, 5),
            ],
            [Account(1.5m, 10, 2, 8)],
            [
                new OpenAiAdsConversionRow("c1", "2026-01-02", 2, 0, "order_created"),
                new OpenAiAdsConversionRow("c1", "2026-01-02", 1, 3, "purchase"),
                new OpenAiAdsConversionRow("c1", "2026-01-02", 1, 0, "lead"),
            ],
            [new OpenAiAdsCampaign("c1", "Campanha", "active", "manual")],
            [new OpenAiAdsAdGroup("g1", "c1", "Grupo", "paused")],
            [
                new OpenAiAdsAd("a1", "g1", "c1", "Um", "deleted"),
                new OpenAiAdsAd("a2", "g1", "c1", "Dois", "active"),
            ]);

        var metric = Assert.Single(closed.Slice.Metrics);
        Assert.Equal(1.5m, metric.Spend);
        Assert.Equal(10, metric.Impressions);
        Assert.Equal(2, metric.Clicks);
        Assert.Equal(8m, metric.ConversionValue);
        Assert.Equal(-1, metric.Hour);
        Assert.Contains("2026-01-02", closed.Slice.ValidatedDays);
        Assert.Empty(closed.OpenDays);
        Assert.Equal(8m, Assert.Single(closed.Slice.Conversions, row => row.ConversionAction == "order_created").ConversionValue);
        Assert.Equal(3m, Assert.Single(closed.Slice.Conversions, row => row.ConversionAction == "purchase").ConversionValue);
        Assert.Equal(0m, Assert.Single(closed.Slice.Conversions, row => row.ConversionAction == "lead").ConversionValue);
        Assert.Equal("removed", Assert.Single(closed.Slice.Entities, entity => entity.PlatformEntityId == "a1").Status);
        Assert.Equal("active", Assert.Single(closed.Slice.Entities, entity => entity.EntityType == "campaign").Status);
        Assert.Equal("paused", Assert.Single(closed.Slice.Entities, entity => entity.EntityType == "adgroup").Status);

        var gap = OpenAiAdsRules.Assemble(
            OpenAiAdsGranularity.Daily,
            ["2026-01-02"],
            "BRL",
            [Row("c1", "a1", "g1", 1m, 10, 2, 8)],
            [Account(2m, 10, 2, 8)],
            [],
            [],
            [],
            []);
        Assert.Empty(gap.Slice.ValidatedDays);
        Assert.Contains("não fecha", gap.OpenDays["2026-01-02"], StringComparison.Ordinal);

        var impressions = OpenAiAdsRules.Assemble(
            OpenAiAdsGranularity.Daily,
            ["2026-01-02"],
            "BRL",
            [Row("c1", "a1", "g1", 1m, 10, 2, 8)],
            [Account(1m, 11, 2, 8)],
            [],
            [],
            [],
            []);
        Assert.Contains("não fecha", impressions.OpenDays["2026-01-02"], StringComparison.Ordinal);

        var sales = OpenAiAdsRules.Assemble(
            OpenAiAdsGranularity.Daily,
            ["2026-01-02"],
            "BRL",
            [Row("c1", "a1", "g1", 1m, 10, 2, 0)],
            [Account(1m, 10, 2, 8)],
            [],
            [],
            [],
            []);
        Assert.Contains("não fecha", sales.OpenDays["2026-01-02"], StringComparison.Ordinal);

        var stray = Assert.Throws<OpenAiAdsIncompleteException>(() => OpenAiAdsRules.Assemble(
            OpenAiAdsGranularity.Daily,
            ["2026-01-02"],
            "BRL",
            [Row("c1", "a1", "g1", 1m, 10, 2, 8, "2026-01-03")],
            [Account(1m, 10, 2, 8)],
            [],
            [],
            [],
            []));
        Assert.Contains("fora do período", stray.Message, StringComparison.Ordinal);

        var page = OpenAiAdsRules.ReadInsights(
            """
            {"data":[{"metadata":{"readable_time":"2026-01-02","start_time":1},"ad":{"id":"a1","name":"Anuncio","impressions":10,"clicks":2,"spend":1.5},"ad_group":{"id":"g1","name":"Grupo"},"campaign":{"id":"c1","name":"Campanha"},"order_created_attributed_sales":8}],"has_more":true}
            """);
        Assert.True(page.HasMore);
        Assert.Null(page.LastId);
        var parsed = Assert.Single(page.Items);
        Assert.Equal("c1", parsed.CampaignId);
        Assert.Equal("a1", parsed.AdId);
        Assert.Equal(1.5m, parsed.Spend);
        Assert.Equal(8m, parsed.Sales);
        Assert.Equal(10, parsed.Impressions);
    }

    [Fact]
    public void Hourly_keeps_an_explicit_hour_and_a_missing_hour_fails_the_day()
    {
        var unix = new DateTimeOffset(2026, 1, 2, 14, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds();
        var slice = OpenAiAdsRules.Assemble(
            OpenAiAdsGranularity.Hourly,
            ["2026-01-02"],
            "USD",
            [Row("c1", "a1", "g1", 1.5m, 10, 2, 8, startUnix: unix)],
            [Row("", "", "", 1.5m, 10, 2, 8, startUnix: unix)],
            [new OpenAiAdsConversionRow("c1", "2026-01-02", 2, 0, "order_created")],
            [],
            [],
            []);
        var metric = Assert.Single(slice.Slice.Metrics);
        Assert.Equal(14, metric.Hour);
        Assert.Equal(0m, metric.ConversionValue);
        Assert.Equal("USD", metric.Currency);
        Assert.Empty(slice.Slice.Conversions);

        var zero = OpenAiAdsRules.Assemble(
            OpenAiAdsGranularity.Hourly,
            ["2026-01-02"],
            "BRL",
            [Row("c1", "a1", "g1", 1m, 10, 2, 0, "2026-01-02T00")],
            [Row("", "", "", 1m, 10, 2, 0, "2026-01-02T00")],
            null,
            [],
            [],
            []);
        Assert.Equal(0, Assert.Single(zero.Slice.Metrics).Hour);

        var missing = Assert.Throws<OpenAiAdsIncompleteException>(() => OpenAiAdsRules.Assemble(
            OpenAiAdsGranularity.Hourly,
            ["2026-01-02"],
            "BRL",
            [Row("c1", "a1", "g1", 1m, 10, 2, 0)],
            [Account(1m, 10, 2, 0)],
            null,
            [],
            [],
            []));
        Assert.Contains("Hora ilegível", missing.Message, StringComparison.Ordinal);

        var empty = OpenAiAdsRules.Assemble(
            OpenAiAdsGranularity.Daily,
            ["2026-01-02"],
            "BRL",
            [],
            [],
            [],
            [],
            [],
            []);
        Assert.Empty(empty.Slice.Metrics);
        Assert.Contains("2026-01-02", empty.Slice.ValidatedDays);

        var spent = OpenAiAdsRules.Assemble(
            OpenAiAdsGranularity.Daily,
            ["2026-01-02"],
            "BRL",
            [],
            [Account(1m, 0, 0, 0)],
            [],
            [],
            [],
            []);
        Assert.Contains("não fecha", spent.OpenDays["2026-01-02"], StringComparison.Ordinal);
    }

    private static OpenAiAdsInsightRow Row(
        string campaign,
        string ad,
        string group,
        decimal spend,
        long impressions,
        long clicks,
        decimal sales,
        string? date = "2026-01-02",
        long? startUnix = null)
        => new(
            date,
            startUnix,
            null,
            spend,
            impressions,
            clicks,
            sales,
            0,
            campaign,
            "Campanha",
            group,
            "Grupo",
            ad,
            "Anuncio");

    private static OpenAiAdsInsightRow Account(decimal spend, long impressions, long clicks, decimal sales)
        => Row("", "", "", spend, impressions, clicks, sales);
}
