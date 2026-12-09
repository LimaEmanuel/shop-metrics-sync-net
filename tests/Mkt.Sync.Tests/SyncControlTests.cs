using Mkt.Sync.Core.Control;
using Mkt.Sync.Persistence;
using Mkt.Sync.Persistence.Control;
using MySqlConnector;

namespace Mkt.Sync.Tests;

/// <summary>
/// A chave: só o literal <c>worker</c> concede a posse. Qualquer outra coisa
/// deixa o Next como dono, que é o estado de produção hoje.
/// </summary>
public class SyncControlTests
{
    [Theory]
    [InlineData("worker")]
    [InlineData("WORKER")]
    [InlineData(" worker ")]
    public void Worker_owns_only_on_the_literal(string value)
        => Assert.Equal(SyncOwner.Worker, SyncOwners.Parse(value));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("next")]
    [InlineData("workers")]
    [InlineData("w0rker")]
    [InlineData("true")]
    public void Anything_else_leaves_the_next_in_charge(string? value)
        => Assert.Equal(SyncOwner.Next, SyncOwners.Parse(value));

    [Fact]
    public void Round_trip_of_the_stored_value()
    {
        Assert.Equal(SyncOwner.Next, SyncOwners.Parse(SyncOwners.ToValue(SyncOwner.Next)));
        Assert.Equal(SyncOwner.Worker, SyncOwners.Parse(SyncOwners.ToValue(SyncOwner.Worker)));
    }

    /// <summary>
    /// Contra o MySQL local: lê a linha, vira a chave, lê de novo e devolve ao
    /// estado anterior. O valor de partida tem de ser <c>next</c> — se este teste
    /// falhar aqui, alguém deixou a chave virada.
    /// </summary>
    [Fact]
    public async Task Reads_the_row_and_sees_the_key_turn()
    {
        var databaseUrl = DashboardEnvironment.LoadFrom(AppContext.BaseDirectory).GetValueOrDefault("DATABASE_URL") ?? "";
        Assert.False(string.IsNullOrWhiteSpace(databaseUrl), "DATABASE_URL ausente em mkt-sync/.env.");
        var connectionString = MySqlUrl.ToConnectionString(databaseUrl);
        var store = new SyncControlStore(new SyncDatabase(databaseUrl));

        Assert.Equal(SyncOwner.Next, await store.ReadOwnerAsync(CancellationToken.None));
        try
        {
            await SetOwnerAsync(connectionString, SyncOwners.WorkerValue, "teste");
            Assert.Equal(SyncOwner.Worker, await store.ReadOwnerAsync(CancellationToken.None));
        }
        finally
        {
            await SetOwnerAsync(connectionString, SyncOwners.NextValue, InitialReason);
        }

        Assert.Equal(SyncOwner.Next, await store.ReadOwnerAsync(CancellationToken.None));
    }

    private const string InitialReason = "estado inicial: o Next continua dono";

    private static async Task SetOwnerAsync(string connectionString, string owner, string reason)
    {
        await using var connection = new MySqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new MySqlCommand(
            "UPDATE sync_control SET owner = @owner, reason = @reason, updated_at = UTC_TIMESTAMP(3) WHERE id = 1",
            connection);
        command.Parameters.AddWithValue("@owner", owner);
        command.Parameters.AddWithValue("@reason", reason);
        await command.ExecuteNonQueryAsync();
    }
}
