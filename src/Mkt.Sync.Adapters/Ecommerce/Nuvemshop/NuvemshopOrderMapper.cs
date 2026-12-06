using System.Text.Json;
using Mkt.Sync.Core.Ecommerce;

namespace Mkt.Sync.Adapters.Ecommerce.Nuvemshop;

internal static class NuvemshopOrderMapper
{
    public static EcommerceOrder? Map(JsonElement order, string? preferredLanguage)
    {
        if (order.ValueKind != JsonValueKind.Object)
            return null;

        var externalOrderId = NuvemshopJson.FirstString(order, "id");
        if (externalOrderId is null)
            return null;

        var items = new List<EcommerceOrderItem>();
        var index = 0;
        foreach (var product in NuvemshopJson.Rows(NuvemshopJson.Child(order, "products") ?? default))
        {
            if (product.ValueKind != JsonValueKind.Object)
                continue;
            items.Add(BuildItem(product, index, preferredLanguage));
            index++;
        }

        var customer = NuvemshopJson.Object(order, "customer");
        var email = First(customer, "email", order, "contact_email");
        var name = NuvemshopJson.FirstString(order, "contact_name")
            ?? (customer is { } named ? NuvemshopJson.FirstString(named, "name") : null)
            ?? email;
        var document = NuvemshopJson.FirstString(order, "contact_identification")
            ?? (customer is { } identified ? NuvemshopJson.FirstString(identified, "identification") : null);
        var phone = (customer is { } withPhone ? NuvemshopJson.FirstString(withPhone, "phone") : null)
            ?? NuvemshopJson.FirstString(order, "contact_phone");
        var customerId = customer is { } withId ? NuvemshopJson.FirstString(withId, "id") : null;
        var (postal, city, state) = Address(order);
        var note = NuvemshopJson.FirstString(order, "note");
        var codes = NuvemshopRules.DistinctCodes(CouponCodes(order));
        var itemsTotal = NuvemshopJson.AsDecimal(NuvemshopJson.Child(order, "subtotal"));
        var total = NuvemshopJson.AsDecimal(NuvemshopJson.Child(order, "total"))
            ?? items.Sum(item => item.TotalValue ?? 0);

        return new EcommerceOrder
        {
            ExternalOrderId = externalOrderId,
            OrderNumber = NuvemshopJson.FirstString(order, "number", "id"),
            Sequence = NuvemshopJson.FirstString(order, "number"),
            MarketplaceOrderId = null,
            Status = NuvemshopJson.FirstString(order, "status"),
            StatusDescription = NuvemshopRules.JoinStatus(
                NuvemshopJson.FirstString(order, "payment_status"),
                NuvemshopJson.FirstString(order, "shipping_status")),
            Currency = NuvemshopJson.FirstString(order, "currency") ?? "BRL",
            OrderedAt = NuvemshopRules.ParseInstant(NuvemshopJson.Timestamp(order, "created_at")) ?? DateTime.UtcNow,
            ApprovedAt = NuvemshopRules.ParseInstant(NuvemshopJson.Timestamp(order, "paid_at")),
            InvoicedAt = NuvemshopRules.ParseInstant(NuvemshopJson.Timestamp(order, "completed_at")),
            CancelledAt = NuvemshopRules.ParseInstant(NuvemshopJson.Timestamp(order, "cancelled_at")),
            DeliveryEstimatedAt = null,
            DeliveryEstimateDays = EstimateDays(order),
            DeliveryPostalCode = postal,
            DeliveryCity = city,
            DeliveryState = state,
            DeliveryCountry = null,
            Hostname = null,
            SalesChannel = NuvemshopRules.SalesChannel(NuvemshopJson.Child(order, "app_id")),
            SalesChannelName = null,
            CustomerKey = NuvemshopRules.CustomerKey(customerId, email, document, phone),
            CustomerExternalId = customerId,
            CustomerEmail = email,
            CustomerName = name,
            CustomerDocument = document,
            CustomerPhone = phone,
            ItemsTotal = itemsTotal,
            DiscountsTotal = NuvemshopJson.AsDecimal(NuvemshopJson.Child(order, "discount")),
            ShippingTotal = NuvemshopRules.ShippingTotal(
                NuvemshopJson.AsDecimal(NuvemshopJson.Child(order, "shipping_cost_customer")),
                NuvemshopJson.AsDecimal(NuvemshopJson.Child(order, "shipping"))),
            TaxTotal = null,
            TotalValue = total,
            Utm = NuvemshopRules.UtmFromNote(note),
            PaymentMethod = Payment(order),
            MarketingTags = codes.Count == 0 ? null : codes,
            Coupons = codes.Count == 0
                ? null
                : codes.Select(code => new EcommerceCoupon(code, "code", null, null)).ToArray(),
            Items = items,
        };
    }

    private static EcommerceOrderItem BuildItem(JsonElement item, int index, string? preferredLanguage)
    {
        var quantity = NuvemshopJson.AsDecimal(NuvemshopJson.Child(item, "quantity")) ?? 0;
        var unitPrice = NuvemshopJson.AsDecimal(NuvemshopJson.Child(item, "price"));
        var name = NuvemshopRules.Localized(NuvemshopJson.Child(item, "name"), preferredLanguage) ?? "Item sem nome";
        return new EcommerceOrderItem(
            index,
            NuvemshopJson.FirstString(item, "id"),
            NuvemshopJson.FirstString(item, "product_id"),
            NuvemshopJson.FirstString(item, "variant_id"),
            NuvemshopJson.FirstString(item, "sku"),
            null,
            NuvemshopJson.FirstString(item, "barcode"),
            name,
            null,
            NuvemshopJson.AsInt(quantity),
            unitPrice,
            unitPrice,
            unitPrice,
            null,
            NuvemshopRules.LineTotal(quantity, unitPrice),
            null,
            Product(item, preferredLanguage));
    }

    private static EcommerceProduct? Product(JsonElement item, string? preferredLanguage)
    {
        var productId = NuvemshopJson.FirstString(item, "product_id");
        if (productId is null)
            return null;

        var image = NuvemshopJson.Object(item, "image");
        return new EcommerceProduct(
            productId,
            NuvemshopJson.FirstString(item, "variant_id"),
            NuvemshopJson.FirstString(item, "sku"),
            null,
            NuvemshopJson.FirstString(item, "barcode"),
            NuvemshopRules.Localized(NuvemshopJson.Child(item, "name"), preferredLanguage) ?? "Produto sem nome",
            null,
            image is { } picture ? NuvemshopJson.FirstString(picture, "src", "url") : null,
            Handle(item, preferredLanguage),
            [],
            []);
    }

    private static string? Handle(JsonElement item, string? preferredLanguage)
        => NuvemshopRules.Localized(NuvemshopJson.Child(item, "handle"), preferredLanguage)
            ?? NuvemshopRules.Localized(NuvemshopJson.Child(item, "product_handle"), preferredLanguage);

    private static (string? Postal, string? City, string? State) Address(JsonElement order)
    {
        var address = NuvemshopJson.Object(order, "shipping_address");
        if (address is { } block)
        {
            return (
                NuvemshopJson.FirstString(block, "zipcode"),
                NuvemshopJson.FirstString(block, "city", "locality"),
                NuvemshopJson.FirstString(block, "province"));
        }

        return (
            NuvemshopJson.FirstString(order, "shipping_zipcode"),
            NuvemshopJson.FirstString(order, "shipping_city", "shipping_locality"),
            NuvemshopJson.FirstString(order, "shipping_province"));
    }

    private static string? Payment(JsonElement order)
    {
        var details = NuvemshopJson.Object(order, "payment_details");
        return (details is { } block ? NuvemshopJson.FirstString(block, "method", "credit_card_company") : null)
            ?? NuvemshopJson.FirstString(order, "gateway_name", "gateway");
    }

    private static IEnumerable<string?> CouponCodes(JsonElement order)
    {
        foreach (var coupon in NuvemshopJson.Rows(NuvemshopJson.Child(order, "coupon") ?? default))
        {
            if (coupon.ValueKind != JsonValueKind.Object)
                continue;
            yield return NuvemshopJson.FirstString(coupon, "code");
        }
    }

    private static int? EstimateDays(JsonElement order)
    {
        var days = NuvemshopJson.AsDecimal(NuvemshopJson.Child(order, "shipping_max_days"));
        if (days is null)
            return null;
        return (int)Math.Truncate(days.Value);
    }

    private static string? First(JsonElement? primary, string primaryName, JsonElement fallback, string fallbackName)
    {
        if (primary is { } block)
        {
            var text = NuvemshopJson.FirstString(block, primaryName);
            if (text is not null)
                return text;
        }

        return NuvemshopJson.FirstString(fallback, fallbackName);
    }
}
