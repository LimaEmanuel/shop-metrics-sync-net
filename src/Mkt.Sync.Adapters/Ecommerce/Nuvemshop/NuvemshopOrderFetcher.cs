using System.Text.Json;
using Mkt.Sync.Core.Ecommerce;
using Mkt.Sync.Core.Threading;

namespace Mkt.Sync.Adapters.Ecommerce.Nuvemshop;

internal sealed record NuvemshopDayFetch(
    IReadOnlyList<EcommerceOrder> Orders,
    int ListedOrders,
    int DetailedOrders,
    int SoldSkus,
    bool Truncated);

internal static class NuvemshopOrderFetcher
{
    public static async Task<NuvemshopDayFetch> FetchDayAsync(
        NuvemshopClient client,
        string ymd,
        string timeZone,
        string? preferredLanguage,
        CancellationToken cancellationToken)
    {
        var (min, max) = NuvemshopRules.CreatedAtWindow(timeZone, ymd);
        var orders = new List<EcommerceOrder>();
        var skus = new HashSet<string>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var listed = 0;
        var truncated = false;
        string? next = NuvemshopRules.OrdersPath(min, max, 1);
        var page = 0;

        // Páginas já buscadas adiante no caminho sem cursor. O cursor `Link` não
        // permite saber a próxima URL sem ter a anterior, então ali nada é adiantado.
        var pending = new Queue<NuvemshopResponse>();

        while (true)
        {
            NuvemshopResponse response;
            if (pending.Count > 0)
            {
                response = pending.Dequeue();
            }
            else
            {
                if (next is null || !seen.Add(next))
                    break;
                response = await client.GetAsync(next, cancellationToken);
            }

            page++;
            var rows = NuvemshopJson.Rows(response.Body).ToList();
            listed += rows.Count;
            foreach (var row in rows)
            {
                if (row.ValueKind != JsonValueKind.Object)
                    continue;
                var order = NuvemshopOrderMapper.Map(row, preferredLanguage);
                if (order is null)
                    continue;
                orders.Add(order);
                foreach (var item in order.Items)
                {
                    if (!string.IsNullOrEmpty(item.ExternalSkuId))
                        skus.Add(item.ExternalSkuId);
                }
            }

            var following = NuvemshopRules.NextRequest(response.NextUrl, rows.Count, page, min, max);
            if (page >= NuvemshopRules.MaxPages && following is not null)
                truncated = true;
            if (following is null || page >= NuvemshopRules.MaxPages)
            {
                pending.Clear();
                break;
            }

            if (response.NextUrl is null && pending.Count == 0)
            {
                // Sem `Link`, a próxima página é só um número: dá para adiantar um lote
                // dentro da rajada do balde. O consumo segue na ordem da página, e a
                // primeira página curta encerra a leitura ali — como no laço anterior —,
                // de modo que o total listado não muda.
                var last = Math.Min(page + NuvemshopRules.PageConcurrency, NuvemshopRules.MaxPages);
                var numbers = Enumerable.Range(page + 1, last - page).ToList();
                foreach (var number in numbers)
                    seen.Add(NuvemshopRules.OrdersPath(min, max, number));

                var batch = await TaskMap.All(numbers, NuvemshopRules.PageConcurrency, async (number, _) =>
                    await client.GetAsync(NuvemshopRules.OrdersPath(min, max, number), cancellationToken),
                    cancellationToken);

                foreach (var fetched in batch)
                {
                    pending.Enqueue(fetched);
                    if (NuvemshopJson.Rows(fetched.Body).Count() < NuvemshopRules.OrdersPageSize)
                        break;
                }

                next = null;
            }
            else
            {
                next = following;
            }
        }

        var deduped = Dedupe(orders);
        return new NuvemshopDayFetch(deduped, listed, deduped.Count, skus.Count, truncated);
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
