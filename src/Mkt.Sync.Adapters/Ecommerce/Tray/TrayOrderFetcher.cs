using System.Text.Json;
using Mkt.Sync.Core.Ecommerce;
using Mkt.Sync.Core.Threading;

namespace Mkt.Sync.Adapters.Ecommerce.Tray;

internal sealed record TrayDayFetch(
    IReadOnlyList<EcommerceOrder> Orders,
    int ListedOrders,
    int DetailedOrders,
    int SoldSkus,
    bool Truncated,
    IReadOnlyList<string> FailedOrderIds);

internal static class TrayOrderFetcher
{
    public static async Task<TrayDayFetch> FetchDayAsync(
        TrayClient client,
        string ymd,
        string timeZone,
        string apiAddress,
        CancellationToken cancellationToken)
    {
        var dateFilter = TrayRules.DateFilter(ymd);
        var hostname = TrayRules.Hostname(apiAddress);
        var ids = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var listed = 0;
        var truncated = false;

        var (pages, pageTruncated) = await ListPagesAsync(client, dateFilter, cancellationToken);
        truncated = pageTruncated;
        foreach (var rows in pages)
        {
            listed += rows.Count;
            foreach (var row in rows)
            {
                var id = TrayJson.FirstString(row, "id");
                if (id is not null && seen.Add(id))
                    ids.Add(id);
            }
        }

        var details = new JsonElement?[ids.Count];
        var failed = new string?[ids.Count];
        using var gate = new SemaphoreSlim(TrayRules.DetailConcurrency);
        var tasks = ids.Select(async (orderId, index) =>
        {
            await gate.WaitAsync(cancellationToken);
            try
            {
                try
                {
                    details[index] = await client.CompleteAsync(orderId, cancellationToken);
                }
                catch (TrayAuthException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    failed[index] = orderId;
                    Console.Error.WriteLine($"[Tray] Falha no detalhe do pedido {orderId}: {ex.Message}");
                }
            }
            finally
            {
                gate.Release();
            }
        });

        // `await Task.WhenAll` relança a primeira exceção, nunca uma AggregateException:
        // o catch que existia aqui era código morto. A TrayAuthException sobe sozinha.
        await Task.WhenAll(tasks);

        var orders = new List<EcommerceOrder>();
        var failedIds = new List<string>();
        var skus = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < ids.Count; index++)
        {
            if (failed[index] is { } failedId)
                failedIds.Add(failedId);
            if (details[index] is not { } body)
                continue;
            var node = TrayJson.OrderNode(body);
            if (node is not { } orderNode)
                continue;
            var order = TrayOrderMapper.Map(orderNode, timeZone, hostname);
            if (order is null)
                continue;
            orders.Add(order);
            foreach (var item in order.Items)
            {
                var sku = item.Sku ?? item.ExternalSkuId ?? item.ExternalProductId;
                if (!string.IsNullOrEmpty(sku))
                    skus.Add(sku);
            }
        }

        return new TrayDayFetch(orders, listed, orders.Count, skus.Count, truncated, failedIds);
    }

    /// <summary>
    /// A primeira página já traz <c>paging.total</c>, então as demais são conhecidas
    /// e saem em paralelo sob o balde de 150/min. São consumidas na ordem da página,
    /// que é a que o laço sequencial entregava ao <c>Dedupe</c>. Página curta no meio
    /// encerra a leitura ali, como o laço fazia, para que <c>listed</c> não mude.
    /// Sem <c>paging.total</c>, segue página a página.
    /// </summary>
    private static async Task<(List<List<JsonElement>> Pages, bool Truncated)> ListPagesAsync(
        TrayClient client,
        string dateFilter,
        CancellationToken cancellationToken)
    {
        var body = await client.OrdersPageAsync(dateFilter, 1, cancellationToken);
        var rows = TrayJson.Unwrap(body, "Orders", "Order").ToList();
        var collected = new List<List<JsonElement>> { rows };
        var total = TrayJson.PagingTotal(body);

        if (TrayRules.TruncatedAtCap(1, rows.Count, total))
            return (collected, true);
        if (!TrayRules.HasAnotherPage(1, rows.Count, total))
            return (collected, false);

        if (total is not null)
        {
            var last = TrayRules.PageCount(total);
            if (last > 1)
            {
                var numbers = Enumerable.Range(2, last - 1).ToList();
                var fetched = await TaskMap.All(numbers, TrayRules.PageConcurrency, async (page, _) =>
                    TrayJson.Unwrap(await client.OrdersPageAsync(dateFilter, page, cancellationToken), "Orders", "Order").ToList(),
                    cancellationToken);
                foreach (var page in fetched)
                {
                    collected.Add(page);
                    if (page.Count < TrayRules.PageSize)
                        break;
                }
            }

            return (collected, TrayRules.TruncatedAtCap(collected.Count, collected[^1].Count, total));
        }

        for (var page = 2; page <= TrayRules.MaxPages; page++)
        {
            var next = await client.OrdersPageAsync(dateFilter, page, cancellationToken);
            var more = TrayJson.Unwrap(next, "Orders", "Order").ToList();
            collected.Add(more);
            var pageTotal = TrayJson.PagingTotal(next);
            if (TrayRules.TruncatedAtCap(page, more.Count, pageTotal))
                return (collected, true);
            if (!TrayRules.HasAnotherPage(page, more.Count, pageTotal))
                return (collected, false);
        }

        return (collected, false);
    }
}
