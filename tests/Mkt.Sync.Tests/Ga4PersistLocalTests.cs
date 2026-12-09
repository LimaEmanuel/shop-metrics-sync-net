using Mkt.Sync.Core.Ga4;
using Mkt.Sync.Core.Integrity;
using Mkt.Sync.Persistence;
using Mkt.Sync.Persistence.Ga4;
using MySqlConnector;

namespace Mkt.Sync.Tests;

/// <summary>
/// Grava o mesmo dia duas vezes no MySQL local e confere que a segunda passagem
/// não duplica. A conta de teste é criada e removida aqui. Nenhuma API é chamada.
/// </summary>
[Collection("persist-local")]
public class Ga4PersistLocalTests
{
    private const string AccountId = "mkt-sync-test-ga4";
    private const string Day = "2001-03-04";

    [Fact]
    public async Task Same_day_twice_replaces_rows_instead_of_duplicating()
    {
        var databaseUrl = DashboardEnvironment.LoadFrom(AppContext.BaseDirectory).GetValueOrDefault("DATABASE_URL") ?? "";
        Assert.False(string.IsNullOrWhiteSpace(databaseUrl), "DATABASE_URL ausente em mkt-sync/.env.");
        var connectionString = MySqlUrl.ToConnectionString(databaseUrl);

        await CleanAsync(connectionString);
        await CreateAccountAsync(connectionString);
        try
        {
            var store = new Ga4DayStore(new SyncDatabase(databaseUrl));
            var first = await store.ReplaceAsync(AccountId, DayData(two: true), Evidence(), CancellationToken.None);
            Assert.Equal(new Ga4Persisted(2, 1, 2, 2), first);
            Assert.Equal((2, 1, 2, 2), await CountsAsync(connectionString));
            Assert.Equal(-1, await HourAsync(connectionString));

            // O dia é antigo e fecha; a evidência e o ledger dizem a mesma coisa.
            Assert.Equal("closed", await TextAsync(connectionString, "SELECT state FROM sync_day_evidence WHERE account_id = @a AND date = @d AND granularity = 'daily'"));
            Assert.Equal("complete", await TextAsync(connectionString, "SELECT status FROM sync_ledger WHERE account_id = @a AND platform = 'ga4' AND date = @d"));

            var second = await store.ReplaceAsync(AccountId, DayData(two: true), Evidence(), CancellationToken.None);
            Assert.Equal(new Ga4Persisted(2, 1, 2, 2), second);
            Assert.Equal((2, 1, 2, 2), await CountsAsync(connectionString));

            await store.ReplaceAsync(AccountId, DayData(two: false), Evidence(), CancellationToken.None);
            Assert.Equal((1, 0, 1, 1), await CountsAsync(connectionString));

            // A evidência de outro dia não passa pelo caminho de escrita.
            await Assert.ThrowsAsync<ArgumentException>(() => store.ReplaceAsync(
                AccountId, DayData(two: false), Evidence("2001-03-05"), CancellationToken.None));
        }
        finally
        {
            await CleanAsync(connectionString);
        }
    }

    private static DayEvidence Evidence(string? ymd = null)
        => DayEvidence.ForWrite(
            new DayWrite
            {
                AccountId = AccountId,
                Platform = Ga4Rules.Platform,
                Ymd = ymd ?? Day,
                Granularity = DayStates.Daily,
                SettlesAt = DaySettle.SettleAt(Ga4Rules.Platform, ymd ?? Day, "America/Sao_Paulo"),
                RunId = DayEvidence.NewRunId(),
            },
            DateTime.UtcNow);

    private static Ga4DayData DayData(bool two)
    {
        var sources = new List<Ga4SourceRow>
        {
            new(Day, "s1", "Web", "google", "cpc", "google / cpc", 5, 4, 3),
        };
        var transactions = new List<Ga4TransactionRow>
        {
            new(Day, "T1", "s1", "Web", "google", "cpc", "google / cpc", "verao", 10m),
        };
        var items = new List<Ga4ItemRow> { new(Day, "T1", "s1", "sku-1") };
        IReadOnlyList<Ga4EventRow> events = [];
        if (two)
        {
            sources.Add(new Ga4SourceRow(Day, "s1", "Web", "(direct)", "(none)", "(direct) / (none)", 1, 1, 1));
            transactions.Add(new Ga4TransactionRow(Day, "T2", "s1", "Web", "(direct)", "(none)", "(direct) / (none)", "", 4m));
            items.Add(new Ga4ItemRow(Day, "T2", "s1", "sku-2"));
            events = [new Ga4EventRow(Day, "s1", "Web", "google", "cpc", "google / cpc", "purchase", 2)];
        }

        return new Ga4DayData(Day, sources, events, transactions, items);
    }

    private static async Task<(int Sources, int Events, int Transactions, int Items)> CountsAsync(string connectionString)
    {
        await using var connection = new MySqlConnection(connectionString);
        await connection.OpenAsync();
        return (
            await ScalarAsync(connection, "SELECT COUNT(*) FROM ga4_source_metrics WHERE account_id = @a AND date = @d"),
            await ScalarAsync(connection, "SELECT COUNT(*) FROM ga4_event_metrics WHERE account_id = @a AND date = @d"),
            await ScalarAsync(connection, "SELECT COUNT(*) FROM ga4_transactions WHERE account_id = @a AND date = @d"),
            await ScalarAsync(connection, "SELECT COUNT(*) FROM ga4_transaction_items WHERE account_id = @a AND date = @d"));
    }

    private static async Task<int> HourAsync(string connectionString)
    {
        await using var connection = new MySqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new MySqlCommand(
            "SELECT hour FROM ga4_source_metrics WHERE account_id = @a AND granularity = 'daily' LIMIT 1",
            connection);
        command.Parameters.AddWithValue("@a", AccountId);
        return Convert.ToInt32(await command.ExecuteScalarAsync());
    }

    private static async Task<int> ScalarAsync(MySqlConnection connection, string sql)
    {
        await using var command = new MySqlCommand(sql, connection);
        command.Parameters.AddWithValue("@a", AccountId);
        command.Parameters.AddWithValue("@d", Day);
        return Convert.ToInt32(await command.ExecuteScalarAsync());
    }

    private static async Task<string> TextAsync(string connectionString, string sql)
    {
        await using var connection = new MySqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new MySqlCommand(sql, connection);
        command.Parameters.AddWithValue("@a", AccountId);
        command.Parameters.AddWithValue("@d", Day);
        return Convert.ToString(await command.ExecuteScalarAsync()) ?? "";
    }

    private static async Task CreateAccountAsync(string connectionString)
    {
        await using var connection = new MySqlConnection(connectionString);
        await connection.OpenAsync();
        await using var agency = new MySqlCommand("SELECT agency_id FROM accounts LIMIT 1", connection);
        var agencyId = await agency.ExecuteScalarAsync() as string;
        Assert.False(string.IsNullOrEmpty(agencyId), "Nenhuma agência no banco local para pendurar a conta de teste.");

        await using var insert = new MySqlCommand(
            """
            INSERT INTO accounts (id, agency_id, name, updated_at)
            VALUES (@id, @agency, 'Conta GA4 de teste do Mkt.Sync', UTC_TIMESTAMP(3))
            """,
            connection);
        insert.Parameters.AddWithValue("@id", AccountId);
        insert.Parameters.AddWithValue("@agency", agencyId);
        await insert.ExecuteNonQueryAsync();
    }

    private static async Task CleanAsync(string connectionString)
    {
        await using var connection = new MySqlConnection(connectionString);
        await connection.OpenAsync();
        foreach (var sql in new[]
        {
            "DELETE FROM ga4_source_metrics WHERE account_id = @a",
            "DELETE FROM ga4_event_metrics WHERE account_id = @a",
            "DELETE FROM ga4_transactions WHERE account_id = @a",
            "DELETE FROM ga4_transaction_items WHERE account_id = @a",
            "DELETE FROM ga4_product_event_daily WHERE account_id = @a",
            "DELETE FROM sync_ledger WHERE account_id = @a",
            "DELETE FROM sync_day_evidence WHERE account_id = @a",
            "DELETE FROM accounts WHERE id = @a",
        })
        {
            await using var command = new MySqlCommand(sql, connection);
            command.Parameters.AddWithValue("@a", AccountId);
            await command.ExecuteNonQueryAsync();
        }
    }
}
