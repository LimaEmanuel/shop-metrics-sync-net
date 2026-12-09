using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Mkt.Sync.Core.Ga4;

/// <summary>
/// Regras puras da coleta GA4 diária. Espelha ga4-sync.ts e google.ts, e a
/// repartição do script da Lojas Torra quando a Data API agrupa linhas em (other).
/// </summary>
public static partial class Ga4Rules
{
    /// <summary>O nome da plataforma no banco.</summary>
    public const string Platform = "ga4";

    public const int RangeDays = 7;
    public const int RequestConcurrency = 8;
    public const int PageSize = 100_000;
    public const int MaxRows = 250_000;
    public const int MaxPrefixLength = 4;
    public const int MaxDepth = 12;
    public const int InsertChunk = 500;
    public const int DailyHour = -1;
    public const int MaxAttempts = 6;

    public static readonly TimeSpan TokenLifetime = TimeSpan.FromMinutes(40);
    public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(120);
    public static readonly TimeSpan QuotaPause = TimeSpan.FromSeconds(30);

    public static readonly IReadOnlyList<string> Alphabet =
        "0123456789abcdefghijklmnopqrstuvwxyz".Select(character => character.ToString()).ToArray();

    private static readonly HashSet<string> AlphabetSet = new(Alphabet, StringComparer.Ordinal);

    public static IReadOnlyList<string> Dimensions(Ga4ReportKind kind) => kind switch
    {
        Ga4ReportKind.Source => ["date", "streamId", "streamName", "sessionSourceMedium"],
        Ga4ReportKind.Events => ["date", "streamId", "streamName", "sessionSourceMedium", "eventName"],
        Ga4ReportKind.Transactions => ["date", "transactionId", "streamId", "streamName", "sessionSourceMedium", "sessionCampaignName"],
        Ga4ReportKind.Items => ["date", "transactionId", "streamId", "streamName", "itemId"],
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    public static IReadOnlyList<string> Metrics(Ga4ReportKind kind) => kind switch
    {
        Ga4ReportKind.Source => ["sessions", "engagedSessions", "totalUsers"],
        Ga4ReportKind.Events => ["eventCount"],
        Ga4ReportKind.Transactions => ["purchaseRevenue"],
        Ga4ReportKind.Items => ["itemRevenue"],
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    public static string HighCardinalityDimension(Ga4ReportKind kind)
        => kind is Ga4ReportKind.Transactions or Ga4ReportKind.Items ? "transactionId" : "sessionSourceMedium";

    public static string ListMetric(Ga4ReportKind kind) => kind switch
    {
        Ga4ReportKind.Source => "sessions",
        Ga4ReportKind.Events => "eventCount",
        Ga4ReportKind.Transactions => "purchaseRevenue",
        Ga4ReportKind.Items => "itemRevenue",
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    public static IReadOnlyList<string> ExcludeUtcToday(IReadOnlyList<string> days, DateOnly utcToday)
        => days.Where(day => day != utcToday.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).ToArray();

    /// <summary>Blocos de dias consecutivos, cada um com até <paramref name="size"/> dias.</summary>
    public static IReadOnlyList<IReadOnlyList<string>> ConsecutiveChunks(IReadOnlyList<string> days, int size)
    {
        var chunks = new List<IReadOnlyList<string>>();
        var current = new List<string>();
        DateOnly? previous = null;
        foreach (var day in days)
        {
            var date = DateOnly.ParseExact(day, "yyyy-MM-dd", CultureInfo.InvariantCulture);
            var contiguous = previous is not null && date.DayNumber - previous.Value.DayNumber == 1;
            if (current.Count > 0 && (!contiguous || current.Count >= size))
            {
                chunks.Add(current);
                current = [];
            }

            current.Add(day);
            previous = date;
        }

        if (current.Count > 0)
            chunks.Add(current);
        return chunks;
    }

    public static string? ParseGa4Date(string? raw)
    {
        var value = raw?.Trim() ?? "";
        if (value.Length == 8 && value.All(char.IsDigit))
            return value[..4] + "-" + value[4..6] + "-" + value[6..8];
        if (value.Length >= 10 && value[4] == '-' && value[7] == '-')
            return value[..10];
        return value.Length == 0 ? null : value;
    }

    public static Ga4SourceMedium SplitSourceMedium(string? rawValue)
    {
        var value = string.IsNullOrWhiteSpace(rawValue) ? "(not set) / (not set)" : rawValue.Trim();
        const string separator = " / ";
        var index = value.IndexOf(separator, StringComparison.Ordinal);
        if (index < 0)
            return new Ga4SourceMedium(value, "(not set)", value);

        var source = value[..index].Trim();
        var medium = value[(index + separator.Length)..].Trim();
        return new Ga4SourceMedium(
            source.Length == 0 ? "(not set)" : source,
            medium.Length == 0 ? "(not set)" : medium,
            value);
    }

    public static string Campaign(string? raw)
    {
        var value = raw?.Trim() ?? "(not set)";
        return value == "(not set)" ? "" : value;
    }

    public static bool IsOther(string? value)
        => string.Equals(value?.Trim(), "(other)", StringComparison.Ordinal);

    public static bool IsNotSet(string? value)
        => string.Equals(value?.Trim(), "(not set)", StringComparison.OrdinalIgnoreCase);

    public static IReadOnlyList<string> ParseStringArray(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return [];

        try
        {
            if (JsonNode.Parse(raw) is not JsonArray node)
                return [];

            var values = new List<string>();
            foreach (var item in node)
            {
                if (item is JsonValue value
                    && value.TryGetValue<string>(out var text)
                    && !string.IsNullOrWhiteSpace(text))
                {
                    values.Add(text.Trim());
                }
            }

            return values;
        }
        catch (System.Text.Json.JsonException)
        {
            return [];
        }
    }

    public static bool ResponseIsIncomplete(
        bool dataLossFromOtherRow,
        bool sampled,
        IEnumerable<IReadOnlyList<string>> rows)
    {
        if (dataLossFromOtherRow || sampled)
            return true;

        foreach (var row in rows)
        {
            foreach (var value in row)
            {
                if (IsOther(value))
                    return true;
            }
        }

        return false;
    }

    public static bool QuotaIsLow(int? tokensPerHourRemaining, int? tokensPerDayRemaining)
        => tokensPerHourRemaining is int hour && hour <= 25
            || tokensPerDayRemaining is int day && day <= 100;

    public static bool Closes(decimal actual, decimal expected)
    {
        var tolerance = Math.Max(1m, Math.Abs(expected) * 0.005m);
        return Math.Abs(actual - expected) <= tolerance;
    }

    public static bool Closes(long actual, long expected)
        => Closes((decimal)actual, expected);

    public static long Count(string? raw)
    {
        if (!decimal.TryParse(raw, NumberStyles.Number, CultureInfo.InvariantCulture, out var value) || value <= 0)
            return 0;
        return (long)Math.Round(value, MidpointRounding.AwayFromZero);
    }

    public static decimal Revenue(string? raw)
    {
        if (!decimal.TryParse(raw, NumberStyles.Number, CultureInfo.InvariantCulture, out var value))
            return 0;
        return decimal.Round(value, 4, MidpointRounding.AwayFromZero);
    }

    public static string Fit(string value, int max, string field, string day)
    {
        if (value.Length <= max)
            return value;
        throw new InvalidOperationException($"{field} longo demais no dia {day}: {value.Length} caracteres.");
    }

    /// <summary>
    /// Transações e itens de uma conta com mais de um stream já saem fatiados.
    /// Origem e eventos começam no bloco inteiro.
    /// </summary>
    public static IReadOnlyList<IReadOnlyList<Ga4Extra>> OpeningSlices(Ga4ReportKind kind, IReadOnlyList<string> configuredStreams)
    {
        if (kind is Ga4ReportKind.Transactions or Ga4ReportKind.Items && configuredStreams.Count > 1)
        {
            return configuredStreams
                .Select(streamId => (IReadOnlyList<Ga4Extra>)[new Ga4Extra(Ga4ExtraOp.Exact, "streamId", streamId)])
                .ToArray();
        }

        return [[]];
    }

    public static Ga4Partition Next(
        Ga4ReportKind kind,
        IReadOnlyList<Ga4Extra> extras,
        int depth,
        IReadOnlyList<string> configuredStreams,
        Ga4SplitContext context)
    {
        if (depth >= MaxDepth)
            return new Ga4Partition.GiveUp("profundidade " + MaxDepth.ToString(CultureInfo.InvariantCulture));
        if (extras.Any(extra => extra.Op == Ga4ExtraOp.Complement))
            return new Ga4Partition.GiveUp("complemento");

        if (!extras.Any(extra => extra.Op == Ga4ExtraOp.Exact && extra.Field == "streamId"))
        {
            if (configuredStreams.Count > 1)
                return new Ga4Partition.Split(Branches(extras, "streamId", configuredStreams, Ga4ExtraOp.Exact));
            if (context.Streams is null)
                return new Ga4Partition.NeedList("streamId");
            if (!context.StreamListLoss && context.Streams.Count > 1)
                return new Ga4Partition.Split(Branches(extras, "streamId", context.Streams, Ga4ExtraOp.Exact));
        }

        if (!extras.Any(extra => extra.Op == Ga4ExtraOp.Exact && extra.Field == "sessionDefaultChannelGroup"))
        {
            if (context.Channels is null)
                return new Ga4Partition.NeedList("sessionDefaultChannelGroup");
            if (!context.ChannelListLoss && context.Channels.Count > 1)
                return new Ga4Partition.Split(Branches(extras, "sessionDefaultChannelGroup", context.Channels, Ga4ExtraOp.Exact));
        }

        var current = extras.LastOrDefault(extra => extra.Op == Ga4ExtraOp.Prefix)?.Value ?? "";
        if (current.Length >= MaxPrefixLength)
            return new Ga4Partition.GiveUp("prefixo " + current);

        var field = HighCardinalityDimension(kind);
        if (context.Ids is null)
            return new Ga4Partition.NeedList(field);

        var scan = context.Ids;
        var useAlphabet = scan.Truncated || scan.Chars.Count == 0;
        var prefixes = useAlphabet ? Alphabet : scan.Chars;
        var branches = new List<IReadOnlyList<Ga4Extra>>();
        var rest = extras.Where(extra => extra.Op is not Ga4ExtraOp.Prefix and not Ga4ExtraOp.Complement).ToArray();
        foreach (var prefix in prefixes)
            branches.Add([..rest, new Ga4Extra(Ga4ExtraOp.Prefix, field, current + prefix)]);
        if (scan.HasOther || useAlphabet || scan.HasOutsideAlphabet)
            branches.Add([..rest, new Ga4Extra(Ga4ExtraOp.Complement, field, current)]);
        return new Ga4Partition.Split(branches);
    }

    public static Ga4IdScan ScanIds(IEnumerable<string> ids, string currentPrefix, bool listLoss, bool truncated)
    {
        var chars = new SortedSet<string>(StringComparer.Ordinal);
        var hasOther = listLoss;
        var outside = false;
        foreach (var raw in ids)
        {
            var id = raw.Trim();
            if (IsOther(id))
            {
                hasOther = true;
                continue;
            }

            if (id.Length == 0 || IsNotSet(id) || currentPrefix.Length >= id.Length)
                continue;

            var next = id.Substring(currentPrefix.Length, 1).ToLowerInvariant();
            if (!AlphabetSet.Contains(next))
            {
                outside = true;
                continue;
            }

            chars.Add(next);
        }

        return new Ga4IdScan(chars.ToArray(), hasOther, truncated || listLoss, outside);
    }

    public static IReadOnlyList<Ga4SourceRow> DedupeSources(IEnumerable<Ga4SourceRow> rows)
    {
        var grouped = new Dictionary<string, Ga4SourceRow>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            if (row.Date.Length == 0 || row.StreamId.Length == 0 || IsOther(row.StreamId))
                continue;

            var key = row.Date + "\0" + row.StreamId + "\0" + row.SourceMedium;
            if (grouped.TryGetValue(key, out var existing))
            {
                grouped[key] = existing with
                {
                    Sessions = existing.Sessions + row.Sessions,
                    EngagedSessions = existing.EngagedSessions + row.EngagedSessions,
                    TotalUsers = existing.TotalUsers + row.TotalUsers,
                };
                continue;
            }

            grouped[key] = row;
        }

        return grouped.Values.ToArray();
    }

    public static IReadOnlyList<Ga4EventRow> DedupeEvents(IEnumerable<Ga4EventRow> rows)
    {
        var grouped = new Dictionary<string, Ga4EventRow>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            if (row.Date.Length == 0 || row.StreamId.Length == 0 || row.EventName.Length == 0 || IsOther(row.StreamId) || IsOther(row.EventName))
                continue;

            var key = row.Date + "\0" + row.StreamId + "\0" + row.SourceMedium + "\0" + row.EventName;
            if (grouped.TryGetValue(key, out var existing))
            {
                grouped[key] = existing with { EventCount = existing.EventCount + row.EventCount };
                continue;
            }

            grouped[key] = row;
        }

        return grouped.Values.ToArray();
    }

    public static IReadOnlyList<Ga4TransactionRow> DedupeTransactions(IEnumerable<Ga4TransactionRow> rows)
    {
        var grouped = new Dictionary<string, Ga4TransactionRow>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            if (row.TransactionId.Length == 0 || IsNotSet(row.TransactionId) || IsOther(row.TransactionId))
                continue;
            if (row.StreamId.Length == 0 || IsOther(row.StreamId))
                continue;

            grouped[row.TransactionId + "\0" + row.StreamId] = row;
        }

        return grouped.Values.ToArray();
    }

    public static IReadOnlyList<Ga4ItemRow> DedupeItems(IEnumerable<Ga4ItemRow> rows)
    {
        var grouped = new Dictionary<string, Ga4ItemRow>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            if (row.TransactionId.Length == 0 || IsNotSet(row.TransactionId) || IsOther(row.TransactionId))
                continue;
            if (row.StreamId.Length == 0 || IsOther(row.StreamId))
                continue;
            if (row.ItemId.Length == 0 || IsNotSet(row.ItemId) || IsOther(row.ItemId))
                continue;

            grouped[row.TransactionId + "\0" + row.StreamId + "\0" + row.ItemId] = row;
        }

        return grouped.Values.ToArray();
    }

    public static Ga4SourceRow? ParseSource(IReadOnlyList<string> dimensions, IReadOnlyList<string> metrics)
    {
        if (dimensions.Count < 4)
            return null;
        var date = ParseGa4Date(dimensions[0]);
        var streamId = dimensions[1].Trim();
        if (date is null || streamId.Length == 0)
            return null;

        var sourceMedium = SplitSourceMedium(dimensions[3]);
        return new Ga4SourceRow(
            date,
            streamId,
            dimensions[2].Trim() is { Length: > 0 } name ? name : streamId,
            sourceMedium.Source,
            sourceMedium.Medium,
            sourceMedium.SourceMedium,
            Count(At(metrics, 0)),
            Count(At(metrics, 1)),
            Count(At(metrics, 2)));
    }

    public static Ga4EventRow? ParseEvent(IReadOnlyList<string> dimensions, IReadOnlyList<string> metrics)
    {
        if (dimensions.Count < 5)
            return null;
        var date = ParseGa4Date(dimensions[0]);
        var streamId = dimensions[1].Trim();
        var eventName = dimensions[4].Trim();
        if (date is null || streamId.Length == 0 || eventName.Length == 0)
            return null;

        var sourceMedium = SplitSourceMedium(dimensions[3]);
        return new Ga4EventRow(
            date,
            streamId,
            dimensions[2].Trim() is { Length: > 0 } name ? name : streamId,
            sourceMedium.Source,
            sourceMedium.Medium,
            sourceMedium.SourceMedium,
            eventName,
            Count(At(metrics, 0)));
    }

    public static Ga4TransactionRow? ParseTransaction(IReadOnlyList<string> dimensions, IReadOnlyList<string> metrics)
    {
        if (dimensions.Count < 6)
            return null;
        var date = ParseGa4Date(dimensions[0]);
        var transactionId = dimensions[1].Trim();
        var streamId = dimensions[2].Trim();
        if (date is null || transactionId.Length == 0 || streamId.Length == 0)
            return null;

        var sourceMedium = SplitSourceMedium(dimensions[4]);
        return new Ga4TransactionRow(
            date,
            transactionId,
            streamId,
            dimensions[3].Trim() is { Length: > 0 } name ? name : streamId,
            sourceMedium.Source,
            sourceMedium.Medium,
            sourceMedium.SourceMedium,
            Campaign(dimensions[5]),
            Revenue(At(metrics, 0)));
    }

    public static Ga4ItemRow? ParseItem(IReadOnlyList<string> dimensions)
    {
        if (dimensions.Count < 5)
            return null;
        var date = ParseGa4Date(dimensions[0]);
        var transactionId = dimensions[1].Trim();
        var streamId = dimensions[2].Trim();
        var itemId = dimensions[4].Trim();
        if (date is null || transactionId.Length == 0 || streamId.Length == 0 || itemId.Length == 0)
            return null;
        return new Ga4ItemRow(date, transactionId, streamId, itemId);
    }

    public static JsonObject? ReportBody(
        Ga4ReportKind kind,
        string startDate,
        string endDate,
        Ga4AccountScope scope,
        IReadOnlyList<Ga4Extra> extras)
    {
        if (kind == Ga4ReportKind.Events && scope.SelectedEvents.Count == 0)
            return null;

        var body = new JsonObject
        {
            ["dateRanges"] = DateRanges(startDate, endDate),
            ["dimensions"] = Names(Dimensions(kind)),
            ["metrics"] = Names(Metrics(kind)),
            ["keepEmptyRows"] = false,
        };
        var filter = DimensionFilter(scope, extras, kind == Ga4ReportKind.Events);
        if (filter is not null)
            body["dimensionFilter"] = filter;
        return body;
    }

    public static JsonObject ListBody(
        Ga4ReportKind kind,
        string dimension,
        string startDate,
        string endDate,
        Ga4AccountScope scope,
        IReadOnlyList<Ga4Extra> extras)
    {
        var body = new JsonObject
        {
            ["dateRanges"] = DateRanges(startDate, endDate),
            ["dimensions"] = Names([dimension]),
            ["metrics"] = Names([ListMetric(kind)]),
            ["keepEmptyRows"] = false,
        };
        var filter = DimensionFilter(scope, extras, kind == Ga4ReportKind.Events);
        if (filter is not null)
            body["dimensionFilter"] = filter;
        return body;
    }

    public static JsonObject ControlBody(Ga4Control control, string startDate, string endDate, Ga4AccountScope scope)
    {
        var events = control == Ga4Control.Events;
        var body = new JsonObject
        {
            ["dateRanges"] = DateRanges(startDate, endDate),
            ["dimensions"] = Names(events ? ["date", "eventName"] : ["date"]),
            ["metrics"] = control switch
            {
                Ga4Control.Source => Names(["sessions", "engagedSessions"]),
                Ga4Control.Events => Names(["eventCount"]),
                _ => Names(["purchaseRevenue", "ecommercePurchases"]),
            },
            ["keepEmptyRows"] = false,
        };
        var filter = DimensionFilter(scope, [], events, control == Ga4Control.NotSetTransactions);
        if (filter is not null)
            body["dimensionFilter"] = filter;
        return body;
    }

    public static JsonNode? DimensionFilter(
        Ga4AccountScope scope,
        IReadOnlyList<Ga4Extra> extras,
        bool events,
        bool notSetTransactions = false)
    {
        var expressions = AccountExpressions(scope);
        if (events)
        {
            var eventFilter = InList("eventName", scope.SelectedEvents);
            if (eventFilter is not null)
                expressions.Add(eventFilter);
        }

        foreach (var extra in extras)
            expressions.Add(ExtraNode(extra));
        if (notSetTransactions)
            expressions.Add(StringFilter("transactionId", "EXACT", "(not set)", caseSensitive: true));

        if (expressions.Count == 0)
            return null;
        if (expressions.Count == 1)
            return expressions[0];

        return new JsonObject
        {
            ["andGroup"] = new JsonObject
            {
                ["expressions"] = ArrayOf(expressions),
            },
        };
    }

    private static List<JsonNode> AccountExpressions(Ga4AccountScope scope)
    {
        var expressions = new List<JsonNode>();
        var filterValues = scope.FilterValues.Select(value => value.Trim()).Where(value => value.Length > 0).ToArray();
        var hasPath = (scope.FilterType is "path" or "location") && filterValues.Length > 0;
        if (!hasPath)
        {
            var streams = InList("streamId", scope.StreamIds);
            if (streams is not null)
                expressions.Add(streams);
            return expressions;
        }

        var dimension = scope.FilterType == "path" ? "landingPagePlusQueryString" : "fullPageUrl";
        var normalize = scope.FilterType == "location" ? NormalizeLocation : (Func<string, string>)(value => value);
        var pathOr = new JsonObject
        {
            ["orGroup"] = new JsonObject
            {
                ["expressions"] = ArrayOf(filterValues.Select(value => StringFilter(dimension, "CONTAINS", normalize(value), caseSensitive: false))),
            },
        };
        var web = InList("streamId", scope.WebStreamIds);
        var app = InList("streamId", scope.AppStreamIds);
        if (web is not null && app is not null)
        {
            expressions.Add(new JsonObject
            {
                ["orGroup"] = new JsonObject
                {
                    ["expressions"] = ArrayOf(
                    [
                        app,
                        new JsonObject
                        {
                            ["andGroup"] = new JsonObject
                            {
                                ["expressions"] = ArrayOf([web, pathOr]),
                            },
                        },
                    ]),
                },
            });
        }
        else if (web is not null)
        {
            expressions.Add(web);
            expressions.Add(pathOr);
        }
        else if (app is not null)
        {
            expressions.Add(app);
        }
        else
        {
            var legacy = InList("streamId", scope.StreamIds);
            if (legacy is not null)
                expressions.Add(legacy);
            expressions.Add(pathOr);
        }

        return expressions;
    }

    private static string NormalizeLocation(string value)
        => Protocol().Replace(value.Trim(), "");

    private static IReadOnlyList<IReadOnlyList<Ga4Extra>> Branches(
        IReadOnlyList<Ga4Extra> extras,
        string field,
        IReadOnlyList<string> values,
        Ga4ExtraOp op)
    {
        return values
            .Select(value => (IReadOnlyList<Ga4Extra>)[..extras, new Ga4Extra(op, field, value)])
            .ToArray();
    }

    private static JsonNode ExtraNode(Ga4Extra extra) => extra.Op switch
    {
        Ga4ExtraOp.Exact => StringFilter(extra.Field, "EXACT", extra.Value, caseSensitive: true),
        Ga4ExtraOp.Prefix => StringFilter(extra.Field, "BEGINS_WITH", extra.Value, caseSensitive: false),
        Ga4ExtraOp.Complement => Complement(extra.Field, extra.Value),
        _ => throw new ArgumentOutOfRangeException(nameof(extra)),
    };

    private static JsonNode Complement(string field, string current)
    {
        var extensions = Alphabet
            .Select(character => StringFilter(field, "BEGINS_WITH", current + character, caseSensitive: false))
            .ToArray();
        JsonNode group = extensions.Length == 1
            ? extensions[0]
            : new JsonObject
            {
                ["orGroup"] = new JsonObject { ["expressions"] = ArrayOf(extensions) },
            };
        var notThose = new JsonObject { ["notExpression"] = group };
        if (current.Length == 0)
            return notThose;

        return new JsonObject
        {
            ["andGroup"] = new JsonObject
            {
                ["expressions"] = ArrayOf([StringFilter(field, "BEGINS_WITH", current, caseSensitive: false), notThose]),
            },
        };
    }

    private static JsonObject? InList(string field, IReadOnlyList<string> values)
    {
        var cleaned = values.Select(value => value.Trim()).Where(value => value.Length > 0).ToArray();
        if (cleaned.Length == 0)
            return null;

        return new JsonObject
        {
            ["filter"] = new JsonObject
            {
                ["fieldName"] = field,
                ["inListFilter"] = new JsonObject
                {
                    ["values"] = ArrayOf(cleaned.Select(value => (JsonNode)JsonValue.Create(value)!)),
                    ["caseSensitive"] = false,
                },
            },
        };
    }

    private static JsonObject StringFilter(string field, string matchType, string value, bool caseSensitive)
        => new()
        {
            ["filter"] = new JsonObject
            {
                ["fieldName"] = field,
                ["stringFilter"] = new JsonObject
                {
                    ["matchType"] = matchType,
                    ["value"] = value,
                    ["caseSensitive"] = caseSensitive,
                },
            },
        };

    private static JsonArray DateRanges(string startDate, string endDate)
        => new()
        {
            new JsonObject
            {
                ["startDate"] = startDate,
                ["endDate"] = endDate,
            },
        };

    private static JsonArray Names(IReadOnlyList<string> names)
    {
        var array = new JsonArray();
        foreach (var name in names)
            array.Add(new JsonObject { ["name"] = name });
        return array;
    }

    private static JsonArray ArrayOf(IEnumerable<JsonNode> nodes)
    {
        var array = new JsonArray();
        foreach (var node in nodes)
            array.Add(node);
        return array;
    }

    private static string? At(IReadOnlyList<string> values, int index)
        => index < values.Count ? values[index] : null;

    [GeneratedRegex("^https?://", RegexOptions.IgnoreCase)]
    private static partial Regex Protocol();
}
