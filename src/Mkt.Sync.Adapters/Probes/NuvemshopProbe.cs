namespace Mkt.Sync.Adapters.Probes;

internal static class NuvemshopProbe
{
    public static async Task<ConnectionCheck> Run(HttpClient http, ConnectionTarget target, CancellationToken cancellationToken)
    {
        var token = target.Field("accessToken");
        if (string.IsNullOrWhiteSpace(target.Target) || !target.Target.All(char.IsDigit))
            return ProbeResults.Down(target, null, "store_id da Nuvemshop inválido.");
        if (string.IsNullOrWhiteSpace(token))
            return ProbeResults.Down(target, null, "Access token da Nuvemshop ausente.");

        using var request = ProbeHeaders.Json(HttpMethod.Get, "https://api.tiendanube.com/v1/" + target.Target + "/store");
        request.Headers.TryAddWithoutValidation("Authentication", "bearer " + token);
        request.Headers.TryAddWithoutValidation("User-Agent", "mkt-dashboard (emanuel@increase.com.br)");
        var result = await ProbeHttp.SendAsync(http, request, cancellationToken);
        return ProbeResults.FromHttp(target, result);
    }
}
