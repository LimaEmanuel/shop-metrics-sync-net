using System.Globalization;
using System.Text.Json;
using Mkt.Sync.Core.Ecommerce;
using Mkt.Sync.Core.Threading;

namespace Mkt.Sync.Adapters.Ecommerce.Vtex;

internal sealed record VtexFirstOrder(string OrderId, DateTime? CreatedAt, int? TotalOrders);

internal static class VtexIdentity
{
    public const int Concurrency = 24;
    public const int PageSize = 50;
    public const int MaxPages = 5;

    public static async Task<IReadOnlyList<EcommerceOrder>> ApplyAsync(
        IReadOnlyList<EcommerceOrder> orders,
        string? hostname,
        Func<IReadOnlyList<string>, CancellationToken, Task<IReadOnlyDictionary<string, KnownCustomerDocument>>> loadKnown,
        IVtexTransport transport,
        CancellationToken cancellationToken)
    {
        var groups = new Dictionary<string, (HashSet<string> Raw, List<EcommerceOrder> Orders)>(StringComparer.Ordinal);
        foreach (var order in orders)
        {
            var normalized = VtexRules.NormalizeDocument(order.CustomerDocument);
            if (normalized is null)
                continue;
            if (!groups.TryGetValue(normalized, out var group))
            {
                group = (new HashSet<string>(StringComparer.Ordinal), []);
                groups[normalized] = group;
            }
            if (!string.IsNullOrWhiteSpace(order.CustomerDocument))
                group.Raw.Add(order.CustomerDocument);
            group.Orders.Add(order);
        }

        if (groups.Count == 0)
            return orders;

        var rawDocuments = groups.Values.SelectMany(static group => group.Raw).Distinct(StringComparer.Ordinal).ToList();
        var known = await loadKnown(rawDocuments, cancellationToken);
        var localAnswer = new Dictionary<string, DateTime?>(StringComparer.Ordinal);
        var toQuery = new List<string>();

        foreach (var (normalized, group) in groups)
        {
            known.TryGetValue(normalized, out var record);
            var batchEarliest = group.Orders.Min(static order => order.OrderedAt);
            if (VtexRules.CanReusePlatformFirst(record?.PlatformFirstAt, batchEarliest))
            {
                localAnswer[normalized] = record!.PlatformFirstAt;
                continue;
            }
            if (VtexRules.HasOlderLocalOrder(record?.EarliestOrderedAt, batchEarliest))
            {
                localAnswer[normalized] = null;
                continue;
            }
            toQuery.Add(normalized);
        }

        var resolved = await ResolveManyAsync(transport, hostname, toQuery, cancellationToken);
        return orders.Select(order =>
        {
            var normalized = VtexRules.NormalizeDocument(order.CustomerDocument);
            if (normalized is null)
                return order;
            if (localAnswer.TryGetValue(normalized, out var platformFirstAt))
            {
                var isFirst = platformFirstAt is not null && VtexRules.SameInstant(platformFirstAt.Value, order.OrderedAt);
                return order with
                {
                    PlatformFirstOrder = isFirst,
                    CustomerFirstOrderAt = platformFirstAt ?? order.CustomerFirstOrderAt,
                };
            }
            if (!resolved.TryGetValue(normalized, out var first))
                return order;
            var identity = VtexRules.IdentityFromFirstOrder(
                order.ExternalOrderId,
                first?.OrderId,
                first?.CreatedAt,
                first?.TotalOrders);
            return order with
            {
                PlatformFirstOrder = identity.PlatformFirstOrder,
                CustomerFirstOrderAt = identity.CustomerFirstOrderAt,
                CustomerOrdersCount = identity.CustomerOrdersCount,
            };
        }).ToList();
    }

    public static async Task<Dictionary<string, VtexFirstOrder?>> ResolveManyAsync(
        IVtexTransport transport,
        string? hostname,
        IReadOnlyList<string> documents,
        CancellationToken cancellationToken)
    {
        var resolved = new System.Collections.Concurrent.ConcurrentDictionary<string, VtexFirstOrder?>(StringComparer.Ordinal);
        await TaskMap.All(documents, Concurrency, async (document, _) =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                resolved[document] = await ResolveOneAsync(transport, hostname, document, cancellationToken);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                resolved[document] = null;
                Console.WriteLine("[vtex-identity] Falha ao consultar documento: " + error.Message);
            }
            return 0;
        }, cancellationToken);
        return new Dictionary<string, VtexFirstOrder?>(resolved, StringComparer.Ordinal);
    }

    public static async Task<VtexFirstOrder?> ResolveOneAsync(
        IVtexTransport transport,
        string? hostname,
        string document,
        CancellationToken cancellationToken)
    {
        var target = VtexRules.NormalizeHostname(hostname);
        int? totalOrders = null;
        for (var page = 1; page <= MaxPages; page++)
        {
            var response = await transport.GetAsync(
                VtexListQuery.OrdersPath(page, PageSize, DateTime.UnixEpoch, DateTime.UnixEpoch, document),
                cancellationToken);
            var items = VtexJson.Child(response, "list");
            if (page == 1)
            {
                var paging = VtexJson.Child(response, "paging");
                var total = paging is null ? null : VtexJson.AsDecimal(VtexJson.Child(paging.Value, "total"));
                totalOrders = total is null ? null : (int)decimal.Truncate(total.Value);
            }

            var count = 0;
            foreach (var item in VtexJson.Array(items))
            {
                count++;
                if (!VtexJson.IsObject(item))
                    continue;
                var orderId = VtexJson.AsString(VtexJson.Child(item, "orderId"));
                var itemHost = VtexJson.AsString(VtexJson.Child(item, "hostname"));
                if (!VtexRules.BelongsToStore(orderId, itemHost, target))
                    continue;
                return new VtexFirstOrder(orderId!.Trim(), VtexJson.ParseDate(VtexJson.Child(item, "creationDate")), totalOrders);
            }

            if (count < PageSize)
                break;
        }

        return null;
    }
}
