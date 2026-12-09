using System.Security.Cryptography;
using Mkt.Sync.Core.Connections;
using Mkt.Sync.Core.Crypto;
using Mkt.Sync.Persistence.Ecommerce;

namespace Mkt.Sync.Persistence.OpenAiAds;

public sealed record OpenAiAdsAccount(
    string Id,
    string Name,
    string? ReportingTimeZone,
    string? Currency,
    string ApiKey,
    string AdAccountId);

public sealed class OpenAiAdsAccountStore
{
    private readonly SyncDatabase _database;
    private readonly TokenProtector _protector;

    public OpenAiAdsAccountStore(SyncDatabase database, TokenProtector protector)
    {
        _database = database;
        _protector = protector;
    }

    public async Task<OpenAiAdsAccount> RequireAsync(string accountId, CancellationToken cancellationToken)
    {
        var row = await _database.ReadAsync(async (connection, token) =>
        {
            var rows = await Sql.QueryAsync(
                connection,
                """
                SELECT a.id, a.name, a.timezone, a.openai_ad_account_id,
                       c.api_key, c.status, c.currency_code, c.timezone, c.ad_account_id
                FROM accounts a
                JOIN openai_connections c ON c.id COLLATE utf8mb4_unicode_ci = a.openai_connection_id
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
                    reader.IsDBNull(8) ? null : reader.GetString(8)),
                token);
            return rows.Count == 0 ? null : rows[0];
        }, cancellationToken);

        if (row is null
            || !string.Equals(row.Status, "connected", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(row.ApiKey)
            || string.IsNullOrWhiteSpace(row.AdAccountId))
        {
            throw new InvalidOperationException("Conexão OpenAI Ads não configurada ou inativa para a conta " + accountId + ".");
        }

        var adAccountId = row.AdAccountId.Trim();
        if (!string.IsNullOrWhiteSpace(row.ConnectionAdAccountId)
            && !string.Equals(row.ConnectionAdAccountId.Trim(), adAccountId, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("A conexão OpenAI Ads aponta para outra conta de anúncio.");
        }

        var reporting = string.IsNullOrWhiteSpace(row.ConnectionTimeZone)
            ? row.AccountTimeZone?.Trim()
            : row.ConnectionTimeZone.Trim();
        if (string.IsNullOrWhiteSpace(reporting))
            reporting = null;

        return new OpenAiAdsAccount(
            row.Id,
            row.Name,
            reporting,
            string.IsNullOrWhiteSpace(row.Currency) ? null : row.Currency.Trim(),
            ReadSecret(row.ApiKey),
            adAccountId);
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
            throw new InvalidOperationException("Não foi possível ler a API key do OpenAI Ads.");
        }
    }

    private sealed record AccountRow(
        string Id,
        string Name,
        string? AccountTimeZone,
        string? AdAccountId,
        string? ApiKey,
        string? Status,
        string? Currency,
        string? ConnectionTimeZone,
        string? ConnectionAdAccountId);
}
