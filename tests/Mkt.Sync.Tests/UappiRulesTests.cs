using System.Text.Json;
using Mkt.Sync.Adapters.Ecommerce.Uappi;
using Mkt.Sync.Core.Ecommerce;

namespace Mkt.Sync.Tests;

public class UappiRulesTests
{
    [Fact]
    public void Naive_store_time_stays_on_the_local_calendar_day()
    {
        var instant = UappiRules.ParseInstant("2026-07-01 00:02:08", "America/Sao_Paulo");
        Assert.Equal(new DateTime(2026, 7, 1, 3, 2, 8, DateTimeKind.Utc), instant);
        Assert.Equal(new DateTime(2026, 7, 1, 0, 0, 0, DateTimeKind.Utc), AccountTime.LocalDate(instant, "America/Sao_Paulo"));

        var zoned = UappiRules.ParseInstant("2026-07-01T03:02:08Z", "America/Sao_Paulo");
        Assert.Equal(new DateTime(2026, 7, 1, 3, 2, 8, DateTimeKind.Utc), zoned);
    }

    [Fact]
    public void Emission_filter_accepts_only_a_plain_calendar_day()
    {
        Assert.Equal("2026-07-01", UappiRules.DataEmissao("2026-07-01", "2026-07-01"));
        Assert.Equal("2026-07-01|2026-07-02", UappiRules.DataEmissao("2026-07-01", "2026-07-02"));
        Assert.Throws<ArgumentException>(() => UappiRules.DataEmissao("2026-07-01 00:00:00", "2026-07-01"));
        Assert.Throws<ArgumentException>(() => UappiRules.DataEmissao("01/07/2026", "2026-07-01"));
    }

    [Fact]
    public void Suborder_and_zero_variant_keep_the_commercial_identity()
    {
        Assert.Equal("123:1", UappiRules.ExternalOrderId("123", "1"));
        Assert.Equal("123", UappiRules.ExternalOrderId("123", "123"));
        Assert.Equal("123", UappiRules.ExternalOrderId("123", null));
        Assert.Null(UappiRules.ExternalOrderId("  ", "1"));
        Assert.Null(UappiRules.VariantId("0", "55"));
        Assert.Equal("55", UappiRules.VariantId(null, "55"));
    }

    [Fact]
    public void Product_discount_splits_cents_and_skips_freight_promotions()
    {
        var freight = UappiRules.AllocateProductDiscounts(
            [new UappiDiscountLine(60, 0), new UappiDiscountLine(40, 0)],
            new UappiDiscountPool(0, 0, 0, 0, 0, 10, PromotionIsFreight: true));
        Assert.Null(freight[0]);
        Assert.Null(freight[1]);
        Assert.True(UappiRules.IsFreightPromotion(" frete_fixo "));
        Assert.False(UappiRules.IsFreightPromotion("porcentagem_desconto"));

        var explicitDiscount = UappiRules.AllocateProductDiscounts(
            [new UappiDiscountLine(100, 10), new UappiDiscountLine(100, 0)],
            new UappiDiscountPool(10, 0, 0, 0, 0, 0, false));
        Assert.Equal(10m, explicitDiscount[0]);
        Assert.Null(explicitDiscount[1]);

        var extra = UappiRules.AllocateProductDiscounts(
            [new UappiDiscountLine(100, 10), new UappiDiscountLine(100, 0)],
            new UappiDiscountPool(12, 0, 0, 0, 0, 0, false));
        Assert.Equal(11m, extra[0]);
        Assert.Equal(1m, extra[1]);

        var remainder = UappiRules.AllocateProductDiscounts(
            [new UappiDiscountLine(1, 0), new UappiDiscountLine(3, 0)],
            new UappiDiscountPool(0.01m, 0, 0, 0, 0, 0, false));
        Assert.Null(remainder[0]);
        Assert.Equal(0.01m, remainder[1]);
    }

    [Fact]
    public void Retry_and_storefront_url_follow_the_api_limits()
    {
        Assert.Equal(TimeSpan.FromSeconds(3), UappiRules.RetryWait(true, null, 0));
        Assert.Equal(TimeSpan.FromSeconds(6), UappiRules.RetryWait(true, null, 1));
        Assert.Equal(TimeSpan.FromMilliseconds(500), UappiRules.RetryWait(false, null, 0));
        Assert.Equal(TimeSpan.FromSeconds(4), UappiRules.RetryWait(true, TimeSpan.FromSeconds(4), 3));
        Assert.Equal(TimeSpan.FromMinutes(28), UappiRules.TokenTtl);
        Assert.Equal("https://loja.com.br/camisa", UappiRules.NormalizeStorefrontUrl("http://loja.com.br/camisa"));
        Assert.Equal("slug.html", UappiRules.NormalizeStorefrontUrl("/slug.html"));
        Assert.Null(UappiRules.NormalizeStorefrontUrl("https://loja.com.br/upload/produto/foto.jpg"));
        Assert.Null(UappiRules.NormalizeStorefrontUrl("foto.png"));
        Assert.True(UappiRules.IsCatalogProductId("70"));
        Assert.False(UappiRules.IsCatalogProductId("sku:70"));
        Assert.True(UappiRules.IsCancelledStatus("Pedido cancelado", null, null, null));
        Assert.False(UappiRules.IsCancelledStatus("Pago", "Aguardando Pagamento", null, "3"));
    }

    [Fact]
    public void Order_maps_suborder_channel_coupon_and_allocated_discount()
    {
        using var document = JsonDocument.Parse(OrderJson);
        var order = UappiOrderMapper.Map(document.RootElement, "America/Sao_Paulo");
        Assert.NotNull(order);
        Assert.Equal("900:2", order.ExternalOrderId);
        Assert.Equal("PED-900", order.OrderNumber);
        Assert.Equal("2", order.Sequence);
        Assert.Equal("ML-1", order.MarketplaceOrderId);
        Assert.Equal("Pago", order.Status);
        Assert.Equal("Pago / Pagamento aprovado", order.StatusDescription);
        Assert.Equal(new DateTime(2026, 7, 1, 3, 2, 8, DateTimeKind.Utc), order.OrderedAt);
        Assert.Null(order.ApprovedAt);
        Assert.Null(order.CancelledAt);
        Assert.Null(order.InvoicedAt);
        Assert.Equal("loja.com.br", order.Hostname);
        Assert.Equal("Varejo", order.SalesChannel);
        Assert.Equal("uappiCustomer:44", order.CustomerKey);
        Assert.Equal("Ana@Loja.com", order.CustomerEmail);
        Assert.Equal("123.456.789-01", order.CustomerDocument);
        Assert.Equal(100m, order.ItemsTotal);
        Assert.Equal(10m, order.DiscountsTotal);
        Assert.Equal(15m, order.ShippingTotal);
        Assert.Equal(105m, order.TotalValue);
        Assert.Equal("OFF10", Assert.Single(order.Coupons!).Code);
        Assert.Equal("google", order.Utm!.Source);
        Assert.Equal("Pix", order.PaymentMethod);
        Assert.Equal("7", Assert.Single(order.Items).WarehouseId);

        var item = Assert.Single(order.Items);
        Assert.Equal("CAN-1", item.Sku);
        Assert.Equal(2, item.Quantity);
        Assert.Equal(100m, item.TotalValue);
        Assert.Equal(10m, item.DiscountValue);
        Assert.Null(item.ExternalSkuId);
        Assert.Equal("70", item.Product!.ExternalProductId);
        Assert.Equal("Caneca", item.Name);
    }

    [Fact]
    public void Bonified_order_is_approved_without_a_capture_and_waiting_payment_is_not_cancelled()
    {
        using var bonified = JsonDocument.Parse("""
            {
              "idPedido": "1",
              "dataEmissao": "2026-07-01 10:00:00",
              "status": { "descricao": "Pago", "descricaoPainel": "Pedido Bonificado" },
              "pagamento": [{ "nome": "Pedido Bonificado" }],
              "itens": []
            }
            """);
        var paid = UappiOrderMapper.Map(bonified.RootElement, "America/Sao_Paulo");
        Assert.Equal(paid!.OrderedAt, paid.ApprovedAt);
        Assert.Null(paid.CancelledAt);
        Assert.Equal("Pago", paid.Status);
        Assert.Equal("Pedido Bonificado", paid.StatusDescription);

        using var waiting = JsonDocument.Parse("""
            {
              "idPedido": "2",
              "dataEmissao": "2026-07-01 10:00:00",
              "status": { "descricao": "Pedido", "descricaoPainel": "Aguardando Pagamento" },
              "itens": []
            }
            """);
        var pending = UappiOrderMapper.Map(waiting.RootElement, "America/Sao_Paulo");
        Assert.Equal("Pedido", pending!.Status);
        Assert.Equal("Aguardando Pagamento", pending.StatusDescription);
        Assert.Null(pending.ApprovedAt);
        Assert.Null(pending.CancelledAt);

        using var cancelled = JsonDocument.Parse("""
            {
              "idPedido": "3",
              "dataEmissao": "2026-07-01 10:00:00",
              "status": { "descricao": "Pedido cancelado" },
              "itens": []
            }
            """);
        var voided = UappiOrderMapper.Map(cancelled.RootElement, "America/Sao_Paulo");
        Assert.Equal(voided!.OrderedAt, voided.CancelledAt);
    }

    private const string OrderJson = """
        {
          "idPedido": "900",
          "numeroPedido": "PED-900",
          "dataEmissao": "2026-07-01 00:02:08",
          "moeda": "BRL",
          "status": {
            "id": "3",
            "descricao": "Pago",
            "descricaoPainel": "Pago",
            "descricaoSite": "Pagamento aprovado"
          },
          "detalhes": {
            "subpedido": "2",
            "idPedidoPlataforma": "ML-1",
            "armazem": { "id": "7" }
          },
          "cliente": {
            "id": "44",
            "email": "Ana@Loja.com",
            "nome": "Ana",
            "cpfCnpj": "123.456.789-01",
            "celular": "119999"
          },
          "valores": {
            "subtotal": 100,
            "descontoTotal": 10,
            "descontoCupom": 10,
            "frete": 15,
            "total": 105
          },
          "cupom": { "hash": "OFF10", "valor": 10 },
          "canalVenda": { "nome": "Varejo", "dominio": "loja.com.br" },
          "pagamento": [{ "nome": "Pix" }],
          "informacoesAdicionais": [{ "hash": "utm_source", "valor": "google" }],
          "itens": [{
            "idPedidoItem": "1",
            "idProduto": "70",
            "idAtributoSimples": 0,
            "sku": "CAN-1",
            "nome": "Caneca",
            "quantidade": 2,
            "valor": 50
          }]
        }
        """;
}
