using System.Text.Json;
using Mkt.Sync.Adapters.Ecommerce.Vtex;
using Mkt.Sync.Core.Ecommerce;

namespace Mkt.Sync.Tests;

public class VtexRulesTests
{
    [Fact]
    public void Document_keeps_cpf_and_cnpj_and_drops_placeholders()
    {
        Assert.Equal("12345678901", VtexRules.NormalizeDocument("123.456.789-01"));
        Assert.Equal("12345678000199", VtexRules.NormalizeDocument("12.345.678/0001-99"));
        Assert.Null(VtexRules.NormalizeDocument("111.111.111-11"));
        Assert.Null(VtexRules.NormalizeDocument("00000000000000"));
        Assert.Null(VtexRules.NormalizeDocument("123"));
        Assert.Null(VtexRules.NormalizeDocument(null));
    }

    [Fact]
    public void Marketplace_prefix_is_case_insensitive_and_orders_are_kept()
    {
        Assert.True(VtexRules.IsMarketplaceOrder("MZN-1"));
        Assert.True(VtexRules.IsMarketplaceOrder("mzn-9"));
        Assert.True(VtexRules.IsMarketplaceOrder("CTR1"));
        Assert.False(VtexRules.IsMarketplaceOrder("v123"));
        Assert.False(VtexRules.BelongsToStore("MGZ-1", "loja.com", null));
        Assert.True(VtexRules.BelongsToStore("v123", "Loja.com", "loja.com"));
        Assert.False(VtexRules.BelongsToStore("v123", "outra.com", "loja.com"));
    }

    [Fact]
    public void Hostname_strips_scheme_and_slash()
    {
        Assert.Equal("loja.com.br", VtexRules.NormalizeHostname(" https://Loja.com.br/ "));
        Assert.Null(VtexRules.NormalizeHostname("  "));
    }

    [Fact]
    public void Sao_Paulo_day_bounds_match_js_iso()
    {
        var (from, to) = AccountTime.DayBounds("America/Sao_Paulo", "2026-11-27");
        Assert.Equal("2026-11-27T03:00:00.000Z", AccountTime.ToJsIso(from));
        Assert.Equal("2026-11-28T02:59:59.999Z", AccountTime.ToJsIso(to));
        Assert.Equal(12, AccountTime.LocalHour(DateTime.Parse("2026-11-27T15:30:00Z").ToUniversalTime(), "America/Sao_Paulo"));
        var local = AccountTime.LocalDate(DateTime.Parse("2026-11-27T02:30:00Z").ToUniversalTime(), "America/Sao_Paulo");
        Assert.Equal(new DateTime(2026, 11, 26), local!.Value.Date);
    }

    [Fact]
    public void Vtex_completion_follows_the_two_day_rule()
    {
        var now = new DateTime(2026, 11, 30, 0, 9, 0, DateTimeKind.Utc);
        Assert.Equal("partial", AccountTime.VtexCompletionStatus("2026-11-30", now));
        Assert.Equal("partial", AccountTime.VtexCompletionStatus("2026-11-29", now));
        Assert.Equal("complete", AccountTime.VtexCompletionStatus("2026-11-29", now.AddMinutes(2)));
        Assert.Equal("complete", AccountTime.VtexCompletionStatus("2026-11-28", now));
    }

    [Fact]
    public void List_path_uses_page_size_and_zoned_filter()
    {
        var (from, to) = AccountTime.DayBounds("America/Sao_Paulo", "2026-11-27");
        var path = VtexListQuery.OrdersPath(1, VtexListQuery.PageSize, from, to);
        Assert.Contains("per_page=100", path, StringComparison.Ordinal);
        Assert.Contains("orderBy=creationDate%2Casc", path, StringComparison.Ordinal);
        Assert.Contains("2026-11-27T03%3A00%3A00.000Z", path, StringComparison.Ordinal);
        Assert.Contains("2026-11-28T02%3A59%3A59.999Z", path, StringComparison.Ordinal);
    }

    [Fact]
    public void Storefront_slug_drops_the_p_segment()
    {
        Assert.Equal("camisa-azul", VtexRules.StorefrontSlug("https://loja.com/camisa-azul/p"));
        Assert.Equal("camisa", VtexRules.StorefrontSlug("/camisa/p"));
        Assert.Null(VtexRules.StorefrontSlug("/p"));
    }

    [Fact]
    public void Classification_prefers_platform_without_lookback()
    {
        var first = Order("a", new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), "123", true);
        var second = Order("b", new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc), "123", false);
        var classified = CustomerClassification.Classify([second, first], [], null);
        Assert.Equal(["a", "b"], classified.Select(order => order.ExternalOrderId).ToArray());
        Assert.Equal("new", classified[0].CustomerOrderType);
        Assert.Equal("returning", classified[1].CustomerOrderType);
    }

    [Fact]
    public void Classification_uses_lookback_over_platform()
    {
        var ordered = new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc);
        var current = Order("now", ordered, "123", true);
        var prior = new PriorOrder("old", "123", ordered.AddMonths(-13));
        var classified = CustomerClassification.Classify([current], [prior], 12);
        Assert.Equal("new", classified[0].CustomerOrderType);

        var recent = CustomerClassification.Classify(
            [current],
            [new PriorOrder("old", "123", ordered.AddMonths(-1))],
            12);
        Assert.Equal("returning", recent[0].CustomerOrderType);
    }

    [Fact]
    public void Order_without_document_stays_unclassified()
    {
        var order = Order("a", DateTime.UnixEpoch, null, null);
        var classified = CustomerClassification.Classify([order], [], null);
        Assert.Null(classified[0].CustomerOrderType);
        Assert.Null(classified[0].IsFirstCustomerOrder);
    }

    [Fact]
    public void Discount_splits_catalog_coupon_and_ignores_shipping()
    {
        using var document = JsonDocument.Parse("""
            {
              "items": [{
                "quantity": 2,
                "listPrice": 10000,
                "price": 8000,
                "priceTags": [
                  { "name": "discount@price-abc", "identifier": "rate1", "value": -500 },
                  { "name": "discount@shipping-abc", "identifier": "ship", "value": -300 },
                  { "name": "discount@price-pix", "identifier": "pix", "value": -200 }
                ]
              }],
              "ratesAndBenefitsData": {
                "rateAndBenefitsIdentifiers": [
                  { "id": "rate1", "matchedParameters": { "couponCode@Marketing": "OFF10" } }
                ]
              }
            }
            """);
        var split = VtexDiscount.Split(document.RootElement, "EXTRA");
        Assert.Equal(40m, split.CatalogMarkdown);
        Assert.Equal(2m, split.OtherPromos);
        Assert.Equal(2, split.Coupons!.Count);
        var extra = split.Coupons.Single(coupon => coupon.Code == "EXTRA");
        Assert.Null(extra.DiscountAmount);
        var off = split.Coupons.Single(coupon => coupon.Code == "OFF10");
        Assert.Equal(5m, off.DiscountAmount);
        Assert.Equal(160m, off.DiscountBaseAmount);
    }

    [Fact]
    public void Mapper_keeps_marketplace_order_and_money()
    {
        using var document = JsonDocument.Parse("""
            {
              "orderId": "MZN-10",
              "sequence": "10",
              "status": "invoiced",
              "value": 15000,
              "creationDate": "2026-11-27T15:00:00.000Z",
              "hostname": "loja.com.br",
              "salesChannel": "1",
              "currencyCode": "BRL",
              "clientProfileData": { "userProfileId": "abc", "firstName": "Ana", "document": "123.456.789-01" },
              "items": [{ "id": "9", "name": "Camisa", "quantity": 1, "price": 15000, "sellingPrice": 15000 }],
              "totalizers": [{ "id": "Items", "value": 15000 }]
            }
            """);
        var order = VtexOrderMapper.Map(
            document.RootElement,
            new Dictionary<string, JsonElement>(),
            new Dictionary<string, string>(),
            new Dictionary<string, string> { ["1"] = "Principal" });
        Assert.NotNull(order);
        Assert.Equal("MZN-10", order!.ExternalOrderId);
        Assert.Equal(150m, order.TotalValue);
        Assert.Equal(150m, order.ItemsTotal);
        Assert.Equal("Principal", order.SalesChannelName);
        Assert.Equal("profile:abc", order.CustomerKey);
        Assert.Equal("Ana", order.CustomerName);
        Assert.Equal("123.456.789-01", order.CustomerDocument);
    }

    [Fact]
    public async Task Page_31_splits_the_window()
    {
        var (from, to) = AccountTime.DayBounds("America/Sao_Paulo", "2026-11-27");
        var full = "creationDate:[" + AccountTime.ToJsIso(from) + " TO " + AccountTime.ToJsIso(to) + "]";
        var transport = new ScriptedVtexTransport
        {
            Respond = path =>
            {
                var filter = QueryValue(path, "f_creationDate");
                if (filter == full)
                    return """{"list":[],"paging":{"pages":31}}""";
                var id = "ord-" + QueryValue(path, "page") + "-" + filter!.GetHashCode().ToString();
                return "{\"list\":[{\"orderId\":\"" + id + "\"}],\"paging\":{\"pages\":1}}";
            },
        };

        var listing = await VtexOrderFetcher.CollectOrderIdsAsync(transport, from, to, CancellationToken.None);
        var ids = listing.Ids;
        Assert.True(transport.Paths.Count >= 3);
        Assert.DoesNotContain(transport.Paths, path => QueryValue(path, "page") == "31");
        Assert.Equal(2, ids.Distinct().Count());
    }

    [Fact]
    public async Task Indivisible_window_comes_back_as_partial()
    {
        // Toda janela reporta 31 páginas, então a divisão desce até o mínimo de 1 s
        // e ainda estoura o limite: o dia não pode ser dado como completo.
        var from = new DateTime(2026, 11, 29, 3, 0, 0, DateTimeKind.Utc);
        var to = from.AddMilliseconds(1500);
        var transport = new ScriptedVtexTransport
        {
            Respond = path => "{\"list\":[{\"orderId\":\"ord-" + QueryValue(path, "page") + "\"}],\"paging\":{\"pages\":31}}",
        };

        var listing = await VtexOrderFetcher.CollectOrderIdsAsync(transport, from, to, CancellationToken.None);

        Assert.NotNull(listing.Truncation);
        Assert.Contains("não foram coletados", listing.Truncation);
        Assert.NotEmpty(listing.Ids);
    }

    [Fact]
    public async Task Window_inside_the_page_limit_is_not_partial()
    {
        var (from, to) = AccountTime.DayBounds("America/Sao_Paulo", "2026-11-24");
        var transport = new ScriptedVtexTransport
        {
            Respond = _ => """{"list":[{"orderId":"ord-1"}],"paging":{"pages":1}}""",
        };

        var listing = await VtexOrderFetcher.CollectOrderIdsAsync(transport, from, to, CancellationToken.None);

        Assert.Null(listing.Truncation);
        Assert.Equal(["ord-1"], listing.Ids);
    }

    [Fact]
    public void Base_url_follows_environment()
    {
        Assert.Equal("https://loja.vtexcommercestable.com.br", VtexEndpoints.BaseUrl(" Loja ", "br"));
        Assert.Equal("https://loja.myvtex.com", VtexEndpoints.BaseUrl("loja", "global"));
    }

    private static EcommerceOrder Order(string id, DateTime orderedAt, string? document, bool? platformFirst)
    {
        return new EcommerceOrder
        {
            ExternalOrderId = id,
            OrderedAt = orderedAt,
            CustomerDocument = document,
            PlatformFirstOrder = platformFirst,
            Items = [],
        };
    }

    private static string? QueryValue(string path, string key)
    {
        var query = path.Split('?', 2)[1];
        foreach (var part in query.Split('&'))
        {
            var eq = part.IndexOf('=');
            if (eq <= 0 || part[..eq] != key)
                continue;
            return Uri.UnescapeDataString(part[(eq + 1)..].Replace("+", " ", StringComparison.Ordinal));
        }
        return null;
    }

    private sealed class ScriptedVtexTransport : IVtexTransport
    {
        public List<string> Paths { get; } = [];
        public required Func<string, string> Respond { get; init; }

        public Task<JsonElement> GetAsync(string path, CancellationToken cancellationToken)
            => GetAsync(path, static element => element.Clone(), cancellationToken);

        public Task<T> GetAsync<T>(string path, Func<JsonElement, T> project, CancellationToken cancellationToken)
        {
            lock (Paths)
                Paths.Add(path);
            using var document = JsonDocument.Parse(Respond(path));
            return Task.FromResult(project(document.RootElement));
        }

        public Task<JsonElement?> TryGetOnceAsync(string path, TimeSpan timeout, CancellationToken cancellationToken)
            => Task.FromResult<JsonElement?>(null);
    }
}
