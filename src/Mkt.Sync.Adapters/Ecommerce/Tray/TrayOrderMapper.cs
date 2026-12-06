using System.Text.Json;
using Mkt.Sync.Core.Ecommerce;

namespace Mkt.Sync.Adapters.Ecommerce.Tray;

internal static class TrayOrderMapper
{
    public static EcommerceOrder? Map(JsonElement order, string? timeZone, string? hostname)
    {
        if (order.ValueKind != JsonValueKind.Object)
            return null;

        var externalOrderId = TrayJson.FirstString(order, "id");
        var orderedAt = TrayRules.ParseOrderedAt(
            TrayJson.FirstString(order, "date"),
            TrayJson.FirstString(order, "hour"),
            timeZone);
        if (externalOrderId is null || orderedAt is null)
            return null;

        var orderStatus = TrayJson.Object(order, "OrderStatus") ?? default;
        var customer = TrayJson.Object(order, "Customer") ?? default;
        var delivery = DeliveryAddress(customer);
        var payments = TrayJson.Unwrap(order, "Payment", "Payment").ToList();
        var invoices = TrayJson.Unwrap(order, "OrderInvoice", "OrderInvoice").ToList();
        var marketplace = TrayJson.Unwrap(order, "MarketplaceOrder", "MarketplaceOrder").ToList();
        var mlOrders = TrayJson.Unwrap(order, "MlOrder", "MlOrder").ToList();
        var warehouseId = OrderWarehouse(order);
        var items = TrayJson.Unwrap(order, "ProductsSold", "ProductsSold")
            .Select((item, index) => BuildItem(item, index, warehouseId))
            .Where(item => item.Name.Length > 0)
            .ToList();

        var status = TrayJson.FirstString(order, "status") ?? TrayJson.FirstString(orderStatus, "status");
        var statusType = TrayJson.FirstString(orderStatus, "type");
        var displayName = TrayJson.FirstString(orderStatus, "display_name") ?? TrayJson.FirstString(orderStatus, "description");
        var cancelled = TrayRules.IsCancelled(statusType, TrayJson.FirstString(order, "status"), TrayJson.FirstString(orderStatus, "status"), displayName);
        var customerId = TrayJson.FirstString(customer, "id") ?? TrayJson.FirstString(order, "customer_id");
        var email = TrayJson.FirstString(customer, "email");
        var document = TrayJson.FirstString(customer, "cpf", "cnpj");
        var phone = TrayJson.FirstString(customer, "cellphone", "phone");
        var tags = TrayRules.Distinct(Tags(order, marketplace, mlOrders));
        var coupon = Coupon(order);
        var itemsTotal = TrayJson.AsDecimal(TrayJson.Child(order, "partial_total"));
        var total = TrayJson.AsDecimal(TrayJson.Child(order, "total"))
            ?? (items.Count == 0 ? null : items.Sum(item => item.TotalValue ?? 0));

        return new EcommerceOrder
        {
            ExternalOrderId = externalOrderId,
            OrderNumber = externalOrderId,
            Sequence = TrayJson.FirstString(order, "access_code"),
            MarketplaceOrderId = MarketplaceOrderId(order, marketplace, mlOrders),
            Status = status,
            StatusDescription = TrayRules.JoinStatus(statusType, displayName),
            Currency = "BRL",
            OrderedAt = orderedAt.Value,
            ApprovedAt = ApprovedAt(order, payments, timeZone),
            InvoicedAt = InvoicedAt(order, invoices, timeZone),
            CancelledAt = cancelled
                ? TrayRules.ParseInstant(TrayJson.FirstString(order, "modified"), timeZone) ?? orderedAt
                : null,
            DeliveryEstimatedAt = TrayRules.ParseInstant(TrayJson.FirstString(order, "estimated_delivery_date"), timeZone)
                ?? TrayRules.ParseInstant(TrayJson.FirstString(order, "delivery_date"), timeZone),
            DeliveryEstimateDays = TrayRules.Whole(TrayJson.AsDecimal(TrayJson.Child(order, "delivery_time"))),
            DeliveryPostalCode = TrayJson.FirstString(delivery, "zip_code"),
            DeliveryCity = TrayJson.FirstString(delivery, "city"),
            DeliveryState = TrayJson.FirstString(delivery, "state"),
            Hostname = hostname,
            SalesChannel = TrayJson.FirstString(order, "point_sale"),
            CustomerKey = TrayRules.CustomerKey(customerId, email, document, phone),
            CustomerExternalId = customerId,
            CustomerEmail = email,
            CustomerName = TrayRules.CustomerName(
                TrayJson.FirstString(customer, "type"),
                TrayJson.FirstString(customer, "company_name"),
                TrayJson.FirstString(customer, "name")),
            CustomerDocument = document,
            CustomerPhone = phone,
            ItemsTotal = itemsTotal,
            DiscountsTotal = TrayRules.SumPresent(
                TrayJson.AsDecimal(TrayJson.Child(order, "discount")),
                TrayJson.AsDecimal(TrayJson.Child(order, "cart_additional_values_discount")),
                TrayJson.AsDecimal(TrayJson.Child(order, "progressive_discount")),
                TrayJson.AsDecimal(TrayJson.Child(order, "shipping_progressive_discount"))),
            ShippingTotal = TrayJson.AsDecimal(TrayJson.Child(order, "shipment_value")),
            TaxTotal = TrayRules.SumPresent(
                TrayJson.AsDecimal(TrayJson.Child(order, "taxes")),
                TrayJson.AsDecimal(TrayJson.Child(order, "interest")),
                TrayJson.AsDecimal(TrayJson.Child(order, "cart_additional_values_increase"))),
            TotalValue = total,
            Utm = TrayRules.EmptyUtm(),
            PaymentMethod = TrayRules.PaymentLabel(
                TrayJson.FirstString(order, "payment_method", "payment_form")
                    ?? (payments.Count > 0 ? TrayJson.FirstString(payments[0], "method") : null),
                TrayJson.FirstString(order, "payment_method_type"),
                TrayJson.AsDecimal(TrayJson.Child(order, "installment"))),
            MarketingTags = tags,
            Coupons = coupon is null ? null : new[] { coupon },
            Items = items,
        };
    }

    private static EcommerceOrderItem BuildItem(JsonElement item, int index, string? orderWarehouseId)
    {
        var quantity = TrayJson.AsDecimal(TrayJson.Child(item, "quantity")) ?? 0;
        var unitPrice = TrayJson.AsDecimal(TrayJson.Child(item, "price"));
        var listPrice = TrayJson.AsDecimal(TrayJson.Child(item, "original_price"));
        var amounts = TrayRules.LineAmounts(ExplicitDiscount(item), listPrice, unitPrice, quantity);
        var productId = TrayJson.FirstString(item, "product_id");
        var skuId = TrayRules.NonZeroId(TrayJson.FirstString(item, "variant_id"));
        var sku = ItemSku(item);
        var name = TrayJson.FirstString(item, "original_name", "name") ?? "Item sem nome";
        var reference = TrayJson.FirstString(item, "reference");
        var ean = TrayJson.FirstString(item, "ean");
        var brand = TrayJson.FirstString(item, "brand");
        return new EcommerceOrderItem(
            index,
            TrayJson.FirstString(item, "id"),
            productId,
            skuId,
            sku,
            reference,
            ean,
            name,
            brand,
            TrayRules.Whole(quantity) ?? 0,
            unitPrice,
            listPrice,
            unitPrice,
            amounts.Discount,
            amounts.Total,
            ItemWarehouse(item, orderWarehouseId),
            productId is null
                ? null
                : new EcommerceProduct(
                    productId,
                    skuId,
                    sku,
                    reference,
                    ean,
                    TrayJson.FirstString(item, "original_name", "name") ?? "Produto sem nome",
                    brand,
                    ImageUrl(item),
                    StorefrontSlug(item),
                    Categories(item),
                    Array.Empty<EcommerceCollection>()));
    }

    private static decimal? ExplicitDiscount(JsonElement item)
    {
        decimal? sum = null;
        foreach (var entry in TrayJson.Array(item, "Discount"))
        {
            var source = TrayJson.Object(entry, "Discount") ?? entry;
            var amount = TrayJson.AsDecimal(TrayJson.Child(source, "value"))
                ?? TrayJson.AsDecimal(TrayJson.Child(source, "discount"))
                ?? TrayJson.AsDecimal(TrayJson.Child(source, "amount"));
            if (amount is null)
                continue;
            sum = (sum ?? 0) + amount.Value;
        }

        return sum;
    }

    private static string? ItemSku(JsonElement item)
    {
        foreach (var entry in TrayJson.Array(item, "Sku"))
        {
            var source = TrayJson.Object(entry, "Sku") ?? entry;
            var sku = TrayJson.FirstString(source, "sku", "code", "reference");
            if (sku is not null)
                return sku;
        }

        return TrayJson.FirstString(item, "reference");
    }

    private static string? ItemWarehouse(JsonElement item, string? orderWarehouseId)
    {
        var stock = TrayJson.Object(item, "Stock");
        var stockId = stock is { } found ? TrayJson.FirstString(found, "id") : null;
        return TrayRules.NonZeroId(stockId, orderWarehouseId);
    }

    private static string? OrderWarehouse(JsonElement order)
    {
        var packageCenter = TrayJson.Object(order, "DistributionCenter") is { } center
            && TrayJson.Object(center, "Package") is { } package
                ? TrayJson.Object(package, "DistributionCenter")
                : null;
        var packageId = packageCenter is { } found ? TrayJson.FirstString(found, "id") : null;
        return TrayRules.NonZeroId(packageId, TrayJson.FirstString(order, "dc_id"));
    }

    private static string? StorefrontSlug(JsonElement item)
    {
        var url = TrayJson.Child(item, "url");
        string? raw = null;
        if (url is { } node)
        {
            raw = node.ValueKind == JsonValueKind.Object
                ? TrayJson.FirstString(node, "https", "http")
                : TrayJson.AsString(node);
        }

        return TrayRules.StorefrontSlug(raw);
    }

    private static string? ImageUrl(JsonElement item)
    {
        foreach (var image in TrayJson.Array(item, "ProductSoldImage"))
        {
            var source = TrayJson.Object(image, "ProductSoldImage") ?? image;
            var url = TrayJson.FirstString(source, "https", "http");
            if (url is not null)
                return url;
        }

        return null;
    }

    private static IReadOnlyList<EcommerceCategory> Categories(JsonElement item)
    {
        var main = new List<EcommerceCategory>();
        var rest = new List<EcommerceCategory>();
        foreach (var entry in TrayJson.Array(item, "Category"))
        {
            var source = TrayJson.Object(entry, "Category") ?? entry;
            var id = TrayJson.FirstString(source, "id");
            var name = TrayJson.FirstString(source, "name");
            if (id is null || name is null)
                continue;
            var category = new EcommerceCategory(id, name, name);
            if (TrayJson.AsString(TrayJson.Child(source, "main_category")) == "1")
                main.Add(category);
            else
                rest.Add(category);
        }

        main.AddRange(rest);
        return main;
    }

    private static JsonElement DeliveryAddress(JsonElement customer)
    {
        var addresses = TrayJson.Unwrap(customer, "CustomerAddresses", "CustomerAddress").ToList();
        foreach (var address in addresses)
        {
            if (TrayJson.AsString(TrayJson.Child(address, "type")) == "1"
                || TrayJson.AsString(TrayJson.Child(address, "type_delivery")) == "1")
                return address;
        }

        if (addresses.Count == 1)
            return addresses[0];
        return customer;
    }

    private static DateTime? ApprovedAt(JsonElement order, List<JsonElement> payments, string? timeZone)
    {
        var fromOrder = TrayRules.ParseInstant(TrayJson.FirstString(order, "payment_date"), timeZone);
        if (fromOrder is not null)
            return fromOrder;
        if (!TrayRules.IsFlagOn(TrayJson.AsString(TrayJson.Child(order, "has_payment"))))
            return null;
        foreach (var payment in payments)
        {
            var date = TrayRules.ParseInstant(TrayJson.FirstString(payment, "date"), timeZone)
                ?? TrayRules.ParseInstant(TrayJson.FirstString(payment, "created"), timeZone);
            if (date is not null)
                return date;
        }

        return null;
    }

    private static DateTime? InvoicedAt(JsonElement order, List<JsonElement> invoices, string? timeZone)
    {
        foreach (var invoice in invoices)
        {
            var date = TrayRules.ParseInstant(TrayJson.FirstString(invoice, "issue_date"), timeZone)
                ?? TrayRules.ParseInstant(TrayJson.FirstString(invoice, "created"), timeZone);
            if (date is not null)
                return date;
        }

        if (TrayRules.IsFlagOn(TrayJson.AsString(TrayJson.Child(order, "has_invoice"))))
            return TrayRules.ParseInstant(TrayJson.FirstString(order, "modified"), timeZone);
        return null;
    }

    private static EcommerceCoupon? Coupon(JsonElement order)
    {
        var coupon = TrayJson.Object(order, "coupon");
        if (coupon is { } found)
        {
            var fromObject = TrayRules.Coupon(
                TrayJson.FirstString(found, "code"),
                TrayJson.AsDecimal(TrayJson.Child(found, "discount")));
            if (fromObject is not null)
                return fromObject;
        }

        return TrayRules.CouponFromSlash(TrayJson.FirstString(order, "discount_coupon"));
    }

    private static IEnumerable<string?> Tags(JsonElement order, List<JsonElement> marketplace, List<JsonElement> mlOrders)
    {
        yield return TrayJson.FirstString(order, "partner_name");
        foreach (var source in marketplace.Concat(mlOrders))
            yield return TrayJson.FirstString(source, "marketplace_name", "marketplace_seller_name", "nickname");
    }

    private static string? MarketplaceOrderId(JsonElement order, List<JsonElement> marketplace, List<JsonElement> mlOrders)
    {
        foreach (var source in marketplace.Concat(mlOrders))
        {
            var id = TrayJson.FirstString(source, "marketplace_order_id", "codigo", "pack_id");
            if (id is not null)
                return id;
        }

        return TrayJson.FirstString(order, "external_code");
    }
}
