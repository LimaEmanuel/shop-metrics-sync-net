using System.Security.Cryptography;
using Mkt.Sync.Core.Connections;
using Mkt.Sync.Core.Crypto;
using Mkt.Sync.Persistence.Ecommerce;

namespace Mkt.Sync.Persistence.Merchant;

public sealed record MerchantAccount(
    string Id,
    string Name,
    string Timezone,
    string MerchantId,
    string ClientId,
    string ClientSecret,
    string RefreshToken);

public sealed class MerchantAccountStore
{
    private readonly SyncDatabase _database;
    private readonly TokenProtector _protector;

    public MerchantAccountStore(SyncDatabase database, TokenProtector protector)
    {
        _database = database;
        _protector = protector;
    }

    public async Task<MerchantAccount> RequireAsync(string accountId, CancellationToken cancellationToken)
    {
        var row = await _database.ReadAsync(async (connection, token) =>
        {
            var rows = await Sql.QueryAsync(
                connection,
                """
                SELECT a.id, a.name, a.timezone, a.google_merchant_center_id,
                       g.client_id, g.client_secret, g.refresh_token, g.status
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
                    reader.IsDBNull(7) ? null : reader.GetString(7)),
                token);
            return rows.Count == 0 ? null : rows[0];
        }, cancellationToken);

        if (row is null
            || string.IsNullOrWhiteSpace(row.MerchantId)
            || !string.Equals(row.Status, "connected", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(row.ClientId)
            || string.IsNullOrWhiteSpace(row.ClientSecret)
            || string.IsNullOrWhiteSpace(row.RefreshToken))
        {
            throw new InvalidOperationException("Conexão Merchant Center não configurada ou inativa para a conta " + accountId + ".");
        }

        return new MerchantAccount(
            row.Id,
            row.Name,
            string.IsNullOrWhiteSpace(row.Timezone) ? "America/Sao_Paulo" : row.Timezone,
            row.MerchantId.Trim(),
            row.ClientId.Trim(),
            ReadSecret(row.ClientSecret),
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
        string? Timezone,
        string? MerchantId,
        string? ClientId,
        string? ClientSecret,
        string? RefreshToken,
        string? Status);
}
