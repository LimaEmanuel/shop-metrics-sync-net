namespace Mkt.Sync.Core.Connections;

public static class ConnectionPlatforms
{
    public const string Ga4 = "ga4";
    public const string GoogleAds = "google_ads";
    public const string Meta = "meta";
    public const string TikTok = "tiktok";
    public const string Pinterest = "pinterest";
    public const string MicrosoftAds = "microsoft_ads";
    public const string OpenAiAds = "openai_ads";
    public const string RtbHouse = "rtb_house";
    public const string AppleAds = "apple_ads";
    public const string AppsFlyer = "appsflyer";
    public const string Vtex = "vtex";
    public const string Shopify = "shopify";
    public const string Nuvemshop = "nuvemshop";
    public const string Uappi = "uappi";
    public const string Tray = "tray";
    public const string Uoou = "uoou";

    public static readonly IReadOnlyList<string> All =
    [
        Ga4,
        GoogleAds,
        Meta,
        TikTok,
        Pinterest,
        MicrosoftAds,
        OpenAiAds,
        RtbHouse,
        AppleAds,
        AppsFlyer,
        Vtex,
        Shopify,
        Nuvemshop,
        Uappi,
        Tray,
        Uoou,
    ];

    public static bool IsKnown(string platform) => All.Contains(platform);
}

public static class ConnectionStates
{
    public const string Up = "up";
    public const string Down = "down";
}

/// <summary>
/// Resultado de uma sonda de conexão. Não carrega token, pedido, métrica nem lista de contas.
/// </summary>
public sealed record ConnectionCheck(
    string AccountId,
    string AccountName,
    string AccountStatus,
    string Platform,
    string Target,
    string State,
    int? StatusCode,
    string Message);

public sealed record ConnectionReport(
    DateTimeOffset CheckedAt,
    int Up,
    int Down,
    IReadOnlyList<ConnectionCheck> Checks);
