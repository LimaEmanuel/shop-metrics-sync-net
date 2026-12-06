using Mkt.Sync.Core.Ga4;
using Mkt.Sync.Core.Threading;

namespace Mkt.Sync.Adapters.Ga4;

/// <summary>
/// Busca os quatro relatórios de um bloco. Origem e eventos tentam o bloco de
/// 7 dias; se a Data API agrupar em (other), o bloco é descartado e cada dia é
/// repartido. Transações e itens já nascem por dia e, quando há mais de um
/// stream, por stream. Nada com (other) volta daqui.
/// </summary>
public sealed class Ga4Collector
{
    private readonly Ga4DataClient _client;

    public Ga4Collector(Ga4DataClient client)
    {
        _client = client;
    }

    public async Task<Ga4ChunkResult> CollectAsync(
        Ga4AccountScope scope,
        IReadOnlyList<string> days,
        CancellationToken cancellationToken)
    {
        if (days.Count == 0)
            return new Ga4ChunkResult([], []);

        var allowed = days.ToHashSet(StringComparer.Ordinal);
        var sourceTask = FetchAsync(scope, Ga4ReportKind.Source, days, cancellationToken);
        var eventTask = FetchAsync(scope, Ga4ReportKind.Events, days, cancellationToken);
        var transactionTask = scope.Ecommerce
            ? FetchAsync(scope, Ga4ReportKind.Transactions, days, cancellationToken)
            : Task.FromResult(RawFetch.Empty);
        var itemTask = scope.Ecommerce
            ? FetchAsync(scope, Ga4ReportKind.Items, days, cancellationToken)
            : Task.FromResult(RawFetch.Empty);
        var sourceControlTask = ControlAsync(scope, Ga4Control.Source, days, cancellationToken);
        var eventControlTask = scope.SelectedEvents.Count == 0
            ? Task.FromResult(new Dictionary<string, Dictionary<string, long>>(StringComparer.Ordinal))
            : EventControlAsync(scope, days, cancellationToken);
        var revenueTask = scope.Ecommerce
            ? RevenueControlAsync(scope, days, notSet: false, cancellationToken)
            : Task.FromResult(new Dictionary<string, decimal>(StringComparer.Ordinal));
        var notSetTask = scope.Ecommerce
            ? RevenueControlAsync(scope, days, notSet: true, cancellationToken)
            : Task.FromResult(new Dictionary<string, decimal>(StringComparer.Ordinal));

        var tasks = new Task[] { sourceTask, eventTask, transactionTask, itemTask, sourceControlTask, eventControlTask, revenueTask, notSetTask };
        try
        {
            await Task.WhenAll(tasks);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            foreach (var task in tasks)
                _ = task.Exception;
            throw;
        }

        var failures = new Dictionary<string, string>(StringComparer.Ordinal);
        void Fail(string day, string message)
        {
            failures.TryAdd(day, message);
        }

        foreach (var fetch in new[] { sourceTask.Result, eventTask.Result, transactionTask.Result, itemTask.Result })
        {
            foreach (var (day, message) in fetch.Errors)
                Fail(day, message);
        }

        var sources = Map(sourceTask.Result.Rows, allowed, row => Ga4Rules.ParseSource(row.Dimensions, row.Metrics), row => row.Date, Ga4Rules.DedupeSources);
        var events = Map(eventTask.Result.Rows, allowed, row => Ga4Rules.ParseEvent(row.Dimensions, row.Metrics), row => row.Date, Ga4Rules.DedupeEvents);
        var transactions = Map(transactionTask.Result.Rows, allowed, row => Ga4Rules.ParseTransaction(row.Dimensions, row.Metrics), row => row.Date, Ga4Rules.DedupeTransactions);
        var items = Map(itemTask.Result.Rows, allowed, row => Ga4Rules.ParseItem(row.Dimensions), row => row.Date, Ga4Rules.DedupeItems);

        var ready = new List<Ga4DayData>();
        foreach (var day in days)
        {
            if (failures.ContainsKey(day))
                continue;

            try
            {
                var daySources = sources.GetValueOrDefault(day) ?? [];
                var dayEvents = events.GetValueOrDefault(day) ?? [];
                var dayTransactions = transactions.GetValueOrDefault(day) ?? [];
                var dayItems = items.GetValueOrDefault(day) ?? [];
                Reconcile(day, scope, daySources, dayEvents, dayTransactions, sourceControlTask.Result, eventControlTask.Result, revenueTask.Result, notSetTask.Result);
                ready.Add(new Ga4DayData(day, daySources, dayEvents, dayTransactions, dayItems));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Fail(day, ex.Message);
            }
        }

        return new Ga4ChunkResult(
            ready,
            failures.Select(failure => new Ga4DayFailure(failure.Key, failure.Value)).ToArray());
    }

    private async Task<RawFetch> FetchAsync(
        Ga4AccountScope scope,
        Ga4ReportKind kind,
        IReadOnlyList<string> days,
        CancellationToken cancellationToken)
    {
        if (kind == Ga4ReportKind.Events && scope.SelectedEvents.Count == 0)
            return RawFetch.Empty;
        if (kind is Ga4ReportKind.Transactions or Ga4ReportKind.Items || days.Count == 1)
            return await FetchDaysAsync(scope, kind, days, cancellationToken);

        try
        {
            var body = Ga4Rules.ReportBody(kind, days[0], days[^1], scope, [])
                ?? throw new InvalidOperationException("Relatório GA4 sem corpo.");
            var report = await _client.RunAsync(body, cancellationToken);
            if (!report.Incomplete)
                return new RawFetch(report.Rows, new Dictionary<string, string>());
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (days.Count > 1)
        {
            Console.Error.WriteLine($"[GA4] Bloco {days[0]}..{days[^1]} de {kind} falhou ({ex.Message}); repetindo dia a dia.");
        }

        return await FetchDaysAsync(scope, kind, days, cancellationToken);
    }

    private async Task<RawFetch> FetchDaysAsync(
        Ga4AccountScope scope,
        Ga4ReportKind kind,
        IReadOnlyList<string> days,
        CancellationToken cancellationToken)
    {
        var slices = Ga4Rules.OpeningSlices(kind, scope.StreamIds);
        var parts = await TaskMap.All(days, Ga4Rules.RequestConcurrency, async (day, _) =>
        {
            try
            {
                var sliceRows = await TaskMap.All(slices, Ga4Rules.RequestConcurrency, async (slice, _) =>
                    await CollectDayAsync(scope, kind, day, slice, depth: 0, cancellationToken), cancellationToken);
                IReadOnlyList<Ga4RawRow> rows = sliceRows.SelectMany(slice => slice).ToArray();
                return (day, rows, error: (string?)null);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                return (day, rows: (IReadOnlyList<Ga4RawRow>)[], error: ex.Message);
            }
        }, cancellationToken);

        var all = new List<Ga4RawRow>();
        var errors = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var part in parts)
        {
            if (part.error is not null)
                errors[part.day] = part.error;
            else
                all.AddRange(part.rows);
        }

        return new RawFetch(all, errors);
    }

    private async Task<IReadOnlyList<Ga4RawRow>> CollectDayAsync(
        Ga4AccountScope scope,
        Ga4ReportKind kind,
        string day,
        IReadOnlyList<Ga4Extra> extras,
        int depth,
        CancellationToken cancellationToken)
    {
        var body = Ga4Rules.ReportBody(kind, day, day, scope, extras)
            ?? throw new InvalidOperationException("Relatório GA4 sem corpo.");
        var report = await _client.RunAsync(body, cancellationToken);
        if (!report.Incomplete)
            return report.Rows;

        Console.Error.WriteLine($"[GA4] {day} agrupou em (other); repartindo.");
        return await SplitAsync(scope, kind, day, extras, depth, Ga4SplitContext.Empty, cancellationToken);
    }

    private async Task<IReadOnlyList<Ga4RawRow>> SplitAsync(
        Ga4AccountScope scope,
        Ga4ReportKind kind,
        string day,
        IReadOnlyList<Ga4Extra> extras,
        int depth,
        Ga4SplitContext context,
        CancellationToken cancellationToken)
    {
        var decision = Ga4Rules.Next(kind, extras, depth, scope.StreamIds, context);
        switch (decision)
        {
            case Ga4Partition.GiveUp giveUp:
                throw new InvalidOperationException($"O GA4 ainda agrupou {day} em (other) ({giveUp.Reason}).");
            case Ga4Partition.NeedList need:
                var listed = await ListAsync(scope, kind, need.Dimension, day, extras, cancellationToken);
                var next = need.Dimension switch
                {
                    "streamId" => context.WithStreams(listed.Values, listed.Loss),
                    "sessionDefaultChannelGroup" => context.WithChannels(listed.Values, listed.Loss),
                    _ => context.WithIds(Ga4Rules.ScanIds(listed.Values, CurrentPrefix(extras), listed.Loss, listed.Truncated)),
                };
                return await SplitAsync(scope, kind, day, extras, depth, next, cancellationToken);
            case Ga4Partition.Split split:
                var parts = await TaskMap.All(split.Branches, Ga4Rules.RequestConcurrency, async (branch, _) =>
                    await CollectDayAsync(scope, kind, day, branch, depth + 1, cancellationToken), cancellationToken);
                return parts.SelectMany(part => part).ToArray();
            default:
                throw new InvalidOperationException("Repartição GA4 desconhecida.");
        }
    }

    private async Task<Listed> ListAsync(
        Ga4AccountScope scope,
        Ga4ReportKind kind,
        string dimension,
        string day,
        IReadOnlyList<Ga4Extra> extras,
        CancellationToken cancellationToken)
    {
        var body = Ga4Rules.ListBody(kind, dimension, day, day, scope, extras);
        var report = await _client.RunAsync(body, cancellationToken);
        var values = report.Rows
            .Select(row => row.Dimensions.Count == 0 ? "" : row.Dimensions[0].Trim())
            .Where(value => value.Length > 0 && !Ga4Rules.IsOther(value))
            .ToArray();
        return new Listed(values, report.Incomplete, report.Truncated || report.Incomplete);
    }

    private async Task<Dictionary<string, (long Sessions, long Engaged)>> ControlAsync(
        Ga4AccountScope scope,
        Ga4Control control,
        IReadOnlyList<string> days,
        CancellationToken cancellationToken)
    {
        var report = await _client.RunAsync(Ga4Rules.ControlBody(control, days[0], days[^1], scope), cancellationToken);
        if (report.Incomplete)
            throw new InvalidOperationException("O total diário de sessões do GA4 veio agrupado em (other).");

        var totals = new Dictionary<string, (long Sessions, long Engaged)>(StringComparer.Ordinal);
        foreach (var row in report.Rows)
        {
            var date = row.Dimensions.Count == 0 ? null : Ga4Rules.ParseGa4Date(row.Dimensions[0]);
            if (date is null || !days.Contains(date))
                continue;
            totals[date] = (Ga4Rules.Count(Metric(row, 0)), Ga4Rules.Count(Metric(row, 1)));
        }

        return totals;
    }

    private async Task<Dictionary<string, Dictionary<string, long>>> EventControlAsync(
        Ga4AccountScope scope,
        IReadOnlyList<string> days,
        CancellationToken cancellationToken)
    {
        var report = await _client.RunAsync(Ga4Rules.ControlBody(Ga4Control.Events, days[0], days[^1], scope), cancellationToken);
        if (report.Incomplete)
            throw new InvalidOperationException("O total diário de eventos do GA4 veio agrupado em (other).");

        var totals = new Dictionary<string, Dictionary<string, long>>(StringComparer.Ordinal);
        foreach (var row in report.Rows)
        {
            var date = row.Dimensions.Count == 0 ? null : Ga4Rules.ParseGa4Date(row.Dimensions[0]);
            var eventName = row.Dimensions.Count > 1 ? row.Dimensions[1].Trim() : "";
            if (date is null || eventName.Length == 0 || !days.Contains(date))
                continue;
            if (!totals.TryGetValue(date, out var byEvent))
            {
                byEvent = new Dictionary<string, long>(StringComparer.Ordinal);
                totals[date] = byEvent;
            }

            byEvent[eventName] = Ga4Rules.Count(Metric(row, 0));
        }

        return totals;
    }

    private async Task<Dictionary<string, decimal>> RevenueControlAsync(
        Ga4AccountScope scope,
        IReadOnlyList<string> days,
        bool notSet,
        CancellationToken cancellationToken)
    {
        var control = notSet ? Ga4Control.NotSetTransactions : Ga4Control.Transactions;
        var report = await _client.RunAsync(Ga4Rules.ControlBody(control, days[0], days[^1], scope), cancellationToken);
        if (report.Incomplete)
            throw new InvalidOperationException("O total diário de receita do GA4 veio agrupado em (other).");

        var totals = new Dictionary<string, decimal>(StringComparer.Ordinal);
        foreach (var row in report.Rows)
        {
            var date = row.Dimensions.Count == 0 ? null : Ga4Rules.ParseGa4Date(row.Dimensions[0]);
            if (date is null || !days.Contains(date))
                continue;
            totals[date] = Ga4Rules.Revenue(Metric(row, 0));
        }

        return totals;
    }

    private static void Reconcile(
        string day,
        Ga4AccountScope scope,
        IReadOnlyList<Ga4SourceRow> sources,
        IReadOnlyList<Ga4EventRow> events,
        IReadOnlyList<Ga4TransactionRow> transactions,
        IReadOnlyDictionary<string, (long Sessions, long Engaged)> sourceControl,
        IReadOnlyDictionary<string, Dictionary<string, long>> eventControl,
        IReadOnlyDictionary<string, decimal> revenue,
        IReadOnlyDictionary<string, decimal> notSetRevenue)
    {
        var expectedSessions = sourceControl.GetValueOrDefault(day);
        if (!Ga4Rules.Closes(sources.Sum(row => row.Sessions), expectedSessions.Sessions))
            throw new InvalidOperationException($"{day}: sessões {sources.Sum(row => row.Sessions)} não fecham com o total do GA4 {expectedSessions.Sessions}.");
        if (!Ga4Rules.Closes(sources.Sum(row => row.EngagedSessions), expectedSessions.Engaged))
            throw new InvalidOperationException($"{day}: sessões engajadas {sources.Sum(row => row.EngagedSessions)} não fecham com o total do GA4 {expectedSessions.Engaged}.");

        var expectedEvents = eventControl.GetValueOrDefault(day) ?? new Dictionary<string, long>();
        var actualEvents = events
            .GroupBy(row => row.EventName, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Sum(row => row.EventCount), StringComparer.Ordinal);
        foreach (var name in expectedEvents.Keys.Concat(actualEvents.Keys).Distinct(StringComparer.Ordinal))
        {
            var actual = actualEvents.GetValueOrDefault(name);
            var expected = expectedEvents.GetValueOrDefault(name);
            if (!Ga4Rules.Closes(actual, expected))
                throw new InvalidOperationException($"{day}: {name} {actual} não fecha com o total do GA4 {expected}.");
        }

        if (!scope.Ecommerce)
            return;

        var actualRevenue = transactions.Sum(row => row.PurchaseRevenue);
        var expectedRevenue = revenue.GetValueOrDefault(day) - notSetRevenue.GetValueOrDefault(day);
        if (!Ga4Rules.Closes(actualRevenue, expectedRevenue))
            throw new InvalidOperationException($"{day}: receita {actualRevenue} não fecha com o total do GA4 {expectedRevenue}.");
    }

    private static Dictionary<string, IReadOnlyList<T>> Map<T>(
        IReadOnlyList<Ga4RawRow> rows,
        HashSet<string> allowed,
        Func<Ga4RawRow, T?> parse,
        Func<T, string> date,
        Func<IEnumerable<T>, IReadOnlyList<T>> dedupe)
    {
        var parsed = new List<T>();
        foreach (var row in rows)
        {
            var value = parse(row);
            if (value is null)
                continue;
            var day = date(value);
            if (!allowed.Contains(day))
                throw new InvalidOperationException($"GA4 devolveu linha fora do período ({day}).");
            parsed.Add(value);
        }

        return dedupe(parsed)
            .GroupBy(date, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => (IReadOnlyList<T>)group.ToArray(), StringComparer.Ordinal);
    }

    private static string CurrentPrefix(IReadOnlyList<Ga4Extra> extras)
        => extras.LastOrDefault(extra => extra.Op == Ga4ExtraOp.Prefix)?.Value ?? "";

    private static string? Metric(Ga4RawRow row, int index)
        => index < row.Metrics.Count ? row.Metrics[index] : null;

    private sealed record Listed(IReadOnlyList<string> Values, bool Loss, bool Truncated);

    private sealed record RawFetch(IReadOnlyList<Ga4RawRow> Rows, IReadOnlyDictionary<string, string> Errors)
    {
        public static RawFetch Empty { get; } = new([], new Dictionary<string, string>());
    }
}
