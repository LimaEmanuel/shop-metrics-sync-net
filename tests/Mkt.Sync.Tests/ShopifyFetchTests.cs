using System.Text.Json;
using Mkt.Sync.Adapters.Ecommerce.Shopify;
using Mkt.Sync.Core.Ecommerce;
using Xunit;

namespace Mkt.Sync.Tests;

public class ShopifyFetchTests
{
    [Fact]
    public void Page_size_grows_back_only_to_the_starting_value()
    {
        var size = ShopifyRules.SmallerPageSize(ShopifyRules.OrdersPageSize);
        var steps = 0;
        while (size < ShopifyRules.OrdersPageSize && steps++ < 50)
            size = ShopifyRules.LargerPageSize(size);

        Assert.Equal(ShopifyRules.OrdersPageSize, size);
        Assert.Equal(ShopifyRules.OrdersPageSize, ShopifyRules.LargerPageSize(ShopifyRules.OrdersPageSize));
    }

    [Fact]
    public void Page_size_always_moves_when_it_grows()
    {
        for (var size = ShopifyRules.MinPageSize; size < ShopifyRules.OrdersPageSize; size++)
            Assert.True(ShopifyRules.LargerPageSize(size) > size);
    }

    [Fact]
    public void Budget_waits_only_when_the_bucket_is_short()
    {
        Assert.Equal(TimeSpan.Zero, ShopifyRules.BudgetWait(available: 500, restoreRate: 50, needed: 120));
        var wait = ShopifyRules.BudgetWait(available: 20, restoreRate: 50, needed: 120);
        Assert.InRange(wait.TotalSeconds, 1.9, 2.1);
        Assert.True(ShopifyRules.BudgetWait(available: 0, restoreRate: 1, needed: 1000) <= TimeSpan.FromSeconds(10));
        Assert.Equal(TimeSpan.FromSeconds(1), ShopifyRules.BudgetWait(available: 0, restoreRate: 0, needed: 10));
    }

    /// <summary>
    /// O bloco de produto saiu de <c>variant.product</c> e ficou só em
    /// <c>lineItems.product</c>. Um item sem variante tem que continuar com produto,
    /// coleções, slug e imagem.
    /// </summary>
    [Fact]
    public void Line_without_variant_keeps_product_and_collections()
    {
        var order = Map("""
        {
          "id": "gid://shopify/Order/1",
          "legacyResourceId": "1",
          "createdAt": "2026-11-27T12:00:00Z",
          "lineItems": {
            "pageInfo": { "hasNextPage": false },
            "nodes": [{
              "id": "gid://shopify/LineItem/9",
              "title": "Camiseta",
              "sku": "CAM-1",
              "quantity": 2,
              "product": {
                "id": "gid://shopify/Product/77",
                "legacyResourceId": "77",
                "handle": "camiseta",
                "title": "Camiseta",
                "vendor": "Marca",
                "featuredImage": { "url": "https://cdn/x.png" },
                "collections": { "nodes": [{ "id": "gid://shopify/Collection/5", "handle": "verao", "title": "Verão" }] }
              }
            }]
          }
        }
        """);

        var product = Assert.Single(order.Items).Product;
        Assert.NotNull(product);
        Assert.Equal("77", product!.ExternalProductId);
        Assert.Equal("camiseta", product.StorefrontSlug);
        Assert.Equal("https://cdn/x.png", product.ImageUrl);
        Assert.Single(product.Collections);
    }

    [Fact]
    public void Extra_line_items_land_after_the_first_page()
    {
        using var document = JsonDocument.Parse("""
        { "id": "gid://shopify/LineItem/10", "title": "Caneca", "sku": "CAN-1", "quantity": 1 }
        """);
        var extra = document.RootElement.Clone();

        var order = Map("""
        {
          "id": "gid://shopify/Order/2",
          "legacyResourceId": "2",
          "createdAt": "2026-11-27T12:00:00Z",
          "lineItems": {
            "pageInfo": { "hasNextPage": true, "endCursor": "abc" },
            "nodes": [{ "id": "gid://shopify/LineItem/9", "title": "Camiseta", "sku": "CAM-1", "quantity": 1 }]
          }
        }
        """, [extra]);

        Assert.Equal(2, order.Items.Count);
        Assert.Equal("CAM-1", order.Items[0].Sku);
        Assert.Equal("CAN-1", order.Items[1].Sku);
        Assert.Equal([0, 1], order.Items.Select(item => item.LineIndex));
    }

    private static EcommerceOrder Map(string json, IReadOnlyList<JsonElement>? extra = null)
    {
        using var document = JsonDocument.Parse(json);
        var order = ShopifyOrderMapper.Map(document.RootElement, extra);
        Assert.NotNull(order);
        return order!;
    }
}
