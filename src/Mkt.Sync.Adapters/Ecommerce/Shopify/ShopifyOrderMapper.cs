using System.Text.RegularExpressions;
using System.Text.Json;
using Mkt.Sync.Core.Ecommerce;

namespace Mkt.Sync.Adapters.Ecommerce.Shopify;

internal static class ShopifyOrderMapper
{
    private static readonly Regex Digits = new(@"^\d+$", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <param name="extraLines">
    /// Itens além dos 50 da primeira página, lidos pela consulta complementar.
    /// Entram no fim, na ordem em que a Shopify os devolveu.
    /// </param>
    public static EcommerceOrder? Map(JsonElement node, IReadOnlyList<JsonElement>? extraLines = null)
    {
        if (node.ValueKind != JsonValueKind.Object)
            return null;

        var gid = ShopifyJson.AsString(ShopifyJson.Child(node, "id"));
        var externalOrderId = ShopifyJson.AsString(ShopifyJson.Child(node, "legacyResourceId")) ?? LegacyId(gid);
        if (externalOrderId is null)
            return null;

        var lineNodes = ShopifyJson.Nodes(ShopifyJson.Child(node, "lineItems")).ToList();
        if (extraLines is { Count: > 0 })
            lineNodes.AddRange(extraLines);
        var items = new List<EcommerceOrderItem>(lineNodes.Count);
        for (var index = 0; index < lineNodes.Count; index++)
            items.Add(MapItem(lineNodes[index], index));

        var orderedAt = ShopifyJson.ParseDate(ShopifyJson.Child(node, "processedAt"))
            ?? ShopifyJson.ParseDate(ShopifyJson.Child(node, "createdAt"))
            ?? DateTime.UtcNow;
        var customer = ShopifyJson.Child(node, "customer");
        var identity = MapIdentity(node, customer, gid);
        var delivery = Delivery(node, orderedAt);
        var currency = ShopifyJson.First(
            MoneyCurrency(ShopifyJson.Child(node, "currentTotalPriceSet")),
            ShopifyJson.AsString(ShopifyJson.Child(node, "currencyCode")),
            ShopifyJson.AsString(ShopifyJson.Child(node, "presentmentCurrencyCode"))) ?? "BRL";
        var cancelledAt = ShopifyJson.ParseDate(ShopifyJson.Child(node, "cancelledAt"));
        var address = ShopifyJson.Child(node, "shippingAddress");
        var customerEmail = ShopifyJson.First(
            ShopifyJson.AsString(ShopifyJson.Child(customer, "email")),
            ShopifyJson.AsString(ShopifyJson.Child(node, "email")));
        var customerId = LegacyId(ShopifyJson.AsString(ShopifyJson.Child(customer, "id")))
            ?? ShopifyJson.AsString(ShopifyJson.Child(customer, "legacyResourceId"));

        return new EcommerceOrder
        {
            ExternalOrderId = externalOrderId,
            OrderNumber = ShopifyJson.First(
                ShopifyJson.AsString(ShopifyJson.Child(node, "name")),
                ShopifyJson.AsString(ShopifyJson.Child(node, "confirmationNumber"))),
            Sequence = ShopifyJson.First(
                ShopifyJson.AsString(ShopifyJson.Child(node, "legacyResourceId")),
                ShopifyJson.AsString(ShopifyJson.Child(node, "confirmationNumber"))),
            MarketplaceOrderId = ShopifyJson.AsString(ShopifyJson.Child(node, "sourceIdentifier")),
            Status = ShopifyJson.First(
                ShopifyJson.AsString(ShopifyJson.Child(node, "displayFinancialStatus")),
                cancelledAt is null ? null : "cancelled",
                ShopifyJson.AsString(ShopifyJson.Child(node, "displayFulfillmentStatus"))),
            StatusDescription = ShopifyJson.First(
                ShopifyJson.AsString(ShopifyJson.Child(node, "displayFulfillmentStatus")),
                ShopifyJson.AsString(ShopifyJson.Child(node, "displayFinancialStatus"))),
            Currency = currency,
            OrderedAt = orderedAt,
            ApprovedAt = ShopifyJson.ParseDate(ShopifyJson.Child(node, "processedAt")),
            InvoicedAt = FulfilledAt(node),
            CancelledAt = cancelledAt,
            DeliveryEstimatedAt = delivery.At,
            DeliveryEstimateDays = delivery.Days,
            DeliveryPostalCode = ShopifyJson.AsString(ShopifyJson.Child(address, "zip")),
            DeliveryCity = ShopifyJson.AsString(ShopifyJson.Child(address, "city")),
            DeliveryState = ShopifyJson.First(
                ShopifyJson.AsString(ShopifyJson.Child(address, "provinceCode")),
                ShopifyJson.AsString(ShopifyJson.Child(address, "province"))),
            DeliveryCountry = ShopifyRules.NormalizeCountry(ShopifyJson.First(
                ShopifyJson.AsString(ShopifyJson.Child(address, "countryCodeV2")),
                ShopifyJson.AsString(ShopifyJson.Child(address, "country")))),
            SalesChannel = ShopifyJson.AsString(ShopifyJson.Child(node, "sourceName")),
            CustomerKey = CustomerKey(node, customer, customerId, customerEmail),
            CustomerExternalId = customerId,
            CustomerEmail = customerEmail,
            CustomerName = JoinName(
                ShopifyJson.AsString(ShopifyJson.Child(customer, "firstName")),
                ShopifyJson.AsString(ShopifyJson.Child(customer, "lastName"))) ?? customerEmail,
            CustomerDocument = identity.CustomerDocument,
            CustomerPhone = ShopifyJson.First(
                ShopifyJson.AsString(ShopifyJson.Child(customer, "phone")),
                ShopifyJson.AsString(ShopifyJson.Child(node, "phone"))),
            PlatformFirstOrder = identity.PlatformFirstOrder,
            CustomerFirstOrderAt = identity.CustomerFirstOrderAt,
            CustomerOrdersCount = identity.CustomerOrdersCount,
            ItemsTotal = Money(ShopifyJson.Child(node, "currentSubtotalPriceSet"))
                ?? Money(ShopifyJson.Child(node, "subtotalPriceSet")),
            DiscountsTotal = Money(ShopifyJson.Child(node, "currentTotalDiscountsSet"))
                ?? Money(ShopifyJson.Child(node, "totalDiscountsSet")),
            ShippingTotal = Money(ShopifyJson.Child(node, "totalShippingPriceSet")),
            TaxTotal = Money(ShopifyJson.Child(node, "currentTotalTaxSet"))
                ?? Money(ShopifyJson.Child(node, "totalTaxSet")),
            TotalValue = Money(ShopifyJson.Child(node, "currentTotalPriceSet"))
                ?? Money(ShopifyJson.Child(node, "totalPriceSet")),
            Utm = Utm(node),
            PaymentMethod = Payment(node),
            MarketingTags = Tags(node, customer),
            Coupons = Coupons(node),
            Items = items,
        };
    }

    private static EcommerceOrderItem MapItem(JsonElement line, int index)
    {
        var quantity = Quantity(line);
        var listPrice = Money(ShopifyJson.Child(line, "originalUnitPriceSet"));
        var sellingPrice = Money(ShopifyJson.Child(line, "discountedUnitPriceSet")) ?? listPrice;
        var unitPrice = sellingPrice ?? listPrice;
        var total = Money(ShopifyJson.Child(line, "discountedTotalSet"))
            ?? Money(ShopifyJson.Child(line, "originalTotalSet"))
            ?? (quantity > 0 && unitPrice is not null ? unitPrice * quantity : null);
        var variant = ShopifyJson.Child(line, "variant");
        var product = ShopifyJson.Child(variant, "product") ?? ShopifyJson.Child(line, "product");
        var productRecord = Product(line, variant, product);

        return new EcommerceOrderItem(
            index,
            LegacyId(ShopifyJson.AsString(ShopifyJson.Child(line, "id"))),
            LegacyId(ShopifyJson.AsString(ShopifyJson.Child(product, "id")))
                ?? ShopifyJson.AsString(ShopifyJson.Child(product, "legacyResourceId")),
            LegacyId(ShopifyJson.AsString(ShopifyJson.Child(variant, "id")))
                ?? ShopifyJson.AsString(ShopifyJson.Child(variant, "legacyResourceId")),
            ShopifyJson.First(
                ShopifyJson.AsString(ShopifyJson.Child(variant, "sku")),
                ShopifyJson.AsString(ShopifyJson.Child(line, "sku"))),
            ShopifyJson.AsString(ShopifyJson.Child(product, "handle")),
            ShopifyJson.AsString(ShopifyJson.Child(variant, "barcode")),
            ShopifyJson.First(
                ShopifyJson.AsString(ShopifyJson.Child(line, "name")),
                ShopifyJson.AsString(ShopifyJson.Child(line, "title")),
                ShopifyJson.AsString(ShopifyJson.Child(product, "title"))) ?? "Item sem nome",
            ShopifyJson.First(
                ShopifyJson.AsString(ShopifyJson.Child(line, "vendor")),
                ShopifyJson.AsString(ShopifyJson.Child(product, "vendor"))),
            quantity,
            unitPrice,
            listPrice,
            sellingPrice,
            Money(ShopifyJson.Child(line, "totalDiscountSet")),
            total,
            null,
            productRecord);
    }

    private static EcommerceProduct? Product(JsonElement line, JsonElement? variant, JsonElement? product)
    {
        var handle = ShopifyJson.AsString(ShopifyJson.Child(product, "handle"));
        var externalProductId = LegacyId(ShopifyJson.AsString(ShopifyJson.Child(product, "id")))
            ?? ShopifyJson.AsString(ShopifyJson.Child(product, "legacyResourceId"))
            ?? handle;
        if (externalProductId is null)
            return null;

        return new EcommerceProduct(
            externalProductId,
            LegacyId(ShopifyJson.AsString(ShopifyJson.Child(variant, "id")))
                ?? ShopifyJson.AsString(ShopifyJson.Child(variant, "legacyResourceId")),
            ShopifyJson.First(
                ShopifyJson.AsString(ShopifyJson.Child(variant, "sku")),
                ShopifyJson.AsString(ShopifyJson.Child(line, "sku"))),
            handle,
            ShopifyJson.AsString(ShopifyJson.Child(variant, "barcode")),
            ShopifyJson.First(
                ShopifyJson.AsString(ShopifyJson.Child(product, "title")),
                ShopifyJson.AsString(ShopifyJson.Child(line, "title")),
                ShopifyJson.AsString(ShopifyJson.Child(line, "name"))) ?? "Produto sem nome",
            ShopifyJson.First(
                ShopifyJson.AsString(ShopifyJson.Child(product, "vendor")),
                ShopifyJson.AsString(ShopifyJson.Child(line, "vendor"))),
            ShopifyJson.First(
                ShopifyJson.AsString(ShopifyJson.Child(ShopifyJson.Child(variant, "image"), "url")),
                ShopifyJson.AsString(ShopifyJson.Child(ShopifyJson.Child(product, "featuredImage"), "url")),
                ShopifyJson.AsString(ShopifyJson.Child(ShopifyJson.Child(line, "image"), "url"))),
            handle,
            Categories(product),
            Collections(product));
    }

    private static IReadOnlyList<EcommerceCategory> Categories(JsonElement? product)
    {
        var productType = ShopifyJson.AsString(ShopifyJson.Child(product, "productType"));
        if (productType is null)
            return [];
        return [new EcommerceCategory("productType:" + productType, productType, productType)];
    }

    private static IReadOnlyList<EcommerceCollection> Collections(JsonElement? product)
    {
        var seen = new Dictionary<string, EcommerceCollection>(StringComparer.Ordinal);
        foreach (var node in ShopifyJson.Nodes(ShopifyJson.Child(product, "collections")))
        {
            var id = LegacyId(ShopifyJson.AsString(ShopifyJson.Child(node, "id")))
                ?? ShopifyJson.AsString(ShopifyJson.Child(node, "legacyResourceId"))
                ?? ShopifyJson.AsString(ShopifyJson.Child(node, "handle"));
            var name = ShopifyJson.First(
                ShopifyJson.AsString(ShopifyJson.Child(node, "title")),
                ShopifyJson.AsString(ShopifyJson.Child(node, "handle")));
            if (id is null || name is null || seen.ContainsKey(id))
                continue;
            seen[id] = new EcommerceCollection(id, name);
        }

        return seen.Values.ToList();
    }

    private static ShopifyIdentity MapIdentity(JsonElement node, JsonElement? customer, string? orderGid)
    {
        var firstOrder = ShopifyJson.Nodes(ShopifyJson.Child(customer, "orders")).FirstOrDefault();
        var hasFirst = firstOrder.ValueKind == JsonValueKind.Object;
        return ShopifyRules.Identity(
            orderGid,
            hasFirst ? ShopifyJson.AsString(ShopifyJson.Child(firstOrder, "id")) : null,
            hasFirst ? ShopifyJson.ParseDate(ShopifyJson.Child(firstOrder, "createdAt")) : null,
            ShopifyJson.AsString(ShopifyJson.Child(customer, "numberOfOrders")),
            ShopifyRules.ExtractDocument(
                Fields(ShopifyJson.Child(node, "localizationExtensions")),
                Fields(ShopifyJson.Child(node, "localizedFields")),
                ShopifyJson.AsString(ShopifyJson.Child(ShopifyJson.Child(customer, "metafield"), "value")),
                Fields(ShopifyJson.Child(node, "customAttributes"))));
    }

    private static IEnumerable<ShopifyField> Fields(JsonElement? element)
    {
        foreach (var node in ShopifyJson.Nodes(element))
        {
            yield return new ShopifyField(
                ShopifyJson.AsString(ShopifyJson.Child(node, "key")),
                ShopifyJson.AsString(ShopifyJson.Child(node, "value")));
        }
    }

    private static string? Payment(JsonElement node)
    {
        var labels = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var transaction in ShopifyJson.Nodes(ShopifyJson.Child(node, "transactions")))
        {
            var kind = ShopifyJson.AsString(ShopifyJson.Child(transaction, "kind"));
            var status = ShopifyJson.AsString(ShopifyJson.Child(transaction, "status"));
            if (string.Equals(kind, "void", StringComparison.OrdinalIgnoreCase))
                continue;
            if (string.Equals(status, "failure", StringComparison.OrdinalIgnoreCase))
                continue;
            var details = ShopifyJson.Child(transaction, "paymentDetails");
            var label = ShopifyJson.First(
                ShopifyJson.AsString(ShopifyJson.Child(details, "wallet")),
                ShopifyJson.AsString(ShopifyJson.Child(details, "company")),
                ShopifyJson.AsString(ShopifyJson.Child(transaction, "gateway")));
            if (label is not null && seen.Add(label))
                labels.Add(label);
        }

        if (labels.Count > 0)
            return string.Join(" + ", labels);

        foreach (var gateway in ShopifyJson.Array(ShopifyJson.Child(node, "paymentGatewayNames")))
        {
            var label = ShopifyJson.AsString(gateway);
            if (label is not null && seen.Add(label))
                labels.Add(label);
        }

        return labels.Count == 0 ? null : string.Join(" + ", labels);
    }

    private static EcommerceUtm Utm(JsonElement node)
    {
        var summary = ShopifyJson.Child(node, "customerJourneySummary");
        var last = ShopifyJson.Child(ShopifyJson.Child(summary, "lastVisit"), "utmParameters");
        var first = ShopifyJson.Child(ShopifyJson.Child(summary, "firstVisit"), "utmParameters");
        string? Attribute(string name)
        {
            foreach (var attribute in ShopifyJson.Nodes(ShopifyJson.Child(node, "customAttributes")))
            {
                var key = ShopifyJson.AsString(ShopifyJson.Child(attribute, "key"));
                if (string.Equals(key, name, StringComparison.OrdinalIgnoreCase))
                    return ShopifyJson.AsString(ShopifyJson.Child(attribute, "value"));
            }

            return null;
        }

        return new EcommerceUtm(
            ShopifyJson.First(ShopifyJson.AsString(ShopifyJson.Child(last, "source")), ShopifyJson.AsString(ShopifyJson.Child(first, "source")), Attribute("utm_source")),
            ShopifyJson.First(ShopifyJson.AsString(ShopifyJson.Child(last, "medium")), ShopifyJson.AsString(ShopifyJson.Child(first, "medium")), Attribute("utm_medium")),
            ShopifyJson.First(ShopifyJson.AsString(ShopifyJson.Child(last, "campaign")), ShopifyJson.AsString(ShopifyJson.Child(first, "campaign")), Attribute("utm_campaign")),
            ShopifyJson.First(ShopifyJson.AsString(ShopifyJson.Child(last, "term")), ShopifyJson.AsString(ShopifyJson.Child(first, "term")), Attribute("utm_term")),
            ShopifyJson.First(ShopifyJson.AsString(ShopifyJson.Child(last, "content")), ShopifyJson.AsString(ShopifyJson.Child(first, "content")), Attribute("utm_content")));
    }

    private static (DateTime? At, int? Days) Delivery(JsonElement node, DateTime orderedAt)
    {
        DateTime? latest = null;
        foreach (var fulfillment in ShopifyJson.Nodes(ShopifyJson.Child(node, "fulfillments")))
        {
            var at = ShopifyJson.ParseDate(ShopifyJson.Child(fulfillment, "estimatedDeliveryAt"))
                ?? ShopifyJson.ParseDate(ShopifyJson.Child(fulfillment, "deliveredAt"));
            if (at is null)
                continue;
            if (latest is null || at > latest)
                latest = at;
        }

        if (latest is null)
            return (null, null);

        var diff = latest.Value - orderedAt;
        var days = diff <= TimeSpan.Zero ? 0 : (int)Math.Ceiling(diff.TotalMilliseconds / 86_400_000d);
        return (latest, days);
    }

    private static DateTime? FulfilledAt(JsonElement node)
    {
        DateTime? earliest = null;
        foreach (var fulfillment in ShopifyJson.Nodes(ShopifyJson.Child(node, "fulfillments")))
        {
            var at = ShopifyJson.ParseDate(ShopifyJson.Child(fulfillment, "deliveredAt"))
                ?? ShopifyJson.ParseDate(ShopifyJson.Child(fulfillment, "createdAt"));
            if (at is null)
                continue;
            if (earliest is null || at < earliest)
                earliest = at;
        }

        return earliest;
    }

    private static IReadOnlyList<string>? Tags(JsonElement node, JsonElement? customer)
    {
        var tags = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var tag in ShopifyJson.Array(ShopifyJson.Child(node, "tags")).Concat(ShopifyJson.Array(ShopifyJson.Child(customer, "tags"))))
        {
            var value = ShopifyJson.AsString(tag);
            if (value is not null && seen.Add(value))
                tags.Add(value);
        }

        return tags.Count == 0 ? null : tags;
    }

    private static IReadOnlyList<EcommerceCoupon>? Coupons(JsonElement node)
    {
        var coupons = new List<EcommerceCoupon>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var codeElement in ShopifyJson.Array(ShopifyJson.Child(node, "discountCodes")))
        {
            var code = ShopifyJson.AsString(codeElement)?.Trim();
            if (string.IsNullOrEmpty(code) || !seen.Add(code))
                continue;
            coupons.Add(new EcommerceCoupon(code, "code", null, null));
        }

        return coupons.Count == 0 ? null : coupons;
    }

    private static string? CustomerKey(JsonElement node, JsonElement? customer, string? customerId, string? email)
    {
        if (customerId is not null)
            return "shopifyCustomer:" + customerId;
        if (email is not null)
            return "email:" + email.ToLowerInvariant();
        var phone = ShopifyJson.First(
            ShopifyJson.AsString(ShopifyJson.Child(customer, "phone")),
            ShopifyJson.AsString(ShopifyJson.Child(node, "phone")));
        return phone is null ? null : "phone:" + phone;
    }

    private static string? JoinName(string? first, string? last)
    {
        var parts = new[] { first, last }.Where(static part => !string.IsNullOrWhiteSpace(part)).Select(static part => part!.Trim());
        var name = string.Join(' ', parts);
        return name.Length == 0 ? null : name;
    }

    private static int Quantity(JsonElement line)
    {
        var quantity = ShopifyJson.Child(line, "quantity");
        if (quantity is { } value && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var parsed))
            return parsed;
        return 0;
    }

    private static decimal? Money(JsonElement? set)
        => ShopifyJson.AsDecimal(ShopifyJson.Child(ShopifyJson.Child(set, "shopMoney"), "amount"));

    private static string? MoneyCurrency(JsonElement? set)
        => ShopifyJson.AsString(ShopifyJson.Child(ShopifyJson.Child(set, "shopMoney"), "currencyCode"));

    private static string? LegacyId(string? gid)
    {
        if (string.IsNullOrWhiteSpace(gid))
            return null;
        var slash = gid.LastIndexOf('/');
        var last = slash < 0 ? gid : gid[(slash + 1)..];
        return Digits.IsMatch(last) ? last : null;
    }
}
