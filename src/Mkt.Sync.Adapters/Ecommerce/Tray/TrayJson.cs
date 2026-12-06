using System.Globalization;
using System.Text.Json;
using Mkt.Sync.Core.Ecommerce;

namespace Mkt.Sync.Adapters.Ecommerce.Tray;

internal static class TrayJson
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
                return TrayRules.BlankToNull(value.GetString());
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
            return TrayRules.ParseDecimal(value.GetString());
        return null;
    }

    public static string? FirstString(JsonElement element, params string[] names)
    {
        if (element.ValueKind != JsonValueKind.Object)
            return null;
        foreach (var name in names)
        {
            var text = AsString(Child(element, name));
            if (text is not null)
                return text;
        }

        return null;
    }

    public static int? PagingTotal(JsonElement body)
    {
        var paging = Object(body, "paging");
        if (paging is not { } page)
            return null;
        var total = Child(page, "total");
        if (total is not { } value || value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var count))
            return null;
        return count;
    }

    public static JsonElement? OrderNode(JsonElement body)
    {
        var order = Object(body, "Order");
        if (order is not null)
            return order;
        return body.ValueKind == JsonValueKind.Object ? body : null;
    }

    public static IEnumerable<JsonElement> Unwrap(JsonElement element, string listName, string itemName)
    {
        var list = Child(element, listName);
        if (list is not { } items || items.ValueKind != JsonValueKind.Array)
            yield break;

        foreach (var entry in items.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object)
                continue;
            if (entry.TryGetProperty(itemName, out var inner) && inner.ValueKind == JsonValueKind.Object)
                yield return inner;
            else
                yield return entry;
        }
    }

    public static IEnumerable<JsonElement> Array(JsonElement element, string name)
    {
        var list = Child(element, name);
        if (list is not { } items || items.ValueKind != JsonValueKind.Array)
            yield break;
        foreach (var entry in items.EnumerateArray())
        {
            if (entry.ValueKind == JsonValueKind.Object)
                yield return entry;
        }
    }
}
