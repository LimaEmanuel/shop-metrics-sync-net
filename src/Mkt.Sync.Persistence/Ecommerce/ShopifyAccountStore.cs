using System.Security.Cryptography;
using Mkt.Sync.Core.Connections;
using Mkt.Sync.Core.Crypto;

namespace Mkt.Sync.Persistence.Ecommerce;

public sealed record ShopifyAccount(
    string Id,
    string Name,
    string TimeZone,
    string Domain,
    string AccessToken,
    int? LookbackMonths);

public sealed class ShopifyAccountStore
{
    private readonly SyncDatabase _database;
    private readonly TokenProtector _protector;

    public ShopifyAccountStore(SyncDatabase database, TokenProtector protector)
    {
        _database = database;
        _protector = protector;
    }

    public async Task<ShopifyAccount> RequireAsync(string accountId, CancellationToken cancellationToken)
    {
        var row = await _database.ReadAsync(async (connection, ct) =>
        {
            const string sql = """
                SELECT id, name, timezone, ecommerce_platform, shopify_myshopify_domain,
                       shopify_admin_access_token, shopify_last_verified_at, new_customer_lookback_months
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
                Domain = reader.IsDBNull(4) ? null : reader.GetString(4),
                Token = reader.IsDBNull(5) ? null : reader.GetString(5),
                Verified = !reader.IsDBNull(6),
                Lookback = reader.IsDBNull(7) ? (int?)null : reader.GetInt32(7),
            }, ct);
            return rows.Count == 0 ? null : rows[0];
        }, cancellationToken);

        if (row is null
            || !string.Equals(row.Platform, "shopify", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(row.Domain)
            || string.IsNullOrWhiteSpace(row.Token)
            || !row.Verified)
        {
            throw new InvalidOperationException("Integração Shopify não configurada ou não verificada");
        }

        var domain = ConnectionIds.ShopifyDomain(row.Domain)
            ?? throw new InvalidOperationException("Domínio Shopify inválido. Use o formato loja.myshopify.com.");

        return new ShopifyAccount(
            row.Id,
            row.Name,
            row.TimeZone ?? "America/Sao_Paulo",
            domain,
            ReadToken(row.Token),
            row.Lookback);
    }

    private string ReadToken(string stored)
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
            throw new InvalidOperationException("Não foi possível ler a credencial Shopify.");
        }
    }
}
