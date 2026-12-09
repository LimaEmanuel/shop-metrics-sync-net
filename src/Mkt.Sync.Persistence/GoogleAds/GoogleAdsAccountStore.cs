using System.Security.Cryptography;
using Mkt.Sync.Core.Connections;
using Mkt.Sync.Core.Crypto;
using Mkt.Sync.Persistence.Ecommerce;

namespace Mkt.Sync.Persistence.GoogleAds;

public sealed record GoogleAdsAccount(
    string Id,
    string Name,
    string? TimeZone,
    string CustomerId,
    string? LoginCustomerId,
    string ClientId,
    string ClientSecret,
    string DeveloperToken,
    string RefreshToken);

public sealed class GoogleAdsAccountStore
{
    private readonly SyncDatabase _database;
    private readonly TokenProtector _protector;

    public GoogleAdsAccountStore(SyncDatabase database, TokenProtector protector)
    {
        _database = database;
        _protector = protector;
    }

    public async Task<GoogleAdsAccount> RequireAsync(string accountId, CancellationToken cancellationToken)
    {
        var row = await _database.ReadAsync(async (connection, token) =>
        {
            var rows = await Sql.QueryAsync(
                connection,
                """
                SELECT a.id, a.name, a.timezone, a.google_ads_customer_id, a.google_ads_login_customer_id,
                       g.client_id, g.client_secret, g.developer_token, g.refresh_token, g.status
                FROM accounts a
                JOIN google_connections g ON g.id COLLATE utf8mb4_unicode_ci = a.google_connection_id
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
            || string.IsNullOrWhiteSpace(row.CustomerId)
            || !string.Equals(row.Status, "connected", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(row.ClientId)
            || string.IsNullOrWhiteSpace(row.ClientSecret)
            || string.IsNullOrWhiteSpace(row.DeveloperToken)
            || string.IsNullOrWhiteSpace(row.RefreshToken))
        {
            throw new InvalidOperationException("Conexão Google Ads não configurada ou inativa para a conta " + accountId + ".");
        }

        var login = string.IsNullOrWhiteSpace(row.LoginCustomerId) ? null : ConnectionIds.GoogleCustomer(row.LoginCustomerId);
        return new GoogleAdsAccount(
            row.Id,
            row.Name,
            row.TimeZone,
            ConnectionIds.GoogleCustomer(row.CustomerId),
            string.IsNullOrWhiteSpace(login) ? null : login,
            row.ClientId.Trim(),
            ReadSecret(row.ClientSecret),
            ReadSecret(row.DeveloperToken),
            ReadSecret(row.RefreshToken));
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
            throw new InvalidOperationException("Não foi possível ler a credencial Google.");
        }
    }

    private sealed record AccountRow(
        string Id,
        string Name,
        string? TimeZone,
        string? CustomerId,
        string? LoginCustomerId,
        string? ClientId,
        string? ClientSecret,
        string? DeveloperToken,
        string? RefreshToken,
        string? Status);
}
