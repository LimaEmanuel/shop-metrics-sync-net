using System.Net;
using System.Text;
using Mkt.Sync.Adapters.Pinterest;
using Mkt.Sync.Core.Limits;
using Mkt.Sync.Core.Pinterest;

namespace Mkt.Sync.Tests;

public class PinterestFetchTests
{
    private static readonly DateTime Now = new(2026, 1, 10, 15, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task Closed_day_persists_micro_spend_and_pins_the_attribution_window()
    {
        var handler = Handler(request => Route(Unescape(request.RequestUri!.ToString()), 1_000_000));
        using var client = Client(handler, out var waits);
        var collector = new PinterestCollector(client, "1", () => Now);
        PinterestSlice? saved = null;
        var failed = 0;
        var result = await collector.RunAsync(
            PinterestGranularity.Daily,
            ["2026-01-02"],
            "America/Sao_Paulo",
            (slice, _, _) =>
            {
                saved = slice;
                return Task.CompletedTask;
            },
            (_, _, _) =>
            {
                Interlocked.Increment(ref failed);
                return Task.CompletedTask;
            },
            CancellationToken.None);

        Assert.Equal(0, failed);
        Assert.Equal(0, result.FailedDays);
        Assert.False(result.Stopped);
        var metric = Assert.Single(saved!.Metrics);
        Assert.Equal(1m, metric.Spend);
        Assert.Equal("BRL", metric.Currency);
        Assert.Equal(-1, metric.Hour);
        Assert.Equal(2m, Assert.Single(saved.Conversions, row => row.ConversionAction == "purchase").Conversions);
        Assert.Equal("America/Sao_Paulo", collector.AdAccountTimeZone);
        Assert.Contains(handler.Urls, url => Unescape(url).Contains("click_window_days=30", StringComparison.Ordinal));
        Assert.Contains(handler.Urls, url => Unescape(url).Contains("reporting_timezone=AD_ACCOUNT_TIME_ZONE", StringComparison.Ordinal));
        Assert.Contains(handler.Urls, url => Unescape(url).Contains("conversion_report_time=TIME_OF_AD_ACTION", StringComparison.Ordinal));
        Assert.All(handler.Tokens, token => Assert.Equal("Bearer token-secreto", token));
        Assert.DoesNotContain(handler.Urls, url => url.Contains("token-secreto", StringComparison.Ordinal));
        Assert.Empty(waits);
    }

    [Fact]
    public async Task Spend_gap_is_not_persisted_and_an_hour_outside_the_window_is_skipped()
    {
        var gapHandler = Handler(request =>
        {
            var url = Unescape(request.RequestUri!.ToString());
            if (url.EndsWith("/ad_accounts/1", StringComparison.Ordinal))
                return Json(Profile());
            if (url.Contains("/campaigns?", StringComparison.Ordinal))
                return Json(Campaigns());
            if (url.Contains("/analytics", StringComparison.Ordinal) && !url.Contains("/campaigns/analytics", StringComparison.Ordinal))
                return Json(AccountBody(2_000_000));
            return Json(CampaignBody("2026-01-02", 1_000_000));
        });
        using var gapClient = Client(gapHandler, out _);
        var persisted = 0;
        var failed = 0;
        var gap = await new PinterestCollector(gapClient, "1", () => Now).RunAsync(
            PinterestGranularity.Daily,
            ["2026-01-02"],
            null,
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
        Assert.Equal(1, gap.FailedDays);

        var skipped = 0;
        var skipHandler = Handler(_ =>
        {
            Interlocked.Increment(ref skipped);
            return Json(Profile());
        });
        using var skipClient = Client(skipHandler, out _);
        var skip = await new PinterestCollector(skipClient, "1", () => Now).RunAsync(
            PinterestGranularity.Hourly,
            ["2026-01-01"],
            null,
            (_, _, _) => throw new InvalidOperationException("dia fora da janela não grava"),
            (_, _, _) => throw new InvalidOperationException("dia fora da janela não falha"),
            CancellationToken.None);
        Assert.Equal(0, skip.FailedDays);
        Assert.Equal(1, skipped);
    }

    [Fact]
    public async Task Hourly_keeps_delivery_only_and_a_volume_error_falls_back_to_the_async_report()
    {
        var hourlyUrls = new List<string>();
        var hourlyHandler = Handler(request =>
        {
            var url = Unescape(request.RequestUri!.ToString());
            lock (hourlyUrls)
                hourlyUrls.Add(url);
            if (url.EndsWith("/ad_accounts/1", StringComparison.Ordinal))
                return Json(Profile());
            if (url.Contains("granularity=HOUR", StringComparison.Ordinal))
                return Json("""[{"CAMPAIGN_ID":"9","CAMPAIGN_NAME":"Campanha","DATE":"2026-01-08T14","SPEND_IN_MICRO_DOLLAR":1000000,"IMPRESSION_1":10,"CLICKTHROUGH_1":2}]""");
            if (url.Contains("/analytics", StringComparison.Ordinal))
                return Json(AccountBody(1_000_000, "2026-01-08"));
            return Json(Campaigns());
        });
        using var hourlyClient = Client(hourlyHandler, out _);
        PinterestSlice? hourly = null;
        await new PinterestCollector(hourlyClient, "1", () => Now).RunAsync(
            PinterestGranularity.Hourly,
            ["2026-01-08"],
            null,
            (slice, _, _) =>
            {
                hourly = slice;
                return Task.CompletedTask;
            },
            (_, message, _) => throw new InvalidOperationException(message),
            CancellationToken.None);
        Assert.Equal(14, Assert.Single(hourly!.Metrics).Hour);
        Assert.Empty(hourly.Conversions);
        Assert.Contains(hourlyUrls, url => url.Contains("granularity=HOUR", StringComparison.Ordinal));
        Assert.DoesNotContain(hourlyUrls, url => url.Contains("TOTAL_CHECKOUT", StringComparison.Ordinal));

        var posts = new List<string>();
        var volumeHandler = Handler(request =>
        {
            var url = Unescape(request.RequestUri!.ToString());
            if (url.EndsWith("/ad_accounts/1", StringComparison.Ordinal))
                return Json(Profile());
            if (request.Method == HttpMethod.Post)
            {
                posts.Add(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
                return Json("""{"token":"abc","report_status":"IN_PROGRESS"}""");
            }

            if (url.Contains("/reports", StringComparison.Ordinal))
                return Json("""{"report_status":"FINISHED","url":"https://download.test/report.json"}""");
            if (url.Contains("download.test", StringComparison.Ordinal))
                return Json("""{"2026-01-02":[{"CAMPAIGN_ID":"9","CAMPAIGN_NAME":"Campanha","SPEND_IN_MICRO_DOLLAR":1000000,"IMPRESSION_1":10,"CLICKTHROUGH_1":2}]}""");
            if (url.Contains("TOTAL_CHECKOUT", StringComparison.Ordinal))
                return Json(ConversionBody());
            if (url.Contains("/campaigns/analytics", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent("""{"message":"Please reduce the amount of data"}""", Encoding.UTF8, "application/json"),
                };
            if (url.Contains("/analytics", StringComparison.Ordinal))
                return Json(AccountBody(1_000_000));
            return Json(Campaigns());
        });
        using var volumeClient = Client(volumeHandler, out _);
        PinterestSlice? volume = null;
        var volumeResult = await new PinterestCollector(volumeClient, "1", () => Now).RunAsync(
            PinterestGranularity.Daily,
            ["2026-01-02"],
            null,
            (slice, _, _) =>
            {
                volume = slice;
                return Task.CompletedTask;
            },
            (_, message, _) => throw new InvalidOperationException(message),
            CancellationToken.None);
        Assert.Equal(0, volumeResult.FailedDays);
        Assert.Equal(1m, Assert.Single(volume!.Metrics).Spend);
        Assert.Contains("AD_ACCOUNT_TIME_ZONE", Assert.Single(posts), StringComparison.Ordinal);
        Assert.Contains("\"level\":\"CAMPAIGN\"", Assert.Single(posts), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Rate_limit_waits_for_retry_after_and_auth_stops_the_run()
    {
        var calls = 0;
        var rateHandler = Handler(request =>
        {
            var url = Unescape(request.RequestUri!.ToString());
            if (!url.Contains("/campaigns/analytics", StringComparison.Ordinal) || url.Contains("TOTAL_CHECKOUT", StringComparison.Ordinal))
                return Route(url, 1_000_000);
            var call = Interlocked.Increment(ref calls);
            if (call == 1)
            {
                var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                {
                    Content = new StringContent("""{"message":"slow"}""", Encoding.UTF8, "application/json"),
                };
                response.Headers.TryAddWithoutValidation("Retry-After", "5");
                return response;
            }

            return Json(CampaignBody("2026-01-02", 1_000_000));
        });
        using var rateClient = Client(rateHandler, out var waits);
        var rate = await new PinterestCollector(rateClient, "1", () => Now).RunAsync(
            PinterestGranularity.Daily,
            ["2026-01-02"],
            null,
            (_, _, _) => Task.CompletedTask,
            (_, message, _) => throw new InvalidOperationException(message),
            CancellationToken.None);
        Assert.Equal(0, rate.FailedDays);
        Assert.InRange(Assert.Single(waits).TotalSeconds, 19, 21);
        Assert.Equal(2, calls);

        var authHandler = Handler(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized)
        {
            Content = new StringContent("""{"message":"token"}""", Encoding.UTF8, "application/json"),
        });
        using var authClient = Client(authHandler, out var authWaits);
        var persisted = 0;
        var auth = await new PinterestCollector(authClient, "1", () => Now).RunAsync(
            PinterestGranularity.Daily,
            ["2026-01-02"],
            null,
            (_, _, _) =>
            {
                Interlocked.Increment(ref persisted);
                return Task.CompletedTask;
            },
            (_, _, _) => Task.CompletedTask,
            CancellationToken.None);
        Assert.Equal(0, persisted);
        Assert.True(auth.Stopped);
        Assert.Equal(1, auth.FailedDays);
        Assert.Empty(authWaits);
    }

    [Fact]
    public async Task Bookmark_pages_stay_in_order_and_a_parameter_error_is_not_retried()
    {
        var parameterCalls = 0;
        var parameterHandler = Handler(request =>
        {
            var url = Unescape(request.RequestUri!.ToString());
            if (url.Contains("/campaigns/analytics", StringComparison.Ordinal) && !url.Contains("TOTAL_CHECKOUT", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref parameterCalls);
                return new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent("""{"message":"campo"}""", Encoding.UTF8, "application/json"),
                };
            }

            return Route(url, 1_000_000);
        });
        using var parameterClient = Client(parameterHandler, out var parameterWaits);
        var parameter = await new PinterestCollector(parameterClient, "1", () => Now).RunAsync(
            PinterestGranularity.Daily,
            ["2026-01-02"],
            null,
            (_, _, _) => throw new InvalidOperationException("parâmetro não grava"),
            (_, _, _) => Task.CompletedTask,
            CancellationToken.None);
        Assert.Equal(1, parameter.FailedDays);
        Assert.Equal(1, parameterCalls);
        Assert.Empty(parameterWaits);

        var seen = new List<string>();
        var pageHandler = Handler(request =>
        {
            var url = Unescape(request.RequestUri!.ToString());
            if (url.Contains("entity_statuses=ACTIVE", StringComparison.Ordinal))
            {
                return url.Contains("bookmark=proxima", StringComparison.Ordinal)
                    ? Json("""{"items":[{"id":"2","name":"Dois","status":"ACTIVE","objective_type":"CONSIDERATION"}]}""")
                    : Json("""{"items":[{"id":"1","name":"Um","status":"ACTIVE","objective_type":"CONSIDERATION"}],"bookmark":"proxima"}""");
            }

            if (url.Contains("/campaigns?", StringComparison.Ordinal))
                return Json("""{"items":[]}""");

            if (url.Contains("/campaigns/analytics", StringComparison.Ordinal))
            {
                lock (seen)
                    seen.Add(url);
                return Json(
                    """[{"CAMPAIGN_ID":"1","DATE":"2026-01-02","SPEND_IN_MICRO_DOLLAR":600000,"IMPRESSION_1":6,"CLICKTHROUGH_1":1},{"CAMPAIGN_ID":"2","DATE":"2026-01-02","SPEND_IN_MICRO_DOLLAR":400000,"IMPRESSION_1":4,"CLICKTHROUGH_1":1}]""");
            }

            return Route(url, 1_000_000);
        });
        using var pageClient = Client(pageHandler, out _);
        PinterestSlice? saved = null;
        await new PinterestCollector(pageClient, "1", () => Now).RunAsync(
            PinterestGranularity.Daily,
            ["2026-01-02"],
            null,
            (slice, _, _) =>
            {
                saved = slice;
                return Task.CompletedTask;
            },
            (_, message, _) => throw new InvalidOperationException(message),
            CancellationToken.None);
        Assert.Equal(2, saved!.Metrics.Count);
        Assert.Contains(seen, url => url.Contains("campaign_ids=1,2", StringComparison.Ordinal) || url.Contains("campaign_ids=2,1", StringComparison.Ordinal));
    }

    private static HttpResponseMessage Route(string url, long spend)
    {
        if (url.Contains("/campaigns?", StringComparison.Ordinal) || url.Contains("/campaigns&", StringComparison.Ordinal))
            return Json(Campaigns());
        if (url.EndsWith("/ad_accounts/1", StringComparison.Ordinal) || url.Contains("/ad_accounts/1?", StringComparison.Ordinal))
            return Json(Profile());
        if (url.Contains("/analytics", StringComparison.Ordinal) && !url.Contains("/campaigns/analytics", StringComparison.Ordinal))
            return Json(AccountBody(spend));
        if (url.Contains("TOTAL_CHECKOUT", StringComparison.Ordinal))
            return Json(ConversionBody());
        if (url.Contains("/campaigns/analytics", StringComparison.Ordinal))
            return Json(CampaignBody("2026-01-02", spend));
        return Json(Campaigns());
    }

    private static string Profile()
        => """{"id":"1","name":"Loja","currency":"BRL","time_zone":"America/Sao_Paulo"}""";

    private static string Campaigns()
        => """{"items":[{"id":"9","name":"Campanha","status":"ACTIVE","objective_type":"CONSIDERATION"}]}""";

    private static string AccountBody(long spend, string day = "2026-01-02")
        => "[{\"DATE\":\"" + day + "\",\"SPEND_IN_MICRO_DOLLAR\":" + spend.ToString(System.Globalization.CultureInfo.InvariantCulture) + ",\"IMPRESSION_1\":10,\"CLICKTHROUGH_1\":2}]";

    private static string CampaignBody(string day, long spend)
        => "[{\"CAMPAIGN_ID\":\"9\",\"CAMPAIGN_NAME\":\"Campanha\",\"DATE\":\"" + day + "\",\"SPEND_IN_MICRO_DOLLAR\":" + spend.ToString(System.Globalization.CultureInfo.InvariantCulture) + ",\"IMPRESSION_1\":10,\"CLICKTHROUGH_1\":2,\"TOTAL_CONVERSIONS\":1,\"TOTAL_ENGAGEMENT\":3,\"REPIN_1\":1,\"TOTAL_VIDEO_MRC_VIEWS\":4}]";

    private static string ConversionBody()
        => """[{"CAMPAIGN_ID":"9","DATE":"2026-01-02","TOTAL_CHECKOUT":2,"TOTAL_CHECKOUT_VALUE_IN_MICRO_DOLLAR":8000000,"TOTAL_CLICK_ADD_TO_CART":1,"TOTAL_VIEW_ADD_TO_CART":0,"TOTAL_LEAD":0,"TOTAL_SIGNUP":0}]""";

    private static string Unescape(string url)
        => Uri.UnescapeDataString(url);

    private static PinterestClient Client(ProbeHandler handler, out List<TimeSpan> waits)
    {
        var recorded = new List<TimeSpan>();
        waits = recorded;
        return new PinterestClient(new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan }, "token-secreto", OpenGate(), (wait, _) =>
        {
            recorded.Add(wait);
            return Task.CompletedTask;
        });
    }

    private static RateGate OpenGate()
        => new(new RateLimits(100, 1000, null, TimeSpan.Zero) { MinWait = TimeSpan.Zero });

    private static HttpResponseMessage Json(string body)
        => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static ProbeHandler Handler(Func<HttpRequestMessage, HttpResponseMessage> next)
        => new(next);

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
                if (request.Headers.Authorization is { } authorization)
                    Tokens.Add(authorization.Scheme + " " + authorization.Parameter);
            }

            return Task.FromResult(_next(request));
        }
    }
}
