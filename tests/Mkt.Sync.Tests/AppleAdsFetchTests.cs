using System.Net;
using System.Security.Cryptography;
using System.Text;
using Mkt.Sync.Adapters.AppleAds;
using Mkt.Sync.Core.AppleAds;
using Mkt.Sync.Core.Limits;

namespace Mkt.Sync.Tests;

public class AppleAdsFetchTests
{
    private static readonly DateTime Now = new(2026, 1, 10, 12, 0, 0, DateTimeKind.Utc);
    private static readonly AppleAdsCredentials Creds = CreateCreds();

    [Fact]
    public async Task A_long_rate_wait_stops_immediately_and_the_third_limit_stops_the_run()
    {
        var longCalls = 0;
        var longWaits = 0;
        using var longGate = OpenGate();
        using var longClient = Client(longGate, (_, _) =>
        {
            Interlocked.Increment(ref longWaits);
            return Task.CompletedTask;
        }, request =>
        {
            if (IsToken(request))
                return Token();
            Interlocked.Increment(ref longCalls);
            var response = Json("{\"error\":\"limit\"}", HttpStatusCode.TooManyRequests);
            response.Headers.TryAddWithoutValidation("Retry-After", "121");
            return response;
        });
        await Assert.ThrowsAsync<AppleAdsQuotaException>(() => longClient.ReportAsync(
            "ad", AppleAdsFamily.Apps, "2026-01-02", "2026-01-02", AppleAdsGranularity.Daily, null, CancellationToken.None));
        Assert.Equal(1, longCalls);
        Assert.Equal(0, longWaits);

        var calls = 0;
        var waits = new List<TimeSpan>();
        using var gate = OpenGate();
        using var client = Client(gate, (wait, _) =>
        {
            waits.Add(wait);
            return Task.CompletedTask;
        }, request =>
        {
            if (IsToken(request))
                return Token();
            Interlocked.Increment(ref calls);
            var response = Json("{\"error\":\"limit\"}", HttpStatusCode.TooManyRequests);
            response.Headers.TryAddWithoutValidation("Retry-After", "10");
            return response;
        });
        await Assert.ThrowsAsync<AppleAdsQuotaException>(() => client.ReportAsync(
            "ad", AppleAdsFamily.Apps, "2026-01-02", "2026-01-02", AppleAdsGranularity.Daily, null, CancellationToken.None));
        Assert.Equal(3, calls);
        Assert.Equal(2, waits.Count);
        Assert.All(waits, wait => Assert.InRange(wait.TotalSeconds, 24, 26));
    }

    [Fact]
    public async Task A_bad_request_is_not_retried_a_server_error_stops_at_four_and_low_remaining_waits()
    {
        var badCalls = 0;
        var badWaits = 0;
        using var badGate = OpenGate();
        using var badClient = Client(badGate, (_, _) =>
        {
            Interlocked.Increment(ref badWaits);
            return Task.CompletedTask;
        }, request =>
        {
            if (IsToken(request))
                return Token();
            Interlocked.Increment(ref badCalls);
            return Json("{\"error\":\"invalid\"}", HttpStatusCode.BadRequest);
        });
        await Assert.ThrowsAsync<AppleAdsValidationException>(() => badClient.ReportAsync(
            "ad", AppleAdsFamily.Apps, "2026-01-02", "2026-01-02", AppleAdsGranularity.Daily, null, CancellationToken.None));
        Assert.Equal(1, badCalls);
        Assert.Equal(0, badWaits);

        var serverCalls = 0;
        var serverWaits = new List<TimeSpan>();
        using var serverGate = OpenGate();
        using var serverClient = Client(serverGate, (wait, _) =>
        {
            serverWaits.Add(wait);
            return Task.CompletedTask;
        }, request =>
        {
            if (IsToken(request))
                return Token();
            Interlocked.Increment(ref serverCalls);
            return Json("{\"error\":\"later\"}", HttpStatusCode.InternalServerError);
        });
        await Assert.ThrowsAsync<AppleAdsIncompleteException>(() => serverClient.ReportAsync(
            "ad", AppleAdsFamily.Apps, "2026-01-02", "2026-01-02", AppleAdsGranularity.Daily, null, CancellationToken.None));
        Assert.Equal(4, serverCalls);
        Assert.Equal(3, serverWaits.Count);
        Assert.InRange(serverWaits[0].TotalSeconds, 1.5, 2.1);
        Assert.InRange(serverWaits[1].TotalSeconds, 3.5, 4.1);
        Assert.InRange(serverWaits[2].TotalSeconds, 7.5, 8.1);

        var waits = new List<TimeSpan>();
        var remainingCalls = 0;
        using var budgetGate = OpenGate();
        using var budgetClient = Client(budgetGate, (wait, _) =>
        {
            waits.Add(wait);
            return Task.CompletedTask;
        }, request =>
        {
            if (IsToken(request))
                return Token();
            Interlocked.Increment(ref remainingCalls);
            var response = Json(Envelope(Row("10", "2026-01-02", null, 4, 1, 0, "1.00"), 1));
            response.Headers.TryAddWithoutValidation("RateLimit-Remaining", "4");
            response.Headers.TryAddWithoutValidation("RateLimit-Reset", "7");
            return response;
        });
        await budgetClient.ReportAsync("ad", AppleAdsFamily.Apps, "2026-01-02", "2026-01-02", AppleAdsGranularity.Daily, null, CancellationToken.None);
        await budgetClient.ReportAsync("ad", AppleAdsFamily.Apps, "2026-01-02", "2026-01-02", null, null, CancellationToken.None);
        Assert.Equal(2, remainingCalls);
        Assert.Contains(waits, wait => wait.TotalSeconds is >= 6.5 and <= 7.5);
    }

    [Fact]
    public async Task Unauthorized_refreshes_the_token_once_and_later_pages_stay_within_two()
    {
        var tokens = 0;
        var unauthorized = 0;
        using var authGate = OpenGate();
        using var authClient = Client(authGate, (_, _) => Task.CompletedTask, request =>
        {
            if (IsToken(request))
            {
                Interlocked.Increment(ref tokens);
                return Token();
            }

            if (Interlocked.Increment(ref unauthorized) == 1)
                return Json("{\"error\":\"expired\"}", HttpStatusCode.Unauthorized);
            return Json(Envelope(Row("10", "2026-01-02", null, 4, 1, 0, "1.00"), 1));
        });
        var refreshed = await authClient.ReportAsync(
            "ad", AppleAdsFamily.Apps, "2026-01-02", "2026-01-02", AppleAdsGranularity.Daily, null, CancellationToken.None);
        Assert.Equal(2, tokens);
        Assert.Equal("10", Assert.Single(refreshed.Rows).CampaignId);

        var inflight = 0;
        var max = 0;
        var firstDone = 0;
        using var pageGate = OpenGate();
        using var pageClient = Client(pageGate, (_, _) => Task.CompletedTask, request =>
        {
            if (IsToken(request))
                return Token();
            var body = Body(request);
            var offset = Offset(body);
            if (offset > 0 && Volatile.Read(ref firstDone) == 0)
                throw new InvalidOperationException("A página seguinte saiu antes da primeira.");
            var now = Interlocked.Increment(ref inflight);
            int observed;
            do
            {
                observed = Volatile.Read(ref max);
                if (now <= observed)
                    break;
            }
            while (Interlocked.CompareExchange(ref max, now, observed) != observed);
            if (offset > 0)
                Thread.Sleep(80);
            Interlocked.Decrement(ref inflight);
            if (offset == 0)
                Volatile.Write(ref firstDone, 1);
            var id = (offset + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
            return Json(Envelope(Row(id, "2026-01-02", null, 1, 1, 0, "1.00"), 3));
        }, pageSize: 1);
        var pages = await pageClient.ReportAsync(
            "ad", AppleAdsFamily.Apps, "2026-01-02", "2026-01-02", AppleAdsGranularity.Daily, null, CancellationToken.None);
        Assert.Equal(3, pages.Rows.Count);
        Assert.Equal(2, max);
    }

    [Fact]
    public async Task A_missing_total_a_spend_gap_and_an_open_family_do_not_persist()
    {
        var persisted = 0;
        var failed = 0;
        var missing = Collector(_ => Json("{\"result\":{\"rows\":[" + Row("10", "2026-01-02", null, 4, 1, 0, "1.00") + "]}}"));
        var missingResult = await missing.RunAsync(
            AppleAdsGranularity.Daily,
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
        Assert.Equal(1, missingResult.FailedDays);
        Assert.False(missingResult.Stopped);

        persisted = 0;
        var gap = Collector(request =>
        {
            var body = Body(request);
            var spend = body.Contains("\"granularity\"", StringComparison.Ordinal) ? "1.50" : "10.00";
            return Json(Envelope(Row("10", "2026-01-02", null, 4, 1, 0, spend), 1));
        });
        await gap.RunAsync(
            AppleAdsGranularity.Daily,
            ["2026-01-02"],
            (_, _) => Task.CompletedTask,
            (_, _, _) =>
            {
                Interlocked.Increment(ref persisted);
                return Task.CompletedTask;
            },
            (_, _, _) => Task.CompletedTask,
            CancellationToken.None);
        Assert.Equal(0, persisted);

        persisted = 0;
        var both = Collector(request =>
        {
            var body = Body(request);
            var brands = request.RequestUri!.AbsolutePath.Contains("business-brands", StringComparison.Ordinal);
            var control = !body.Contains("\"granularity\"", StringComparison.Ordinal);
            var spend = brands && control ? "9.00" : "1.50";
            return Json(Envelope(Row("10", "2026-01-02", null, 4, 1, 0, spend), 1));
        }, families: [AppleAdsFamily.Apps, AppleAdsFamily.Brands]);
        await both.RunAsync(
            AppleAdsGranularity.Daily,
            ["2026-01-02"],
            (_, _) => Task.CompletedTask,
            (_, _, _) =>
            {
                Interlocked.Increment(ref persisted);
                return Task.CompletedTask;
            },
            (_, _, _) => Task.CompletedTask,
            CancellationToken.None);
        Assert.Equal(0, persisted);
    }

    [Fact]
    public async Task A_deleted_campaign_absent_from_the_account_report_is_queried_by_id()
    {
        var sawFilter = false;
        AppleAdsSlice? slice = null;
        var collector = Collector(request =>
        {
            var body = Body(request);
            if (body.Contains("\"value\":\"20\"", StringComparison.Ordinal))
            {
                sawFilter = true;
                return Json(Envelope(Row("20", "2026-01-02", null, 2, 1, 1, "2.00", "Apagada"), 1));
            }

            return Json(Envelope(Row("10", "2026-01-02", null, 4, 1, 0, "1.00"), 1));
        }, deleted: Campaign("20", "Apagada", deleted: true));
        await collector.RunAsync(
            AppleAdsGranularity.Daily,
            ["2026-01-02"],
            (_, _) => Task.CompletedTask,
            (found, _, _) =>
            {
                slice = found;
                return Task.CompletedTask;
            },
            (_, message, _) => throw new InvalidOperationException(message),
            CancellationToken.None);
        Assert.True(sawFilter);
        Assert.Equal(["10", "20"], slice!.Metrics.Select(metric => metric.CampaignPlatformId).Order().ToArray());
        Assert.Contains("2026-01-02", slice.ValidatedDays);
    }

    [Fact]
    public async Task An_illegible_hour_does_not_fall_back_to_daily_and_a_zero_day_is_validated()
    {
        var bodies = new List<string>();
        var persisted = 0;
        var hourly = Collector(request =>
        {
            var body = Body(request);
            lock (bodies)
                bodies.Add(body);
            return Json(Envelope(Row("10", "2026-01-02", null, 4, 1, 0, "1.00"), 1));
        });
        await hourly.RunAsync(
            AppleAdsGranularity.Hourly,
            ["2026-01-02"],
            (_, _) => Task.CompletedTask,
            (_, _, _) =>
            {
                Interlocked.Increment(ref persisted);
                return Task.CompletedTask;
            },
            (_, _, _) => Task.CompletedTask,
            CancellationToken.None);
        Assert.Equal(0, persisted);
        Assert.DoesNotContain(bodies, body => body.Contains("DAILY", StringComparison.Ordinal));

        AppleAdsSlice? empty = null;
        var quiet = Collector(_ => Json("{\"result\":{},\"pagination\":{\"totalCount\":0}}"));
        await quiet.RunAsync(
            AppleAdsGranularity.Daily,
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
    }

    [Fact]
    public async Task A_block_that_does_not_close_falls_back_to_one_day_and_hourly_rebases()
    {
        var days = new List<string>();
        var wide = Collector(request =>
        {
            var body = Body(request);
            var start = Between(body, "\"start\":\"", "\"");
            var end = Between(body, "\"end\":\"", "\"");
            var control = !body.Contains("\"granularity\"", StringComparison.Ordinal);
            if (start != end && control)
                return Json(Envelope(Row("10", start, null, 4, 1, 0, "99.00"), 1));
            return Json(Envelope(Row("10", start, null, 4, 1, 0, "1.50"), 1));
        });
        await wide.RunAsync(
            AppleAdsGranularity.Daily,
            ["2026-01-02", "2026-01-03"],
            (_, _) => Task.CompletedTask,
            (_, block, _) =>
            {
                days.AddRange(block);
                return Task.CompletedTask;
            },
            (_, message, _) => throw new InvalidOperationException(message),
            CancellationToken.None);
        Assert.Equal(["2026-01-02", "2026-01-03"], days);

        var requested = new List<string>();
        AppleAdsSlice? rebased = null;
        var hourly = Collector(request =>
        {
            var body = Body(request);
            var start = Between(body, "\"start\":\"", "\"");
            lock (requested)
                requested.Add(start);
            if (start != "2026-01-02")
                return Json("{\"result\":{},\"pagination\":{\"totalCount\":0}}");
            return Json(Envelope(Row("10", "2026-01-02", 15, 4, 1, 0, "1.00"), 1));
        }, reportingTimezone: "UTC", storeTimezone: "America/Sao_Paulo");
        await hourly.RunAsync(
            AppleAdsGranularity.Hourly,
            ["2026-01-02"],
            (_, _) => Task.CompletedTask,
            (found, _, _) =>
            {
                rebased = found;
                return Task.CompletedTask;
            },
            (_, message, _) => throw new InvalidOperationException(message),
            CancellationToken.None);
        Assert.Contains("2026-01-01", requested);
        Assert.Contains("2026-01-03", requested);
        var metric = Assert.Single(rebased!.Metrics);
        Assert.Equal(12, metric.Hour);
        Assert.Equal("2026-01-02", metric.Date);
        Assert.DoesNotContain(requested, day => day.Contains("DAILY", StringComparison.Ordinal));
    }

    private static AppleAdsCollector Collector(
        Func<HttpRequestMessage, HttpResponseMessage> report,
        string? deleted = null,
        IReadOnlyList<AppleAdsFamily>? families = null,
        string reportingTimezone = "UTC",
        string storeTimezone = "UTC")
    {
        var handler = Handler(request =>
        {
            if (IsToken(request))
                return Token();
            var url = request.RequestUri?.AbsolutePath ?? "";
            if (url.Contains("/reports/", StringComparison.Ordinal))
                return report(request);
            if (url.Contains("/campaigns/query", StringComparison.Ordinal))
            {
                var body = Body(request);
                if (body.Contains("deleted", StringComparison.Ordinal))
                    return Json(deleted is null
                        ? "{\"result\":{},\"pagination\":{\"totalCount\":0}}"
                        : Envelope(deleted, 1));
                return Json(Envelope(Campaign("10", "Campanha", deleted: false), 1));
            }

            return report(request);
        });
        var client = new AppleAdsClient(Http(handler), Creds, OpenGate(), (_, _) => Task.CompletedTask);
        return new AppleAdsCollector(
            client,
            "ad",
            "MXN",
            reportingTimezone,
            storeTimezone,
            families ?? [AppleAdsFamily.Apps],
            Now);
    }

    private static AppleAdsClient Client(
        RateGate gate,
        Func<TimeSpan, CancellationToken, Task> delay,
        Func<HttpRequestMessage, HttpResponseMessage> next,
        int? pageSize = null)
    {
        var handler = Handler(next);
        var client = new AppleAdsClient(Http(handler), Creds, gate, delay, pageSize);
        return client;
    }

    private static string Campaign(string id, string name, bool deleted)
        => "{\"id\":\"" + id + "\",\"name\":\"" + name + "\",\"status\":\"" + (deleted ? "PAUSED" : "ENABLED")
            + "\",\"deleted\":" + (deleted ? "true" : "false")
            + ",\"startTime\":\"2026-01-01\",\"endTime\":\"2026-01-31\"}";

    private static string Row(string id, string date, int? hour, long impressions, long taps, long installs, string spend, string? name = null)
    {
        var hourJson = hour is null ? "" : ",\"hour\":" + hour.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var money = "\"localSpend\":{\"amount\":\"" + spend + "\",\"currency\":\"MXN\"}";
        var counts = "\"impressions\":" + impressions.ToString(System.Globalization.CultureInfo.InvariantCulture)
            + ",\"taps\":" + taps.ToString(System.Globalization.CultureInfo.InvariantCulture)
            + ",\"tapInstalls\":" + installs.ToString(System.Globalization.CultureInfo.InvariantCulture)
            + "," + money;
        var point = "{\"date\":\"" + date + "\"" + hourJson + "," + counts + "}";
        return "{\"metadata\":{\"id\":\"" + id + "\",\"name\":\"" + (name ?? "Campanha") + "\",\"status\":\"ENABLED\"},\"totalMetrics\":{"
            + counts + "},\"granularMetrics\":[" + point + "]}";
    }

    private static string Envelope(string rows, int total)
        => "{\"result\":{\"rows\":[" + rows + "]},\"pagination\":{\"totalCount\":" + total.ToString(System.Globalization.CultureInfo.InvariantCulture) + "}}";

    private static string Between(string body, string start, string end)
    {
        var at = body.IndexOf(start, StringComparison.Ordinal);
        if (at < 0)
            return "";
        var from = at + start.Length;
        var until = body.IndexOf(end, from, StringComparison.Ordinal);
        return until < 0 ? "" : body[from..until];
    }

    private static int Offset(string body)
    {
        const string marker = "\"offset\":";
        var at = body.IndexOf(marker, StringComparison.Ordinal);
        if (at < 0)
            return 0;
        var digits = new string(body.Skip(at + marker.Length).TakeWhile(char.IsDigit).ToArray());
        return int.Parse(digits, System.Globalization.CultureInfo.InvariantCulture);
    }

    private static bool IsToken(HttpRequestMessage request)
        => request.RequestUri?.Host.Contains("appleid.apple.com", StringComparison.Ordinal) == true;

    private static string Body(HttpRequestMessage request)
        => request.Content is null ? "" : request.Content.ReadAsStringAsync().GetAwaiter().GetResult();

    private static HttpResponseMessage Token()
        => Json("{\"access_token\":\"token\",\"expires_in\":3600}");

    private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK)
        => new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static RateGate OpenGate()
        => new(new RateLimits(100, 1000, null, TimeSpan.Zero) { MinWait = TimeSpan.Zero });

    private static HttpClient Http(HttpMessageHandler handler)
        => new(handler) { Timeout = Timeout.InfiniteTimeSpan };

    private static AppleAdsCredentials CreateCreds()
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return new AppleAdsCredentials("client", "team", "key", ecdsa.ExportPkcs8PrivateKeyPem());
    }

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
