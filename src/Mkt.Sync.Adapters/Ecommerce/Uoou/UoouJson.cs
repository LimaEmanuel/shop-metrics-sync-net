using System.Globalization;
using System.Text.Json;

namespace Mkt.Sync.Adapters.Ecommerce.Uoou;

internal readonly record struct UoouPage(int? Page, int? Limit, int? Pages, int? Total);

internal static class UoouJson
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

    public static int? AsTruncatedInt(JsonElement? element)
    {
        var number = AsDecimal(element);
        if (number is null)
            return null;
        return (int)Math.Truncate(number.Value);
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

    public static (List<JsonElement> Items, UoouPage Page) UnwrapList(JsonElement body, string? key)
    {
        JsonElement? envelope = null;
        if (body.ValueKind == JsonValueKind.Object && key is not null && Object(body, key) is { } named)
            envelope = named;
        else if (body.ValueKind == JsonValueKind.Object)
            envelope = body;
        else if (body.ValueKind == JsonValueKind.Array)
            return (body.EnumerateArray().ToList(), default);

        if (envelope is null)
            return ([], default);

        var items = Array(Child(envelope, "items")).ToList();
        return (items, new UoouPage(
            AsTruncatedInt(Child(envelope, "page")),
            AsTruncatedInt(Child(envelope, "limit")),
            AsTruncatedInt(Child(envelope, "pages")),
            AsTruncatedInt(Child(envelope, "total"))));
    }
}
