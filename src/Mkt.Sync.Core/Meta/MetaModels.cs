using Mkt.Sync.Core.Integrity;
namespace Mkt.Sync.Core.Meta;

public enum MetaGranularity
{
    Daily,
    Hourly,
}

public sealed record MetaEntity(
    string EntityType,
    string PlatformEntityId,
    string? ParentPlatformId,
    string Name,
    string? Status,
    string? Objective,
    string? PlatformDataJson);

public sealed record MetaMetric(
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
    long Reach,
    decimal Frequency,
    long Clicks,
    long LinkClicks,
    decimal Spend,
    decimal Conversions,
    decimal ConversionValue,
    long Engagements,
    long Shares,
    long Comments,
    long Likes,
    long Saves,
    long VideoViews,
    long VideoP25,
    long VideoP50,
    long VideoP75,
    long VideoP100,
    long Video3Sec,
    long VideoThruPlay,
    decimal? Cpc,
    decimal? Cpm,
    decimal? Ctr,
    decimal? Cpa,
    decimal? Roas);

public sealed record MetaConversion(
    string Granularity,
    string Date,
    int Hour,
    string CampaignPlatformId,
    string AdGroupPlatformId,
    string AdPlatformId,
    string ConversionAction,
    string ConversionCategory,
    decimal Conversions,
    decimal ConversionValue,
    decimal? CostPerConversion);

public sealed record MetaCreative(
    string AdId,
    string? AdCopy,
    string? CreativeUrl,
    string? PreviewUrl,
    string? InstagramPreviewUrl,
    bool CommentPreviewResolved);

/// <summary>
/// Um período já conferido. <see cref="ValidatedDays"/> são os dias que podem
/// substituir o que está gravado, inclusive o dia de gasto zero.
/// </summary>
public sealed record MetaSlice(
    IReadOnlyList<MetaEntity> Entities,
    IReadOnlyList<MetaMetric> Metrics,
    IReadOnlyList<MetaConversion> Conversions,
    IReadOnlySet<string> ValidatedDays,
    IReadOnlyDictionary<string, DayControl> Control)
{
    public static MetaSlice Empty { get; } = new(
        [], [], [],
        new HashSet<string>(StringComparer.Ordinal),
        new Dictionary<string, DayControl>(StringComparer.Ordinal));

    /// <summary>O controle do dia, somado sobre todas as contas de anúncio.</summary>
    public DayControl? ControlFor(string day)
        => Control.GetValueOrDefault(day);

    public (IReadOnlyList<MetaMetric> Metrics, IReadOnlyList<MetaConversion> Conversions) ForDay(string day)
        => (
            Metrics.Where(metric => metric.Date == day).ToArray(),
            Conversions.Where(conversion => conversion.Date == day).ToArray());
}

public sealed record MetaRunResult(int FailedDays, bool Stopped);

/// <summary>A consulta veio pela metade. O dia não pode ser gravado.</summary>
public sealed class MetaIncompleteException : InvalidOperationException
{
    public MetaIncompleteException(string message)
        : base(message)
    {
    }
}

/// <summary>A Meta pediu para reduzir o volume. A mesma URL não se repete.</summary>
public sealed class MetaVolumeException : InvalidOperationException
{
    public MetaVolumeException(string message)
        : base(message)
    {
    }
}

public sealed class MetaAuthException : InvalidOperationException
{
    public MetaAuthException(string message)
        : base(message)
    {
    }
}

public sealed class MetaPermissionException : InvalidOperationException
{
    public MetaPermissionException(string message)
        : base(message)
    {
    }
}

public sealed class MetaFieldException : InvalidOperationException
{
    public MetaFieldException(string message)
        : base(message)
    {
    }
}

public sealed class MetaPermanentException : InvalidOperationException
{
    public MetaPermanentException(string message)
        : base(message)
    {
    }
}

/// <summary>Criativo que não volta. O dia de métricas já gravado fica.</summary>
public sealed class MetaCreativeException : InvalidOperationException
{
    public MetaCreativeException(string message)
        : base(message)
    {
    }
}
