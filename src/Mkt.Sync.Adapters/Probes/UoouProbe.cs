namespace Mkt.Sync.Adapters.Probes;

internal static class UoouProbe
{
    public static async Task<ConnectionCheck> Run(HttpClient http, ConnectionTarget target, CancellationToken cancellationToken)
    {
        var token = target.Field("token");
        var channel = target.Field("channelCode");
        var apiBase = target.Field("apiBase");
        if (string.IsNullOrWhiteSpace(token))
            return ProbeResults.Down(target, null, "Token da Uoou ausente.");
        if (string.IsNullOrWhiteSpace(channel))
            return ProbeResults.Down(target, null, "channelCode da Uoou ausente.");

        var baseUrl = string.IsNullOrWhiteSpace(apiBase)
            ? "https://api.uoou.com.br/api/v1"
            : apiBase.TrimEnd('/');
        using var request = ProbeHeaders.Json(HttpMethod.Get, baseUrl + "/orders/?page=1&limit=1");
        request.Headers.TryAddWithoutValidation("token", token);
        request.Headers.TryAddWithoutValidation("channelCode", channel);
        var result = await ProbeHttp.SendAsync(http, request, cancellationToken);
        return ProbeResults.FromHttp(target, result);
    }
}
