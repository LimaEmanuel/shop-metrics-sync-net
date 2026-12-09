using Mkt.Sync.Core.Integrity;
namespace Mkt.Sync.Core.MicrosoftAds;

public enum MicrosoftAdsGranularity
{
    Daily,
    Hourly,
}

public enum MicrosoftAdsReportKind
{
    Campaign,
    AdGroup,
    Ad,
    Goals,
    Summary,
}

public enum MicrosoftAdsFailureKind
{
    None,
    RateLimit,
    Auth,
    Transient,
    Permanent,
}

public readonly record struct MicrosoftAdsFailure(MicrosoftAdsFailureKind Kind, string Message, bool Refreshable);

public sealed record MicrosoftAdsReport(
    MicrosoftAdsReportKind Kind,
    string Aggregation,
    string Start,
    string End,
    string? ReportTimeZone,
    string Name);

public sealed record MicrosoftAdsCredential(
    string ClientId,
    string ClientSecret,
    string RefreshToken,
    string DeveloperToken,
    string? CustomerId,
    string AccountId);

public sealed record MicrosoftAdsEntity(
    string EntityType,
    string PlatformEntityId,
    string? ParentPlatformId,
    string Name,
    string? Status);

public sealed record MicrosoftAdsMetric(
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
    decimal? Cpc,
    decimal? Cpm,
    decimal? Ctr,
    decimal? Cpa,
    decimal? Roas,
    string Currency);

public sealed record MicrosoftAdsConversion(
    string Granularity,
    string Date,
    int Hour,
    string CampaignPlatformId,
    string ConversionAction,
    decimal Conversions,
    decimal ConversionValue,
    decimal? CostPerConversion);

/// <summary>
/// Dias em <see cref="ValidatedDays"/> podem substituir o banco, inclusive o dia
/// de gasto zero. <see cref="OpenDays"/> fica de fora até uma nova busca fechar.
/// </summary>
public sealed record MicrosoftAdsSlice(
    IReadOnlyList<MicrosoftAdsEntity> Entities,
    IReadOnlyList<MicrosoftAdsMetric> Metrics,
    IReadOnlyList<MicrosoftAdsConversion> Conversions,
    IReadOnlySet<string> ValidatedDays,
    IReadOnlyDictionary<string, DayControl> Control)
{
    public static MicrosoftAdsSlice Empty { get; } = new(
        [], [], [],
        new HashSet<string>(StringComparer.Ordinal),
        new Dictionary<string, DayControl>(StringComparer.Ordinal));

    /// <summary>
    /// O controle do dia: o summary da conta contra a soma das campanhas. Só existe
    /// quando o bloco é de um dia só — o relatório Summary da Microsoft é agregado
    /// pelo período inteiro e não se divide por dia.
    /// </summary>
    public DayControl? ControlFor(string day) => Control.GetValueOrDefault(day);

    public (IReadOnlyList<MicrosoftAdsMetric> Metrics, IReadOnlyList<MicrosoftAdsConversion> Conversions) ForDay(string day)
        => (
            Metrics.Where(metric => metric.Date == day).ToArray(),
            Conversions.Where(conversion => conversion.Date == day).ToArray());
}

public sealed record MicrosoftAdsAssembly(
    MicrosoftAdsSlice Slice,
    IReadOnlyDictionary<string, string> OpenDays);

public sealed record MicrosoftAdsRunResult(int FailedDays, bool Stopped);

public sealed class MicrosoftAdsIncompleteException : InvalidOperationException
{
    public MicrosoftAdsIncompleteException(string message)
        : base(message)
    {
    }
}

public sealed class MicrosoftAdsAuthException : InvalidOperationException
{
    public MicrosoftAdsAuthException(string message)
        : base(message)
    {
    }
}

public sealed class MicrosoftAdsQuotaException : InvalidOperationException
{
    public MicrosoftAdsQuotaException(string message)
        : base(message)
    {
    }
}

public sealed class MicrosoftAdsPermanentException : InvalidOperationException
{
    public MicrosoftAdsPermanentException(string message)
        : base(message)
    {
    }
}
