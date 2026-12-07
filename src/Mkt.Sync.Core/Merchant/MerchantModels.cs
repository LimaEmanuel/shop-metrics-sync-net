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

public sealed record MerchantProductRow(
    string Date,
    string MarketingMethod,
    string OfferId,
    string Title,
    long Impressions,
    long Clicks,
    decimal? Ctr,
    decimal? Conversions,
    decimal? ConversionValue,
    string? Currency);

public sealed record MerchantDayData(
    string Date,
    IReadOnlyList<MerchantMetricRow> Totals,
    IReadOnlyList<MerchantProductRow> Products);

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

public sealed record MerchantSnapshot(
    string CapturedDate,
    MerchantFeedHealth FeedHealth,
    IReadOnlyList<MerchantPriceRow> Prices,
    IReadOnlyList<MerchantBestSellerRow> BestSellers);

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

/// <summary>Linha cuja data não pertence ao bloco. O bloco inteiro fica de fora.</summary>
public sealed class MerchantStrayDateException : InvalidOperationException
{
    public MerchantStrayDateException(string date)
        : base("Recorte trouxe linha fora do período (" + date + ").")
    {
    }
}
