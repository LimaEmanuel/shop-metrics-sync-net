using System.Text.Json;
using Mkt.Sync.Core.Ecommerce;
using Mkt.Sync.Core.Threading;

namespace Mkt.Sync.Adapters.Ecommerce.Uoou;

internal sealed record UoouDayFetch(
    IReadOnlyList<EcommerceOrder> Orders,
    int ListedOrders,
    int DetailedOrders,
    int SoldSkus,
    bool Truncated);

internal static class UoouOrderFetcher
{
    public static async Task<UoouDayFetch> FetchDayAsync(
        UoouClient client,
        string ymd,
        string timeZone,
        string channelCode,
        string? storeUrl,
        bool excludeExchangeCredit,
        CancellationToken cancellationToken)
    {
        var bounds = AccountTime.DayBounds(timeZone, ymd);
        var options = new UoouMapOptions(timeZone, storeUrl, excludeExchangeCredit);
        var orders = new List<EcommerceOrder>();
        var skus = new HashSet<string>(StringComparer.Ordinal);
        var listed = 0;

        var (pages, truncated) = await ListPagesAsync(client, ymd, cancellationToken);
        foreach (var items in pages)
        {
            listed += items.Count;
            foreach (var row in items)
            {
                if (row.ValueKind != JsonValueKind.Object)
                    continue;
                var channel = UoouJson.Object(row, "channel");
                var code = channel is { } named ? UoouJson.FirstString(named, "code") : null;
                if (!UoouRules.MatchesConfiguredChannel(code, channelCode))
                    continue;
                var order = UoouOrderMapper.Map(row, options);
                if (order is null || !UoouRules.Within(order.OrderedAt, bounds.From, bounds.To))
                    continue;
                orders.Add(order);
                foreach (var item in order.Items)
                {
                    var sku = item.ExternalSkuId ?? item.Sku;
                    if (!string.IsNullOrEmpty(sku))
                        skus.Add(sku);
                }
            }
        }

        var deduped = Dedupe(orders);
        var enriched = await EnrichCatalogAsync(client, deduped, cancellationToken);
        return new UoouDayFetch(enriched, listed, enriched.Count, skus.Count, truncated);
    }

    /// <summary>
    /// A primeira página traz <c>pages</c> no envelope, então as demais são
    /// independentes e saem em paralelo — dentro do mesmo limitador de 3 req/s.
    /// As páginas voltam na ordem do número, que é o que o <c>Dedupe</c> enxergava
    /// no laço sequencial. Sem <c>pages</c> no envelope, segue página a página.
    /// </summary>
    private static async Task<(List<List<JsonElement>> Pages, bool Truncated)> ListPagesAsync(
        UoouClient client,
        string ymd,
        CancellationToken cancellationToken)
    {
        var collected = new List<List<JsonElement>>();
        var (items, info) = UoouJson.UnwrapList(
            await client.GetAsync(UoouRules.OrdersPath(ymd, ymd, 1), cancellationToken), "orders");
        collected.Add(items);

        if (!UoouRules.HasMorePages(1, items.Count, info.Pages, info.Limit))
            return (collected, false);

        if (info.Pages is int total && total > 1)
        {
            var last = Math.Min(total, UoouRules.MaxPages);
            var rest = Enumerable.Range(2, last - 1).ToList();
            var bodies = await TaskMap.All(rest, UoouRules.PageConcurrency, async (page, _) =>
                UoouJson.UnwrapList(
                    await client.GetAsync(UoouRules.OrdersPath(ymd, ymd, page), cancellationToken), "orders").Items,
                cancellationToken);
            collected.AddRange(bodies);
            return (collected, total > UoouRules.MaxPages);
        }

        for (var page = 2; page <= UoouRules.MaxPages; page++)
        {
            var (more, moreInfo) = UoouJson.UnwrapList(
                await client.GetAsync(UoouRules.OrdersPath(ymd, ymd, page), cancellationToken), "orders");
            collected.Add(more);
            if (!UoouRules.HasMorePages(page, more.Count, moreInfo.Pages, moreInfo.Limit))
                return (collected, false);
        }

        return (collected, true);
    }

    private static async Task<IReadOnlyList<EcommerceOrder>> EnrichCatalogAsync(
        UoouClient client,
        IReadOnlyList<EcommerceOrder> orders,
        CancellationToken cancellationToken)
    {
        if (orders.Count == 0)
            return orders;

        var pending = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var order in orders)
        {
            foreach (var item in order.Items)
            {
                var productId = item.Product?.ExternalProductId;
                if (productId is not null && seen.Add(productId))
                    pending.Add(productId);
            }
        }

        if (pending.Count == 0)
            return orders;

        var infos = await client.ProductsAsync(pending, cancellationToken);
        return orders.Select(order => WithCatalog(order, infos)).ToArray();
    }

    private static EcommerceOrder WithCatalog(EcommerceOrder order, IReadOnlyDictionary<string, UoouProductInfo?> infos)
    {
        var changed = false;
        var items = new List<EcommerceOrderItem>(order.Items.Count);
        foreach (var item in order.Items)
        {
            var product = item.Product;
            if (product is null
                || !infos.TryGetValue(product.ExternalProductId, out var info)
                || info is null)
            {
                items.Add(item);
                continue;
            }

            changed = true;
            items.Add(item with
            {
                Ean = item.Ean ?? info.Ean,
                Brand = item.Brand ?? info.Brand,
                Product = product with
                {
                    StorefrontSlug = product.StorefrontSlug ?? info.Slug,
                    Ean = product.Ean ?? info.Ean,
                    Brand = product.Brand ?? info.Brand,
                    Categories = info.Categories,
                },
            });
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
}
