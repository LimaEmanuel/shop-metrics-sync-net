using System.Text.Json;
using Mkt.Sync.Adapters.Ecommerce.Shopify;
using Mkt.Sync.Core.Ecommerce;

namespace Mkt.Sync.Tests;

public class ShopifyRulesTests
{
    [Fact]
    public void Document_prefers_localization_then_localized_field_then_metafield_then_attribute()
    {
        Assert.Equal("12345678901", ShopifyRules.ExtractDocument(
            [new ShopifyField("TAX_CREDENTIAL_BR", "123.456.789-01")],
            [new ShopifyField("TAX_CREDENTIAL_BR", "12345678000199")],
            "39053344705",
            [new ShopifyField("cpf", "11111111111")]));

        Assert.Equal("12345678000199", ShopifyRules.ExtractDocument(
            [new ShopifyField("TAX_CREDENTIAL_BR", "111.111.111-11")],
            [new ShopifyField("tax_credential_br", "12.345.678/0001-99")],
            null,
            []));

        Assert.Equal("39053344705", ShopifyRules.ExtractDocument([], [], "390.533.447-05", []));
        Assert.Equal("12345678000199", ShopifyRules.ExtractDocument(
            [],
            [],
            "00000000000",
            [new ShopifyField("CPF/CNPJ", "12.345.678/0001-99")]));
        Assert.Null(ShopifyRules.ExtractDocument(
            [new ShopifyField("SHIPPING_CREDENTIAL_BR", "12345678901")],
            [],
            "123",
            [new ShopifyField("telefone", "11999999999")]));
    }

    [Fact]
    public void Identity_uses_the_customer_first_order_gid()
    {
        var first = ShopifyRules.Identity(
            "gid://shopify/Order/10",
            "gid://shopify/Order/10",
            new DateTime(2024, 1, 2, 0, 0, 0, DateTimeKind.Utc),
            "1",
            "12345678901");
        Assert.True(first.PlatformFirstOrder);
        Assert.Equal(1, first.CustomerOrdersCount);
        Assert.Equal(new DateTime(2024, 1, 2, 0, 0, 0, DateTimeKind.Utc), first.CustomerFirstOrderAt);

        var returning = ShopifyRules.Identity("gid://shopify/Order/11", "gid://shopify/Order/10", null, "3", null);
        Assert.False(returning.PlatformFirstOrder);
        Assert.Equal(3, returning.CustomerOrdersCount);

        var unknown = ShopifyRules.Identity("gid://shopify/Order/11", null, null, "nope", null);
        Assert.Null(unknown.PlatformFirstOrder);
        Assert.Null(unknown.CustomerOrdersCount);
    }

    [Fact]
    public void Search_query_uses_whole_seconds_in_the_store_day()
    {
        var (from, to) = AccountTime.DayBounds("America/Sao_Paulo", "2026-11-27");
        Assert.Equal(
            "status:any created_at:>='2026-11-27T03:00:00Z' created_at:<='2026-11-28T02:59:59Z'",
            ShopifyRules.SearchQuery(from, to));
    }

    [Fact]
    public void Page_size_halves_until_one_and_cost_errors_are_detected()
    {
        Assert.Equal(5, ShopifyRules.SmallerPageSize(10));
        Assert.Equal(2, ShopifyRules.SmallerPageSize(5));
        Assert.Equal(1, ShopifyRules.SmallerPageSize(2));
        Assert.Equal(1, ShopifyRules.SmallerPageSize(1));
        Assert.True(ShopifyRules.IsQueryCostExceeded("Query cost is 1388, which exceeds the single query max cost limit (1000)."));
        Assert.False(ShopifyRules.IsQueryCostExceeded("throttled"));
        Assert.True(ShopifyRules.IsAccessScopeError("Access denied for read_all_orders"));
    }

    [Fact]
    public void Throttle_wait_follows_the_restore_rate_and_caps_at_eight_seconds()
    {
        Assert.Equal(TimeSpan.FromMilliseconds(2000), ShopifyRules.ThrottleWait(50, 100, 0));
        Assert.Equal(TimeSpan.FromMilliseconds(8000), ShopifyRules.ThrottleWait(1, 10_000, 0));
        Assert.Equal(TimeSpan.FromMilliseconds(3000), ShopifyRules.ThrottleWait(null, null, 1));
        Assert.Equal(TimeSpan.FromSeconds(4), ShopifyRules.HttpRetryWait(TimeSpan.FromSeconds(4), 0));
        Assert.Equal(TimeSpan.FromMilliseconds(1500), ShopifyRules.HttpRetryWait(null, 0));
        Assert.True(ShopifyRules.IsThrottled("THROTTLED", null));
        Assert.True(ShopifyRules.IsThrottled(null, "Throttled"));
    }

    [Fact]
    public void Country_accepts_iso_and_the_known_aliases()
    {
        Assert.Equal("BR", ShopifyRules.NormalizeCountry(" Brasil "));
        Assert.Equal("US", ShopifyRules.NormalizeCountry("United States"));
        Assert.Equal("FR", ShopifyRules.NormalizeCountry("fr"));
        Assert.Null(ShopifyRules.NormalizeCountry("France"));
        Assert.Null(ShopifyRules.NormalizeCountry(""));
    }

    [Fact]
    public void Order_maps_the_fields_the_day_diff_compares()
    {
        using var document = JsonDocument.Parse(OrderJson);
        var order = ShopifyOrderMapper.Map(document.RootElement);
        Assert.NotNull(order);
        Assert.Equal("1001", order.ExternalOrderId);
        Assert.Equal("#1001", order.OrderNumber);
        Assert.Equal("PAID", order.Status);
        Assert.Equal("FULFILLED", order.StatusDescription);
        Assert.Null(order.Hostname);
        Assert.Equal("web", order.SalesChannel);
        Assert.Equal(100.50m, order.TotalValue);
        Assert.Equal(90.00m, order.ItemsTotal);
        Assert.Equal(10.00m, order.DiscountsTotal);
        Assert.Equal(20.50m, order.ShippingTotal);
        Assert.Equal("OFF10", Assert.Single(order.Coupons!).Code);
        Assert.Equal("BR", order.DeliveryCountry);
        Assert.Equal("12345678901", order.CustomerDocument);
        Assert.False(order.PlatformFirstOrder);
        Assert.Equal(3, order.CustomerOrdersCount);
        Assert.Equal("google", order.Utm!.Source);
        Assert.Equal("cpc", order.Utm.Medium);
        Assert.Equal("verao", order.Utm.Campaign);
        Assert.Equal("pix", order.PaymentMethod);
        Assert.Equal("shopifyCustomer:55", order.CustomerKey);
        Assert.Equal("Ana Lima", order.CustomerName);
        Assert.Equal(3, order.DeliveryEstimateDays);

        var item = Assert.Single(order.Items);
        Assert.Equal(0, item.LineIndex);
        Assert.Equal("CAN-1", item.Sku);
        Assert.Equal(2, item.Quantity);
        Assert.Equal(90.00m, item.TotalValue);
        Assert.Equal("Caneca Azul", item.Name);
        Assert.Equal("70", item.Product!.ExternalProductId);
        Assert.Equal("77", item.ExternalSkuId);
        Assert.Equal("Casa", Assert.Single(item.Product.Categories).Name);
        Assert.Equal("Novidades", Assert.Single(item.Product.Collections).Name);
    }

    [Fact]
    public void Draft_channel_utm_attribute_and_gateway_fallback_are_kept()
    {
        using var draft = JsonDocument.Parse("""
            {
              "id": "gid://shopify/Order/1",
              "legacyResourceId": "1",
              "processedAt": "2026-11-27T03:00:00Z",
              "sourceName": "shopify_draft_order",
              "customAttributes": [{ "key": "utm_source", "value": "boletim" }],
              "lineItems": { "nodes": [] }
            }
            """);
        var draftOrder = ShopifyOrderMapper.Map(draft.RootElement);
        Assert.Equal("shopify_draft_order", draftOrder!.SalesChannel);
        Assert.Equal("boletim", draftOrder.Utm!.Source);

        using var payment = JsonDocument.Parse("""
            {
              "id": "gid://shopify/Order/2",
              "legacyResourceId": "2",
              "createdAt": "2026-11-27T03:00:00Z",
              "transactions": [
                { "kind": "VOID", "status": "SUCCESS", "gateway": "ignore" },
                { "kind": "SALE", "status": "FAILURE", "gateway": "fail" }
              ],
              "paymentGatewayNames": ["pix", "pix", "boleto"],
              "lineItems": { "nodes": [] }
            }
            """);
        Assert.Equal("pix + boleto", ShopifyOrderMapper.Map(payment.RootElement)!.PaymentMethod);

        using var wallet = JsonDocument.Parse("""
            {
              "id": "gid://shopify/Order/3",
              "legacyResourceId": "3",
              "createdAt": "2026-11-27T03:00:00Z",
              "transactions": [
                { "kind": "SALE", "status": "SUCCESS", "gateway": "stripe", "paymentDetails": { "wallet": "Shop Pay", "company": "Visa" } }
              ],
              "lineItems": { "nodes": [] }
            }
            """);
        Assert.Equal("Shop Pay", ShopifyOrderMapper.Map(wallet.RootElement)!.PaymentMethod);
    }

    private const string OrderJson = """
        {
          "id": "gid://shopify/Order/1001",
          "legacyResourceId": "1001",
          "name": "#1001",
          "confirmationNumber": "ABC",
          "sourceName": "web",
          "sourceIdentifier": "src-1",
          "createdAt": "2026-11-27T15:00:00Z",
          "processedAt": "2026-11-27T15:01:00Z",
          "displayFinancialStatus": "PAID",
          "displayFulfillmentStatus": "FULFILLED",
          "currencyCode": "BRL",
          "email": "Ana@Loja.com",
          "tags": ["vip"],
          "discountCodes": ["OFF10", "OFF10"],
          "customAttributes": [{ "key": "utm_source", "value": "attr" }],
          "localizationExtensions": { "nodes": [{ "key": "TAX_CREDENTIAL_BR", "value": "123.456.789-01" }] },
          "localizedFields": { "nodes": [{ "key": "TAX_CREDENTIAL_BR", "value": "000.000.000-00" }] },
          "customerJourneySummary": {
            "lastVisit": { "utmParameters": { "source": "google", "medium": "cpc", "campaign": "verao" } },
            "firstVisit": { "utmParameters": { "source": "fb", "medium": "paid" } }
          },
          "currentSubtotalPriceSet": { "shopMoney": { "amount": "90.00", "currencyCode": "BRL" } },
          "currentTotalPriceSet": { "shopMoney": { "amount": "100.50", "currencyCode": "BRL" } },
          "currentTotalDiscountsSet": { "shopMoney": { "amount": "10.00", "currencyCode": "BRL" } },
          "currentTotalTaxSet": { "shopMoney": { "amount": "0.00", "currencyCode": "BRL" } },
          "totalShippingPriceSet": { "shopMoney": { "amount": "20.50", "currencyCode": "BRL" } },
          "customer": {
            "id": "gid://shopify/Customer/55",
            "legacyResourceId": "55",
            "email": "ana@loja.com",
            "firstName": "Ana",
            "lastName": "Lima",
            "phone": "+5511999999999",
            "tags": ["newsletter"],
            "numberOfOrders": "3",
            "metafield": { "value": "99999999999" },
            "orders": { "nodes": [{ "id": "gid://shopify/Order/900", "createdAt": "2024-01-01T00:00:00Z" }] }
          },
          "shippingAddress": { "zip": "01310-100", "city": "São Paulo", "provinceCode": "SP", "countryCodeV2": "BR" },
          "fulfillments": [{
            "createdAt": "2026-11-28T10:00:00Z",
            "deliveredAt": "2026-11-29T10:00:00Z",
            "estimatedDeliveryAt": "2026-11-30T10:00:00Z"
          }],
          "transactions": [
            { "gateway": "pix", "status": "SUCCESS", "kind": "SALE" },
            { "gateway": "bogus", "status": "FAILURE", "kind": "SALE" }
          ],
          "paymentGatewayNames": ["manual"],
          "lineItems": {
            "nodes": [{
              "id": "gid://shopify/LineItem/7",
              "name": "Caneca Azul",
              "title": "Caneca",
              "sku": "CAN-1",
              "vendor": "Casa",
              "quantity": 2,
              "originalUnitPriceSet": { "shopMoney": { "amount": "50.00" } },
              "discountedUnitPriceSet": { "shopMoney": { "amount": "45.00" } },
              "discountedTotalSet": { "shopMoney": { "amount": "90.00" } },
              "totalDiscountSet": { "shopMoney": { "amount": "10.00" } },
              "variant": {
                "id": "gid://shopify/ProductVariant/77",
                "legacyResourceId": "77",
                "sku": "CAN-1",
                "barcode": "789",
                "image": { "url": "https://cdn/v.jpg" },
                "product": {
                  "id": "gid://shopify/Product/70",
                  "legacyResourceId": "70",
                  "handle": "caneca",
                  "title": "Caneca",
                  "vendor": "Casa",
                  "productType": "Casa",
                  "featuredImage": { "url": "https://cdn/p.jpg" },
                  "collections": { "nodes": [{ "id": "gid://shopify/Collection/3", "title": "Novidades" }] }
                }
              }
            }]
          }
        }
        """;
}
