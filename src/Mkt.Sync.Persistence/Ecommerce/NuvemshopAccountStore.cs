using System.Security.Cryptography;
using Mkt.Sync.Core.Connections;
using Mkt.Sync.Core.Crypto;
using Mkt.Sync.Core.Ecommerce;

namespace Mkt.Sync.Persistence.Ecommerce;

public sealed record NuvemshopAccount(
    string Id,
    string Name,
    string TimeZone,
    string StoreId,
    string AccessToken,
    string ApiBase,
    string UserAgent,
    int? LookbackMonths);

public sealed class NuvemshopAccountStore
{
    private readonly SyncDatabase _database;
    private readonly TokenProtector _protector;
    private readonly string? _envApiBase;
    private readonly string? _envUserAgent;

    public NuvemshopAccountStore(
        SyncDatabase database,
        TokenProtector protector,
        string? envApiBase = null,
        string? envUserAgent = null)
    {
        _database = database;
        _protector = protector;
        _envApiBase = envApiBase;
        _envUserAgent = envUserAgent;
    }

    public async Task<NuvemshopAccount> RequireAsync(string accountId, CancellationToken cancellationToken)
    {
        var row = await _database.ReadAsync(async (connection, ct) =>
        {
            const string sql = """
                SELECT id, name, timezone, ecommerce_platform, nuvemshop_store_id,
                       nuvemshop_access_token, nuvemshop_last_verified_at, new_customer_lookback_months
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
                StoreId = reader.IsDBNull(4) ? null : reader.GetString(4),
                Token = reader.IsDBNull(5) ? null : reader.GetString(5),
                Verified = reader.IsDBNull(6) ? (DateTime?)null : reader.GetDateTime(6),
                Lookback = reader.IsDBNull(7) ? (int?)null : reader.GetInt32(7),
            }, ct);
            return rows.Count == 0 ? null : rows[0];
        }, cancellationToken);

        if (row is null
            || !string.Equals(row.Platform, "nuvemshop", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(row.StoreId)
            || string.IsNullOrWhiteSpace(row.Token)
            || row.Verified is null
            || !NuvemshopRules.IsValidStoreId(row.StoreId))
        {
            throw new InvalidOperationException("Integração Nuvemshop não configurada ou não verificada");
        }

        return new NuvemshopAccount(
            row.Id,
            row.Name,
            row.TimeZone ?? AccountTime.DefaultTimeZone,
            NuvemshopRules.NormalizeStoreId(row.StoreId),
            ReadSecret(row.Token),
            NuvemshopRules.BaseUrl(_envApiBase, row.StoreId),
            NuvemshopRules.UserAgent(_envUserAgent),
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
            throw new InvalidOperationException("Não foi possível ler a credencial Nuvemshop.");
        }
    }
}
