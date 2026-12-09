using Mkt.Sync.Core.OpenAiAds;

namespace Mkt.Sync.Adapters.Probes;

internal static class OpenAiProbe
{
    public static async Task<ConnectionCheck> Run(HttpClient http, ConnectionTarget target, CancellationToken cancellationToken)
    {
        var apiKey = target.Field("apiKey");
        if (string.IsNullOrWhiteSpace(apiKey))
            return ProbeResults.Down(target, null, "API key do OpenAI Ads ausente.");

        using var request = ProbeHeaders.Json(HttpMethod.Get, OpenAiAdsRules.AccountUrl(), apiKey);
        var result = await ProbeHttp.SendAsync(http, request, cancellationToken);
        if (result.Status is < 200 or >= 300)
            return ProbeResults.FromHttp(target, result);

        var id = ProbeHttp.JsonString(result.Body, "id");
        if (string.IsNullOrWhiteSpace(id))
            return ProbeResults.Down(target, result.Status, "A OpenAI Ads não confirmou a conta.");
        if (!string.Equals(id, target.Target, StringComparison.Ordinal))
            return ProbeResults.Down(target, result.Status, "A API key responde, mas não é a conta vinculada.");

        return ProbeResults.Up(target, result.Status);
    }
}
