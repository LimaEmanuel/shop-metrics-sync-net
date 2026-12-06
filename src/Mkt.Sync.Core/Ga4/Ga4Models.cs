using System.Text.Json.Nodes;

namespace Mkt.Sync.Core.Ga4;

public enum Ga4ReportKind
{
    Source,
    Events,
    Transactions,
    Items,
}

public enum Ga4Control
{
    Source,
    Events,
    Transactions,
    NotSetTransactions,
}

public enum Ga4ExtraOp
{
    Exact,
    Prefix,
    Complement,
}

public sealed record Ga4Extra(Ga4ExtraOp Op, string Field, string Value);

public sealed record Ga4AccountScope(
    bool Ecommerce,
    IReadOnlyList<string> StreamIds,
    IReadOnlyList<string> WebStreamIds,
    IReadOnlyList<string> AppStreamIds,
    string? FilterType,
    IReadOnlyList<string> FilterValues,
    IReadOnlyList<string> SelectedEvents);

public sealed record Ga4SourceRow(
    string Date,
    string StreamId,
    string StreamName,
    string Source,
    string Medium,
    string SourceMedium,
    long Sessions,
    long EngagedSessions,
    long TotalUsers);

public sealed record Ga4EventRow(
    string Date,
    string StreamId,
    string StreamName,
    string Source,
    string Medium,
    string SourceMedium,
    string EventName,
    long EventCount);

public sealed record Ga4TransactionRow(
    string Date,
    string TransactionId,
    string StreamId,
    string StreamName,
    string Source,
    string Medium,
    string SourceMedium,
    string Campaign,
    decimal PurchaseRevenue);

public sealed record Ga4ItemRow(
    string Date,
    string TransactionId,
    string StreamId,
    string ItemId);

public sealed record Ga4DayData(
    string Date,
    IReadOnlyList<Ga4SourceRow> Sources,
    IReadOnlyList<Ga4EventRow> Events,
    IReadOnlyList<Ga4TransactionRow> Transactions,
    IReadOnlyList<Ga4ItemRow> Items);

public sealed record Ga4DayFailure(string Date, string Message);

public sealed record Ga4ChunkResult(
    IReadOnlyList<Ga4DayData> Days,
    IReadOnlyList<Ga4DayFailure> Failures);

/// <summary>Caracteres vistos no próximo prefixo de uma dimensão de alta cardinalidade.</summary>
public sealed record Ga4IdScan(
    IReadOnlyList<string> Chars,
    bool HasOther,
    bool Truncated,
    bool HasOutsideAlphabet);

public sealed record Ga4SplitContext
{
    public static Ga4SplitContext Empty { get; } = new();

    public IReadOnlyList<string>? Streams { get; init; }
    public bool StreamListLoss { get; init; }
    public IReadOnlyList<string>? Channels { get; init; }
    public bool ChannelListLoss { get; init; }
    public Ga4IdScan? Ids { get; init; }

    public Ga4SplitContext WithStreams(IReadOnlyList<string> values, bool loss)
        => this with { Streams = values, StreamListLoss = loss };

    public Ga4SplitContext WithChannels(IReadOnlyList<string> values, bool loss)
        => this with { Channels = values, ChannelListLoss = loss };

    public Ga4SplitContext WithIds(Ga4IdScan scan)
        => this with { Ids = scan };
}

public abstract record Ga4Partition
{
    public sealed record Split(IReadOnlyList<IReadOnlyList<Ga4Extra>> Branches) : Ga4Partition;

    public sealed record NeedList(string Dimension) : Ga4Partition;

    public sealed record GiveUp(string Reason) : Ga4Partition;
}

public readonly record struct Ga4SourceMedium(string Source, string Medium, string SourceMedium);

public sealed record Ga4RawRow(IReadOnlyList<string> Dimensions, IReadOnlyList<string> Metrics);

public sealed class Ga4Report
{
    public required IReadOnlyList<Ga4RawRow> Rows { get; init; }
    public required bool Incomplete { get; init; }
    public int RowCount { get; init; }
    public bool Truncated { get; init; }
    public int? TokensPerHourRemaining { get; init; }
    public int? TokensPerDayRemaining { get; init; }
}
