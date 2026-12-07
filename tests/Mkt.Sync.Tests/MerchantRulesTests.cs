using System.Globalization;
using System.Text.Json;
using Mkt.Sync.Core.Merchant;

namespace Mkt.Sync.Tests;

public class MerchantRulesTests
{
    [Fact]
    public void Blocks_are_seven_contiguous_days()
    {
        var days = Enumerable.Range(0, 8)
            .Select(offset => new DateOnly(2026, 1, 1).AddDays(offset).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))
            .ToArray();

        var blocks = MerchantRules.Blocks(days);
        var gapped = MerchantRules.Blocks(["2026-01-01", "2026-01-02", "2026-01-04"]);

        Assert.Equal(2, blocks.Count);
        Assert.Equal(7, blocks[0].Count);
        Assert.Equal(["2026-01-08"], blocks[1]);
        Assert.Equal(2, gapped.Count);
        Assert.Equal(["2026-01-01", "2026-01-02"], gapped[0]);
    }

    [Fact]
    public void Recent_days_stay_partial()
    {
        var now = new DateTime(2026, 3, 10, 15, 0, 0, DateTimeKind.Utc);
        Assert.Equal("partial", MerchantRules.CompletionStatus("2026-03-10", now));
        Assert.Equal("partial", MerchantRules.CompletionStatus("2026-03-09", now));
        Assert.Equal("complete", MerchantRules.CompletionStatus("2026-03-08", now));
    }

    [Fact]
    public void Queries_use_merchant_api_views_without_content_api_prefixes()
    {
        var totals = MerchantRules.PerformanceQuery("2026-01-01", "2026-01-07", products: false);
        var products = MerchantRules.PerformanceQuery("2026-01-01", "2026-01-07", products: true);

        Assert.Contains("FROM product_performance_view", totals, StringComparison.Ordinal);
        Assert.Contains("marketing_method", totals, StringComparison.Ordinal);
        Assert.Contains("click_through_rate", totals, StringComparison.Ordinal);
        Assert.Contains("conversion_value", totals, StringComparison.Ordinal);
        Assert.DoesNotContain("segments.", totals, StringComparison.Ordinal);
        Assert.DoesNotContain("metrics.", totals, StringComparison.Ordinal);
        Assert.DoesNotContain("MerchantPerformanceView", totals, StringComparison.Ordinal);
        Assert.Contains("offer_id", products, StringComparison.Ordinal);
        Assert.Contains("impressions > 0", products, StringComparison.Ordinal);
        Assert.Contains("price_competitiveness_product_view", MerchantRules.PriceQuery(), StringComparison.Ordinal);
        Assert.Contains("report_country_code = 'BR'", MerchantRules.PriceQuery(), StringComparison.Ordinal);
        Assert.Contains("best_sellers_product_cluster_view", MerchantRules.BestSellersQuery(), StringComparison.Ordinal);
        Assert.Contains("WEEKLY", MerchantRules.BestSellersQuery(), StringComparison.Ordinal);
        Assert.Contains("NOT_ELIGIBLE_OR_DISAPPROVED", MerchantRules.DisapprovedProductsQuery(), StringComparison.Ordinal);
    }

    [Fact]
    public void Performance_parses_price_object_and_leaves_ads_conversions_empty()
    {
        using var document = JsonDocument.Parse(
            """
            {
              "results": [
                {
                  "productPerformanceView": {
                    "date": { "year": 2026, "month": 1, "day": 2 },
                    "marketingMethod": "ORGANIC",
                    "impressions": "10",
                    "clicks": "2",
                    "clickThroughRate": 0.2,
                    "conversions": 1.5,
                    "conversionValue": { "amountMicros": "1500000", "currencyCode": "BRL" }
                  }
                },
                {
                  "productPerformanceView": {
                    "date": "2026-01-02",
                    "marketingMethod": "ADS",
                    "impressions": "4",
                    "clicks": "1",
                    "clickThroughRate": 0.25
                  }
                }
              ]
            }
            """);

        var rows = MerchantRules.ParseTotals(document.RootElement);

        Assert.Equal(2, rows.Count);
        var organic = Assert.Single(rows, row => row.MarketingMethod == "ORGANIC");
        Assert.Equal("2026-01-02", organic.Date);
        Assert.Equal(10, organic.Impressions);
        Assert.Equal(1.5m, organic.Conversions);
        Assert.Equal(1.5m, organic.ConversionValue);
        Assert.Equal("BRL", organic.Currency);
        var ads = Assert.Single(rows, row => row.MarketingMethod == "ADS");
        Assert.Null(ads.Conversions);
        Assert.Null(ads.ConversionValue);
    }

    [Fact]
    public void Products_keep_only_rows_with_impressions_and_sum_duplicates()
    {
        using var document = JsonDocument.Parse(
            """
            [
              {
                "productPerformanceView": {
                  "date": { "year": 2026, "month": 1, "day": 2 },
                  "marketingMethod": "ADS",
                  "offerId": "sku-1",
                  "title": "Camisa",
                  "impressions": "3",
                  "clicks": "1"
                }
              },
              {
                "productPerformanceView": {
                  "date": { "year": 2026, "month": 1, "day": 2 },
                  "marketingMethod": "ADS",
                  "offerId": "sku-1",
                  "title": "",
                  "impressions": "2",
                  "clicks": "1"
                }
              },
              {
                "productPerformanceView": {
                  "date": { "year": 2026, "month": 1, "day": 2 },
                  "marketingMethod": "ADS",
                  "offerId": "sku-0",
                  "impressions": "0",
                  "clicks": "0"
                }
              }
            ]
            """);

        var rows = MerchantRules.ParseProducts(document.RootElement);
        var row = Assert.Single(rows);
        Assert.Equal("sku-1", row.OfferId);
        Assert.Equal("Camisa", row.Title);
        Assert.Equal(5, row.Impressions);
        Assert.Equal(2, row.Clicks);
    }

    [Fact]
    public void Stray_date_rejects_the_block()
    {
        var totals = new[]
        {
            new MerchantMetricRow("2026-01-03", "ADS", 1, 0, null, null, null, null),
        };

        var error = Assert.Throws<MerchantStrayDateException>(() =>
            MerchantRules.Partition(["2026-01-02"], totals, []));
        Assert.Contains("2026-01-03", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Feed_health_picks_the_primary_context_and_counts_issues()
    {
        using var statuses = JsonDocument.Parse(
            """
            {
              "aggregateProductStatuses": [
                {
                  "reportingContext": "SHOPPING_ADS",
                  "country": "BR",
                  "stats": { "activeCount": "1", "pendingCount": "0", "disapprovedCount": "0" }
                },
                {
                  "reportingContext": "FREE_LISTINGS_AND_SHOPPING_ADS",
                  "country": "BR",
                  "stats": { "activeCount": "10", "pendingCount": "2", "disapprovedCount": "3" },
                  "itemLevelIssues": [
                    { "code": "missing_brand", "severity": "DISAPPROVED", "description": "Sem marca", "productCount": "3" }
                  ]
                }
              ]
            }
            """);
        using var samples = JsonDocument.Parse(
            """
            {
              "results": [
                {
                  "productView": {
                    "offerId": "sku-1",
                    "title": "Camisa",
                    "itemIssues": [
                      { "type": { "code": "missing_brand" }, "severity": { "aggregatedSeverity": "DISAPPROVED" } }
                    ]
                  }
                }
              ]
            }
            """);

        var health = MerchantRules.BuildFeedHealth(statuses.RootElement, samples.RootElement);

        Assert.Equal("FREE_LISTINGS_AND_SHOPPING_ADS", health.PrimaryReportingContext);
        Assert.Equal(15, health.Total);
        Assert.Equal(10, health.Approved);
        Assert.Equal(3, health.Disapproved);
        Assert.Equal(2, health.ByDestination.Count);
        var issue = Assert.Single(health.Issues);
        Assert.Equal("Sem marca", issue.Description);
        Assert.Equal("DISAPPROVED", issue.Severity);
        Assert.Equal(3, issue.AffectedCount);
        Assert.Equal(["Camisa"], issue.SampleProducts);
        Assert.Equal(0, health.WithWarnings);
        Assert.False(health.HasIssuesWithoutStats);
    }

    [Fact]
    public void Negative_pending_count_is_treated_as_zero()
    {
        using var statuses = JsonDocument.Parse(
            """
            {
              "aggregateProductStatuses": [
                {
                  "reportingContext": "FREE_LISTINGS",
                  "country": "BR",
                  "stats": { "activeCount": "10", "pendingCount": "-1", "disapprovedCount": "2" }
                }
              ]
            }
            """);
        using var samples = JsonDocument.Parse("""{"results":[]}""");

        var health = MerchantRules.BuildFeedHealth(statuses.RootElement, samples.RootElement);

        Assert.Equal(0, health.Pending);
        Assert.Equal(12, health.Total);
        Assert.Equal(0, health.ByDestination[0].Pending);
    }

    [Fact]
    public void Gcp_registration_error_is_recognized()
    {
        Assert.True(MerchantRules.IsGcpNotRegistered(
            "GCP project with id app is not registered with the merchant account."));
        Assert.False(MerchantRules.IsGcpNotRegistered("quota exceeded"));
    }

    [Fact]
    public void Price_reads_amount_micros()
    {
        using var document = JsonDocument.Parse(
            """
            [
              {
                "priceCompetitivenessProductView": {
                  "offerId": "sku-1",
                  "title": "Camisa",
                  "brand": "Marca",
                  "categoryL1": "Roupas",
                  "reportCountryCode": "BR",
                  "price": { "amountMicros": "10000000", "currencyCode": "BRL" },
                  "benchmarkPrice": { "amountMicros": "8000000", "currencyCode": "BRL" }
                }
              }
            ]
            """);

        var row = Assert.Single(MerchantRules.ParsePrices(document.RootElement));
        Assert.Equal(10m, row.Price);
        Assert.Equal(8m, row.BenchmarkPrice);
        Assert.Equal("BR", row.CountryCode);
    }
}
