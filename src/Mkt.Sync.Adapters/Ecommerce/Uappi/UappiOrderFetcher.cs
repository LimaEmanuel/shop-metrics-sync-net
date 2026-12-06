using System.Text.Json;
using Mkt.Sync.Core.Ecommerce;
using Mkt.Sync.Core.Threading;

namespace Mkt.Sync.Adapters.Ecommerce.Uappi;

internal sealed record UappiDayFetch(
    IReadOnlyList<EcommerceOrder> Orders,
    int ListedOrders,
    int DetailedOrders,
    int SoldSkus,
    bool Truncated);

internal static class UappiOrderFetcher
{
    public static async Task<UappiDayFetch> FetchDayAsync(
        UappiClient client,
        string ymd,
        string? timeZone,
        CancellationToken cancellationToken)
    {
        var filter = UappiRules.DataEmissao(ymd, ymd);
        var orders = new List<EcommerceOrder>();
        var skus = new HashSet<string>(StringComparer.Ordinal);
        var listed = 0;

        var (pages, finished) = await ListPagesAsync(client, filter, cancellationToken);
        foreach (var rows in pages)
        {
            listed += rows.Count;
            foreach (var row in rows)
            {
                if (row.ValueKind != JsonValueKind.Object)
                    continue;
                var order = UappiOrderMapper.Map(row, timeZone);
                if (order is null)
                    continue;
                orders.Add(order);
                foreach (var item in order.Items)
                {
                    var sku = item.Sku ?? item.ExternalSkuId;
                    if (!string.IsNullOrEmpty(sku))
                        skus.Add(sku);
                }
            }
        }

        var deduped = Dedupe(orders);
        var enriched = await EnrichStorefrontAsync(client, deduped, cancellationToken);
        return new UappiDayFetch(enriched, listed, enriched.Count, skus.Count, Truncated: !finished);
    }

    /// <summary>
    /// A primeira resposta traz <c>info.total</c>, então os offsets seguintes são
    /// conhecidos e saem em paralelo, dentro do balde de 120/min. Voltam na ordem
    /// do offset, que é a que o <c>Dedupe</c> enxergava no laço sequencial.
    /// Sem <c>info.total</c>, segue offset a offset.
    /// </summary>
    private static async Task<(List<List<JsonElement>> Pages, bool Finished)> ListPagesAsync(
        UappiClient client,
        string filter,
        CancellationToken cancellationToken)
    {
        var collected = new List<List<JsonElement>>();
        var first = await client.GetAsync(OrdersPath(filter, 0), UappiCallKind.List, cancellationToken);
        var rows = OrderRows(first);
        collected.Add(rows);

        if (rows.Count < UappiRules.OrdersPageSize)
            return (collected, true);

        var total = Total(first);
        if (total is int count)
        {
            if (count <= UappiRules.OrdersPageSize)
                return (collected, true);

            var wanted = Math.Min(
                (count + UappiRules.OrdersPageSize - 1) / UappiRules.OrdersPageSize,
                UappiRules.MaxPages);
            var offsets = Enumerable.Range(1, wanted - 1)
                .Select(index => index * UappiRules.OrdersPageSize)
                .ToList();
            var bodies = await TaskMap.All(offsets, UappiRules.PageConcurrency, async (offset, _) =>
                OrderRows(await client.GetAsync(OrdersPath(filter, offset), UappiCallKind.List, cancellationToken)),
                cancellationToken);

            // Página curta no meio encerra a leitura ali, como o laço sequencial
            // fazia, para que o total listado não mude.
            foreach (var page in bodies)
            {
                collected.Add(page);
                if (page.Count < UappiRules.OrdersPageSize)
                    break;
            }

            var finished = collected[^1].Count < UappiRules.OrdersPageSize
                || (long)collected.Count * UappiRules.OrdersPageSize >= count;
            return (collected, finished);
        }

        for (var page = 1; page < UappiRules.MaxPages; page++)
        {
            var body = await client.GetAsync(OrdersPath(filter, page * UappiRules.OrdersPageSize), UappiCallKind.List, cancellationToken);
            var more = OrderRows(body);
            collected.Add(more);
            if (more.Count < UappiRules.OrdersPageSize)
                return (collected, true);
        }

        return (collected, false);
    }

    private static async Task<IReadOnlyList<EcommerceOrder>> EnrichStorefrontAsync(
        UappiClient client,
        IReadOnlyList<EcommerceOrder> orders,
        CancellationToken cancellationToken)
    {
        var pending = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var urls = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var order in orders)
        {
            foreach (var item in order.Items)
            {
                var product = item.Product;
                if (product is null || product.StorefrontSlug is not null)
                    continue;
                if (!UappiRules.IsCatalogProductId(product.ExternalProductId) || !seen.Add(product.ExternalProductId))
                    continue;
                if (client.TryProductUrl(product.ExternalProductId, out var cached))
                    urls[product.ExternalProductId] = cached;
                else
                    pending.Add(product.ExternalProductId);
            }
        }

        var ids = pending.Take(UappiRules.MaxProductLookups).ToArray();
        using var gate = new SemaphoreSlim(UappiRules.ProductLookupConcurrency);
        var tasks = ids.Select(async id =>
        {
            await gate.WaitAsync(cancellationToken);
            try
            {
                var url = await client.ProductUrlAsync(id, cancellationToken);
                lock (urls)
                    urls[id] = url;
            }
            finally
            {
                gate.Release();
            }
        });
        await Task.WhenAll(tasks);

        if (urls.Count == 0)
            return orders;

        return orders.Select(order => WithSlug(order, urls)).ToArray();
    }

    private static EcommerceOrder WithSlug(EcommerceOrder order, IReadOnlyDictionary<string, string?> urls)
    {
        var changed = false;
        var items = new List<EcommerceOrderItem>(order.Items.Count);
        foreach (var item in order.Items)
        {
            var product = item.Product;
            if (product is null
                || product.StorefrontSlug is not null
                || !urls.TryGetValue(product.ExternalProductId, out var url)
                || url is null)
            {
                items.Add(item);
                continue;
            }

            changed = true;
            items.Add(item with { Product = product with { StorefrontSlug = url } });
        }

        return changed ? order with { Items = items } : order;
    }

    private static List<EcommerceOrder> Dedupe(List<EcommerceOrder> orders)
    {
        var byId = new Dictionary<string, EcommerceOrder>(StringComparer.Ordinal);
        foreach (var order in orders)
        {
            if (!byId.TryGetValue(order.ExternalOrderId, out var existing) || order.OrderedAt >= existing.OrderedAt)
                byId[order.ExternalOrderId] = order;
        }

        return byId.Values.ToList();
    }

    private static List<JsonElement> OrderRows(JsonElement body)
    {
        if (body.ValueKind == JsonValueKind.Array)
            return body.EnumerateArray().ToList();
        foreach (var name in new[] { "data", "orders", "pedidos", "items", "results" })
        {
            var child = UappiJson.Child(body, name);
            if (child is { } rows && rows.ValueKind == JsonValueKind.Array)
                return rows.EnumerateArray().ToList();
        }

        return [];
    }

    private static int? Total(JsonElement body)
    {
        var info = UappiJson.Object(body, "info");
        if (info is not { } block)
            return null;
        var total = UappiJson.Child(block, "total");
        if (total is { } value && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var parsed))
            return parsed;
        return null;
    }

    private static string OrdersPath(string dataEmissao, int offset)
    {
        return "/v2/orders?offset=" + offset.ToString(System.Globalization.CultureInfo.InvariantCulture)
            + "&limit=" + UappiRules.OrdersPageSize.ToString(System.Globalization.CultureInfo.InvariantCulture)
            + "&dataEmissao=" + Uri.EscapeDataString(dataEmissao)
            + "&order=" + Uri.EscapeDataString("id ASC");
    }
}
