using System.Net;
using System.Text;
using System.Text.Json;
using Mkt.Sync.Adapters.Ecommerce.Tray;
using Mkt.Sync.Core.Ecommerce;

namespace Mkt.Sync.Tests;

public class TrayRulesTests
{
    [Fact]
    public void Page_stops_at_a_short_page_or_the_reported_total()
    {
        Assert.Equal(50, TrayRules.PageSize);
        Assert.Equal(
            "/orders?date=2026-07-01%2000%3A00%3A00%2C2026-07-01%2023%3A59%3A59&limit=50&page=1&sort=id_asc",
            TrayRules.OrdersPath(TrayRules.DateFilter("2026-07-01"), 1));
        Assert.Equal("/orders/13/complete", TrayRules.CompletePath("13"));

        Assert.True(TrayRules.HasAnotherPage(1, 50, null));
        Assert.False(TrayRules.HasAnotherPage(1, 49, null));
        Assert.False(TrayRules.HasAnotherPage(1, 50, 50));
        Assert.True(TrayRules.HasAnotherPage(1, 50, 51));
        Assert.False(TrayRules.HasAnotherPage(TrayRules.MaxPages, 50, null));
        Assert.True(TrayRules.TruncatedAtCap(TrayRules.MaxPages, 50, null));
        Assert.False(TrayRules.TruncatedAtCap(1, 50, 51));
    }

    [Fact]
    public void Address_keeps_web_api_and_the_request_never_targets_auth()
    {
        Assert.Equal("https://loja.example/web_api", TrayRules.NormalizeApiAddress("loja.example"));
        Assert.Equal("https://loja.example/web_api", TrayRules.NormalizeApiAddress("https://loja.example/web_api/"));
        Assert.Equal("loja.example", TrayRules.Hostname("https://loja.example/web_api"));

        var uri = TrayRules.RequestUri("https://loja.example/web_api", TrayRules.OrdersPath(TrayRules.DateFilter("2026-07-01"), 1), "token");
        Assert.Equal("/web_api/orders", uri.AbsolutePath);
        Assert.Contains("access_token=token", uri.Query);
        Assert.DoesNotContain("/auth", uri.AbsolutePath, StringComparison.OrdinalIgnoreCase);
        Assert.Throws<InvalidOperationException>(() => TrayRules.RequestUri("https://loja.example/web_api", "/auth", "token"));
    }

    [Fact]
    public void Token_inside_the_skew_or_with_an_expired_refresh_does_not_call()
    {
        var now = new DateTime(2026, 7, 1, 12, 0, 0, DateTimeKind.Utc);
        Assert.Null(TrayRules.CallBlock(now.AddHours(2), now.AddDays(10), now));
        Assert.Null(TrayRules.CallBlock(now.AddMinutes(10), null, now));
        Assert.NotNull(TrayRules.CallBlock(now.AddMinutes(9), now.AddDays(10), now));
        Assert.NotNull(TrayRules.CallBlock(now.AddMinutes(-1), now.AddDays(10), now));
        Assert.NotNull(TrayRules.CallBlock(null, now.AddDays(10), now));
        Assert.NotNull(TrayRules.CallBlock(now.AddHours(2), now.AddMinutes(-1), now));
    }

    [Fact]
    public void Naive_dates_stay_in_the_account_zone_and_blank_dates_are_empty()
    {
        Assert.Null(TrayRules.ParseInstant("0000-00-00", "America/Sao_Paulo"));
        Assert.Null(TrayRules.ParseInstant("0000-00-00 00:00:00", "America/Sao_Paulo"));
        Assert.Null(TrayRules.ParseInstant("  ", "America/Sao_Paulo"));
        Assert.Equal(
            new DateTime(2026, 7, 1, 3, 30, 0, DateTimeKind.Utc),
            TrayRules.ParseOrderedAt("2026-07-01", "00:30:00", "America/Sao_Paulo"));
        Assert.Equal(
            new DateTime(2026, 7, 1, 3, 2, 8, DateTimeKind.Utc),
            TrayRules.ParseInstant("2026-07-01T03:02:08.000Z", "America/Sao_Paulo"));
        Assert.Equal(
            new DateTime(2013, 1, 4, 14, 48, 0, DateTimeKind.Utc),
            TrayRules.ParseInstant("2013-01-04T14:48:00+0000", "America/Sao_Paulo"));
    }

    [Fact]
    public void Flags_zero_ids_names_coupons_and_lines_follow_the_payload()
    {
        Assert.True(TrayRules.IsFlagOn("1"));
        Assert.True(TrayRules.IsFlagOn("true"));
        Assert.False(TrayRules.IsFlagOn("0"));
        Assert.False(TrayRules.IsFlagOn(""));
        Assert.False(TrayRules.IsFlagOn(null));
        Assert.Null(TrayRules.NonZeroId("0", null, "0"));
        Assert.Equal("9", TrayRules.NonZeroId("0", "9"));

        Assert.Equal("Loja Ltda", TrayRules.CustomerName("1", "Loja Ltda", "Ana"));
        Assert.Equal("Ana", TrayRules.CustomerName("0", "Loja Ltda", "Ana"));
        Assert.Equal("trayCustomer:7", TrayRules.CustomerKey("7", "a@b.com", "1", "2"));
        Assert.Equal("email:ana@loja.com", TrayRules.CustomerKey(null, "Ana@Loja.com", "1", "2"));

        var coupon = TrayRules.CouponFromSlash("natal25/8999.75");
        Assert.Equal("natal25", coupon!.Code);
        Assert.Equal(8999.75m, coupon.DiscountAmount);
        Assert.Equal("OFF", TrayRules.Coupon("OFF", 10m)!.Code);
        Assert.Null(TrayRules.CouponFromSlash("  "));

        Assert.Equal("Pix - Vindi (Cartão, 3x)", TrayRules.PaymentLabel("Pix - Vindi", "Cartão", 3));
        Assert.Equal("Pix - Vindi", TrayRules.PaymentLabel("Pix - Vindi", "pix", 1));
        Assert.True(TrayRules.IsCancelled("canceled", "Pago", null, null));
        Assert.True(TrayRules.IsCancelled(null, "CANCELADO", null, null));
        Assert.False(TrayRules.IsCancelled("open", "FINALIZADO", "Aprovado", "Pago"));

        var explicitDiscount = TrayRules.LineAmounts(5m, 20m, 10m, 2m);
        Assert.Equal(5m, explicitDiscount.Discount);
        Assert.Equal(15m, explicitDiscount.Total);
        var gap = TrayRules.LineAmounts(null, 20m, 10m, 2m);
        Assert.Equal(20m, gap.Discount);
        Assert.Equal(0m, gap.Total);
        Assert.Equal("camiseta-azul", TrayRules.StorefrontSlug("https://loja.example/camiseta-azul"));
        Assert.Equal(TimeSpan.FromSeconds(5), TrayRules.RetryWait(true, null, 0));
        Assert.Equal(TimeSpan.FromSeconds(1), TrayRules.RetryWait(false, null, 1));
    }

    [Fact]
    public void Complete_order_maps_customer_item_coupon_and_marketplace()
    {
        using var document = JsonDocument.Parse(OrderJson);
        var order = TrayOrderMapper.Map(document.RootElement, "America/Sao_Paulo", "loja.example");
        Assert.NotNull(order);
        Assert.Equal("13", order.ExternalOrderId);
        Assert.Equal("13", order.OrderNumber);
        Assert.Equal("5A1C", order.Sequence);
        Assert.Equal("ML-9", order.MarketplaceOrderId);
        Assert.Equal("CANCELADO", order.Status);
        Assert.Equal("canceled / Cancelado", order.StatusDescription);
        Assert.Equal(new DateTime(2026, 7, 1, 3, 30, 0, DateTimeKind.Utc), order.OrderedAt);
        Assert.Equal(new DateTime(2026, 7, 1, 13, 0, 0, DateTimeKind.Utc), order.ApprovedAt);
        Assert.Equal(new DateTime(2026, 7, 1, 18, 0, 0, DateTimeKind.Utc), order.InvoicedAt);
        Assert.Equal(new DateTime(2026, 7, 1, 21, 0, 0, DateTimeKind.Utc), order.CancelledAt);
        Assert.Equal("LOJA VIRTUAL", order.SalesChannel);
        Assert.Equal("loja.example", order.Hostname);
        Assert.Equal("BRL", order.Currency);
        Assert.Equal("trayCustomer:7", order.CustomerKey);
        Assert.Equal("Loja Ltda", order.CustomerName);
        Assert.Equal("123", order.CustomerDocument);
        Assert.Equal("119999", order.CustomerPhone);
        Assert.Equal("01000-000", order.DeliveryPostalCode);
        Assert.Equal("São Paulo", order.DeliveryCity);
        Assert.Equal("SP", order.DeliveryState);
        Assert.Equal(30m, order.ItemsTotal);
        Assert.Equal(4m, order.DiscountsTotal);
        Assert.Equal(0m, order.ShippingTotal);
        Assert.Equal(1.5m, order.TaxTotal);
        Assert.Equal(26.5m, order.TotalValue);
        Assert.Null(order.Utm!.Source);
        Assert.Equal("Pix - Vindi (Cartão, 2x)", order.PaymentMethod);
        Assert.Equal(new[] { "Parceiro", "Magalu" }, order.MarketingTags);
        Assert.Equal("OFF10", order.Coupons![0].Code);
        Assert.Equal(10m, order.Coupons[0].DiscountAmount);
        Assert.Equal("9", order!.Items[0].ExternalSkuId);
        Assert.Equal("SKU-1", order.Items[0].Sku);
        Assert.Equal(5m, order.Items[0].DiscountValue);
        Assert.Equal(15m, order.Items[0].TotalValue);
        Assert.Equal("3", order.Items[0].WarehouseId);
        var product = order.Items[0].Product!;
        Assert.Equal("camiseta", product.StorefrontSlug);
        Assert.Equal("https://img/a.jpg", product.ImageUrl);
        Assert.Equal("Principal", product.Categories[0].Name);
        Assert.Equal("Outra", product.Categories[1].Name);
        Assert.Empty(product.Collections);

        using var slash = JsonDocument.Parse("""
            { "id": "2", "date": "2026-07-01", "hour": "12:00:00", "discount_coupon": "natal25/8.50", "ProductsSold": [] }
            """);
        var fromSlash = TrayOrderMapper.Map(slash.RootElement, "America/Sao_Paulo", null);
        Assert.Equal("natal25", fromSlash!.Coupons![0].Code);
        Assert.Equal(8.50m, fromSlash.Coupons[0].DiscountAmount);

        using var gap = JsonDocument.Parse("""
            {
              "id": "3",
              "date": "2026-07-01",
              "hour": "12:00:00",
              "ProductsSold": [{ "ProductsSold": { "id": "1", "price": "10.00", "original_price": "12.00", "quantity": "1", "variant_id": "0", "name": "Meia" } }]
            }
            """);
        var fromGap = TrayOrderMapper.Map(gap.RootElement, "America/Sao_Paulo", null);
        Assert.Null(fromGap!.Items[0].ExternalSkuId);
        Assert.Equal(2m, fromGap.Items[0].DiscountValue);
        Assert.Equal(8m, fromGap.Items[0].TotalValue);

        using var missing = JsonDocument.Parse("""{ "status": "ABERTO" }""");
        Assert.Null(TrayOrderMapper.Map(missing.RootElement, "America/Sao_Paulo", null));
    }

    [Fact]
    public async Task Expired_token_does_not_send_and_a_live_call_stays_off_auth()
    {
        var expired = new RecordingHandler();
        using var expiredHttp = new HttpClient(expired);
        var now = DateTime.UtcNow;
        await using var blocked = new TrayClient(
            expiredHttp,
            "https://loja.example/web_api",
            "token",
            now.AddMinutes(-1),
            now.AddDays(1));
        await Assert.ThrowsAsync<TrayAuthException>(() => blocked.OrdersPageAsync(TrayRules.DateFilter("2026-07-01"), 1, CancellationToken.None));
        Assert.Empty(expired.Uris);

        var live = new RecordingHandler();
        using var liveHttp = new HttpClient(live);
        await using var client = new TrayClient(
            liveHttp,
            "https://loja.example/web_api",
            "token",
            now.AddHours(2),
            now.AddDays(1));
        var body = await client.OrdersPageAsync(TrayRules.DateFilter("2026-07-01"), 1, CancellationToken.None);
        Assert.Equal(JsonValueKind.Object, body.ValueKind);
        var uri = Assert.Single(live.Uris);
        Assert.Equal("/web_api/orders", uri.AbsolutePath);
        Assert.Contains("access_token=", uri.Query);
        Assert.DoesNotContain("/auth", uri.AbsolutePath, StringComparison.OrdinalIgnoreCase);

        live.Status = HttpStatusCode.Unauthorized;
        await Assert.ThrowsAsync<TrayAuthException>(() => client.OrdersPageAsync(TrayRules.DateFilter("2026-07-01"), 1, CancellationToken.None));
        Assert.Equal(2, live.Uris.Count);
    }

    private const string OrderJson = """
        {
          "id": "13",
          "date": "2026-07-01",
          "hour": "00:30:00",
          "access_code": "5A1C",
          "status": "CANCELADO",
          "point_sale": "LOJA VIRTUAL",
          "customer_id": "7",
          "partial_total": "30.00",
          "discount": "1.00",
          "cart_additional_values_discount": "1.00",
          "progressive_discount": "1.00",
          "shipping_progressive_discount": "1.00",
          "shipment_value": "0.00",
          "taxes": "1.00",
          "interest": "0.50",
          "total": "26.50",
          "payment_date": "0000-00-00",
          "has_payment": "1",
          "has_invoice": "1",
          "payment_method": "Pix - Vindi",
          "payment_method_type": "Cartão",
          "installment": "2",
          "modified": "2026-07-01 18:00:00",
          "external_code": "",
          "partner_name": "Parceiro",
          "dc_id": "0",
          "coupon": { "code": "OFF10", "discount": "10.00" },
          "OrderStatus": { "type": "canceled", "status": "CANCELADO", "display_name": "Cancelado" },
          "Customer": {
            "id": "7",
            "type": "1",
            "name": "Ana",
            "company_name": "Loja Ltda",
            "email": "Ana@Loja.com",
            "cpf": "123",
            "cellphone": "119999",
            "city": "Campinas",
            "state": "SP",
            "zip_code": "13000-000",
            "CustomerAddresses": [
              { "CustomerAddress": { "type": "0", "city": "Campinas", "state": "SP", "zip_code": "13000-000" } },
              { "CustomerAddress": { "type": "1", "city": "São Paulo", "state": "SP", "zip_code": "01000-000" } }
            ]
          },
          "Payment": [{ "Payment": { "date": "2026-07-01 10:00:00", "method": "Pix" } }],
          "OrderInvoice": [{ "OrderInvoice": { "issue_date": "2026-07-01 15:00:00" } }],
          "MarketplaceOrder": [{ "MarketplaceOrder": { "marketplace_order_id": "ML-9", "marketplace_name": "Magalu" } }],
          "ProductsSold": [
            {
              "ProductsSold": {
                "id": "1",
                "product_id": "55",
                "variant_id": "9",
                "reference": "REF",
                "ean": "789",
                "name": "Camiseta",
                "brand": "Marca",
                "quantity": "2",
                "price": "10.00",
                "original_price": "20.00",
                "Discount": [{ "value": "5.00" }],
                "Sku": [{ "sku": "SKU-1" }],
                "Stock": { "id": "3" },
                "url": { "https": "https://loja.example/camiseta" },
                "ProductSoldImage": [{ "https": "https://img/a.jpg" }],
                "Category": [
                  { "id": "2", "name": "Outra", "main_category": "0" },
                  { "id": "1", "name": "Principal", "main_category": "1" }
                ]
              }
            }
          ]
        }
        """;

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public List<Uri> Uris { get; } = new();
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Uris.Add(request.RequestUri!);
            var response = new HttpResponseMessage(Status)
            {
                Content = new StringContent("{}", Encoding.UTF8, "application/json"),
            };
            return Task.FromResult(response);
        }
    }
}
