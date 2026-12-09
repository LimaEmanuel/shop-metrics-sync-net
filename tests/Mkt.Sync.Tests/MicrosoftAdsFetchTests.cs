using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Mkt.Sync.Adapters.MicrosoftAds;
using Mkt.Sync.Core.Limits;
using Mkt.Sync.Core.MicrosoftAds;

namespace Mkt.Sync.Tests;

public class MicrosoftAdsFetchTests
{
    [Fact]
    public async Task Closed_day_persists_campaign_group_ad_and_goal_and_unescapes_the_download_url()
    {
        var handler = Handler(Script(static (_, name, _, _) => Report(name, "2026-01-02", "2026-01-02")));
        using var client = Client(handler, out var waits);
        MicrosoftAdsSlice? saved = null;
        var failed = 0;
        var result = await new MicrosoftAdsCollector(client).RunAsync(
            MicrosoftAdsGranularity.Daily,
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
        Assert.NotNull(saved);
        Assert.Equal(3, saved.Metrics.Count);
        Assert.Equal("Compra", Assert.Single(saved.Conversions).ConversionAction);
        Assert.Equal("3", Assert.Single(saved.Entities, entity => entity.EntityType == "ad").ParentPlatformId);
        Assert.Equal("9", Assert.Single(saved.Entities, entity => entity.EntityType == "adgroup").ParentPlatformId);
        Assert.Contains(handler.Bodies, body => body.Contains("dev&amp;token", StringComparison.Ordinal));
        Assert.Contains(handler.Bodies, body => body.Contains("<ReportTimeZone i:nil=\"true\"/>", StringComparison.Ordinal));
        Assert.Contains(handler.Urls, url => url.Contains("sig=a&se=b", StringComparison.Ordinal));
        Assert.DoesNotContain(handler.Urls, url => url.Contains("&amp;", StringComparison.Ordinal));
        Assert.DoesNotContain(handler.Urls, url => url.Contains("access-secret", StringComparison.Ordinal));
        Assert.Empty(waits);
    }

    [Fact]
    public async Task Spend_gap_is_not_persisted_and_a_failing_block_falls_back_to_the_day()
    {
        var gapHandler = Handler(Script(static (_, name, _, _) => name == "mkt-summary"
            ? Summary("50", "100", "10")
            : Report(name, "2026-01-02", "2026-01-02")));
        using var gapClient = Client(gapHandler, out _);
        var persisted = 0;
        var failed = 0;
        var gap = await new MicrosoftAdsCollector(gapClient).RunAsync(
            MicrosoftAdsGranularity.Daily,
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
        Assert.False(gap.Stopped);

        var saved = new List<string>();
        var blockHandler = Handler(Script(static (body, name, start, end) =>
        {
            if (start != end)
                return Error();
            return Report(name, start, end);
        }));
        using var blockClient = Client(blockHandler, out _);
        var block = await new MicrosoftAdsCollector(blockClient).RunAsync(
            MicrosoftAdsGranularity.Daily,
            ["2026-01-02", "2026-01-03"],
            null,
            (slice, days, _) =>
            {
                lock (saved)
                    saved.AddRange(days);
                return Task.CompletedTask;
            },
            (_, _, _) => throw new InvalidOperationException("o dia que fecha não falha"),
            CancellationToken.None);
        Assert.Equal(0, block.FailedDays);
        Assert.Equal(["2026-01-02", "2026-01-03"], saved.Order(StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public async Task Hourly_keeps_campaign_hours_and_asks_for_the_account_time_zone()
    {
        var handler = Handler(Script(static (_, name, _, _) => name == "mkt-summary"
            ? Summary("1.00", "10", "2")
            : "TimePeriod,CampaignId,CampaignName,CampaignStatus,CurrencyCode,Impressions,Clicks,Spend,Conversions,Revenue\n2026-01-08|14,9,Campanha,Active,BRL,10,2,1.00,0,0\n"));
        using var client = Client(handler, out _);
        MicrosoftAdsSlice? saved = null;
        var result = await new MicrosoftAdsCollector(client).RunAsync(
            MicrosoftAdsGranularity.Hourly,
            ["2026-01-08"],
            "America/Sao_Paulo",
            (slice, _, _) =>
            {
                saved = slice;
                return Task.CompletedTask;
            },
            (_, _, _) => throw new InvalidOperationException("hora fechada não falha"),
            CancellationToken.None);

        Assert.Equal(0, result.FailedDays);
        var metric = Assert.Single(saved!.Metrics);
        Assert.Equal(14, metric.Hour);
        Assert.Equal("hourly", metric.Granularity);
        Assert.Equal("campaign", metric.EntityLevel);
        Assert.Empty(saved.Conversions);
        Assert.Contains(handler.Bodies, body => body.Contains("<ReportTimeZone>Brasilia</ReportTimeZone>", StringComparison.Ordinal));
        Assert.DoesNotContain(handler.Bodies, body => body.Contains("mkt-goals", StringComparison.Ordinal));
        Assert.DoesNotContain(handler.Bodies, body => body.Contains("mkt-adgroup", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Empty_download_is_a_validated_zero_day()
    {
        var handler = Handler((url, body) =>
        {
            if (url.Contains("/token", StringComparison.Ordinal))
                return (200, """{"access_token":"access-secret"}""", null, null);
            if (body.Contains("SubmitGenerateReport", StringComparison.Ordinal))
                return (200, "<SubmitGenerateReportResponse><ReportRequestId>zero</ReportRequestId></SubmitGenerateReportResponse>", null, null);
            return (200, "<PollGenerateReportResponse><Status>Success</Status><ReportDownloadUrl></ReportDownloadUrl></PollGenerateReportResponse>", null, null);
        });
        using var client = Client(handler, out _);
        MicrosoftAdsSlice? saved = null;
        var result = await new MicrosoftAdsCollector(client).RunAsync(
            MicrosoftAdsGranularity.Daily,
            ["2026-01-02"],
            null,
            (slice, _, _) =>
            {
                saved = slice;
                return Task.CompletedTask;
            },
            (_, _, _) => throw new InvalidOperationException("dia zerado não falha"),
            CancellationToken.None);

        Assert.Equal(0, result.FailedDays);
        Assert.Empty(saved!.Metrics);
        Assert.Contains("2026-01-02", saved.ValidatedDays);
        Assert.DoesNotContain(handler.Urls, url => url.StartsWith("https://download.test/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Expired_token_refreshes_once_and_a_second_rejection_stops_the_run()
    {
        var refreshed = 0;
        var submissions = 0;
        var refreshHandler = Handler((url, body) =>
        {
            if (url.Contains("/token", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref refreshed);
                return (200, """{"access_token":"access-secret"}""", null, null);
            }

            if (body.Contains("SubmitGenerateReport", StringComparison.Ordinal) && Interlocked.Increment(ref submissions) == 1)
                return (401, "", null, null);
            return Script(static (_, name, start, end) => Report(name, start, end))(url, body);
        });
        using var refreshClient = Client(refreshHandler, out _);
        var saved = 0;
        var refreshedRun = await new MicrosoftAdsCollector(refreshClient).RunAsync(
            MicrosoftAdsGranularity.Daily,
            ["2026-01-02"],
            null,
            (_, _, _) =>
            {
                Interlocked.Increment(ref saved);
                return Task.CompletedTask;
            },
            (_, _, _) => Task.CompletedTask,
            CancellationToken.None);
        Assert.False(refreshedRun.Stopped);
        Assert.Equal(0, refreshedRun.FailedDays);
        Assert.Equal(1, saved);
        Assert.True(refreshed >= 2);

        var denied = 0;
        var deniedHandler = Handler((url, _) =>
        {
            if (url.Contains("/token", StringComparison.Ordinal))
                return (200, """{"access_token":"access-secret"}""", null, null);
            Interlocked.Increment(ref denied);
            return (401, "", null, null);
        });
        using var deniedClient = Client(deniedHandler, out _);
        var persisted = 0;
        var deniedRun = await new MicrosoftAdsCollector(deniedClient).RunAsync(
            MicrosoftAdsGranularity.Daily,
            ["2026-01-02"],
            null,
            (_, _, _) =>
            {
                Interlocked.Increment(ref persisted);
                return Task.CompletedTask;
            },
            (_, _, _) => Task.CompletedTask,
            CancellationToken.None);
        Assert.True(deniedRun.Stopped);
        Assert.Equal(0, persisted);
        Assert.True(denied >= 2);
    }

    [Fact]
    public async Task Rate_limit_stops_on_the_third_strike_and_a_server_error_tries_four_times()
    {
        var limited = 0;
        var limitHandler = Handler((url, _) =>
        {
            if (url.Contains("/token", StringComparison.Ordinal))
                return (200, """{"access_token":"access-secret"}""", null, null);
            Interlocked.Increment(ref limited);
            return (429, "", null, "1");
        });
        using var limitClient = Client(limitHandler, out var waits);
        var limit = await new MicrosoftAdsCollector(limitClient).RunAsync(
            MicrosoftAdsGranularity.Daily,
            ["2026-01-02"],
            null,
            (_, _, _) => throw new InvalidOperationException("limite não grava"),
            (_, _, _) => Task.CompletedTask,
            CancellationToken.None);
        Assert.True(limit.Stopped);
        Assert.Equal(1, limit.FailedDays);
        Assert.Contains(waits, wait => wait > TimeSpan.FromSeconds(15) && wait < TimeSpan.FromSeconds(17));
        Assert.True(limited >= 3);

        var server = 0;
        var serverHandler = Handler((url, _) =>
        {
            if (url.Contains("/token", StringComparison.Ordinal))
                return (200, """{"access_token":"access-secret"}""", null, null);
            Interlocked.Increment(ref server);
            return (500, "", null, null);
        });
        using var serverClient = Client(serverHandler, out _);
        var failed = 0;
        var transient = await new MicrosoftAdsCollector(serverClient).RunAsync(
            MicrosoftAdsGranularity.Daily,
            ["2026-01-02"],
            null,
            (_, _, _) => throw new InvalidOperationException("erro de rede não grava"),
            (_, _, _) =>
            {
                Interlocked.Increment(ref failed);
                return Task.CompletedTask;
            },
            CancellationToken.None);
        Assert.False(transient.Stopped);
        Assert.Equal(1, failed);
        Assert.True(server >= 4);
    }

    [Fact]
    public async Task Developer_token_fault_stops_without_another_refresh()
    {
        var tokens = 0;
        var handler = Handler((url, _) =>
        {
            if (url.Contains("/token", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref tokens);
                return (200, """{"access_token":"access-secret"}""", null, null);
            }

            return (200, "<s:Fault><faultstring>Invalid DeveloperToken</faultstring><ErrorCode>105</ErrorCode></s:Fault>", null, null);
        });
        using var client = Client(handler, out _);
        var result = await new MicrosoftAdsCollector(client).RunAsync(
            MicrosoftAdsGranularity.Daily,
            ["2026-01-02"],
            null,
            (_, _, _) => throw new InvalidOperationException("developer token não grava"),
            (_, message, _) =>
            {
                Assert.Contains("DeveloperToken", message, StringComparison.Ordinal);
                return Task.CompletedTask;
            },
            CancellationToken.None);

        Assert.True(result.Stopped);
        Assert.Equal(1, tokens);
    }

    private static Func<string, string, (int Status, string Body, byte[]? Bytes, string? RetryAfter)> Script(
        Func<string, string, string, string, string> csv)
        => (url, body) =>
        {
            if (url.Contains("/token", StringComparison.Ordinal))
                return (200, """{"access_token":"access-secret"}""", null, null);
            if (body.Contains("SubmitGenerateReport", StringComparison.Ordinal))
            {
                var name = Extract(body, "ReportName");
                var (start, end) = Dates(body);
                var id = name + "|" + start + "|" + end;
                return (200, "<SubmitGenerateReportResponse><ReportRequestId>" + id + "</ReportRequestId></SubmitGenerateReportResponse>", null, null);
            }

            if (body.Contains("PollGenerateReport", StringComparison.Ordinal))
            {
                var id = Extract(body, "ReportRequestId");
                var csvBody = csv(body, id.Split('|')[0], id.Split('|')[1], id.Split('|')[2]);
                if (csvBody == "error")
                    return (200, "<PollGenerateReportResponse><Status>Error</Status></PollGenerateReportResponse>", null, null);
                if (csvBody == "empty")
                    return (200, "<PollGenerateReportResponse><Status>Success</Status><ReportDownloadUrl></ReportDownloadUrl></PollGenerateReportResponse>", null, null);
                return (200, "<PollGenerateReportResponse><Status>Success</Status><ReportDownloadUrl>https://download.test/" + Uri.EscapeDataString(id) + "?sig=a&amp;se=b</ReportDownloadUrl></PollGenerateReportResponse>", null, null);
            }

            if (url.StartsWith("https://download.test/", StringComparison.Ordinal))
            {
                var id = Uri.UnescapeDataString(url["https://download.test/".Length..].Split('?')[0]);
                var parts = id.Split('|');
                return (200, "", Zip(csv(url, parts[0], parts[1], parts[2])), null);
            }

            return (500, "", null, null);
        };

    private static string Report(string name, string start, string end)
    {
        if (name == "mkt-summary")
            return Summary(start == end ? "5.00" : "10.00", start == end ? "100" : "200", start == end ? "10" : "20");
        if (name is "mkt-campaign" or "mkt-campaign-hourly")
        {
            var rows = new StringBuilder("TimePeriod,CampaignId,CampaignName,CampaignStatus,CurrencyCode,Impressions,Clicks,Spend,Conversions,Revenue\n");
            foreach (var day in Days(start, end))
                rows.Append(day).Append(",9,Campanha,Active,BRL,100,10,5.00,2,20\n");
            return rows.ToString();
        }

        if (name == "mkt-adgroup")
            return "TimePeriod,CampaignId,CampaignName,AdGroupId,AdGroupName,Status,CurrencyCode,Impressions,Clicks,Spend,Conversions,Revenue\n"
                + start + ",9,Campanha,3,\"Grupo, Sul\",Paused,BRL,40,4,4,1,8\n";
        if (name == "mkt-ad")
            return "TimePeriod,CampaignId,CampaignName,AdGroupId,AdGroupName,AdId,AdTitle,AdStatus,CurrencyCode,Impressions,Clicks,Spend,Conversions,Revenue\n"
                + start + ",9,Campanha,3,Grupo,7,Anuncio,Active,BRL,20,2,2,1,4\n";
        if (name == "mkt-goals")
            return "TimePeriod,CampaignId,Goal,GoalId,AllConversions,AllRevenue\n"
                + start + ",9,Compra,1,2,20\n"
                + start + ",9,Zero,2,0,0\n";
        return "";
    }

    private static string Summary(string spend, string impressions, string clicks)
        => "CampaignId,Impressions,Clicks,Spend,Conversions\n9," + impressions + "," + clicks + "," + spend + ",2\n";

    private static string Error() => "error";

    private static IEnumerable<string> Days(string start, string end)
    {
        var day = DateOnly.ParseExact(start, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        var last = DateOnly.ParseExact(end, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        while (day <= last)
        {
            yield return day.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
            day = day.AddDays(1);
        }
    }

    private static (string Start, string End) Dates(string body)
    {
        var end = Regex.Match(body, "<CustomDateRangeEnd>(.*?)</CustomDateRangeEnd>", RegexOptions.Singleline);
        var start = Regex.Match(body, "<CustomDateRangeStart>(.*?)</CustomDateRangeStart>", RegexOptions.Singleline);
        return (Ymd(start.Groups[1].Value), Ymd(end.Groups[1].Value));
    }

    private static string Ymd(string block)
    {
        var year = Extract(block, "Year");
        var month = Extract(block, "Month").PadLeft(2, '0');
        var day = Extract(block, "Day").PadLeft(2, '0');
        return year + "-" + month + "-" + day;
    }

    private static string Extract(string xml, string tag)
    {
        var match = Regex.Match(xml, "<(?:\\w+:)?" + tag + "(?:\\s[^>]*)?>([\\s\\S]*?)</(?:\\w+:)?" + tag + ">", RegexOptions.IgnoreCase);
        return match.Success ? match.Groups[1].Value.Trim() : "";
    }

    private static byte[] Zip(string csv)
    {
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, true))
        {
            var entry = zip.CreateEntry("report.csv");
            using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            writer.Write(csv);
        }

        return stream.ToArray();
    }

    private static HttpResponseMessage Text(int status, string body, string media)
        => new((HttpStatusCode)status)
        {
            Content = new StringContent(body, Encoding.UTF8, media),
        };

    private static ProbeHandler Handler(Func<string, string, (int Status, string Body, byte[]? Bytes, string? RetryAfter)> route)
        => new(route);

    private static MicrosoftAdsClient Client(ProbeHandler handler, out List<TimeSpan> waits)
    {
        var recorded = new List<TimeSpan>();
        waits = recorded;
        var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        return new MicrosoftAdsClient(
            http,
            new MicrosoftAdsCredential("client", "secret", "refresh", "dev&token", "77", "55"),
            new RateGate(new RateLimits(100, 100, null, TimeSpan.Zero) { MinWait = TimeSpan.Zero }),
            (wait, _) =>
            {
                lock (recorded)
                    recorded.Add(wait);
                return Task.CompletedTask;
            });
    }

    private sealed class ProbeHandler : HttpMessageHandler
    {
        private readonly Func<string, string, (int Status, string Body, byte[]? Bytes, string? RetryAfter)> _route;

        public ProbeHandler(Func<string, string, (int Status, string Body, byte[]? Bytes, string? RetryAfter)> route)
        {
            _route = route;
        }

        public List<string> Urls { get; } = [];

        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri?.ToString() ?? "";
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            lock (Urls)
            {
                Urls.Add(url);
                Bodies.Add(body);
            }

            var result = _route(url, body);
            HttpResponseMessage response;
            if (result.Bytes is not null)
            {
                response = new HttpResponseMessage((HttpStatusCode)result.Status)
                {
                    Content = new ByteArrayContent(result.Bytes),
                };
            }
            else
            {
                response = Text(result.Status, result.Body, url.Contains("/token", StringComparison.Ordinal) ? "application/json" : "text/xml");
            }

            if (result.RetryAfter is not null)
                response.Headers.TryAddWithoutValidation("Retry-After", result.RetryAfter);
            return response;
        }
    }
}
