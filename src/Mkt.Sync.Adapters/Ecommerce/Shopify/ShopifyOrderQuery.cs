namespace Mkt.Sync.Adapters.Ecommerce.Shopify;

internal static class ShopifyOrderQuery
{
    /// <summary>
    /// Campos de um item. O bloco de produto vem uma vez só, em <c>lineItems.product</c>.
    /// Antes ele vinha também aninhado em <c>variant.product</c>, cada um com
    /// <c>collections(first: 5)</c>, quase dobrando o custo por item — e era isso que
    /// forçava o pageSize baixo. O mapper lê <c>variant.product ?? line.product</c>:
    /// a expressão é a mesma, o primeiro operando é que passa a ser sempre nulo.
    /// </summary>
    private const string LineItemFields = """
        id
        name
        title
        sku
        vendor
        quantity
        currentQuantity
        requiresShipping
        taxable
        originalUnitPriceSet { shopMoney { amount currencyCode } }
        discountedUnitPriceSet { shopMoney { amount currencyCode } }
        originalTotalSet { shopMoney { amount currencyCode } }
        discountedTotalSet { shopMoney { amount currencyCode } }
        totalDiscountSet { shopMoney { amount currencyCode } }
        variant {
          id
          legacyResourceId
          sku
          barcode
          title
          displayName
          image { url }
        }
        product {
          id
          legacyResourceId
          handle
          title
          vendor
          productType
          tags
          featuredImage { url }
          collections(first: 5) { nodes { id legacyResourceId handle title } }
        }
        image { url }
        """;

    public const string Orders = $$"""
        query AdminOrders($cursor: String, $query: String!, $pageSize: Int!) {
          orders(first: $pageSize, after: $cursor, sortKey: CREATED_AT, query: $query) {
            pageInfo { hasNextPage endCursor }
            nodes {
              id
              legacyResourceId
              name
              confirmationNumber
              sourceName
              sourceIdentifier
              createdAt
              processedAt
              updatedAt
              cancelledAt
              cancelReason
              closedAt
              displayFinancialStatus
              displayFulfillmentStatus
              currencyCode
              presentmentCurrencyCode
              email
              phone
              note
              tags
              discountCodes
              customAttributes { key value }
              localizationExtensions(first: 2) { nodes { key value } }
              localizedFields(first: 2) { nodes { key value } }
              customerJourneySummary {
                firstVisit { utmParameters { source medium campaign term content } }
                lastVisit { utmParameters { source medium campaign term content } }
              }
              currentSubtotalPriceSet { shopMoney { amount currencyCode } }
              currentTotalPriceSet { shopMoney { amount currencyCode } }
              currentTotalDiscountsSet { shopMoney { amount currencyCode } }
              currentTotalTaxSet { shopMoney { amount currencyCode } }
              totalShippingPriceSet { shopMoney { amount currencyCode } }
              totalReceivedSet { shopMoney { amount currencyCode } }
              totalRefundedSet { shopMoney { amount currencyCode } }
              subtotalPriceSet { shopMoney { amount currencyCode } }
              totalPriceSet { shopMoney { amount currencyCode } }
              totalDiscountsSet { shopMoney { amount currencyCode } }
              totalTaxSet { shopMoney { amount currencyCode } }
              customer {
                id
                legacyResourceId
                email
                firstName
                lastName
                phone
                tags
                defaultAddress { company countryCodeV2 }
                metafield(namespace: "custom", key: "document") { value }
                numberOfOrders
                orders(first: 1, sortKey: CREATED_AT) { nodes { id createdAt } }
              }
              shippingAddress {
                name
                firstName
                lastName
                company
                address1
                address2
                phone
                zip
                city
                provinceCode
                province
                countryCodeV2
                country
              }
              billingAddress { name phone zip city provinceCode country }
              fulfillments(first: 5) {
                createdAt
                deliveredAt
                estimatedDeliveryAt
                status
                trackingInfo { number url company }
              }
              transactions(first: 10) {
                gateway
                status
                kind
                processedAt
                paymentDetails { ... on CardPaymentDetails { company wallet } }
              }
              paymentGatewayNames
              lineItems(first: 50) {
                pageInfo { hasNextPage endCursor }
                nodes {
                  {{LineItemFields}}
                }
              }
              refunds { createdAt totalRefundedSet { shopMoney { amount currencyCode } } }
            }
          }
        }
        """;

    /// <summary>
    /// Resto dos itens de um pedido com mais de 50 linhas. Antes a query pedia
    /// <c>pageInfo</c> e ninguém lia: o pedido era truncado em silêncio.
    /// </summary>
    public const string OrderLineItems = $$"""
        query AdminOrderLineItems($id: ID!, $cursor: String, $pageSize: Int!) {
          order(id: $id) {
            id
            lineItems(first: $pageSize, after: $cursor) {
              pageInfo { hasNextPage endCursor }
              nodes {
                {{LineItemFields}}
              }
            }
          }
        }
        """;
}
