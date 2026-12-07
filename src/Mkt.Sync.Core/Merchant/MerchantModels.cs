namespace Mkt.Sync.Core.Merchant;

public sealed record MerchantMetricRow(
    string Date,
    string MarketingMethod,
    long Impressions,
    long Clicks,
    decimal? Ctr,
    decimal? Conversions,
    decimal? ConversionValue,
    string? Currency);

public sealed record MerchantDailyPoint(
    string Date,
    long Impressions,
    long Clicks,
    decimal Ctr,
    decimal Conversions,
    decimal ConversionValue);

public sealed record MerchantPerformanceTotals(
    long Impressions,
    long Clicks,
    decimal Ctr,
    decimal Conversions,
    decimal ConversionValue);

public sealed record MerchantTopProduct(
    string OfferId,
    string Title,
    long Impressions,
    long Clicks,
    decimal Ctr,
    decimal Conversions,
    decimal ConversionValue,
    decimal ConversionRate);

public sealed record MerchantDestination(
    string ReportingContext,
    string CountryCode,
    int Approved,
    int Pending,
    int Disapproved);

public sealed record MerchantIssue(
    string Description,
    string Severity,
    int AffectedCount,
    IReadOnlyList<string> SampleProducts);

public sealed record MerchantFeedHealth(
    int Total,
    int Approved,
    int Disapproved,
    int Pending,
    int WithWarnings,
    string PrimaryReportingContext,
    bool HasIssuesWithoutStats,
    IReadOnlyList<MerchantDestination> ByDestination,
    IReadOnlyList<MerchantIssue> Issues);

public sealed record MerchantPriceRow(
    string OfferId,
    string Title,
    string Brand,
    string CategoryL1,
    decimal Price,
    string CurrencyCode,
    decimal BenchmarkPrice,
    string BenchmarkCurrencyCode,
    string CountryCode);

public sealed record MerchantBestSellerRow(
    string ReportDate,
    string CountryCode,
    string CategoryId,
    int Rank,
    int? PreviousRank,
    string RelativeDemand,
    string PreviousRelativeDemand,
    string RelativeDemandChange,
    string Title,
    string Brand,
    string CategoryL1,
    string CategoryL2,
    string InventoryStatus,
    string BrandInventoryStatus);

public sealed record MerchantFeedHealthView(
    int Total,
    int Approved,
    int Disapproved,
    int Pending,
    int WithWarnings,
    IReadOnlyList<MerchantDestination> ByDestination,
    string PrimaryReportingContext,
    bool HasIssuesWithoutStats,
    string RegistrationStatus);

public sealed record MerchantIssueView(
    string Description,
    string Severity,
    int AffectedCount,
    double AffectedPct,
    IReadOnlyList<string> SampleProducts);

public sealed record MerchantPriceView(
    string OfferId,
    string Title,
    string Brand,
    string CategoryL1,
    decimal Price,
    string CurrencyCode,
    decimal BenchmarkPrice,
    string BenchmarkCurrencyCode,
    decimal DiffPct,
    string Status);

public sealed record MerchantPriceSummary(
    int Monitored,
    int BelowMarket,
    int AtMarket,
    int AboveMarket,
    decimal BelowPct,
    decimal AtPct,
    decimal AbovePct);

public sealed record MerchantBestSellerView(
    string Title,
    string Brand,
    string CategoryL1,
    string CategoryL2,
    int Rank,
    int? PreviousRank,
    string RelativeDemand,
    string PreviousRelativeDemand,
    string RelativeDemandChange,
    string InventoryStatus,
    string BrandInventoryStatus);

public sealed record MerchantLiveReport(
    MerchantFeedHealthView FeedHealth,
    IReadOnlyList<MerchantIssueView> Issues,
    MerchantPerformanceTotals PerformanceTotals,
    IReadOnlyList<MerchantDailyPoint> PerformanceDaily,
    IReadOnlyList<MerchantTopProduct> TopProducts,
    string TopProductsSortedBy,
    IReadOnlyList<MerchantBestSellerView> BestSellers,
    IReadOnlyList<MerchantPriceView> PriceCompetitiveness,
    MerchantPriceSummary PriceSummary);

/// <summary>Projeto GCP ainda não registrado na conta Merchant Center.</summary>
public sealed class MerchantGcpNotRegisteredException : InvalidOperationException
{
    public MerchantGcpNotRegisteredException(string message)
        : base(message)
    {
    }
}

/// <summary>A paginação do relatório não terminou dentro do teto. O dia não é gravado pela metade.</summary>
public sealed class MerchantPageCapException : InvalidOperationException
{
    public MerchantPageCapException(string label)
        : base("Relatório " + label + " passou do teto de páginas.")
    {
    }
}
