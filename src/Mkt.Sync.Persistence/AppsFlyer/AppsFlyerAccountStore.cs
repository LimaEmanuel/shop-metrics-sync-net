using System.Security.Cryptography;
using Mkt.Sync.Core.AppsFlyer;
using Mkt.Sync.Core.Connections;
using Mkt.Sync.Core.Crypto;
using Mkt.Sync.Core.Ecommerce;
using Mkt.Sync.Persistence.Ecommerce;

namespace Mkt.Sync.Persistence.AppsFlyer;

public sealed record AppsFlyerAccount(
    string Id,
    string Name,
    string TimeZone,
    string Currency,
    string PurchaseEvent,
    IReadOnlyList<AppsFlyerAppRef> Apps,
    string ApiToken);

public sealed class AppsFlyerAccountStore
{
    private readonly SyncDatabase _database;
    private readonly TokenProtector _protector;

    public AppsFlyerAccountStore(SyncDatabase database, TokenProtector protector)
    {
        _database = database;
        _protector = protector;
    }

    public async Task<AppsFlyerAccount> RequireAsync(string accountId, CancellationToken cancellationToken)
    {
        var row = await _database.ReadAsync(async (connection, token) =>
        {
            var rows = await Sql.QueryAsync(
                connection,
                """
                SELECT a.id, a.name, a.timezone, a.currency, a.appsflyer_purchase_event, c.api_token, c.status
                FROM accounts a
                JOIN appsflyer_connections c ON c.id COLLATE utf8mb4_unicode_ci = a.appsflyer_connection_id
                WHERE a.id = @p0
                LIMIT 1
                """,
                [accountId],
                reader => new AccountRow(
                    reader.GetString(0),
                    reader.IsDBNull(1) ? "" : reader.GetString(1),
                    reader.IsDBNull(2) ? null : reader.GetString(2),
                    reader.IsDBNull(3) ? null : reader.GetString(3),
                    reader.IsDBNull(4) ? null : reader.GetString(4),
                    reader.IsDBNull(5) ? null : reader.GetString(5),
                    reader.IsDBNull(6) ? null : reader.GetString(6)),
                token);
            if (rows.Count == 0)
                return ((AccountRow Row, IReadOnlyList<AppsFlyerAppRef> Apps)?)null;

            var apps = await Sql.QueryAsync(
                connection,
                """
                SELECT app_id, name
                FROM account_appsflyer_apps
                WHERE account_id = @p0
                ORDER BY created_at ASC, app_id ASC
                """,
                [accountId],
                reader => new AppsFlyerAppRef(reader.GetString(0), reader.IsDBNull(1) ? reader.GetString(0) : reader.GetString(1)),
                token);
            return (rows[0], apps);
        }, cancellationToken);

        if (row is null
            || string.Equals(row.Value.Row.Status, "error", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(row.Value.Row.ApiToken)
            || row.Value.Apps.Count == 0)
        {
            throw new InvalidOperationException("Conexão AppsFlyer sem token ou sem app ligado para a conta " + accountId + ".");
        }

        return new AppsFlyerAccount(
            row.Value.Row.Id,
            row.Value.Row.Name,
            AccountTime.NormalizeTimeZone(row.Value.Row.TimeZone),
            AppsFlyerRules.CurrencyOrDefault(row.Value.Row.Currency),
            AppsFlyerRules.PurchaseEventOrDefault(row.Value.Row.PurchaseEvent),
            row.Value.Apps,
            ReadSecret(row.Value.Row.ApiToken));
    }

    private string ReadSecret(string stored)
    {
        var value = stored.Trim();
        if (!ConnectionIds.LooksEncrypted(value))
            return value;

        try
        {
            return _protector.Decrypt(value);
        }
        catch (CryptographicException)
        {
            throw new InvalidOperationException("Não foi possível ler o token da AppsFlyer.");
        }
    }

    private sealed record AccountRow(
        string Id,
        string Name,
        string? TimeZone,
        string? Currency,
        string? PurchaseEvent,
        string? ApiToken,
        string? Status);
}
