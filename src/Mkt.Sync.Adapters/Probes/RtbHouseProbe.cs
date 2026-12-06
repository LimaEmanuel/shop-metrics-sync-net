using System.Net.Http.Headers;
using System.Text;

namespace Mkt.Sync.Adapters.Probes;

internal static class RtbHouseProbe
{
    public static async Task<ConnectionCheck> Run(HttpClient http, ConnectionTarget target, CancellationToken cancellationToken)
    {
        var email = target.Field("email");
        var password = target.Field("password");
        if (string.IsNullOrWhiteSpace(email) || string.IsNullOrWhiteSpace(password))
            return ProbeResults.Down(target, null, "Credencial da RTB House ausente.");

        var url = "https://api.panel.rtbhouse.com/v5/advertisers/" + Uri.EscapeDataString(target.Target);
        using var request = ProbeHeaders.Json(HttpMethod.Get, url);
        var basic = Convert.ToBase64String(Encoding.UTF8.GetBytes(email + ":" + password));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", basic);
        var result = await ProbeHttp.SendAsync(http, request, cancellationToken);
        return ProbeResults.FromHttp(target, result);
    }
}
