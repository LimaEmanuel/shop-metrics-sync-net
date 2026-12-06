using System.Text.Json;
using Mkt.Sync.Core.Ecommerce;

namespace Mkt.Sync.Adapters.Ecommerce.Uoou;

internal sealed record UoouMapOptions(string? TimeZone, string? StoreUrl, bool ExcludeExchangeCredit);

internal static class UoouOrderMapper
{
    private static readonly Dictionary<string, string> PaymentLabels = new(StringComparer.OrdinalIgnoreCase)
    {
        ["pix"] = "Pix",
        ["credit-card"] = "Cartão de crédito",
        ["credit_card"] = "Cartão de crédito",
        ["debit-card"] = "Cartão de débito",
        ["debit_card"] = "Cartão de débito",
        ["boleto"] = "Boleto",
        ["bank-slip"] = "Boleto",
        ["bank_slip"] = "Boleto",
        ["bank-transfer"] = "Transferência bancária",
        ["deposit"] = "Depósito",
        ["money"] = "Dinheiro",
        ["wallet"] = "Carteira digital",
        ["store-credit"] = "Crédito na loja",
    };

    public static EcommerceOrder? Map(JsonElement order, UoouMapOptions options)
    {
        if (order.ValueKind != JsonValueKind.Object)
            return null;

        var platformId = UoouJson.FirstString(order, "id");
        var externalOrderId = UoouJson.FirstString(order, "number", "id");
        if (externalOrderId is null)
            return null;

        var customer = UoouJson.Object(order, "customer");
        var channel = UoouJson.Object(order, "channel");
        var shippingAddress = UoouJson.Object(order, "shipping_address")
            ?? UoouJson.Object(order, "billing_address");
        var shipment = FirstShipment(order);
        var items = new List<EcommerceOrderItem>();
        var index = 0;
        foreach (var item in UoouJson.Objects(order, "items"))
        {
            items.Add(BuildItem(item, index));
            index++;
        }

        var orderedAt = UoouRules.ParseInstant(UoouJson.AsString(UoouJson.Child(order, "completed_at")), options.TimeZone)
            ?? UoouRules.ParseInstant(UoouJson.AsString(UoouJson.Child(order, "created_at")), options.TimeZone)
            ?? DateTime.UtcNow;
        var totalCents = UoouJson.AsDecimal(UoouJson.Child(order, "total"));
        var exchangeCreditCents = options.ExcludeExchangeCredit ? ExchangeCreditCents(order) : 0;
        if (exchangeCreditCents > 0)
        {
            var adjusted = UoouRules.SubtractExchangeCreditFromLines(
                items.Select(item => item.TotalValue).ToArray(),
                exchangeCreditCents);
            for (var i = 0; i < items.Count; i++)
                items[i] = items[i] with { TotalValue = adjusted[i] };
        }

        var totalValue = totalCents is not null
            ? UoouRules.CentsToAmount(Math.Max(0, totalCents.Value - exchangeCreditCents))
            : items.Sum(item => item.TotalValue ?? 0);
        var payment = RelevantPayment(order);

        return new EcommerceOrder
        {
            ExternalOrderId = externalOrderId,
            OrderNumber = UoouJson.FirstString(order, "number", "id"),
            Sequence = platformId,
            MarketplaceOrderId = null,
            Status = UoouJson.FirstString(order, "state"),
            StatusDescription = JoinStatus(
                UoouJson.FirstString(order, "payment_state"),
                UoouJson.FirstString(order, "shipping_state")),
            Currency = (payment is { } paid ? UoouJson.FirstString(paid, "currency") : null) ?? "BRL",
            OrderedAt = orderedAt,
            ApprovedAt = ApprovedAt(order, payment, options.TimeZone),
            InvoicedAt = null,
            CancelledAt = UoouRules.ParseInstant(UoouJson.AsString(UoouJson.Child(order, "cancelled_at")), options.TimeZone),
            DeliveryEstimatedAt = shipment is { } delivery
                ? UoouRules.ParseInstant(UoouJson.AsString(UoouJson.Child(delivery, "expected_delivery_at")), options.TimeZone)
                : null,
            DeliveryEstimateDays = shipment is { } timing
                ? EstimateDays(UoouJson.AsDecimal(UoouJson.Child(timing, "delivery_time"))
                    ?? UoouJson.AsDecimal(UoouJson.Child(timing, "original_delivery_time")))
                : null,
            DeliveryPostalCode = shippingAddress is { } address ? UoouJson.FirstString(address, "postcode") : null,
            DeliveryCity = shippingAddress is { } city ? UoouJson.FirstString(city, "city") : null,
            DeliveryState = shippingAddress is { } state
                ? UoouJson.FirstString(state, "province_iso", "province_name")
                : null,
            Hostname = UoouRules.StoreHostname(options.StoreUrl),
            SalesChannel = UoouRules.SalesChannel(
                UoouJson.FirstString(order, "marketplace_name"),
                channel is { } named ? UoouJson.FirstString(named, "name") : null,
                channel is { } coded ? UoouJson.FirstString(coded, "code") : null),
            CustomerKey = customer is { } person ? CustomerKey(person) : null,
            CustomerExternalId = customer is { } external ? UoouJson.FirstString(external, "id") : null,
            CustomerEmail = customer is { } email ? UoouJson.FirstString(email, "email") : null,
            CustomerName = customer is { } namedCustomer ? CustomerName(namedCustomer) : null,
            CustomerDocument = customer is { } document ? UoouJson.FirstString(document, "identity") : null,
            CustomerPhone = customer is { } phone ? UoouJson.FirstString(phone, "cellphone", "telephone") : null,
            CustomerOrdersCount = customer is { } count
                ? CountOrNull(UoouJson.AsDecimal(UoouJson.Child(count, "qtd_orders")))
                : null,
            ItemsTotal = UoouRules.CentsToAmount(UoouJson.AsDecimal(UoouJson.Child(order, "items_total"))),
            DiscountsTotal = UoouRules.DiscountsTotal(
                UoouJson.AsDecimal(UoouJson.Child(order, "adjustments_promotion_total")),
                UoouJson.AsDecimal(UoouJson.Child(order, "adjustments_payment_total"))),
            ShippingTotal = UoouRules.CentsToAmount(UoouJson.AsDecimal(UoouJson.Child(order, "adjustments_shipping_total"))),
            TaxTotal = UoouRules.CentsToAmount(UoouJson.AsDecimal(UoouJson.Child(order, "adjustments_tax_total"))),
            TotalValue = totalValue,
            Utm = new EcommerceUtm(null, null, null, null, null),
            PaymentMethod = payment is { } method ? PaymentLabel(method) : null,
            MarketingTags = MarketingTags(order),
            Coupons = Coupons(order),
            Items = items,
        };
    }

    private static EcommerceOrderItem BuildItem(JsonElement item, int index)
    {
        var variant = UoouJson.Object(item, "variant") ?? default;
        var hasVariant = UoouJson.Object(item, "variant") is not null;
        var quantity = UoouJson.AsInt(UoouJson.Child(item, "quantity"));
        var unitPrice = UoouRules.CentsToAmount(UoouJson.AsDecimal(UoouJson.Child(item, "unit_price")));
        var listPrice = UoouRules.CentsToAmount(UoouJson.AsDecimal(UoouJson.Child(item, "old_unit_price"))) ?? unitPrice;
        var adjustments = UoouRules.CentsToAmount(UoouJson.AsDecimal(UoouJson.Child(item, "adjustments_total"))) ?? 0;
        var total = UoouRules.CentsToAmount(UoouJson.AsDecimal(UoouJson.Child(item, "total")))
            ?? (unitPrice is not null ? unitPrice * quantity + adjustments : null);
        return new EcommerceOrderItem(
            index,
            UoouJson.FirstString(item, "id"),
            hasVariant ? UoouJson.FirstString(variant, "product_id") : null,
            hasVariant ? UoouJson.FirstString(variant, "id") : null,
            hasVariant ? UoouJson.FirstString(variant, "sku") : null,
            hasVariant ? UoouJson.FirstString(variant, "product_sku") : null,
            null,
            (hasVariant ? UoouJson.FirstString(variant, "name", "product_name") : null) ?? "Item sem nome",
            null,
            quantity,
            unitPrice,
            listPrice,
            unitPrice,
            adjustments < 0 ? -adjustments : null,
            total,
            null,
            hasVariant ? Product(variant) : null);
    }

    private static EcommerceProduct? Product(JsonElement variant)
    {
        var externalProductId = UoouJson.FirstString(variant, "product_id");
        if (externalProductId is null)
            return null;
        return new EcommerceProduct(
            externalProductId,
            UoouJson.FirstString(variant, "id"),
            UoouJson.FirstString(variant, "product_sku", "sku"),
            UoouJson.FirstString(variant, "product_sku"),
            null,
            UoouJson.FirstString(variant, "product_name", "name") ?? "Produto sem nome",
            null,
            UoouJson.FirstString(variant, "image"),
            null,
            [],
            []);
    }

    private static long ExchangeCreditCents(JsonElement order)
    {
        var types = UoouJson.Array(UoouJson.Child(order, "credits"))
            .Select(credit => UoouJson.FirstString(credit, "type"));
        var payments = UoouJson.Objects(order, "payments")
            .Select(payment => new UoouPaymentSlice(
                UoouJson.FirstString(payment, "method_type"),
                UoouJson.FirstString(payment, "state"),
                UoouJson.AsDecimal(UoouJson.Child(payment, "amount"))));
        return UoouRules.AppliedExchangeCreditCents(
            UoouJson.AsDecimal(UoouJson.Child(order, "total")),
            types,
            payments);
    }

    private static JsonElement? RelevantPayment(JsonElement order)
    {
        JsonElement? last = null;
        foreach (var payment in UoouJson.Objects(order, "payments"))
        {
            last = payment;
            if (string.Equals(UoouJson.FirstString(payment, "state"), "completed", StringComparison.OrdinalIgnoreCase))
                return payment;
        }

        return last;
    }

    private static string? PaymentLabel(JsonElement payment)
    {
        var card = UoouJson.Object(payment, "credit_card");
        var brand = card is { } details ? UoouJson.FirstString(details, "brand") : null;
        if (brand is not null)
            return brand;
        var method = UoouJson.FirstString(payment, "method_type");
        if (method is null)
            return UoouJson.FirstString(payment, "acquirer_name");
        return PaymentLabels.TryGetValue(method, out var label) ? label : method;
    }

    private static DateTime? ApprovedAt(JsonElement order, JsonElement? payment, string? iana)
    {
        var confirmed = UoouRules.ParseInstant(UoouJson.AsString(UoouJson.Child(order, "payment_confirmed_at")), iana);
        if (confirmed is not null)
            return confirmed;
        if (payment is { } paid
            && string.Equals(UoouJson.FirstString(paid, "state"), "completed", StringComparison.OrdinalIgnoreCase))
            return UoouRules.ParseInstant(UoouJson.AsString(UoouJson.Child(paid, "completed_at")), iana);
        return null;
    }

    private static JsonElement? FirstShipment(JsonElement order)
    {
        foreach (var shipment in UoouJson.Objects(order, "shipments"))
            return shipment;
        return null;
    }

    private static IReadOnlyList<EcommerceCoupon>? Coupons(JsonElement order)
    {
        var coupons = new List<EcommerceCoupon>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in UoouJson.Array(UoouJson.Child(order, "promotion_coupons")))
        {
            var code = entry.ValueKind == JsonValueKind.String
                ? UoouJson.AsString(entry)
                : entry.ValueKind == JsonValueKind.Object
                    ? UoouJson.FirstString(entry, "code", "id")
                    : null;
            if (code is null || !seen.Add(code))
                continue;
            coupons.Add(new EcommerceCoupon(code, "code", null, null));
        }

        return coupons.Count == 0 ? null : coupons;
    }

    private static IReadOnlyList<string>? MarketingTags(JsonElement order)
    {
        var tags = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var adjustment in UoouJson.Objects(order, "adjustments"))
        {
            var type = UoouJson.FirstString(adjustment, "type")?.ToLowerInvariant();
            if (type is not ("promotion" or "order_promotion"))
                continue;
            var origin = UoouJson.Object(adjustment, "custom_origin");
            var label = (origin is { } named ? UoouJson.FirstString(named, "name") : null)
                ?? UoouJson.FirstString(adjustment, "description");
            if (label is not null && seen.Add(label))
                tags.Add(label);
        }

        var marketplace = UoouJson.FirstString(order, "marketplace_name");
        if (marketplace is not null && seen.Add(marketplace))
            tags.Add(marketplace);
        return tags.Count == 0 ? null : tags;
    }

    private static string? CustomerKey(JsonElement customer)
    {
        var id = UoouJson.FirstString(customer, "id");
        if (id is not null)
            return "uoouCustomer:" + id;
        var email = UoouJson.FirstString(customer, "email");
        if (email is not null)
            return "email:" + email.ToLowerInvariant();
        var document = UoouJson.FirstString(customer, "identity");
        if (document is not null)
            return "doc:" + document;
        var phone = UoouJson.FirstString(customer, "cellphone", "telephone");
        return phone is null ? null : "phone:" + phone;
    }

    private static string? CustomerName(JsonElement customer)
    {
        var parts = new[]
        {
            UoouJson.FirstString(customer, "first_name"),
            UoouJson.FirstString(customer, "last_name"),
        }.Where(part => part is not null).Cast<string>().ToArray();
        if (parts.Length > 0)
            return string.Join(' ', parts);
        return UoouJson.FirstString(customer, "fantasy_name", "email");
    }

    private static string? JoinStatus(string? payment, string? shipping)
    {
        var parts = new[] { payment, shipping }.Where(part => part is not null).Cast<string>().ToArray();
        return parts.Length == 0 ? null : string.Join(" / ", parts);
    }

    private static int? EstimateDays(decimal? value)
        => value is null ? null : (int)Math.Round(value.Value, MidpointRounding.AwayFromZero);

    private static int? CountOrNull(decimal? value)
        => value is null ? null : (int)Math.Round(value.Value, MidpointRounding.AwayFromZero);
}
