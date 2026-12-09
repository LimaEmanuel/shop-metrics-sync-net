using System.Security.Cryptography;
using Mkt.Sync.Core.Connections;
using Mkt.Sync.Core.Crypto;
using Mkt.Sync.Core.RtbHouse;
using Mkt.Sync.Persistence.Ecommerce;

namespace Mkt.Sync.Persistence.RtbHouse;

public sealed record RtbHouseAccount(
    string Id,
    string Name,
    string? TimeZone,
    string Email,
    string Password,
    IReadOnlyList<RtbHouseAdvertiserScope> Advertisers);

public sealed class RtbHouseAccountStore
{
    private readonly SyncDatabase _database;
    private readonly TokenProtector _protector;

    public RtbHouseAccountStore(SyncDatabase database, TokenProtector protector)
    {
        _database = database;
        _protector = protector;
    }

    public async Task<RtbHouseAccount> RequireAsync(string accountId, CancellationToken cancellationToken)
    {
        var row = await _database.ReadAsync(async (connection, token) =>
        {
            var rows = await Sql.QueryAsync(
                connection,
                """
                SELECT a.id, a.name, a.timezone, a.rtb_house_advertiser_hash, a.rtb_house_advertiser_name,
                       c.email, c.password, c.status
                FROM accounts a
                JOIN rtb_house_connections c ON c.id COLLATE utf8mb4_unicode_ci = a.rtb_house_connection_id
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
            || !string.Equals(row.Status, "connected", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(row.Email)
            || string.IsNullOrWhiteSpace(row.Password)
            || string.IsNullOrWhiteSpace(row.AdvertiserHash))
        {
            throw new InvalidOperationException("Conexão RTB House não configurada ou inativa para a conta " + accountId + ".");
        }

        var primary = row.AdvertiserHash.Trim();
        var advertisers = new List<RtbHouseAdvertiserScope>
        {
            new(primary, Blank(row.AdvertiserName), false),
        };
        var seen = new HashSet<string>(StringComparer.Ordinal) { primary };
        var extras = await _database.ReadAsync(async (connection, token) =>
            await Sql.QueryAsync(
                connection,
                """
                SELECT advertiser_hash, advertiser_name
                FROM account_rtb_house_advertisers
                WHERE account_id = @p0
                ORDER BY created_at
                """,
                [accountId],
                reader => new ExtraRow(
                    reader.IsDBNull(0) ? "" : reader.GetString(0),
                    reader.IsDBNull(1) ? null : reader.GetString(1)),
                token), cancellationToken);

        foreach (var extra in extras)
        {
            var hash = extra.Hash.Trim();
            if (hash.Length == 0 || !seen.Add(hash))
                continue;
            advertisers.Add(new RtbHouseAdvertiserScope(hash, Blank(extra.Name), true));
        }

        return new RtbHouseAccount(row.Id, row.Name, row.TimeZone, row.Email.Trim(), ReadSecret(row.Password), advertisers);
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
            throw new InvalidOperationException("Não foi possível ler a senha da RTB House.");
        }
    }

    private static string? Blank(string? value)
    {
        var trimmed = value?.Trim();
        return string.IsNullOrEmpty(trimmed) ? null : trimmed;
    }

    private sealed record AccountRow(
        string Id,
        string Name,
        string? TimeZone,
        string? AdvertiserHash,
        string? AdvertiserName,
        string? Email,
        string? Password,
        string? Status);

    private sealed record ExtraRow(string Hash, string? Name);
}
