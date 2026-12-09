using System.Security.Cryptography;
using Mkt.Sync.Core.Connections;
using Mkt.Sync.Core.Crypto;
using Mkt.Sync.Core.MicrosoftAds;
using Mkt.Sync.Persistence.Ecommerce;

namespace Mkt.Sync.Persistence.MicrosoftAds;

public sealed record MicrosoftAdsAccount(
    string Id,
    string Name,
    string? TimeZone,
    MicrosoftAdsCredential Credential);

public sealed class MicrosoftAdsAccountStore
{
    private readonly SyncDatabase _database;
    private readonly TokenProtector _protector;

    public MicrosoftAdsAccountStore(SyncDatabase database, TokenProtector protector)
    {
        _database = database;
        _protector = protector;
    }

    public async Task<MicrosoftAdsAccount> RequireAsync(string accountId, CancellationToken cancellationToken)
    {
        var row = await _database.ReadAsync(async (connection, token) =>
        {
            var rows = await Sql.QueryAsync(
                connection,
                """
                SELECT a.id, a.name, a.timezone, a.microsoft_ad_account_id, a.microsoft_customer_id,
                       c.client_id, c.client_secret, c.developer_token, c.refresh_token, c.status
                FROM accounts a
                JOIN microsoft_connections c ON c.id COLLATE utf8mb4_unicode_ci = a.microsoft_connection_id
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
                    reader.IsDBNull(6) ? null : reader.GetString(6),
                    reader.IsDBNull(7) ? null : reader.GetString(7),
                    reader.IsDBNull(8) ? null : reader.GetString(8),
                    reader.IsDBNull(9) ? null : reader.GetString(9)),
                token);
            return rows.Count == 0 ? null : rows[0];
        }, cancellationToken);

        if (row is null
            || !string.Equals(row.Status, "connected", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(row.ClientId)
            || string.IsNullOrWhiteSpace(row.ClientSecret)
            || string.IsNullOrWhiteSpace(row.DeveloperToken)
            || string.IsNullOrWhiteSpace(row.RefreshToken)
            || string.IsNullOrWhiteSpace(row.AdAccountId))
        {
            throw new InvalidOperationException("Conexão Microsoft não configurada ou inativa para a conta " + accountId + ".");
        }

        return new MicrosoftAdsAccount(
            row.Id,
            row.Name,
            row.TimeZone,
            new MicrosoftAdsCredential(
                row.ClientId.Trim(),
                ReadSecret(row.ClientSecret),
                ReadSecret(row.RefreshToken),
                ReadSecret(row.DeveloperToken),
                string.IsNullOrWhiteSpace(row.CustomerId) ? null : row.CustomerId.Trim(),
                row.AdAccountId.Trim()));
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
            throw new InvalidOperationException("Não foi possível ler a credencial da Microsoft.");
        }
    }

    private sealed record AccountRow(
        string Id,
        string Name,
        string? TimeZone,
        string? AdAccountId,
        string? CustomerId,
        string? ClientId,
        string? ClientSecret,
        string? DeveloperToken,
        string? RefreshToken,
        string? Status);
}
