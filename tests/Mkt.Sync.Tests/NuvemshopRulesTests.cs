using System.Text.Json;
using Mkt.Sync.Adapters.Ecommerce.Nuvemshop;
using Mkt.Sync.Core.Ecommerce;

namespace Mkt.Sync.Tests;

public class NuvemshopRulesTests
{
    [Fact]
    public void Page_follows_the_link_and_falls_back_only_when_the_page_is_full()
    {
        var window = NuvemshopRules.CreatedAtWindow("America/Sao_Paulo", "2026-07-01");
        Assert.Equal("2026-07-01T03:00:00.000Z", window.Min);
        Assert.Equal("2026-07-02T02:59:59.999Z", window.Max);
        Assert.Equal(200, NuvemshopRules.OrdersPageSize);
        Assert.Equal(
            "/orders?created_at_min=2026-07-01T03%3A00%3A00.000Z&created_at_max=2026-07-02T02%3A59%3A59.999Z&per_page=200&page=1&status=any&sort_by=created-at-ascending",
            NuvemshopRules.OrdersPath(window.Min, window.Max, 1));

        var link = "<https://api.tiendanube.com/v1/1/orders?page=2>; rel=\"next\", <https://api.tiendanube.com/v1/1/orders?page=1>; rel=\"prev\"";
        Assert.Equal("https://api.tiendanube.com/v1/1/orders?page=2", NuvemshopRules.ParseNextLink(link));
        Assert.Equal("https://api.example/next", NuvemshopRules.ParseNextLink("<https://api.example/next>; rel=next"));
        Assert.Null(NuvemshopRules.ParseNextLink("<https://api.example/prev>; rel=\"prev\""));

        Assert.Equal(
            "https://api.example/next",
            NuvemshopRules.NextRequest("https://api.example/next", 10, 1, window.Min, window.Max));
        Assert.Equal(
            NuvemshopRules.OrdersPath(window.Min, window.Max, 2),
            NuvemshopRules.NextRequest(null, 200, 1, window.Min, window.Max));
        Assert.Null(NuvemshopRules.NextRequest("  ", 199, 1, window.Min, window.Max));
        Assert.Null(NuvemshopRules.NextRequest(null, 200, NuvemshopRules.MaxPages, window.Min, window.Max));
    }

    [Fact]
    public void Store_id_language_and_retry_follow_the_api()
    {
        Assert.True(NuvemshopRules.IsValidStoreId(" 123456 "));
        Assert.False(NuvemshopRules.IsValidStoreId("12a"));
        Assert.False(NuvemshopRules.IsValidStoreId(""));
        Assert.Equal("https://api.tiendanube.com/v1/123456", NuvemshopRules.BaseUrl(null, "123456"));
        Assert.Equal("https://api.example/v1/9", NuvemshopRules.BaseUrl("https://api.example/", "9"));
        Assert.Equal(NuvemshopRules.DefaultUserAgent, NuvemshopRules.UserAgent("  "));

        using var names = JsonDocument.Parse("""{"es":"Camisa","pt":"Camiseta"}""");
        Assert.Equal("Camiseta", NuvemshopRules.Localized(names.RootElement, "pt"));
        Assert.Equal("Camisa", NuvemshopRules.Localized(names.RootElement, null));
        Assert.Equal("Camisa", NuvemshopRules.Localized(names.RootElement, "fr"));

        Assert.Equal(TimeSpan.FromSeconds(3), NuvemshopRules.RetryWait(true, null, 0));
        Assert.Equal(TimeSpan.FromSeconds(2), NuvemshopRules.RetryWait(true, TimeSpan.FromSeconds(2), 0));
        Assert.Equal(TimeSpan.FromSeconds(1), NuvemshopRules.RetryWait(false, null, 1));
    }

    [Fact]
    public void Dates_customer_and_channel_keep_the_javascript_rules()
    {
        Assert.Equal(
            new DateTime(2026, 7, 1, 3, 2, 8, DateTimeKind.Utc),
            NuvemshopRules.ParseInstant("2026-07-01T03:02:08.000Z"));
        Assert.Equal(
            new DateTime(2013, 1, 4, 14, 48, 0, DateTimeKind.Utc),
            NuvemshopRules.ParseInstant("2013-01-04T14:48:00+0000"));
        Assert.Equal(
            new DateTime(2026, 7, 1, 0, 2, 8, DateTimeKind.Utc),
            NuvemshopRules.ParseInstant("2026-07-01 00:02:08"));
        Assert.Equal(
            new DateTime(2026, 7, 1, 0, 0, 0, DateTimeKind.Utc),
            NuvemshopRules.ParseInstant("2026-07-01"));

        Assert.Equal("nuvemshopCustomer:44", NuvemshopRules.CustomerKey("44", "a@b.com", "1", "2"));
        Assert.Equal("email:ana@loja.com", NuvemshopRules.CustomerKey(null, "Ana@Loja.com", "1", "2"));
        Assert.Equal("doc:1", NuvemshopRules.CustomerKey(" ", null, "1", "2"));
        Assert.Equal("phone:2", NuvemshopRules.CustomerKey(null, null, null, "2"));

        using var zero = JsonDocument.Parse("0");
        using var textZero = JsonDocument.Parse("\"0\"");
        using var app = JsonDocument.Parse("15");
        Assert.Null(NuvemshopRules.SalesChannel(zero.RootElement));
        Assert.Equal("app:0", NuvemshopRules.SalesChannel(textZero.RootElement));
        Assert.Equal("app:15", NuvemshopRules.SalesChannel(app.RootElement));

        var utm = NuvemshopRules.UtmFromNote("utm_source=google&utm_medium:cpc\nutm_campaign=verao");
        Assert.Equal("google", utm.Source);
        Assert.Equal("cpc", utm.Medium);
        Assert.Equal("verao", utm.Campaign);
        Assert.Equal(0m, NuvemshopRules.ShippingTotal(0m, 15m));
        Assert.Equal(15m, NuvemshopRules.ShippingTotal(null, 15m));
        Assert.Equal(200m, NuvemshopRules.LineTotal(2, 100m));
        Assert.Equal(10m, NuvemshopRules.LineTotal(0, 10m));
    }

    [Fact]
    public void Order_maps_coupon_address_and_embedded_product()
    {
        using var document = JsonDocument.Parse(OrderJson);
        var order = NuvemshopOrderMapper.Map(document.RootElement, "pt");
        Assert.NotNull(order);
        Assert.Equal("9001", order.ExternalOrderId);
        Assert.Equal("321", order.OrderNumber);
        Assert.Equal("321", order.Sequence);
        Assert.Equal("closed", order.Status);
        Assert.Equal("paid / shipped", order.StatusDescription);
        Assert.Equal("BRL", order.Currency);
        Assert.Equal(new DateTime(2026, 7, 1, 3, 2, 8, DateTimeKind.Utc), order.OrderedAt);
        Assert.Equal(new DateTime(2026, 7, 1, 3, 10, 0, DateTimeKind.Utc), order.ApprovedAt);
        Assert.Equal(new DateTime(2013, 1, 4, 14, 48, 0, DateTimeKind.Utc), order.InvoicedAt);
        Assert.Null(order.CancelledAt);
        Assert.Equal(5, order.DeliveryEstimateDays);
        Assert.Equal("01310100", order.DeliveryPostalCode);
        Assert.Equal("São Paulo", order.DeliveryCity);
        Assert.Equal("SP", order.DeliveryState);
        Assert.Null(order.Hostname);
        Assert.Equal("app:15", order.SalesChannel);
        Assert.Equal("nuvemshopCustomer:44", order.CustomerKey);
        Assert.Equal("44", order.CustomerExternalId);
        Assert.Equal("outro@loja.com", order.CustomerEmail);
        Assert.Equal("Ana Lima", order.CustomerName);
        Assert.Equal("123.456.789-01", order.CustomerDocument);
        Assert.Equal("118888", order.CustomerPhone);
        Assert.Equal(200m, order.ItemsTotal);
        Assert.Equal(20m, order.DiscountsTotal);
        Assert.Equal(0m, order.ShippingTotal);
        Assert.Equal(180m, order.TotalValue);
        Assert.Equal("google", order.Utm!.Source);
        Assert.Equal("cpc", order.Utm.Medium);
        Assert.Equal("verao", order.Utm.Campaign);
        Assert.Equal("credit_card", order.PaymentMethod);
        Assert.Equal(["OFF10", "BEMVINDO"], order.MarketingTags);
        Assert.Equal("code", order.Coupons![1].Type);

        Assert.Equal(2, order.Items.Count);
        var shirt = order.Items[0];
        Assert.Equal(0, shirt.LineIndex);
        Assert.Equal("7", shirt.ExternalItemId);
        Assert.Equal("55", shirt.ExternalProductId);
        Assert.Equal("88", shirt.ExternalSkuId);
        Assert.Equal("SKU-1", shirt.Sku);
        Assert.Equal("789", shirt.Ean);
        Assert.Equal("Camiseta", shirt.Name);
        Assert.Equal(2, shirt.Quantity);
        Assert.Equal(100m, shirt.UnitPrice);
        Assert.Equal(100m, shirt.ListPrice);
        Assert.Equal(100m, shirt.SellingPrice);
        Assert.Null(shirt.DiscountValue);
        Assert.Equal(200m, shirt.TotalValue);
        Assert.Equal("55", shirt.Product!.ExternalProductId);
        Assert.Equal("camiseta", shirt.Product.StorefrontSlug);
        Assert.Equal("https://img/a.jpg", shirt.Product.ImageUrl);
        Assert.Null(shirt.Product.Brand);
        Assert.Empty(shirt.Product.Categories);

        var gift = order.Items[1];
        Assert.Equal("Brinde", gift.Name);
        Assert.Equal(0, gift.Quantity);
        Assert.Equal(10m, gift.TotalValue);
        Assert.Null(gift.Product);
        Assert.Null(gift.ExternalSkuId);
    }

    [Fact]
    public void Flat_address_and_missing_id_follow_the_fallbacks()
    {
        using var flat = JsonDocument.Parse("""
            {
              "id": 1,
              "created_at": "2026-07-01T03:00:00.000Z",
              "shipping_zipcode": "20000000",
              "shipping_city": "Rio",
              "shipping_province": "RJ",
              "shipping": "12.50",
              "app_id": 0,
              "contact_email": "Ana@Loja.com",
              "products": []
            }
            """);
        var order = NuvemshopOrderMapper.Map(flat.RootElement, null);
        Assert.Equal("email:ana@loja.com", order!.CustomerKey);
        Assert.Equal("Ana@Loja.com", order.CustomerName);
        Assert.Null(order.SalesChannel);
        Assert.Equal(12.50m, order.ShippingTotal);
        Assert.Equal("20000000", order.DeliveryPostalCode);
        Assert.Equal("Rio", order.DeliveryCity);
        Assert.Equal("RJ", order.DeliveryState);
        Assert.Equal("BRL", order.Currency);
        Assert.Empty(order.Items);

        using var textApp = JsonDocument.Parse("""
            { "id": 2, "created_at": "2026-07-01T03:00:00.000Z", "app_id": "0", "products": [] }
            """);
        Assert.Equal("app:0", NuvemshopOrderMapper.Map(textApp.RootElement, null)!.SalesChannel);

        using var missing = JsonDocument.Parse("""{ "number": 9, "products": [] }""");
        Assert.Null(NuvemshopOrderMapper.Map(missing.RootElement, null));
    }

    private const string OrderJson = """
        {
          "id": 9001,
          "number": 321,
          "status": "closed",
          "payment_status": "paid",
          "shipping_status": "shipped",
          "currency": "BRL",
          "created_at": "2026-07-01T03:02:08.000Z",
          "paid_at": { "date": "2026-07-01T03:10:00.000Z" },
          "completed_at": "2013-01-04T14:48:00+0000",
          "shipping_max_days": 5,
          "subtotal": "200.00",
          "discount": "20.00",
          "shipping_cost_customer": "0",
          "shipping": "15.00",
          "total": "180.00",
          "note": "pedido utm_source=google&utm_medium:cpc\nutm_campaign=verao",
          "app_id": 15,
          "gateway_name": "mercadopago",
          "payment_details": { "method": "credit_card", "credit_card_company": "visa" },
          "contact_name": "Ana Lima",
          "contact_email": "Ana@Loja.com",
          "contact_phone": "119999",
          "contact_identification": "123.456.789-01",
          "customer": {
            "id": 44,
            "email": "outro@loja.com",
            "name": "Outro",
            "phone": "118888",
            "identification": "000"
          },
          "shipping_address": { "zipcode": "01310100", "city": "São Paulo", "province": "SP" },
          "coupon": [{ "code": "OFF10" }, { "code": "OFF10" }, { "code": "BEMVINDO" }, "nao-objeto"],
          "products": [
            {
              "id": 7,
              "product_id": 55,
              "variant_id": 88,
              "sku": "SKU-1",
              "barcode": "789",
              "name": { "es": "Camisa", "pt": "Camiseta" },
              "price": "100.00",
              "quantity": 2,
              "image": { "src": "https://img/a.jpg" },
              "handle": { "pt": "camiseta", "es": "camisa" }
            },
            { "id": 8, "name": "Brinde", "price": "10.00", "quantity": 0 }
          ]
        }
        """;
}
