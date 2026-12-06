using Mkt.Sync.Adapters.Probes;
using Mkt.Sync.Core.Connections;
using Mkt.Sync.Persistence;

namespace Mkt.Sync.Host.Api;

public static class ConnectionEndpoints
{
    public static void Map(WebApplication app)
    {
        app.MapGet("/v1/connections", (string? platform, AccountConnectionReader reader, AccountConnectionProbe probe, CancellationToken cancellationToken) =>
            CheckAsync(null, platform, reader, probe, cancellationToken));

        app.MapGet("/v1/accounts/{accountId}/connections", (string accountId, AccountConnectionReader reader, AccountConnectionProbe probe, CancellationToken cancellationToken) =>
            CheckAsync(accountId, null, reader, probe, cancellationToken));

        app.MapGet("/v1/accounts/{accountId}/connections/{platform}", (string accountId, string platform, AccountConnectionReader reader, AccountConnectionProbe probe, CancellationToken cancellationToken) =>
            CheckAsync(accountId, platform, reader, probe, cancellationToken));
    }

    private static async Task<IResult> CheckAsync(
        string? accountId,
        string? platform,
        AccountConnectionReader reader,
        AccountConnectionProbe probe,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(platform) && !ConnectionPlatforms.IsKnown(platform))
            return Results.BadRequest(new { error = "Plataforma desconhecida.", platforms = ConnectionPlatforms.All });

        var loaded = await reader.LoadAsync(accountId, platform, cancellationToken);
        if (!loaded.AccountFound)
            return Results.NotFound(new { error = "Conta não encontrada." });

        var checks = await probe.ProbeAllAsync(loaded.Targets, cancellationToken);
        return Results.Ok(new ConnectionReport(
            DateTimeOffset.UtcNow,
            checks.Count(check => check.State == ConnectionStates.Up),
            checks.Count(check => check.State == ConnectionStates.Down),
            checks));
    }
}
