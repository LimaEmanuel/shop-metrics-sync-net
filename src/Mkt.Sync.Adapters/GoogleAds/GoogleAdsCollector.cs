using System.Text.Json;
using Mkt.Sync.Core.GoogleAds;
using Mkt.Sync.Core.Threading;

namespace Mkt.Sync.Adapters.GoogleAds;

/// <summary>
/// Um bloco dispara as quatro consultas juntas. A janela de dois blocos fica
/// no chamador: aqui cada bloco só começa se as quatro operações cabem.
/// </summary>
public sealed class GoogleAdsCollector
{
    private readonly GoogleAdsClient _client;

    public GoogleAdsCollector(GoogleAdsClient client)
    {
        _client = client;
    }

    public async Task<GoogleAdsSlice> CollectAsync(
        GoogleAdsGranularity granularity,
        IReadOnlyList<string> days,
        bool reserved,
        CancellationToken cancellationToken)
    {
        if (days.Count == 0)
            return GoogleAdsSlice.Empty;
        if (!reserved && !_client.TryReserve(GoogleAdsRules.QueriesPerBlock))
            throw new GoogleAdsBudgetException("Orçamento local de " + GoogleAdsRules.OpsBudget + " operações esgotado.");

        var queries = GoogleAdsRules.Queries(granularity, days[0], days[^1]);
        var tasks = queries
            .Select(query => _client.SearchAsync(query.Text, query.Label, reserved: true, cancellationToken))
            .ToArray();
        try
        {
            await Task.WhenAll(tasks);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var quotaHit = tasks.Select(task => task.Exception).OfType<AggregateException>()
                .SelectMany(aggregate => aggregate.Flatten().InnerExceptions)
                .OfType<GoogleAdsQuotaException>()
                .FirstOrDefault();
            if (quotaHit is not null)
                throw quotaHit;
            var budgetHit = tasks.Select(task => task.Exception).OfType<AggregateException>()
                .SelectMany(aggregate => aggregate.Flatten().InnerExceptions)
                .OfType<GoogleAdsBudgetException>()
                .FirstOrDefault();
            if (budgetHit is not null)
                throw budgetHit;
            throw;
        }

        var rows = tasks.Select(task => task.Result).ToArray();
        var slice = GoogleAdsRules.Assemble(granularity, days, rows[0], rows[1], rows[2], rows[3]);
        // O dia que não fecha contra o gasto da conta não é gravado — antes isto
        // era só um aviso no stderr e o dia ia para o banco assim mesmo.
        foreach (var day in days)
        {
            if (slice.ValidatedDays.Contains(day))
                continue;

            var control = slice.ControlFor(day);
            Console.Error.WriteLine(
                "[Google Ads] ⚠ Gasto "
                + day
                + ": conta="
                + (control?.ControlSpend ?? 0m).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)
                + " métricas="
                + (control?.StoredSpend ?? 0m).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture));
        }

        return slice;
    }

    public async Task<GoogleAdsRunResult> RunAsync(
        GoogleAdsGranularity granularity,
        IReadOnlyList<string> days,
        Func<GoogleAdsSlice, IReadOnlyList<string>, CancellationToken, Task> persist,
        Func<IReadOnlyList<string>, string, CancellationToken, Task> fail,
        CancellationToken cancellationToken)
    {
        var blocks = GoogleAdsRules.Blocks(days, granularity);
        using var run = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var window = new SemaphoreSlim(GoogleAdsRules.BlockConcurrency, GoogleAdsRules.BlockConcurrency);
        var running = new List<Task>();
        var failed = 0;
        var budget = 0;
        var quota = 0;

        foreach (var block in blocks)
        {
            try
            {
                await window.WaitAsync(run.Token);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            if (run.Token.IsCancellationRequested || Volatile.Read(ref budget) == 1)
            {
                window.Release();
                break;
            }

            if (!_client.TryReserve(GoogleAdsRules.QueriesPerBlock))
            {
                Interlocked.Exchange(ref budget, 1);
                window.Release();
                break;
            }

            var captured = block;
            running.Add(ProcessAsync(
                granularity,
                captured,
                persist,
                fail,
                window,
                run,
                () => Interlocked.Add(ref failed, captured.Count),
                () => Interlocked.Exchange(ref budget, 1),
                () => Interlocked.Exchange(ref quota, 1),
                cancellationToken));
        }

        try
        {
            await Task.WhenAll(running);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }

        return new GoogleAdsRunResult(failed, budget == 1, quota == 1);
    }

    public async Task<IReadOnlyList<GoogleAdsCreative>> CreativesAsync(
        IReadOnlyList<string> adIds,
        CancellationToken cancellationToken)
    {
        var chunks = GoogleAdsRules.CreativeChunks(adIds);
        if (chunks.Count == 0)
            return [];

        GoogleAdsQuotaException? quota = null;
        var parts = await TaskMap.All(chunks, GoogleAdsRules.InFlight, async (chunk, _) =>
        {
            if (!_client.TryReserve(1))
                return (IReadOnlyList<GoogleAdsCreative>)[];
            try
            {
                var rows = await _client.SearchAsync(GoogleAdsRules.CreativeQuery(chunk), "ad_group_ad_creative", reserved: true, cancellationToken);
                return GoogleAdsRules.ReadCreatives(rows);
            }
            catch (GoogleAdsQuotaException ex)
            {
                quota ??= ex;
                return [];
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("[Google Ads] creative-enrich: " + ex.Message);
                return [];
            }
        }, cancellationToken);

        var creatives = parts.SelectMany(part => part).ToArray();
        if (quota is not null)
            throw quota;
        return creatives;
    }

    private async Task ProcessAsync(
        GoogleAdsGranularity granularity,
        IReadOnlyList<string> days,
        Func<GoogleAdsSlice, IReadOnlyList<string>, CancellationToken, Task> persist,
        Func<IReadOnlyList<string>, string, CancellationToken, Task> fail,
        SemaphoreSlim window,
        CancellationTokenSource run,
        Action countFailure,
        Action stopBudget,
        Action stopQuota,
        CancellationToken userCancellation)
    {
        GoogleAdsSlice? slice = null;
        Exception? error = null;
        try
        {
            slice = await CollectAsync(granularity, days, reserved: true, run.Token);
        }
        catch (OperationCanceledException) when (userCancellation.IsCancellationRequested)
        {
        }
        catch (OperationCanceledException)
        {
            error = new GoogleAdsQuotaException("Coleta interrompida porque a cota do Google Ads esgotou.");
        }
        catch (GoogleAdsQuotaException ex)
        {
            stopQuota();
            run.Cancel();
            error = ex;
        }
        catch (GoogleAdsBudgetException ex)
        {
            stopBudget();
            error = ex;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            error = ex;
        }
        finally
        {
            window.Release();
        }

        if (slice is not null)
        {
            try
            {
                await persist(slice, days, CancellationToken.None);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                countFailure();
                await SafeFail(fail, days, ex.Message);
            }

            return;
        }

        if (error is null)
            return;

        countFailure();
        await SafeFail(fail, days, error.Message);
    }

    private static async Task SafeFail(
        Func<IReadOnlyList<string>, string, CancellationToken, Task> fail,
        IReadOnlyList<string> days,
        string message)
    {
        try
        {
            await fail(days, message, CancellationToken.None);
        }
        catch (Exception error)
        {
            Console.Error.WriteLine("[Google Ads] Ledger não atualizado: " + error.Message);
        }
    }
}
