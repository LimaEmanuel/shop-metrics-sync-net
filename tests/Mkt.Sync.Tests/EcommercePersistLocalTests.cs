using Mkt.Sync.Core.Integrity;
using Mkt.Sync.Core.Ecommerce;
using Mkt.Sync.Persistence;
using Mkt.Sync.Persistence.Ecommerce;
using MySqlConnector;

namespace Mkt.Sync.Tests;

/// <summary>
/// Exercita o caminho de escrita contra o MySQL local, sob uma conta de teste
/// criada e removida pelo próprio teste. Nenhuma API de plataforma é chamada e
/// nenhuma linha das contas reais é tocada.
///
/// É a conferência que a Fase 6 pedia: gravar o mesmo dia duas vezes seguidas e
/// obter a mesma contagem. É assim que um delete removido por engano apareceria.
/// </summary>
[Collection("persist-local")]
public class EcommercePersistLocalTests
{
    private const string AccountId = "mkt-sync-test-persist";
    private const string Platform = "vtex";

    // Longe de qualquer dia real: a faixa de replace apaga tudo o que cair nela.
    private static DayEvidence Evidence()
        => DayEvidence.ForWrite(
            new DayWrite
            {
                AccountId = AccountId,
                Platform = Platform,
                Ymd = Day.ToString("yyyy-MM-dd"),
                Granularity = DayStates.Daily,
                SettlesAt = DaySettle.SettleAt(Platform, Day.ToString("yyyy-MM-dd"), "America/Sao_Paulo"),
                RunId = DayEvidence.NewRunId(),
            },
            DateTime.UtcNow);

    private static readonly DateTime Day = new(2001, 3, 4, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task Same_day_twice_keeps_the_same_rows()
    {
        var databaseUrl = DashboardEnvironment.LoadFrom(AppContext.BaseDirectory).GetValueOrDefault("DATABASE_URL") ?? "";
        Assert.False(string.IsNullOrWhiteSpace(databaseUrl), "DATABASE_URL ausente em mkt-sync/.env.");
        var connectionString = MySqlUrl.ToConnectionString(databaseUrl);

        await CleanAsync(connectionString);
        await CreateAccountAsync(connectionString);
        try
        {
            var store = new EcommerceOrderStore(new SyncDatabase(databaseUrl));
            var orders = new[] { Order("tst-1", 2), Order("tst-2", 1) };

            var first = await store.PersistAsync(
                AccountId, Platform, "America/Sao_Paulo", null, orders, Evidence(), CancellationToken.None,
                syncCustomerHistory: false);
            Assert.Equal(2, first.Orders);
            var baseline = await CountsAsync(connectionString);
            Assert.Equal((2, 3, 2), baseline);

            // Segunda passagem idêntica: sem faixa de replace, o delete por
            // external_order_id é a única defesa contra duplicata.
            await store.PersistAsync(
                AccountId, Platform, "America/Sao_Paulo", null, orders, Evidence(), CancellationToken.None,
                syncCustomerHistory: false);
            Assert.Equal(baseline, await CountsAsync(connectionString));

            // Terceira passagem com faixa: os dois deletes rodam juntos.
            await store.PersistAsync(
                AccountId, Platform, "America/Sao_Paulo", null, orders, Evidence(), CancellationToken.None,
                replaceFrom: Day.AddDays(-1), replaceTo: Day.AddDays(1), syncCustomerHistory: false);
            Assert.Equal(baseline, await CountsAsync(connectionString));

            // Dia que encolheu: o pedido que sumiu da plataforma sai do banco.
            await store.PersistAsync(
                AccountId, Platform, "America/Sao_Paulo", null, [orders[0]], Evidence(), CancellationToken.None,
                replaceFrom: Day.AddDays(-1), replaceTo: Day.AddDays(1), syncCustomerHistory: false);
            Assert.Equal((1, 2, 1), await CountsAsync(connectionString));
        }
        finally
        {
            await CleanAsync(connectionString);
        }
    }

    private static EcommerceOrder Order(string externalId, int items) => new()
    {
        ExternalOrderId = externalId,
        OrderNumber = externalId,
        Status = "invoiced",
        Currency = "BRL",
        OrderedAt = Day,
        CustomerKey = "doc:" + externalId,
        CustomerDocument = "0000000000" + externalId.Length,
        CustomerEmail = externalId + "@exemplo.invalid",
        ItemsTotal = 100m * items,
        TotalValue = 100m * items,
        Coupons = [new EcommerceCoupon("CUPOM-" + externalId, "code", 5m, null)],
        Items = Enumerable.Range(0, items).Select(index => new EcommerceOrderItem(
            index,
            externalId + "-item-" + index,
            "prod-" + index,
            "sku-" + index,
            "SKU-" + index,
            null,
            null,
            "Produto " + index,
            "Marca",
            1,
            100m,
            100m,
            100m,
            null,
            100m,
            null,
            new EcommerceProduct(
                "prod-" + index,
                "sku-" + index,
                "SKU-" + index,
                null,
                null,
                "Produto " + index,
                "Marca",
                null,
                "produto-" + index,
                [new EcommerceCategory("cat-1", "Categoria", null)],
                [new EcommerceCollection("col-1", "Coleção")]))).ToList(),
    };

    private static async Task<(int Orders, int Items, int Coupons)> CountsAsync(string connectionString)
    {
        await using var connection = new MySqlConnection(connectionString);
        await connection.OpenAsync();
        return (
            await ScalarAsync(connection, "SELECT COUNT(*) FROM ecommerce_orders WHERE account_id = @a"),
            await ScalarAsync(connection, "SELECT COUNT(*) FROM ecommerce_order_items i JOIN ecommerce_orders o ON o.id = i.order_id WHERE o.account_id = @a"),
            await ScalarAsync(connection, "SELECT COUNT(*) FROM ecommerce_order_coupons WHERE account_id = @a"));
    }

    private static async Task<int> ScalarAsync(MySqlConnection connection, string sql)
    {
        await using var command = new MySqlCommand(sql, connection);
        command.Parameters.AddWithValue("@a", AccountId);
        return Convert.ToInt32(await command.ExecuteScalarAsync());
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
            VALUES (@id, @agency, 'Conta de teste do Mkt.Sync', UTC_TIMESTAMP(3))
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
        string[] statements =
        [
            "DELETE i FROM ecommerce_order_items i JOIN ecommerce_orders o ON o.id = i.order_id WHERE o.account_id = @a",
            "DELETE FROM ecommerce_order_coupons WHERE account_id = @a",
            "DELETE FROM ecommerce_orders WHERE account_id = @a",
            "DELETE l FROM ecommerce_product_categories l JOIN ecommerce_products p ON p.id = l.product_id WHERE p.account_id = @a",
            "DELETE l FROM ecommerce_product_collections l JOIN ecommerce_products p ON p.id = l.product_id WHERE p.account_id = @a",
            "DELETE FROM ecommerce_products WHERE account_id = @a",
            "DELETE FROM ecommerce_categories WHERE account_id = @a",
            "DELETE FROM ecommerce_collections WHERE account_id = @a",
            "DELETE FROM customer_order_history WHERE account_id = @a",
            "DELETE FROM sync_ledger WHERE account_id = @a",
            "DELETE FROM sync_day_evidence WHERE account_id = @a",
            "DELETE FROM accounts WHERE id = @a",
        ];
        foreach (var sql in statements)
        {
            await using var command = new MySqlCommand(sql, connection);
            command.Parameters.AddWithValue("@a", AccountId);
            await command.ExecuteNonQueryAsync();
        }
    }
}
