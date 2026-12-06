using System.Collections.Concurrent;

namespace Mkt.Sync.Core.Ecommerce;

/// <summary>
/// Fuso da conta e limites do dia civil. Espelha account-timezone.ts e zoned-date-range.ts.
/// </summary>
public static class AccountTime
{
    public const string DefaultTimeZone = "America/Sao_Paulo";

    private static readonly HashSet<string> Allowed = new(StringComparer.Ordinal)
    {
        "America/Sao_Paulo",
        "America/Fortaleza",
        "America/Manaus",
        "America/Recife",
        "America/Rio_Branco",
        "America/Noronha",
        "America/New_York",
        "America/Los_Angeles",
        "America/Mexico_City",
        "America/Argentina/Buenos_Aires",
        "Europe/Lisbon",
        "Europe/London",
        "Europe/Madrid",
        "Etc/UTC",
    };

    /// <summary>
    /// <c>FindSystemTimeZoneById</c> relê a base de fusos a cada chamada. Um dia de
    /// 1.300 pedidos pedia o mesmo fuso milhares de vezes. Como
    /// <see cref="NormalizeTimeZone"/> só devolve ids da lista branca, o dicionário
    /// é limitado e nunca cresce com entrada do usuário.
    /// </summary>
    public static TimeZoneInfo Zone(string? iana)
        => Zones.GetOrAdd(NormalizeTimeZone(iana), static id => TimeZoneInfo.FindSystemTimeZoneById(id));

    private static readonly ConcurrentDictionary<string, TimeZoneInfo> Zones = new(StringComparer.Ordinal);

    public static string NormalizeTimeZone(string? raw)
    {
        var trimmed = raw?.Trim();
        if (string.IsNullOrEmpty(trimmed) || !Allowed.Contains(trimmed))
            return DefaultTimeZone;
        return trimmed;
    }

    public static (DateTime From, DateTime To) DayBounds(string iana, string ymd)
    {
        var zone = Zone(iana);
        if (!TryParseYmd(ymd, out var year, out var month, out var day))
            throw new ArgumentException("Data inválida: " + ymd);

        var localStart = new DateTime(year, month, day, 0, 0, 0, DateTimeKind.Unspecified);
        var localEnd = localStart.AddDays(1).AddMilliseconds(-1);
        var from = DateTime.SpecifyKind(TimeZoneInfo.ConvertTimeToUtc(localStart, zone), DateTimeKind.Utc);
        var to = DateTime.SpecifyKind(TimeZoneInfo.ConvertTimeToUtc(localEnd, zone), DateTimeKind.Utc);
        return (from, to);
    }

    public static string ToJsIso(DateTime utc)
    {
        var value = utc.Kind == DateTimeKind.Utc ? utc : DateTime.SpecifyKind(utc, DateTimeKind.Utc);
        return value.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture);
    }

    public static int? LocalHour(DateTime? utc, string iana)
    {
        var local = ToLocal(utc, iana);
        return local?.Hour;
    }

    public static DateTime? LocalDate(DateTime? utc, string iana)
    {
        var local = ToLocal(utc, iana);
        if (local is null)
            return null;
        return new DateTime(local.Value.Year, local.Value.Month, local.Value.Day, 0, 0, 0, DateTimeKind.Utc);
    }

    public static IReadOnlyList<string> CalendarYmds(string from, string to)
    {
        if (!TryParseYmd(from, out var fy, out var fm, out var fd) || !TryParseYmd(to, out var ty, out var tm, out var td))
            throw new ArgumentException("Período inválido. Use YYYY-MM-DD.");

        var start = new DateTime(fy, fm, fd, 0, 0, 0, DateTimeKind.Utc);
        var end = new DateTime(ty, tm, td, 0, 0, 0, DateTimeKind.Utc);
        if (end < start)
            (start, end) = (end, start);

        var days = new List<string>();
        for (var cursor = start; cursor <= end; cursor = cursor.AddDays(1))
            days.Add(cursor.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture));
        return days;
    }

    /// <summary>
    /// complete ou partial depois de um dia gravado sem falha. Espelha resolveCompletionStatus para vtex.
    /// </summary>
    public static string VtexCompletionStatus(string ymd, DateTime nowUtc)
    {
        var now = nowUtc.Kind == DateTimeKind.Utc ? nowUtc : nowUtc.ToUniversalTime();
        var today = new DateTime(now.Year, now.Month, now.Day, 0, 0, 0, DateTimeKind.Utc);
        if (!TryParseYmd(ymd, out var year, out var month, out var day))
            throw new ArgumentException("Data inválida: " + ymd);
        var syncDate = new DateTime(year, month, day, 0, 0, 0, DateTimeKind.Utc);
        if (syncDate >= today)
            return "partial";

        var diffDays = (int)((today - syncDate).TotalDays);
        if (diffDays >= 2)
            return "complete";

        var minutes = now.Hour * 60 + now.Minute;
        return minutes >= 10 ? "complete" : "partial";
    }

    public static bool TryParseYmd(string? ymd, out int year, out int month, out int day)
    {
        year = month = day = 0;
        if (string.IsNullOrWhiteSpace(ymd) || ymd.Length != 10 || ymd[4] != '-' || ymd[7] != '-')
            return false;
        return int.TryParse(ymd.AsSpan(0, 4), out year)
            && int.TryParse(ymd.AsSpan(5, 2), out month)
            && int.TryParse(ymd.AsSpan(8, 2), out day)
            && month is >= 1 and <= 12
            && day is >= 1 and <= 31;
    }

    private static DateTime? ToLocal(DateTime? utc, string iana)
    {
        if (utc is null)
            return null;
        var zone = Zone(iana);
        var value = utc.Value.Kind switch
        {
            DateTimeKind.Utc => utc.Value,
            DateTimeKind.Local => utc.Value.ToUniversalTime(),
            _ => DateTime.SpecifyKind(utc.Value, DateTimeKind.Utc),
        };
        var local = TimeZoneInfo.ConvertTimeFromUtc(value, zone);
        return local;
    }
}
