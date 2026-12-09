using System.Globalization;
using Mkt.Sync.Core.MicrosoftAds;

namespace Mkt.Sync.Tests;

public class MicrosoftAdsRulesTests
{
    [Fact]
    public void Daily_blocks_are_seven_days_and_the_account_zone_decides_partial()
    {
        var days = Enumerable.Range(0, 8)
            .Select(offset => new DateOnly(2026, 1, 1).AddDays(offset).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))
            .ToArray();
        var utcMorning = new DateTime(2026, 1, 10, 2, 0, 0, DateTimeKind.Utc);

        var daily = MicrosoftAdsRules.Blocks(days, MicrosoftAdsGranularity.Daily);
        var hourly = MicrosoftAdsRules.Blocks(days, MicrosoftAdsGranularity.Hourly);

        Assert.Equal(7, daily[0].Count);
        Assert.Equal(["2026-01-08"], daily[1]);
        Assert.Equal(8, hourly.Count);
        Assert.Equal("partial", MicrosoftAdsRules.CompletionStatus("2026-01-09", utcMorning, "America/Sao_Paulo"));
        Assert.Equal("partial", MicrosoftAdsRules.CompletionStatus("2026-01-08", utcMorning, "America/Sao_Paulo"));
        Assert.Equal("complete", MicrosoftAdsRules.CompletionStatus("2026-01-07", utcMorning, "America/Sao_Paulo"));
        Assert.Equal("complete", MicrosoftAdsRules.CompletionStatus("2026-01-08", utcMorning, null));
        Assert.Equal("Brasilia", MicrosoftAdsRules.ReportTimeZone("America/Sao_Paulo"));
        Assert.Equal("Brasilia", MicrosoftAdsRules.ReportTimeZone("America/Fortaleza"));
        Assert.Equal("CaracasLaPaz", MicrosoftAdsRules.ReportTimeZone("America/Manaus"));
        Assert.Equal("Brasilia", MicrosoftAdsRules.ReportTimeZone("Pacific/Tahiti"));
        Assert.Equal("active", MicrosoftAdsRules.NormalizeStatus("Enabled"));
        Assert.Equal("paused", MicrosoftAdsRules.NormalizeStatus("Inactive"));
        Assert.Equal("removed", MicrosoftAdsRules.NormalizeStatus("Deleted"));
        Assert.Equal("archived", MicrosoftAdsRules.NormalizeStatus("Expired"));
        Assert.Equal("draft", MicrosoftAdsRules.NormalizeStatus("Draft"));
    }

    [Fact]
    public void Daily_report_leaves_the_time_zone_nil_and_hourly_uses_the_account_zone()
    {
        var daily = MicrosoftAdsRules.BuildReportRequest(
            new MicrosoftAdsReport(MicrosoftAdsReportKind.Campaign, "Daily", "2026-01-02", "2026-01-08", null, "mkt-campaign"),
            "55");
        var hourly = MicrosoftAdsRules.BuildReportRequest(
            new MicrosoftAdsReport(MicrosoftAdsReportKind.Campaign, "Hourly", "2026-01-08", "2026-01-08", MicrosoftAdsRules.ReportTimeZone("America/Sao_Paulo"), "mkt-campaign-hourly"),
            "55");
        var ad = MicrosoftAdsRules.BuildReportRequest(
            new MicrosoftAdsReport(MicrosoftAdsReportKind.Ad, "Daily", "2026-01-02", "2026-01-02", null, "mkt-ad"),
            "9&1");
        var envelope = MicrosoftAdsRules.BuildEnvelope("SubmitGenerateReport", "dev&token", "access", "77", "55", "<Body/>");

        Assert.Contains("<ReportTimeZone i:nil=\"true\"/>", daily, StringComparison.Ordinal);
        Assert.DoesNotContain("Brasilia", daily, StringComparison.Ordinal);
        Assert.True(daily.IndexOf("<Aggregation>", StringComparison.Ordinal) < daily.IndexOf("<Columns>", StringComparison.Ordinal));
        Assert.True(daily.IndexOf("<Columns>", StringComparison.Ordinal) < daily.IndexOf("<Filter i:nil=\"true\"/>", StringComparison.Ordinal));
        Assert.True(daily.IndexOf("<Filter i:nil=\"true\"/>", StringComparison.Ordinal) < daily.IndexOf("<Scope>", StringComparison.Ordinal));
        Assert.True(daily.IndexOf("<CustomDateRangeEnd>", StringComparison.Ordinal) < daily.IndexOf("<CustomDateRangeStart>", StringComparison.Ordinal));
        Assert.Contains("<Aggregation>Hourly</Aggregation>", hourly, StringComparison.Ordinal);
        Assert.Contains("<ReportTimeZone>Brasilia</ReportTimeZone>", hourly, StringComparison.Ordinal);
        Assert.Contains("<AdGroups i:nil=\"true\"/><Ads i:nil=\"true\"/><Campaigns i:nil=\"true\"/>", ad, StringComparison.Ordinal);
        Assert.Contains("<a1:long>9&amp;1</a1:long>", ad, StringComparison.Ordinal);
        Assert.Contains("dev&amp;token", envelope, StringComparison.Ordinal);
        Assert.DoesNotContain("dev&token", envelope, StringComparison.Ordinal);
    }

    [Fact]
    public void Csv_keeps_quoted_commas_and_the_hour_accepts_both_formats()
    {
        var rows = MicrosoftAdsRules.ReadCsv("\uFEFFCampaignId,Campaign Name\n9,\"Campanha, Sul\"\n");
        Assert.Equal("Campanha, Sul", MicrosoftAdsRules.Pick(rows[0], "CampaignName"));
        Assert.Equal(("2026-01-08", 14), MicrosoftAdsRules.ParseHourlyTimePeriod("2026-01-08|14"));
        Assert.Equal(("2026-01-02", 3), MicrosoftAdsRules.ParseHourlyTimePeriod("1/2/2026 12:00:00 AM|3"));
        Assert.Null(MicrosoftAdsRules.ParseHourlyTimePeriod("2026-01-08|24"));
        Assert.Equal(1234.5m, MicrosoftAdsRules.ParseDecimal("\"1,234.50%\""));
    }

    [Fact]
    public void Summary_closes_the_day_and_a_gap_or_a_bad_hour_does_not()
    {
        var closed = MicrosoftAdsRules.Assemble(
            MicrosoftAdsGranularity.Daily,
            ["2026-01-02"],
            [Row("TimePeriod,CampaignId,CampaignName,CampaignStatus,CurrencyCode,Impressions,Clicks,Spend,Conversions,Revenue", "2026-01-02,9,Campanha,Active,BRL,100,10,10.00,2,20")],
            [Row("TimePeriod,CampaignId,CampaignName,AdGroupId,AdGroupName,Status,CurrencyCode,Impressions,Clicks,Spend,Conversions,Revenue", "2026-01-02,9,Campanha,3,Grupo,Paused,BRL,40,4,4,1,8")],
            [Row("TimePeriod,CampaignId,CampaignName,AdGroupId,AdGroupName,AdId,AdTitle,AdStatus,CurrencyCode,Impressions,Clicks,Spend,Conversions,Revenue", "2026-01-02,9,Campanha,3,Grupo,7,Anuncio,Deleted,BRL,20,2,2,1,4")],
            [
                Row("TimePeriod,CampaignId,Goal,GoalId,AllConversions,AllRevenue", "2026-01-02,9,Compra,1,2,20"),
                Row("TimePeriod,CampaignId,Goal,GoalId,AllConversions,AllRevenue", "2026-01-02,9,Zero,2,0,0"),
            ],
            [Row("CampaignId,Impressions,Clicks,Spend,Conversions", "9,100,10,10.00,2")]);

        Assert.Empty(closed.OpenDays);
        Assert.Contains("2026-01-02", closed.Slice.ValidatedDays);
        Assert.Equal(3, closed.Slice.Metrics.Count);
        var campaign = Assert.Single(closed.Slice.Metrics, metric => metric.EntityLevel == "campaign");
        Assert.Equal(-1, campaign.Hour);
        Assert.Equal(1m, campaign.Cpc);
        Assert.Equal(2m, campaign.Roas);
        var group = Assert.Single(closed.Slice.Entities, entity => entity.EntityType == "adgroup");
        Assert.Equal("9", group.ParentPlatformId);
        Assert.Equal("paused", group.Status);
        Assert.Equal("removed", Assert.Single(closed.Slice.Entities, entity => entity.EntityType == "ad").Status);
        var conversion = Assert.Single(closed.Slice.Conversions);
        Assert.Equal("Compra", conversion.ConversionAction);
        Assert.Equal(5m, conversion.CostPerConversion);

        var gap = MicrosoftAdsRules.Assemble(
            MicrosoftAdsGranularity.Daily,
            ["2026-01-02"],
            [Row("TimePeriod,CampaignId,Impressions,Clicks,Spend", "2026-01-02,9,100,10,10")],
            [],
            [],
            [],
            [Row("CampaignId,Impressions,Clicks,Spend", "9,100,10,12")]);
        Assert.Contains("2026-01-02", gap.OpenDays.Keys);
        Assert.Empty(gap.Slice.ValidatedDays);

        var inside = MicrosoftAdsRules.Assemble(
            MicrosoftAdsGranularity.Daily,
            ["2026-01-02"],
            [Row("TimePeriod,CampaignId,Impressions,Clicks,Spend", "2026-01-02,9,100,10,10.00")],
            [],
            [],
            [],
            [Row("CampaignId,Impressions,Clicks,Spend", "9,101,10,10.04")]);
        Assert.Empty(inside.OpenDays);

        var hour = MicrosoftAdsRules.Assemble(
            MicrosoftAdsGranularity.Hourly,
            ["2026-01-08"],
            [Row("TimePeriod,CampaignId,Impressions,Clicks,Spend", "2026-01-08|24,9,10,1,1")],
            null,
            null,
            null,
            [Row("CampaignId,Impressions,Clicks,Spend", "9,0,0,0")]);
        Assert.Contains("2026-01-08", hour.OpenDays.Keys);
        Assert.Empty(hour.Slice.Metrics);

        var empty = MicrosoftAdsRules.Assemble(
            MicrosoftAdsGranularity.Daily,
            ["2026-01-02"],
            [],
            [],
            [],
            [],
            []);
        Assert.Contains("2026-01-02", empty.Slice.ValidatedDays);
        Assert.Empty(empty.Slice.Metrics);
    }

    private static Dictionary<string, string> Row(string header, string line)
        => MicrosoftAdsRules.ReadCsv(header + "\n" + line)[0];
}
