using System.Net;
using System.Text;
using System.Text.Json;
using Mkt.Sync.Adapters.Ga4;
using Mkt.Sync.Core.Ga4;

namespace Mkt.Sync.Tests;

public class Ga4FetchTests
{
    [Fact]
    public async Task Pages_are_followed_until_the_reported_row_count()
    {
        var handler = new ScriptHandler(
            Page("""{"rowCount":2,"rows":[{"dimensionValues":[{"value":"a"}],"metricValues":[{"value":"1"}]}],"propertyQuota":{"tokensPerHour":{"remaining":1000},"tokensPerDay":{"remaining":1000}}}"""),
            Page("""{"rowCount":2,"rows":[{"dimensionValues":[{"value":"b"}],"metricValues":[{"value":"2"}]}]}"""));
        using var client = Client(handler, (_, _) => Task.FromResult("token"));

        var report = await client.RunAsync(new System.Text.Json.Nodes.JsonObject(), CancellationToken.None);

        Assert.Equal(2, handler.Calls);
        Assert.False(report.Incomplete);
        Assert.Equal(["a", "b"], report.Rows.Select(row => row.Dimensions[0]).ToArray());
        Assert.Equal("100000", handler.Bodies[0].GetProperty("limit").GetString());
        Assert.Equal("0", handler.Bodies[0].GetProperty("offset").GetString());
        Assert.Equal("1", handler.Bodies[1].GetProperty("offset").GetString());
    }

    [Fact]
    public async Task Other_stops_paging_and_a_401_refreshes_the_token_once()
    {
        var handler = new ScriptHandler(
            new HttpResponseMessage(HttpStatusCode.Unauthorized)
            {
                Content = new StringContent("""{"error":{"message":"expired"}}""", Encoding.UTF8, "application/json"),
            },
            Page("""{"rowCount":9,"rows":[{"dimensionValues":[{"value":"(other)"}],"metricValues":[{"value":"1"}]}],"metadata":{"dataLossFromOtherRow":true},"propertyQuota":{"tokensPerHour":{"remaining":1000},"tokensPerDay":{"remaining":1000}}}"""));
        var refreshes = 0;
        using var client = Client(handler, (force, _) =>
        {
            if (force)
                refreshes++;
            return Task.FromResult("token");
        });

        var report = await client.RunAsync(new System.Text.Json.Nodes.JsonObject(), CancellationToken.None);

        Assert.Equal(1, refreshes);
        Assert.Equal(2, handler.Calls);
        Assert.True(report.Incomplete);
        Assert.Single(report.Rows);
    }

    [Fact]
    public async Task Seven_day_source_stays_one_request_when_the_block_is_complete()
    {
        var handler = new RoutingHandler(Route);
        using var client = Client(handler, (_, _) => Task.FromResult("token"));
        var scope = new Ga4AccountScope(false, ["s1"], ["s1"], [], null, [], []);

        var result = await new Ga4Collector(client).CollectAsync(scope, ["2026-01-02", "2026-01-03"], CancellationToken.None);

        Assert.Empty(result.Failures);
        Assert.Equal(2, result.Days.Count);
        Assert.Equal(5, result.Days[0].Sources[0].Sessions);
        Assert.Equal(1, result.Days[1].Sources.Single().Sessions);
        Assert.Equal(1, handler.Bodies.Count(body => Dimensions(body).Contains("sessionSourceMedium")));
    }

    [Fact]
    public async Task Transaction_other_is_split_by_channel_and_items_skip_source()
    {
        var handler = new RoutingHandler(RouteSplit);
        using var client = Client(handler, (_, _) => Task.FromResult("token"));
        var scope = new Ga4AccountScope(true, ["s1"], ["s1"], [], null, [], ["purchase"]);

        var result = await new Ga4Collector(client).CollectAsync(scope, ["2026-01-02"], CancellationToken.None);

        Assert.Empty(result.Failures);
        var day = Assert.Single(result.Days);
        Assert.Equal(10m, day.Transactions.Sum(row => row.PurchaseRevenue));
        Assert.DoesNotContain(day.Transactions, row => row.TransactionId == "(other)");
        Assert.Equal(["T-org", "T-paid"], day.Transactions.Select(row => row.TransactionId).Order().ToArray());
        Assert.Contains(handler.Bodies, body => Dimensions(body).Contains("itemId"));
        Assert.DoesNotContain(
            handler.Bodies.Where(body => Dimensions(body).Contains("itemId")),
            body => Dimensions(body).Contains("sessionSourceMedium") || Dimensions(body).Contains("sessionCampaignName"));
    }

    private static HttpResponseMessage Route(string json)
    {
        using var body = JsonDocument.Parse(json);
        var dimensions = Dimensions(body.RootElement);
        if (dimensions.Contains("sessionSourceMedium"))
        {
            return Page(
                """
                {"rowCount":2,"rows":[
                  {"dimensionValues":[{"value":"20260102"},{"value":"s1"},{"value":"Web"},{"value":"google / cpc"}],"metricValues":[{"value":"5"},{"value":"4"},{"value":"3"}]},
                  {"dimensionValues":[{"value":"20260103"},{"value":"s1"},{"value":"Web"},{"value":"google / cpc"}],"metricValues":[{"value":"1"},{"value":"1"},{"value":"1"}]}
                ],"propertyQuota":{"tokensPerHour":{"remaining":4000},"tokensPerDay":{"remaining":20000}}}
                """);
        }

        return Page(
            """
            {"rowCount":2,"rows":[
              {"dimensionValues":[{"value":"20260102"}],"metricValues":[{"value":"5"},{"value":"4"}]},
              {"dimensionValues":[{"value":"20260103"}],"metricValues":[{"value":"1"},{"value":"1"}]}
            ],"propertyQuota":{"tokensPerHour":{"remaining":4000},"tokensPerDay":{"remaining":20000}}}
            """);
    }

    private static HttpResponseMessage RouteSplit(string json)
    {
        using var body = JsonDocument.Parse(json);
        var dimensions = Dimensions(body.RootElement);
        if (dimensions.Contains("itemId"))
        {
            return Page(
                """
                {"rowCount":1,"rows":[{"dimensionValues":[{"value":"20260102"},{"value":"T-org"},{"value":"s1"},{"value":"Web"},{"value":"sku-1"}],"metricValues":[{"value":"7"}]}],"propertyQuota":{"tokensPerHour":{"remaining":4000},"tokensPerDay":{"remaining":20000}}}
                """);
        }

        if (dimensions.Contains("transactionId"))
        {
            if (json.Contains("\"Organic\"", StringComparison.Ordinal))
                return Transaction("T-org", "7");
            if (json.Contains("\"Paid\"", StringComparison.Ordinal))
                return Transaction("T-paid", "3");
            return Loss();
        }

        if (dimensions.SequenceEqual(["streamId"]))
            return Page("""{"rowCount":1,"rows":[{"dimensionValues":[{"value":"s1"}],"metricValues":[{"value":"10"}]}],"propertyQuota":{"tokensPerHour":{"remaining":4000},"tokensPerDay":{"remaining":20000}}}""");
        if (dimensions.SequenceEqual(["sessionDefaultChannelGroup"]))
        {
            return Page(
                """
                {"rowCount":2,"rows":[
                  {"dimensionValues":[{"value":"Organic"}],"metricValues":[{"value":"7"}]},
                  {"dimensionValues":[{"value":"Paid"}],"metricValues":[{"value":"3"}]}
                ],"propertyQuota":{"tokensPerHour":{"remaining":4000},"tokensPerDay":{"remaining":20000}}}
                """);
        }

        if (dimensions.Contains("eventName") && dimensions.Contains("sessionSourceMedium"))
        {
            return Page(
                """
                {"rowCount":1,"rows":[{"dimensionValues":[{"value":"20260102"},{"value":"s1"},{"value":"Web"},{"value":"google / cpc"},{"value":"purchase"}],"metricValues":[{"value":"2"}]}],"propertyQuota":{"tokensPerHour":{"remaining":4000},"tokensPerDay":{"remaining":20000}}}
                """);
        }

        if (dimensions.Contains("eventName"))
        {
            return Page(
                """
                {"rowCount":1,"rows":[{"dimensionValues":[{"value":"20260102"},{"value":"purchase"}],"metricValues":[{"value":"2"}]}],"propertyQuota":{"tokensPerHour":{"remaining":4000},"tokensPerDay":{"remaining":20000}}}
                """);
        }

        if (dimensions.Contains("sessionSourceMedium"))
        {
            return Page(
                """
                {"rowCount":1,"rows":[{"dimensionValues":[{"value":"20260102"},{"value":"s1"},{"value":"Web"},{"value":"google / cpc"}],"metricValues":[{"value":"5"},{"value":"4"},{"value":"2"}]}],"propertyQuota":{"tokensPerHour":{"remaining":4000},"tokensPerDay":{"remaining":20000}}}
                """);
        }

        if (json.Contains("\"(not set)\"", StringComparison.Ordinal))
        {
            return Page(
                """
                {"rowCount":1,"rows":[{"dimensionValues":[{"value":"20260102"}],"metricValues":[{"value":"0"},{"value":"0"}]}],"propertyQuota":{"tokensPerHour":{"remaining":4000},"tokensPerDay":{"remaining":20000}}}
                """);
        }

        if (Metrics(body.RootElement).Contains("sessions"))
        {
            return Page(
                """
                {"rowCount":1,"rows":[{"dimensionValues":[{"value":"20260102"}],"metricValues":[{"value":"5"},{"value":"4"}]}],"propertyQuota":{"tokensPerHour":{"remaining":4000},"tokensPerDay":{"remaining":20000}}}
                """);
        }

        return Page(
            """
            {"rowCount":1,"rows":[{"dimensionValues":[{"value":"20260102"}],"metricValues":[{"value":"10"},{"value":"2"}]}],"propertyQuota":{"tokensPerHour":{"remaining":4000},"tokensPerDay":{"remaining":20000}}}
            """);
    }

    private static HttpResponseMessage Transaction(string id, string revenue)
        => Page(
            "{\"rowCount\":1,\"rows\":[{\"dimensionValues\":[{\"value\":\"20260102\"},{\"value\":\""
            + id
            + "\"},{\"value\":\"s1\"},{\"value\":\"Web\"},{\"value\":\"google / cpc\"},{\"value\":\"summer\"}],\"metricValues\":[{\"value\":\""
            + revenue
            + "\"}]}],\"propertyQuota\":{\"tokensPerHour\":{\"remaining\":4000},\"tokensPerDay\":{\"remaining\":20000}}}");

    private static HttpResponseMessage Loss()
        => Page(
            """
            {"rowCount":1,"rows":[{"dimensionValues":[{"value":"20260102"},{"value":"(other)"},{"value":"(other)"},{"value":"(other)"},{"value":"(other)"},{"value":"(other)"}],"metricValues":[{"value":"10"}]}],"metadata":{"dataLossFromOtherRow":true},"propertyQuota":{"tokensPerHour":{"remaining":4000},"tokensPerDay":{"remaining":20000}}}
            """);

    private static string[] Dimensions(JsonElement body)
        => body.GetProperty("dimensions").EnumerateArray().Select(item => item.GetProperty("name").GetString()!).ToArray();

    private static string[] Metrics(JsonElement body)
        => body.GetProperty("metrics").EnumerateArray().Select(item => item.GetProperty("name").GetString()!).ToArray();

    private static HttpResponseMessage Page(string json)
        => new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static Ga4DataClient Client(HttpMessageHandler handler, Func<bool, CancellationToken, Task<string>> token)
        => new(new HttpClient(handler), token, "123");

    private sealed class ScriptHandler : HttpMessageHandler
    {
        private readonly Queue<HttpResponseMessage> _responses;
        public List<JsonElement> Bodies { get; } = [];
        public int Calls { get; private set; }

        public ScriptHandler(params HttpResponseMessage[] responses)
        {
            _responses = new Queue<HttpResponseMessage>(responses);
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            var json = await request.Content!.ReadAsStringAsync(cancellationToken);
            using var document = JsonDocument.Parse(json);
            Bodies.Add(document.RootElement.Clone());
            return _responses.Dequeue();
        }
    }

    private sealed class RoutingHandler : HttpMessageHandler
    {
        private readonly Func<string, HttpResponseMessage> _route;
        private readonly object _gate = new();
        public List<JsonElement> Bodies { get; } = [];

        public RoutingHandler(Func<string, HttpResponseMessage> route)
        {
            _route = route;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var json = await request.Content!.ReadAsStringAsync(cancellationToken);
            using var document = JsonDocument.Parse(json);
            lock (_gate)
                Bodies.Add(document.RootElement.Clone());
            return _route(json);
        }
    }
}
