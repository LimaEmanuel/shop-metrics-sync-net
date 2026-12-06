namespace Mkt.Sync.Persistence.Ecommerce;

public sealed record VtexAccount(
    string Id,
    string Name,
    string TimeZone,
    string AccountName,
    string AppKey,
    string AppToken,
    string Environment,
    string? Hostname,
    int? LookbackMonths);

public sealed class VtexAccountStore
{
    private readonly SyncDatabase _database;

    public VtexAccountStore(SyncDatabase database)
    {
        _database = database;
    }

    public async Task<VtexAccount> RequireAsync(string accountId, CancellationToken cancellationToken)
    {
        var row = await _database.ReadAsync(async (connection, ct) =>
        {
            const string sql = """
                SELECT id, name, timezone, ecommerce_platform, vtex_account_name, vtex_app_key, vtex_app_token,
                       vtex_environment, vtex_hostname, vtex_last_verified_at, new_customer_lookback_months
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
                AccountName = reader.IsDBNull(4) ? null : reader.GetString(4),
                AppKey = reader.IsDBNull(5) ? null : reader.GetString(5),
                AppToken = reader.IsDBNull(6) ? null : reader.GetString(6),
                Environment = reader.IsDBNull(7) ? null : reader.GetString(7),
                Hostname = reader.IsDBNull(8) ? null : reader.GetString(8),
                Verified = !reader.IsDBNull(9),
                Lookback = reader.IsDBNull(10) ? (int?)null : reader.GetInt32(10),
            }, ct);
            return rows.Count == 0 ? null : rows[0];
        }, cancellationToken);

        if (row is null
            || !string.Equals(row.Platform, "vtex", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(row.AccountName)
            || string.IsNullOrWhiteSpace(row.AppKey)
            || string.IsNullOrWhiteSpace(row.AppToken)
            || !row.Verified)
        {
            throw new InvalidOperationException("Integração VTEX não configurada ou não verificada");
        }

        return new VtexAccount(
            row.Id,
            row.Name,
            row.TimeZone ?? "America/Sao_Paulo",
            row.AccountName.Trim(),
            row.AppKey,
            row.AppToken,
            string.Equals(row.Environment, "global", StringComparison.OrdinalIgnoreCase) ? "global" : "br",
            string.IsNullOrWhiteSpace(row.Hostname) ? null : row.Hostname,
            row.Lookback);
    }
}
