namespace Mkt.Sync.Core.Ecommerce;

public sealed record EcommerceCategory(string ExternalCategoryId, string Name, string? Path);

public sealed record EcommerceCollection(string ExternalCollectionId, string Name);

public sealed record EcommerceProduct(
    string ExternalProductId,
    string? ExternalSkuId,
    string? Sku,
    string? RefId,
    string? Ean,
    string Name,
    string? Brand,
    string? ImageUrl,
    string? StorefrontSlug,
    IReadOnlyList<EcommerceCategory> Categories,
    IReadOnlyList<EcommerceCollection> Collections);

public sealed record EcommerceOrderItem(
    int LineIndex,
    string? ExternalItemId,
    string? ExternalProductId,
    string? ExternalSkuId,
    string? Sku,
    string? RefId,
    string? Ean,
    string Name,
    string? Brand,
    int Quantity,
    decimal? UnitPrice,
    decimal? ListPrice,
    decimal? SellingPrice,
    decimal? DiscountValue,
    decimal? TotalValue,
    string? WarehouseId,
    EcommerceProduct? Product);

public sealed record EcommerceCoupon(
    string Code,
    string Type,
    decimal? DiscountAmount,
    decimal? DiscountBaseAmount);

public sealed record EcommerceUtm(
    string? Source,
    string? Medium,
    string? Campaign,
    string? Term,
    string? Content);

public sealed record EcommerceOrder
{
    public required string ExternalOrderId { get; init; }
    public string? OrderNumber { get; init; }
    public string? Sequence { get; init; }
    public string? MarketplaceOrderId { get; init; }
    public string? Status { get; init; }
    public string? StatusDescription { get; init; }
    public string? Currency { get; init; }
    public required DateTime OrderedAt { get; init; }
    public DateTime? ApprovedAt { get; init; }
    public DateTime? InvoicedAt { get; init; }
    public DateTime? CancelledAt { get; init; }
    public DateTime? DeliveryEstimatedAt { get; init; }
    public int? DeliveryEstimateDays { get; init; }
    public string? DeliveryPostalCode { get; init; }
    public string? DeliveryCity { get; init; }
    public string? DeliveryState { get; init; }
    public string? DeliveryCountry { get; init; }
    public string? Hostname { get; init; }
    public string? SalesChannel { get; init; }
    public string? SalesChannelName { get; init; }
    public string? CustomerKey { get; init; }
    public string? CustomerExternalId { get; init; }
    public string? CustomerEmail { get; init; }
    public string? CustomerName { get; init; }
    public string? CustomerDocument { get; init; }
    public string? CustomerPhone { get; init; }
    public string? CustomerOrderType { get; init; }
    public bool? IsFirstCustomerOrder { get; init; }
    public bool? PlatformFirstOrder { get; init; }
    public DateTime? CustomerFirstOrderAt { get; init; }
    public int? CustomerOrdersCount { get; init; }
    public decimal? ItemsTotal { get; init; }
    public decimal? DiscountsTotal { get; init; }
    public decimal? CatalogMarkdownTotal { get; init; }
    public decimal? OtherPromoDiscountsTotal { get; init; }
    public decimal? ShippingTotal { get; init; }
    public decimal? TaxTotal { get; init; }
    public decimal? TotalValue { get; init; }
    public EcommerceUtm? Utm { get; init; }
    public string? PaymentMethod { get; init; }
    public IReadOnlyList<string>? MarketingTags { get; init; }
    public IReadOnlyList<EcommerceCoupon>? Coupons { get; init; }
    public required IReadOnlyList<EcommerceOrderItem> Items { get; init; }
}

public sealed record KnownCustomerDocument(DateTime? EarliestOrderedAt, DateTime? PlatformFirstAt);

public sealed record PriorOrder(string ExternalOrderId, string? CustomerDocument, DateTime OrderedAt);
