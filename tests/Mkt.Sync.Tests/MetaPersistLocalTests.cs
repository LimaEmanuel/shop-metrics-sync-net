using System.Text.Json;
using Mkt.Sync.Core.Integrity;
using Mkt.Sync.Core.Meta;
using Mkt.Sync.Persistence;
using Mkt.Sync.Persistence.Ecommerce;
using Mkt.Sync.Persistence.Meta;
using MySqlConnector;

namespace Mkt.Sync.Tests;

/// <summary>
/// Grava o mesmo dia duas vezes no MySQL local. A conta de teste é removida no fim.
/// Nenhuma API é chamada e as contas reais não entram.
/// </summary>
[Collection("persist-local")]
public class MetaPersistLocalTests
{
    private const string AccountId = "mkt-sync-test-meta";
    private const string Day = "2001-06-07";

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
            var store = new MetaDayStore(new SyncDatabase(databaseUrl));
            var ledger = new SyncLedgerStore(new SyncDatabase(databaseUrl));
            await store.UpsertEntitiesAsync(AccountId, [Campaign("Nova"), AdSet(), Ad()], CancellationToken.None);
            await store.ReplaceAsync(AccountId, Day, "daily", [Metric("7"), Metric("70")], [Conversion()], true, Evidence("daily"), CancellationToken.None);
            Assert.Equal((2, 1, 0), await CountsAsync(connectionString));
            await store.ReplaceAsync(AccountId, Day, "daily", [Metric("7"), Metric("70")], [Conversion()], true, Evidence("daily"), CancellationToken.None);
            Assert.Equal((2, 1, 0), await CountsAsync(connectionString));

            await store.ReplaceAsync(AccountId, Day, "daily", [Metric("7")], [Conversion()], true, Evidence("daily"), CancellationToken.None);
            Assert.Equal((1, 1, 0), await CountsAsync(connectionString));

            // O dia é antigo, fecha contra o controle e a evidência diz isso.
            Assert.Equal("closed", await TextAsync(connectionString, "SELECT state FROM sync_day_evidence WHERE account_id = @a AND date = @d AND granularity = 'daily'"));
            Assert.Equal("complete", await TextAsync(connectionString, "SELECT status FROM sync_ledger WHERE account_id = @a AND platform = 'meta' AND date = @d"));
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
                AccountId, Day, "daily", [Metric("7")], [Conversion()], true, Evidence("hourly"), CancellationToken.None));

            await store.ReplaceAsync(AccountId, Day, "daily", [], [], false, Evidence("daily"), CancellationToken.None);
            Assert.Equal((1, 1, 0), await CountsAsync(connectionString));
            await store.ReplaceAsync(AccountId, Day, "daily", [], [], true, Evidence("daily"), CancellationToken.None);
            Assert.Equal((0, 0, 0), await CountsAsync(connectionString));

            await store.ReplaceAsync(AccountId, Day, "daily", [Metric("7")], [Conversion()], true, Evidence("daily"), CancellationToken.None);
            await store.ReplaceAsync(AccountId, Day, "hourly", [Hourly(3), Hourly(4)], [], true, Evidence("hourly"), CancellationToken.None);
            Assert.Equal((1, 1, 2), await CountsAsync(connectionString));
            await store.ReplaceAsync(AccountId, Day, "hourly", [], [], true, Evidence("hourly"), CancellationToken.None);
            Assert.Equal((1, 1, 0), await CountsAsync(connectionString));

            await store.MergeCreativesAsync(
                AccountId,
                [new MetaCreative("7", "Olá\nMundo", "https://scontent.example/a.jpg", "https://www.facebook.com/10/posts/20", null, true)],
                CancellationToken.None);
            using (var data = JsonDocument.Parse(await TextAsync(connectionString, "SELECT platform_data FROM ad_entities WHERE account_id = @a AND entity_type = 'ad'")))
            {
                Assert.Equal("Olá\nMundo", data.RootElement.GetProperty("adCopy").GetString());
                Assert.Equal("https://scontent.example/a.jpg", data.RootElement.GetProperty("creativeUrl").GetString());
                Assert.Equal("https://www.facebook.com/10/posts/20", data.RootElement.GetProperty("previewUrl").GetString());
                Assert.True(data.RootElement.GetProperty("commentPreviewResolved").GetBoolean());
            }

            await ledger.MarkStatusAsync(AccountId, MetaRules.Platform, Day, "complete", CancellationToken.None);
            await ledger.MarkFailedAsync(AccountId, MetaRules.Platform, Day, "gasto não fechou", CancellationToken.None);
            Assert.Equal(1, await ScalarAsync(connectionString, "SELECT COUNT(*) FROM ad_metrics WHERE account_id = @a AND date = @d AND granularity = 'daily'"));
            Assert.Equal("error", await TextAsync(connectionString, "SELECT status FROM sync_ledger WHERE account_id = @a AND platform = 'meta' AND date = @d"));

            await store.RenameCampaignsAsync(AccountId, CancellationToken.None);
            Assert.Equal("Nova", await TextAsync(connectionString, "SELECT campaign_name FROM ad_metrics WHERE account_id = @a AND granularity = 'daily'"));
        }
        finally
        {
            await CleanAsync(connectionString);
        }
    }

    /// <summary>
    /// O dia é de 2001: já passou do prazo, então fechar contra o controle dá
    /// <c>closed</c>. Sem controle informado, quem decide é só o prazo.
    /// </summary>
    private static DayEvidence Evidence(string granularity)
        => DayEvidence.ForWrite(
            new DayWrite
            {
                AccountId = AccountId,
                Platform = MetaRules.Platform,
                Ymd = Day,
                Granularity = granularity,
                SettlesAt = DaySettle.SettleAt(MetaRules.Platform, Day, "America/Sao_Paulo"),
                RunId = DayEvidence.NewRunId(),
            },
            DateTime.UtcNow);

    private static MetaEntity Campaign(string name)
        => new("campaign", "9", null, name, "active", "OUTCOME_SALES", """{"adAccountId":"1"}""");

    private static MetaEntity AdSet()
        => new("adgroup", "8", "9", "Conjunto", "paused", null, """{"productSetId":"3"}""");

    private static MetaEntity Ad()
        => new("ad", "7", "8", "Anúncio", "active", null, null);

    private static MetaMetric Metric(string adId)
        => new(
            "daily", "ad", Day, -1, "9", "Antiga", "8", "Conjunto", adId, "Anúncio",
            10, 4, 2.5m, 2, 1, 1.5m, 2m, 8m, 3, 1, 1, 1, 0, 2, 1, 1, 1, 1, 2, 2, 0.75m, 150m, 0.2m, 0.75m, 5.3333m);

    private static MetaMetric Hourly(int hour)
        => new(
            "hourly", "campaign", Day, hour, "9", "Antiga", "", null, "", null,
            4, 2, 1m, 1, 0, 0.5m, 0m, 0m, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0.5m, 125m, 0.25m, null, null);

    private static MetaConversion Conversion()
        => new("daily", Day, -1, "9", "8", "7", "omni_purchase", "primary", 2m, 8m, 0.75m);

    private static async Task<(int Daily, int Conversions, int Hourly)> CountsAsync(string connectionString)
        => (
            await ScalarAsync(connectionString, "SELECT COUNT(*) FROM ad_metrics WHERE account_id = @a AND date = @d AND granularity = 'daily'"),
            await ScalarAsync(connectionString, "SELECT COUNT(*) FROM ad_conversion_metrics WHERE account_id = @a AND date = @d"),
            await ScalarAsync(connectionString, "SELECT COUNT(*) FROM ad_metrics WHERE account_id = @a AND date = @d AND granularity = 'hourly'"));

    private static async Task<int> ScalarAsync(string connectionString, string sql)
    {
        await using var connection = new MySqlConnection(connectionString);
        await connection.OpenAsync();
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
            VALUES (@id, @agency, 'Conta Meta de teste do Mkt.Sync', UTC_TIMESTAMP(3))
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
            "DELETE FROM sync_day_evidence WHERE account_id = @a",
            "DELETE FROM sync_ledger WHERE account_id = @a",
            "DELETE FROM accounts WHERE id = @a",
        })
        {
            await using var command = new MySqlCommand(sql, connection);
            command.Parameters.AddWithValue("@a", AccountId);
            await command.ExecuteNonQueryAsync();
        }
    }
}
