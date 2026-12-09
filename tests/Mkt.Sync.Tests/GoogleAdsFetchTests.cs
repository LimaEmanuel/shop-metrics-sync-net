using System.Net;
using System.Text;
using System.Text.Json;
using Mkt.Sync.Adapters.GoogleAds;
using Mkt.Sync.Core.GoogleAds;

namespace Mkt.Sync.Tests;

public class GoogleAdsFetchTests
{
    [Fact]
    public async Task Four_queries_of_a_block_run_together()
    {
        var handler = new ProbeHandler(_ => Ok("[]"));
        using var client = Client(handler, budget: 20);
        var slice = await new GoogleAdsCollector(client).CollectAsync(
            GoogleAdsGranularity.Daily,
            ["2026-01-02"],
            reserved: false,
            CancellationToken.None);

        Assert.Empty(slice.Metrics);
        Assert.Empty(slice.Conversions);
        Assert.Equal(0m, slice.ControlFor("2026-01-02")!.ControlSpend);
        Assert.True(handler.MaxInFlight >= 4);
        Assert.Equal(4, handler.Calls);
        Assert.Equal(4, client.Operations);
        Assert.All(handler.DeveloperTokens, token => Assert.Equal("dev", token));
        Assert.All(handler.LoginCustomers, login => Assert.Equal("999", login));
        Assert.Contains(handler.Bodies, body => body.Contains("FROM ad_group_ad", StringComparison.Ordinal));
        Assert.Contains(handler.Bodies, body => body.Contains("FROM customer", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Stream_error_fails_the_block_and_a_401_refreshes_once()
    {
        var broken = new ProbeHandler(_ => Ok("""[{"results":[{"campaign":{"id":"1"}}],"error":{"message":"parcial"}}]"""));
        using var brokenClient = Client(broken, budget: 20);
        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => new GoogleAdsCollector(brokenClient).CollectAsync(
            GoogleAdsGranularity.Daily,
            ["2026-01-02"],
            reserved: false,
            CancellationToken.None));

        var calls = 0;
        var handler = new ProbeHandler(_ =>
        {
            var call = Interlocked.Increment(ref calls);
            return call == 1
                ? new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = Json("{\"error\":\"expired\"}") }
                : Ok("[]");
        });
        var refreshes = 0;
        using var client = Client(handler, budget: 20, token: (force, _) =>
        {
            if (force)
                Interlocked.Increment(ref refreshes);
            return Task.FromResult("token");
        });

        var slice = await new GoogleAdsCollector(client).CollectAsync(
            GoogleAdsGranularity.Daily,
            ["2026-01-02"],
            reserved: false,
            CancellationToken.None);

        Assert.Equal(1, refreshes);
        Assert.Equal(5, handler.Calls);
        Assert.Empty(slice.Metrics);
        Assert.Empty(slice.Conversions);
        Assert.Equal(0m, slice.ControlFor("2026-01-02")!.ControlSpend);
    }

    [Fact]
    public async Task Quota_does_not_start_the_following_block()
    {
        var handler = new ProbeHandler(_ => new HttpResponseMessage(HttpStatusCode.TooManyRequests)
        {
            Content = Json("""{"error":{"status":"RESOURCE_EXHAUSTED","message":"daily"}}"""),
        });
        using var client = Client(handler, budget: 50);
        var persisted = 0;
        var result = await new GoogleAdsCollector(client).RunAsync(
            GoogleAdsGranularity.Hourly,
            ["2026-03-01", "2026-03-02", "2026-03-03"],
            (_, _, _) =>
            {
                Interlocked.Increment(ref persisted);
                return Task.CompletedTask;
            },
            (_, _, _) => Task.CompletedTask,
            CancellationToken.None);

        Assert.True(result.QuotaStopped);
        Assert.Equal(0, persisted);
        Assert.DoesNotContain(handler.Bodies, body => body.Contains("20260303", StringComparison.Ordinal));
        Assert.InRange(handler.Calls, 1, 8);
    }

    [Fact]
    public async Task Budget_refuses_a_block_of_four_when_three_remain()
    {
        using var tight = Client(new ProbeHandler(_ => Ok("[]")), budget: 3);
        Assert.False(tight.TryReserve(4));
        Assert.Equal(0, tight.Operations);
        Assert.True(tight.BudgetExhausted);

        var handler = new ProbeHandler(_ => Ok("[]"));
        using var client = Client(handler, budget: 4);
        var seen = new List<string>();
        var result = await new GoogleAdsCollector(client).RunAsync(
            GoogleAdsGranularity.Daily,
            Enumerable.Range(0, 8).Select(offset => new DateOnly(2026, 1, 1).AddDays(offset).ToString("yyyy-MM-dd")).ToArray(),
            (slice, days, _) =>
            {
                lock (seen)
                    seen.Add(days[0]);
                Assert.Empty(slice.Metrics);
                return Task.CompletedTask;
            },
            (_, _, _) => Task.CompletedTask,
            CancellationToken.None);

        Assert.True(result.BudgetStopped);
        Assert.Equal(0, result.FailedDays);
        Assert.Equal(["2026-01-01"], seen);
        Assert.Equal(4, handler.Calls);
        Assert.DoesNotContain(handler.Bodies, body => body.Contains("20260108", StringComparison.Ordinal));
    }

    private static GoogleAdsClient Client(HttpMessageHandler handler, int budget, Func<bool, CancellationToken, Task<string>>? token = null)
        => new(new HttpClient(handler), token ?? ((_, _) => Task.FromResult("token")), "123", "999", "dev", budget);

    private static HttpResponseMessage Ok(string json)
        => new(HttpStatusCode.OK) { Content = Json(json) };

    private static StringContent Json(string json)
        => new(json, Encoding.UTF8, "application/json");

    private sealed class ProbeHandler : HttpMessageHandler
    {
        private readonly Func<string, HttpResponseMessage> _reply;
        private int _inFlight;

        public ProbeHandler(Func<string, HttpResponseMessage> reply)
        {
            _reply = reply;
        }

        public int Calls { get; private set; }
        public int MaxInFlight { get; private set; }
        public List<string> Bodies { get; } = [];
        public List<string> DeveloperTokens { get; } = [];
        public List<string?> LoginCustomers { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var now = Interlocked.Increment(ref _inFlight);
            try
            {
                lock (Bodies)
                {
                    Calls++;
                    MaxInFlight = Math.Max(MaxInFlight, now);
                    DeveloperTokens.Add(request.Headers.GetValues("developer-token").Single());
                    LoginCustomers.Add(request.Headers.TryGetValues("login-customer-id", out var login) ? login.Single() : null);
                }

                var json = await request.Content!.ReadAsStringAsync(cancellationToken);
                using var document = JsonDocument.Parse(json);
                var query = document.RootElement.GetProperty("query").GetString() ?? "";
                lock (Bodies)
                    Bodies.Add(query);
                await Task.Delay(30, cancellationToken);
                return _reply(query);
            }
            finally
            {
                Interlocked.Decrement(ref _inFlight);
            }
        }
    }
}
