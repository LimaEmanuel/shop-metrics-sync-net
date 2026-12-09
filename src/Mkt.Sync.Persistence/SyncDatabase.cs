using MySqlConnector;

namespace Mkt.Sync.Persistence;

public sealed record StoredSecret(string Source, string CipherText);

public sealed class SyncDatabase
{
    private static readonly (string Source, string Sql)[] SampleQueries =
    [
        ("google_connections.client_secret", "SELECT client_secret FROM google_connections WHERE client_secret LIKE '%:%:%' LIMIT 1"),
        ("google_connections.developer_token", "SELECT developer_token FROM google_connections WHERE developer_token LIKE '%:%:%' LIMIT 1"),
        ("google_connections.refresh_token", "SELECT refresh_token FROM google_connections WHERE refresh_token LIKE '%:%:%' LIMIT 1"),
        ("meta_connections.app_secret", "SELECT app_secret FROM meta_connections WHERE app_secret LIKE '%:%:%' LIMIT 1"),
        ("meta_connections.access_token", "SELECT access_token FROM meta_connections WHERE access_token LIKE '%:%:%' LIMIT 1"),
    ];

    private readonly string? _databaseUrl;

    public SyncDatabase(string? databaseUrl)
    {
        if (!string.IsNullOrWhiteSpace(databaseUrl))
            MySqlUrl.EnsureLocal(databaseUrl);

        _databaseUrl = databaseUrl;
    }

    public async Task<T> ReadAsync<T>(
        Func<MySqlConnection, CancellationToken, Task<T>> read,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenReadOnlyAsync(cancellationToken);
        return await read(connection, cancellationToken);
    }

    public async Task<MySqlConnection> OpenWriteAsync(CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(_databaseUrl))
            throw new InvalidOperationException("DATABASE_URL ausente.");

        var builder = new MySqlConnectionStringBuilder(MySqlUrl.ToConnectionString(_databaseUrl))
        {
            DefaultCommandTimeout = 120,
        };
        var connection = new MySqlConnection(builder.ConnectionString);
        try
        {
            await connection.OpenAsync(cancellationToken);
            await PrepareAsync(connection, readOnly: false, cancellationToken);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    public async Task PingAsync(CancellationToken cancellationToken)
    {
        await using var connection = await OpenReadOnlyAsync(cancellationToken);
        await using var command = new MySqlCommand("SELECT 1", connection);
        var result = await command.ExecuteScalarAsync(cancellationToken);
        if (Convert.ToInt32(result) != 1)
            throw new InvalidOperationException("SELECT 1 não retornou 1.");
    }

    public async Task<IReadOnlyList<StoredSecret>> ReadSecretSamplesAsync(CancellationToken cancellationToken)
    {
        await using var connection = await OpenReadOnlyAsync(cancellationToken);
        var found = new List<StoredSecret>();
        foreach (var (source, sql) in SampleQueries)
        {
            await using var command = new MySqlCommand(sql, connection);
            if (await command.ExecuteScalarAsync(cancellationToken) is string value && value.Length > 0)
                found.Add(new StoredSecret(source, value));
        }

        return found;
    }

    /// <summary>
    /// accounts.id está em utf8mb4_unicode_ci. O padrão do MySQL 8.4 para uma
    /// conexão utf8mb4 é utf8mb4_0900_ai_ci, e a comparação dos dois estoura.
    /// </summary>
    private static async Task PrepareAsync(MySqlConnection connection, bool readOnly, CancellationToken cancellationToken)
    {
        await using (var names = new MySqlCommand("SET NAMES utf8mb4 COLLATE utf8mb4_unicode_ci", connection))
            await names.ExecuteNonQueryAsync(cancellationToken);

        if (!readOnly)
            return;

        await using var session = new MySqlCommand("SET SESSION TRANSACTION READ ONLY", connection);
        await session.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task<MySqlConnection> OpenReadOnlyAsync(CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(_databaseUrl))
            throw new InvalidOperationException("DATABASE_URL ausente.");

        var connection = new MySqlConnection(MySqlUrl.ToConnectionString(_databaseUrl));
        try
        {
            await connection.OpenAsync(cancellationToken);
            await PrepareAsync(connection, readOnly: true, cancellationToken);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }
}
