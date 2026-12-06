using System.Security.Cryptography;
using Mkt.Sync.Core.Connections;
using Mkt.Sync.Core.Crypto;
using Mkt.Sync.Core.Ecommerce;

namespace Mkt.Sync.Persistence.Ecommerce;

public sealed record UoouAccount(
    string Id,
    string Name,
    string TimeZone,
    string ApiBase,
    string Token,
    string ChannelCode,
    string? StoreUrl,
    bool ExcludeExchangeCredit,
    int? LookbackMonths);

public sealed class UoouAccountStore
{
    private readonly SyncDatabase _database;
    private readonly TokenProtector _protector;
    private readonly string? _envApiBase;

    public UoouAccountStore(SyncDatabase database, TokenProtector protector, string? envApiBase = null)
    {
        _database = database;
        _protector = protector;
        _envApiBase = envApiBase;
    }

    public async Task<UoouAccount> RequireAsync(string accountId, CancellationToken cancellationToken)
    {
        var row = await _database.ReadAsync(async (connection, ct) =>
        {
            const string sql = """
                SELECT id, name, timezone, ecommerce_platform, uoou_token, uoou_channel_code,
                       uoou_api_base, uoou_store_url, uoou_last_verified_at,
                       new_customer_lookback_months, order_filters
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
                Token = reader.IsDBNull(4) ? null : reader.GetString(4),
                ChannelCode = reader.IsDBNull(5) ? null : reader.GetString(5),
                ApiBase = reader.IsDBNull(6) ? null : reader.GetString(6),
                StoreUrl = reader.IsDBNull(7) ? null : reader.GetString(7),
                Verified = reader.IsDBNull(8) ? (DateTime?)null : reader.GetDateTime(8),
                Lookback = reader.IsDBNull(9) ? (int?)null : reader.GetInt32(9),
                OrderFilters = reader.IsDBNull(10) ? null : reader.GetString(10),
            }, ct);
            return rows.Count == 0 ? null : rows[0];
        }, cancellationToken);

        if (row is null
            || !string.Equals(row.Platform, "uoou", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(row.Token)
            || string.IsNullOrWhiteSpace(row.ChannelCode)
            || row.Verified is null)
        {
            throw new InvalidOperationException("Integração Uoou não configurada ou não verificada");
        }

        return new UoouAccount(
            row.Id,
            row.Name,
            row.TimeZone ?? AccountTime.DefaultTimeZone,
            UoouRules.ResolveApiBase(row.ApiBase, _envApiBase),
            ReadSecret(row.Token),
            UoouRules.NormalizeChannelCode(row.ChannelCode),
            UoouRules.BlankToNull(row.StoreUrl),
            UoouRules.ExcludeExchangeCredit(row.OrderFilters),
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
            throw new InvalidOperationException("Não foi possível ler a credencial Uoou.");
        }
    }
}
