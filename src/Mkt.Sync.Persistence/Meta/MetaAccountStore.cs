using System.Security.Cryptography;
using Mkt.Sync.Core.Connections;
using Mkt.Sync.Core.Crypto;
using Mkt.Sync.Core.Meta;
using Mkt.Sync.Persistence.Ecommerce;

namespace Mkt.Sync.Persistence.Meta;

public sealed record MetaAccount(
    string Id,
    string Name,
    string AccessToken,
    IReadOnlyList<string> AdAccountIds,
    /// <summary>Fuso da conta. É dele que sai o fim do dia em <c>DaySettle</c>.</summary>
    string? TimeZone);

public sealed class MetaAccountStore
{
    private readonly SyncDatabase _database;
    private readonly TokenProtector _protector;

    public MetaAccountStore(SyncDatabase database, TokenProtector protector)
    {
        _database = database;
        _protector = protector;
    }

    public async Task<MetaAccount> RequireAsync(string accountId, CancellationToken cancellationToken)
    {
        var row = await _database.ReadAsync(async (connection, token) =>
        {
            var rows = await Sql.QueryAsync(
                connection,
                """
                SELECT a.id, a.name, a.meta_ad_account_id, c.access_token, c.status, a.timezone
                FROM accounts a
                JOIN meta_connections c ON c.id COLLATE utf8mb4_unicode_ci = a.meta_connection_id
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
                    reader.IsDBNull(5) ? null : reader.GetString(5)),
                token);
            return rows.Count == 0 ? null : rows[0];
        }, cancellationToken);

        if (row is null
            || !string.Equals(row.Status, "connected", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(row.AccessToken)
            || string.IsNullOrWhiteSpace(row.AdAccountId))
        {
            throw new InvalidOperationException("Conexão Meta não configurada ou inativa para a conta " + accountId + ".");
        }

        var extras = await _database.ReadAsync(async (connection, token) =>
            await Sql.QueryAsync(
                connection,
                """
                SELECT ad_account_id
                FROM account_meta_ad_accounts
                WHERE account_id = @p0
                ORDER BY created_at, ad_account_id
                """,
                [accountId],
                reader => reader.IsDBNull(0) ? "" : reader.GetString(0),
                token), cancellationToken);

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var ids = new List<string>();
        foreach (var raw in new[] { row.AdAccountId }.Concat(extras))
        {
            if (string.IsNullOrWhiteSpace(raw))
                continue;
            var act = MetaRules.ActId(raw);
            if (!seen.Add(MetaRules.NumericId(act)))
                continue;
            ids.Add(act);
        }

        if (ids.Count == 0)
            throw new InvalidOperationException("Conexão Meta sem conta de anúncio para a conta " + accountId + ".");

        return new MetaAccount(row.Id, row.Name, ReadSecret(row.AccessToken), ids, row.TimeZone);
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
            throw new InvalidOperationException("Não foi possível ler o token do Meta.");
        }
    }

    private sealed record AccountRow(
        string Id,
        string Name,
        string? AdAccountId,
        string? AccessToken,
        string? Status,
        string? TimeZone);
}
