using System.Text.Json;
using Mkt.Sync.Adapters.Ecommerce.Uoou;
using Mkt.Sync.Core.Ecommerce;

namespace Mkt.Sync.Tests;

public class UoouRulesTests
{
    [Fact]
    public void Page_of_fifty_continues_when_the_envelope_has_another_page()
    {
        Assert.Equal(50, UoouRules.OrdersPageSize);
        Assert.True(UoouRules.HasMorePages(1, 50, pages: 2, limit: 50));
        Assert.False(UoouRules.HasMorePages(2, 50, pages: 2, limit: 50));
        Assert.True(UoouRules.HasMorePages(1, 50, pages: null, limit: null));
        Assert.False(UoouRules.HasMorePages(1, 49, pages: null, limit: null));
        Assert.False(UoouRules.HasMorePages(1, 0, pages: 3, limit: 50));
        Assert.Equal(
            "/orders/?page=1&limit=50&criteria%5BcompletedAtFrom%5D=2026-07-01&criteria%5BcompletedAtTo%5D=2026-07-01",
            UoouRules.OrdersPath("2026-07-01", "2026-07-01", 1));
    }

    [Fact]
    public void Channel_keeps_only_the_account_code_and_stores_the_display_name()
    {
        Assert.False(UoouRules.MatchesConfiguredChannel("atacado", "varejo"));
        Assert.False(UoouRules.MatchesConfiguredChannel(null, "varejo"));
        Assert.False(UoouRules.MatchesConfiguredChannel("  ", "varejo"));
        Assert.True(UoouRules.MatchesConfiguredChannel("Varejo", "varejo"));
        Assert.True(UoouRules.MatchesConfiguredChannel("outro", null));
        Assert.True(UoouRules.MatchesConfiguredChannel("outro", "  "));
        Assert.Equal("Magalu", UoouRules.SalesChannel("Magalu", "Varejo", "varejo"));
        Assert.Equal("Varejo", UoouRules.SalesChannel(null, "Varejo", "varejo"));
        Assert.Equal("varejo", UoouRules.SalesChannel(null, " ", "varejo"));
    }

    [Fact]
    public void Exchange_credit_caps_at_the_order_and_does_not_use_pix_or_face_value()
    {
        var credit = UoouRules.AppliedExchangeCreditCents(
            11000,
            ["credit_return"],
            [
                new UoouPaymentSlice("pix", "completed", 11000),
                new UoouPaymentSlice("credit", "completed", 10000),
            ]);
        Assert.Equal(10000, credit);

        Assert.Equal(0, UoouRules.AppliedExchangeCreditCents(
            11000,
            ["gift"],
            [new UoouPaymentSlice("credit", "completed", 10000)]));
        Assert.Equal(0, UoouRules.AppliedExchangeCreditCents(
            11000,
            ["credit_return"],
            [new UoouPaymentSlice("pix", "completed", 11000)]));
        Assert.Equal(0, UoouRules.AppliedExchangeCreditCents(
            11000,
            ["credit_return"],
            [new UoouPaymentSlice("credit", "pending", 10000)]));
        Assert.Equal(5000, UoouRules.AppliedExchangeCreditCents(
            5000,
            ["CREDIT_RETURN"],
            [new UoouPaymentSlice("Credit", "Completed", 9000)]));
    }

    [Fact]
    public void Exchange_credit_on_freight_does_not_make_a_line_negative()
    {
        var covered = UoouRules.SubtractExchangeCreditFromLines([60m, 40m], 11_000);
        Assert.Equal(0m, covered[0]);
        Assert.Equal(0m, covered[1]);

        var split = UoouRules.SubtractExchangeCreditFromLines([60m, 40m], 100);
        Assert.Equal(59.40m, split[0]);
        Assert.Equal(39.60m, split[1]);

        var remainder = UoouRules.SubtractExchangeCreditFromLines([1m, 2m], 1);
        Assert.Equal(1.00m, remainder[0]);
        Assert.Equal(1.99m, remainder[1]);

        var untouched = UoouRules.SubtractExchangeCreditFromLines([null, 10m], 100);
        Assert.Null(untouched[0]);
        Assert.Equal(9m, untouched[1]);
    }

    [Fact]
    public void Naive_store_time_stays_on_the_local_calendar_day()
    {
        var instant = UoouRules.ParseInstant("2026-07-01 00:02:08", "America/Sao_Paulo");
        Assert.Equal(new DateTime(2026, 7, 1, 3, 2, 8, DateTimeKind.Utc), instant);
        var offset = UoouRules.ParseInstant("2026-07-01T00:02:08-0300", "UTC");
        Assert.Equal(new DateTime(2026, 7, 1, 3, 2, 8, DateTimeKind.Utc), offset);
    }

    [Fact]
    public void Flag_slug_brand_and_discount_follow_the_account()
    {
        Assert.True(UoouRules.ExcludeExchangeCredit("""{"excludeExchangeCredit":true,"mode":"all"}"""));
        Assert.False(UoouRules.ExcludeExchangeCredit("""{"excludeExchangeCredit":false}"""));
        Assert.False(UoouRules.ExcludeExchangeCredit("""{"excludeExchangeCredit":"true"}"""));
        Assert.False(UoouRules.ExcludeExchangeCredit("nao-json"));
        Assert.Equal("shirt", UoouRules.ProductSlug("en", [("en", "shirt"), ("pt_BR", "camisa")]));
        Assert.Equal("camisa", UoouRules.ProductSlug(null, [("en", null), ("pt_BR", "camisa")]));
        Assert.Equal("Nike", UoouRules.ProductBrand([("brand", "Marca", "Nike")]));
        Assert.Null(UoouRules.ProductBrand([("cor", "Cor", "Azul")]));
        Assert.Equal(10m, UoouRules.DiscountsTotal(-1000, null));
        Assert.Null(UoouRules.DiscountsTotal(null, null));
        Assert.Equal(5m, UoouRules.DiscountsTotal(200, -500));
        Assert.Equal("minhaloja.uooucommerce.com.br", UoouRules.StoreHostname("https://MinhaLoja.uooucommerce.com.br/loja"));
    }

    [Fact]
    public void Order_maps_channel_coupon_and_exchange_credit()
    {
        using var document = JsonDocument.Parse(OrderJson);
        var options = new UoouMapOptions("America/Sao_Paulo", "https://loja.example", ExcludeExchangeCredit: true);
        var order = UoouOrderMapper.Map(document.RootElement, options);
        Assert.NotNull(order);
        Assert.Equal("1001", order.ExternalOrderId);
        Assert.Equal("1001", order.OrderNumber);
        Assert.Equal("opaque-1", order.Sequence);
        Assert.Equal("confirmed", order.Status);
        Assert.Equal("paid / ready", order.StatusDescription);
        Assert.Equal(new DateTime(2026, 7, 1, 3, 2, 8, DateTimeKind.Utc), order.OrderedAt);
        Assert.Equal(new DateTime(2026, 7, 1, 3, 10, 0, DateTimeKind.Utc), order.ApprovedAt);
        Assert.Null(order.CancelledAt);
        Assert.Null(order.InvoicedAt);
        Assert.Equal("loja.example", order.Hostname);
        Assert.Equal("Varejo", order.SalesChannel);
        Assert.Equal("uoouCustomer:44", order.CustomerKey);
        Assert.Equal("Ana@Loja.com", order.CustomerEmail);
        Assert.Equal("Ana Lima", order.CustomerName);
        Assert.Equal("123.456.789-01", order.CustomerDocument);
        Assert.Equal(3, order.CustomerOrdersCount);
        Assert.Equal(110m, order.ItemsTotal);
        Assert.Equal(10m, order.DiscountsTotal);
        Assert.Equal(15m, order.ShippingTotal);
        Assert.Equal(10m, order.TotalValue);
        Assert.Equal("Pix", order.PaymentMethod);
        Assert.Equal("OFF10", Assert.Single(order.Coupons!).Code);
        Assert.Equal("Queima", Assert.Single(order.MarketingTags!));
        Assert.Null(order.Utm!.Source);
        Assert.Equal(4, order.DeliveryEstimateDays);
        Assert.Equal("01310100", order.DeliveryPostalCode);

        var item = Assert.Single(order.Items);
        Assert.Equal("SKU-1", item.Sku);
        Assert.Equal("REF-1", item.RefId);
        Assert.Equal(1, item.Quantity);
        Assert.Equal(110m, item.UnitPrice);
        Assert.Equal(120m, item.ListPrice);
        Assert.Equal(10m, item.DiscountValue);
        Assert.Equal(10m, item.TotalValue);
        Assert.Equal("Camisa", item.Name);
        Assert.Equal("prod-1", item.Product!.ExternalProductId);
        Assert.Null(item.WarehouseId);

        var gross = UoouOrderMapper.Map(document.RootElement, options with { ExcludeExchangeCredit = false });
        Assert.Equal(110m, gross!.TotalValue);
        Assert.Equal(110m, Assert.Single(gross.Items).TotalValue);
    }

    [Fact]
    public void Marketplace_name_wins_over_the_account_channel()
    {
        using var document = JsonDocument.Parse("""
            {
              "id": "1",
              "number": "9",
              "completed_at": "2026-07-01 10:00:00",
              "marketplace_name": "Magalu",
              "channel": { "code": "varejo", "name": "Varejo" },
              "items": []
            }
            """);
        var order = UoouOrderMapper.Map(
            document.RootElement,
            new UoouMapOptions("America/Sao_Paulo", null, false));
        Assert.Equal("Magalu", order!.SalesChannel);
        Assert.Equal(["Magalu"], order.MarketingTags);
    }

    private const string OrderJson = """
        {
          "id": "opaque-1",
          "number": "1001",
          "state": "confirmed",
          "payment_state": "paid",
          "shipping_state": "ready",
          "completed_at": "2026-07-01 00:02:08",
          "payment_confirmed_at": "2026-07-01T03:10:00Z",
          "total": 11000,
          "items_total": 11000,
          "adjustments_promotion_total": -1000,
          "adjustments_payment_total": 0,
          "adjustments_shipping_total": 1500,
          "channel": { "code": "varejo", "name": "Varejo" },
          "customer": {
            "id": "44",
            "email": "Ana@Loja.com",
            "first_name": "Ana",
            "last_name": "Lima",
            "identity": "123.456.789-01",
            "cellphone": "119999",
            "qtd_orders": 3
          },
          "shipping_address": { "postcode": "01310100", "city": "São Paulo", "province_iso": "BR-SP" },
          "payments": [
            { "method_type": "pix", "state": "completed", "amount": 1000, "currency": "BRL" },
            { "method_type": "credit", "state": "completed", "amount": 10000, "currency": "BRL" }
          ],
          "credits": [{ "type": "credit_return", "amount": 50000 }],
          "promotion_coupons": ["OFF10", { "code": "off10" }],
          "adjustments": [
            { "type": "promotion", "description": "10% off", "custom_origin": { "name": "Queima" } },
            { "type": "shipping", "description": "Frete" }
          ],
          "shipments": [{ "expected_delivery_at": "2026-07-05T12:00:00-0300", "delivery_time": 4 }],
          "items": [
            {
              "id": "line-1",
              "quantity": 1,
              "unit_price": 11000,
              "old_unit_price": 12000,
              "adjustments_total": -1000,
              "total": 11000,
              "variant": {
                "id": "var-1",
                "product_id": "prod-1",
                "sku": "SKU-1",
                "product_sku": "REF-1",
                "name": "Camisa",
                "product_name": "Camisa",
                "image": "https://img"
              }
            }
          ]
        }
        """;
}
