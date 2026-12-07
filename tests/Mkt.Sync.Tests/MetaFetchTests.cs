using System.Net;
using System.Text;
using System.Text.Json;
using Mkt.Sync.Adapters.Meta;
using Mkt.Sync.Core.Meta;

namespace Mkt.Sync.Tests;

public class MetaFetchTests
{
    [Fact]
    public async Task Rate_limit_waits_and_the_retry_is_the_payload_that_counts()
    {
        var calls = 0;
        var waiting = 0;
        var events = new List<string>();
        var handler = new ProbeHandler(request =>
        {
            if (Volatile.Read(ref waiting) != 0)
                throw new InvalidOperationException("Chamada saiu durante a espera.");
            lock (events)
                events.Add("call");
            var call = Interlocked.Increment(ref calls);
            if (call == 1)
            {
                var response = new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = Json("""{"error":{"code":80004,"message":"limit"}}"""),
                };
                response.Headers.TryAddWithoutValidation(
                    "x-business-use-case-usage",
                    """{"1":[{"call_count":96,"total_cputime":10,"total_time":10,"estimated_time_to_regain_access":2}]}""");
                return response;
            }

            return Ok("""{"data":[{"spend":"1.50"}]}""");
        });
        using var pace = Pace(events, () => Volatile.Read(ref waiting), value => Volatile.Write(ref waiting, value));
        using var client = new MetaClient(Http(handler), "token", pace);

        var page = await client.GetAsync("https://graph.facebook.com/v25.0/act_1/insights", "gasto", heavy: true, CancellationToken.None);

        Assert.Equal("1.50", page.GetProperty("data")[0].GetProperty("spend").GetString());
        Assert.Equal(["call", "wait:135", "call"], events);
        Assert.Equal(2, handler.Calls);
        Assert.All(handler.Authorizations, value => Assert.Equal("Bearer token", value));
    }

    [Fact]
    public async Task High_usage_on_a_good_page_holds_the_next_page()
    {
        var waiting = 0;
        var events = new List<string>();
        var handler = new ProbeHandler(request =>
        {
            if (Volatile.Read(ref waiting) != 0)
                throw new InvalidOperationException("Chamada saiu durante a espera.");
            lock (events)
                events.Add("call");
            var url = request.RequestUri!.ToString();
            if (!url.Contains("after=2", StringComparison.Ordinal))
            {
                var response = Ok("""{"data":[{"spend":"1"}],"paging":{"next":"https://graph.facebook.com/v25.0/act_1/insights?after=2"}}""");
                response.Headers.TryAddWithoutValidation(
                    "x-business-use-case-usage",
                    """{"1":[{"call_count":80,"total_cputime":10,"total_time":10,"estimated_time_to_regain_access":0}]}""");
                return response;
            }

            return Ok("""{"data":[{"spend":"2"}]}""");
        });
        using var pace = Pace(events, () => Volatile.Read(ref waiting), value => Volatile.Write(ref waiting, value));
        using var client = new MetaClient(Http(handler), "token", pace);

        var rows = await client.GetPagesAsync("https://graph.facebook.com/v25.0/act_1/insights?page=1", "páginas", heavy: true, CancellationToken.None);

        Assert.Equal(2, rows.Count);
        Assert.Equal(["call", "wait:15", "call"], events);
    }

    [Fact]
    public async Task A_page_that_fails_in_the_middle_does_not_produce_a_slice()
    {
        var handler = Handler((url, _) =>
        {
            if (url.Contains("fields=spend", StringComparison.Ordinal))
                return Ok("""{"data":[{"date_start":"2026-01-02","spend":"1.00"}]}""");
            if (url.Contains("after=cursor", StringComparison.Ordinal))
                return Error(HttpStatusCode.BadRequest, 100, "página quebrada");
            return Ok("""
                {"data":[{"date_start":"2026-01-02","campaign_id":"9","adset_id":"8","ad_id":"7","impressions":"1","spend":"1.00"}],
                 "paging":{"next":"https://graph.facebook.com/v25.0/act_1/insights?after=cursor"}}
                """);
        });
        var persisted = 0;
        var failed = 0;
        var collector = Collector(handler, ["act_1"]);

        var result = await collector.RunAsync(
            MetaGranularity.Daily,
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

    [Fact]
    public async Task Spend_gap_hourly_actions_and_thruplay_do_not_persist()
    {
        await AssertNotPersisted(Handler((url, _) =>
        {
            if (url.Contains("fields=spend&", StringComparison.Ordinal))
                return Ok("""{"data":[{"date_start":"2026-01-02","spend":"10.00"}]}""");
            return Ok(Delivery("1.00", video: false));
        }));

        await AssertNotPersisted(Handler((url, _) =>
        {
            if (url.Contains("fields=spend&", StringComparison.Ordinal))
                return Ok("""{"data":[{"date_start":"2026-01-02","spend":"1.00"}]}""");
            if (url.Contains("video_thruplay", StringComparison.Ordinal))
                return Error(HttpStatusCode.BadRequest, 100, "thruplay indisponível");
            return Ok(Delivery("1.00", video: true));
        }));

        await AssertNotPersisted(Handler((url, _) =>
        {
            if (url.Contains("fields=spend&", StringComparison.Ordinal))
                return Ok("""{"data":[{"date_start":"2026-01-02","spend":"1.00"}]}""");
            if (url.Contains("breakdowns=hourly", StringComparison.Ordinal) && url.Contains("actions", StringComparison.Ordinal))
                return Error(HttpStatusCode.BadRequest, 100, "actions indisponíveis");
            return Ok("""
                {"data":[{"date_start":"2026-01-02","campaign_id":"9","campaign_name":"C","impressions":"10","spend":"1.00","hourly_stats_aggregated_by_advertiser_time_zone":"3:00:00 - 3:59:59"}]}
                """);
        }), MetaGranularity.Hourly);
    }

    [Fact]
    public async Task Volume_splits_by_campaign_without_dropping_video_fields()
    {
        var handler = Handler((url, method) =>
        {
            if (url.Contains("fields=spend&", StringComparison.Ordinal))
                return Ok("""{"data":[{"date_start":"2026-01-02","spend":"1.00"}]}""");
            if (url.Contains("/act_1/insights", StringComparison.Ordinal) && url.Contains("level=ad", StringComparison.Ordinal))
                return Error(HttpStatusCode.BadRequest, 1, "Please reduce the amount of data you're asking for");
            if (url.Contains("fields=campaign_id", StringComparison.Ordinal))
                return Ok("""{"data":[{"campaign_id":"9","date_start":"2026-01-02"}]}""");
            if (url.Contains("/9/insights", StringComparison.Ordinal))
            {
                Assert.Contains("video_p25_watched_actions", url, StringComparison.Ordinal);
                Assert.Contains("video_p100_watched_actions", url, StringComparison.Ordinal);
                return Ok(Delivery("1.00", video: false));
            }

            return Entities(url);
        });
        MetaSlice? slice = null;
        var collector = Collector(handler, ["act_1"]);

        await collector.RunAsync(
            MetaGranularity.Daily,
            ["2026-01-02"],
            (found, _, _) =>
            {
                slice = found;
                return Task.CompletedTask;
            },
            (_, _, _) => Task.CompletedTask,
            CancellationToken.None);

        Assert.NotNull(slice);
        Assert.Equal(2m, Assert.Single(slice.Metrics).Conversions);
        Assert.Contains("\"adAccountId\":\"1\"", slice.Entities.Single(entity => entity.EntityType == "campaign").PlatformDataJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Async_report_keeps_video_fields_and_a_failed_job_does_not_persist()
    {
        var posts = new List<string>();
        var handler = new ProbeHandler(request =>
        {
            var url = request.RequestUri!.ToString();
            var body = request.Content is null ? "" : request.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            if (request.Method == HttpMethod.Post)
            {
                posts.Add(url + " " + body);
                return Ok("""{"report_run_id":"555"}""");
            }

            if (url.Contains("async_status", StringComparison.Ordinal))
                return Ok("""{"id":"555","async_status":"Job Completed"}""");
            if (url.Contains("/555/insights", StringComparison.Ordinal))
                return Ok(Delivery("1.00", video: false));
            if (url.Contains("fields=spend&", StringComparison.Ordinal))
                return Ok("""{"data":[{"date_start":"2026-01-02","spend":"1.00"}]}""");
            if (url.Contains("/act_1/insights", StringComparison.Ordinal) && url.Contains("level=ad&", StringComparison.Ordinal))
                return Error(HttpStatusCode.BadRequest, 1, "Please reduce the amount of data you're asking for");
            if (url.Contains("fields=campaign_id&", StringComparison.Ordinal))
                return Ok("""{"data":[{"campaign_id":"9"}]}""");
            if (url.Contains("/9/insights", StringComparison.Ordinal) && url.Contains("level=ad&", StringComparison.Ordinal))
                return Error(HttpStatusCode.BadRequest, 1, "Please reduce the amount of data you're asking for");
            if (url.Contains("/9/insights", StringComparison.Ordinal) && url.Contains("level=adset", StringComparison.Ordinal))
                return Ok("""{"data":[{"adset_id":"8"}]}""");
            if (url.Contains("/8/insights", StringComparison.Ordinal) && url.Contains("level=ad&", StringComparison.Ordinal))
                return Error(HttpStatusCode.BadRequest, 1, "Please reduce the amount of data you're asking for");
            return Entities(url);
        });
        MetaSlice? slice = null;
        var collector = Collector(handler, ["act_1"]);
        await collector.RunAsync(
            MetaGranularity.Daily,
            ["2026-01-02"],
            (found, _, _) =>
            {
                slice = found;
                return Task.CompletedTask;
            },
            (_, message, _) => throw new InvalidOperationException(message),
            CancellationToken.None);

        Assert.NotNull(slice);
        Assert.Contains("video_p25_watched_actions", Assert.Single(posts), StringComparison.Ordinal);
        Assert.Contains("/8/insights", posts[0], StringComparison.Ordinal);
        Assert.Equal(1m, Assert.Single(slice.Metrics).Spend);

        posts.Clear();
        var failedJob = new ProbeHandler(request =>
        {
            var url = request.RequestUri!.ToString();
            if (request.Method == HttpMethod.Post)
                return Ok("""{"report_run_id":"555"}""");
            if (url.Contains("async_status", StringComparison.Ordinal))
                return Ok("""{"id":"555","async_status":"Job Failed"}""");
            if (url.Contains("fields=spend&", StringComparison.Ordinal))
                return Ok("""{"data":[{"date_start":"2026-01-02","spend":"1.00"}]}""");
            if (url.Contains("level=ad&", StringComparison.Ordinal))
                return Error(HttpStatusCode.BadRequest, 1, "Please reduce the amount of data you're asking for");
            if (url.Contains("fields=campaign_id&", StringComparison.Ordinal))
                return Ok("""{"data":[{"campaign_id":"9"}]}""");
            if (url.Contains("level=adset", StringComparison.Ordinal))
                return Ok("""{"data":[{"adset_id":"8"}]}""");
            return Ok("""{"data":[]}""");
        });
        await AssertNotPersisted(failedJob);
    }

    [Fact]
    public async Task Second_ad_account_failure_does_not_persist_the_first()
    {
        var handler = Handler((url, _) =>
        {
            if (url.Contains("act_2", StringComparison.Ordinal))
                return Error(HttpStatusCode.Forbidden, 10, "permission");
            return Ok("""{"data":[]}""");
        });
        var persisted = 0;
        var collector = Collector(handler, ["act_1", "act_2"]);

        var result = await collector.RunAsync(
            MetaGranularity.Daily,
            ["2026-01-02"],
            (_, _, _) =>
            {
                Interlocked.Increment(ref persisted);
                return Task.CompletedTask;
            },
            (_, _, _) => Task.CompletedTask,
            CancellationToken.None);

        Assert.Equal(0, persisted);
        Assert.True(result.Stopped);
        Assert.Equal(1, result.FailedDays);
    }

    [Fact]
    public async Task A_closed_day_in_a_block_is_kept_and_the_open_one_is_not()
    {
        var handler = Handler((url, _) =>
        {
            var day = DayOf(url);
            if (url.Contains("fields=spend&", StringComparison.Ordinal))
            {
                var spend = day == "2026-01-02" ? "5.00" : day == "2026-01-01" ? "1.00" : null;
                if (spend is null)
                {
                    return Ok("""
                        {"data":[{"date_start":"2026-01-01","spend":"1.00"},{"date_start":"2026-01-02","spend":"5.00"}]}
                        """);
                }

                return Ok("{\"data\":[{\"date_start\":\"" + day + "\",\"spend\":\"" + spend + "\"}]}");
            }

            if (url.Contains("level=ad", StringComparison.Ordinal))
            {
                var only = DayOf(url);
                if (only == "2026-01-01")
                    return Ok(OneDay("2026-01-01", "1.00"));
                if (only == "2026-01-02")
                    return Ok(OneDay("2026-01-02", "1.00"));
                return Ok(BothDays());
            }

            return Entities(url);
        });
        var persisted = new List<string>();
        var failed = new List<string>();
        var collector = Collector(handler, ["act_1"]);

        await collector.RunAsync(
            MetaGranularity.Daily,
            ["2026-01-01", "2026-01-02"],
            (_, days, _) =>
            {
                lock (persisted)
                    persisted.AddRange(days);
                return Task.CompletedTask;
            },
            (days, _, _) =>
            {
                lock (failed)
                    failed.AddRange(days);
                return Task.CompletedTask;
            },
            CancellationToken.None);

        Assert.Equal(["2026-01-01"], persisted);
        Assert.Equal(["2026-01-02"], failed);
    }

    private static async Task AssertNotPersisted(ProbeHandler handler, MetaGranularity granularity = MetaGranularity.Daily)
    {
        var persisted = 0;
        var failed = 0;
        var collector = Collector(handler, ["act_1"]);
        await collector.RunAsync(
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
        Assert.True(failed > 0);
    }

    private static MetaCollector Collector(ProbeHandler handler, IReadOnlyList<string> accounts)
    {
        var events = new List<string>();
        var waiting = 0;
        var pace = Pace(events, () => Volatile.Read(ref waiting), value => Volatile.Write(ref waiting, value));
        var client = new MetaClient(Http(handler), "token", pace);
        return new MetaCollector(client, accounts);
    }

    private static MetaPace Pace(List<string> events, Func<int> waiting, Action<int> setWaiting)
    {
        var clock = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        return new MetaPace(
            () => clock,
            (wait, _) =>
            {
                setWaiting(1);
                try
                {
                    if (events.Count > 30)
                        throw new InvalidOperationException("Espera demais.");
                    lock (events)
                        events.Add("wait:" + wait.TotalSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    clock = clock.Add(wait);
                    return Task.CompletedTask;
                }
                finally
                {
                    setWaiting(0);
                }
            });
    }

    private static ProbeHandler Handler(Func<string, HttpMethod, HttpResponseMessage> reply)
        => new(request => reply(request.RequestUri!.ToString(), request.Method));

    private static HttpClient Http(HttpMessageHandler handler)
        => new(handler) { Timeout = Timeout.InfiniteTimeSpan };

    private static HttpResponseMessage Ok(string json)
        => new(HttpStatusCode.OK) { Content = Json(json) };

    private static HttpResponseMessage Error(HttpStatusCode status, int code, string message)
        => new(status) { Content = Json("{\"error\":{\"code\":" + code.ToString(System.Globalization.CultureInfo.InvariantCulture) + ",\"message\":\"" + message + "\"}}") };

    private static StringContent Json(string json)
        => new(json, Encoding.UTF8, "application/json");

    private static string Delivery(string spend, bool video)
    {
        var quartiles = video ? ",\"video_p25_watched_actions\":[{\"value\":\"4\"}]" : "";
        return "{\"data\":[{\"date_start\":\"2026-01-02\",\"campaign_id\":\"9\",\"campaign_name\":\"C\",\"adset_id\":\"8\",\"adset_name\":\"S\",\"ad_id\":\"7\",\"ad_name\":\"A\",\"impressions\":\"10\",\"clicks\":\"1\",\"spend\":\""
            + spend + "\"" + quartiles
            + ",\"actions\":[{\"action_type\":\"omni_purchase\",\"value\":\"2\"},{\"action_type\":\"offsite_conversion.fb_pixel_purchase\",\"value\":\"9\"}],\"action_values\":[{\"action_type\":\"omni_purchase\",\"value\":\"4\"}]}]}";
    }

    private static string OneDay(string day, string spend)
        => "{\"data\":[{\"date_start\":\"" + day + "\",\"campaign_id\":\"9\",\"campaign_name\":\"C\",\"adset_id\":\"8\",\"adset_name\":\"S\",\"ad_id\":\"7\",\"ad_name\":\"A\",\"impressions\":\"10\",\"spend\":\"" + spend + "\"}]}";

    private static string BothDays()
        => """
            {"data":[
            {"date_start":"2026-01-01","campaign_id":"9","campaign_name":"C","adset_id":"8","adset_name":"S","ad_id":"7","ad_name":"A","impressions":"10","spend":"1.00"},
            {"date_start":"2026-01-02","campaign_id":"9","campaign_name":"C","adset_id":"8","adset_name":"S","ad_id":"7","ad_name":"A","impressions":"10","spend":"1.00"}
            ]}
            """;

    private static string? DayOf(string url)
    {
        if (url.Contains("2026-01-01", StringComparison.Ordinal) && !url.Contains("2026-01-02", StringComparison.Ordinal))
            return "2026-01-01";
        if (url.Contains("2026-01-02", StringComparison.Ordinal) && !url.Contains("2026-01-01", StringComparison.Ordinal))
            return "2026-01-02";
        return null;
    }

    private static HttpResponseMessage Entities(string url)
    {
        if (!url.Contains("ids=", StringComparison.Ordinal))
            return Error(HttpStatusCode.BadRequest, 100, "url inesperada " + url);
        if (url.Contains("ids=9", StringComparison.Ordinal))
            return Ok("""{"9":{"id":"9","name":"Campanha","status":"ACTIVE","objective":"OUTCOME_SALES"}}""");
        if (url.Contains("ids=8", StringComparison.Ordinal))
            return Ok("""{"8":{"id":"8","name":"Conjunto","status":"PAUSED","campaign_id":"9","attribution_spec":[{"event_type":"CLICK_THROUGH","window_days":7}]}}""");
        if (url.Contains("ids=7", StringComparison.Ordinal))
            return Ok("""{"7":{"id":"7","name":"Anúncio","status":"ACTIVE","adset_id":"8"}}""");
        return Error(HttpStatusCode.BadRequest, 100, "id inesperado");
    }

    private sealed class ProbeHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _reply;

        public ProbeHandler(Func<HttpRequestMessage, HttpResponseMessage> reply)
        {
            _reply = reply;
        }

        public int Calls { get; private set; }
        public List<string> Authorizations { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (Authorizations)
            {
                Calls++;
                Authorizations.Add(request.Headers.Authorization?.ToString() ?? "");
            }

            return Task.FromResult(_reply(request));
        }
    }
}
