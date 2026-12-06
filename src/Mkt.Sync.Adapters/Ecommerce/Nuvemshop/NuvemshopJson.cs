using System.Globalization;
using System.Text.Json;

namespace Mkt.Sync.Adapters.Ecommerce.Nuvemshop;

internal static class NuvemshopJson
{
    public static JsonElement? Child(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object)
            return null;
        if (!element.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null)
            return null;
        return value;
    }

    public static JsonElement? Object(JsonElement element, string name)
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
            var text = value.GetString()?.Trim();
            if (!string.IsNullOrEmpty(text)
                && decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
                return parsed;
        }

        return null;
    }

    public static int AsInt(decimal? number)
    {
        if (number is null)
            return 0;
        return (int)Math.Round(number.Value, MidpointRounding.AwayFromZero);
    }

    public static string? FirstString(JsonElement element, params string[] names)
    {
        foreach (var name in names)
        {
            var text = AsString(Child(element, name));
            if (text is not null)
                return text;
        }

        return null;
    }

    public static IEnumerable<JsonElement> Rows(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Array)
            yield break;
        foreach (var item in body.EnumerateArray())
            yield return item;
    }

    public static string? Timestamp(JsonElement element, string name)
    {
        var child = Child(element, name);
        if (child is null)
            return null;
        if (child.Value.ValueKind == JsonValueKind.String)
            return AsString(child);
        if (child.Value.ValueKind == JsonValueKind.Object)
            return AsString(Child(child.Value, "date"));
        return null;
    }
}
