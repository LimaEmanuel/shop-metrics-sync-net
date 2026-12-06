using System.Security.Cryptography;
using Mkt.Sync.Core.Connections;
using Mkt.Sync.Core.Crypto;
using Mkt.Sync.Core.Ecommerce;

namespace Mkt.Sync.Persistence.Ecommerce;

public sealed record UappiAccount(
    string Id,
    string Name,
    string TimeZone,
    string ApiBase,
    string ApiKey,
    string SecretKey,
    int? LookbackMonths);

public sealed class UappiAccountStore
{
    private readonly SyncDatabase _database;
    private readonly TokenProtector _protector;

    public UappiAccountStore(SyncDatabase database, TokenProtector protector)
    {
        _database = database;
        _protector = protector;
    }

    public async Task<UappiAccount> RequireAsync(string accountId, CancellationToken cancellationToken)
    {
        var row = await _database.ReadAsync(async (connection, ct) =>
        {
            const string sql = """
                SELECT id, name, timezone, ecommerce_platform, uappi_api_base,
                       uappi_api_key, uappi_secret_key, new_customer_lookback_months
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
                ApiBase = reader.IsDBNull(4) ? null : reader.GetString(4),
                ApiKey = reader.IsDBNull(5) ? null : reader.GetString(5),
                SecretKey = reader.IsDBNull(6) ? null : reader.GetString(6),
                Lookback = reader.IsDBNull(7) ? (int?)null : reader.GetInt32(7),
            }, ct);
            return rows.Count == 0 ? null : rows[0];
        }, cancellationToken);

        if (row is null
            || !string.Equals(row.Platform, "uappi", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(row.ApiKey)
            || string.IsNullOrWhiteSpace(row.SecretKey))
        {
            throw new InvalidOperationException("Integração Uappi não configurada");
        }

        var apiBase = UappiRules.NormalizeApiBase(row.ApiBase)
            ?? throw new InvalidOperationException(
                "URL base da API Uappi não configurada. Informe a base URL da loja (ex.: https://www.minhaloja.com.br/api).");

        return new UappiAccount(
            row.Id,
            row.Name,
            row.TimeZone ?? AccountTime.DefaultTimeZone,
            apiBase,
            ReadSecret(row.ApiKey),
            ReadSecret(row.SecretKey),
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
            throw new InvalidOperationException("Não foi possível ler a credencial Uappi.");
        }
    }
}
