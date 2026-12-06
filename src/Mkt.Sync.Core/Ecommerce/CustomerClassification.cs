namespace Mkt.Sync.Core.Ecommerce;

public static class CustomerClassification
{
    public static IReadOnlyList<EcommerceOrder> Classify(
        IReadOnlyList<EcommerceOrder> orders,
        IReadOnlyList<PriorOrder> existing,
        int? lookbackMonths)
    {
        var months = Lookback.NormalizeMonths(lookbackMonths);
        var usePlatformFirst = months is null;
        var fromPlatform = new List<EcommerceOrder>();
        var pending = new List<EcommerceOrder>();

        foreach (var order in orders)
        {
            if (usePlatformFirst && order.PlatformFirstOrder is bool first)
            {
                fromPlatform.Add(order with
                {
                    CustomerOrderType = first ? "new" : "returning",
                    IsFirstCustomerOrder = first,
                });
            }
            else
            {
                pending.Add(order);
            }
        }

        if (pending.Count == 0)
            return fromPlatform.OrderBy(static o => o, OrderComparer.Instance).ToList();

        var batchIds = new HashSet<string>(orders.Select(static o => o.ExternalOrderId), StringComparer.Ordinal);
        var existingByDoc = new Dictionary<string, List<DateTime>>(StringComparer.Ordinal);
        foreach (var row in existing)
        {
            var doc = NormalizeKey(row.CustomerDocument);
            if (doc is null || batchIds.Contains(row.ExternalOrderId))
                continue;
            if (!existingByDoc.TryGetValue(doc, out var dates))
            {
                dates = [];
                existingByDoc[doc] = dates;
            }
            dates.Add(row.OrderedAt);
        }

        var grouped = new Dictionary<string, List<EcommerceOrder>>(StringComparer.Ordinal);
        var withoutDocument = new List<EcommerceOrder>();
        foreach (var order in pending)
        {
            var doc = NormalizeKey(order.CustomerDocument);
            if (doc is null)
            {
                withoutDocument.Add(order);
                continue;
            }
            if (!grouped.TryGetValue(doc, out var group))
            {
                group = [];
                grouped[doc] = group;
            }
            group.Add(order);
        }

        var classified = new List<EcommerceOrder>(fromPlatform);
        foreach (var (doc, customerOrders) in grouped)
        {
            customerOrders.Sort(static (a, b) => CompareOrders(a, b));
            var prior = existingByDoc.TryGetValue(doc, out var found) ? new List<DateTime>(found) : [];
            foreach (var order in customerOrders)
            {
                var previous = Lookback.LatestPrior(prior, order.OrderedAt);
                var isNew = Lookback.IsNew(previous, order.OrderedAt, months);
                classified.Add(order with
                {
                    CustomerOrderType = isNew ? "new" : "returning",
                    IsFirstCustomerOrder = isNew,
                });
                prior.Add(order.OrderedAt);
            }
        }

        foreach (var order in withoutDocument)
        {
            classified.Add(order with
            {
                CustomerOrderType = null,
                IsFirstCustomerOrder = null,
            });
        }

        classified.Sort(static (a, b) => CompareOrders(a, b));
        return classified;
    }

    public static string? NormalizeKey(string? value)
    {
        var trimmed = value?.Trim();
        return string.IsNullOrEmpty(trimmed) ? null : trimmed;
    }

    public static int CompareOrders(EcommerceOrder a, EcommerceOrder b)
    {
        var byDate = a.OrderedAt.CompareTo(b.OrderedAt);
        return byDate != 0 ? byDate : string.CompareOrdinal(a.ExternalOrderId, b.ExternalOrderId);
    }

    private sealed class OrderComparer : IComparer<EcommerceOrder>
    {
        public static readonly OrderComparer Instance = new();
        public int Compare(EcommerceOrder? x, EcommerceOrder? y) => CompareOrders(x!, y!);
    }
}
