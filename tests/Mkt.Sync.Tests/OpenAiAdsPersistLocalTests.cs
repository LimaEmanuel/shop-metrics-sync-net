using Mkt.Sync.Core.Integrity;
using Mkt.Sync.Core.OpenAiAds;
using Mkt.Sync.Persistence;
using Mkt.Sync.Persistence.Ecommerce;
using Mkt.Sync.Persistence.OpenAiAds;
using MySqlConnector;

namespace Mkt.Sync.Tests;

/// <summary>
/// Grava o mesmo dia duas vezes no MySQL local. A conta de teste é removida no fim.
/// Nenhuma API é chamada e as contas reais não entram.
/// </summary>
[Collection("persist-local")]
public class OpenAiAdsPersistLocalTests
{
    private const string AccountId = "mkt-sync-test-openai";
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
            var store = new OpenAiAdsDayStore(new SyncDatabase(databaseUrl));
            var ledger = new SyncLedgerStore(new SyncDatabase(databaseUrl));
            await store.UpsertEntitiesAsync(AccountId, [Campaign("Nova"), Ad()], CancellationToken.None);
            await store.ReplaceAsync(AccountId, Day, "daily", [Metric("Antiga"), Metric("Outra", "c2")], [Conversion()], true, Evidence("daily"), CancellationToken.None);
            Assert.Equal((2L, 1L, 0L), await CountsAsync(connectionString));
            await store.ReplaceAsync(AccountId, Day, "daily", [Metric("Antiga"), Metric("Outra", "c2")], [Conversion()], true, Evidence("daily"), CancellationToken.None);
            Assert.Equal((2L, 1L, 0L), await CountsAsync(connectionString));

            await store.ReplaceAsync(AccountId, Day, "daily", [Metric("Antiga")], [Conversion()], true, Evidence("daily"), CancellationToken.None);
            Assert.Equal((1L, 1L, 0L), await CountsAsync(connectionString));

            // O dia é antigo, fecha e a evidência diz isso.
            Assert.Equal("closed", await TextAsync(connectionString, "SELECT state FROM sync_day_evidence WHERE account_id = @a AND date = @d AND granularity = 'daily'"));
            Assert.Equal("complete", await TextAsync(connectionString, "SELECT status FROM sync_ledger WHERE account_id = @a AND platform = 'openai_ads' AND date = @d"));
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

            await ledger.MarkStatusAsync(AccountId, OpenAiAdsRules.Platform, Day, "complete", CancellationToken.None);
            await ledger.MarkFailedAsync(AccountId, OpenAiAdsRules.Platform, Day, "gasto não fechou", CancellationToken.None);
            Assert.Equal(1, await ScalarAsync(connectionString, "SELECT COUNT(*) FROM ad_metrics WHERE account_id = @a AND date = @d AND granularity = 'daily'"));
            Assert.Equal("error", await TextAsync(connectionString, "SELECT status FROM sync_ledger WHERE account_id = @a AND platform = 'openai_ads' AND date = @d"));
            Assert.Equal("openai_ads", await TextAsync(connectionString, "SELECT conversion_source FROM ad_conversion_metrics WHERE account_id = @a AND date = @d"));
            Assert.Equal(2L, await ScalarAsync(connectionString, "SELECT link_clicks FROM ad_metrics WHERE account_id = @a AND date = @d AND granularity = 'daily'"));
            Assert.Equal(2L, await ScalarAsync(connectionString, "SELECT clicks FROM ad_metrics WHERE account_id = @a AND date = @d AND granularity = 'daily'"));
            Assert.Equal("removed", await TextAsync(connectionString, "SELECT status FROM ad_entities WHERE account_id = @a AND entity_type = 'ad'"));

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
                Platform = OpenAiAdsRules.Platform,
                Ymd = Day,
                Granularity = granularity,
                SettlesAt = DaySettle.SettleAt(OpenAiAdsRules.Platform, Day, "America/Sao_Paulo"),
                RunId = DayEvidence.NewRunId(),
            },
            DateTime.UtcNow);

    private static OpenAiAdsEntity Campaign(string name)
        => new("campaign", "c1", null, name, "active", "manual", """{"biddingType":"manual"}""");

    private static OpenAiAdsEntity Ad()
        => new("ad", "a1", "g1", "Anuncio", "removed", null, """{"adGroupId":"g1","campaignId":"c1"}""");

    private static OpenAiAdsMetric Metric(string name, string campaignId = "c1")
        => new("daily", Day, -1, campaignId, name, 10, 2, 1.5m, 0m, 8m, 0.75m, 150m, 0.2m, null, 5.3333m, "BRL");

    private static OpenAiAdsMetric Hourly(int hour)
        => new("hourly", Day, hour, "c1", "Antiga", 4, 1, 0.5m, 0m, 0m, 0.5m, 125m, 0.25m, null, null, "BRL");

    private static OpenAiAdsConversion Conversion()
        => new(Day, "c1", "order_created", 2m, 8m, 0.75m);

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
            VALUES (@id, @agency, 'Conta OpenAI Ads de teste do Mkt.Sync', UTC_TIMESTAMP(3))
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
