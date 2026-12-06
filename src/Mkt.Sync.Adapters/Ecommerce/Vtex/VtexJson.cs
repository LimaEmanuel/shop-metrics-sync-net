using System.Globalization;
using System.Text.Json;

namespace Mkt.Sync.Adapters.Ecommerce.Vtex;

internal static class VtexJson
{
    public static JsonElement? Child(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object)
            return null;
        if (!element.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null)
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

    public static string? Pick(JsonElement element, params string[] names)
    {
        foreach (var name in names)
        {
            var parsed = AsString(Child(element, name));
            if (parsed is not null)
                return parsed;
        }
        return null;
    }

    public static string? Pick(JsonElement? element, params string[] names)
    {
        return element is null ? null : Pick(element.Value, names);
    }

    public static decimal? CentsToAmount(JsonElement? element)
    {
        var cents = AsDecimal(element);
        return cents is null ? null : cents.Value / 100m;
    }

    public static decimal MoneyFromCents(decimal cents)
    {
        return decimal.Round(cents, 0, MidpointRounding.AwayFromZero) / 100m;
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

    public static bool IsObject(JsonElement element) => element.ValueKind == JsonValueKind.Object;
}
