using System.Net;
using System.Text;
using Mkt.Sync.Adapters.OpenAiAds;
using Mkt.Sync.Core.Limits;
using Mkt.Sync.Core.OpenAiAds;

namespace Mkt.Sync.Tests;

public class OpenAiAdsFetchTests
{
    [Fact]
    public async Task Closed_day_persists_campaign_rollup_and_pins_the_bearer_token()
    {
        var handler = Handler(request => Route(Unescape(request.RequestUri!.ToString()), request, "2026-01-02", 1.5m, 8m));
        using var client = Client(handler, out var waits);
        var collector = new OpenAiAdsCollector(client, "act_1");
        OpenAiAdsSlice? saved = null;
        var result = await collector.RunAsync(
            OpenAiAdsGranularity.Daily,
            ["2026-01-02"],
            null,
            (slice, _, _) =>
            {
                saved = slice;
                return Task.CompletedTask;
            },
            (_, message, _) => throw new InvalidOperationException(message),
            CancellationToken.None);

        Assert.Equal(0, result.FailedDays);
        Assert.False(result.Stopped);
        var metric = Assert.Single(saved!.Metrics);
        Assert.Equal(1.5m, metric.Spend);
        Assert.Equal(8m, metric.ConversionValue);
        Assert.Equal("BRL", metric.Currency);
        Assert.Equal(-1, metric.Hour);
        Assert.Equal(2, metric.Clicks);
        Assert.Equal(8m, Assert.Single(saved.Conversions).ConversionValue);
        Assert.Equal(2m, Assert.Single(saved.Conversions).Conversions);
        Assert.Equal("removed", Assert.Single(saved.Entities, entity => entity.EntityType == "ad").Status);
        Assert.Contains(handler.Urls, url => Unescape(url).Contains("order_created_attributed_sales", StringComparison.Ordinal));
        Assert.Contains(handler.Urls, url => Unescape(url).Contains("time_granularity=daily", StringComparison.Ordinal));
        Assert.Contains(handler.Urls, url => Unescape(url).Contains("\"type\":\"date_range\"", StringComparison.Ordinal));
        Assert.All(handler.Tokens, token => Assert.Equal("Bearer token-secreto", token));
        Assert.DoesNotContain(handler.Urls, url => url.Contains("token-secreto", StringComparison.Ordinal));
        Assert.Empty(waits);
    }

    [Fact]
    public async Task Spend_gap_is_not_persisted()
    {
        var handler = Handler(request =>
        {
            var url = Unescape(request.RequestUri!.ToString());
            if (url.Contains("/ad_account/insights", StringComparison.Ordinal) && url.Contains("aggregation_level=ad_account", StringComparison.Ordinal))
                return Json(AccountBody("2026-01-02", 3m, 8m));
            return Route(url, request, "2026-01-02", 1.5m, 8m);
        });
        using var client = Client(handler, out _);
        var persisted = 0;
        var failed = 0;
        var result = await new OpenAiAdsCollector(client, "act_1").RunAsync(
            OpenAiAdsGranularity.Daily,
            ["2026-01-02"],
            "BRL",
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
        Assert.False(result.Stopped);
    }

    [Fact]
    public async Task Hourly_keeps_the_hour_and_a_400_does_not_call_daily()
    {
        var unix = new DateTimeOffset(2026, 1, 8, 14, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds();
        var hourlyUrls = new List<string>();
        var posts = 0;
        var hourlyHandler = Handler(request =>
        {
            var url = Unescape(request.RequestUri!.ToString());
            lock (hourlyUrls)
                hourlyUrls.Add(url);
            if (request.Method == HttpMethod.Post)
            {
                Interlocked.Increment(ref posts);
                return Json("""{"data":[],"has_more":false}""");
            }

            if (url.Contains("/ad_account/insights", StringComparison.Ordinal))
                return Json(HourlyBody(unix, url.Contains("aggregation_level=ad_account", StringComparison.Ordinal)));
            return Route(url, request, "2026-01-08", 1.5m, 0m);
        });
        using var hourlyClient = Client(hourlyHandler, out _);
        OpenAiAdsSlice? saved = null;
        var hourly = await new OpenAiAdsCollector(hourlyClient, "act_1").RunAsync(
            OpenAiAdsGranularity.Hourly,
            ["2026-01-08"],
            null,
            (slice, _, _) =>
            {
                saved = slice;
                return Task.CompletedTask;
            },
            (_, message, _) => throw new InvalidOperationException(message),
            CancellationToken.None);
        Assert.Equal(0, hourly.FailedDays);
        Assert.Equal(14, Assert.Single(saved!.Metrics).Hour);
        Assert.Equal(0m, Assert.Single(saved.Metrics).ConversionValue);
        Assert.Empty(saved.Conversions);
        Assert.Equal(0, posts);
        Assert.Contains(hourlyUrls, url => url.Contains("time_granularity=hourly", StringComparison.Ordinal));
        Assert.DoesNotContain(hourlyUrls, url => Unescape(url).Contains("order_created_attributed_sales", StringComparison.Ordinal));
        Assert.DoesNotContain(hourlyUrls, url => url.Contains("time_granularity=daily", StringComparison.Ordinal));

        var dailyCalls = 0;
        var rejected = Handler(request =>
        {
            var url = Unescape(request.RequestUri!.ToString());
            if (url.Contains("time_granularity=daily", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref dailyCalls);
                return Json(AccountBody("2026-01-08", 1.5m, 0m));
            }

            if (url.Contains("time_granularity=hourly", StringComparison.Ordinal) && url.Contains("aggregation_level=ad&", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent("""{"message":"hourly"}""", Encoding.UTF8, "application/json"),
                };
            }

            return Route(url, request, "2026-01-08", 1.5m, 0m);
        });
        using var rejectedClient = Client(rejected, out var rejectedWaits);
        var persisted = 0;
        var failed = 0;
        var rejection = await new OpenAiAdsCollector(rejectedClient, "act_1").RunAsync(
            OpenAiAdsGranularity.Hourly,
            ["2026-01-08"],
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
        Assert.Equal(0, dailyCalls);
        Assert.Equal(0, persisted);
        Assert.Equal(1, failed);
        Assert.Equal(1, rejection.FailedDays);
        Assert.False(rejection.Stopped);
        Assert.Empty(rejectedWaits);
    }

    [Fact]
    public async Task Auth_stops_the_third_rate_limit_stops_and_the_fourth_server_error_stops_the_call()
    {
        var calls = 0;
        var rateHandler = Handler(request =>
        {
            var url = Unescape(request.RequestUri!.ToString());
            if (!url.Contains("aggregation_level=ad&", StringComparison.Ordinal))
                return Route(url, request, "2026-01-02", 1.5m, 8m);
            var call = Interlocked.Increment(ref calls);
            if (call < 3)
            {
                var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                {
                    Content = new StringContent("""{"message":"slow"}""", Encoding.UTF8, "application/json"),
                };
                response.Headers.TryAddWithoutValidation("Retry-After", "5");
                return response;
            }

            return new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            {
                Content = new StringContent("""{"message":"slow"}""", Encoding.UTF8, "application/json"),
            };
        });
        using var rateClient = Client(rateHandler, out var waits);
        var rate = await new OpenAiAdsCollector(rateClient, "act_1").RunAsync(
            OpenAiAdsGranularity.Daily,
            ["2026-01-02"],
            "BRL",
            (_, _, _) => throw new InvalidOperationException("limite não grava"),
            (_, _, _) => Task.CompletedTask,
            CancellationToken.None);
        Assert.True(rate.Stopped);
        Assert.Equal(1, rate.FailedDays);
        Assert.Equal(3, calls);
        Assert.Contains(waits, wait => wait.TotalSeconds is >= 19 and <= 21);

        var serverCalls = 0;
        var serverHandler = Handler(request =>
        {
            var url = Unescape(request.RequestUri!.ToString());
            if (!url.Contains("aggregation_level=ad&", StringComparison.Ordinal))
                return Route(url, request, "2026-01-02", 1.5m, 8m);
            Interlocked.Increment(ref serverCalls);
            return new HttpResponseMessage(HttpStatusCode.InternalServerError)
            {
                Content = new StringContent("""{"message":"down"}""", Encoding.UTF8, "application/json"),
            };
        });
        using var serverClient = Client(serverHandler, out _);
        var server = await new OpenAiAdsCollector(serverClient, "act_1").RunAsync(
            OpenAiAdsGranularity.Daily,
            ["2026-01-02"],
            "BRL",
            (_, _, _) => throw new InvalidOperationException("erro não grava"),
            (_, _, _) => Task.CompletedTask,
            CancellationToken.None);
        Assert.False(server.Stopped);
        Assert.Equal(1, server.FailedDays);
        Assert.Equal(4, serverCalls);

        var authHandler = Handler(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized)
        {
            Content = new StringContent("""{"message":"token"}""", Encoding.UTF8, "application/json"),
        });
        using var authClient = Client(authHandler, out var authWaits);
        var persisted = 0;
        var auth = await new OpenAiAdsCollector(authClient, "act_1").RunAsync(
            OpenAiAdsGranularity.Daily,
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
    public async Task Cursor_pages_stay_in_order_and_a_cursor_without_last_id_does_not_persist()
    {
        var seen = new List<string>();
        var pageHandler = Handler(request =>
        {
            var url = Unescape(request.RequestUri!.ToString());
            if (url.Contains("/campaigns?", StringComparison.Ordinal))
            {
                lock (seen)
                    seen.Add(url);
                return url.Contains("after=p1", StringComparison.Ordinal)
                    ? Json("""{"data":[{"id":"c2","name":"Dois","status":"active"}],"has_more":false,"last_id":"c2"}""")
                    : Json("""{"data":[{"id":"c1","name":"Um","status":"active"}],"has_more":true,"last_id":"p1"}""");
            }

            if (url.Contains("/ad_account/insights", StringComparison.Ordinal) && url.Contains("aggregation_level=ad&", StringComparison.Ordinal))
                return Json(
                    """
                    {"data":[
                      {"metadata":{"readable_time":"2026-01-02"},"ad":{"id":"a1","impressions":6,"clicks":1,"spend":1},"campaign":{"id":"c1","name":"Um"}},
                      {"metadata":{"readable_time":"2026-01-02"},"ad":{"id":"a2","impressions":4,"clicks":1,"spend":0.5},"campaign":{"id":"c2","name":"Dois"}}
                    ],"has_more":false}
                    """);
            if (url.Contains("/ad_account/insights", StringComparison.Ordinal))
                return Json(AccountBody("2026-01-02", 1.5m, 0m));
            if (request.Method == HttpMethod.Post)
                return Json("""{"data":[],"has_more":false}""");
            return Route(url, request, "2026-01-02", 1.5m, 0m);
        });
        using var pageClient = Client(pageHandler, out _);
        OpenAiAdsSlice? saved = null;
        var paged = await new OpenAiAdsCollector(pageClient, "act_1").RunAsync(
            OpenAiAdsGranularity.Daily,
            ["2026-01-02"],
            "BRL",
            (slice, _, _) =>
            {
                saved = slice;
                return Task.CompletedTask;
            },
            (_, message, _) => throw new InvalidOperationException(message),
            CancellationToken.None);
        Assert.Equal(0, paged.FailedDays);
        Assert.Equal(2, saved!.Metrics.Count);
        Assert.Equal(2, seen.Count);
        Assert.Contains("after=p1", seen[1], StringComparison.Ordinal);
        Assert.DoesNotContain("after=", seen[0], StringComparison.Ordinal);

        var broken = Handler(request =>
        {
            var url = Unescape(request.RequestUri!.ToString());
            if (url.Contains("/campaigns?", StringComparison.Ordinal))
                return Json("""{"data":[{"id":"c1","name":"Um","status":"active"}],"has_more":true}""");
            return Route(url, request, "2026-01-02", 1.5m, 8m);
        });
        using var brokenClient = Client(broken, out _);
        var persisted = 0;
        var brokenRun = await new OpenAiAdsCollector(brokenClient, "act_1").RunAsync(
            OpenAiAdsGranularity.Daily,
            ["2026-01-02"],
            "BRL",
            (_, _, _) =>
            {
                Interlocked.Increment(ref persisted);
                return Task.CompletedTask;
            },
            (_, _, _) => Task.CompletedTask,
            CancellationToken.None);
        Assert.Equal(0, persisted);
        Assert.Equal(1, brokenRun.FailedDays);
        Assert.False(brokenRun.Stopped);
    }

    [Fact]
    public async Task Missing_conversions_still_persist_delivery_and_a_400_retries_without_ids()
    {
        var missing = Handler(request =>
        {
            if (request.Method == HttpMethod.Post)
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound)
                {
                    Content = new StringContent("""{"message":"ausente"}""", Encoding.UTF8, "application/json"),
                };
            }

            return Route(Unescape(request.RequestUri!.ToString()), request, "2026-01-02", 1.5m, 8m);
        });
        using var missingClient = Client(missing, out _);
        OpenAiAdsSlice? saved = null;
        var missingRun = await new OpenAiAdsCollector(missingClient, "act_1").RunAsync(
            OpenAiAdsGranularity.Daily,
            ["2026-01-02"],
            "BRL",
            (slice, _, _) =>
            {
                saved = slice;
                return Task.CompletedTask;
            },
            (_, message, _) => throw new InvalidOperationException(message),
            CancellationToken.None);
        Assert.Equal(0, missingRun.FailedDays);
        Assert.Equal(1.5m, Assert.Single(saved!.Metrics).Spend);
        Assert.Equal(8m, Assert.Single(saved.Metrics).ConversionValue);
        Assert.Empty(saved.Conversions);

        var posts = new List<string>();
        var retry = Handler(request =>
        {
            if (request.Method == HttpMethod.Post)
            {
                var body = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                lock (posts)
                    posts.Add(body);
                if (body.Contains("entity_ids", StringComparison.Ordinal))
                {
                    return new HttpResponseMessage(HttpStatusCode.BadRequest)
                    {
                        Content = new StringContent("""{"message":"ids"}""", Encoding.UTF8, "application/json"),
                    };
                }

                return Json("""{"data":[{"campaign_id":"c1","conversions":2,"conversion_value":0,"event_name":"order_created","readable_time":"2026-01-02"}],"has_more":false}""");
            }

            return Route(Unescape(request.RequestUri!.ToString()), request, "2026-01-02", 1.5m, 8m);
        });
        using var retryClient = Client(retry, out _);
        OpenAiAdsSlice? retried = null;
        var retryRun = await new OpenAiAdsCollector(retryClient, "act_1").RunAsync(
            OpenAiAdsGranularity.Daily,
            ["2026-01-02"],
            "BRL",
            (slice, _, _) =>
            {
                retried = slice;
                return Task.CompletedTask;
            },
            (_, message, _) => throw new InvalidOperationException(message),
            CancellationToken.None);
        Assert.Equal(0, retryRun.FailedDays);
        Assert.Equal(2, posts.Count);
        Assert.Contains("entity_ids", posts[0], StringComparison.Ordinal);
        Assert.DoesNotContain("entity_ids", posts[1], StringComparison.Ordinal);
        Assert.Equal(8m, Assert.Single(retried!.Conversions).ConversionValue);

        var denied = new List<string>();
        var second = Handler(request =>
        {
            if (request.Method == HttpMethod.Post)
            {
                var body = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                lock (denied)
                    denied.Add(body);
                return new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent("""{"message":"ids"}""", Encoding.UTF8, "application/json"),
                };
            }

            return Route(Unescape(request.RequestUri!.ToString()), request, "2026-01-02", 1.5m, 8m);
        });
        using var secondClient = Client(second, out _);
        OpenAiAdsSlice? still = null;
        var secondRun = await new OpenAiAdsCollector(secondClient, "act_1").RunAsync(
            OpenAiAdsGranularity.Daily,
            ["2026-01-02"],
            "BRL",
            (slice, _, _) =>
            {
                still = slice;
                return Task.CompletedTask;
            },
            (_, message, _) => throw new InvalidOperationException(message),
            CancellationToken.None);
        Assert.Equal(0, secondRun.FailedDays);
        Assert.Equal(2, denied.Count);
        Assert.Empty(still!.Conversions);
        Assert.Equal(1.5m, Assert.Single(still.Metrics).Spend);
    }

    [Fact]
    public async Task A_block_that_does_not_parse_is_fetched_again_per_day()
    {
        var handler = Handler(request =>
        {
            var url = Unescape(request.RequestUri!.ToString());
            if (url.Contains("/ad_account/insights", StringComparison.Ordinal)
                && url.Contains("\"since\":\"2026-01-02\"", StringComparison.Ordinal)
                && url.Contains("\"until\":\"2026-01-03\"", StringComparison.Ordinal))
                return Json(Insight("2026-01-04", 1m, 0m, url.Contains("aggregation_level=ad_account", StringComparison.Ordinal)));

            if (url.Contains("/ad_account/insights", StringComparison.Ordinal) && url.Contains("\"since\":\"2026-01-02\"", StringComparison.Ordinal))
                return Json(Insight("2026-01-02", 1m, 2m, url.Contains("aggregation_level=ad_account", StringComparison.Ordinal)));
            if (url.Contains("/ad_account/insights", StringComparison.Ordinal) && url.Contains("\"since\":\"2026-01-03\"", StringComparison.Ordinal))
                return Json(Insight("2026-01-03", 1m, 2m, url.Contains("aggregation_level=ad_account", StringComparison.Ordinal)));
            if (request.Method == HttpMethod.Post)
                return Json("""{"data":[],"has_more":false}""");
            return Route(url, request, "2026-01-02", 1m, 2m);
        });
        using var client = Client(handler, out _);
        var days = new List<string>();
        var result = await new OpenAiAdsCollector(client, "act_1").RunAsync(
            OpenAiAdsGranularity.Daily,
            ["2026-01-02", "2026-01-03"],
            "BRL",
            (slice, block, _) =>
            {
                lock (days)
                    days.AddRange(block);
                return Task.CompletedTask;
            },
            (_, message, _) => throw new InvalidOperationException(message),
            CancellationToken.None);

        Assert.Equal(0, result.FailedDays);
        Assert.Equal(["2026-01-02", "2026-01-03"], days.Order(StringComparer.Ordinal).ToArray());
    }

    private static HttpResponseMessage Route(string url, HttpRequestMessage request, string day, decimal spend, decimal sales)
    {
        if (url.EndsWith("/ad_account", StringComparison.Ordinal))
            return Json(Profile());
        if (url.Contains("/campaigns?", StringComparison.Ordinal))
            return Json("""{"data":[{"id":"c1","name":"Campanha","status":"active","bidding_type":"manual"}],"has_more":false}""");
        if (url.Contains("/ad_groups?", StringComparison.Ordinal))
            return Json("""{"data":[{"id":"g1","campaign_id":"c1","name":"Grupo","status":"paused"}],"has_more":false}""");
        if (url.Contains("/ads?", StringComparison.Ordinal))
            return Json("""{"data":[{"id":"a1","ad_group_id":"g1","campaign_id":"c1","name":"Anuncio","status":"deleted"}],"has_more":false}""");
        if (request.Method == HttpMethod.Post)
            return Json("""{"data":[{"campaign_id":"c1","conversions":2,"conversion_value":0,"event_name":"order_created","readable_time":"2026-01-02"}],"has_more":false}""");
        if (url.Contains("aggregation_level=ad_account", StringComparison.Ordinal))
            return Json(AccountBody(day, spend, sales));
        if (url.Contains("/ad_account/insights", StringComparison.Ordinal))
            return Json(Insight(day, spend, sales, false));
        return Json(Profile());
    }

    private static string Profile()
        => """{"id":"act_1","name":"Loja","currency_code":"BRL","timezone":"America/Sao_Paulo"}""";

    private static string AccountBody(string day, decimal spend, decimal sales)
        => Insight(day, spend, sales, true);

    private static string Insight(string day, decimal spend, decimal sales, bool account)
    {
        var spendText = spend.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var salesText = sales.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (account)
        {
            return "{\"data\":[{\"metadata\":{\"readable_time\":\"" + day + "\"},\"ad_account\":{\"id\":\"act_1\",\"impressions\":10,\"clicks\":2,\"spend\":" + spendText + "},\"order_created_attributed_sales\":" + salesText + "}],\"has_more\":false}";
        }

        return "{\"data\":[{\"metadata\":{\"readable_time\":\"" + day + "\"},\"ad\":{\"id\":\"a1\",\"name\":\"Anuncio\",\"impressions\":10,\"clicks\":2,\"spend\":" + spendText + "},\"ad_group\":{\"id\":\"g1\",\"name\":\"Grupo\"},\"campaign\":{\"id\":\"c1\",\"name\":\"Campanha\"},\"order_created_attributed_sales\":" + salesText + "}],\"has_more\":false}";
    }

    private static string HourlyBody(long unix, bool account)
    {
        if (account)
        {
            return "{\"data\":[{\"metadata\":{\"readable_time\":\"2026-01-08\",\"start_time\":" + unix.ToString(System.Globalization.CultureInfo.InvariantCulture) + "},\"ad_account\":{\"id\":\"act_1\",\"impressions\":10,\"clicks\":2,\"spend\":1.5}}],\"has_more\":false}";
        }

        return "{\"data\":[{\"metadata\":{\"readable_time\":\"2026-01-08\",\"start_time\":" + unix.ToString(System.Globalization.CultureInfo.InvariantCulture) + "},\"ad\":{\"id\":\"a1\",\"impressions\":10,\"clicks\":2,\"spend\":1.5},\"campaign\":{\"id\":\"c1\",\"name\":\"Campanha\"}}],\"has_more\":false}";
    }

    private static string Unescape(string url)
        => Uri.UnescapeDataString(url);

    private static OpenAiAdsClient Client(ProbeHandler handler, out List<TimeSpan> waits)
    {
        var recorded = new List<TimeSpan>();
        waits = recorded;
        return new OpenAiAdsClient(new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan }, "token-secreto", OpenGate(), (wait, _) =>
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
