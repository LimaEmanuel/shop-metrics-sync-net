using System.Security.Cryptography;
using Mkt.Sync.Core.Connections;
using Mkt.Sync.Core.Crypto;
using Mkt.Sync.Core.Ecommerce;

namespace Mkt.Sync.Persistence.Ecommerce;

public sealed record TrayAccount(
    string Id,
    string Name,
    string TimeZone,
    string ApiAddress,
    string AccessToken,
    DateTime? AccessTokenExpiresAt,
    DateTime? RefreshTokenExpiresAt,
    int? LookbackMonths);

public sealed class TrayAccountStore
{
    private readonly SyncDatabase _database;
    private readonly TokenProtector _protector;

    public TrayAccountStore(SyncDatabase database, TokenProtector protector)
    {
        _database = database;
        _protector = protector;
    }

    public async Task<TrayAccount> RequireAsync(string accountId, CancellationToken cancellationToken)
    {
        var row = await _database.ReadAsync(async (connection, ct) =>
        {
            const string sql = """
                SELECT id, name, timezone, ecommerce_platform, tray_api_address,
                       tray_access_token, tray_refresh_token, tray_access_token_expires_at,
                       tray_refresh_token_expires_at, tray_last_verified_at, new_customer_lookback_months
                FROM accounts
                WHERE id = @p0
                LIMIT 1
                """;
            var rows = await Sql.QueryAsync(connection, sql, [accountId], reader => new
            {
                Id = reader.GetString(0),
                Name = reader.IsDBNull(1) ? "" : reader.GetString(1),
                TimeZone = reader.IsDBNull(2) ? null : reader.GetString(2),
                Platform = reader.IsDBNull(3) ? null : reader.GetString(3),
                ApiAddress = reader.IsDBNull(4) ? null : reader.GetString(4),
                AccessToken = reader.IsDBNull(5) ? null : reader.GetString(5),
                RefreshToken = reader.IsDBNull(6) ? null : reader.GetString(6),
                AccessExpires = reader.IsDBNull(7) ? (DateTime?)null : reader.GetDateTime(7),
                RefreshExpires = reader.IsDBNull(8) ? (DateTime?)null : reader.GetDateTime(8),
                Verified = reader.IsDBNull(9) ? (DateTime?)null : reader.GetDateTime(9),
                Lookback = reader.IsDBNull(10) ? (int?)null : reader.GetInt32(10),
            }, ct);
            return rows.Count == 0 ? null : rows[0];
        }, cancellationToken);

        var apiAddress = TrayRules.NormalizeApiAddress(row?.ApiAddress);
        if (row is null
            || !string.Equals(row.Platform, "tray", StringComparison.OrdinalIgnoreCase)
            || apiAddress is null
            || string.IsNullOrWhiteSpace(row.AccessToken)
            || string.IsNullOrWhiteSpace(row.RefreshToken)
            || row.Verified is null)
        {
            throw new InvalidOperationException("Integração Tray não configurada ou não autorizada");
        }

        return new TrayAccount(
            row.Id,
            row.Name,
            row.TimeZone ?? AccountTime.DefaultTimeZone,
            apiAddress,
            ReadSecret(row.AccessToken),
            row.AccessExpires,
            row.RefreshExpires,
            row.Lookback);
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
            throw new InvalidOperationException("Não foi possível ler a credencial Tray.");
        }
    }
}
