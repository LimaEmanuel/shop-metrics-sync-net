using System.Text.Json;
using Mkt.Sync.Core.Ecommerce;

namespace Mkt.Sync.Adapters.Ecommerce.Vtex;

internal static class VtexDiscount
{
    public static (IReadOnlyList<EcommerceCoupon>? Coupons, decimal? CatalogMarkdown, decimal? OtherPromos) Split(
        JsonElement detail,
        string? marketingCoupon)
    {
        var items = VtexJson.Child(detail, "items");
        var ratesRoot = VtexJson.Child(detail, "ratesAndBenefitsData");
        var rates = ratesRoot is null ? null : VtexJson.Child(ratesRoot.Value, "rateAndBenefitsIdentifiers");
        var couponCodeByRateId = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var rate in VtexJson.Array(rates))
        {
            if (!VtexJson.IsObject(rate))
                continue;
            var id = VtexJson.AsString(VtexJson.Child(rate, "id"));
            var code = CouponCodeOf(rate);
            if (id is not null && code is not null)
                couponCodeByRateId[id] = code;
        }

        var marketing = string.IsNullOrWhiteSpace(marketingCoupon) ? null : marketingCoupon.Trim();
        if (items is null || items.Value.ValueKind != JsonValueKind.Array)
        {
            IReadOnlyList<EcommerceCoupon>? only = marketing is null
                ? null
                : [new EcommerceCoupon(marketing, "code", null, null)];
            return (only, null, null);
        }

        decimal catalogCents = 0;
        var sawPrice = false;
        decimal otherCents = 0;
        var couponCents = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        var couponBaseCents = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);

        foreach (var rawItem in VtexJson.Array(items))
        {
            if (!VtexJson.IsObject(rawItem))
                continue;
            var qty = VtexJson.AsDecimal(VtexJson.Child(rawItem, "quantity")) ?? 0;
            var list = VtexJson.AsDecimal(VtexJson.Child(rawItem, "listPrice"));
            var price = VtexJson.AsDecimal(VtexJson.Child(rawItem, "price"));
            if (list is not null && price is not null && qty > 0)
            {
                sawPrice = true;
                catalogCents += Math.Max(list.Value - price.Value, 0) * qty;
            }

            var couponRatesOnItem = new HashSet<string>(StringComparer.Ordinal);
            foreach (var rawTag in VtexJson.Array(VtexJson.Child(rawItem, "priceTags")))
            {
                if (!VtexJson.IsObject(rawTag))
                    continue;
                var name = VtexJson.AsString(VtexJson.Child(rawTag, "name"))?.ToLowerInvariant() ?? "";
                if (name.StartsWith("discount@shipping", StringComparison.Ordinal))
                    continue;
                var identifier = VtexJson.AsString(VtexJson.Child(rawTag, "identifier"));
                var value = Math.Abs(VtexJson.AsDecimal(VtexJson.Child(rawTag, "value")) ?? 0);
                if (identifier is not null && couponCodeByRateId.TryGetValue(identifier, out var couponCode))
                {
                    var key = couponCode.ToLowerInvariant();
                    couponCents[key] = (couponCents.TryGetValue(key, out var current) ? current : 0) + value;
                    couponRatesOnItem.Add(identifier);
                    continue;
                }
                if (name.Contains("discount", StringComparison.Ordinal))
                    otherCents += value;
            }

            if (price is not null && qty > 0)
            {
                foreach (var rateId in couponRatesOnItem)
                {
                    if (!couponCodeByRateId.TryGetValue(rateId, out var code))
                        continue;
                    var key = code.ToLowerInvariant();
                    couponBaseCents[key] = (couponBaseCents.TryGetValue(key, out var current) ? current : 0) + price.Value * qty;
                }
            }
        }

        var codes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (marketing is not null)
            codes[marketing.ToLowerInvariant()] = marketing;
        foreach (var code in couponCodeByRateId.Values)
        {
            var key = code.ToLowerInvariant();
            if (!codes.ContainsKey(key))
                codes[key] = code;
        }

        var rateKeys = new HashSet<string>(couponCodeByRateId.Values.Select(static code => code.ToLowerInvariant()), StringComparer.Ordinal);
        var coupons = codes.Select(entry =>
        {
            var identified = couponCents.ContainsKey(entry.Key) || rateKeys.Contains(entry.Key);
            return new EcommerceCoupon(
                entry.Value,
                "code",
                identified ? VtexJson.MoneyFromCents(couponCents.TryGetValue(entry.Key, out var cents) ? cents : 0) : null,
                identified ? VtexJson.MoneyFromCents(couponBaseCents.TryGetValue(entry.Key, out var basis) ? basis : 0) : null);
        }).ToList();

        return (
            coupons.Count > 0 ? coupons : null,
            sawPrice ? VtexJson.MoneyFromCents(catalogCents) : null,
            VtexJson.MoneyFromCents(otherCents));
    }

    private static string? CouponCodeOf(JsonElement rate)
    {
        var parameters = VtexJson.Child(rate, "matchedParameters");
        if (parameters is null)
            return null;
        var raw = VtexJson.AsString(VtexJson.Child(parameters.Value, "couponCode@Marketing"));
        return string.IsNullOrEmpty(raw) ? null : raw;
    }
}
