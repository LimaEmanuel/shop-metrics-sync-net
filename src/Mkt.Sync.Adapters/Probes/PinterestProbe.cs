namespace Mkt.Sync.Adapters.Probes;

internal static class PinterestProbe
{
    public static async Task<ConnectionCheck> Run(HttpClient http, ConnectionTarget target, CancellationToken cancellationToken)
    {
        var token = target.Field("accessToken");
        if (string.IsNullOrWhiteSpace(token))
            return ProbeResults.Down(target, null, "Access token do Pinterest ausente.");

        var url = "https://api.pinterest.com/v5/ad_accounts/" + Uri.EscapeDataString(target.Target);
        using var request = ProbeHeaders.Json(HttpMethod.Get, url, token);
        var result = await ProbeHttp.SendAsync(http, request, cancellationToken);
        return ProbeResults.FromHttp(target, result);
    }
}
