using Mkt.Sync.Core.AppsFlyer;

namespace Mkt.Sync.Tests;

public class AppsFlyerRulesTests
{
    private const string Day = "2026-01-02";

    [Fact]
    public void Zero_activity_beats_lifetime_and_a_missing_header_falls_back()
    {
        var activity = Row(
            ("Activity Sessions", "0"),
            ("Sessions", "8"),
            ("Activity Revenue", "0"),
            ("Revenue", "4"));
        Assert.Equal(0m, AppsFlyerRules.Prefer(activity, ["Activity Sessions", "activity_sessions"], ["Sessions", "sessions"]));
        Assert.Equal(0m, AppsFlyerRules.Prefer(activity, ["Activity Revenue", "activity_revenue"], ["Revenue", "revenue"]));

        var lifetime = Row(("Sessions", "8"), ("Revenue", "4"));
        Assert.Equal(8m, AppsFlyerRules.Prefer(lifetime, ["Activity Sessions", "activity_sessions"], ["Sessions", "sessions"]));
        Assert.Equal(4m, AppsFlyerRules.Prefer(lifetime, ["Activity Revenue", "activity_revenue"], ["Revenue", "revenue"]));
    }

    [Fact]
    public void A_400_that_does_not_name_the_kpi_does_not_change_mode()
    {
        Assert.Null(AppsFlyerRules.NextMode(AppsFlyerKpiMode.Activity, "invalid timezone", "af_purchase"));
        Assert.Equal(
            AppsFlyerFailureKind.Parameter,
            AppsFlyerRules.Classify(400, "invalid timezone", AppsFlyerKpiMode.Activity, "af_purchase").Kind);
        Assert.Equal(
            AppsFlyerKpiMode.Lifetime,
            AppsFlyerRules.NextMode(AppsFlyerKpiMode.Activity, "unknown kpi activity_sessions", "af_purchase"));
        Assert.Equal(
            AppsFlyerKpiMode.Delivery,
            AppsFlyerRules.NextMode(AppsFlyerKpiMode.Lifetime, "unknown kpi event_counter_af_purchase", "af_purchase"));
    }

    [Fact]
    public void Detail_that_misses_the_control_does_not_close()
    {
        var pull = AppsFlyerRules.ReadMaster("app", Detail("10", "1.25"), Control("11", "1.25"), [Day], "af_purchase");
        var closed = AppsFlyerRules.TryCloseDay(pull, Day, "BRL", out _, out var reason);
        Assert.False(closed);
        Assert.Equal("impressões não fecham", reason);

        var money = AppsFlyerRules.ReadMaster("app", Detail("10", "1.25"), Control("10", "9.00"), [Day], "af_purchase");
        Assert.False(AppsFlyerRules.TryCloseDay(money, Day, "BRL", out _, out var moneyReason));
        Assert.Equal("custo não fecha", moneyReason);
    }

    [Fact]
    public void Missing_campaign_id_does_not_merge_different_names()
    {
        var detail = """
            Install Time,Media Source,Campaign,Campaign ID,Impressions,Clicks,Installs,Cost,Activity Sessions,Activity Revenue
            2026-01-02,facebook,Um,None,1,0,0,0,1,0
            2026-01-02,facebook,Dois,None,1,0,0,0,1,0
            """;
        var control = """
            Install Time,Impressions,Clicks,Installs,Cost,Activity Sessions,Activity Revenue
            2026-01-02,2,0,0,0,2,0
            """;
        var pull = AppsFlyerRules.ReadMaster("app", detail, control, [Day], "af_purchase");
        Assert.True(AppsFlyerRules.TryCloseDay(pull, Day, "BRL", out var metrics, out _));
        Assert.Equal(["Dois", "Um"], metrics.Select(row => row.CampaignId).OrderBy(id => id).ToArray());
    }

    [Fact]
    public void A_row_without_a_date_blocks_a_range_and_joins_a_single_day()
    {
        var detail = """
            Media Source,Campaign,Campaign ID,Impressions,Clicks,Installs,Cost,Activity Sessions,Activity Revenue
            facebook,Camp,9,1,0,0,0,1,0
            """;
        var control = """
            Impressions,Clicks,Installs,Cost,Activity Sessions,Activity Revenue
            1,0,0,0,1,0
            """;
        var range = AppsFlyerRules.ReadMaster("app", detail, control, [Day, "2026-01-03"], "af_purchase");
        Assert.Equal("Linha sem data no bloco.", range.BlockReason);

        var one = AppsFlyerRules.ReadMaster("app", detail, control, [Day], "af_purchase");
        Assert.True(AppsFlyerRules.TryCloseDay(one, Day, "BRL", out var metrics, out _));
        Assert.Equal(Day, Assert.Single(metrics).Date);
    }

    [Fact]
    public void An_open_quote_is_not_a_report_and_a_million_rows_is_the_cap()
    {
        var broken = AppsFlyerRules.ParseCsv("Event Time,Media Source\n\"sem fechar");
        Assert.False(broken.Closed);
        Assert.Empty(broken.Rows);
        Assert.True(AppsFlyerRules.RawHitsCap(1_000_000));
        Assert.False(AppsFlyerRules.RawHitsCap(999_999));
        Assert.True(AppsFlyerRules.ReadRaw(RawHeader + "\n" + RawLine("facebook", "click", "2026-01-10 10:00:00", "2026-01-10 11:00:00")).Closed);
    }

    [Fact]
    public void Apple_window_keeps_other_media_and_drops_a_late_click()
    {
        var install = new DateTime(2026, 1, 10, 12, 0, 0, DateTimeKind.Utc);
        Assert.True(AppsFlyerRules.InAppleWindow("facebook", "click", install.AddDays(-30), install, false, ""));
        Assert.True(AppsFlyerRules.InAppleWindow("Apple Search Ads", "click", install.AddDays(-7), install, false, ""));
        Assert.False(AppsFlyerRules.InAppleWindow("Apple Search Ads", "click", install.AddDays(-7).AddMilliseconds(-1), install, false, ""));
        Assert.False(AppsFlyerRules.InAppleWindow("ASA", "view", install.AddDays(-2), install, false, ""));
        Assert.True(AppsFlyerRules.InAppleWindow("ASA", "impression", install.AddDays(-1), install, false, ""));
        Assert.True(AppsFlyerRules.InAppleWindow("Apple Search Ads", "click", install.AddHours(2), install, true, "re-engagement"));
        Assert.False(AppsFlyerRules.InAppleWindow("Apple Search Ads", "click", install.AddHours(1), install, false, ""));
        Assert.True(AppsFlyerRules.InAppleWindow("Apple Search Ads", "", null, null, false, ""));
    }

    [Fact]
    public void Raw_ttl_requires_the_three_reports_and_the_event_key_uses_utc()
    {
        var now = new DateTime(2026, 1, 10, 15, 0, 0, DateTimeKind.Utc);
        var fresh = AppsFlyerRules.RawReports.ToDictionary(report => report, _ => now.AddHours(-19), StringComparer.Ordinal);
        Assert.True(AppsFlyerRules.RawSetFresh(fresh, now));
        fresh.Remove("organic_in_app_events_report");
        Assert.False(AppsFlyerRules.RawSetFresh(fresh, now));

        var when = new DateTime(2026, 1, 10, 12, 0, 0, DateTimeKind.Utc);
        var key = AppsFlyerRules.EventKey("app", "af-1", when, "af_purchase", "PED-1", 10.50m);
        Assert.Equal(64, key.Length);
        Assert.Equal(key, AppsFlyerRules.EventKey("app", "af-1", when, "af_purchase", "PED-1", 10.5m));
        Assert.NotEqual(key, AppsFlyerRules.EventKey("app", "af-1", when, "af_purchase", "PED-2", 10.5m));
        Assert.Equal("PED-1", AppsFlyerRules.OrderIdFromEventValue("""{"af_order_id":"PED-1"}"""));
        Assert.Null(AppsFlyerRules.ParseEventTime("nao-e-hora"));
        Assert.Equal(new DateTime(2026, 1, 10, 0, 0, 0, DateTimeKind.Utc), AppsFlyerRules.DayStartUtc("2026-01-10"));
        Assert.False(AppsFlyerRules.IsRecentDay("2026-01-08", now, "America/Sao_Paulo"));
        Assert.True(AppsFlyerRules.IsRecentDay("2026-01-09", now, "America/Sao_Paulo"));
        Assert.Equal("complete", AppsFlyerRules.CompletionStatus("2026-01-08", now, "America/Sao_Paulo"));
        Assert.Equal("partial", AppsFlyerRules.CompletionStatus("2026-01-09", now, "America/Sao_Paulo"));
    }

    private static IReadOnlyDictionary<string, string> Row(params (string Key, string Value)[] cells)
        => cells.ToDictionary(cell => cell.Key, cell => cell.Value, StringComparer.OrdinalIgnoreCase);

    private static string Detail(string impressions, string cost)
        => "Install Time,Media Source,Campaign,Campaign ID,Impressions,Clicks,Installs,Cost,Activity Sessions,Activity Revenue\n"
           + Day + ",facebook,Camp,9," + impressions + ",2,1," + cost + ",4,9.5\n";

    private static string Control(string impressions, string cost)
        => "Install Time,Impressions,Clicks,Installs,Cost,Activity Sessions,Activity Revenue\n"
           + Day + "," + impressions + ",2,1," + cost + ",4,9.5\n";

    private const string RawHeader = "Event Time,Event Value,Event Revenue,Media Source,AppsFlyer ID,Attributed Touch Type,Attributed Touch Time,Install Time";

    private static string RawLine(string media, string touch, string touchTime, string install)
        => install + ",\"{\"\"af_order_id\"\":\"\"PED-1\"\"}\",10.5," + media + ",af-1," + touch + "," + touchTime + "," + install;

    [Fact]
    public void Listed_apps_come_from_the_array_or_the_data_envelope()
    {
        Assert.Equal(["id.one", "id.two"], AppsFlyerRules.ListedAppIds("""[{"id":"id.one"},{"app_id":"id.two"}]"""));
        Assert.Equal(
            ["id.attr"],
            AppsFlyerRules.ListedAppIds("""{"data":[{"attributes":{"app_id":" id.attr "}}]}"""));
        Assert.Empty(AppsFlyerRules.ListedAppIds("""{"data":[]}"""));
        Assert.Empty(AppsFlyerRules.ListedAppIds("não é json"));
    }
}
