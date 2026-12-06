using System.Text.Json;
using Mkt.Sync.Core.Connections;

namespace Mkt.Sync.Adapters.Probes;

internal static class TikTokProbe
{
    public static async Task<ConnectionCheck> Run(HttpClient http, ConnectionTarget target, CancellationToken cancellationToken)
    {
        var token = target.Field("accessToken");
        if (string.IsNullOrWhiteSpace(token))
            return ProbeResults.Down(target, null, "Access token do TikTok ausente.");

        var ids = JsonSerializer.Serialize(new[] { target.Target });
        var url = "https://business-api.tiktok.com/open_api/v1.3/advertiser/info/?advertiser_ids="
            + Uri.EscapeDataString(ids)
            + "&fields="
            + Uri.EscapeDataString("[\"advertiser_id\"]");
        using var request = ProbeHeaders.Json(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("Access-Token", token);
        var result = await ProbeHttp.SendAsync(http, request, cancellationToken);
        if (result.Status is < 200 or >= 300)
            return ProbeResults.FromHttp(target, result);

        var code = ProbeHttp.JsonString(result.Body, "code");
        if (code is not null && code != "0")
        {
            var message = ProbeHttp.JsonString(result.Body, "message") ?? "O TikTok recusou a chamada.";
            return ProbeResults.Down(target, result.Status, message);
        }

        return ProbeResults.Up(target, result.Status);
    }
}
