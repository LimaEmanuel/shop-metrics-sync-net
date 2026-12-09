using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Mkt.Sync.Core.Ecommerce;

namespace Mkt.Sync.Core.AppsFlyer;

/// <summary>
/// Master API v4 e raw data v5. O dia só fecha quando o detalhe por campanha
/// soma o controle de <c>install_time</c>. Activity ganha do LTV quando o
/// cabeçalho veio, inclusive zerado. Compra bruta só entra em hoje e ontem.
/// </summary>
public static partial class AppsFlyerRules
{
    public const string Platform = "appsflyer";
    public const string ApiHost = "https://hq1.appsflyer.com";
    public const string AppsUrl = ApiHost + "/api/mng/apps";
    public const string DefaultPurchaseEvent = "af_purchase";
    public const string DefaultCurrency = "BRL";
    public const string Organic = "organic";
    public const string MissingCampaign = "(sem campanha)";

    public const int BlockDays = 7;
    public const int BlockConcurrency = 2;
    public const int AppConcurrency = 4;
    public const int InsertChunk = 100;
    public const int MaxRawRows = 1_000_000;
    public const int RateStrikes = 3;
    public const int TransientAttempts = 4;
    public const int ClickDays = 7;
    public const int ViewDays = 1;
    public const int ReattributionDays = 90;
    public const double Burst = 2;
    public const int MaxPerMinute = 10;

    public static readonly TimeSpan RawTtl = TimeSpan.FromHours(20);
    public static readonly TimeSpan Safety = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan MasterTimeout = TimeSpan.FromSeconds(90);
    public static readonly TimeSpan RawTimeout = TimeSpan.FromSeconds(120);
    public static readonly string[] RawReports =
    [
        "in_app_events_report",
        "organic_in_app_events_report",
        "in-app-events-retarget",
    ];

    private const decimal CountTolerance = 0.001m;
    private static readonly long DayMs = 24L * 60 * 60 * 1000;
    private static readonly Regex MissingCampaignId = new(@"^(none|null|n/a|undefined|unknown|-|--)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex Truthy = new(@"^(true|1|yes)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex DatePrefix = new(@"^(\d{4}-\d{2}-\d{2})", RegexOptions.CultureInvariant);
    private static readonly string[] OrderIdKeys = ["af_order_id", "order_id", "orderId", "transaction_id", "af_receipt_id"];

    public static string PurchaseEventOrDefault(string? value)
    {
        var trimmed = value?.Trim();
        return string.IsNullOrEmpty(trimmed) ? DefaultPurchaseEvent : trimmed;
    }

    public static IReadOnlyList<string> ListedAppIds(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
            return [];
        try
        {
            using var json = JsonDocument.Parse(body);
            var root = json.RootElement;
            if (root.ValueKind == JsonValueKind.Array)
                return IdsFrom(root);
            if (root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("data", out var data)
                && data.ValueKind == JsonValueKind.Array)
                return IdsFrom(data);
            return [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static IReadOnlyList<string> IdsFrom(JsonElement rows)
    {
        var ids = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in rows.EnumerateArray())
        {
            var id = AppIdOf(row);
            if (id is null || !seen.Add(id))
                continue;
            ids.Add(id);
        }

        return ids;
    }

    private static string? AppIdOf(JsonElement row)
    {
        if (row.ValueKind != JsonValueKind.Object)
            return null;

        var direct = Text(row, "id") ?? Text(row, "app_id");
        if (direct is not null)
            return direct;
        if (!row.TryGetProperty("attributes", out var attributes) || attributes.ValueKind != JsonValueKind.Object)
            return null;
        return Text(attributes, "app_id") ?? Text(attributes, "id");
    }

    private static string? Text(JsonElement row, string name)
    {
        if (!row.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String)
            return null;
        var text = value.GetString()?.Trim();
        return string.IsNullOrEmpty(text) ? null : text;
    }

    public static string CurrencyOrDefault(string? value)
    {
        var trimmed = value?.Trim();
        if (string.IsNullOrEmpty(trimmed))
            return DefaultCurrency;
        return trimmed.Length <= 3 ? trimmed : trimmed[..3];
    }

    public static IReadOnlyList<IReadOnlyList<string>> Blocks(IReadOnlyList<string> days)
    {
        var chunks = new List<IReadOnlyList<string>>();
        var current = new List<string>();
        DateOnly? previous = null;
        foreach (var day in days)
        {
            var date = DateOnly.ParseExact(RequireYmd(day), "yyyy-MM-dd", CultureInfo.InvariantCulture);
            var contiguous = previous is not null && date.DayNumber - previous.Value.DayNumber == 1;
            if (current.Count > 0 && (!contiguous || current.Count >= BlockDays))
            {
                chunks.Add(current);
                current = [];
            }

            current.Add(date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            previous = date;
        }

        if (current.Count > 0)
            chunks.Add(current);
        return chunks;
    }

    /// <summary>Hoje e ontem, no fuso da conta, ficam partial. Dois dias atrás fica complete.</summary>
    public static string CompletionStatus(string ymd, DateTime nowUtc, string? iana)
    {
        var today = LocalToday(nowUtc, iana);
        var day = DateOnly.ParseExact(RequireYmd(ymd), "yyyy-MM-dd", CultureInfo.InvariantCulture);
        return today.DayNumber - day.DayNumber >= 2 ? "complete" : "partial";
    }

    public static bool IsRecentDay(string ymd, DateTime nowUtc, string? iana)
    {
        var today = LocalToday(nowUtc, iana);
        var day = DateOnly.ParseExact(RequireYmd(ymd), "yyyy-MM-dd", CultureInfo.InvariantCulture);
        var ago = today.DayNumber - day.DayNumber;
        return ago is 0 or 1;
    }

    public static bool RawSetFresh(IReadOnlyDictionary<string, DateTime> pulledAtUtc, DateTime nowUtc)
    {
        var now = nowUtc.Kind == DateTimeKind.Utc ? nowUtc : nowUtc.ToUniversalTime();
        foreach (var report in RawReports)
        {
            if (!pulledAtUtc.TryGetValue(report, out var at))
                return false;
            var stamp = at.Kind == DateTimeKind.Utc ? at : DateTime.SpecifyKind(at, DateTimeKind.Utc);
            if (now - stamp >= RawTtl)
                return false;
        }

        return true;
    }

    public static bool RawHitsCap(int dataRows)
        => dataRows >= MaxRawRows;

    public static string MasterUrl(AppsFlyerMasterRequest request)
    {
        var query = Query(
            ("from", request.From),
            ("to", request.To),
            ("groupings", request.Control ? "install_time" : "install_time,pid,c,af_c_id"),
            ("kpis", Kpis(request.Mode, request.PurchaseEvent)),
            ("timezone", request.TimeZone),
            ("currency", request.Currency));
        return ApiHost + "/api/master-agg-data/v4/app/" + Uri.EscapeDataString(request.AppId) + "?" + query;
    }

    public static string RawUrl(AppsFlyerRawRequest request)
    {
        var pairs = new List<(string Key, string Value)>
        {
            ("from", request.Day + " 00:00:00"),
            ("to", request.Day + " 23:59:59"),
            ("event_name", request.PurchaseEvent),
            ("timezone", request.TimeZone),
            ("maximum_rows", MaxRawRows.ToString(CultureInfo.InvariantCulture)),
        };
        if (request.Report == "in-app-events-retarget")
            pairs.Add(("reattr", "true"));
        return ApiHost + "/api/raw-data/export/app/" + Uri.EscapeDataString(request.AppId) + "/" + request.Report + "/v5?" + Query(pairs);
    }

    public static string Kpis(AppsFlyerKpiMode mode, string purchaseEvent)
    {
        var kpis = new List<string> { "impressions", "clicks", "installs", "sessions", "cost", "revenue" };
        var activity = mode == AppsFlyerKpiMode.Activity;
        if (activity)
            kpis.Add("activity_sessions");
        if (activity)
            kpis.Add("activity_revenue");
        if (mode != AppsFlyerKpiMode.Delivery)
        {
            kpis.Add("event_counter_" + purchaseEvent);
            if (activity)
                kpis.Add("activity_event_counter_" + purchaseEvent);
        }

        return string.Join(",", kpis);
    }

    public static AppsFlyerKpiMode? NextMode(AppsFlyerKpiMode mode, string body, string purchaseEvent)
    {
        if (mode == AppsFlyerKpiMode.Activity && CitesActivity(body))
            return AppsFlyerKpiMode.Lifetime;
        if (mode != AppsFlyerKpiMode.Delivery && CitesPurchase(body, purchaseEvent))
            return AppsFlyerKpiMode.Delivery;
        return null;
    }

    public static bool CitesActivity(string body)
    {
        var text = body.ToLowerInvariant();
        return text.Contains("activity_sessions", StringComparison.Ordinal)
            || text.Contains("activity_revenue", StringComparison.Ordinal)
            || text.Contains("activity_event_counter", StringComparison.Ordinal)
            || text.Contains("activity sessions", StringComparison.Ordinal)
            || text.Contains("activity revenue", StringComparison.Ordinal)
            || text.Contains("activity - event", StringComparison.Ordinal);
    }

    public static bool CitesPurchase(string body, string purchaseEvent)
    {
        var text = body.ToLowerInvariant();
        var name = purchaseEvent.Trim().ToLowerInvariant();
        if (name.Length == 0)
            return false;
        return text.Contains("event_counter_" + name, StringComparison.Ordinal)
            || text.Contains("event counter - " + name, StringComparison.Ordinal)
            || text.Contains(name, StringComparison.Ordinal);
    }

    public static bool IsDailyQuota(string body)
    {
        var text = body.ToLowerInvariant();
        return text.Contains("call limit", StringComparison.Ordinal)
            || text.Contains("quota", StringComparison.Ordinal)
            || text.Contains("rate limit", StringComparison.Ordinal);
    }

    public static AppsFlyerFailure Classify(int status, string body, AppsFlyerKpiMode? mode, string purchaseEvent)
    {
        if (status is >= 200 and < 300)
        {
            var trimmed = body.TrimStart();
            if (trimmed.StartsWith('{') || trimmed.StartsWith('['))
                return new AppsFlyerFailure(AppsFlyerFailureKind.Permanent, "A AppsFlyer devolveu JSON em vez do relatório.");
            return default;
        }

        if (status == 401)
            return new AppsFlyerFailure(AppsFlyerFailureKind.Auth, "A AppsFlyer recusou o token.");
        if (status == 403)
            return new AppsFlyerFailure(AppsFlyerFailureKind.Permission, "A AppsFlyer recusou o acesso.");
        if (status == 429)
            return new AppsFlyerFailure(AppsFlyerFailureKind.RateLimit, "Limite de ritmo da AppsFlyer.");
        if (status == 400 && mode is AppsFlyerKpiMode kpi && NextMode(kpi, body, purchaseEvent) is not null)
            return new AppsFlyerFailure(AppsFlyerFailureKind.KpiRejected, body);
        if (status == 400 && IsDailyQuota(body))
            return new AppsFlyerFailure(AppsFlyerFailureKind.Quota, "Cota diária da AppsFlyer esgotada.");
        if (status == 400)
            return new AppsFlyerFailure(AppsFlyerFailureKind.Parameter, body);
        if (status >= 500)
            return new AppsFlyerFailure(AppsFlyerFailureKind.Transient, "A AppsFlyer respondeu " + status.ToString(CultureInfo.InvariantCulture) + ".");
        return new AppsFlyerFailure(AppsFlyerFailureKind.Permanent, "A AppsFlyer respondeu " + status.ToString(CultureInfo.InvariantCulture) + ".");
    }

    /// <summary>Sem Retry-After, a espera é 60 segundos mais a folga. Não dobra.</summary>
    public static TimeSpan RateWait(int? retryAfterSeconds)
    {
        var seconds = retryAfterSeconds ?? 60;
        return TimeSpan.FromSeconds(Math.Max(0, seconds)) + Safety;
    }

    public static TimeSpan TransientWait(int attempt)
    {
        var shift = Math.Min(4, Math.Max(0, attempt - 1));
        return TimeSpan.FromSeconds(Math.Min(30d, 2d * Math.Pow(2, shift)));
    }

    public static AppsFlyerTable ParseCsv(string text)
    {
        var rows = new List<string[]>();
        var row = new List<string>();
        var cell = new StringBuilder();
        var quoted = false;
        var src = text.Length > 0 && text[0] == '\uFEFF' ? text[1..] : text;
        for (var i = 0; i < src.Length; i++)
        {
            var ch = src[i];
            if (quoted)
            {
                if (ch == '"')
                {
                    if (i + 1 < src.Length && src[i + 1] == '"')
                    {
                        cell.Append('"');
                        i += 1;
                    }
                    else
                    {
                        quoted = false;
                    }
                }
                else
                {
                    cell.Append(ch);
                }

                continue;
            }

            if (ch == '"')
            {
                quoted = true;
            }
            else if (ch == ',')
            {
                row.Add(cell.ToString());
                cell.Clear();
            }
            else if (ch is '\n' or '\r')
            {
                if (ch == '\r' && i + 1 < src.Length && src[i + 1] == '\n')
                    i += 1;
                row.Add(cell.ToString());
                cell.Clear();
                if (row.Any(value => value.Trim().Length > 0))
                    rows.Add(row.ToArray());
                row = [];
            }
            else
            {
                cell.Append(ch);
            }
        }

        if (quoted)
            return new AppsFlyerTable([], false);

        if (cell.Length > 0 || row.Count > 0)
        {
            row.Add(cell.ToString());
            if (row.Any(value => value.Trim().Length > 0))
                rows.Add(row.ToArray());
        }

        if (rows.Count == 0)
            return new AppsFlyerTable([], true);

        var headers = rows[0].Select(header => header.Trim()).ToArray();
        var records = new List<IReadOnlyDictionary<string, string>>(Math.Max(0, rows.Count - 1));
        for (var index = 1; index < rows.Count; index++)
        {
            var values = rows[index];
            var record = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (var column = 0; column < headers.Length; column++)
            {
                var header = headers[column];
                if (header.Length == 0)
                    continue;
                record[header] = column < values.Length ? values[column] : "";
            }

            records.Add(record);
        }

        return new AppsFlyerTable(records, true);
    }

    public static string Cell(IReadOnlyDictionary<string, string> row, params string[] names)
    {
        foreach (var name in names)
        {
            if (row.TryGetValue(name, out var value))
                return value.Trim();
        }

        foreach (var pair in row)
        {
            foreach (var name in names)
            {
                if (pair.Key.Trim().Equals(name, StringComparison.OrdinalIgnoreCase))
                    return pair.Value.Trim();
            }
        }

        return "";
    }

    public static decimal NumericCell(IReadOnlyDictionary<string, string> row, params string[] names)
    {
        var raw = Cell(row, names).Replace(",", "", StringComparison.Ordinal);
        if (raw.Length == 0)
            return 0m;
        return decimal.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? value : 0m;
    }

    public static bool HeaderPresent(IReadOnlyDictionary<string, string> row, params string[] names)
    {
        var wanted = new HashSet<string>(names.Select(name => name.Trim().ToLowerInvariant()), StringComparer.Ordinal);
        foreach (var key in row.Keys)
        {
            if (wanted.Contains(key.Trim().ToLowerInvariant()))
                return true;
        }

        return false;
    }

    /// <summary>Zero de activity vale. O LTV só entra quando o cabeçalho de activity não veio.</summary>
    public static decimal Prefer(IReadOnlyDictionary<string, string> row, string[] preferred, string[] fallback)
    {
        if (HeaderPresent(row, preferred))
            return NumericCell(row, preferred);
        return NumericCell(row, fallback);
    }

    public static string CampaignKey(string rawId, string campaignName)
    {
        var id = rawId.Trim();
        if (id.Length > 0 && !MissingCampaignId.IsMatch(id))
            return id;
        var name = campaignName.Trim();
        return name.Length == 0 ? MissingCampaign : name;
    }

    public static string Clip(string value, int max, string fallback)
    {
        var trimmed = value.Trim();
        var chosen = trimmed.Length == 0 ? fallback : trimmed;
        return chosen.Length <= max ? chosen : chosen[..max];
    }

    public static string? ClipOrNull(string value, int max)
    {
        var trimmed = value.Trim();
        if (trimmed.Length == 0)
            return null;
        return trimmed.Length <= max ? trimmed : trimmed[..max];
    }

    public static int RoundCount(decimal value)
        => (int)decimal.Round(value, 0, MidpointRounding.AwayFromZero);

    public static AppsFlyerAppPull ReadMaster(
        string appId,
        string detailCsv,
        string controlCsv,
        IReadOnlyList<string> days,
        string purchaseEvent)
    {
        var detailTable = ParseCsv(detailCsv);
        var controlTable = ParseCsv(controlCsv);
        if (!detailTable.Closed || !controlTable.Closed)
            return new AppsFlyerAppPull(appId, [], [], "CSV da Master API incompleto.");

        var detail = BindDates(ReadLines(detailTable, purchaseEvent), days, out var detailReason);
        if (detailReason is not null)
            return new AppsFlyerAppPull(appId, [], [], detailReason);
        var control = BindDates(ReadLines(controlTable, purchaseEvent), days, out var controlReason);
        if (controlReason is not null)
            return new AppsFlyerAppPull(appId, [], [], controlReason);
        return new AppsFlyerAppPull(appId, detail, control, null);
    }

    public static bool TryCloseDay(
        AppsFlyerAppPull pull,
        string day,
        string currency,
        out IReadOnlyList<AppsFlyerDailyMetric> metrics,
        out string? reason)
    {
        metrics = [];
        if (pull.BlockReason is not null)
        {
            reason = pull.BlockReason;
            return false;
        }

        var detail = Sum(pull.Detail, day);
        var control = Sum(pull.Control, day);
        if (!SumsClose(detail, control, out reason))
            return false;

        metrics = Group(pull.Detail, pull.AppId, day, currency);
        reason = null;
        return true;
    }

    public static bool SumsClose(AppsFlyerSum detail, AppsFlyerSum control, out string? reason)
    {
        if (!CountClose(detail.Impressions, control.Impressions))
        {
            reason = "impressões não fecham";
            return false;
        }

        if (!CountClose(detail.Clicks, control.Clicks))
        {
            reason = "cliques não fecham";
            return false;
        }

        if (!CountClose(detail.Installs, control.Installs))
        {
            reason = "instalações não fecham";
            return false;
        }

        if (!CountClose(detail.Sessions, control.Sessions))
        {
            reason = "sessões não fecham";
            return false;
        }

        if (!CountClose(detail.Purchases, control.Purchases))
        {
            reason = "compras não fecham";
            return false;
        }

        if (!MoneyClose(detail.Cost, control.Cost))
        {
            reason = "custo não fecha";
            return false;
        }

        if (!MoneyClose(detail.Revenue, control.Revenue))
        {
            reason = "receita não fecha";
            return false;
        }

        reason = null;
        return true;
    }

    public static bool InAppleWindow(
        string mediaSource,
        string attributedTouchType,
        DateTime? attributedTouchTime,
        DateTime? installTime,
        bool isRetargeting,
        string retargetingConversionType)
    {
        if (!IsAppleAds(mediaSource))
            return true;

        var kind = ConversionKind(attributedTouchType, attributedTouchTime, installTime, isRetargeting, retargetingConversionType);
        if (kind == "reengagement")
            return true;

        var lag = LagMs(attributedTouchTime, installTime);
        if (lag is < 0)
            return false;
        if (kind == "reattribution" && lag is > 0 && lag > ReattributionDays * DayMs)
            return false;

        var touch = TouchKind(attributedTouchType);
        if (lag is null || touch is null)
            return true;
        var limit = touch == "click" ? ClickDays : ViewDays;
        return lag <= limit * DayMs;
    }

    public static bool IsAppleAds(string mediaSource)
    {
        var source = Norm(mediaSource);
        if (source.Length == 0 || source is "organic" or "none" or "(none)")
            return false;
        return source.Contains("apple search", StringComparison.Ordinal)
            || source.Contains("applesearchads", StringComparison.Ordinal)
            || source == "asa";
    }

    public static DateTime? ParseEventTime(string raw)
    {
        var trimmed = raw.Trim();
        if (trimmed.Length == 0)
            return null;
        string[] formats =
        [
            "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'",
            "yyyy-MM-dd'T'HH:mm:ss'Z'",
            "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF",
            "yyyy-MM-dd'T'HH:mm:ss",
            "yyyy-MM-dd HH:mm:ss.FFFFFFF",
            "yyyy-MM-dd HH:mm:ss",
        ];
        if (DateTime.TryParseExact(trimmed, formats, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed))
            return DateTime.SpecifyKind(parsed, DateTimeKind.Utc);
        if (DateTimeOffset.TryParse(trimmed, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var offset))
            return offset.UtcDateTime;
        return null;
    }

    public static string? OrderIdFromEventValue(string raw)
    {
        var trimmed = raw.Trim();
        if (trimmed.Length == 0)
            return null;
        try
        {
            using var document = JsonDocument.Parse(trimmed);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return null;
            foreach (var key in OrderIdKeys)
            {
                if (!document.RootElement.TryGetProperty(key, out var value))
                    continue;
                if (value.ValueKind == JsonValueKind.String)
                {
                    var text = value.GetString()?.Trim();
                    if (string.IsNullOrEmpty(text))
                        continue;
                    return text.Length <= 191 ? text : text[..191];
                }

                if (value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var number))
                {
                    var text = JsNumber(number);
                    return text.Length <= 191 ? text : text[..191];
                }
            }
        }
        catch (JsonException)
        {
            return null;
        }

        return null;
    }

    public static string EventKey(string appId, string appsflyerId, DateTime eventTimeUtc, string purchaseEvent, string? orderId, decimal revenue)
    {
        var payload = string.Join(
            "|",
            appId,
            appsflyerId,
            AccountTime.ToJsIso(eventTimeUtc),
            purchaseEvent,
            orderId ?? "",
            JsNumber(revenue));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload))).ToLowerInvariant();
    }

    public static string JsNumber(decimal value)
    {
        var text = value.ToString(CultureInfo.InvariantCulture);
        if (!text.Contains('.', StringComparison.Ordinal))
            return text;
        text = text.TrimEnd('0').TrimEnd('.');
        return text.Length == 0 || text == "-" ? "0" : text;
    }

    public static DateTime DayStartUtc(string ymd)
    {
        var day = DateOnly.ParseExact(RequireYmd(ymd), "yyyy-MM-dd", CultureInfo.InvariantCulture);
        return new DateTime(day.Year, day.Month, day.Day, 0, 0, 0, DateTimeKind.Utc);
    }

    public static bool Truth(string value)
        => Truthy.IsMatch(value.Trim());

    public static AppsFlyerRawFile ReadRaw(string csv)
    {
        var table = ParseCsv(csv);
        if (!table.Closed)
            return new AppsFlyerRawFile([], false, false);
        return new AppsFlyerRawFile(table.Rows, true, RawHitsCap(table.Rows.Count));
    }

    private static IReadOnlyList<AppsFlyerLine> ReadLines(AppsFlyerTable table, string purchaseEvent)
    {
        var lines = new List<AppsFlyerLine>(table.Rows.Count);
        foreach (var row in table.Rows)
        {
            var rawDate = Cell(row, "Install Time", "Date", "install_time");
            var match = DatePrefix.Match(rawDate);
            var date = match.Success ? match.Groups[1].Value : null;
            var campaignName = Clip(Cell(row, "Campaign", "c", "campaign"), 512, MissingCampaign);
            var campaignId = Clip(CampaignKey(Cell(row, "Campaign ID", "af_c_id", "campaign_id"), campaignName), 128, MissingCampaign);
            lines.Add(new AppsFlyerLine(
                date,
                Clip(Cell(row, "Media Source", "pid", "media_source"), 128, Organic),
                campaignId,
                campaignName,
                NumericCell(row, "Impressions", "impressions"),
                NumericCell(row, "Clicks", "clicks"),
                NumericCell(row, "Installs", "installs"),
                Prefer(row, ["Activity Sessions", "activity_sessions"], ["Sessions", "sessions"]),
                PurchaseCount(row, purchaseEvent),
                NumericCell(row, "Cost", "cost"),
                Prefer(row, ["Activity Revenue", "activity_revenue"], ["Revenue", "revenue"])));
        }

        return lines;
    }

    private static decimal PurchaseCount(IReadOnlyDictionary<string, string> row, string purchaseEvent)
    {
        var activity = new[]
        {
            "Activity - Event Counter - " + purchaseEvent,
            "activity_event_counter_" + purchaseEvent,
        };
        var ltv = new[] { "Event Counter - " + purchaseEvent, purchaseEvent };
        if (HeaderPresent(row, activity) || HeaderPresent(row, ltv))
            return Prefer(row, activity, ltv);

        var needle = purchaseEvent.ToLowerInvariant();
        foreach (var pair in row)
        {
            var header = pair.Key.ToLowerInvariant();
            if (header.Contains("activity", StringComparison.Ordinal))
                continue;
            if (header.Contains(needle, StringComparison.Ordinal) && (header.Contains("counter", StringComparison.Ordinal) || header.Contains("event", StringComparison.Ordinal)))
            {
                var raw = pair.Value.Replace(",", "", StringComparison.Ordinal);
                if (decimal.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
                    return parsed;
            }
        }

        return 0m;
    }

    private static IReadOnlyList<AppsFlyerLine> BindDates(IReadOnlyList<AppsFlyerLine> lines, IReadOnlyList<string> days, out string? reason)
    {
        if (lines.Any(line => line.Date is null) && days.Count != 1)
        {
            reason = "Linha sem data no bloco.";
            return lines;
        }

        reason = null;
        if (days.Count != 1)
            return lines;
        var day = days[0];
        var bound = new AppsFlyerLine[lines.Count];
        for (var index = 0; index < lines.Count; index++)
        {
            var line = lines[index];
            bound[index] = line.Date is null ? line with { Date = day } : line;
        }

        return bound;
    }

    private static AppsFlyerSum Sum(IReadOnlyList<AppsFlyerLine> lines, string day)
    {
        var total = default(AppsFlyerSum);
        foreach (var line in lines)
        {
            if (line.Date == day)
                total += line;
        }

        return total;
    }

    private static IReadOnlyList<AppsFlyerDailyMetric> Group(IReadOnlyList<AppsFlyerLine> lines, string appId, string day, string currency)
    {
        var grouped = new Dictionary<string, MutableLine>(StringComparer.Ordinal);
        foreach (var line in lines)
        {
            if (line.Date != day)
                continue;
            var key = day + "|" + line.MediaSource + "|" + line.CampaignId;
            if (!grouped.TryGetValue(key, out var current))
            {
                current = new MutableLine(line);
                grouped[key] = current;
            }
            else
            {
                current.Add(line);
            }

            if (line.CampaignName != MissingCampaign)
                current.CampaignName = line.CampaignName;
        }

        return grouped.Values.Select(row => row.ToMetric(appId, currency)).ToArray();
    }

    private static bool CountClose(decimal detail, decimal control)
        => Math.Abs(detail - control) <= CountTolerance;

    private static bool MoneyClose(decimal detail, decimal control)
    {
        var limit = Math.Max(Math.Abs(control) * 0.01m, 0.05m);
        return Math.Abs(detail - control) <= limit;
    }

    private static string ConversionKind(
        string attributedTouchType,
        DateTime? attributedTouchTime,
        DateTime? installTime,
        bool isRetargeting,
        string retargetingConversionType)
    {
        if (!isRetargeting)
            return "install";
        var type = Fold(retargetingConversionType);
        if (type.Contains("reengagement", StringComparison.Ordinal))
            return "reengagement";
        if (type.Contains("reattribution", StringComparison.Ordinal) || type.Contains("reinstall", StringComparison.Ordinal))
            return "reattribution";
        var lag = LagMs(attributedTouchTime, installTime);
        if (lag is < 0)
            return "reengagement";
        return "reattribution";
    }

    private static string? TouchKind(string value)
    {
        var touch = value.Trim().ToLowerInvariant();
        if (touch.Length == 0)
            return null;
        if (touch.Contains("impression", StringComparison.Ordinal) || touch.Contains("view", StringComparison.Ordinal))
            return "view";
        if (touch.Contains("click", StringComparison.Ordinal))
            return "click";
        return null;
    }

    private static long? LagMs(DateTime? touchTime, DateTime? installTime)
    {
        if (touchTime is null || installTime is null)
            return null;
        var lag = (installTime.Value - touchTime.Value).Ticks / TimeSpan.TicksPerMillisecond;
        return lag;
    }

    private static string Fold(string value)
        => Regex.Replace(value.Trim().ToLowerInvariant(), @"[\s_-]+", "");

    public static string Norm(string value)
    {
        var decomposed = value.Normalize(NormalizationForm.FormD);
        var chars = new StringBuilder(decomposed.Length);
        foreach (var ch in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark)
                chars.Append(ch);
        }

        var text = chars.ToString().ToLowerInvariant();
        text = Whitespace().Replace(Punctuation().Replace(text, " "), " ").Trim();
        return text;
    }

    private static DateOnly LocalToday(DateTime nowUtc, string? iana)
    {
        var now = nowUtc.Kind == DateTimeKind.Utc ? nowUtc : nowUtc.ToUniversalTime();
        var local = TimeZoneInfo.ConvertTimeFromUtc(now, AccountTime.Zone(iana));
        return DateOnly.FromDateTime(local);
    }

    private static string RequireYmd(string ymd)
    {
        if (ymd is null || !DatePrefix.IsMatch(ymd.Trim()))
            throw new ArgumentException("Data inválida: " + ymd);
        return ymd.Trim()[..10];
    }

    private static string Query(params (string Key, string Value)[] pairs)
        => Query((IReadOnlyList<(string Key, string Value)>)pairs);

    private static string Query(IReadOnlyList<(string Key, string Value)> pairs)
        => string.Join("&", pairs.Select(pair => Uri.EscapeDataString(pair.Key) + "=" + Uri.EscapeDataString(pair.Value)));

    [GeneratedRegex("[_|+]+", RegexOptions.CultureInvariant)]
    private static partial Regex Punctuation();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex Whitespace();

    private sealed class MutableLine
    {
        public MutableLine(AppsFlyerLine line)
        {
            MediaSource = line.MediaSource;
            CampaignId = line.CampaignId;
            CampaignName = line.CampaignName;
            Date = line.Date ?? "";
            Impressions = line.Impressions;
            Clicks = line.Clicks;
            Installs = line.Installs;
            Sessions = line.Sessions;
            Purchases = line.Purchases;
            Cost = line.Cost;
            Revenue = line.Revenue;
        }

        public string MediaSource { get; }

        public string CampaignId { get; }

        public string CampaignName { get; set; }

        public string Date { get; }

        public decimal Impressions { get; private set; }

        public decimal Clicks { get; private set; }

        public decimal Installs { get; private set; }

        public decimal Sessions { get; private set; }

        public decimal Purchases { get; private set; }

        public decimal Cost { get; private set; }

        public decimal Revenue { get; private set; }

        public void Add(AppsFlyerLine line)
        {
            Impressions += line.Impressions;
            Clicks += line.Clicks;
            Installs += line.Installs;
            Sessions += line.Sessions;
            Purchases += line.Purchases;
            Cost += line.Cost;
            Revenue += line.Revenue;
        }

        public AppsFlyerDailyMetric ToMetric(string appId, string currency)
            => new(
                appId,
                Date,
                MediaSource,
                CampaignId,
                CampaignName,
                RoundCount(Impressions),
                RoundCount(Clicks),
                RoundCount(Installs),
                RoundCount(Sessions),
                RoundCount(Purchases),
                Cost,
                Revenue,
                currency);
    }
}

public sealed record AppsFlyerRawFile(
    IReadOnlyList<IReadOnlyDictionary<string, string>> Rows,
    bool Closed,
    bool Capped);
