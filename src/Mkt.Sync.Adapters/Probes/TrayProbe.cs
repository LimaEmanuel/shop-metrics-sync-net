namespace Mkt.Sync.Adapters.Probes;

internal static class TrayProbe
{
    public static async Task<ConnectionCheck> Run(HttpClient http, ConnectionTarget target, CancellationToken cancellationToken)
    {
        var accessToken = target.Field("accessToken");
        var apiAddress = target.Field("apiAddress");
        if (string.IsNullOrWhiteSpace(apiAddress))
            return ProbeResults.Down(target, null, "api_address da Tray ausente.");
        if (string.IsNullOrWhiteSpace(accessToken))
            return ProbeResults.Down(target, null, "Access token da Tray ausente.");
        if (target.Field("expired") == "true")
            return ProbeResults.Down(target, null, "Token de acesso da Tray expirado.");

        var baseUrl = apiAddress.TrimEnd('/');
        var url = baseUrl + "/orders?limit=1&page=1&access_token=" + Uri.EscapeDataString(accessToken);
        using var request = ProbeHeaders.Json(HttpMethod.Get, url);
        var result = await ProbeHttp.SendAsync(http, request, cancellationToken);
        return ProbeResults.FromHttp(target, result);
    }
}
