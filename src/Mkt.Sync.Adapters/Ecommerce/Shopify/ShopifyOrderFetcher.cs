using System.Text.Json;
using Mkt.Sync.Core.Ecommerce;

namespace Mkt.Sync.Adapters.Ecommerce.Shopify;

internal sealed record ShopifyDayFetch(
    IReadOnlyList<EcommerceOrder> Orders,
    int ListedOrders,
    int DetailedOrders,
    int SoldSkus,
    bool Truncated);

internal static class ShopifyOrderFetcher
{
    public static async Task<ShopifyDayFetch> FetchDayAsync(
        ShopifyAdminClient client,
        DateTime fromUtc,
        DateTime toUtc,
        CancellationToken cancellationToken)
    {
        var search = ShopifyRules.SearchQuery(fromUtc, toUtc);
        var orders = new List<EcommerceOrder>();
        var skus = new HashSet<string>(StringComparer.Ordinal);
        var listed = 0;
        string? cursor = null;
        var pageSize = ShopifyRules.OrdersPageSize;
        var truncated = false;
        var clean = 0;

        for (var page = 0; page < ShopifyRules.MaxPages; page++)
        {
            JsonElement response = default;
            var loaded = false;
            while (!loaded)
            {
                try
                {
                    response = await client.QueryAsync(
                        ShopifyOrderQuery.Orders,
                        new { cursor, query = search, pageSize },
                        cancellationToken);
                    loaded = true;
                }
                catch (ShopifyGraphqlException error) when (ShopifyRules.IsAccessScopeError(error.Message))
                {
                    throw new InvalidOperationException(
                        "A Shopify exigiu permissões adicionais para ler pedidos: "
                        + error.Message
                        + " Para janelas > 60 dias, peça aprovação do scope read_all_orders.");
                }
                catch (ShopifyGraphqlException error) when (ShopifyRules.IsQueryCostExceeded(error.Message) && pageSize > ShopifyRules.MinPageSize)
                {
                    var next = ShopifyRules.SmallerPageSize(pageSize);
                    Console.WriteLine($"[Shopify]   ↓ Reduzindo pageSize {pageSize} → {next} (Shopify cost > 1000)");
                    pageSize = next;
                    clean = 0;
                }
            }

            // Antes o pageSize só descia: um pedido grande logo no começo prendia o
            // dia inteiro em páginas mínimas. Agora ele volta, e nunca passa do
            // valor inicial.
            clean++;
            if (clean >= ShopifyRules.PagesBeforeGrowing && pageSize < ShopifyRules.OrdersPageSize)
            {
                var grown = ShopifyRules.LargerPageSize(pageSize);
                if (grown != pageSize)
                    Console.WriteLine($"[Shopify]   ↑ Retomando pageSize {pageSize} → {grown}");
                pageSize = grown;
                clean = 0;
            }

            var connection = ShopifyJson.Child(response, "orders");
            foreach (var node in ShopifyJson.Nodes(connection))
            {
                listed++;
                var order = ShopifyOrderMapper.Map(node, await RemainingLineItemsAsync(client, node, cancellationToken));
                if (order is null)
                    continue;
                orders.Add(order);
                foreach (var item in order.Items)
                {
                    if (!string.IsNullOrEmpty(item.ExternalSkuId))
                        skus.Add(item.ExternalSkuId);
                }
            }

            var pageInfo = ShopifyJson.Child(connection, "pageInfo");
            var hasNext = HasNextPage(pageInfo);
            if (!hasNext)
                break;

            cursor = ShopifyJson.AsString(ShopifyJson.Child(pageInfo, "endCursor"));
            if (cursor is null)
                break;
            if (page == ShopifyRules.MaxPages - 1)
            {
                truncated = true;
                break;
            }
        }

        return new ShopifyDayFetch(orders, listed, orders.Count, skus.Count, truncated);
    }

    /// <summary>
    /// Com mais de 50 itens, a Shopify marca <c>hasNextPage</c> em
    /// <c>lineItems.pageInfo</c>. O código pedia esse campo e nunca o lia, então o
    /// pedido entrava truncado. Devolve null quando não há o que buscar, e aí nada
    /// de novo sai pela rede.
    /// </summary>
    private static async Task<List<JsonElement>?> RemainingLineItemsAsync(
        ShopifyAdminClient client,
        JsonElement node,
        CancellationToken cancellationToken)
    {
        var lineItems = ShopifyJson.Child(node, "lineItems");
        var info = ShopifyJson.Child(lineItems, "pageInfo");
        if (!HasNextPage(info))
            return null;

        var gid = ShopifyJson.AsString(ShopifyJson.Child(node, "id"));
        var cursor = ShopifyJson.AsString(ShopifyJson.Child(info, "endCursor"));
        if (gid is null || cursor is null)
            return null;

        var extra = new List<JsonElement>();
        for (var page = 0; page < ShopifyRules.MaxLineItemPages; page++)
        {
            var data = await client.QueryAsync(
                ShopifyOrderQuery.OrderLineItems,
                new { id = gid, cursor, pageSize = ShopifyRules.LineItemsPageSize },
                cancellationToken);

            var connection = ShopifyJson.Child(ShopifyJson.Child(data, "order"), "lineItems");
            foreach (var line in ShopifyJson.Nodes(connection))
                extra.Add(line);

            var next = ShopifyJson.Child(connection, "pageInfo");
            if (!HasNextPage(next))
                break;
            cursor = ShopifyJson.AsString(ShopifyJson.Child(next, "endCursor"));
            if (cursor is null)
                break;
        }

        return extra.Count == 0 ? null : extra;
    }

    private static bool HasNextPage(JsonElement? pageInfo)
        => pageInfo is { } info
            && info.TryGetProperty("hasNextPage", out var flag)
            && flag.ValueKind == JsonValueKind.True;
}
