using Mkt.Sync.Core.Integrity;
namespace Mkt.Sync.Core.TikTok;

public enum TikTokGranularity
{
    Daily,
    Hourly,
}

public enum TikTokFailureKind
{
    None,
    RateLimit,
    Auth,
    Permission,
    Parameter,
    Volume,
    Incomplete,
    Transient,
    Permanent,
}

public readonly record struct TikTokFailure(TikTokFailureKind Kind, int? Code, string Message);

public sealed record TikTokRawRow(
    string? CampaignId,
    string? StatTime,
    IReadOnlyDictionary<string, string> Metrics);

/// <summary>Um relatório já paginado. <see cref="TotalSpend"/> vem de <c>total_metrics</c> da página 1.</summary>
public sealed record TikTokReport(
    IReadOnlyList<TikTokRawRow> Rows,
    decimal? TotalSpend,
    int TotalNumber,
    bool Truncated)
{
    public static TikTokReport Empty { get; } = new([], 0m, 0, false);

    public static TikTokReport Merge(TikTokReport left, TikTokReport right)
    {
        var rows = new TikTokRawRow[left.Rows.Count + right.Rows.Count];
        for (var index = 0; index < left.Rows.Count; index++)
            rows[index] = left.Rows[index];
        for (var index = 0; index < right.Rows.Count; index++)
            rows[left.Rows.Count + index] = right.Rows[index];

        decimal? spend = left.TotalSpend is decimal first && right.TotalSpend is decimal second
            ? first + second
            : null;
        return new TikTokReport(rows, spend, left.TotalNumber + right.TotalNumber, left.Truncated || right.Truncated);
    }
}

public sealed record TikTokPage(
    int Page,
    int TotalPage,
    int TotalNumber,
    decimal? TotalSpend,
    bool Truncated,
    IReadOnlyList<TikTokRawRow> Rows);

public sealed record TikTokCampaign(
    string Id,
    string Name,
    string? Status,
    string? Objective);

public sealed record TikTokQuery(
    string AdvertiserId,
    string DataLevel,
    IReadOnlyList<string> Dimensions,
    IReadOnlyList<string> Metrics,
    string Since,
    string Until,
    bool IncludeStatusAll,
    IReadOnlyList<string>? CampaignIds,
    string Label);

public sealed record TikTokEntity(
    string EntityType,
    string PlatformEntityId,
    string Name,
    string? Status,
    string? Objective,
    string? PlatformDataJson);

public sealed record TikTokMetric(
    string Granularity,
    string EntityLevel,
    string Date,
    int Hour,
    string CampaignPlatformId,
    string CampaignName,
    long Impressions,
    long Reach,
    decimal Frequency,
    long Clicks,
    decimal Spend,
    decimal Conversions,
    decimal ConversionValue,
    long Engagements,
    long Shares,
    long Comments,
    long Likes,
    long VideoP25,
    long VideoP50,
    long VideoP75,
    long VideoP100,
    decimal? Cpc,
    decimal? Cpm,
    decimal? Ctr,
    decimal? Cpa,
    decimal? Roas,
    string Currency);

public sealed record TikTokConversion(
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
/// Um período já conferido. <see cref="ValidatedDays"/> são os dias que podem
/// substituir o que está gravado, inclusive o dia de gasto zero.
/// </summary>
public sealed record TikTokSlice(
    IReadOnlyList<TikTokEntity> Entities,
    IReadOnlyList<TikTokMetric> Metrics,
    IReadOnlyList<TikTokConversion> Conversions,
    IReadOnlySet<string> ValidatedDays,
    IReadOnlyDictionary<string, DayControl> Control)
{
    public static TikTokSlice Empty { get; } = new(
        [], [], [],
        new HashSet<string>(StringComparer.Ordinal),
        new Dictionary<string, DayControl>(StringComparer.Ordinal));

    /// <summary>O controle do dia: gasto da conta contra a soma das campanhas.</summary>
    public DayControl? ControlFor(string day) => Control.GetValueOrDefault(day);

    public (IReadOnlyList<TikTokMetric> Metrics, IReadOnlyList<TikTokConversion> Conversions) ForDay(string day)
        => (
            Metrics.Where(metric => metric.Date == day).ToArray(),
            Conversions.Where(conversion => conversion.Date == day).ToArray());
}

public sealed record TikTokRunResult(int FailedDays, bool Stopped);

/// <summary>A consulta veio pela metade. O dia não pode ser gravado.</summary>
public sealed class TikTokIncompleteException : InvalidOperationException
{
    public TikTokIncompleteException(string message)
        : base(message)
    {
    }
}

/// <summary>O síncrono cortou em 20 mil ou a faixa não cabe. A mesma URL não se repete.</summary>
public sealed class TikTokVolumeException : InvalidOperationException
{
    public TikTokVolumeException(string message)
        : base(message)
    {
    }
}

/// <summary>O total mudou entre as páginas. A consulta pode recomeçar uma vez.</summary>
public sealed class TikTokUnstableException : InvalidOperationException
{
    public TikTokUnstableException(string message)
        : base(message)
    {
    }
}

public sealed class TikTokAuthException : InvalidOperationException
{
    public TikTokAuthException(string message)
        : base(message)
    {
    }
}

public sealed class TikTokPermissionException : InvalidOperationException
{
    public TikTokPermissionException(string message)
        : base(message)
    {
    }
}

/// <summary>Parâmetro recusado. Não entra em retentativa.</summary>
public sealed class TikTokParameterException : InvalidOperationException
{
    public TikTokParameterException(string message)
        : base(message)
    {
    }
}

/// <summary>Cota diária do app. O run para; o dia que não fechou fica como estava.</summary>
public sealed class TikTokQuotaException : InvalidOperationException
{
    public TikTokQuotaException(string message)
        : base(message)
    {
    }
}

public sealed class TikTokPermanentException : InvalidOperationException
{
    public TikTokPermanentException(string message)
        : base(message)
    {
    }
}
