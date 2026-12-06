using System.Globalization;
using System.Text.Json;

namespace Mkt.Sync.Adapters.Ecommerce.Shopify;

internal static class ShopifyJson
{
    public static JsonElement? Child(JsonElement? element, string name)
    {
        if (element is null || element.Value.ValueKind != JsonValueKind.Object)
            return null;
        if (!element.Value.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null)
            return null;
        return value;
    }

    public static string? AsString(JsonElement? element)
    {
        if (element is null)
            return null;
        var value = element.Value;
        switch (value.ValueKind)
        {
            case JsonValueKind.String:
                var text = value.GetString()?.Trim();
                return string.IsNullOrEmpty(text) ? null : text;
            case JsonValueKind.Number:
                if (value.TryGetInt64(out var integer))
                    return integer.ToString(CultureInfo.InvariantCulture);
                if (value.TryGetDecimal(out var number))
                    return number.ToString(CultureInfo.InvariantCulture);
                return null;
            case JsonValueKind.True:
                return "true";
            case JsonValueKind.False:
                return "false";
            default:
                return null;
        }
    }

    public static decimal? AsDecimal(JsonElement? element)
    {
        if (element is null)
            return null;
        var value = element.Value;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var number))
            return number;
        if (value.ValueKind == JsonValueKind.String)
        {
            var text = value.GetString()?.Trim();
            if (!string.IsNullOrEmpty(text)
                && decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
                return parsed;
        }

        return null;
    }

    public static DateTime? ParseDate(JsonElement? element)
    {
        var text = AsString(element);
        if (text is null)
            return null;
        if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed))
            return parsed.UtcDateTime;
        return null;
    }

    public static IEnumerable<JsonElement> Array(JsonElement? element)
    {
        if (element is null || element.Value.ValueKind != JsonValueKind.Array)
            yield break;
        foreach (var item in element.Value.EnumerateArray())
            yield return item;
    }

    public static IEnumerable<JsonElement> Nodes(JsonElement? element)
    {
        if (element is null)
            yield break;
        if (element.Value.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.Value.EnumerateArray())
                yield return item;
            yield break;
        }

        foreach (var item in Array(Child(element, "nodes")))
            yield return item;
    }

    public static string? First(params string?[] values)
    {
        foreach (var value in values)
        {
            if (!string.IsNullOrWhiteSpace(value))
                return value.Trim();
        }

        return null;
    }
}
