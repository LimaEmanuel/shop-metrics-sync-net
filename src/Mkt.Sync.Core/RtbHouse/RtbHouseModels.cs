using Mkt.Sync.Core.Integrity;
namespace Mkt.Sync.Core.RtbHouse;

public enum RtbHouseGranularity
{
    Daily,
    Hourly,
}

public enum RtbHouseFailureKind
{
    None,
    RateLimit,
    Auth,
    GroupBy,
    Parameter,
    Transient,
    Permanent,
}

public readonly record struct RtbHouseFailure(RtbHouseFailureKind Kind, string Message);

/// <summary>Advertiser vinculado à loja. Extra recebe prefixo no id.</summary>
public sealed record RtbHouseAdvertiserScope(string Hash, string? Name, bool ScopeIds)
{
    public RtbHouseAdvertiserScope WithName(string? name)
        => new(Hash, string.IsNullOrWhiteSpace(Name) ? BlankToNull(name) : Name, ScopeIds);

    private static string? BlankToNull(string? value)
    {
        var trimmed = value?.Trim();
        return string.IsNullOrEmpty(trimmed) ? null : trimmed;
    }
}

public sealed record RtbHouseAdvertiserInfo(string Hash, string? Name, string? Currency);

public sealed record RtbHousePreview(string Url, int Width, int Height);

public sealed record RtbHouseCampaign(
    string Hash,
    string Name,
    string? Status,
    string? CampaignType,
    IReadOnlyList<string> CreativeIds);

public sealed record RtbHouseCreative(
    string Hash,
    string? Status,
    string? Business,
    string? Family,
    string? PackBusiness,
    IReadOnlyList<RtbHousePreview> Previews);

/// <summary>Uma linha de rtb-stats ou summary-stats, já com os números lidos.</summary>
public sealed record RtbHouseStatsRow(
    string? Day,
    int? Hour,
    string? Subcampaign,
    string? Creative,
    decimal Cost,
    long Impressions,
    long Clicks,
    decimal Conversions,
    decimal ConversionValue);

public sealed record RtbHouseEntity(
    string EntityType,
    string PlatformEntityId,
    string? ParentPlatformId,
    string Name,
    string? Status,
    string? Objective,
    string PlatformDataJson);

public sealed record RtbHouseMetric(
    string Granularity,
    string EntityLevel,
    string Date,
    int Hour,
    string CampaignPlatformId,
    string CampaignName,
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

public sealed record RtbHouseConversion(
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
/// Dias que podem substituir o banco. <see cref="OpenDays"/> explica os que ficaram de fora.
/// </summary>
public sealed record RtbHouseSlice(
    IReadOnlyList<RtbHouseEntity> Entities,
    IReadOnlyList<RtbHouseMetric> Metrics,
    IReadOnlyList<RtbHouseConversion> Conversions,
    IReadOnlySet<string> ValidatedDays,
    IReadOnlyDictionary<string, string> OpenDays,
    IReadOnlyDictionary<string, DayControl> Control)
{
    public static RtbHouseSlice Empty { get; } = new(
        [], [], [],
        new HashSet<string>(StringComparer.Ordinal),
        new Dictionary<string, string>(StringComparer.Ordinal),
        new Dictionary<string, DayControl>(StringComparer.Ordinal));

    /// <summary>O controle do dia: o summary somado contra o detalhe, de todos os advertisers.</summary>
    public DayControl? ControlFor(string day) => Control.GetValueOrDefault(day);

    public (IReadOnlyList<RtbHouseMetric> Metrics, IReadOnlyList<RtbHouseConversion> Conversions) ForDay(string day)
        => (
            Metrics.Where(metric => metric.Date == day).ToArray(),
            Conversions.Where(conversion => conversion.Date == day).ToArray());
}

public sealed record RtbHouseRunResult(int FailedDays, bool Stopped);

/// <summary>A resposta não pode ser gravada. Um bloco de vários dias pode cair para um dia.</summary>
public class RtbHouseIncompleteException : InvalidOperationException
{
    public RtbHouseIncompleteException(string message)
        : base(message)
    {
    }
}

/// <summary>O detalhe de um bloco não trouxe um dia que o summary diz ter número. A busca recomeça por dia.</summary>
public sealed class RtbHouseCoverageException : RtbHouseIncompleteException
{
    public RtbHouseCoverageException(string message)
        : base(message)
    {
    }
}

/// <summary>A API recusou o groupBy com criativo. Não é retentativa: a coleta parte por subcampanha.</summary>
public sealed class RtbHouseGroupByException : InvalidOperationException
{
    public RtbHouseGroupByException(string message)
        : base(message)
    {
    }
}

public sealed class RtbHouseAuthException : InvalidOperationException
{
    public RtbHouseAuthException(string message)
        : base(message)
    {
    }
}

public sealed class RtbHouseParameterException : InvalidOperationException
{
    public RtbHouseParameterException(string message)
        : base(message)
    {
    }
}

/// <summary>Três 429 seguidos. O run para; o dia que não fechou fica como estava.</summary>
public sealed class RtbHouseQuotaException : InvalidOperationException
{
    public RtbHouseQuotaException(string message)
        : base(message)
    {
    }
}

public sealed class RtbHousePermanentException : InvalidOperationException
{
    public RtbHousePermanentException(string message)
        : base(message)
    {
    }
}
