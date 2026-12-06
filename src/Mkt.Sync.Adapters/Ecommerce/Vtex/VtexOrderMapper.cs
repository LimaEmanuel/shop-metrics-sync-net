using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Mkt.Sync.Core.Ecommerce;

namespace Mkt.Sync.Adapters.Ecommerce.Vtex;

internal static class VtexOrderMapper
{
    private static readonly Regex Digits = new(@"^\d+$", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public static EcommerceOrder? Map(
        JsonElement detail,
        IReadOnlyDictionary<string, JsonElement> skuDetails,
        IReadOnlyDictionary<string, string> productLinkIdById,
        IReadOnlyDictionary<string, string> salesChannelNames)
    {
        var externalOrderId = VtexJson.Pick(detail, "orderId", "sequence");
        if (externalOrderId is null)
            return null;

        var warehouses = WarehouseByItemIndex(detail);
        var itemsElement = VtexJson.Child(detail, "items");
        var items = new List<EcommerceOrderItem>();
        var index = 0;
        foreach (var raw in VtexJson.Array(itemsElement))
        {
            if (!VtexJson.IsObject(raw))
            {
                index++;
                continue;
            }
            var skuId = VtexJson.Pick(raw, "id", "itemId", "skuId");
            JsonElement? sku = skuId is not null && skuDetails.TryGetValue(skuId, out var found) ? found : null;
            items.Add(BuildItem(raw, index, sku, productLinkIdById, warehouses.TryGetValue(index, out var warehouse) ? warehouse : null));
            index++;
        }

        var profile = ObjectOrEmpty(detail, "clientProfileData");
        var marketing = ObjectOrEmpty(detail, "marketingData");
        var orderedAt = VtexJson.ParseDate(VtexJson.Child(detail, "creationDate")) ?? DateTime.UtcNow;
        var deliveryEstimatedAt = DeliveryEstimate(detail);
        var address = DeliveryAddress(detail);
        var couponCode = VtexJson.Pick(marketing, "coupon", "couponCode");
        var breakdown = VtexDiscount.Split(detail, couponCode);
        var salesChannel = VtexJson.Pick(detail, "salesChannel");

        return new EcommerceOrder
        {
            ExternalOrderId = externalOrderId,
            OrderNumber = VtexJson.Pick(detail, "orderGroup", "sequence"),
            Sequence = VtexJson.Pick(detail, "sequence"),
            MarketplaceOrderId = VtexJson.Pick(detail, "marketplaceOrderId", "marketplaceOrderGroup"),
            Status = VtexJson.Pick(detail, "status"),
            StatusDescription = VtexJson.Pick(detail, "statusDescription", "status"),
            Currency = Currency(detail),
            OrderedAt = orderedAt,
            ApprovedAt = VtexJson.ParseDate(VtexJson.Child(detail, "authorizedDate")),
            InvoicedAt = VtexJson.ParseDate(VtexJson.Child(detail, "invoicedDate")),
            CancelledAt = VtexJson.ParseDate(VtexJson.Child(detail, "cancelledDate"))
                ?? VtexJson.ParseDate(VtexJson.Child(detail, "cancellationDate"))
                ?? VtexJson.ParseDate(VtexJson.Child(detail, "cancel")),
            DeliveryEstimatedAt = deliveryEstimatedAt,
            DeliveryEstimateDays = DeliveryDays(orderedAt, deliveryEstimatedAt),
            DeliveryPostalCode = address.PostalCode,
            DeliveryCity = address.City,
            DeliveryState = address.State,
            Hostname = VtexJson.Pick(detail, "hostname"),
            SalesChannel = salesChannel,
            SalesChannelName = SalesChannelName(salesChannel, salesChannelNames),
            CustomerKey = CustomerKey(detail),
            CustomerExternalId = VtexJson.Pick(profile, "userProfileId", "id"),
            CustomerEmail = VtexJson.Pick(profile, "email"),
            CustomerName = CustomerName(profile),
            CustomerDocument = VtexJson.Pick(profile, "document", "documentNumber"),
            CustomerPhone = VtexJson.Pick(profile, "phone", "homePhone"),
            ItemsTotal = Totalizer(detail, "Items") ?? items.Sum(static item => item.TotalValue ?? 0),
            DiscountsTotal = Totalizer(detail, "Discounts", absolute: true) ?? items.Sum(static item => item.DiscountValue ?? 0),
            CatalogMarkdownTotal = breakdown.CatalogMarkdown,
            OtherPromoDiscountsTotal = breakdown.OtherPromos,
            ShippingTotal = Totalizer(detail, "Shipping"),
            TaxTotal = Totalizer(detail, "Tax"),
            TotalValue = VtexJson.CentsToAmount(VtexJson.Child(detail, "value")) ?? items.Sum(static item => item.TotalValue ?? 0),
            Utm = new EcommerceUtm(
                VtexJson.Pick(marketing, "utmSource"),
                VtexJson.Pick(marketing, "utmMedium"),
                VtexJson.Pick(marketing, "utmCampaign"),
                VtexJson.Pick(marketing, "utmTerm"),
                VtexJson.Pick(marketing, "utmContent")),
            PaymentMethod = PaymentMethod(detail),
            MarketingTags = MarketingTags(marketing),
            Coupons = breakdown.Coupons,
            Items = items,
        };
    }

    public static string? ProductLinkId(JsonElement product)
    {
        return VtexJson.Pick(product, "LinkId", "linkId", "TextLinkId", "textLinkId", "LinkText", "linkText");
    }

    public static IReadOnlyList<(string Id, string Name)> CommercialPolicies(JsonElement payload)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var rows = new List<(string Id, string Name)>();
        if (payload.ValueKind != JsonValueKind.Array)
            return rows;
        foreach (var row in payload.EnumerateArray())
        {
            if (!VtexJson.IsObject(row))
                continue;
            var id = VtexJson.Pick(row, "Id", "id");
            var name = VtexJson.Pick(row, "Name", "name");
            if (id is null || name is null || !seen.Add(id))
                continue;
            if (name.Length > 191)
                name = name[..191];
            rows.Add((id, name));
        }
        return rows;
    }

    private static EcommerceOrderItem BuildItem(
        JsonElement item,
        int index,
        JsonElement? sku,
        IReadOnlyDictionary<string, string> productLinkIdById,
        string? warehouseId)
    {
        var quantityDecimal = VtexJson.AsDecimal(VtexJson.Child(item, "quantity")) ?? 0;
        var quantity = (int)decimal.Truncate(quantityDecimal);
        var listPrice = VtexJson.CentsToAmount(VtexJson.Child(item, "listPrice"));
        var sellingPrice = VtexJson.CentsToAmount(VtexJson.Child(item, "sellingPrice") ?? VtexJson.Child(item, "price"));
        var unitPrice = sellingPrice ?? listPrice;
        decimal? totalValue = quantity > 0 && unitPrice is not null ? unitPrice * quantity : sellingPrice;
        decimal? discount = listPrice is not null && sellingPrice is not null && quantity > 0
            ? Math.Max((listPrice.Value - sellingPrice.Value) * quantity, 0)
            : null;
        var product = BuildProduct(item, sku, productLinkIdById);

        return new EcommerceOrderItem(
            index,
            VtexJson.Pick(item, "uniqueId", "id", "itemId"),
            VtexJson.Pick(item, "productId") ?? (sku is null ? null : VtexJson.Pick(sku.Value, "ProductId", "productId")),
            VtexJson.Pick(item, "id", "itemId", "skuId"),
            VtexJson.Pick(item, "sellerSku", "id", "itemId"),
            VtexJson.Pick(item, "refId") ?? (sku is null ? null : VtexJson.Pick(sku.Value, "RefId", "ProductRefId")),
            VtexJson.Pick(item, "ean"),
            VtexJson.Pick(item, "name") ?? (sku is null ? null : VtexJson.Pick(sku.Value, "ProductName")) ?? "Item sem nome",
            VtexJson.Pick(item, "brandName", "brand") ?? (sku is null ? null : VtexJson.Pick(sku.Value, "BrandName")),
            quantity,
            unitPrice,
            listPrice,
            sellingPrice,
            discount,
            totalValue,
            warehouseId,
            product);
    }

    private static EcommerceProduct? BuildProduct(
        JsonElement item,
        JsonElement? sku,
        IReadOnlyDictionary<string, string> productLinkIdById)
    {
        var skuId = VtexJson.Pick(item, "id", "itemId", "skuId");
        var productId = (sku is null ? null : VtexJson.Pick(sku.Value, "ProductId", "productId"))
            ?? VtexJson.Pick(item, "productId")
            ?? (skuId is null ? null : "sku:" + skuId);
        if (productId is null)
            return null;

        string? linkFromCatalog = null;
        if (Digits.IsMatch(productId) && productLinkIdById.TryGetValue(productId, out var link))
            linkFromCatalog = link;
        var linkRaw = string.IsNullOrWhiteSpace(linkFromCatalog)
            ? VtexJson.Pick(item, "detailUrl", "DetailUrl", "productUrl", "ProductUrl")
            : linkFromCatalog.Trim();
        var slug = linkRaw is null ? null : VtexRules.StorefrontSlug(linkRaw);
        var skuElement = sku ?? default;
        var hasSku = sku is not null;

        return new EcommerceProduct(
            productId,
            skuId,
            VtexJson.Pick(item, "sellerSku", "id", "itemId") ?? (hasSku ? VtexJson.Pick(skuElement, "Id") : null),
            RefId(item, sku),
            Ean(item, sku),
            (hasSku ? VtexJson.Pick(skuElement, "ProductName") : null)
                ?? VtexJson.Pick(item, "name")
                ?? (hasSku ? VtexJson.Pick(skuElement, "NameComplete", "SkuName") : null)
                ?? "Produto sem nome",
            VtexJson.Pick(item, "brandName", "brand") ?? (hasSku ? VtexJson.Pick(skuElement, "BrandName", "Brand") : null),
            hasSku ? ImageUrl(skuElement) : null,
            slug,
            hasSku ? Categories(skuElement) : [],
            hasSku ? Collections(skuElement) : []);
    }

    private static string? RefId(JsonElement item, JsonElement? sku)
    {
        var fromItem = VtexJson.Pick(item, "refId");
        if (fromItem is not null || sku is null)
            return fromItem;
        var direct = VtexJson.Pick(sku.Value, "RefId", "ProductRefId");
        if (direct is not null)
            return direct;
        var alternate = VtexJson.Child(sku.Value, "AlternateIds");
        return alternate is null ? null : VtexJson.Pick(alternate.Value, "RefId");
    }

    private static string? Ean(JsonElement item, JsonElement? sku)
    {
        var fromItem = VtexJson.Pick(item, "ean");
        if (fromItem is not null || sku is null)
            return fromItem;
        var alternate = VtexJson.Child(sku.Value, "AlternateIds");
        return alternate is null ? null : VtexJson.Pick(alternate.Value, "Ean");
    }

    private static string? ImageUrl(JsonElement sku)
    {
        var direct = VtexJson.Pick(sku, "ImageUrl", "imageUrl");
        if (direct is not null)
            return direct;
        foreach (var image in VtexJson.Array(VtexJson.Child(sku, "Images")))
        {
            if (!VtexJson.IsObject(image))
                continue;
            var url = VtexJson.Pick(image, "ImageUrl", "imageUrl");
            if (url is not null)
                return url;
        }
        return null;
    }

    private static IReadOnlyList<EcommerceCategory> Categories(JsonElement sku)
    {
        var seen = new Dictionary<string, EcommerceCategory>(StringComparer.Ordinal);
        var directId = VtexJson.Pick(sku, "CategoryId", "categoryId");
        var directName = VtexJson.Pick(sku, "CategoryName", "categoryName");
        var path = VtexJson.AsString(VtexJson.Child(sku, "ProductCategoryIds") ?? VtexJson.Child(sku, "productCategoryIds"));
        if (directId is not null && directName is not null)
            seen[directId] = new EcommerceCategory(directId, directName, path ?? directName);

        foreach (var sourceName in new[] { "Categories", "categories", "ProductCategories", "productCategories" })
        {
            var source = VtexJson.Child(sku, sourceName);
            if (source is null || source.Value.ValueKind != JsonValueKind.Object)
                continue;
            foreach (var property in source.Value.EnumerateObject())
            {
                var id = property.Name.Trim();
                var name = VtexJson.AsString(property.Value);
                if (id.Length == 0 || name is null)
                    continue;
                seen[id] = new EcommerceCategory(id, name, path ?? name);
            }
        }

        return seen.Values.ToList();
    }

    private static IReadOnlyList<EcommerceCollection> Collections(JsonElement sku)
    {
        JsonElement? source = VtexJson.Child(sku, "Collections")
            ?? VtexJson.Child(sku, "collections")
            ?? VtexJson.Child(sku, "ProductCollections");
        var seen = new Dictionary<string, EcommerceCollection>(StringComparer.Ordinal);
        foreach (var item in VtexJson.Array(source))
        {
            if (!VtexJson.IsObject(item))
                continue;
            var id = VtexJson.Pick(item, "Id", "id", "CollectionId", "collectionId");
            var name = VtexJson.Pick(item, "Name", "name");
            if (id is null || name is null)
                continue;
            seen[id] = new EcommerceCollection(id, name);
        }
        return seen.Values.ToList();
    }

    private static DateTime? DeliveryEstimate(JsonElement detail)
    {
        var shipping = ObjectOrEmpty(detail, "shippingData");
        var candidates = new List<DateTime>();
        foreach (var entry in VtexJson.Array(VtexJson.Child(shipping, "logisticsInfo")))
        {
            if (!VtexJson.IsObject(entry))
                continue;
            var direct = VtexJson.ParseDate(VtexJson.Child(entry, "shippingEstimateDate"));
            if (direct is not null)
                candidates.Add(direct.Value);
            var selected = VtexJson.Pick(entry, "selectedSla");
            foreach (var sla in VtexJson.Array(VtexJson.Child(entry, "slas")))
            {
                if (!VtexJson.IsObject(sla))
                    continue;
                if (selected is not null && VtexJson.Pick(sla, "id", "name") != selected)
                    continue;
                var slaDate = VtexJson.ParseDate(VtexJson.Child(sla, "shippingEstimateDate"));
                if (slaDate is not null)
                    candidates.Add(slaDate.Value);
            }
        }
        if (candidates.Count == 0)
            return null;
        candidates.Sort(static (a, b) => b.CompareTo(a));
        return candidates[0];
    }

    private static int? DeliveryDays(DateTime orderedAt, DateTime? estimated)
    {
        if (estimated is null)
            return null;
        var diff = (estimated.Value - orderedAt).TotalMilliseconds;
        if (diff <= 0)
            return 0;
        return (int)Math.Ceiling(diff / 86_400_000d);
    }

    private static (string? PostalCode, string? City, string? State) DeliveryAddress(JsonElement detail)
    {
        var shipping = ObjectOrEmpty(detail, "shippingData");
        var address = VtexJson.Child(shipping, "address");
        if (address is null || address.Value.ValueKind != JsonValueKind.Object)
        {
            var selected = VtexJson.Child(shipping, "selectedAddresses");
            address = null;
            foreach (var item in VtexJson.Array(selected))
            {
                if (VtexJson.IsObject(item))
                {
                    address = item;
                    break;
                }
            }
        }
        if (address is null)
            return (null, null, null);
        return (
            VtexJson.Pick(address.Value, "postalCode"),
            VtexJson.Pick(address.Value, "city"),
            VtexJson.Pick(address.Value, "state"));
    }

    private static string? PaymentMethod(JsonElement detail)
    {
        var root = VtexJson.Child(detail, "paymentData");
        if (root is null || root.Value.ValueKind != JsonValueKind.Object)
            return null;
        var names = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var transaction in VtexJson.Array(VtexJson.Child(root.Value, "transactions")))
        {
            if (!VtexJson.IsObject(transaction))
                continue;
            foreach (var payment in VtexJson.Array(VtexJson.Child(transaction, "payments")))
            {
                if (!VtexJson.IsObject(payment))
                    continue;
                var name = VtexJson.Pick(payment, "paymentSystemName", "PaymentSystemName", "paymentName", "name");
                if (name is not null && seen.Add(name))
                    names.Add(name);
            }
        }
        return names.Count == 0 ? null : string.Join(" + ", names);
    }

    private static IReadOnlyList<string>? MarketingTags(JsonElement marketing)
    {
        var tags = new List<string>();
        foreach (var tag in VtexJson.Array(VtexJson.Child(marketing, "marketingTags")))
        {
            var text = VtexJson.AsString(tag);
            if (text is not null)
                tags.Add(text);
        }
        return tags.Count == 0 ? null : tags;
    }

    private static string? CustomerKey(JsonElement detail)
    {
        var profile = ObjectOrEmpty(detail, "clientProfileData");
        var profileId = VtexJson.Pick(profile, "userProfileId", "customerClass", "id");
        if (profileId is not null)
            return "profile:" + profileId;
        var email = VtexJson.Pick(profile, "email");
        if (email is not null)
            return "email:" + email.ToLowerInvariant();
        var document = VtexJson.Pick(profile, "document", "documentNumber");
        return document is null ? null : "doc:" + document;
    }

    private static string? CustomerName(JsonElement profile)
    {
        var first = VtexJson.Pick(profile, "firstName");
        var last = VtexJson.Pick(profile, "lastName");
        if (first is not null || last is not null)
            return string.Join(" ", new[] { first, last }.Where(static part => part is not null));
        return VtexJson.Pick(profile, "email");
    }

    private static string Currency(JsonElement detail)
    {
        var preferences = VtexJson.Child(detail, "storePreferencesData");
        var fromStore = preferences is null ? null : VtexJson.Pick(preferences.Value, "currencyCode");
        return VtexJson.Pick(detail, "currencyCode") ?? fromStore ?? "BRL";
    }

    private static decimal? Totalizer(JsonElement detail, string id, bool absolute = false)
    {
        foreach (var totalizer in VtexJson.Array(VtexJson.Child(detail, "totalizers")))
        {
            if (!VtexJson.IsObject(totalizer))
                continue;
            if (VtexJson.AsString(VtexJson.Child(totalizer, "id")) != id)
                continue;
            var amount = VtexJson.CentsToAmount(VtexJson.Child(totalizer, "value"));
            if (amount is null)
                return null;
            return absolute ? Math.Abs(amount.Value) : amount;
        }
        return null;
    }

    private static Dictionary<int, string> WarehouseByItemIndex(JsonElement detail)
    {
        var result = new Dictionary<int, string>();
        var shipping = ObjectOrEmpty(detail, "shippingData");
        foreach (var entry in VtexJson.Array(VtexJson.Child(shipping, "logisticsInfo")))
        {
            if (!VtexJson.IsObject(entry))
                continue;
            var itemIndex = VtexJson.AsDecimal(VtexJson.Child(entry, "itemIndex"));
            if (itemIndex is null)
                continue;
            var index = (int)decimal.Truncate(itemIndex.Value);
            var selected = VtexJson.Pick(entry, "selectedSla");
            var deliveryIds = VtexJson.Child(entry, "deliveryIds");
            if (selected is not null)
            {
                foreach (var sla in VtexJson.Array(VtexJson.Child(entry, "slas")))
                {
                    if (!VtexJson.IsObject(sla))
                        continue;
                    if (VtexJson.Pick(sla, "id", "name") != selected)
                        continue;
                    var slaDeliveries = VtexJson.Child(sla, "deliveryIds");
                    if (slaDeliveries is not null && slaDeliveries.Value.ValueKind == JsonValueKind.Array)
                        deliveryIds = slaDeliveries;
                    break;
                }
            }

            foreach (var delivery in VtexJson.Array(deliveryIds))
            {
                if (!VtexJson.IsObject(delivery))
                    continue;
                var warehouse = VtexJson.Pick(delivery, "warehouseId");
                if (warehouse is null)
                    continue;
                result[index] = warehouse;
                break;
            }
        }
        return result;
    }

    private static string? SalesChannelName(string? salesChannelId, IReadOnlyDictionary<string, string> names)
    {
        if (salesChannelId is null)
            return null;
        if (names.TryGetValue(salesChannelId, out var name))
            return name;
        return names.TryGetValue(salesChannelId.ToLowerInvariant(), out name) ? name : null;
    }

    private static JsonElement ObjectOrEmpty(JsonElement parent, string name)
    {
        var child = VtexJson.Child(parent, name);
        if (child is not null && child.Value.ValueKind == JsonValueKind.Object)
            return child.Value;
        return default;
    }
}
