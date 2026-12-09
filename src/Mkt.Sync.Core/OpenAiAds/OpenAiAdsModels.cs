using Mkt.Sync.Core.Integrity;
namespace Mkt.Sync.Core.OpenAiAds;

public enum OpenAiAdsGranularity
{
    Daily,
    Hourly,
}

public enum OpenAiAdsFailureKind
{
    None,
    RateLimit,
    Auth,
    Permission,
    Unavailable,
    Parameter,
    Transient,
    Permanent,
}

public readonly record struct OpenAiAdsFailure(OpenAiAdsFailureKind Kind, string Message);

public sealed record OpenAiAdsProfile(
    string Id,
    string Name,
    string? Currency,
    string? TimeZone);

public sealed record OpenAiAdsCampaign(
    string Id,
    string Name,
    string? Status,
    string? BiddingType);

public sealed record OpenAiAdsAdGroup(
    string Id,
    string? CampaignId,
    string Name,
    string? Status);

public sealed record OpenAiAdsAd(
    string Id,
    string? AdGroupId,
    string? CampaignId,
    string Name,
    string? Status);

public sealed record OpenAiAdsPage<T>(
    IReadOnlyList<T> Items,
    bool HasMore,
    string? LastId);

/// <summary>
/// Uma linha de insight já achatada. A hora ainda não foi resolvida:
/// o dia horário exige <see cref="StartUnix"/> ou a hora explícita em
/// <see cref="ReadableTime"/>. Hora ausente não vira zero.
/// </summary>
public sealed record OpenAiAdsInsightRow(
    string? ReadableTime,
    long? StartUnix,
    string? TimeZone,
    decimal Spend,
    long Impressions,
    long Clicks,
    decimal Sales,
    decimal Conversions,
    string CampaignId,
    string CampaignName,
    string AdGroupId,
    string AdGroupName,
    string AdId,
    string AdName);

public sealed record OpenAiAdsConversionRow(
    string CampaignId,
    string? ReadableTime,
    decimal Conversions,
    decimal Value,
    string EventName);

public sealed record OpenAiAdsEntity(
    string EntityType,
    string PlatformEntityId,
    string? ParentPlatformId,
    string Name,
    string Status,
    string? Objective,
    string PlatformDataJson);

public sealed record OpenAiAdsMetric(
    string Granularity,
    string Date,
    int Hour,
    string CampaignPlatformId,
    string CampaignName,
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

public sealed record OpenAiAdsConversion(
    string Date,
    string CampaignPlatformId,
    string ConversionAction,
    decimal Conversions,
    decimal ConversionValue,
    decimal? CostPerConversion);

/// <summary>
/// Dias em <see cref="ValidatedDays"/> podem substituir o banco, inclusive o dia
/// de gasto zero. <see cref="OpenAiAdsAssembly.OpenDays"/> fica de fora até uma nova busca fechar.
/// </summary>
public sealed record OpenAiAdsSlice(
    IReadOnlyList<OpenAiAdsEntity> Entities,
    IReadOnlyList<OpenAiAdsMetric> Metrics,
    IReadOnlyList<OpenAiAdsConversion> Conversions,
    IReadOnlySet<string> ValidatedDays,
    IReadOnlyDictionary<string, DayControl> Control)
{
    public static OpenAiAdsSlice Empty { get; } = new(
        [], [], [],
        new HashSet<string>(StringComparer.Ordinal),
        new Dictionary<string, DayControl>(StringComparer.Ordinal));

    /// <summary>O controle do dia: o total da conta contra a soma dos anúncios.</summary>
    public DayControl? ControlFor(string day) => Control.GetValueOrDefault(day);

    public (IReadOnlyList<OpenAiAdsMetric> Metrics, IReadOnlyList<OpenAiAdsConversion> Conversions) ForDay(string day)
        => (
            Metrics.Where(metric => metric.Date == day).ToArray(),
            Conversions.Where(conversion => conversion.Date == day).ToArray());
}

public sealed record OpenAiAdsAssembly(
    OpenAiAdsSlice Slice,
    IReadOnlyDictionary<string, string> OpenDays);

public sealed record OpenAiAdsRunResult(int FailedDays, bool Stopped);

public sealed class OpenAiAdsIncompleteException : InvalidOperationException
{
    public OpenAiAdsIncompleteException(string message)
        : base(message)
    {
    }
}

public sealed class OpenAiAdsAuthException : InvalidOperationException
{
    public OpenAiAdsAuthException(string message)
        : base(message)
    {
    }
}

public sealed class OpenAiAdsPermissionException : InvalidOperationException
{
    public OpenAiAdsPermissionException(string message)
        : base(message)
    {
    }
}

public sealed class OpenAiAdsParameterException : InvalidOperationException
{
    public OpenAiAdsParameterException(string message)
        : base(message)
    {
    }
}

public sealed class OpenAiAdsUnavailableException : InvalidOperationException
{
    public OpenAiAdsUnavailableException(string message)
        : base(message)
    {
    }
}

public sealed class OpenAiAdsQuotaException : InvalidOperationException
{
    public OpenAiAdsQuotaException(string message)
        : base(message)
    {
    }
}

public sealed class OpenAiAdsPermanentException : InvalidOperationException
{
    public OpenAiAdsPermanentException(string message)
        : base(message)
    {
    }
}
