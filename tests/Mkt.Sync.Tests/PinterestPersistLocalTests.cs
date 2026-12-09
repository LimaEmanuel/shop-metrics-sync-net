using Mkt.Sync.Core.Integrity;
using Mkt.Sync.Core.Pinterest;
using Mkt.Sync.Persistence;
using Mkt.Sync.Persistence.Ecommerce;
using Mkt.Sync.Persistence.Pinterest;
using MySqlConnector;

namespace Mkt.Sync.Tests;

/// <summary>
/// Grava o mesmo dia duas vezes no MySQL local. A conta de teste é removida no fim.
/// Nenhuma API é chamada e as contas reais não entram.
/// </summary>
[Collection("persist-local")]
public class PinterestPersistLocalTests
{
    private const string AccountId = "mkt-sync-test-pinterest";
    private const string Day = "2001-06-09";

    [Fact]
    public async Task Same_day_replaces_metrics_and_an_empty_day_clears_only_that_granularity()
    {
        var databaseUrl = DashboardEnvironment.LoadFrom(AppContext.BaseDirectory).GetValueOrDefault("DATABASE_URL") ?? "";
        Assert.False(string.IsNullOrWhiteSpace(databaseUrl), "DATABASE_URL ausente em mkt-sync/.env.");
        var connectionString = MySqlUrl.ToConnectionString(databaseUrl);

        await CleanAsync(connectionString);
        await CreateAccountAsync(connectionString);
        try
        {
            var store = new PinterestDayStore(new SyncDatabase(databaseUrl));
            var ledger = new SyncLedgerStore(new SyncDatabase(databaseUrl));
            await store.UpsertEntitiesAsync(AccountId, [Campaign("Nova")], CancellationToken.None);
            await store.ReplaceAsync(AccountId, Day, "daily", [Metric("Antiga"), Metric("Outra", "8")], [Conversion()], true, Evidence("daily"), CancellationToken.None);
            Assert.Equal((2L, 1L, 0L), await CountsAsync(connectionString));
            await store.ReplaceAsync(AccountId, Day, "daily", [Metric("Antiga"), Metric("Outra", "8")], [Conversion()], true, Evidence("daily"), CancellationToken.None);
            Assert.Equal((2L, 1L, 0L), await CountsAsync(connectionString));

            await store.ReplaceAsync(AccountId, Day, "daily", [Metric("Antiga")], [Conversion()], true, Evidence("daily"), CancellationToken.None);
            Assert.Equal((1L, 1L, 0L), await CountsAsync(connectionString));

            // O dia é antigo, fecha e a evidência diz isso.
            Assert.Equal("closed", await TextAsync(connectionString, "SELECT state FROM sync_day_evidence WHERE account_id = @a AND date = @d AND granularity = 'daily'"));
            Assert.Equal("complete", await TextAsync(connectionString, "SELECT status FROM sync_ledger WHERE account_id = @a AND platform = 'pinterest' AND date = @d"));
            // Toda linha gravada carrega o carimbo da coleta.
            Assert.Equal(0, await ScalarAsync(connectionString, "SELECT COUNT(*) FROM ad_metrics WHERE account_id = @a AND date = @d AND created_at IS NULL"));
            Assert.Equal(0, await ScalarAsync(connectionString, "SELECT COUNT(*) FROM ad_conversion_metrics WHERE account_id = @a AND date = @d AND created_at IS NULL"));
            // E nenhuma fatia de métrica existe sem evidência.
            Assert.Equal(0, await ScalarAsync(
                connectionString,
                """
                SELECT COUNT(*) FROM (SELECT DISTINCT account_id, platform, date, granularity FROM ad_metrics WHERE account_id = @a) m
                LEFT JOIN sync_day_evidence e USING (account_id, platform, date, granularity)
                WHERE e.id IS NULL
                """));
            // A evidência de outro recorte não passa pelo caminho de escrita.
            await Assert.ThrowsAsync<ArgumentException>(() => store.ReplaceAsync(
                AccountId, Day, "daily", [Metric("Antiga")], [Conversion()], true, Evidence("hourly"), CancellationToken.None));

            await store.ReplaceAsync(AccountId, Day, "daily", [], [], false, Evidence("daily"), CancellationToken.None);
            Assert.Equal((1L, 1L, 0L), await CountsAsync(connectionString));
            await store.ReplaceAsync(AccountId, Day, "daily", [], [], true, Evidence("daily"), CancellationToken.None);
            Assert.Equal((0L, 0L, 0L), await CountsAsync(connectionString));

            await store.ReplaceAsync(AccountId, Day, "daily", [Metric("Antiga")], [Conversion()], true, Evidence("daily"), CancellationToken.None);
            await store.ReplaceAsync(AccountId, Day, "hourly", [Hourly(3), Hourly(4)], [], true, Evidence("hourly"), CancellationToken.None);
            Assert.Equal((1L, 1L, 2L), await CountsAsync(connectionString));
            await store.ReplaceAsync(AccountId, Day, "hourly", [], [], true, Evidence("hourly"), CancellationToken.None);
            Assert.Equal((1L, 1L, 0L), await CountsAsync(connectionString));

            await ledger.MarkStatusAsync(AccountId, PinterestRules.Platform, Day, "complete", CancellationToken.None);
            await ledger.MarkFailedAsync(AccountId, PinterestRules.Platform, Day, "gasto não fechou", CancellationToken.None);
            Assert.Equal(1, await ScalarAsync(connectionString, "SELECT COUNT(*) FROM ad_metrics WHERE account_id = @a AND date = @d AND granularity = 'daily'"));
            Assert.Equal("error", await TextAsync(connectionString, "SELECT status FROM sync_ledger WHERE account_id = @a AND platform = 'pinterest' AND date = @d"));
            Assert.Equal("pinterest_tag", await TextAsync(connectionString, "SELECT conversion_source FROM ad_conversion_metrics WHERE account_id = @a AND date = @d"));
            Assert.Equal(4L, await ScalarAsync(connectionString, "SELECT video_views FROM ad_metrics WHERE account_id = @a AND date = @d AND granularity = 'daily'"));
            Assert.Equal(3L, await ScalarAsync(connectionString, "SELECT saves FROM ad_metrics WHERE account_id = @a AND date = @d AND granularity = 'daily'"));

            await store.RenameCampaignsAsync(AccountId, CancellationToken.None);
            Assert.Equal("Nova", await TextAsync(connectionString, "SELECT campaign_name FROM ad_metrics WHERE account_id = @a AND granularity = 'daily'"));
        }
        finally
        {
            await CleanAsync(connectionString);
        }
    }

    private static DayEvidence Evidence(string granularity)
        => DayEvidence.ForWrite(
            new DayWrite
            {
                AccountId = AccountId,
                Platform = PinterestRules.Platform,
                Ymd = Day,
                Granularity = granularity,
                SettlesAt = DaySettle.SettleAt(PinterestRules.Platform, Day, "America/Sao_Paulo"),
                RunId = DayEvidence.NewRunId(),
            },
            DateTime.UtcNow);

    private static PinterestEntity Campaign(string name)
        => new("campaign", "9", name, "active", "CONSIDERATION", """{"adAccountId":"1"}""");

    private static PinterestMetric Metric(string name, string campaignId = "9")
        => new(
            "daily", "campaign", Day, -1, campaignId, name,
            10, 2, 1.5m, 2m, 8m,
            5, 3, 4,
            0.75m, 150m, 0.2m, 0.75m, 5.3333m, "BRL");

    private static PinterestMetric Hourly(int hour)
        => new(
            "hourly", "campaign", Day, hour, "9", "Antiga",
            4, 1, 0.5m, 0m, 0m,
            0, 0, 0,
            0.5m, 125m, 0.25m, null, null, "BRL");

    private static PinterestConversion Conversion()
        => new("daily", Day, -1, "9", "purchase", "primary", 2m, 8m, 0.75m);

    private static async Task<(long Daily, long Conversions, long Hourly)> CountsAsync(string connectionString)
        => (
            await ScalarAsync(connectionString, "SELECT COUNT(*) FROM ad_metrics WHERE account_id = @a AND date = @d AND granularity = 'daily'"),
            await ScalarAsync(connectionString, "SELECT COUNT(*) FROM ad_conversion_metrics WHERE account_id = @a AND date = @d"),
            await ScalarAsync(connectionString, "SELECT COUNT(*) FROM ad_metrics WHERE account_id = @a AND date = @d AND granularity = 'hourly'"));

    private static async Task<long> ScalarAsync(string connectionString, string sql)
    {
        await using var connection = new MySqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new MySqlCommand(sql, connection);
        command.Parameters.AddWithValue("@a", AccountId);
        command.Parameters.AddWithValue("@d", Day);
        return Convert.ToInt64(await command.ExecuteScalarAsync());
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
            VALUES (@id, @agency, 'Conta Pinterest de teste do Mkt.Sync', UTC_TIMESTAMP(3))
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
            "DELETE FROM ad_metrics WHERE account_id = @a",
            "DELETE FROM ad_conversion_metrics WHERE account_id = @a",
            "DELETE FROM ad_entities WHERE account_id = @a",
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
