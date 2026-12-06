using System.Text.Json;
using Mkt.Sync.Core.Ga4;

namespace Mkt.Sync.Tests;

public class Ga4RulesTests
{
    private static readonly DateOnly Today = new(2026, 12, 6);

    [Fact]
    public void Daily_only_skips_utc_today_and_chunks_closed_days()
    {
        Assert.Equal(7, Ga4Rules.RangeDays);
        Assert.Equal(8, Ga4Rules.RequestConcurrency);
        Assert.Equal(-1, Ga4Rules.DailyHour);

        var days = Ga4Rules.ExcludeUtcToday(["2026-12-05", "2026-12-06", "2026-12-07"], Today);
        Assert.Equal(["2026-12-05", "2026-12-07"], days);

        var chunks = Ga4Rules.ConsecutiveChunks(
            ["2026-12-01", "2026-12-02", "2026-12-03", "2026-12-05", "2026-12-06", "2026-12-07", "2026-12-08"],
            Ga4Rules.RangeDays);
        Assert.Equal(2, chunks.Count);
        Assert.Equal(["2026-12-01", "2026-12-02", "2026-12-03"], chunks[0]);
        Assert.Equal(["2026-12-05", "2026-12-06", "2026-12-07", "2026-12-08"], chunks[1]);
    }

    [Fact]
    public void Source_medium_campaign_and_date_follow_the_ga4_payload()
    {
        Assert.Equal("2026-01-02", Ga4Rules.ParseGa4Date("20260102"));
        Assert.Equal("2026-01-02", Ga4Rules.ParseGa4Date("2026-01-02"));

        var split = Ga4Rules.SplitSourceMedium("google / cpc");
        Assert.Equal(("google", "cpc", "google / cpc"), (split.Source, split.Medium, split.SourceMedium));
        var bare = Ga4Rules.SplitSourceMedium("email");
        Assert.Equal(("email", "(not set)", "email"), (bare.Source, bare.Medium, bare.SourceMedium));
        var empty = Ga4Rules.SplitSourceMedium("  ");
        Assert.Equal("(not set) / (not set)", empty.SourceMedium);

        Assert.Equal("", Ga4Rules.Campaign("(not set)"));
        Assert.Equal("", Ga4Rules.Campaign(null));
        Assert.Equal("verao", Ga4Rules.Campaign(" verao "));
        Assert.Equal(["purchase"], Ga4Rules.ParseStringArray("[\"purchase\", \" \", 1]"));
    }

    [Fact]
    public void Path_filter_keeps_app_streams_and_items_do_not_ask_for_source()
    {
        var scope = Scope(path: "/checkout");
        var filter = Ga4Rules.DimensionFilter(scope, [], events: false);
        var root = Json(filter);
        var branches = root.GetProperty("orGroup").GetProperty("expressions");
        Assert.Equal("app", branches[0].GetProperty("filter").GetProperty("inListFilter").GetProperty("values")[0].GetString());
        var webAndPath = branches[1].GetProperty("andGroup").GetProperty("expressions");
        Assert.Equal("web", webAndPath[0].GetProperty("filter").GetProperty("inListFilter").GetProperty("values")[0].GetString());
        Assert.Equal(
            "landingPagePlusQueryString",
            webAndPath[1].GetProperty("orGroup").GetProperty("expressions")[0].GetProperty("filter").GetProperty("fieldName").GetString());

        var location = Ga4Rules.DimensionFilter(scope with { FilterType = "location", FilterValues = ["https://loja.example/promo"] }, [], events: false);
        var locationJson = Json(location).ToString();
        Assert.Contains("fullPageUrl", locationJson, StringComparison.Ordinal);
        Assert.Contains("loja.example/promo", locationJson, StringComparison.Ordinal);
        Assert.DoesNotContain("https://loja.example/promo", locationJson, StringComparison.Ordinal);

        Assert.DoesNotContain("sessionSourceMedium", Ga4Rules.Dimensions(Ga4ReportKind.Items));
        Assert.DoesNotContain("sessionCampaignName", Ga4Rules.Dimensions(Ga4ReportKind.Items));
        Assert.Contains("itemId", Ga4Rules.Dimensions(Ga4ReportKind.Items));
        var itemBody = Json(Ga4Rules.ReportBody(Ga4ReportKind.Items, "2026-01-02", "2026-01-02", scope, [])!);
        var itemDimensions = itemBody.GetProperty("dimensions").EnumerateArray().Select(item => item.GetProperty("name").GetString()).ToArray();
        Assert.DoesNotContain("sessionSourceMedium", itemDimensions);
        Assert.DoesNotContain("sessionCampaignName", itemDimensions);
    }

    [Fact]
    public void Dedupe_sums_sources_and_keeps_the_last_transaction()
    {
        var sources = Ga4Rules.DedupeSources(
        [
            Source("s1", "google / cpc", 2, 1, 4),
            Source("s1", "google / cpc", 3, 2, 5),
        ]);
        Assert.Single(sources);
        Assert.Equal(5, sources[0].Sessions);
        Assert.Equal(3, sources[0].EngagedSessions);
        Assert.Equal(9, sources[0].TotalUsers);

        var transactions = Ga4Rules.DedupeTransactions(
        [
            Transaction("T1", "s1", 4m),
            Transaction("T1", "s1", 9m),
            Transaction("(not set)", "s1", 3m),
        ]);
        Assert.Single(transactions);
        Assert.Equal(9m, transactions[0].PurchaseRevenue);

        var items = Ga4Rules.DedupeItems(
        [
            new Ga4ItemRow("2026-01-02", "T1", "s1", "sku"),
            new Ga4ItemRow("2026-01-02", "T1", "s1", "sku"),
            new Ga4ItemRow("2026-01-02", "T1", "s1", "(not set)"),
        ]);
        Assert.Single(items);
    }

    [Fact]
    public void Revenue_and_counts_close_within_half_a_percent_or_one_unit()
    {
        Assert.True(Ga4Rules.Closes(100m, 100m));
        Assert.True(Ga4Rules.Closes(100.4m, 100m));
        Assert.False(Ga4Rules.Closes(102m, 100m));
        Assert.True(Ga4Rules.Closes(0m, 0m));
        Assert.True(Ga4Rules.Closes(201, 200));
        Assert.False(Ga4Rules.Closes(202, 200));
        Assert.False(Ga4Rules.QuotaIsLow(4000, 20000));
        Assert.True(Ga4Rules.QuotaIsLow(25, 20000));
        Assert.True(Ga4Rules.QuotaIsLow(4000, 100));
    }

    [Fact]
    public void Other_row_is_incomplete_and_is_split_into_disjoint_parts()
    {
        Assert.True(Ga4Rules.ResponseIsIncomplete(dataLossFromOtherRow: true, sampled: false, []));
        Assert.True(Ga4Rules.ResponseIsIncomplete(false, sampled: true, []));
        Assert.True(Ga4Rules.ResponseIsIncomplete(false, false, [["20260102", "(other)"]]));
        Assert.False(Ga4Rules.ResponseIsIncomplete(false, false, [["20260102", "T1"]]));

        var streams = (Ga4Partition.Split)Ga4Rules.Next(
            Ga4ReportKind.Transactions, [], 0, ["web", "app"], Ga4SplitContext.Empty);
        Assert.Equal(2, streams.Branches.Count);
        Assert.Equal("web", streams.Branches[0].Single(extra => extra.Field == "streamId").Value);
        Assert.Equal("app", streams.Branches[1].Single(extra => extra.Field == "streamId").Value);

        var listed = Ga4SplitContext.Empty.WithStreams(["s1"], loss: false).WithChannels(["Organic"], loss: false);
        var prefixes = (Ga4Partition.Split)Ga4Rules.Next(
            Ga4ReportKind.Transactions,
            [new Ga4Extra(Ga4ExtraOp.Exact, "streamId", "s1")],
            2,
            ["s1"],
            listed.WithIds(new Ga4IdScan(["a", "b"], HasOther: false, Truncated: false, HasOutsideAlphabet: false)));
        Assert.Equal(["a", "b"], prefixes.Branches.Select(branch => branch.Single(extra => extra.Op == Ga4ExtraOp.Prefix).Value).ToArray());
        Assert.DoesNotContain(prefixes.Branches, branch => branch.Any(extra => extra.Op == Ga4ExtraOp.Complement));

        var withOther = (Ga4Partition.Split)Ga4Rules.Next(
            Ga4ReportKind.Source,
            [new Ga4Extra(Ga4ExtraOp.Exact, "streamId", "s1")],
            2,
            ["s1"],
            listed.WithIds(new Ga4IdScan(["a"], HasOther: true, Truncated: false, HasOutsideAlphabet: false)));
        Assert.Equal("sessionSourceMedium", withOther.Branches[0].Single(extra => extra.Op == Ga4ExtraOp.Prefix).Field);
        Assert.Contains(withOther.Branches, branch => branch.Any(extra => extra.Op == Ga4ExtraOp.Complement));
        Assert.Equal(2, withOther.Branches.Count);

        Assert.IsType<Ga4Partition.GiveUp>(Ga4Rules.Next(Ga4ReportKind.Transactions, [], Ga4Rules.MaxDepth, ["s1"], listed));
        Assert.IsType<Ga4Partition.GiveUp>(Ga4Rules.Next(
            Ga4ReportKind.Transactions,
            [new Ga4Extra(Ga4ExtraOp.Complement, "transactionId", "")],
            1,
            ["s1"],
            listed));
        Assert.IsType<Ga4Partition.GiveUp>(Ga4Rules.Next(
            Ga4ReportKind.Transactions,
            [new Ga4Extra(Ga4ExtraOp.Exact, "streamId", "s1"), new Ga4Extra(Ga4ExtraOp.Prefix, "transactionId", "abcd")],
            3,
            ["s1"],
            listed));
    }

    [Fact]
    public void Transactions_open_per_stream_and_a_single_stream_asks_for_the_list()
    {
        var slices = Ga4Rules.OpeningSlices(Ga4ReportKind.Transactions, ["web", "app"]);
        Assert.Equal(2, slices.Count);
        Assert.Single(Ga4Rules.OpeningSlices(Ga4ReportKind.Source, ["web", "app"]));
        Assert.Empty(Ga4Rules.OpeningSlices(Ga4ReportKind.Source, ["web", "app"])[0]);

        var need = Ga4Rules.Next(Ga4ReportKind.Transactions, [], 0, ["web"], Ga4SplitContext.Empty);
        var list = Assert.IsType<Ga4Partition.NeedList>(need);
        Assert.Equal("streamId", list.Dimension);
    }

    private static Ga4AccountScope Scope(string? path)
        => new(true, ["web", "app"], ["web"], ["app"], path is null ? null : "path", path is null ? [] : [path], ["purchase"]);

    private static Ga4SourceRow Source(string streamId, string sourceMedium, long sessions, long engaged, long users)
    {
        var split = Ga4Rules.SplitSourceMedium(sourceMedium);
        return new Ga4SourceRow("2026-01-02", streamId, streamId, split.Source, split.Medium, split.SourceMedium, sessions, engaged, users);
    }

    private static Ga4TransactionRow Transaction(string id, string streamId, decimal revenue)
        => new("2026-01-02", id, streamId, streamId, "google", "cpc", "google / cpc", "", revenue);

    private static JsonElement Json(System.Text.Json.Nodes.JsonNode? node)
    {
        Assert.NotNull(node);
        using var document = JsonDocument.Parse(node.ToJsonString());
        return document.RootElement.Clone();
    }
}
