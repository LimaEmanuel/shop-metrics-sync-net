using System.Security.Cryptography;
using Mkt.Sync.Core.Connections;
using Mkt.Sync.Core.Crypto;
using Mkt.Sync.Core.Ga4;
using Mkt.Sync.Persistence.Ecommerce;

namespace Mkt.Sync.Persistence.Ga4;

public sealed record Ga4Account(
    string Id,
    string Name,
    string? TimeZone,
    string PropertyId,
    string ClientId,
    string ClientSecret,
    string RefreshToken,
    Ga4AccountScope Scope);

public sealed class Ga4AccountStore
{
    private readonly SyncDatabase _database;
    private readonly TokenProtector _protector;

    public Ga4AccountStore(SyncDatabase database, TokenProtector protector)
    {
        _database = database;
        _protector = protector;
    }

    public async Task<Ga4Account> RequireAsync(string accountId, CancellationToken cancellationToken)
    {
        var account = await _database.ReadAsync(async (connection, token) =>
        {
            var rows = await Sql.QueryAsync(
                connection,
                """
                SELECT a.id, a.name, a.timezone, a.type, a.ga4_property_id, a.ga4_selected_events,
                       a.ga4_filter_type, a.ga4_filter_value, a.ga4_web_stream_id,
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
                    reader.IsDBNull(7) ? null : reader.GetString(7),
                    reader.IsDBNull(8) ? null : reader.GetString(8),
                    reader.IsDBNull(9) ? null : reader.GetString(9),
                    reader.IsDBNull(10) ? null : reader.GetString(10),
                    reader.IsDBNull(11) ? null : reader.GetString(11),
                    reader.IsDBNull(12) ? null : reader.GetString(12)),
                token);
            if (rows.Count == 0)
                return null;

            var streams = await Sql.QueryAsync(
                connection,
                "SELECT stream_id FROM account_ga4_app_streams WHERE account_id = @p0",
                [accountId],
                reader => reader.IsDBNull(0) ? "" : reader.GetString(0),
                token);
            return new LoadedAccount(rows[0], streams);
        }, cancellationToken);

        var row = account?.Row;
        if (account is null
            || row is null
            || string.IsNullOrWhiteSpace(row.PropertyId)
            || !string.Equals(row.Status, "connected", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(row.ClientId)
            || string.IsNullOrWhiteSpace(row.ClientSecret)
            || string.IsNullOrWhiteSpace(row.RefreshToken))
        {
            throw new InvalidOperationException("Conexão GA4 não configurada ou inativa para a conta " + accountId + ".");
        }

        var webId = row.WebStreamId?.Trim() ?? "";
        IReadOnlyList<string> web = webId.Length == 0 ? [] : [webId];
        var apps = account.AppStreams
            .Select(stream => stream.Trim())
            .Where(stream => stream.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var streamIds = web.Concat(apps).Distinct(StringComparer.Ordinal).ToArray();
        var filterType = row.FilterType is "path" or "location" ? row.FilterType : null;

        return new Ga4Account(
            row.Id,
            row.Name,
            row.TimeZone,
            ConnectionIds.Ga4Property(row.PropertyId),
            row.ClientId.Trim(),
            ReadSecret(row.ClientSecret),
            ReadSecret(row.RefreshToken),
            new Ga4AccountScope(
                string.Equals(row.Type, "ecommerce", StringComparison.OrdinalIgnoreCase),
                streamIds,
                web,
                apps,
                filterType,
                Ga4Rules.ParseStringArray(row.FilterValue),
                Ga4Rules.ParseStringArray(row.Events)));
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
        string? Type,
        string? PropertyId,
        string? Events,
        string? FilterType,
        string? FilterValue,
        string? WebStreamId,
        string? ClientId,
        string? ClientSecret,
        string? RefreshToken,
        string? Status);

    private sealed record LoadedAccount(AccountRow Row, IReadOnlyList<string> AppStreams);
}
