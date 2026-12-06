namespace Mkt.Sync.Adapters.Probes;

internal static class VtexProbe
{
    private static readonly string[] Paths =
    [
        "/api/catalog_system/pvt/sku/stockkeepingunitids?page=1&per_page=1",
        "/api/oms/pvt/orders?page=1&per_page=1",
        "/api/dataentities/",
    ];

    public static async Task<ConnectionCheck> Run(HttpClient http, ConnectionTarget target, CancellationToken cancellationToken)
    {
        var appKey = target.Field("appKey");
        var appToken = target.Field("appToken");
        var account = target.Target;
        if (string.IsNullOrWhiteSpace(account))
            return ProbeResults.Down(target, null, "Nome da conta VTEX ausente.");
        if (string.IsNullOrWhiteSpace(appKey) || string.IsNullOrWhiteSpace(appToken))
            return ProbeResults.Down(target, null, "App Key ou App Token da VTEX ausente.");

        var host = target.Field("environment") == "global"
            ? "https://" + account + ".myvtex.com"
            : "https://" + account + ".vtexcommercestable.com.br";

        int? lastStatus = null;
        foreach (var path in Paths)
        {
            using var request = ProbeHeaders.Json(HttpMethod.Get, host + path);
            request.Headers.TryAddWithoutValidation("X-VTEX-API-AppKey", appKey);
            request.Headers.TryAddWithoutValidation("X-VTEX-API-AppToken", appToken);
            var result = await ProbeHttp.SendAsync(http, request, cancellationToken);
            lastStatus = result.Status;
            var decision = Interpret(result.Status);
            if (decision == VtexDecision.Up)
                return ProbeResults.Up(target, result.Status);
            if (decision == VtexDecision.Down)
                return ProbeResults.Down(target, result.Status, ProbeHttp.DescribeFailure(result.Status, result.Body));
        }

        return ProbeResults.Down(
            target,
            lastStatus,
            lastStatus == 403
                ? "A VTEX autenticou, mas nenhuma rota de teste está liberada para essa chave (403)."
                : "Não foi possível validar a VTEX.");
    }

    internal static VtexDecision Interpret(int status) => status switch
    {
        200 or 404 => VtexDecision.Up,
        401 => VtexDecision.Down,
        403 => VtexDecision.Next,
        >= 500 => VtexDecision.Down,
        _ => VtexDecision.Next,
    };
}

internal enum VtexDecision
{
    Up,
    Down,
    Next,
}
