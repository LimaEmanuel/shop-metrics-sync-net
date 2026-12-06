using Mkt.Sync.Core.Connections;

namespace Mkt.Sync.Adapters.Probes;

internal static class MetaProbe
{
    public static async Task<ConnectionCheck> Run(HttpClient http, ConnectionTarget target, CancellationToken cancellationToken)
    {
        var token = target.Field("accessToken");
        if (string.IsNullOrWhiteSpace(token))
            return ProbeResults.Down(target, null, "Access token do Meta ausente.");

        var id = Uri.EscapeDataString(ConnectionIds.MetaAdAccount(target.Target));
        using var request = ProbeHeaders.Json(HttpMethod.Get, "https://graph.facebook.com/v25.0/" + id + "?fields=id", token);
        var result = await ProbeHttp.SendAsync(http, request, cancellationToken);
        return ProbeResults.FromHttp(target, result);
    }
}
