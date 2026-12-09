using Mkt.Sync.Core.Integrity;
using System.Text.Json;
using Mkt.Sync.Core.GoogleAds;
using Mkt.Sync.Persistence;
using Mkt.Sync.Persistence.GoogleAds;
using MySqlConnector;

namespace Mkt.Sync.Tests;

/// <summary>
/// Grava o mesmo dia duas vezes no MySQL local. A conta de teste é removida no fim.
/// Nenhuma API é chamada e as contas reais não entram.
/// </summary>
[Collection("persist-local")]
public class GoogleAdsPersistLocalTests
{
    private const string AccountId = "mkt-sync-test-gads";
    private const string Day = "2001-06-07";

    [Fact]
    public async Task Same_day_replaces_metrics_without_touching_the_other_granularity()
    {
        var databaseUrl = DashboardEnvironment.LoadFrom(AppContext.BaseDirectory).GetValueOrDefault("DATABASE_URL") ?? "";
        Assert.False(string.IsNullOrWhiteSpace(databaseUrl), "DATABASE_URL ausente em mkt-sync/.env.");
        var connectionString = MySqlUrl.ToConnectionString(databaseUrl);

        await CleanAsync(connectionString);
        await CreateAccountAsync(connectionString);
        try
        {
            var store = new GoogleAdsDayStore(new SyncDatabase(databaseUrl));
            await store.UpsertEntitiesAsync(AccountId, [Campaign("Novo"), Ad()], CancellationToken.None);
            await store.UpsertEntitiesAsync(AccountId, [Campaign("Novo"), Ad()], CancellationToken.None);

            await store.ReplaceAsync(AccountId, Day, "daily", [Metric("100"), Metric("101")], [Conversion()], true, Evidence("daily"), CancellationToken.None);
            Assert.Equal((2, 1, 0), await CountsAsync(connectionString));
            await store.ReplaceAsync(AccountId, Day, "daily", [Metric("100"), Metric("101")], [Conversion()], true, Evidence("daily"), CancellationToken.None);
            Assert.Equal((2, 1, 0), await CountsAsync(connectionString));
            Assert.Equal(2, await ScalarAsync(connectionString, "SELECT COUNT(*) FROM ad_entities WHERE account_id = @a AND platform = 'google_ads'"));

            await store.ReplaceAsync(AccountId, Day, "daily", [Metric("100")], [Conversion()], true, Evidence("daily"), CancellationToken.None);
            Assert.Equal((1, 1, 0), await CountsAsync(connectionString));
            await store.ReplaceAsync(AccountId, Day, "daily", [], [], false, Evidence("daily"), CancellationToken.None);
            Assert.Equal((1, 1, 0), await CountsAsync(connectionString));

            await store.ReplaceAsync(AccountId, Day, "hourly", [Hourly(3), Hourly(4)], [], true, Evidence("hourly"), CancellationToken.None);
            Assert.Equal((1, 1, 2), await CountsAsync(connectionString));
            await store.ReplaceAsync(AccountId, Day, "hourly", [Hourly(3)], [], true, Evidence("hourly"), CancellationToken.None);
            Assert.Equal((1, 1, 1), await CountsAsync(connectionString));

            await store.MergeCreativesAsync(
                AccountId,
                [new GoogleAdsCreative("100", "Olá | Mundo", "https://loja.example/p")],
                CancellationToken.None);
            using (var data = JsonDocument.Parse(await TextAsync(connectionString, "SELECT platform_data FROM ad_entities WHERE account_id = @a AND entity_type = 'ad'")))
            {
                Assert.Equal("SEARCH", data.RootElement.GetProperty("channelSubType").GetString());
                Assert.Equal("Olá | Mundo", data.RootElement.GetProperty("adCopy").GetString());
                Assert.Equal("https://loja.example/p", data.RootElement.GetProperty("creativeUrl").GetString());
            }

            await store.RenameCampaignsAsync(AccountId, CancellationToken.None);
            Assert.Equal("Novo", await TextAsync(connectionString, "SELECT campaign_name FROM ad_metrics WHERE account_id = @a AND granularity = 'daily'"));
        }
        finally
        {
            await CleanAsync(connectionString);
        }
    }

    private static GoogleAdsEntity Campaign(string name)
        => new("campaign", "1", null, name, "active", "SEARCH", null);

    private static GoogleAdsEntity Ad()
        => new("ad", "100", "10", "Anúncio", "active", null, """{"channelSubType":"SEARCH"}""");

    private static GoogleAdsMetric Metric(string adId)
        => new(
            "daily",
            "ad",
            Day,
            -1,
            "1",
            "Antigo",
            "10",
            "Grupo",
            adId,
            "Anúncio",
            10,
            2,
            1.5m,
            1m,
            4m,
            3,
            0,
            5,
            0,
            0,
            0,
            0.75m,
            150m,
            0.2m,
            1.5m,
            2.6667m);

    private static GoogleAdsMetric Hourly(int hour)
        => new(
            "hourly",
            "campaign",
            Day,
            hour,
            "1",
            "Antigo",
            "",
            null,
            "",
            null,
            4,
            1,
            0.5m,
            0m,
            0m,
            1,
            0,
            0,
            0,
            0,
            0,
            0.5m,
            125m,
            0.25m,
            null,
            null);

    private static GoogleAdsConversion Conversion()
        => new("daily", Day, -1, "1", "Compra", "funnel", 2m, 8m, 0.75m);

    private static async Task<(int Daily, int Conversions, int Hourly)> CountsAsync(string connectionString)
    {
        return (
            await ScalarAsync(connectionString, "SELECT COUNT(*) FROM ad_metrics WHERE account_id = @a AND date = @d AND granularity = 'daily'"),
            await ScalarAsync(connectionString, "SELECT COUNT(*) FROM ad_conversion_metrics WHERE account_id = @a AND date = @d"),
            await ScalarAsync(connectionString, "SELECT COUNT(*) FROM ad_metrics WHERE account_id = @a AND date = @d AND granularity = 'hourly'"));
    }

    private static DayEvidence Evidence(string granularity)
        => DayEvidence.ForWrite(
            new DayWrite
            {
                AccountId = AccountId,
                Platform = GoogleAdsRules.Platform,
                Ymd = Day,
                Granularity = granularity,
                SettlesAt = DaySettle.SettleAt(GoogleAdsRules.Platform, Day, "America/Sao_Paulo"),
                RunId = DayEvidence.NewRunId(),
            },
            DateTime.UtcNow);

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
            VALUES (@id, @agency, 'Conta Google Ads de teste do Mkt.Sync', UTC_TIMESTAMP(3))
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
