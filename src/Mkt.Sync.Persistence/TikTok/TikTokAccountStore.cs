using System.Security.Cryptography;
using Mkt.Sync.Core.Connections;
using Mkt.Sync.Core.Crypto;
using Mkt.Sync.Persistence.Ecommerce;

namespace Mkt.Sync.Persistence.TikTok;

public sealed record TikTokAccount(
    string Id,
    string Name,
    string? TimeZone,
    string AccessToken,
    string AdvertiserId);

public sealed class TikTokAccountStore
{
    private readonly SyncDatabase _database;
    private readonly TokenProtector _protector;

    public TikTokAccountStore(SyncDatabase database, TokenProtector protector)
    {
        _database = database;
        _protector = protector;
    }

    public async Task<TikTokAccount> RequireAsync(string accountId, CancellationToken cancellationToken)
    {
        var row = await _database.ReadAsync(async (connection, token) =>
        {
            var rows = await Sql.QueryAsync(
                connection,
                """
                SELECT a.id, a.name, a.timezone, a.tiktok_ad_account_id, c.access_token, c.status
                FROM accounts a
                JOIN tiktok_connections c ON c.id COLLATE utf8mb4_unicode_ci = a.tiktok_connection_id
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
            || string.IsNullOrWhiteSpace(row.AdvertiserId))
        {
            throw new InvalidOperationException("Conexão TikTok não configurada ou inativa para a conta " + accountId + ".");
        }

        return new TikTokAccount(row.Id, row.Name, row.TimeZone, ReadSecret(row.AccessToken), row.AdvertiserId.Trim());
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
            throw new InvalidOperationException("Não foi possível ler o token do TikTok.");
        }
    }

    private sealed record AccountRow(
        string Id,
        string Name,
        string? TimeZone,
        string? AdvertiserId,
        string? AccessToken,
        string? Status);
}
