namespace Mkt.Sync.Core.AppsFlyer;

public enum AppsFlyerKpiMode
{
    Activity,
    Lifetime,
    Delivery,
}

public enum AppsFlyerFailureKind
{
    None,
    RateLimit,
    Auth,
    Permission,
    Parameter,
    KpiRejected,
    Quota,
    Transient,
    Permanent,
}

public readonly record struct AppsFlyerFailure(AppsFlyerFailureKind Kind, string Message);

public sealed record AppsFlyerAppRef(string AppId, string Name);

public sealed record AppsFlyerMasterRequest(
    string AppId,
    string From,
    string To,
    string TimeZone,
    string Currency,
    string PurchaseEvent,
    AppsFlyerKpiMode Mode,
    bool Control);

public sealed record AppsFlyerRawRequest(
    string AppId,
    string Report,
    string Day,
    string TimeZone,
    string PurchaseEvent);

public sealed record AppsFlyerTable(
    IReadOnlyList<IReadOnlyDictionary<string, string>> Rows,
    bool Closed);

public sealed record AppsFlyerLine(
    string? Date,
    string MediaSource,
    string CampaignId,
    string CampaignName,
    decimal Impressions,
    decimal Clicks,
    decimal Installs,
    decimal Sessions,
    decimal Purchases,
    decimal Cost,
    decimal Revenue);

public readonly record struct AppsFlyerSum(
    decimal Impressions,
    decimal Clicks,
    decimal Installs,
    decimal Sessions,
    decimal Purchases,
    decimal Cost,
    decimal Revenue)
{
    public static AppsFlyerSum operator +(AppsFlyerSum left, AppsFlyerLine right)
        => new(
            left.Impressions + right.Impressions,
            left.Clicks + right.Clicks,
            left.Installs + right.Installs,
            left.Sessions + right.Sessions,
            left.Purchases + right.Purchases,
            left.Cost + right.Cost,
            left.Revenue + right.Revenue);
}

public sealed record AppsFlyerDailyMetric(
    string AppId,
    string Date,
    string MediaSource,
    string CampaignId,
    string CampaignName,
    int Impressions,
    int Clicks,
    int Installs,
    int Sessions,
    int Purchases,
    decimal Cost,
    decimal Revenue,
    string Currency);

public sealed record AppsFlyerPurchase(
    string AppId,
    string EventKey,
    DateTime EventTimeUtc,
    string EventDate,
    string? OrderId,
    decimal Revenue,
    string? Currency,
    string? MediaSource,
    string? CampaignName,
    string? CampaignId,
    string? AdsetName,
    string? AdName,
    bool IsRetargeting,
    string? CustomerUserId);

public sealed record AppsFlyerRawPullStamp(string AppId, string Report, string Day);

/// <summary>
/// <see cref="Replace"/> troca as compras do app naquele dia. Sem ele, o banco
/// fica e só o casamento com o pedido da loja roda.
/// </summary>
public sealed record AppsFlyerRawResult(
    string AppId,
    string Day,
    bool Replace,
    IReadOnlyList<AppsFlyerPurchase> Purchases,
    IReadOnlyList<AppsFlyerRawPullStamp> Stamps)
{
    public static AppsFlyerRawResult MatchOnly(string appId, string day)
        => new(appId, day, false, [], []);
}

public sealed record AppsFlyerMasterSlice(
    IReadOnlyList<AppsFlyerDailyMetric> Metrics,
    IReadOnlySet<string> ValidatedDays);

public sealed record AppsFlyerAppPull(
    string AppId,
    IReadOnlyList<AppsFlyerLine> Detail,
    IReadOnlyList<AppsFlyerLine> Control,
    string? BlockReason);

public sealed record AppsFlyerRunResult(int FailedDays, bool Stopped);

public sealed class AppsFlyerIncompleteException : InvalidOperationException
{
    public AppsFlyerIncompleteException(string message)
        : base(message)
    {
    }
}

public sealed class AppsFlyerAuthException : InvalidOperationException
{
    public AppsFlyerAuthException(string message)
        : base(message)
    {
    }
}

public sealed class AppsFlyerPermissionException : InvalidOperationException
{
    public AppsFlyerPermissionException(string message)
        : base(message)
    {
    }
}

public sealed class AppsFlyerParameterException : InvalidOperationException
{
    public AppsFlyerParameterException(string message)
        : base(message)
    {
    }
}

public sealed class AppsFlyerQuotaException : InvalidOperationException
{
    public AppsFlyerQuotaException(string message)
        : base(message)
    {
    }
}

public sealed class AppsFlyerRateException : InvalidOperationException
{
    public AppsFlyerRateException(string message)
        : base(message)
    {
    }
}

public sealed class AppsFlyerKpiRejectedException : InvalidOperationException
{
    public AppsFlyerKpiRejectedException(string body, AppsFlyerKpiMode mode, string message)
        : base(message)
    {
        Body = body;
        Mode = mode;
    }

    public string Body { get; }

    public AppsFlyerKpiMode Mode { get; }
}
