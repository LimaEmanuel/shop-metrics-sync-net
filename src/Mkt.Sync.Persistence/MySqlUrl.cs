using MySqlConnector;

namespace Mkt.Sync.Persistence;

public static class MySqlUrl
{
    public static string ToConnectionString(string databaseUrl)
    {
        if (string.IsNullOrWhiteSpace(databaseUrl)
            || !Uri.TryCreate(databaseUrl.Trim(), UriKind.Absolute, out var uri)
            || (uri.Scheme != "mysql" && uri.Scheme != "mysql2"))
        {
            throw new ArgumentException("DATABASE_URL precisa ser mysql://usuario:senha@host:porta/banco.");
        }

        var userInfo = uri.UserInfo.Split(':', 2);
        if (userInfo.Length == 0 || string.IsNullOrEmpty(userInfo[0]))
            throw new ArgumentException("DATABASE_URL sem usuário.");

        var database = Uri.UnescapeDataString(uri.AbsolutePath.TrimStart('/'));
        if (string.IsNullOrEmpty(database))
            throw new ArgumentException("DATABASE_URL sem nome do banco.");

        var builder = new MySqlConnectionStringBuilder
        {
            Server = uri.Host,
            Port = (uint)(uri.IsDefaultPort ? 3306 : uri.Port),
            UserID = Uri.UnescapeDataString(userInfo[0]),
            Password = userInfo.Length > 1 ? Uri.UnescapeDataString(userInfo[1]) : "",
            Database = database,
            SslMode = MySqlSslMode.Preferred,
            CharacterSet = "utf8mb4",
            ConnectionTimeout = 15,
            DefaultCommandTimeout = 15,
            // Pool explícito: o motor abre uma conexão de escrita por dia e várias
            // de leitura em paralelo. O mínimo evita reabrir do zero entre os dias.
            MinimumPoolSize = 2,
            MaximumPoolSize = 32,
        };

        return builder.ConnectionString;
    }

    public static string Host(string databaseUrl)
    {
        var server = new MySqlConnectionStringBuilder(ToConnectionString(databaseUrl)).Server;
        if (server.Length >= 2 && server[0] == '[' && server[^1] == ']')
            server = server[1..^1];
        return server;
    }

    /// <summary>
    /// O motor só abre 127.0.0.1, localhost ou ::1. Um DATABASE_URL de produção não passa.
    /// </summary>
    public static void EnsureLocal(string databaseUrl)
    {
        var host = Host(databaseUrl);
        if (IsLoopback(host))
            return;

        throw new InvalidOperationException(
            "Mkt.Sync recusa o host " + host + ". Use o MySQL local em 127.0.0.1:3307 (mkt-sync/docker-compose.yml).");
    }

    public static bool IsLoopback(string host)
    {
        return host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || host == "127.0.0.1"
            || host == "::1";
    }
}
