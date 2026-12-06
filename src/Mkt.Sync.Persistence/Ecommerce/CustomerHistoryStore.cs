using System.Globalization;
using System.Text.Json;
using Mkt.Sync.Core.Ecommerce;
using MySqlConnector;

namespace Mkt.Sync.Persistence.Ecommerce;

internal sealed class CustomerHistoryStore
{
    private const string StoreOnly = """
        NOT (o.platform = 'vtex' AND UPPER(o.external_order_id) REGEXP '^(MZN|CTR|MGZ|NTS)')
        AND NOT (o.platform = 'shopify' AND LOWER(TRIM(COALESCE(o.sales_channel, ''))) = 'shopify_draft_order')
        """;

    public async Task SyncAsync(MySqlConnection connection, string accountId, int? rawLookback, CancellationToken cancellationToken)
    {
        var lookback = Lookback.NormalizeMonths(rawLookback);
        var orders = await Sql.QueryAsync(
            connection,
            $"""
            SELECT o.id, o.customer_document, o.ordered_at, COALESCE(o.total_value, 0)
            FROM ecommerce_orders o
            LEFT JOIN customer_order_history h
              ON h.account_id = o.account_id AND h.document = o.customer_document
            WHERE o.account_id = @p0
              AND o.customer_document IS NOT NULL
              AND TRIM(o.customer_document) <> ''
              AND {StoreOnly}
              AND h.id IS NULL
            ORDER BY o.ordered_at ASC, o.external_order_id ASC
            """,
            [accountId],
            static reader => (
                Id: reader.GetString(0),
                Document: reader.GetString(1).Trim(),
                OrderedAt: DateTime.SpecifyKind(reader.GetDateTime(2), DateTimeKind.Utc),
                Total: reader.GetDecimal(3)),
            cancellationToken);

        if (orders.Count == 0)
        {
            await DedupeAsync(connection, accountId, lookback, cancellationToken);
            await ApplyBaseAsync(connection, accountId, cancellationToken);
            return;
        }

        var byDoc = new Dictionary<string, List<(string Id, DateTime Date, decimal Value)>>(StringComparer.Ordinal);
        foreach (var order in orders)
        {
            if (!byDoc.TryGetValue(order.Document, out var group))
            {
                group = [];
                byDoc[order.Document] = group;
            }
            group.Add((order.Id, order.OrderedAt, order.Total));
        }

        var history = new List<object?[]>();
        var updates = new List<(string Id, string Type)>();
        foreach (var (doc, docOrders) in byDoc)
        {
            var payload = JsonSerializer.Serialize(docOrders.Select(row => new
            {
                date = AccountTime.ToJsIso(row.Date),
                value = row.Value,
            }));
            history.Add(
            [
                Guid.NewGuid().ToString("N"), accountId, doc, payload, docOrders.Count,
                docOrders.Sum(static row => row.Value),
            ]);
            for (var i = 0; i < docOrders.Count; i++)
            {
                var previous = i > 0 ? docOrders[i - 1].Date : (DateTime?)null;
                updates.Add((docOrders[i].Id, Lookback.IsNew(previous, docOrders[i].Date, lookback) ? "new" : "returning"));
            }
        }

        foreach (var slice in Chunk(history, 100))
        {
            var args = new List<object?>();
            var groups = new List<string>();
            foreach (var row in slice)
            {
                var start = args.Count;
                args.AddRange(row);
                groups.Add("(" + Sql.InClause(start, row.Length) + ")");
            }
            await Sql.RetryAsync(() => Sql.ExecAsync(
                connection,
                null,
                """
                INSERT INTO customer_order_history (id, account_id, document, order_dates, order_count, total_value)
                VALUES
                """ + string.Join(", ", groups) + """
                 AS new ON DUPLICATE KEY UPDATE
                  order_dates = new.order_dates, order_count = new.order_count, total_value = new.total_value
                """,
                args,
                cancellationToken), cancellationToken);
        }

        var guard = lookback is null ? "AND platform_first_order IS NULL" : "";
        foreach (var slice in Chunk(updates, 300))
        {
            await MarkAsync(connection, slice.Where(static row => row.Type == "new").Select(static row => row.Id).ToList(), "new", 1, guard, cancellationToken);
            await MarkAsync(connection, slice.Where(static row => row.Type == "returning").Select(static row => row.Id).ToList(), "returning", 0, guard, cancellationToken);
        }

        await DedupeAsync(connection, accountId, lookback, cancellationToken);
        await ApplyBaseAsync(connection, accountId, cancellationToken);
    }

    private static async Task MarkAsync(
        MySqlConnection connection,
        IReadOnlyList<string> ids,
        string type,
        byte first,
        string guard,
        CancellationToken cancellationToken)
    {
        if (ids.Count == 0)
            return;
        var args = new List<object?> { type, first };
        args.AddRange(ids);
        await Sql.RetryAsync(() => Sql.ExecAsync(
            connection,
            null,
            $"""
            UPDATE ecommerce_orders
            SET customer_order_type = @p0, is_first_customer_order = @p1
            WHERE id IN ({Sql.InClause(2, ids.Count)})
              {guard}
            """,
            args,
            cancellationToken), cancellationToken);
    }

    private static async Task DedupeAsync(MySqlConnection connection, string accountId, int? lookback, CancellationToken cancellationToken)
    {
        if (lookback is not null)
            return;
        await Sql.ExecAsync(
            connection,
            null,
            """
            UPDATE ecommerce_orders o
            JOIN (
              SELECT customer_document, MIN(customer_first_order_at) AS first_purchase_at
              FROM ecommerce_orders
              WHERE account_id = @p0
                AND customer_document IS NOT NULL
                AND TRIM(customer_document) <> ''
                AND customer_first_order_at IS NOT NULL
              GROUP BY customer_document
            ) f ON f.customer_document = o.customer_document
            SET o.customer_order_type = 'returning', o.is_first_customer_order = 0
            WHERE o.account_id = @p1
              AND o.is_first_customer_order = 1
              AND f.first_purchase_at < o.customer_first_order_at
            """,
            [accountId, accountId],
            cancellationToken);
    }

    private static async Task ApplyBaseAsync(MySqlConnection connection, string accountId, CancellationToken cancellationToken)
    {
        const string byDocument = """
            UPDATE ecommerce_orders o
            JOIN account_customer_base b
              ON b.account_id = o.account_id
             AND b.document IS NOT NULL AND b.document <> ''
             AND b.document = REGEXP_REPLACE(COALESCE(o.customer_document, ''), '[^0-9]', '')
            SET o.customer_order_type = 'returning', o.is_first_customer_order = 0
            WHERE o.account_id = @p0 AND o.is_first_customer_order = 1
            """;
        const string byEmail = """
            UPDATE ecommerce_orders o
            JOIN account_customer_base b
              ON b.account_id = o.account_id
             AND b.email IS NOT NULL AND b.email <> ''
             AND b.email = LOWER(TRIM(COALESCE(o.customer_email, '')))
            SET o.customer_order_type = 'returning', o.is_first_customer_order = 0
            WHERE o.account_id = @p0 AND o.is_first_customer_order = 1
            """;
        const string byPhone = """
            UPDATE ecommerce_orders o
            JOIN account_customer_base b
              ON b.account_id = o.account_id
             AND b.phone IS NOT NULL AND b.phone <> ''
             AND b.phone = REGEXP_REPLACE(COALESCE(o.customer_phone, ''), '[^0-9]', '')
            SET o.customer_order_type = 'returning', o.is_first_customer_order = 0
            WHERE o.account_id = @p0 AND o.is_first_customer_order = 1
            """;
        await Sql.ExecAsync(connection, null, byDocument, [accountId], cancellationToken);
        await Sql.ExecAsync(connection, null, byEmail, [accountId], cancellationToken);
        await Sql.ExecAsync(connection, null, byPhone, [accountId], cancellationToken);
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
}
