using System.Globalization;
using System.Text.Json;
using Mkt.Sync.Core.Ecommerce;

namespace Mkt.Sync.Adapters.Ecommerce.Uappi;

internal static class UappiOrderMapper
{
    public static EcommerceOrder? Map(JsonElement order, string? iana)
    {
        if (order.ValueKind != JsonValueKind.Object)
            return null;

        var detalhes = UappiJson.Object(order, "detalhes") ?? default;
        var hasDetalhes = UappiJson.Object(order, "detalhes") is not null;
        var externalOrderId = UappiRules.ExternalOrderId(
            UappiJson.FirstString(order, "idPedido", "id"),
            hasDetalhes ? UappiJson.FirstString(detalhes, "subpedido") : null);
        if (externalOrderId is null)
            return null;

        var cliente = UappiJson.Object(order, "cliente") ?? default;
        var hasCliente = UappiJson.Object(order, "cliente") is not null;
        var status = UappiJson.Object(order, "status") ?? default;
        var hasStatus = UappiJson.Object(order, "status") is not null;
        var valores = UappiJson.Object(order, "valores") ?? default;
        var hasValores = UappiJson.Object(order, "valores") is not null;
        var entrega = UappiJson.Object(order, "entrega") ?? default;
        var frete = UappiJson.Object(order, "frete") ?? default;
        var canal = UappiJson.Object(order, "canalVenda") ?? UappiJson.Object(order, "site") ?? default;
        var hasCanal = UappiJson.Object(order, "canalVenda") is not null || UappiJson.Object(order, "site") is not null;

        var armazem = hasDetalhes ? UappiJson.Object(detalhes, "armazem") : null;
        var warehouseId = armazem is { } warehouse ? UappiJson.FirstString(warehouse, "id", "codigoInterno") : null;

        var items = new List<EcommerceOrderItem>();
        var index = 0;
        foreach (var item in UappiJson.Objects(order, "itens"))
        {
            items.Add(BuildItem(item, index, warehouseId));
            index++;
        }

        var promocao = UappiJson.Object(order, "promocao");
        ApplyDiscounts(items, hasValores ? valores : null, promocao);

        var orderedAt = UappiRules.ParseInstant(UappiJson.AsString(UappiJson.Child(order, "dataEmissao")), iana)
            ?? DateTime.UtcNow;
        var statusDescricao = hasStatus ? UappiJson.FirstString(status, "descricao") : null;
        var statusId = hasStatus ? UappiJson.FirstString(status, "id") : null;
        var painel = hasStatus ? UappiJson.FirstString(status, "descricaoPainel") : null;
        var site = hasStatus ? UappiJson.FirstString(status, "descricaoSite") : null;
        var itemsTotal = hasValores ? UappiJson.FirstDecimal(valores, "subtotal") : null;
        var shippingTotal = hasValores ? UappiJson.FirstDecimal(valores, "frete") : null;
        var taxTotal = hasValores ? UappiJson.FirstDecimal(valores, "impostos") : null;
        var discountsTotal = hasValores ? UappiJson.FirstDecimal(valores, "descontoTotal", "descontoAdicional") : null;
        var total = hasValores ? UappiJson.FirstDecimal(valores, "total", "totalPedido") : null;
        total ??= items.Sum(item => item.TotalValue ?? 0);
        var prazo = UappiJson.Object(order, "frete") is not null ? UappiJson.FirstDecimal(frete, "prazoEntrega") : null;
        var tipoPrazo = UappiJson.Object(order, "frete") is not null ? UappiJson.FirstString(frete, "tipoPrazo") : null;

        return new EcommerceOrder
        {
            ExternalOrderId = externalOrderId,
            OrderNumber = UappiJson.FirstString(order, "numeroPedido", "idPedido"),
            Sequence = (hasDetalhes ? UappiJson.FirstString(detalhes, "subpedido") : null)
                ?? UappiJson.FirstString(order, "numeroPedido"),
            MarketplaceOrderId = hasDetalhes ? UappiJson.FirstString(detalhes, "idPedidoPlataforma") : null,
            Status = statusDescricao ?? statusId,
            StatusDescription = JoinStatus(painel, site),
            Currency = UappiJson.FirstString(order, "moeda") ?? "BRL",
            OrderedAt = orderedAt,
            ApprovedAt = ApprovedAt(order, iana),
            InvoicedAt = null,
            CancelledAt = CancelledAt(order, hasDetalhes ? detalhes : null, hasStatus, statusDescricao, painel, site, statusId, orderedAt, iana),
            DeliveryEstimatedAt = UappiRules.ParseInstant(UappiJson.AsString(UappiJson.Child(order, "previsaoEntrega")), iana),
            DeliveryEstimateDays = tipoPrazo == "dias" && prazo is not null
                ? (int)Math.Round(prazo.Value, MidpointRounding.AwayFromZero)
                : null,
            DeliveryPostalCode = UappiJson.Object(order, "entrega") is not null ? UappiJson.FirstString(entrega, "cep") : null,
            DeliveryCity = UappiJson.Object(order, "entrega") is not null ? UappiJson.FirstString(entrega, "cidade") : null,
            DeliveryState = UappiJson.Object(order, "entrega") is not null ? UappiJson.FirstString(entrega, "uf") : null,
            Hostname = hasCanal ? UappiJson.FirstString(canal, "dominio") : null,
            SalesChannel = (hasCanal ? UappiJson.FirstString(canal, "nome") : null) ?? UappiJson.FirstString(order, "canal"),
            CustomerKey = hasCliente ? CustomerKey(cliente) : null,
            CustomerExternalId = hasCliente ? UappiJson.FirstString(cliente, "id") : null,
            CustomerEmail = hasCliente ? UappiJson.FirstString(cliente, "email") : null,
            CustomerName = hasCliente ? UappiJson.FirstString(cliente, "nome") : null,
            CustomerDocument = hasCliente ? UappiJson.FirstString(cliente, "cpfCnpj") : null,
            CustomerPhone = hasCliente ? UappiJson.FirstString(cliente, "celular", "telefone") : null,
            ItemsTotal = itemsTotal,
            DiscountsTotal = discountsTotal,
            ShippingTotal = shippingTotal,
            TaxTotal = taxTotal,
            TotalValue = total,
            Utm = Utm(order),
            PaymentMethod = PaymentMethod(order),
            MarketingTags = MarketingTags(order),
            Coupons = Coupons(order),
            Items = items,
        };
    }

    private static EcommerceOrderItem BuildItem(JsonElement item, int index, string? warehouseId)
    {
        var quantity = UappiJson.AsInt(UappiJson.Child(item, "quantidade"));
        var unitPrice = UappiJson.AsDecimal(UappiJson.Child(item, "valor"));
        var explicitDiscount = ExplicitDiscount(item);
        decimal? gross = quantity > 0 && unitPrice is not null ? unitPrice * quantity : unitPrice;
        var product = Product(item);
        return new EcommerceOrderItem(
            index,
            UappiJson.FirstString(item, "idPedidoItem", "id"),
            UappiJson.FirstString(item, "idProduto", "id"),
            UappiRules.VariantId(
                UappiJson.AsString(UappiJson.Child(item, "idAtributoSimples")),
                UappiJson.AsString(UappiJson.Child(item, "idSku"))),
            UappiJson.FirstString(item, "sku", "skuSeller"),
            UappiJson.FirstString(item, "referencia", "refId"),
            UappiJson.FirstString(item, "ean", "gtin", "codigoBarras"),
            UappiJson.FirstString(item, "nome", "descricao") ?? "Item sem nome",
            UappiJson.FirstString(item, "marca"),
            quantity,
            unitPrice,
            unitPrice,
            unitPrice,
            explicitDiscount > 0 ? explicitDiscount : null,
            gross,
            warehouseId,
            product);
    }

    private static EcommerceProduct? Product(JsonElement item)
    {
        var externalProductId = UappiJson.FirstString(item, "idProduto", "id");
        if (externalProductId is null)
            return null;
        return new EcommerceProduct(
            externalProductId,
            UappiRules.VariantId(
                UappiJson.AsString(UappiJson.Child(item, "idAtributoSimples")),
                UappiJson.AsString(UappiJson.Child(item, "idSku"))),
            UappiJson.FirstString(item, "sku", "skuSeller"),
            UappiJson.FirstString(item, "referencia", "refId"),
            UappiJson.FirstString(item, "ean", "gtin", "codigoBarras"),
            UappiJson.FirstString(item, "nome", "descricao") ?? "Produto sem nome",
            UappiJson.FirstString(item, "marca"),
            UappiJson.FirstString(item, "imagem", "urlImagem"),
            UappiRules.FirstStorefrontUrl(
            [
                UappiJson.AsString(UappiJson.Child(item, "urlProduto")),
                UappiJson.AsString(UappiJson.Child(item, "linkProduto")),
                UappiJson.AsString(UappiJson.Child(item, "link")),
                UappiJson.AsString(UappiJson.Child(item, "url")),
            ]),
            [],
            []);
    }

    private static decimal ExplicitDiscount(JsonElement item)
    {
        var descontos = UappiJson.Object(item, "descontos");
        if (descontos is { } block)
        {
            var fromBlock = Math.Max(UappiJson.FirstDecimal(block, "total", "vista") ?? 0, 0);
            if (fromBlock > 0)
                return fromBlock;
        }

        decimal fromChanges = 0;
        foreach (var change in UappiJson.Objects(item, "alteracoes"))
        {
            var kind = UappiJson.FirstString(change, "tipoAlteracao")?.ToLowerInvariant();
            if (kind == "frete")
                continue;
            var direction = UappiJson.FirstString(change, "variacaoTipo")?.ToLowerInvariant();
            if (direction is not null && direction != "desconto")
                continue;
            fromChanges += Math.Max(UappiJson.AsDecimal(UappiJson.Child(change, "variacaoValor")) ?? 0, 0);
        }

        return fromChanges;
    }

    private static void ApplyDiscounts(List<EcommerceOrderItem> items, JsonElement? valores, JsonElement? promocao)
    {
        var allocated = UappiRules.AllocateProductDiscounts(
            items.Select(item => new UappiDiscountLine(
                item.Quantity > 0 && item.UnitPrice is not null ? item.UnitPrice.Value * item.Quantity : item.UnitPrice ?? 0,
                item.DiscountValue ?? 0)).ToArray(),
            new UappiDiscountPool(
                NonNegative(valores, "descontoCupom"),
                NonNegative(valores, "descontoBoleto"),
                NonNegative(valores, "descontoRevendedor"),
                NonNegative(valores, "descontoVoucher"),
                NonNegative(valores, "descontoAdicional"),
                NonNegative(valores, "descontoPromocao"),
                UappiRules.IsFreightPromotion(promocao is { } promo ? UappiJson.FirstString(promo, "tipo") : null)));
        for (var i = 0; i < items.Count; i++)
            items[i] = items[i] with { DiscountValue = allocated[i] };
    }

    private static decimal NonNegative(JsonElement? element, string name)
        => Math.Max(element is null ? 0 : UappiJson.AsDecimal(UappiJson.Child(element, name)) ?? 0, 0);

    private static DateTime? ApprovedAt(JsonElement order, string? iana)
    {
        foreach (var payment in UappiJson.Objects(order, "pagamento"))
        {
            var details = UappiJson.Object(payment, "detalhes");
            if (details is null)
                continue;
            var captured = UappiRules.ParseInstant(UappiJson.AsString(UappiJson.Child(details, "dataCapturaPagamento")), iana);
            if (captured is not null)
                return captured;
        }

        foreach (var payment in UappiJson.Objects(order, "pagamento"))
        {
            var label = UappiJson.FirstString(payment, "nome", "bandeira", "gateway") ?? "";
            if (UappiRules.IsBonificado(label))
                return UappiRules.ParseInstant(UappiJson.AsString(UappiJson.Child(order, "dataEmissao")), iana);
        }

        return null;
    }

    private static DateTime? CancelledAt(
        JsonElement order,
        JsonElement? detalhes,
        bool hasStatus,
        string? descricao,
        string? painel,
        string? site,
        string? statusId,
        DateTime orderedAt,
        string? iana)
    {
        if (!hasStatus || !UappiRules.IsCancelledStatus(descricao, painel, site, statusId))
            return null;
        return (detalhes is { } details
                ? UappiRules.ParseInstant(UappiJson.AsString(UappiJson.Child(details, "dataCancelamento")), iana)
                : null)
            ?? UappiRules.ParseInstant(UappiJson.AsString(UappiJson.Child(order, "dataCancelamento")), iana)
            ?? (detalhes is { } changed
                ? UappiRules.ParseInstant(UappiJson.AsString(UappiJson.Child(changed, "dataAlteracao")), iana)
                : null)
            ?? orderedAt;
    }

    private static string? CustomerKey(JsonElement cliente)
    {
        var id = UappiJson.FirstString(cliente, "id");
        if (id is not null)
            return "uappiCustomer:" + id;
        var email = UappiJson.FirstString(cliente, "email");
        if (email is not null)
            return "email:" + email.ToLowerInvariant();
        var document = UappiJson.FirstString(cliente, "cpfCnpj");
        if (document is not null)
            return "doc:" + document;
        var phone = UappiJson.FirstString(cliente, "celular", "telefone");
        return phone is null ? null : "phone:" + phone;
    }

    private static EcommerceUtm Utm(JsonElement order)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var entry in UappiJson.Objects(order, "informacoesAdicionais"))
        {
            var key = UappiJson.FirstString(entry, "hash", "chave", "nome")?.ToLowerInvariant();
            var value = UappiJson.FirstString(entry, "valor", "value");
            if (key is not null && value is not null)
                map[key] = value;
        }

        return new EcommerceUtm(
            map.GetValueOrDefault("utm_source"),
            map.GetValueOrDefault("utm_medium"),
            map.GetValueOrDefault("utm_campaign"),
            map.GetValueOrDefault("utm_term"),
            map.GetValueOrDefault("utm_content"));
    }

    private static string? PaymentMethod(JsonElement order)
    {
        foreach (var payment in UappiJson.Objects(order, "pagamento"))
        {
            var label = UappiJson.FirstString(payment, "nome", "bandeira", "bandeiraCartao", "gateway");
            if (label is not null)
                return label;
        }

        return null;
    }

    private static IReadOnlyList<string>? MarketingTags(JsonElement order)
    {
        var tags = new List<string>();
        var cupom = UappiJson.Object(order, "cupom");
        if (cupom is { } coupon)
        {
            var code = UappiJson.FirstString(coupon, "hash", "codigo", "id");
            if (code is not null)
                tags.Add(code);
        }

        var promocao = UappiJson.Object(order, "promocao");
        if (promocao is { } promotion)
        {
            var title = UappiJson.FirstString(promotion, "titulo");
            if (title is not null)
                tags.Add(title);
        }

        var unique = tags.Distinct(StringComparer.Ordinal).ToArray();
        return unique.Length == 0 ? null : unique;
    }

    private static IReadOnlyList<EcommerceCoupon>? Coupons(JsonElement order)
    {
        var cupom = UappiJson.Object(order, "cupom");
        if (cupom is not { } coupon)
            return null;
        var code = UappiJson.FirstString(coupon, "hash", "codigo", "id");
        if (code is null)
            return null;
        return
        [
            new EcommerceCoupon(code, "code", UappiJson.FirstDecimal(coupon, "valor", "desconto"), null),
        ];
    }

    private static string? JoinStatus(string? painel, string? site)
    {
        var parts = new[] { painel, site }.Where(static part => !string.IsNullOrWhiteSpace(part)).ToArray();
        return parts.Length == 0 ? null : string.Join(" / ", parts);
    }
}
