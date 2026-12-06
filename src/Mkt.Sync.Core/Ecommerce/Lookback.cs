namespace Mkt.Sync.Core.Ecommerce;

public static class Lookback
{
    public const int MinMonths = 1;
    public const int MaxMonths = 120;

    public static int? NormalizeMonths(int? value)
    {
        if (value is null || value < MinMonths || value > MaxMonths)
            return null;
        return value;
    }

    /// <summary>DATE_SUB de N meses, recuando para o último dia quando o dia não existe.</summary>
    public static DateTime SubtractMonths(DateTime date, int months)
    {
        var utc = date.Kind == DateTimeKind.Local ? date.ToUniversalTime() : date;
        var total = utc.Year * 12 + (utc.Month - 1) - months;
        var year = (int)Math.Floor(total / 12.0);
        var month = ((total % 12) + 12) % 12;
        var lastDay = DateTime.DaysInMonth(year, month + 1);
        var day = Math.Min(utc.Day, lastDay);
        return new DateTime(year, month + 1, day, utc.Hour, utc.Minute, utc.Second, utc.Millisecond, DateTimeKind.Utc);
    }

    public static bool IsNew(DateTime? previousOrderedAt, DateTime orderedAt, int? lookbackMonths)
    {
        if (previousOrderedAt is null)
            return true;
        if (lookbackMonths is null)
            return false;
        return previousOrderedAt.Value.Ticks < SubtractMonths(orderedAt, lookbackMonths.Value).Ticks;
    }

    public static DateTime? LatestPrior(IEnumerable<DateTime> dates, DateTime before)
    {
        DateTime? latest = null;
        var beforeTicks = before.Ticks;
        foreach (var date in dates)
        {
            if (date.Ticks < beforeTicks && (latest is null || date.Ticks > latest.Value.Ticks))
                latest = date;
        }
        return latest;
    }
}
