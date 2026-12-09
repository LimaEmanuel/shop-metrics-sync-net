using Mkt.Sync.Core.Integrity;
using Mkt.Sync.Core.AppsFlyer;
using Mkt.Sync.Persistence;
using Mkt.Sync.Persistence.AppsFlyer;
using Mkt.Sync.Persistence.Ecommerce;
using MySqlConnector;

namespace Mkt.Sync.Tests;

/// <summary>
/// Grava o mesmo dia duas vezes no MySQL local. A conta de teste é removida no fim.
/// Nenhuma API é chamada e as contas reais não entram.
/// </summary>
[Collection("persist-local")]
public class AppsFlyerPersistLocalTests
{
    private const string AccountId = "mkt-sync-test-appsflyer";
    private const string Day = "2001-06-09";
    private const string OtherDay = "2001-06-10";

    [Fact]
    public async Task Same_day_replaces_metrics_and_an_error_does_not_delete_them()
    {
        var databaseUrl = DashboardEnvironment.LoadFrom(AppContext.BaseDirectory).GetValueOrDefault("DATABASE_URL") ?? "";
        Assert.False(string.IsNullOrWhiteSpace(databaseUrl), "DATABASE_URL ausente em mkt-sync/.env.");
        var connectionString = MySqlUrl.ToConnectionString(databaseUrl);

        await CleanAsync(connectionString);
        await CreateAccountAsync(connectionString);
        try
        {
            var store = new AppsFlyerDayStore(new SyncDatabase(databaseUrl));
            var ledger = new SyncLedgerStore(new SyncDatabase(databaseUrl));
            var apps = new[] { "app.one", "app.two" };
            await store.ReplaceMetricsAsync(AccountId, Day, apps, [Metric("app.one", "Um"), Metric("app.one", "Dois", "8"), Metric("app.two", "Outro", "3")], Evidence(Day), CancellationToken.None);
            Assert.Equal(3, await CountAsync(connectionString, "SELECT COUNT(*) FROM appsflyer_daily_metrics WHERE account_id = @a AND date = @d"));
            await store.ReplaceMetricsAsync(AccountId, Day, apps, [Metric("app.one", "Um"), Metric("app.one", "Dois", "8"), Metric("app.two", "Outro", "3")], Evidence(Day), CancellationToken.None);
            Assert.Equal(3, await CountAsync(connectionString, "SELECT COUNT(*) FROM appsflyer_daily_metrics WHERE account_id = @a AND date = @d"));

            await store.ReplaceMetricsAsync(AccountId, OtherDay, apps, [Metric("app.one", "Fica", "1", OtherDay)], Evidence(OtherDay), CancellationToken.None);
            await store.ReplaceMetricsAsync(AccountId, Day, apps, [Metric("app.one", "Um")], Evidence(Day), CancellationToken.None);
            Assert.Equal(1, await CountAsync(connectionString, "SELECT COUNT(*) FROM appsflyer_daily_metrics WHERE account_id = @a AND date = @d"));
            Assert.Equal(1, await CountAsync(connectionString, "SELECT COUNT(*) FROM appsflyer_daily_metrics WHERE account_id = @a AND date = @o"));

            await store.ReplaceMetricsAsync(AccountId, Day, apps, [], Evidence(Day), CancellationToken.None);
            Assert.Equal(0, await CountAsync(connectionString, "SELECT COUNT(*) FROM appsflyer_daily_metrics WHERE account_id = @a AND date = @d"));
            Assert.Equal(1, await CountAsync(connectionString, "SELECT COUNT(*) FROM appsflyer_daily_metrics WHERE account_id = @a AND date = @o"));

            await store.ReplaceMetricsAsync(AccountId, Day, apps, [Metric("app.one", "Um")], Evidence(Day), CancellationToken.None);
            await ledger.MarkStatusAsync(AccountId, AppsFlyerRules.Platform, Day, "complete", CancellationToken.None);
            await ledger.MarkFailedAsync(AccountId, AppsFlyerRules.Platform, Day, "soma não fechou", CancellationToken.None);
            Assert.Equal(1, await CountAsync(connectionString, "SELECT COUNT(*) FROM appsflyer_daily_metrics WHERE account_id = @a AND date = @d"));
            Assert.Equal("error", await TextAsync(connectionString, "SELECT status FROM sync_ledger WHERE account_id = @a AND platform = 'appsflyer' AND date = @d"));

            await InsertOrderAsync(connectionString, "order-ext", "EXT-1", "N-1");
            await InsertOrderAsync(connectionString, "order-a", "A-1", "DUP");
            await InsertOrderAsync(connectionString, "order-b", "B-1", "DUP");
            await store.ApplyRawAsync(AccountId, new AppsFlyerRawResult(
                "app.one",
                Day,
                true,
                [Purchase("app.one", "EXT-1", "key-ext"), Purchase("app.one", "DUP", "key-dup")],
                Stamps("app.one", Day)), CancellationToken.None);
            await store.ApplyRawAsync(AccountId, Raw("app.two", "EXT-1", "key-other", OtherDay), CancellationToken.None);
            Assert.Equal("EXT-1", await TextAsync(connectionString, "SELECT order_id FROM appsflyer_purchases WHERE account_id = @a AND event_key = 'key-ext'"));
            Assert.Equal(1, await CountAsync(connectionString, "SELECT COUNT(*) FROM ecommerce_orders WHERE account_id = @a AND external_order_id = 'EXT-1'"));
            Assert.Equal("order-ext", await TextAsync(connectionString, "SELECT ecommerce_order_id FROM appsflyer_purchases WHERE account_id = @a AND event_key = 'key-ext'"));
            Assert.Equal("", await TextAsync(connectionString, "SELECT IFNULL(ecommerce_order_id, '') FROM appsflyer_purchases WHERE account_id = @a AND event_key = 'key-dup'"));

            await store.ApplyRawAsync(AccountId, new AppsFlyerRawResult("app.one", Day, true, [], Stamps("app.one", Day)), CancellationToken.None);
            Assert.Equal(0, await CountAsync(connectionString, "SELECT COUNT(*) FROM appsflyer_purchases WHERE account_id = @a AND app_id = 'app.one' AND event_date = @d"));
            Assert.Equal(1, await CountAsync(connectionString, "SELECT COUNT(*) FROM appsflyer_purchases WHERE account_id = @a AND app_id = 'app.two'"));
            Assert.Equal(3, await CountAsync(connectionString, "SELECT COUNT(*) FROM appsflyer_raw_pulls WHERE account_id = @a AND app_id = 'app.one' AND date = @d"));
        }
        finally
        {
            await CleanAsync(connectionString);
        }
    }

    private static AppsFlyerDailyMetric Metric(string appId, string name, string campaignId = "9", string? day = null)
        => new(appId, day ?? Day, "facebook", campaignId, name, 10, 2, 1, 4, 3, 1.25m, 9.5m, "BRL");

    private static AppsFlyerPurchase Purchase(string appId, string orderId, string key, string? day = null)
        => new(appId, key, new DateTime(2001, 6, 9, 12, 0, 0, DateTimeKind.Utc), day ?? Day, orderId, 10.5m, "BRL", "facebook", "Camp", "9", null, null, false, null);

    private static AppsFlyerRawResult Raw(string appId, string orderId, string key, string? day = null)
    {
        var date = day ?? Day;
        return new AppsFlyerRawResult(appId, date, true, [Purchase(appId, orderId, key, date)], Stamps(appId, date));
    }

    private static AppsFlyerRawPullStamp[] Stamps(string appId, string day)
        => AppsFlyerRules.RawReports.Select(report => new AppsFlyerRawPullStamp(appId, report, day)).ToArray();

    private static async Task<long> CountAsync(string connectionString, string sql)
    {
        await using var connection = new MySqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new MySqlCommand(sql, connection);
        command.Parameters.AddWithValue("@a", AccountId);
        command.Parameters.AddWithValue("@d", Day);
        command.Parameters.AddWithValue("@o", OtherDay);
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    private static DayEvidence Evidence(string ymd)
        => DayEvidence.ForWrite(
            new DayWrite
            {
                AccountId = AccountId,
                Platform = AppsFlyerRules.Platform,
                Ymd = ymd,
                Granularity = DayStates.Daily,
                SettlesAt = DaySettle.SettleAt(AppsFlyerRules.Platform, ymd, "America/Sao_Paulo"),
                RunId = DayEvidence.NewRunId(),
            },
            DateTime.UtcNow);

    private static async Task<string> TextAsync(string connectionString, string sql)
    {
        await using var connection = new MySqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new MySqlCommand(sql, connection);
        command.Parameters.AddWithValue("@a", AccountId);
        command.Parameters.AddWithValue("@d", Day);
        return Convert.ToString(await command.ExecuteScalarAsync()) ?? "";
    }

    private static async Task InsertOrderAsync(string connectionString, string id, string externalId, string number)
    {
        await using var connection = new MySqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new MySqlCommand(
            """
            INSERT INTO ecommerce_orders
              (id, account_id, platform, external_order_id, order_number, currency, ordered_at, created_at, updated_at)
            VALUES
              (@id, @a, 'vtex', @external, @number, 'BRL', '2001-06-09 12:00:00', UTC_TIMESTAMP(3), UTC_TIMESTAMP(3))
            """,
            connection);
        command.Parameters.AddWithValue("@id", id);
        command.Parameters.AddWithValue("@a", AccountId);
        command.Parameters.AddWithValue("@external", externalId);
        command.Parameters.AddWithValue("@number", number);
        await command.ExecuteNonQueryAsync();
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
            VALUES (@id, @agency, 'Conta AppsFlyer de teste do Mkt.Sync', UTC_TIMESTAMP(3))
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
            "DELETE FROM appsflyer_purchases WHERE account_id = @a",
            "DELETE FROM appsflyer_daily_metrics WHERE account_id = @a",
            "DELETE FROM appsflyer_raw_pulls WHERE account_id = @a",
            "DELETE FROM ecommerce_orders WHERE account_id = @a",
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
