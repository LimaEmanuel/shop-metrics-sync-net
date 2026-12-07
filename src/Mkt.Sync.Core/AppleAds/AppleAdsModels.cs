namespace Mkt.Sync.Core.AppleAds;

public enum AppleAdsGranularity
{
    Daily,
    Hourly,
}

public enum AppleAdsFamily
{
    Apps,
    Brands,
}

public enum AppleAdsFailureKind
{
    None,
    RateLimit,
    Auth,
    Validation,
    Transient,
    Permanent,
}

public readonly record struct AppleAdsFailure(AppleAdsFailureKind Kind, string Message);

public sealed record AppleAdsCredentials(
    string ClientId,
    string TeamId,
    string KeyId,
    string PrivateKeyPem);

/// <summary>Campanha da lista. Apagada pode precisar de uma consulta por id.</summary>
public sealed record AppleAdsCampaign(
    string Id,
    string Name,
    string? Status,
    bool Deleted,
    string? Start,
    string? End);

public sealed record AppleAdsTotals(
    long Impressions,
    long Taps,
    long TapInstalls,
    decimal Spend,
    string? Currency,
    bool SpendPresent);

public sealed record AppleAdsGrain(
    string Date,
    int? Hour,
    long Impressions,
    long Taps,
    long TapInstalls,
    decimal Spend,
    string? Currency,
    bool SpendPresent);

/// <summary>Uma campanha já sem a linha <c>other</c>. O total é o da própria linha.</summary>
public sealed record AppleAdsReportRow(
    string CampaignId,
    string CampaignName,
    string? Status,
    AppleAdsTotals Total,
    IReadOnlyList<AppleAdsGrain> Granular);

public sealed record AppleAdsReport(IReadOnlyList<AppleAdsReportRow> Rows);

/// <summary>Uma página. <see cref="RawCount"/> inclui linha other zerada, que não vira campanha.</summary>
public sealed record AppleAdsPage(int? TotalCount, int RawCount, IReadOnlyList<AppleAdsReportRow> Rows);

public sealed record AppleAdsEntity(
    string EntityType,
    string PlatformEntityId,
    string Name,
    string? Status);

public sealed record AppleAdsMetric(
    string Granularity,
    string EntityLevel,
    string Date,
    int Hour,
    string CampaignPlatformId,
    string CampaignName,
    long Impressions,
    long Clicks,
    decimal Spend,
    long Conversions,
    string Currency,
    decimal? Cpc,
    decimal? Cpm,
    decimal? Ctr,
    decimal? Cpa);

/// <summary>Dias que podem substituir o banco. Vazio e validado também apaga.</summary>
public sealed record AppleAdsSlice(
    IReadOnlyList<AppleAdsEntity> Entities,
    IReadOnlyList<AppleAdsMetric> Metrics,
    IReadOnlySet<string> ValidatedDays,
    IReadOnlyDictionary<string, string> OpenDays)
{
    public static AppleAdsSlice Empty { get; } = new(
        [],
        [],
        new HashSet<string>(StringComparer.Ordinal),
        new Dictionary<string, string>(StringComparer.Ordinal));

    public IReadOnlyList<AppleAdsMetric> ForDay(string day)
        => Metrics.Where(metric => metric.Date == day).ToArray();
}

public sealed record AppleAdsRunResult(int FailedDays, bool Stopped);

/// <summary>A resposta não pode ser gravada. Um bloco de vários dias pode cair para um dia.</summary>
public class AppleAdsIncompleteException : InvalidOperationException
{
    public AppleAdsIncompleteException(string message)
        : base(message)
    {
    }
}

/// <summary>A data está fora da janela da API. O comando recusa, sem preencher zero.</summary>
public sealed class AppleAdsLookbackException : AppleAdsIncompleteException
{
    public AppleAdsLookbackException(string message)
        : base(message)
    {
    }
}

public sealed class AppleAdsAuthException : InvalidOperationException
{
    public AppleAdsAuthException(string message)
        : base(message)
    {
    }
}

public sealed class AppleAdsValidationException : InvalidOperationException
{
    public AppleAdsValidationException(string message)
        : base(message)
    {
    }
}

/// <summary>429 longo ou três seguidos. O run para; o dia que não fechou fica como estava.</summary>
public sealed class AppleAdsQuotaException : InvalidOperationException
{
    public AppleAdsQuotaException(string message)
        : base(message)
    {
    }
}

public sealed class AppleAdsPermanentException : InvalidOperationException
{
    public AppleAdsPermanentException(string message)
        : base(message)
    {
    }
}
