using MySqlConnector;
using Mkt.Sync.Persistence;

namespace Mkt.Sync.Tests;

public class MySqlUrlTests
{
    [Fact]
    public void Parses_mysql_url_and_drops_prisma_pool_params()
    {
        var connectionString = MySqlUrl.ToConnectionString(
            "mysql://user:p%40ss%3Aword@db.example:3306/mkt_dashboard?connection_limit=15&pool_timeout=20");

        var parsed = new MySqlConnectionStringBuilder(connectionString);
        Assert.Equal("user", parsed.UserID);
        Assert.Equal("p@ss:word", parsed.Password);
        Assert.Equal("db.example", parsed.Server);
        Assert.Equal(3306u, parsed.Port);
        Assert.Equal("mkt_dashboard", parsed.Database);
        Assert.DoesNotContain("connection_limit", connectionString, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("pool_timeout", connectionString, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("mysql://mkt:mkt@127.0.0.1:3307/mkt_sync")]
    [InlineData("mysql://mkt:mkt@localhost:3307/mkt_sync")]
    [InlineData("mysql://mkt:mkt@[::1]:3307/mkt_sync")]
    public void Accepts_loopback_database(string databaseUrl)
    {
        MySqlUrl.EnsureLocal(databaseUrl);
    }

    [Fact]
    public void Rejects_remote_database()
    {
        var error = Assert.Throws<InvalidOperationException>(() =>
            MySqlUrl.EnsureLocal("mysql://user:secret@db.example:3306/mkt_dashboard"));

        Assert.Contains("db.example", error.Message, StringComparison.Ordinal);
    }
}
