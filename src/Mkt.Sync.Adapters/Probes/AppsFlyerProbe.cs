using Mkt.Sync.Core.AppsFlyer;
using Mkt.Sync.Core.Connections;

namespace Mkt.Sync.Adapters.Probes;

internal readonly record struct AppsFlyerAppList(bool Ok, int? Status, string? Error, IReadOnlyList<string> AppIds);

internal static class AppsFlyerProbe
{
    public const string RejectedToken =
        "A AppsFlyer recusou o token. Use um API token V2 criado por um admin da conta do anunciante.";

    public const string NoApps =
        "O token não listou apps. A lista só existe na conta do anunciante, não na conta de agência.";

    public static async Task<AppsFlyerAppList> ListAsync(HttpClient http, string token, CancellationToken cancellationToken)
    {
        using var request = ProbeHeaders.Json(HttpMethod.Get, AppsFlyerRules.AppsUrl, token);
        var result = await ProbeHttp.SendAsync(http, request, cancellationToken);
        if (result.Status is 401 or 403)
            return new AppsFlyerAppList(false, result.Status, RejectedToken, []);
        if (result.Status is < 200 or >= 300)
            return new AppsFlyerAppList(false, result.Status, ProbeHttp.DescribeFailure(result.Status, result.Body), []);

        var ids = AppsFlyerRules.ListedAppIds(result.Body);
        if (ids.Count == 0)
            return new AppsFlyerAppList(false, result.Status, NoApps, []);
        return new AppsFlyerAppList(true, result.Status, null, ids);
    }

    public static ConnectionCheck Decide(ConnectionTarget target, AppsFlyerAppList list)
    {
        if (!list.Ok)
            return ProbeResults.Down(target, list.Status, list.Error ?? "A AppsFlyer recusou a chamada.");
        if (!list.AppIds.Contains(target.Target, StringComparer.Ordinal))
            return ProbeResults.Down(target, list.Status, "O app " + target.Target + " não aparece na conta do anunciante.");
        return ProbeResults.Up(target, list.Status ?? 200);
    }
}
