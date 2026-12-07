using System.Net;
using System.Text;
using Mkt.Sync.Adapters.AppsFlyer;
using Mkt.Sync.Core.AppsFlyer;
using Mkt.Sync.Core.Limits;

namespace Mkt.Sync.Tests;

public class AppsFlyerFetchTests
{
    private static readonly DateTime Now = new(2026, 1, 10, 15, 0, 0, DateTimeKind.Utc);
    private static readonly AppsFlyerAppRef[] Apps = [new("app.one", "Um"), new("app.two", "Dois")];

    [Fact]
    public async Task Closed_day_uses_activity_and_keeps_a_purchase_accepted_by_one_report()
    {
        var handler = Handler(request =>
        {
            var url = Unescape(request.RequestUri!.ToString());
            if (url.Contains("/raw-data/", StringComparison.Ordinal))
                return Csv(url.Contains("organic_", StringComparison.Ordinal) ? Raw("Apple Search Ads", outside: true) : Raw("facebook", outside: false));
            if (url.Contains("groupings=install_time,", StringComparison.Ordinal))
                return Csv(Detail(activitySessions: "0", sessions: "8", day: "2026-01-10"));
            return Csv(Control(day: "2026-01-10", activitySessions: "0"));
        });
        using var client = Client(handler, out _);
        var saved = new List<AppsFlyerDailyMetric>();
        var raw = new List<AppsFlyerRawResult>();
        string? partial = null;
        var result = await Run(client, ["2026-01-10"], (slice, _, _) =>
        {
            saved.AddRange(slice.Metrics);
            return Task.CompletedTask;
        }, (row, _) =>
        {
            raw.Add(row);
            return Task.CompletedTask;
        }, (day, message, _) =>
        {
            partial = message;
            Assert.Equal("2026-01-10", day);
            return Task.CompletedTask;
        });

        Assert.Equal(0, result.FailedDays);
        Assert.False(result.Stopped);
        Assert.Null(partial);
        var metric = Assert.Single(saved, row => row.AppId == "app.one");
        Assert.Equal(0, metric.Sessions);
        Assert.Equal(9.5m, metric.Revenue);
        Assert.Equal(3, metric.Purchases);
        Assert.Equal("BRL", metric.Currency);
        Assert.Contains(raw, row => row.Replace && row.Purchases.Count == 1 && row.AppId == "app.one");
        Assert.Contains(handler.Urls, url => Unescape(url).Contains("activity_sessions", StringComparison.Ordinal));
        Assert.Contains(handler.Urls, url => Unescape(url).Contains("maximum_rows=1000000", StringComparison.Ordinal));
        Assert.Contains(handler.Urls, url => Unescape(url).Contains("reattr=true", StringComparison.Ordinal));
        Assert.All(handler.Tokens, token => Assert.Equal("Bearer token-secreto", token));
        Assert.DoesNotContain(handler.Urls, url => url.Contains("token-secreto", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Unknown_kpi_retries_without_activity_and_a_plain_400_does_not()
    {
        var activity = 0;
        var plain = Handler(_ =>
        {
            Interlocked.Increment(ref activity);
            return Text(HttpStatusCode.BadRequest, "invalid timezone");
        });
        using var plainClient = Client(plain, out _);
        var failed = 0;
        await Run(
            plainClient,
            ["2026-01-02"],
            (_, _, _) => Task.CompletedTask,
            fail: (_, _, _) =>
            {
                Interlocked.Increment(ref failed);
                return Task.CompletedTask;
            });
        Assert.Equal(1, failed);
        Assert.Equal(4, activity);
        Assert.All(plain.Urls, url => Assert.Contains("activity_sessions", Unescape(url), StringComparison.Ordinal));

        var fallback = Handler(request =>
        {
            var url = Unescape(request.RequestUri!.ToString());
            if (url.Contains("activity_sessions", StringComparison.Ordinal))
                return Text(HttpStatusCode.BadRequest, "unknown kpi activity_sessions");
            return Csv(url.Contains("groupings=install_time,", StringComparison.Ordinal) ? LifetimeDetail() : LifetimeControl());
        });
        using var fallbackClient = Client(fallback, out _);
        AppsFlyerMasterSlice? saved = null;
        await Run(fallbackClient, ["2026-01-02"], (slice, _, _) =>
        {
            saved = slice;
            return Task.CompletedTask;
        });
        Assert.Equal(8, Assert.Single(saved!.Metrics, row => row.AppId == "app.one").Sessions);
        Assert.Contains(fallback.Urls, url => !Unescape(url).Contains("activity_sessions", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_open_app_holds_the_day_and_a_block_falls_back_to_one_day()
    {
        var held = Handler(request =>
        {
            var url = Unescape(request.RequestUri!.ToString());
            var app = url.Contains("app.two", StringComparison.Ordinal);
            return Csv(url.Contains("groupings=install_time,", StringComparison.Ordinal)
                ? Detail(activitySessions: "4", sessions: "0")
                : Control(app ? "99" : "10"));
        });
        using var heldClient = Client(held, out _);
        var persisted = 0;
        var failed = 0;
        var hold = await Run(heldClient, ["2026-01-02"], (_, _, _) =>
        {
            Interlocked.Increment(ref persisted);
            return Task.CompletedTask;
        }, fail: (_, _, _) =>
        {
            Interlocked.Increment(ref failed);
            return Task.CompletedTask;
        });
        Assert.Equal(0, persisted);
        Assert.Equal(1, failed);
        Assert.Equal(1, hold.FailedDays);

        var split = Handler(request =>
        {
            var url = Unescape(request.RequestUri!.ToString());
            var range = url.Contains("from=2026-01-02", StringComparison.Ordinal) && url.Contains("to=2026-01-03", StringComparison.Ordinal);
            if (url.Contains("groupings=install_time,", StringComparison.Ordinal))
                return Csv(range ? Detail(activitySessions: "4", sessions: "0", day: "2026-01-02") + DetailRow("2026-01-03") : Detail(activitySessions: "4", sessions: "0", day: DayOf(url)));
            return Csv(range ? Control("99", "2026-01-02") : Control("10", DayOf(url)));
        });
        using var splitClient = Client(split, out _);
        var days = new List<string>();
        await Run(splitClient, ["2026-01-02", "2026-01-03"], (slice, block, _) =>
        {
            days.AddRange(block);
            return Task.CompletedTask;
        });
        Assert.Equal(["2026-01-02", "2026-01-03"], days.Distinct().OrderBy(day => day).ToArray());
        Assert.Contains(split.Urls, url => Unescape(url).Contains("from=2026-01-02", StringComparison.Ordinal) && Unescape(url).Contains("to=2026-01-03", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_fresh_raw_pull_is_not_downloaded_and_the_row_cap_does_not_replace()
    {
        var ttl = Handler(request =>
        {
            var url = Unescape(request.RequestUri!.ToString());
            if (url.Contains("/raw-data/", StringComparison.Ordinal))
                return Csv(Raw("facebook", outside: false));
            return Csv(url.Contains("groupings=install_time,", StringComparison.Ordinal) ? Detail(activitySessions: "4", sessions: "0") : Control());
        });
        using var ttlClient = Client(ttl, out _);
        var replaced = 0;
        await new AppsFlyerCollector(ttlClient, [Apps[0]], "America/Sao_Paulo", "BRL", "af_purchase", metricsOnly: false, () => Now, (_, _, _) =>
        {
            var pulls = AppsFlyerRules.RawReports.ToDictionary(report => report, _ => Now.AddHours(-1), StringComparer.Ordinal);
            return Task.FromResult<IReadOnlyDictionary<string, DateTime>>(pulls);
        }).RunAsync(
            ["2026-01-10"],
            (_, _, _) => Task.CompletedTask,
            (row, _) =>
            {
                if (row.Replace)
                    Interlocked.Increment(ref replaced);
                return Task.CompletedTask;
            },
            (_, _, _) => Task.CompletedTask,
            (_, _, _) => Task.CompletedTask,
            CancellationToken.None);
        Assert.Equal(0, replaced);
        Assert.DoesNotContain(ttl.Urls, url => url.Contains("/raw-data/", StringComparison.Ordinal));

        var capped = Handler(request =>
        {
            var url = Unescape(request.RequestUri!.ToString());
            if (url.Contains("/raw-data/", StringComparison.Ordinal))
                return Csv(Raw("facebook", outside: false));
            return Csv(url.Contains("groupings=install_time,", StringComparison.Ordinal) ? Detail(activitySessions: "4", sessions: "0") : Control());
        });
        using var cappedClient = Client(capped, out _);
        string? message = null;
        var wrote = 0;
        await new AppsFlyerCollector(cappedClient, [Apps[0]], "America/Sao_Paulo", "BRL", "af_purchase", false, () => Now, rawRowCap: 1).RunAsync(
            ["2026-01-10"],
            (_, _, _) => Task.CompletedTask,
            (row, _) =>
            {
                if (row.Replace)
                    Interlocked.Increment(ref wrote);
                return Task.CompletedTask;
            },
            (_, reason, _) =>
            {
                message = reason;
                return Task.CompletedTask;
            },
            (_, _, _) => Task.CompletedTask,
            CancellationToken.None);
        Assert.Equal(0, wrote);
        Assert.Contains("cortado", message);
    }

    [Fact]
    public async Task Metrics_only_skips_raw_and_three_rate_limits_stop_the_run()
    {
        var quiet = Handler(request =>
        {
            var url = Unescape(request.RequestUri!.ToString());
            return Csv(url.Contains("groupings=install_time,", StringComparison.Ordinal) ? Detail(activitySessions: "4", sessions: "0") : Control());
        });
        using var quietClient = Client(quiet, out _);
        await new AppsFlyerCollector(quietClient, [Apps[0]], "America/Sao_Paulo", "BRL", "af_purchase", metricsOnly: true, () => Now).RunAsync(
            ["2026-01-10"],
            (_, _, _) => Task.CompletedTask,
            (_, _) => throw new InvalidOperationException("raw"),
            (_, _, _) => Task.CompletedTask,
            (_, _, _) => Task.CompletedTask,
            CancellationToken.None);
        Assert.DoesNotContain(quiet.Urls, url => url.Contains("/raw-data/", StringComparison.Ordinal));

        var limited = Handler(_ => Text(HttpStatusCode.TooManyRequests, "limit", "1"));
        using var limitedClient = Client(limited, out var waits);
        var stopped = await Run(limitedClient, ["2026-01-02"], (_, _, _) => Task.CompletedTask);
        Assert.True(stopped.Stopped);
        Assert.Equal(1, stopped.FailedDays);
        Assert.Contains(waits, wait => wait >= TimeSpan.FromSeconds(15));
    }

    [Fact]
    public async Task An_unreadable_event_time_stays_on_the_report_day()
    {
        var handler = Handler(request =>
        {
            var url = Unescape(request.RequestUri!.ToString());
            if (url.Contains("/raw-data/", StringComparison.Ordinal))
                return Csv("Event Time,Event Value,Event Revenue,Media Source,AppsFlyer ID\nnao-e-hora,,1,facebook,af-1\n");
            return Csv(url.Contains("groupings=install_time,", StringComparison.Ordinal)
                ? Detail(activitySessions: "4", sessions: "0", day: "2026-01-10")
                : Control("10", "2026-01-10"));
        });
        using var client = Client(handler, out _);
        AppsFlyerPurchase? purchase = null;
        await new AppsFlyerCollector(client, [Apps[0]], "America/Sao_Paulo", "BRL", "af_purchase", false, () => Now).RunAsync(
            ["2026-01-10"],
            (_, _, _) => Task.CompletedTask,
            (row, _) =>
            {
                purchase = row.Purchases.Single();
                return Task.CompletedTask;
            },
            (_, _, _) => Task.CompletedTask,
            (_, _, _) => Task.CompletedTask,
            CancellationToken.None);
        Assert.NotNull(purchase);
        Assert.Equal("2026-01-10", purchase.EventDate);
        Assert.Equal(new DateTime(2026, 1, 10, 0, 0, 0, DateTimeKind.Utc), purchase.EventTimeUtc);
    }

    private static async Task<AppsFlyerRunResult> Run(
        AppsFlyerClient client,
        IReadOnlyList<string> days,
        Func<AppsFlyerMasterSlice, IReadOnlyList<string>, CancellationToken, Task> persist,
        Func<AppsFlyerRawResult, CancellationToken, Task>? raw = null,
        Func<string, string?, CancellationToken, Task>? finish = null,
        Func<IReadOnlyList<string>, string, CancellationToken, Task>? fail = null)
    {
        return await new AppsFlyerCollector(client, Apps, "America/Sao_Paulo", "BRL", "af_purchase", metricsOnly: false, () => Now).RunAsync(
            days,
            persist,
            raw ?? ((_, _) => Task.CompletedTask),
            finish ?? ((_, _, _) => Task.CompletedTask),
            fail ?? ((_, _, _) => Task.CompletedTask),
            CancellationToken.None);
    }

    private static string DayOf(string url)
    {
        var from = url.IndexOf("from=", StringComparison.Ordinal);
        return url.Substring(from + 5, 10);
    }

    private static string Detail(string activitySessions, string sessions, string day = "2026-01-02")
        => "Install Time,Media Source,Campaign,Campaign ID,Impressions,Clicks,Installs,Sessions,Cost,Revenue,Activity Sessions,Activity Revenue,Activity - Event Counter - af_purchase\n"
           + DetailRow(day, activitySessions, sessions);

    private static string DetailRow(string day, string activitySessions = "4", string sessions = "0")
        => day + ",facebook,Camp,9,10,2,1," + sessions + ",1.25,0," + activitySessions + ",9.5,3\n";

    private static string Control(string impressions = "10", string day = "2026-01-02", string activitySessions = "4")
        => "Install Time,Impressions,Clicks,Installs,Sessions,Cost,Revenue,Activity Sessions,Activity Revenue,Activity - Event Counter - af_purchase\n"
           + day + "," + impressions + ",2,1,0,1.25,0," + activitySessions + ",9.5,3\n";

    private static string LifetimeDetail()
        => "Install Time,Media Source,Campaign,Campaign ID,Impressions,Clicks,Installs,Sessions,Cost,Revenue,Event Counter - af_purchase\n"
           + "2026-01-02,facebook,Camp,9,10,2,1,8,1.25,4,1\n";

    private static string LifetimeControl()
        => "Install Time,Impressions,Clicks,Installs,Sessions,Cost,Revenue,Event Counter - af_purchase\n"
           + "2026-01-02,10,2,1,8,1.25,4,1\n";

    private static string Raw(string media, bool outside)
    {
        var touch = outside ? "2025-01-01 00:00:00" : "2026-01-10 10:00:00";
        return "Event Time,Event Value,Event Revenue,Media Source,AppsFlyer ID,Attributed Touch Type,Attributed Touch Time,Install Time,Is Retargeting\n"
               + "2026-01-10 12:00:00,\"{\"\"af_order_id\"\":\"\"PED-1\"\"}\",10.5," + media + ",af-1,click," + touch + ",2026-01-10 12:00:00,false\n";
    }

    private static string Unescape(string url)
        => Uri.UnescapeDataString(url);

    private static AppsFlyerClient Client(ProbeHandler handler, out List<TimeSpan> waits)
    {
        var recorded = new List<TimeSpan>();
        waits = recorded;
        return new AppsFlyerClient(new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan }, "token-secreto", OpenGate(), (wait, _) =>
        {
            recorded.Add(wait);
            return Task.CompletedTask;
        });
    }

    private static RateGate OpenGate()
        => new(new RateLimits(100, 1000, null, TimeSpan.Zero) { MinWait = TimeSpan.Zero });

    private static HttpResponseMessage Csv(string body)
        => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "text/csv") };

    private static HttpResponseMessage Text(HttpStatusCode status, string body, string? retryAfter = null)
    {
        var response = new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "text/plain") };
        if (retryAfter is not null)
            response.Headers.TryAddWithoutValidation("Retry-After", retryAfter);
        return response;
    }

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
