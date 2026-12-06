using System.Globalization;
using System.Text.Json;

namespace Mkt.Sync.Adapters.Ecommerce.Uappi;

internal static class UappiJson
{
    public static JsonElement? Child(JsonElement? element, string name)
    {
        if (element is null || element.Value.ValueKind != JsonValueKind.Object)
            return null;
        if (!element.Value.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null)
            return null;
        return value;
    }

    public static JsonElement? Object(JsonElement? element, string name)
    {
        var child = Child(element, name);
        return child is { } value && value.ValueKind == JsonValueKind.Object ? value : null;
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
            var text = value.GetString()?.Trim().Replace(',', '.');
            if (!string.IsNullOrEmpty(text)
                && decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
                return parsed;
        }

        return null;
    }

    public static int AsInt(JsonElement? element)
    {
        var number = AsDecimal(element);
        if (number is null)
            return 0;
        return (int)Math.Round(number.Value, MidpointRounding.AwayFromZero);
    }

    public static string? FirstString(JsonElement? element, params string[] names)
    {
        foreach (var name in names)
        {
            var text = AsString(Child(element, name));
            if (text is not null)
                return text;
        }

        return null;
    }

    public static decimal? FirstDecimal(JsonElement? element, params string[] names)
    {
        foreach (var name in names)
        {
            var number = AsDecimal(Child(element, name));
            if (number is not null)
                return number;
        }

        return null;
    }

    public static IEnumerable<JsonElement> Array(JsonElement? element)
    {
        if (element is null || element.Value.ValueKind != JsonValueKind.Array)
            yield break;
        foreach (var item in element.Value.EnumerateArray())
            yield return item;
    }

    public static IEnumerable<JsonElement> Objects(JsonElement? element, string name)
    {
        foreach (var item in Array(Child(element, name)))
        {
            if (item.ValueKind == JsonValueKind.Object)
                yield return item;
        }
    }
}
