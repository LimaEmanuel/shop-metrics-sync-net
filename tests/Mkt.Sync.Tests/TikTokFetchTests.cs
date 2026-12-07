using System.Net;
using System.Text;
using Mkt.Sync.Adapters.TikTok;
using Mkt.Sync.Core.Limits;
using Mkt.Sync.Core.TikTok;

namespace Mkt.Sync.Tests;

public class TikTokFetchTests
{
    [Fact]
    public async Task App_limit_waits_and_the_retry_is_the_payload_that_counts()
    {
        var calls = 0;
        var waits = new List<TimeSpan>();
        var handler = Handler(_ =>
        {
            var call = Interlocked.Increment(ref calls);
            return call == 1
                ? Json("""{"code":40100,"message":"Too many requests","data":{}}""")
                : Json(Report(1, 1, 1, "1.00", Row("9", "stat_time_day", "2026-01-02 00:00:00", "1.00")));
        });
        using var gate = OpenGate();
        using var client = new TikTokClient(Http(handler), "token-secreto", gate, (wait, _) =>
        {
            waits.Add(wait);
            return Task.CompletedTask;
        });

        var report = await client.GetReportAsync(
            TikTokRules.CampaignMetricsQuery("1", TikTokGranularity.Daily, "2026-01-02", "2026-01-02", null),
            CancellationToken.None);

        Assert.Equal("9", Assert.Single(report.Rows).CampaignId);
        Assert.Equal(2, calls);
        Assert.InRange(Assert.Single(waits).TotalSeconds, 300, 316);
        Assert.All(handler.Tokens, token => Assert.Equal("token-secreto", token));
        Assert.Equal(2, handler.Tokens.Count);
        Assert.DoesNotContain("token-secreto", handler.Urls[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_parameter_error_is_not_retried_and_four_app_limits_stop_the_run()
    {
        var parameterCalls = 0;
        var parameterWaits = 0;
        using var parameterGate = OpenGate();
        using var parameterClient = new TikTokClient(
            Http(Handler(_ =>
            {
                Interlocked.Increment(ref parameterCalls);
                return Json("""{"code":40002,"message":"campo"}""");
            })),
            "token",
            parameterGate,
            (_, _) =>
            {
                Interlocked.Increment(ref parameterWaits);
                return Task.CompletedTask;
            });
        await Assert.ThrowsAsync<TikTokParameterException>(() => parameterClient.GetReportAsync(
            TikTokRules.AdvertiserSpendQuery("1", "2026-01-02", "2026-01-02"),
            CancellationToken.None));
        Assert.Equal(1, parameterCalls);
        Assert.Equal(0, parameterWaits);

        var quotaCalls = 0;
        var quotaWaits = 0;
        using var quotaGate = OpenGate();
        using var quotaClient = new TikTokClient(
            Http(Handler(_ =>
            {
                Interlocked.Increment(ref quotaCalls);
                return Json("""{"code":40100,"message":"Too many requests"}""");
            })),
            "token",
            quotaGate,
            (_, _) =>
            {
                Interlocked.Increment(ref quotaWaits);
                return Task.CompletedTask;
            });
        await Assert.ThrowsAsync<TikTokQuotaException>(() => quotaClient.GetReportAsync(
            TikTokRules.CampaignMetricsQuery("1", TikTokGranularity.Daily, "2026-01-02", "2026-01-02", null),
            CancellationToken.None));
        Assert.Equal(4, quotaCalls);
        Assert.Equal(3, quotaWaits);
    }

    [Fact]
    public async Task Pages_run_together_and_keep_order_until_the_total_changes()
    {
        var inflight = 0;
        var max = 0;
        var unstable = 0;
        var maxGate = new object();
        using var gate = OpenGate();
        using var client = new TikTokClient(Http(Handler(request =>
        {
            var url = Uri.UnescapeDataString(request.RequestUri!.ToString());
            var page = PageOf(url);
            if (page == 1)
                return Json(Report(1, 3, 3, "3.00", Row("1", "stat_time_day", "2026-01-02 00:00:00", "1.00")));

            var now = Interlocked.Increment(ref inflight);
            lock (maxGate)
            {
                if (now > max)
                    max = now;
            }

            Thread.Sleep(40);
            Interlocked.Decrement(ref inflight);
            if (page == 2 && Interlocked.Increment(ref unstable) == 1)
                return Json(Report(2, 4, 9, null, Row("2", "stat_time_day", "2026-01-02 00:00:00", "1.00")));
            return Json(Report(page, 3, 3, null, Row(page.ToString(), "stat_time_day", "2026-01-02 00:00:00", "1.00")));
        })), "token", gate, (_, _) => Task.CompletedTask);

        var report = await client.GetReportAsync(
            TikTokRules.CampaignMetricsQuery("1", TikTokGranularity.Daily, "2026-01-02", "2026-01-02", null),
            CancellationToken.None);

        Assert.True(max >= 2);
        Assert.Equal(new[] { "1", "2", "3" }, report.Rows.Select(row => row.CampaignId ?? "").ToArray());
        Assert.Equal(3, report.TotalNumber);
    }

    [Fact]
    public async Task A_second_unstable_total_does_not_become_a_report()
    {
        using var gate = OpenGate();
        using var client = new TikTokClient(Http(Handler(request =>
        {
            var page = PageOf(Uri.UnescapeDataString(request.RequestUri!.ToString()));
            var total = page == 1 ? 2 : 9;
            return Json(Report(page, 2, total, "1.00", Row("9", "stat_time_day", "2026-01-02 00:00:00", "1.00")));
        })), "token", gate, (_, _) => Task.CompletedTask);

        await Assert.ThrowsAsync<TikTokIncompleteException>(() => client.GetReportAsync(
            TikTokRules.CampaignMetricsQuery("1", TikTokGranularity.Daily, "2026-01-02", "2026-01-02", null),
            CancellationToken.None));
    }

    [Fact]
    public async Task A_missing_page_a_spend_gap_and_a_bad_hour_do_not_persist()
    {
        await AssertNotPersisted(url =>
            url.Contains("page=2", StringComparison.Ordinal)
                ? Json("""{"code":40002,"message":"página quebrada"}""")
                : Day("2026-01-02", "stat_time_day", "2026-01-02 00:00:00", pages: 2, spend: "1.00"));

        await AssertNotPersisted(url =>
            url.Contains("AUCTION_ADVERTISER", StringComparison.Ordinal)
                ? Json(Report(1, 1, 1, "10.00", Advertiser("2026-01-02", "10.00")))
                : Day("2026-01-02", "stat_time_day", "2026-01-02 00:00:00", pages: 1, spend: "1.00"));

        await AssertNotPersisted(
            _ => Day("2026-01-02", "stat_time_hour", "ontem", pages: 1, spend: "1.00"),
            TikTokGranularity.Hourly);
    }

    [Fact]
    public async Task Truncation_splits_by_campaign_and_a_wide_block_falls_back_to_the_day()
    {
        TikTokSlice? split = null;
        var sawIds = false;
        var collector = Collector(url =>
        {
            if (url.Contains("campaign_ids", StringComparison.Ordinal))
            {
                sawIds = true;
                return Day("2026-01-02", "stat_time_day", "2026-01-02 00:00:00", pages: 1, spend: "1.00");
            }

            if (url.Contains("/report/integrated/get/", StringComparison.Ordinal)
                && url.Contains("AUCTION_CAMPAIGN", StringComparison.Ordinal))
            {
                var response = Day("2026-01-02", "stat_time_day", "2026-01-02 00:00:00", pages: 1, spend: "1.00");
                response.Headers.TryAddWithoutValidation("X-Tt-Ads-Throttle", "Number of ad ids is equal or more than 20k");
                return response;
            }

            return Day("2026-01-02", "stat_time_day", "2026-01-02 00:00:00", pages: 1, spend: "1.00");
        });
        await collector.RunAsync(
            TikTokGranularity.Daily,
            ["2026-01-02"],
            (found, _, _) =>
            {
                split = found;
                return Task.CompletedTask;
            },
            (_, _, _) => Task.CompletedTask,
            CancellationToken.None);
        Assert.True(sawIds);
        Assert.NotNull(split);
        Assert.Equal("9", Assert.Single(split!.Metrics).CampaignPlatformId);
        Assert.Contains(split.Conversions, row => row.ConversionAction == "purchase");

        var days = new List<string>();
        var wide = Collector(url =>
            url.Contains("start_date=2026-01-02", StringComparison.Ordinal) && url.Contains("end_date=2026-01-03", StringComparison.Ordinal)
                && url.Contains("AUCTION_CAMPAIGN", StringComparison.Ordinal)
                ? Json("""{"code":40067,"message":"too large"}""")
                : Day(DayIn(url), "stat_time_day", DayIn(url) + " 00:00:00", pages: 1, spend: "1.00"));
        var failed = 0;
        await wide.RunAsync(
            TikTokGranularity.Daily,
            ["2026-01-02", "2026-01-03"],
            (slice, block, _) =>
            {
                days.AddRange(block);
                Assert.Contains(block[0], slice.ValidatedDays);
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
    public async Task Hourly_does_not_request_or_keep_the_daily_funnel()
    {
        var funnel = false;
        TikTokSlice? slice = null;
        var collector = Collector(url =>
        {
            if (url.Contains("web_event_add_to_cart", StringComparison.Ordinal))
                funnel = true;
            return Day("2026-01-02", "stat_time_hour", "2026-01-02 14:00:00", pages: 1, spend: "1.00");
        });

        await collector.RunAsync(
            TikTokGranularity.Hourly,
            ["2026-01-02"],
            (found, _, _) =>
            {
                slice = found;
                return Task.CompletedTask;
            },
            (_, _, _) => throw new InvalidOperationException("O horário fechado não devia falhar."),
            CancellationToken.None);

        Assert.False(funnel);
        Assert.Equal(14, Assert.Single(slice!.Metrics).Hour);
        Assert.Empty(slice.Conversions);
    }

    private static async Task AssertNotPersisted(
        Func<string, HttpResponseMessage> route,
        TikTokGranularity granularity = TikTokGranularity.Daily)
    {
        var persisted = 0;
        var failed = 0;
        var collector = Collector(route);
        var result = await collector.RunAsync(
            granularity,
            ["2026-01-02"],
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
    }

    private static TikTokCollector Collector(Func<string, HttpResponseMessage> route)
    {
        var handler = Handler(request => route(Uri.UnescapeDataString(request.RequestUri!.ToString())));
        var client = new TikTokClient(Http(handler), "token", OpenGate(), (_, _) => Task.CompletedTask);
        return new TikTokCollector(client, "1");
    }

    private static HttpResponseMessage Day(string day, string statField, string stat, int pages, string spend)
        => Json(Report(1, pages, 1, spend, Row("9", statField, stat, spend)));

    private static string DayIn(string url)
    {
        const string marker = "start_date=";
        var start = url.IndexOf(marker, StringComparison.Ordinal);
        return start < 0 ? "2026-01-02" : url.Substring(start + marker.Length, 10);
    }

    private static int PageOf(string url)
    {
        const string marker = "page=";
        var start = url.IndexOf(marker, StringComparison.Ordinal);
        if (start < 0)
            return 1;
        var tail = url[(start + marker.Length)..];
        var end = tail.IndexOf('&');
        var text = end < 0 ? tail : tail[..end];
        return int.Parse(text, System.Globalization.CultureInfo.InvariantCulture);
    }

    private static string Row(string campaign, string field, string stat, string spend)
        => "{\"dimensions\":{\"campaign_id\":\"" + campaign + "\",\"" + field + "\":\"" + stat + "\"},\"metrics\":{"
            + "\"campaign_name\":\"Campanha\",\"spend\":\"" + spend + "\",\"impressions\":\"10\",\"clicks\":\"1\","
            + "\"conversion\":\"1\",\"complete_payment\":\"2\",\"total_complete_payment_rate\":\"8\","
            + "\"web_event_add_to_cart\":\"1\",\"initiate_checkout\":\"1\"}}";

    private static string Advertiser(string day, string spend)
        => "{\"dimensions\":{\"advertiser_id\":\"1\",\"stat_time_day\":\"" + day + " 00:00:00\"},\"metrics\":{\"spend\":\"" + spend + "\"}}";

    private static string Report(int page, int pages, int total, string? spend, string list)
    {
        var totals = spend is null ? "" : ",\"total_metrics\":{\"spend\":\"" + spend + "\"}";
        return "{\"code\":0,\"message\":\"OK\",\"data\":{\"page_info\":{\"page\":"
            + page.ToString(System.Globalization.CultureInfo.InvariantCulture)
            + ",\"total_page\":" + pages.ToString(System.Globalization.CultureInfo.InvariantCulture)
            + ",\"total_number\":" + total.ToString(System.Globalization.CultureInfo.InvariantCulture)
            + "}" + totals + ",\"list\":[" + list + "]}}";
    }

    private static HttpResponseMessage Json(string body)
        => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static RateGate OpenGate()
        => new(new RateLimits(100, 1000, null, TimeSpan.Zero) { MinWait = TimeSpan.Zero });

    private static HttpClient Http(HttpMessageHandler handler)
        => new(handler) { Timeout = Timeout.InfiniteTimeSpan };

    private sealed class ProbeHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _next;
        private readonly object _gate = new();

        public ProbeHandler(Func<HttpRequestMessage, HttpResponseMessage> next) => _next = next;

        public List<string> Tokens { get; } = [];

        public List<string> Urls { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                Urls.Add(request.RequestUri?.ToString() ?? "");
                if (request.Headers.TryGetValues("Access-Token", out var values))
                    Tokens.Add(values.First() ?? "");
            }

            var url = Uri.UnescapeDataString(request.RequestUri?.ToString() ?? "");
            if (url.Contains("/advertiser/info/", StringComparison.Ordinal))
                return Task.FromResult(Json("""{"code":0,"message":"OK","data":{"list":[{"currency":"BRL"}]}}"""));
            if (url.Contains("/campaign/get/", StringComparison.Ordinal))
            {
                return Task.FromResult(Json(
                    "{\"code\":0,\"message\":\"OK\",\"data\":{\"page_info\":{\"page\":1,\"total_page\":1,\"total_number\":1},\"list\":["
                    + "{\"campaign_id\":\"9\",\"campaign_name\":\"Campanha\",\"operation_status\":\"ENABLE\",\"objective_type\":\"TRAFFIC\"}]}}"));
            }

            return Task.FromResult(_next(request));
        }
    }

    private static ProbeHandler Handler(Func<HttpRequestMessage, HttpResponseMessage> next)
        => new(next);
}
