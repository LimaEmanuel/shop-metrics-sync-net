using System.Net;
using System.Text;
using Mkt.Sync.Adapters.RtbHouse;
using Mkt.Sync.Core.Limits;
using Mkt.Sync.Core.RtbHouse;

namespace Mkt.Sync.Tests;

public class RtbHouseFetchTests
{
    [Fact]
    public async Task Resource_limit_waits_for_the_header_window_and_the_third_stops_the_run()
    {
        var calls = 0;
        var waits = new List<TimeSpan>();
        using var gate = OpenGate();
        using var client = new RtbHouseClient(Http(Handler(_ =>
        {
            Interlocked.Increment(ref calls);
            var response = Json("""{"status":"error","message":"limit"}""", HttpStatusCode.TooManyRequests);
            response.Headers.TryAddWithoutValidation("X-Resource-Usage", "WORKER_TIME-60=10/10");
            return response;
        })), "a@b.co", "secret", gate, (wait, _) =>
        {
            waits.Add(wait);
            return Task.CompletedTask;
        });

        await Assert.ThrowsAsync<RtbHouseQuotaException>(() => client.SummaryAsync("adv", "2026-01-02", "2026-01-02", CancellationToken.None));
        Assert.Equal(3, calls);
        Assert.Equal(2, waits.Count);
        Assert.All(waits, wait => Assert.InRange(wait.TotalSeconds, 74, 76));
    }

    [Fact]
    public async Task A_group_by_refusal_is_not_retried_and_a_server_error_stops_at_four()
    {
        var groupCalls = 0;
        var groupWaits = 0;
        using var groupGate = OpenGate();
        using var groupClient = new RtbHouseClient(Http(Handler(_ =>
        {
            Interlocked.Increment(ref groupCalls);
            return Json("""{"status":"error","message":"Not all combinations are possible"}""", HttpStatusCode.BadRequest);
        })), "a@b.co", "secret", groupGate, (_, _) =>
        {
            Interlocked.Increment(ref groupWaits);
            return Task.CompletedTask;
        });
        await Assert.ThrowsAsync<RtbHouseGroupByException>(() => groupClient.StatsAsync(
            "adv", RtbHouseGranularity.Daily, "2026-01-02", "2026-01-02", null, CancellationToken.None));
        Assert.Equal(1, groupCalls);
        Assert.Equal(0, groupWaits);

        var serverCalls = 0;
        var serverWaits = new List<TimeSpan>();
        using var serverGate = OpenGate();
        using var serverClient = new RtbHouseClient(Http(Handler(_ =>
        {
            Interlocked.Increment(ref serverCalls);
            return Json("""{"status":"error","message":"later"}""", HttpStatusCode.InternalServerError);
        })), "a@b.co", "secret", serverGate, (wait, _) =>
        {
            serverWaits.Add(wait);
            return Task.CompletedTask;
        });
        await Assert.ThrowsAsync<RtbHouseIncompleteException>(() => serverClient.SummaryAsync("adv", "2026-01-02", "2026-01-02", CancellationToken.None));
        Assert.Equal(4, serverCalls);
        Assert.Equal(3, serverWaits.Count);
        Assert.InRange(serverWaits[0].TotalSeconds, 1.5, 2.1);
        Assert.InRange(serverWaits[1].TotalSeconds, 3.5, 4.1);
        Assert.InRange(serverWaits[2].TotalSeconds, 7.5, 8.1);
    }

    [Fact]
    public async Task Basic_auth_stays_out_of_the_url_and_stats_run_one_at_a_time()
    {
        string? authorization = null;
        var handler = Handler(request =>
        {
            authorization = request.Headers.Authorization?.ToString();
            var url = Uri.UnescapeDataString(request.RequestUri!.ToString());
            Assert.DoesNotContain("secret", url, StringComparison.Ordinal);
            Assert.Contains("utcOffsetHours=0", url, StringComparison.Ordinal);
            Assert.Contains("countConvention=ATTRIBUTED", url, StringComparison.Ordinal);
            Assert.Contains("groupBy=day-subcampaign-creative", url, StringComparison.Ordinal);
            return Json(Stats("2026-01-02", "camp", "cr", 1m, 10, 1, 1m, 8m));
        });
        using var gate = OpenGate();
        using var client = new RtbHouseClient(Http(handler), "a@b.co", "secret", gate, (_, _) => Task.CompletedTask);
        var rows = await client.StatsAsync("adv", RtbHouseGranularity.Daily, "2026-01-02", "2026-01-02", null, CancellationToken.None);

        Assert.Equal("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("a@b.co:secret")), authorization);
        Assert.Equal("camp", Assert.Single(rows).Subcampaign);
        Assert.DoesNotContain(handler.Urls, url => url.Contains("/conversions", StringComparison.Ordinal));

        var inflight = 0;
        var max = 0;
        using var heavyGate = OpenGate();
        using var heavy = new RtbHouseClient(Http(Handler(_ =>
        {
            var now = Interlocked.Increment(ref inflight);
            lock (handler)
            {
                if (now > max)
                    max = now;
            }

            Thread.Sleep(40);
            Interlocked.Decrement(ref inflight);
            return Json(Stats("2026-01-02", null, null, 1m, 1, 1, 0m, 0m));
        })), "a@b.co", "secret", heavyGate, (_, _) => Task.CompletedTask);
        await Task.WhenAll(
            heavy.SummaryAsync("adv", "2026-01-02", "2026-01-02", CancellationToken.None),
            heavy.StatsAsync("adv", RtbHouseGranularity.Daily, "2026-01-02", "2026-01-02", null, CancellationToken.None));
        Assert.Equal(1, max);
    }

    [Fact]
    public async Task A_spend_gap_does_not_persist_and_one_open_advertiser_holds_the_day()
    {
        var persisted = 0;
        var failed = 0;
        var collector = Collector((url, hash) =>
            url.Contains("/summary-stats", StringComparison.Ordinal)
                ? Json(Stats("2026-01-02", null, null, 10m, 10, 1, 1m, 8m))
                : Json(Stats("2026-01-02", "camp", "cr", 1m, 10, 1, 1m, 8m)));
        var result = await collector.RunAsync(
            RtbHouseGranularity.Daily,
            ["2026-01-02"],
            (_, _) => Task.CompletedTask,
            (_, _, _) =>
            {
                Interlocked.Increment(ref persisted);
                return Task.CompletedTask;
            },
            (_, _, _) =>
            {
                Interlocked.Increment(ref failed);
                return Task.CompletedTask;
            },
            CancellationToken.None);
        Assert.Equal(0, persisted);
        Assert.Equal(1, failed);
        Assert.Equal(1, result.FailedDays);

        var held = 0;
        var both = Collector((url, hash) =>
        {
            var cost = hash == "other" && url.Contains("/summary-stats", StringComparison.Ordinal) ? 10m : 1m;
            return Json(Stats("2026-01-02", url.Contains("/summary-stats", StringComparison.Ordinal) ? null : "camp", url.Contains("/summary-stats", StringComparison.Ordinal) ? null : "cr", cost, 10, 1, 1m, 8m));
        }, [new RtbHouseAdvertiserScope("adv", null, false), new RtbHouseAdvertiserScope("other", null, true)]);
        await both.RunAsync(
            RtbHouseGranularity.Daily,
            ["2026-01-02"],
            (_, _) => Task.CompletedTask,
            (_, _, _) =>
            {
                Interlocked.Increment(ref held);
                return Task.CompletedTask;
            },
            (_, _, _) => Task.CompletedTask,
            CancellationToken.None);
        Assert.Equal(0, held);
    }

    [Fact]
    public async Task A_refused_group_by_splits_by_subcampaign_and_a_missing_day_falls_back()
    {
        var sawFilter = false;
        RtbHouseSlice? split = null;
        var collector = Collector((url, _) =>
        {
            if (!url.Contains("/rtb-stats", StringComparison.Ordinal))
                return Json(Stats("2026-01-02", null, null, 1m, 10, 1, 1m, 8m));
            if (!url.Contains("subcampaigns=", StringComparison.Ordinal))
                return Json("""{"status":"error","message":"Not all combinations are possible"}""", HttpStatusCode.BadRequest);
            sawFilter = true;
            return Json(Stats("2026-01-02", "camp", "cr", 1m, 10, 1, 1m, 8m));
        });
        await collector.RunAsync(
            RtbHouseGranularity.Daily,
            ["2026-01-02"],
            (_, _) => Task.CompletedTask,
            (found, _, _) =>
            {
                split = found;
                return Task.CompletedTask;
            },
            (_, message, _) => throw new InvalidOperationException(message),
            CancellationToken.None);
        Assert.True(sawFilter);
        Assert.Equal("camp", Assert.Single(split!.Metrics, metric => metric.EntityLevel == "campaign").CampaignPlatformId);
        Assert.Equal("purchase", Assert.Single(split.Conversions).ConversionAction);

        var days = new List<string>();
        var wide = Collector((url, _) =>
        {
            var day = DayIn(url);
            var wideRange = url.Contains("dayFrom=2026-01-02", StringComparison.Ordinal)
                && url.Contains("dayTo=2026-01-03", StringComparison.Ordinal);
            if (url.Contains("/rtb-stats", StringComparison.Ordinal) && wideRange)
                return Json(Stats("2026-01-02", "camp", "cr", 1m, 10, 1, 0m, 0m));
            if (url.Contains("/summary-stats", StringComparison.Ordinal) && wideRange)
            {
                return Json(
                    "{\"status\":\"ok\",\"data\":["
                    + Row("2026-01-02", null, null, 1m, 10, 1, 0m, 0m)
                    + ","
                    + Row("2026-01-03", null, null, 1m, 10, 1, 0m, 0m)
                    + "]}");
            }

            return Json(Stats(day, url.Contains("/summary-stats", StringComparison.Ordinal) ? null : "camp", url.Contains("/summary-stats", StringComparison.Ordinal) ? null : "cr", 1m, 10, 1, 0m, 0m));
        });
        var failed = 0;
        await wide.RunAsync(
            RtbHouseGranularity.Daily,
            ["2026-01-02", "2026-01-03"],
            (_, _) => Task.CompletedTask,
            (_, block, _) =>
            {
                days.AddRange(block);
                return Task.CompletedTask;
            },
            (_, _, _) =>
            {
                Interlocked.Increment(ref failed);
                return Task.CompletedTask;
            },
            CancellationToken.None);
        Assert.Equal(["2026-01-02", "2026-01-03"], days);
        Assert.Equal(0, failed);
    }

    [Fact]
    public async Task An_illegible_hour_does_not_persist_and_a_zero_day_is_validated()
    {
        var persisted = 0;
        var failed = 0;
        var hourly = Collector((_, _) => Json(Stats("2026-01-02", "camp", "cr", 1m, 10, 1, 0m, 0m)));
        await hourly.RunAsync(
            RtbHouseGranularity.Hourly,
            ["2026-01-02"],
            (_, _) => Task.CompletedTask,
            (_, _, _) =>
            {
                Interlocked.Increment(ref persisted);
                return Task.CompletedTask;
            },
            (_, _, _) =>
            {
                Interlocked.Increment(ref failed);
                return Task.CompletedTask;
            },
            CancellationToken.None);
        Assert.Equal(0, persisted);
        Assert.Equal(1, failed);

        RtbHouseSlice? empty = null;
        var quiet = Collector((_, _) => Json("""{"status":"ok","data":[]}"""));
        await quiet.RunAsync(
            RtbHouseGranularity.Daily,
            ["2026-01-02"],
            (_, _) => Task.CompletedTask,
            (found, _, _) =>
            {
                empty = found;
                return Task.CompletedTask;
            },
            (_, message, _) => throw new InvalidOperationException(message),
            CancellationToken.None);
        Assert.Contains("2026-01-02", empty!.ValidatedDays);
        Assert.Empty(empty.Metrics);
        Assert.Empty(empty.Conversions);
    }

    private static RtbHouseCollector Collector(
        Func<string, string, HttpResponseMessage> stats,
        IReadOnlyList<RtbHouseAdvertiserScope>? advertisers = null)
    {
        var scopes = advertisers ?? [new RtbHouseAdvertiserScope("adv", null, false)];
        var handler = Handler(request =>
        {
            var url = Uri.UnescapeDataString(request.RequestUri!.ToString());
            if (url.Contains("/conversions", StringComparison.Ordinal))
                throw new InvalidOperationException("A lista de conversions não entra na coleta.");
            var hash = HashIn(url);
            if (url.Contains("/campaigns", StringComparison.Ordinal))
                return Json("""{"status":"ok","data":[{"hash":"camp","name":"Campanha","status":"ACTIVE","campaignType":"PERFORMANCE","creativeIds":["cr"]}]}""");
            if (url.Contains("/rtb-creatives", StringComparison.Ordinal))
                return Json("""{"status":"ok","data":[{"hash":"cr","status":"READY","names":{"business":"Banner"}}]}""");
            if (url.Contains("/summary-stats", StringComparison.Ordinal) || url.Contains("/rtb-stats", StringComparison.Ordinal))
                return stats(url, hash);
            return Json("{\"status\":\"ok\",\"data\":{\"hash\":\"" + hash + "\",\"name\":\"Loja\",\"currency\":\"BRL\"}}");
        });
        var client = new RtbHouseClient(Http(handler), "a@b.co", "secret", OpenGate(), (_, _) => Task.CompletedTask);
        return new RtbHouseCollector(client, scopes);
    }

    private static string HashIn(string url)
    {
        const string marker = "/advertisers/";
        var start = url.IndexOf(marker, StringComparison.Ordinal);
        if (start < 0)
            return "adv";
        var tail = url[(start + marker.Length)..];
        var end = tail.IndexOfAny(['/', '?']);
        return end < 0 ? tail : tail[..end];
    }

    private static string DayIn(string url)
    {
        const string marker = "dayFrom=";
        var start = url.IndexOf(marker, StringComparison.Ordinal);
        return start < 0 ? "2026-01-02" : url.Substring(start + marker.Length, 10);
    }

    private static string Stats(string day, string? subcampaign, string? creative, decimal cost, long impressions, long clicks, decimal conversions, decimal value)
        => "{\"status\":\"ok\",\"data\":[" + Row(day, subcampaign, creative, cost, impressions, clicks, conversions, value) + "]}";

    private static string Row(string day, string? subcampaign, string? creative, decimal cost, long impressions, long clicks, decimal conversions, decimal value)
    {
        var fields = new List<string> { "\"day\":\"" + day + "\"" };
        if (subcampaign is not null)
            fields.Add("\"subcampaign\":\"" + subcampaign + "\"");
        if (creative is not null)
            fields.Add("\"creative\":\"" + creative + "\"");
        fields.Add("\"campaignCost\":" + cost.ToString(System.Globalization.CultureInfo.InvariantCulture));
        fields.Add("\"impsCount\":" + impressions.ToString(System.Globalization.CultureInfo.InvariantCulture));
        fields.Add("\"clicksCount\":" + clicks.ToString(System.Globalization.CultureInfo.InvariantCulture));
        fields.Add("\"conversionsCount\":" + conversions.ToString(System.Globalization.CultureInfo.InvariantCulture));
        fields.Add("\"conversionsValue\":" + value.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return "{" + string.Join(",", fields) + "}";
    }

    private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK)
        => new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static RateGate OpenGate()
        => new(new RateLimits(100, 1000, null, TimeSpan.Zero) { MinWait = TimeSpan.Zero });

    private static HttpClient Http(HttpMessageHandler handler)
        => new(handler) { Timeout = Timeout.InfiniteTimeSpan };

    private sealed class ProbeHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _next;

        public ProbeHandler(Func<HttpRequestMessage, HttpResponseMessage> next) => _next = next;

        public List<string> Urls { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Urls.Add(request.RequestUri?.ToString() ?? "");
            return Task.FromResult(_next(request));
        }
    }

    private static ProbeHandler Handler(Func<HttpRequestMessage, HttpResponseMessage> next)
        => new(next);
}
