namespace Mkt.Sync.Core.GoogleAds;

public enum GoogleAdsGranularity
{
    Daily,
    Hourly,
}

public readonly record struct GoogleAdsQuery(string Label, string Text);

public sealed record GoogleAdsEntity(
    string EntityType,
    string PlatformEntityId,
    string? ParentPlatformId,
    string Name,
    string? Status,
    string? Objective,
    string? PlatformDataJson);

public sealed record GoogleAdsMetric(
    string Granularity,
    string EntityLevel,
    string Date,
    int Hour,
    string CampaignPlatformId,
    string CampaignName,
    string AdGroupPlatformId,
    string? AdGroupName,
    string AdPlatformId,
    string? AdName,
    long Impressions,
    long Clicks,
    decimal Spend,
    decimal Conversions,
    decimal ConversionValue,
    long Engagements,
    long VideoViews,
    long VideoP25,
    long VideoP50,
    long VideoP75,
    long VideoP100,
    decimal? Cpc,
    decimal? Cpm,
    decimal? Ctr,
    decimal? Cpa,
    decimal? Roas);

public sealed record GoogleAdsConversion(
    string Granularity,
    string Date,
    int Hour,
    string CampaignPlatformId,
    string ConversionAction,
    string ConversionCategory,
    decimal Conversions,
    decimal ConversionValue,
    decimal? CostPerConversion);

public sealed record GoogleAdsCreative(string AdId, string? AdCopy, string? CreativeUrl);

public sealed record GoogleAdsSlice(
    IReadOnlyList<GoogleAdsEntity> Entities,
    IReadOnlyList<GoogleAdsMetric> Metrics,
    IReadOnlyList<GoogleAdsConversion> Conversions,
    decimal AccountSpend,
    bool SpendGap)
{
    public static GoogleAdsSlice Empty { get; } = new([], [], [], 0m, false);

    public (IReadOnlyList<GoogleAdsMetric> Metrics, IReadOnlyList<GoogleAdsConversion> Conversions) ForDay(string day)
        => (
            Metrics.Where(metric => metric.Date == day).ToArray(),
            Conversions.Where(conversion => conversion.Date == day).ToArray());
}

public sealed record GoogleAdsRunResult(int FailedDays, bool BudgetStopped, bool QuotaStopped);

/// <summary>Linha cuja data não pertence ao bloco. O bloco inteiro fica de fora.</summary>
public sealed class GoogleAdsStrayDateException : InvalidOperationException
{
    public GoogleAdsStrayDateException(string from, string to, string date)
        : base($"Recorte {from}..{to} trouxe linha fora do período ({date}).")
    {
    }
}

/// <summary>Cota diária do developer token. Não adianta tentar de novo no mesmo processo.</summary>
public sealed class GoogleAdsQuotaException : InvalidOperationException
{
    public GoogleAdsQuotaException(string message)
        : base(message)
    {
    }
}

/// <summary>Teto local de operações do processo, abaixo das 15 mil do acesso Basic.</summary>
public sealed class GoogleAdsBudgetException : InvalidOperationException
{
    public GoogleAdsBudgetException(string message)
        : base(message)
    {
    }
}
