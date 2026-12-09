using System.Text.Json;
using Mkt.Sync.Core.Ecommerce;
using Mkt.Sync.Core.Integrity;
using Mkt.Sync.Persistence.Integrity;
using MySqlConnector;

namespace Mkt.Sync.Persistence.Ecommerce;

public sealed record EcommercePersistResult(int Orders, int Items, int Products, int Categories, int Collections, decimal GrossAmount);

public sealed class EcommerceOrderStore
{
    private const string StoreOnly = """
        NOT (platform = 'vtex' AND UPPER(external_order_id) REGEXP '^(MZN|CTR|MGZ|NTS)')
        AND NOT (platform = 'shopify' AND LOWER(TRIM(COALESCE(sales_channel, ''))) = 'shopify_draft_order')
        """;

    private readonly SyncDatabase _database;
    private readonly DayEvidenceStore _evidence;
    private readonly SyncLedgerStore _ledger;

    public EcommerceOrderStore(SyncDatabase database)
    {
        _database = database;
        _evidence = new DayEvidenceStore(database);
        _ledger = new SyncLedgerStore(database);
    }

    /// <summary>
    /// A evidência tem de ser a desta conta e plataforma. O dia dela é o dia da
    /// fatia que esta chamada grava; trocá-la gravaria um dia sob o estado de outro.
    /// </summary>
    private static void RequireMatch(DayEvidence evidence, string accountId, string platform)
    {
        if (evidence.AccountId != accountId
            || evidence.Platform != platform
            || evidence.Granularity != DayStates.Daily)
        {
            throw new ArgumentException("A evidência não é desta fatia.", nameof(evidence));
        }
    }

    public async Task<IReadOnlyDictionary<string, KnownCustomerDocument>> LoadKnownDocumentsAsync(
        string accountId,
        IReadOnlyList<string> rawDocuments,
        CancellationToken cancellationToken)
    {
        var found = new Dictionary<string, KnownCustomerDocument>(StringComparer.Ordinal);
        if (rawDocuments.Count == 0)
            return found;

        await _database.ReadAsync(async (connection, ct) =>
        {
            foreach (var chunk in Chunk(rawDocuments, 200))
            {
                var args = new List<object?> { accountId };
                args.AddRange(chunk);
                var sql = $"""
                    SELECT customer_document, MIN(ordered_at), MIN(customer_first_order_at)
                    FROM ecommerce_orders
                    WHERE account_id = @p0 AND platform = 'vtex'
                      AND customer_document IN ({Sql.InClause(1, chunk.Count)})
                      AND {StoreOnly}
                    GROUP BY customer_document
                    """;
                var rows = await Sql.QueryAsync(connection, sql, args, reader => (
                    Document: reader.GetString(0),
                    First: reader.IsDBNull(1) ? (DateTime?)null : reader.GetDateTime(1),
                    Platform: reader.IsDBNull(2) ? (DateTime?)null : reader.GetDateTime(2)), ct);
                foreach (var row in rows)
                {
                    var normalized = VtexRules.NormalizeDocument(row.Document);
                    if (normalized is null)
                        continue;
                    found.TryGetValue(normalized, out var current);
                    found[normalized] = new KnownCustomerDocument(
                        Earliest(current?.EarliestOrderedAt, row.First),
                        Earliest(current?.PlatformFirstAt, row.Platform));
                }
            }
            return 0;
        }, cancellationToken);

        return found;
    }

    public async Task<EcommercePersistResult> PersistAsync(
        string accountId,
        string platform,
        string timeZone,
        int? lookbackMonths,
        IReadOnlyList<EcommerceOrder> orders,
        DayEvidence evidence,
        CancellationToken cancellationToken,
        DateTime? replaceFrom = null,
        DateTime? replaceTo = null,
        bool syncCustomerHistory = true)
    {
        RequireMatch(evidence, accountId, platform);
        await using var connection = await _database.OpenWriteAsync(cancellationToken);
        var prior = await LoadPriorAsync(connection, accountId, orders, cancellationToken);
        var classified = Dedupe(CustomerClassification.Classify(orders, prior, lookbackMonths));
        var products = CollectProducts(classified);
        var categories = new Dictionary<string, EcommerceCategory>(StringComparer.Ordinal);
        var collections = new Dictionary<string, EcommerceCollection>(StringComparer.Ordinal);
        foreach (var product in products)
        {
            foreach (var category in product.Categories)
                categories[category.ExternalCategoryId] = category;
            foreach (var collection in product.Collections)
                collections[collection.ExternalCollectionId] = collection;
        }

        var now = Sql.ForDb(DateTime.UtcNow);
        await Sql.RetryAsync(() => UpsertCategories(connection, accountId, platform, categories.Values, now, cancellationToken), cancellationToken);
        await Sql.RetryAsync(() => UpsertCollections(connection, accountId, platform, collections.Values, now, cancellationToken), cancellationToken);
        await Sql.RetryAsync(() => UpsertProducts(connection, accountId, platform, products, now, cancellationToken), cancellationToken);

        var productIds = await IdsAsync(connection, "ecommerce_products", "external_product_id", accountId, platform, products.Select(static p => p.ExternalProductId).ToList(), cancellationToken);
        var categoryIds = await IdsAsync(connection, "ecommerce_categories", "external_category_id", accountId, platform, categories.Keys.ToList(), cancellationToken);
        var collectionIds = await IdsAsync(connection, "ecommerce_collections", "external_collection_id", accountId, platform, collections.Keys.ToList(), cancellationToken);

        var iana = AccountTime.NormalizeTimeZone(timeZone);
        var orderRows = classified.Select(order => (Id: Guid.NewGuid().ToString("N"), Order: order)).ToList();
        var orderIdByExternal = orderRows.ToDictionary(static row => row.Order.ExternalOrderId, static row => row.Id, StringComparer.Ordinal);

        // Pedidos e filhos numa transação só. Antes eram duas, e entre elas havia
        // uma janela em que o pedido existia sem item. Como o rollback agora desfaz
        // também a inserção dos pedidos, uma nova tentativa reaproveita os mesmos
        // GUIDs sem risco de chave duplicada.
        //
        // Os dois deletes continuam: o por faixa apaga o que está dentro da janela
        // e o por external_order_id apaga a mesma chave que esteja fora dela — e um
        // não cobre o outro, porque a data filtrada na plataforma nem sempre é a
        // mesma que vira `ordered_at`.
        await Sql.RetryAsync(async () =>
        {
            await using var tx = await connection.BeginTransactionAsync(cancellationToken);
            try
            {
                if (replaceFrom is DateTime from && replaceTo is DateTime to)
                    await DeleteOrdersInRangeAsync(connection, tx, accountId, platform, from, to, cancellationToken);
                await DeleteOrdersAsync(connection, tx, accountId, platform, orderRows.Select(static row => row.Order.ExternalOrderId).ToList(), cancellationToken);
                await InsertOrdersAsync(connection, tx, accountId, platform, iana, orderRows, now, cancellationToken);
                await InsertChildrenAsync(connection, tx, accountId, platform, orderRows, orderIdByExternal, productIds, now, cancellationToken);
                await _evidence.UpsertInTransactionAsync(connection, tx, evidence, cancellationToken);
                await _ledger.ProjectInTransactionAsync(connection, tx, evidence, cancellationToken);
                await tx.CommitAsync(cancellationToken);
            }
            catch
            {
                await tx.RollbackAsync(cancellationToken);
                throw;
            }
        }, cancellationToken);

        await ReplaceLinksAsync(connection, products, productIds, categoryIds, "ecommerce_product_categories", "category_id", static product => product.Categories.Select(static c => c.ExternalCategoryId), now, cancellationToken);
        await ReplaceLinksAsync(connection, products, productIds, collectionIds, "ecommerce_product_collections", "collection_id", static product => product.Collections.Select(static c => c.ExternalCollectionId), now, cancellationToken);

        if (syncCustomerHistory)
            await SyncCustomerHistoryAsync(connection, accountId, lookbackMonths, cancellationToken);

        var items = classified.Sum(static order => order.Items.Count);
        return new EcommercePersistResult(
            classified.Count,
            items,
            products.Count,
            categories.Count,
            collections.Count,
            classified.Sum(static order => order.TotalValue ?? 0));
    }

    /// <summary>
    /// Reclassifica novo/recorrente e aplica a base de clientes da conta.
    ///
    /// É de escopo de conta, não de dia: varre <c>ecommerce_orders</c> inteiro e
    /// roda quatro <c>UPDATE…JOIN</c> sobre a conta. Chamar uma vez por dia
    /// sincronizado fazia um backfill de 365 dias repetir isso 365 vezes, em série,
    /// atrás do gate de escrita — o sync TypeScript nunca fez isso, lá a chamada é
    /// disparada sem await. Os CLIs passam <c>syncCustomerHistory: false</c> no laço
    /// de dias e chamam esta sobrecarga uma única vez, no fim do run.
    ///
    /// A rotina é idempotente: rodar uma vez sobre o conjunto final produz o mesmo
    /// estado que rodar N vezes sobre conjuntos crescentes.
    /// </summary>
    public async Task SyncCustomerHistoryAsync(string accountId, int? lookbackMonths, CancellationToken cancellationToken)
    {
        await using var connection = await _database.OpenWriteAsync(cancellationToken);
        await SyncCustomerHistoryAsync(connection, accountId, lookbackMonths, cancellationToken);
    }

    private static async Task SyncCustomerHistoryAsync(
        MySqlConnection connection,
        string accountId,
        int? lookbackMonths,
        CancellationToken cancellationToken)
    {
        try
        {
            await new CustomerHistoryStore().SyncAsync(connection, accountId, lookbackMonths, cancellationToken);
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"[sync] Failed to update customer order history for {accountId}: {error.Message}");
        }
    }

    private static async Task<List<PriorOrder>> LoadPriorAsync(
        MySqlConnection connection,
        string accountId,
        IReadOnlyList<EcommerceOrder> orders,
        CancellationToken cancellationToken)
    {
        var documents = orders
            .Select(static order => CustomerClassification.NormalizeKey(order.CustomerDocument))
            .Where(static doc => doc is not null)
            .Distinct(StringComparer.Ordinal)
            .Cast<string>()
            .ToList();
        var prior = new List<PriorOrder>();
        foreach (var chunk in Chunk(documents, 200))
        {
            var args = new List<object?> { accountId };
            args.AddRange(chunk);
            var sql = $"""
                SELECT external_order_id, customer_document, ordered_at
                FROM ecommerce_orders
                WHERE account_id = @p0 AND customer_document IN ({Sql.InClause(1, chunk.Count)})
                """;
            prior.AddRange(await Sql.QueryAsync(connection, sql, args, reader => new PriorOrder(
                reader.GetString(0),
                reader.IsDBNull(1) ? null : reader.GetString(1),
                DateTime.SpecifyKind(reader.GetDateTime(2), DateTimeKind.Utc)), cancellationToken));
        }
        return prior;
    }

    private static async Task DeleteOrdersInRangeAsync(
        MySqlConnection connection,
        MySqlTransaction transaction,
        string accountId,
        string platform,
        DateTime from,
        DateTime to,
        CancellationToken cancellationToken)
    {
        var ids = await Sql.QueryAsync(
            connection,
            transaction,
            """
            SELECT id FROM ecommerce_orders
            WHERE account_id = @p0 AND platform = @p1 AND ordered_at >= @p2 AND ordered_at <= @p3
            """,
            [accountId, platform, Sql.ForDb(from), Sql.ForDb(to)],
            static reader => reader.GetString(0),
            cancellationToken);
        foreach (var chunk in Chunk(ids, 250))
        {
            var idArgs = chunk.Cast<object?>().ToList();
            var inIds = Sql.InClause(0, chunk.Count);
            await Sql.ExecAsync(connection, transaction, $"DELETE FROM ecommerce_order_items WHERE order_id IN ({inIds})", idArgs, cancellationToken);
            await Sql.ExecAsync(connection, transaction, $"DELETE FROM ecommerce_order_coupons WHERE order_id IN ({inIds})", idArgs, cancellationToken);
            await Sql.ExecAsync(connection, transaction, $"DELETE FROM ecommerce_orders WHERE id IN ({inIds})", idArgs, cancellationToken);
        }
    }

    private static async Task DeleteOrdersAsync(
        MySqlConnection connection,
        MySqlTransaction transaction,
        string accountId,
        string platform,
        IReadOnlyList<string> externalIds,
        CancellationToken cancellationToken)
    {
        foreach (var chunk in Chunk(externalIds, 250))
        {
            var args = new List<object?> { accountId, platform };
            args.AddRange(chunk);
            var ids = await Sql.QueryAsync(
                connection,
                transaction,
                $"SELECT id FROM ecommerce_orders WHERE account_id = @p0 AND platform = @p1 AND external_order_id IN ({Sql.InClause(2, chunk.Count)})",
                args,
                static reader => reader.GetString(0),
                cancellationToken);
            if (ids.Count == 0)
                continue;
            var idArgs = ids.Cast<object?>().ToList();
            var inIds = Sql.InClause(0, ids.Count);
            await Sql.ExecAsync(connection, transaction, $"DELETE FROM ecommerce_order_items WHERE order_id IN ({inIds})", idArgs, cancellationToken);
            await Sql.ExecAsync(connection, transaction, $"DELETE FROM ecommerce_order_coupons WHERE order_id IN ({inIds})", idArgs, cancellationToken);
            await Sql.ExecAsync(connection, transaction, $"DELETE FROM ecommerce_orders WHERE id IN ({inIds})", idArgs, cancellationToken);
        }
    }

    private static async Task InsertOrdersAsync(
        MySqlConnection connection,
        MySqlTransaction transaction,
        string accountId,
        string platform,
        string iana,
        IReadOnlyList<(string Id, EcommerceOrder Order)> rows,
        DateTime now,
        CancellationToken cancellationToken)
    {
        const string prefix = """
            INSERT INTO ecommerce_orders (
              id, account_id, platform, external_order_id, order_number, sequence, marketplace_order_id,
              status, status_description, currency, ordered_at, ordered_hour_local, cancelled_hour_local,
              ordered_date_local, cancelled_date_local, approved_at, invoiced_at, cancelled_at,
              delivery_estimated_at, delivery_estimate_days, delivery_postal_code, delivery_city, delivery_state,
              delivery_country, hostname, sales_channel, sales_channel_name, customer_key, customer_external_id,
              customer_email, customer_name, customer_document, customer_phone, customer_order_type,
              is_first_customer_order, platform_first_order, customer_first_order_at, customer_orders_count,
              items_total, discounts_total, catalog_markdown_total, other_promo_discounts_total, shipping_total,
              tax_total, total_value, utm_source, utm_medium, utm_campaign, utm_term, utm_content, payment_method,
              marketing_tags, coupon_codes, created_at, updated_at
            ) VALUES
            """;
        var values = rows.Select(row =>
        {
            var order = row.Order;
            return new object?[]
            {
                row.Id, accountId, platform, Sql.Cut(order.ExternalOrderId, 191), Sql.Cut(order.OrderNumber, 191),
                Sql.Cut(order.Sequence, 191), Sql.Cut(order.MarketplaceOrderId, 191), Sql.Cut(order.Status, 64),
                Sql.Cut(order.StatusDescription, 191), Sql.Cut(order.Currency ?? "BRL", 3), Sql.ForDb(order.OrderedAt),
                Hour(order.OrderedAt, iana), Hour(order.CancelledAt, iana), Date(order.OrderedAt, iana), Date(order.CancelledAt, iana),
                When(order.ApprovedAt), When(order.InvoicedAt), When(order.CancelledAt), When(order.DeliveryEstimatedAt),
                order.DeliveryEstimateDays, Sql.Cut(order.DeliveryPostalCode, 32), Sql.Cut(order.DeliveryCity, 191),
                Sql.Cut(order.DeliveryState, 64), Sql.Cut(order.DeliveryCountry, 2), Sql.Cut(order.Hostname, 512), Sql.Cut(order.SalesChannel, 64),
                Sql.Cut(order.SalesChannelName, 191), Sql.Cut(order.CustomerKey, 191), Sql.Cut(order.CustomerExternalId, 191),
                Sql.Cut(order.CustomerEmail, 191), Sql.Cut(order.CustomerName, 191), Sql.Cut(order.CustomerDocument, 64),
                Sql.Cut(order.CustomerPhone, 64), Sql.Cut(order.CustomerOrderType, 20), Bit(order.IsFirstCustomerOrder),
                Bit(order.PlatformFirstOrder), When(order.CustomerFirstOrderAt), order.CustomerOrdersCount,
                Sql.Money(order.ItemsTotal), Sql.Money(order.DiscountsTotal), Sql.Money(order.CatalogMarkdownTotal),
                Sql.Money(order.OtherPromoDiscountsTotal), Sql.Money(order.ShippingTotal), Sql.Money(order.TaxTotal),
                Sql.Money(order.TotalValue), Sql.Cut(order.Utm?.Source, 191), Sql.Cut(order.Utm?.Medium, 191),
                Sql.Cut(order.Utm?.Campaign, 191), Sql.Cut(order.Utm?.Term, 191), Sql.Cut(order.Utm?.Content, 191),
                Sql.Cut(order.PaymentMethod, 191), Tags(order.MarketingTags), CouponCodes(order), now, now,
            };
        }).ToList();
        await BulkAsync(connection, transaction, prefix, "", values, cancellationToken);
    }

    private static async Task InsertChildrenAsync(
        MySqlConnection connection,
        MySqlTransaction transaction,
        string accountId,
        string platform,
        IReadOnlyList<(string Id, EcommerceOrder Order)> rows,
        Dictionary<string, string> orderIdByExternal,
        Dictionary<string, string> productIds,
        DateTime now,
        CancellationToken cancellationToken)
    {
        // Os ids destas linhas são GUIDs criados neste PersistAsync e inseridos
        // nesta mesma transação: por construção não existe filho apontando para
        // eles. O delete que havia aqui varria 250 ids por vez para apagar nada.
        var items = new List<object?[]>();
        var coupons = new List<object?[]>();
        foreach (var (id, order) in rows)
        {
            if (!orderIdByExternal.TryGetValue(order.ExternalOrderId, out var orderId))
                continue;
            foreach (var item in order.Items)
            {
                var externalProduct = item.ExternalProductId ?? item.Product?.ExternalProductId;
                items.Add(
                [
                    Guid.NewGuid().ToString("N"), orderId,
                    externalProduct is not null && productIds.TryGetValue(externalProduct, out var productId) ? productId : null,
                    item.LineIndex, Sql.Cut(item.ExternalItemId, 191), Sql.Cut(externalProduct, 191),
                    Sql.Cut(item.ExternalSkuId ?? item.Product?.ExternalSkuId, 191),
                    Sql.Cut(item.Sku ?? item.Product?.Sku, 191), Sql.Cut(item.RefId ?? item.Product?.RefId, 191),
                    Sql.Cut(item.Ean ?? item.Product?.Ean, 64), Sql.Cut(item.Name, 191) ?? "Item sem nome",
                    Sql.Cut(item.Brand ?? item.Product?.Brand, 191), item.Quantity, Sql.Money(item.UnitPrice),
                    Sql.Money(item.ListPrice), Sql.Money(item.SellingPrice), Sql.Money(item.DiscountValue),
                    Sql.Money(item.TotalValue), Sql.Cut(item.WarehouseId, 64), now, now,
                ]);
            }

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var coupon in order.Coupons ?? [])
            {
                var code = coupon.Code.Trim();
                if (code.Length == 0 || !seen.Add(code))
                    continue;
                coupons.Add(
                [
                    Guid.NewGuid().ToString("N"), orderId, accountId, Sql.Cut(code, 191),
                    Sql.Cut(coupon.Type, 32) ?? "code", Sql.Money(coupon.DiscountAmount),
                    Sql.Money(coupon.DiscountBaseAmount), platform, now, now,
                ]);
            }
        }

        await BulkAsync(connection, transaction, """
            INSERT INTO ecommerce_order_items (
              id, order_id, product_id, line_index, external_item_id, external_product_id, external_sku_id,
              sku, ref_id, ean, name, brand, quantity, unit_price, list_price, selling_price, discount_value,
              total_value, warehouse_id, created_at, updated_at
            ) VALUES
            """, "", items, cancellationToken);
        await BulkAsync(connection, transaction, """
            INSERT INTO ecommerce_order_coupons (
              id, order_id, account_id, coupon_code, coupon_type, discount_amount, discount_base_amount,
              platform, created_at, updated_at
            ) VALUES
            """, "", coupons, cancellationToken);
    }

    private static async Task UpsertCategories(MySqlConnection connection, string accountId, string platform, IEnumerable<EcommerceCategory> categories, DateTime now, CancellationToken cancellationToken)
    {
        var rows = categories.Select(category => new object?[]
        {
            Guid.NewGuid().ToString("N"), accountId, platform, Sql.Cut(category.ExternalCategoryId, 191),
            Sql.Cut(category.Name, 191), Sql.Cut(category.Path, 512), now, now,
        }).ToList();
        await BulkAsync(connection, null, """
            INSERT INTO ecommerce_categories
              (id, account_id, platform, external_category_id, name, path, created_at, updated_at)
            VALUES
            """, """
             AS new ON DUPLICATE KEY UPDATE
              name = new.name, path = new.path, updated_at = new.updated_at
            """, rows, cancellationToken);
    }

    private static async Task UpsertCollections(MySqlConnection connection, string accountId, string platform, IEnumerable<EcommerceCollection> collections, DateTime now, CancellationToken cancellationToken)
    {
        var rows = collections.Select(collection => new object?[]
        {
            Guid.NewGuid().ToString("N"), accountId, platform, Sql.Cut(collection.ExternalCollectionId, 191),
            Sql.Cut(collection.Name, 191), now, now,
        }).ToList();
        await BulkAsync(connection, null, """
            INSERT INTO ecommerce_collections
              (id, account_id, platform, external_collection_id, name, created_at, updated_at)
            VALUES
            """, " AS new ON DUPLICATE KEY UPDATE name = new.name, updated_at = new.updated_at", rows, cancellationToken);
    }

    private static async Task UpsertProducts(MySqlConnection connection, string accountId, string platform, IReadOnlyList<EcommerceProduct> products, DateTime now, CancellationToken cancellationToken)
    {
        var rows = products.Select(product => new object?[]
        {
            Guid.NewGuid().ToString("N"), accountId, platform, Sql.Cut(product.ExternalProductId, 191),
            Sql.Cut(product.ExternalSkuId, 191), Sql.Cut(product.Sku, 191), Sql.Cut(product.RefId, 191),
            Sql.Cut(product.Ean, 64), Sql.Cut(product.Name, 191) ?? "Produto sem nome", Sql.Cut(product.Brand, 191),
            Sql.Cut(product.ImageUrl, 2048), Sql.Cut(product.StorefrontSlug, 512), now, now,
        }).ToList();
        await BulkAsync(connection, null, """
            INSERT INTO ecommerce_products (
              id, account_id, platform, external_product_id, external_sku_id, sku, ref_id, ean, name, brand,
              image_url, storefront_slug, created_at, updated_at
            ) VALUES
            """, """
             AS new ON DUPLICATE KEY UPDATE
              external_sku_id = new.external_sku_id, sku = new.sku, ref_id = new.ref_id, ean = new.ean,
              name = new.name, brand = new.brand, image_url = new.image_url,
              storefront_slug = COALESCE(new.storefront_slug, ecommerce_products.storefront_slug), updated_at = new.updated_at
            """, rows, cancellationToken);
    }

    private static async Task ReplaceLinksAsync(
        MySqlConnection connection,
        IReadOnlyList<EcommerceProduct> products,
        Dictionary<string, string> productIds,
        Dictionary<string, string> otherIds,
        string table,
        string otherColumn,
        Func<EcommerceProduct, IEnumerable<string>> externalIds,
        DateTime now,
        CancellationToken cancellationToken)
    {
        var links = new List<(string ProductId, string OtherId)>();
        foreach (var product in products)
        {
            if (!productIds.TryGetValue(product.ExternalProductId, out var productId))
                continue;
            foreach (var external in externalIds(product))
            {
                if (otherIds.TryGetValue(external, out var otherId))
                    links.Add((productId, otherId));
            }
        }
        links = links.Distinct().ToList();
        var ids = links.Select(static link => link.ProductId).Distinct(StringComparer.Ordinal).ToList();
        await Sql.RetryAsync(async () =>
        {
            await using var tx = await connection.BeginTransactionAsync(cancellationToken);
            try
            {
                foreach (var chunk in Chunk(ids, 250))
                {
                    var args = chunk.Cast<object?>().ToList();
                    await Sql.ExecAsync(connection, tx, $"DELETE FROM {table} WHERE product_id IN ({Sql.InClause(0, chunk.Count)})", args, cancellationToken);
                }
                var rows = links.Select(link => new object?[] { link.ProductId, link.OtherId, now }).ToList();
                await BulkAsync(connection, tx, $"INSERT INTO {table} (product_id, {otherColumn}, created_at) VALUES ", "", rows, cancellationToken);
                await tx.CommitAsync(cancellationToken);
            }
            catch
            {
                await tx.RollbackAsync(cancellationToken);
                throw;
            }
        }, cancellationToken);
    }

    private static async Task<Dictionary<string, string>> IdsAsync(
        MySqlConnection connection,
        string table,
        string column,
        string accountId,
        string platform,
        IReadOnlyList<string> externalIds,
        CancellationToken cancellationToken)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var chunk in Chunk(externalIds.Where(static id => !string.IsNullOrEmpty(id)).Distinct(StringComparer.Ordinal).ToList(), 200))
        {
            if (chunk.Count == 0)
                continue;
            var args = new List<object?> { accountId, platform };
            args.AddRange(chunk);
            var sql = $"SELECT id, {column} FROM {table} WHERE account_id = @p0 AND platform = @p1 AND {column} IN ({Sql.InClause(2, chunk.Count)})";
            var rows = await Sql.QueryAsync(connection, sql, args, static reader => (reader.GetString(0), reader.GetString(1)), cancellationToken);
            foreach (var (id, external) in rows)
                map[external] = id;
        }
        return map;
    }

    private static async Task BulkAsync(
        MySqlConnection connection,
        MySqlTransaction? transaction,
        string prefix,
        string suffix,
        IReadOnlyList<object?[]> rows,
        CancellationToken cancellationToken)
    {
        foreach (var slice in Chunk(rows, 200))
        {
            if (slice.Count == 0)
                continue;
            var args = new List<object?>();
            var groups = new List<string>();
            foreach (var row in slice)
            {
                var start = args.Count;
                args.AddRange(row);
                groups.Add("(" + Sql.InClause(start, row.Length) + ")");
            }
            await Sql.ExecAsync(connection, transaction, prefix + string.Join(", ", groups) + suffix, args, cancellationToken);
        }
    }

    private static List<EcommerceOrder> Dedupe(IReadOnlyList<EcommerceOrder> orders)
    {
        var map = new Dictionary<string, EcommerceOrder>(StringComparer.Ordinal);
        foreach (var order in orders)
        {
            if (!map.TryGetValue(order.ExternalOrderId, out var existing) || order.OrderedAt >= existing.OrderedAt)
                map[order.ExternalOrderId] = order;
        }
        var list = map.Values.ToList();
        list.Sort(CustomerClassification.CompareOrders);
        return list;
    }

    private static List<EcommerceProduct> CollectProducts(IReadOnlyList<EcommerceOrder> orders)
    {
        var byId = new Dictionary<string, EcommerceProduct>(StringComparer.Ordinal);
        foreach (var order in orders)
        {
            foreach (var item in order.Items)
            {
                var product = item.Product;
                if (product is null)
                    continue;
                if (!byId.TryGetValue(product.ExternalProductId, out var existing))
                {
                    byId[product.ExternalProductId] = product;
                    continue;
                }
                byId[product.ExternalProductId] = product with
                {
                    Categories = product.Categories.Count > 0 ? product.Categories : existing.Categories,
                    Collections = product.Collections.Count > 0 ? product.Collections : existing.Collections,
                };
            }
        }
        return byId.Values.ToList();
    }

    /// <summary>Fatia por índice. O <c>Skip(i).Take(size)</c> de antes era O(n²).</summary>
    private static IEnumerable<List<T>> Chunk<T>(IReadOnlyList<T> items, int size)
    {
        for (var i = 0; i < items.Count; i += size)
        {
            var take = Math.Min(size, items.Count - i);
            var slice = new List<T>(take);
            for (var j = 0; j < take; j++)
                slice.Add(items[i + j]);
            yield return slice;
        }
    }

    private static DateTime? Earliest(DateTime? left, DateTime? right)
    {
        if (left is null) return right;
        if (right is null) return left;
        return left.Value <= right.Value ? left : right;
    }

    private static object? Hour(DateTime? utc, string iana) => AccountTime.LocalHour(utc, iana);
    private static object? Date(DateTime? utc, string iana) => AccountTime.LocalDate(utc, iana) is { } day ? Sql.ForDb(day) : null;
    private static object? When(DateTime? utc) => utc is null ? null : Sql.ForDb(utc.Value);
    private static object? Bit(bool? value) => value is null ? null : value.Value ? (byte)1 : (byte)0;

    private static string? Tags(IReadOnlyList<string>? tags)
        => tags is null || tags.Count == 0 ? null : JsonSerializer.Serialize(tags);

    private static string? CouponCodes(EcommerceOrder order)
    {
        if (order.Coupons is null)
            return null;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var codes = new List<string>();
        foreach (var coupon in order.Coupons)
        {
            var code = coupon.Code.Trim();
            if (code.Length == 0 || !seen.Add(code))
                continue;
            codes.Add(code);
        }
        return codes.Count == 0 ? null : string.Join(",", codes);
    }
}
