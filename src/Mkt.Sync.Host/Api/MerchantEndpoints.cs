using Mkt.Sync.Adapters.Merchant;
using Mkt.Sync.Adapters.Probes;
using Mkt.Sync.Core.Connections;
using Mkt.Sync.Core.Crypto;
using Mkt.Sync.Core.Http;
using Mkt.Sync.Core.Merchant;
using Mkt.Sync.Persistence;
using Mkt.Sync.Persistence.Merchant;

namespace Mkt.Sync.Host.Api;

public static class MerchantEndpoints
{
    public static void Map(WebApplication app)
    {
        app.MapGet("/v1/accounts/{accountId}/merchant", GetAsync);
    }

    private static async Task<IResult> GetAsync(
        string accountId,
        string? from,
        string? to,
        string? sortBy,
        SyncDatabase database,
        TokenProtector protector,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(from) || string.IsNullOrWhiteSpace(to))
            return Results.BadRequest(new { error = "Parâmetros from e to são obrigatórios (YYYY-MM-DD)." });

        string sort;
        try
        {
            sort = MerchantRules.NormalizeSort(sortBy);
            MerchantRules.PerformanceQuery(from, to);
        }
        catch (ArgumentException ex)
        {
            return Results.BadRequest(new { error = ex.Message });
        }

        MerchantAccount account;
        try
        {
            account = await new MerchantAccountStore(database, protector).RequireAsync(accountId, cancellationToken);
        }
        catch (InvalidOperationException ex)
        {
            return Results.NotFound(new { error = ex.Message });
        }

        using var http = SyncHttp.Create(maxConnectionsPerServer: 8);
        using var client = new MerchantClient(http, Token(http, account), account.MerchantId);
        try
        {
            var report = await new MerchantCollector(client).CollectAsync(from, to, sort, cancellationToken);
            return Results.Ok(report);
        }
        catch (MerchantGcpNotRegisteredException)
        {
            return Results.Ok(MerchantRules.Unregistered(sort));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status502BadGateway);
        }
    }

    private static Func<bool, CancellationToken, Task<string>> Token(HttpClient http, MerchantAccount account)
    {
        var access = "";
        var issued = DateTime.MinValue;
        return async (force, cancellationToken) =>
        {
            if (!force && access.Length > 0 && DateTime.UtcNow - issued < MerchantRules.TokenLifetime)
                return access;

            access = await GoogleProbe.RefreshAsync(http, new ConnectionTarget
            {
                AccountId = account.Id,
                AccountName = account.Name,
                AccountStatus = "active",
                Platform = MerchantRules.Platform,
                Target = account.MerchantId,
                Fields = new Dictionary<string, string>
                {
                    ["clientId"] = account.ClientId,
                    ["clientSecret"] = account.ClientSecret,
                    ["refreshToken"] = account.RefreshToken,
                },
            }, cancellationToken);
            issued = DateTime.UtcNow;
            return access;
        };
    }
}
