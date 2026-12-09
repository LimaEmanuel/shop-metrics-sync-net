using Mkt.Sync.Core.Integrity;
namespace Mkt.Sync.Core.Pinterest;

public enum PinterestGranularity
{
    Daily,
    Hourly,
}

public enum PinterestQueryKind
{
    Account,
    Campaign,
}

public enum PinterestFailureKind
{
    None,
    RateLimit,
    Auth,
    Permission,
    Parameter,
    Volume,
    Transient,
    Permanent,
}

public readonly record struct PinterestFailure(PinterestFailureKind Kind, string Message);

public sealed record PinterestQuery(
    string AdAccountId,
    PinterestQueryKind Kind,
    string Granularity,
    string Start,
    string End,
    string Columns,
    IReadOnlyList<string>? CampaignIds,
    string? ReportingTimezone,
    string Label);

public sealed record PinterestReportRequest(
    string AdAccountId,
    string Granularity,
    string Start,
    string End,
    IReadOnlyList<string> Columns,
    string? ReportingTimezone,
    string Label);

public sealed record PinterestProfile(
    string Id,
    string Name,
    string? Currency,
    string? TimeZone);

public sealed record PinterestCampaign(
    string Id,
    string Name,
    string? Status,
    string? Objective);

public sealed record PinterestCampaignPage(
    IReadOnlyList<PinterestCampaign> Items,
    string? Bookmark);

/// <summary>Uma linha crua. O gasto ainda está em microunidades da moeda da conta.</summary>
public sealed record PinterestRawRow(
    string? CampaignId,
    string? Date,
    string? Hour,
    string? CampaignName,
    long SpendMicro,
    long Impressions,
    long Clicks,
    decimal Conversions,
    long Engagements,
    long Saves,
    long VideoViews,
    decimal Checkout,
    long CheckoutValueMicro,
    decimal AddToCart,
    decimal Lead,
    decimal Signup);

public sealed record PinterestAccountTotal(
    string Date,
    long SpendMicro,
    long Impressions,
    long Clicks);

public sealed record PinterestEntity(
    string EntityType,
    string PlatformEntityId,
    string Name,
    string? Status,
    string? Objective,
    string? PlatformDataJson);

public sealed record PinterestMetric(
    string Granularity,
    string EntityLevel,
    string Date,
    int Hour,
    string CampaignPlatformId,
    string CampaignName,
    long Impressions,
    long Clicks,
    decimal Spend,
    decimal Conversions,
    decimal ConversionValue,
    long Engagements,
    long Saves,
    long VideoViews,
    decimal? Cpc,
    decimal? Cpm,
    decimal? Ctr,
    decimal? Cpa,
    decimal? Roas,
    string Currency);

public sealed record PinterestConversion(
    string Granularity,
    string Date,
    int Hour,
    string CampaignPlatformId,
    string ConversionAction,
    string ConversionCategory,
    decimal Conversions,
    decimal ConversionValue,
    decimal? CostPerConversion);

/// <summary>
/// Dias em <see cref="ValidatedDays"/> podem substituir o banco, inclusive o dia
/// de gasto zero. <see cref="OpenDays"/> fica de fora até uma nova busca fechar.
/// </summary>
public sealed record PinterestSlice(
    IReadOnlyList<PinterestEntity> Entities,
    IReadOnlyList<PinterestMetric> Metrics,
    IReadOnlyList<PinterestConversion> Conversions,
    IReadOnlySet<string> ValidatedDays,
    IReadOnlyDictionary<string, DayControl> Control)
{
    public static PinterestSlice Empty { get; } = new(
        [], [], [],
        new HashSet<string>(StringComparer.Ordinal),
        new Dictionary<string, DayControl>(StringComparer.Ordinal));

    /// <summary>O controle do dia: o total da conta contra a soma das campanhas.</summary>
    public DayControl? ControlFor(string day) => Control.GetValueOrDefault(day);

    public (IReadOnlyList<PinterestMetric> Metrics, IReadOnlyList<PinterestConversion> Conversions) ForDay(string day)
        => (
            Metrics.Where(metric => metric.Date == day).ToArray(),
            Conversions.Where(conversion => conversion.Date == day).ToArray());
}

public sealed record PinterestAssembly(
    PinterestSlice Slice,
    IReadOnlyDictionary<string, string> OpenDays);

public sealed record PinterestRunResult(int FailedDays, bool Stopped);

public sealed class PinterestIncompleteException : InvalidOperationException
{
    public PinterestIncompleteException(string message)
        : base(message)
    {
    }
}

public sealed class PinterestVolumeException : InvalidOperationException
{
    public PinterestVolumeException(string message)
        : base(message)
    {
    }
}

public sealed class PinterestAuthException : InvalidOperationException
{
    public PinterestAuthException(string message)
        : base(message)
    {
    }
}

public sealed class PinterestPermissionException : InvalidOperationException
{
    public PinterestPermissionException(string message)
        : base(message)
    {
    }
}

public sealed class PinterestParameterException : InvalidOperationException
{
    public PinterestParameterException(string message)
        : base(message)
    {
    }
}

public sealed class PinterestQuotaException : InvalidOperationException
{
    public PinterestQuotaException(string message)
        : base(message)
    {
    }
}

public sealed class PinterestPermanentException : InvalidOperationException
{
    public PinterestPermanentException(string message)
        : base(message)
    {
    }
}
