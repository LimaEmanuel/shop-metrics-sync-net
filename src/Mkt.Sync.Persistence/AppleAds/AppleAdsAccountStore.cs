using System.Security.Cryptography;
using Mkt.Sync.Core.AppleAds;
using Mkt.Sync.Core.Connections;
using Mkt.Sync.Core.Crypto;
using Mkt.Sync.Persistence.Ecommerce;

namespace Mkt.Sync.Persistence.AppleAds;

public sealed record AppleAdsAccount(
    string Id,
    string Name,
    string AdAccountId,
    string Currency,
    string ReportingTimezone,
    string StoreTimezone,
    IReadOnlyList<AppleAdsFamily> Families,
    AppleAdsCredentials Credentials);

public sealed class AppleAdsAccountStore
{
    private readonly SyncDatabase _database;
    private readonly TokenProtector _protector;

    public AppleAdsAccountStore(SyncDatabase database, TokenProtector protector)
    {
        _database = database;
        _protector = protector;
    }

    public async Task<AppleAdsAccount> RequireAsync(string accountId, CancellationToken cancellationToken)
    {
        var row = await _database.ReadAsync(async (connection, token) =>
        {
            var rows = await Sql.QueryAsync(
                connection,
                """
                SELECT a.id, a.name, a.timezone, a.apple_ads_ad_account_id, a.apple_ads_timezone,
                       a.apple_ads_currency, a.apple_ads_report_family,
                       c.client_id, c.team_id, c.key_id, c.private_key, c.status
                FROM accounts a
                JOIN apple_ads_connections c ON c.id COLLATE utf8mb4_unicode_ci = a.apple_ads_connection_id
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
                    reader.IsDBNull(9) ? null : reader.GetString(9),
                    reader.IsDBNull(10) ? null : reader.GetString(10),
                    reader.IsDBNull(11) ? null : reader.GetString(11)),
                token);
            return rows.Count == 0 ? null : rows[0];
        }, cancellationToken);

        if (row is null
            || !string.Equals(row.Status, "connected", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(row.AdAccountId)
            || string.IsNullOrWhiteSpace(row.ClientId)
            || string.IsNullOrWhiteSpace(row.TeamId)
            || string.IsNullOrWhiteSpace(row.KeyId)
            || string.IsNullOrWhiteSpace(row.PrivateKey))
        {
            throw new InvalidOperationException("Conexão Apple Ads não configurada ou inativa para a conta " + accountId + ".");
        }

        var currency = (row.Currency ?? "").Trim().ToUpperInvariant();
        if (currency.Length != 3 || currency.Any(letter => letter is < 'A' or > 'Z'))
            throw new InvalidOperationException("Moeda da ad account Apple Ads ausente ou inválida.");

        var reporting = RequireZone(row.ReportingTimezone, "da ad account");
        var store = RequireZone(row.StoreTimezone, "da loja");
        var families = AppleAdsRules.FamiliesOf(row.ReportFamily);
        var credentials = new AppleAdsCredentials(
            row.ClientId.Trim(),
            row.TeamId.Trim(),
            row.KeyId.Trim(),
            ReadSecret(row.PrivateKey));
        return new AppleAdsAccount(
            row.Id,
            row.Name,
            row.AdAccountId.Trim(),
            currency,
            reporting,
            store,
            families,
            credentials);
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
            throw new InvalidOperationException("Não foi possível ler a chave privada da Apple Ads.");
        }
    }

    private static string RequireZone(string? value, string label)
    {
        var zone = value?.Trim() ?? "";
        if (zone.Length == 0)
            throw new InvalidOperationException("Fuso " + label + " da Apple Ads ausente.");
        try
        {
            TimeZoneInfo.FindSystemTimeZoneById(zone);
        }
        catch (TimeZoneNotFoundException)
        {
            throw new InvalidOperationException("Fuso " + label + " da Apple Ads inválido.");
        }
        catch (InvalidTimeZoneException)
        {
            throw new InvalidOperationException("Fuso " + label + " da Apple Ads inválido.");
        }

        return zone;
    }

    private sealed record AccountRow(
        string Id,
        string Name,
        string? StoreTimezone,
        string? AdAccountId,
        string? ReportingTimezone,
        string? Currency,
        string? ReportFamily,
        string? ClientId,
        string? TeamId,
        string? KeyId,
        string? PrivateKey,
        string? Status);
}
