using System.Globalization;
using Mkt.Sync.Core.Threading;
using Mkt.Sync.Core.TikTok;

namespace Mkt.Sync.Adapters.TikTok;

/// <summary>
/// Uma fatia só sai daqui quando a paginação, o corte de 20 mil e o gasto
/// fecharam. Dois blocos podem estar em busca; a escrita fica com quem chama.
/// </summary>
public sealed class TikTokCollector
{
    private readonly TikTokClient _client;
    private readonly string _advertiserId;

    public TikTokCollector(TikTokClient client, string advertiserId)
    {
        _client = client;
        _advertiserId = advertiserId.Trim();
    }

    public async Task<TikTokRunResult> RunAsync(
        TikTokGranularity granularity,
        IReadOnlyList<string> days,
        Func<TikTokSlice, IReadOnlyList<string>, CancellationToken, Task> persist,
        Func<IReadOnlyList<string>, string, CancellationToken, Task> fail,
        CancellationToken cancellationToken)
    {
        if (_advertiserId.Length == 0)
            throw new TikTokIncompleteException("Conta sem anunciante TikTok.");

        string currency;
        try
        {
            currency = await _client.CurrencyAsync(_advertiserId, cancellationToken);
        }
        catch (Exception ex) when (ex is TikTokAuthException or TikTokPermissionException or TikTokQuotaException)
        {
            await SafeFail(fail, days, ex.Message, CancellationToken.None);
            return new TikTokRunResult(days.Count, true);
        }
        catch (Exception ex) when (ex is TikTokParameterException or TikTokIncompleteException or TikTokPermanentException)
        {
            Console.Error.WriteLine("[TikTok] Moeda indisponível; gravando BRL. " + ex.Message);
            currency = TikTokRules.DefaultCurrency;
        }

        var blocks = TikTokRules.Blocks(days, granularity);
        using var run = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var window = new SemaphoreSlim(TikTokRules.BlockConcurrency, TikTokRules.BlockConcurrency);
        var running = new List<Task>();
        var failed = 0;
        var stopped = 0;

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

            if (run.Token.IsCancellationRequested || Volatile.Read(ref stopped) == 1)
            {
                window.Release();
                break;
            }

            var captured = block;
            running.Add(ProcessAsync(
                granularity,
                captured,
                currency,
                persist,
                fail,
                window,
                run,
                () => Interlocked.Add(ref failed, 1),
                () => Interlocked.Exchange(ref stopped, 1),
                cancellationToken));
        }

        try
        {
            await Task.WhenAll(running);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }

        return new TikTokRunResult(failed, stopped == 1);
    }

    private async Task ProcessAsync(
        TikTokGranularity granularity,
        IReadOnlyList<string> days,
        string currency,
        Func<TikTokSlice, IReadOnlyList<string>, CancellationToken, Task> persist,
        Func<IReadOnlyList<string>, string, CancellationToken, Task> fail,
        SemaphoreSlim window,
        CancellationTokenSource run,
        Action countFailure,
        Action stop,
        CancellationToken userCancellation)
    {
        try
        {
            TikTokSlice slice;
            try
            {
                slice = await CollectRangeAsync(granularity, days, currency, run.Token);
            }
            catch (Exception ex) when ((ex is TikTokIncompleteException or TikTokVolumeException) && days.Count > 1)
            {
                foreach (var day in days)
                {
                    if (run.Token.IsCancellationRequested && !userCancellation.IsCancellationRequested)
                        break;
                    try
                    {
                        var one = await CollectRangeAsync(granularity, [day], currency, run.Token);
                        await persist(one, [day], CancellationToken.None);
                    }
                    catch (OperationCanceledException) when (userCancellation.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (Exception inner) when (inner is TikTokAuthException or TikTokPermissionException or TikTokQuotaException)
                    {
                        stop();
                        run.Cancel();
                        countFailure();
                        await SafeFail(fail, [day], inner.Message, CancellationToken.None);
                        return;
                    }
                    catch (Exception inner) when (inner is not OperationCanceledException)
                    {
                        countFailure();
                        await SafeFail(fail, [day], inner.Message, CancellationToken.None);
                    }
                }

                return;
            }

            await persist(slice, days, CancellationToken.None);
        }
        catch (OperationCanceledException) when (userCancellation.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (ex is TikTokAuthException or TikTokPermissionException or TikTokQuotaException)
        {
            stop();
            run.Cancel();
            countFailure();
            await SafeFail(fail, days, ex.Message, CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            foreach (var _ in days)
                countFailure();
            await SafeFail(fail, days, ex.Message, CancellationToken.None);
        }
        finally
        {
            window.Release();
        }
    }

    private async Task<TikTokSlice> CollectRangeAsync(
        TikTokGranularity granularity,
        IReadOnlyList<string> days,
        string currency,
        CancellationToken cancellationToken)
    {
        try
        {
            return await CollectQueryAsync(granularity, days, currency, null, cancellationToken);
        }
        catch (TikTokVolumeException) when (days.Count == 1)
        {
            return await CollectByCampaignsAsync(granularity, days[0], currency, cancellationToken);
        }
    }

    private async Task<TikTokSlice> CollectQueryAsync(
        TikTokGranularity granularity,
        IReadOnlyList<string> days,
        string currency,
        IReadOnlyList<string>? campaignIds,
        CancellationToken cancellationToken)
    {
        var since = days[0];
        var until = days[^1];
        var advertiser = _client.GetReportAsync(TikTokRules.AdvertiserSpendQuery(_advertiserId, since, until), cancellationToken);
        var metrics = _client.GetReportAsync(
            TikTokRules.CampaignMetricsQuery(_advertiserId, granularity, since, until, campaignIds),
            cancellationToken);
        var conversions = granularity == TikTokGranularity.Daily
            ? _client.GetReportAsync(TikTokRules.ConversionQuery(_advertiserId, since, until, campaignIds), cancellationToken)
            : Task.FromResult(TikTokReport.Empty);

        try
        {
            await Task.WhenAll(advertiser, metrics, conversions);
        }
        catch (Exception)
        {
            throw Prefer(advertiser.Exception, metrics.Exception, conversions.Exception);
        }

        var spend = TikTokRules.ReadAdvertiserSpend(advertiser.Result, days);
        var ids = CampaignIds(metrics.Result, conversions.Result);
        var campaigns = await CampaignsOrEmptyAsync(ids, cancellationToken);
        return TikTokRules.Assemble(
            granularity,
            days,
            currency,
            _advertiserId,
            metrics.Result,
            granularity == TikTokGranularity.Daily ? conversions.Result : null,
            spend,
            campaigns);
    }

    private async Task<TikTokSlice> CollectByCampaignsAsync(
        TikTokGranularity granularity,
        string day,
        string currency,
        CancellationToken cancellationToken)
    {
        var listed = await _client.ListCampaignsAsync(_advertiserId, null, cancellationToken);
        var ids = listed.Select(campaign => campaign.Id).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        if (ids.Length == 0)
            throw new TikTokIncompleteException("O relatório veio cortado e não há campanha para repartir.");

        var advertiser = await _client.GetReportAsync(TikTokRules.AdvertiserSpendQuery(_advertiserId, day, day), cancellationToken);
        var batches = TikTokRules.Batches(ids, TikTokRules.CampaignBatch);
        var parts = await TaskMap.All(batches, 2, async (batch, _) =>
        {
            var metrics = await FetchSplittingAsync(
                chunk => TikTokRules.CampaignMetricsQuery(_advertiserId, granularity, day, day, chunk),
                batch,
                cancellationToken);
            var conversions = granularity == TikTokGranularity.Daily
                ? await FetchSplittingAsync(
                    chunk => TikTokRules.ConversionQuery(_advertiserId, day, day, chunk),
                    batch,
                    cancellationToken)
                : TikTokReport.Empty;
            return (metrics, conversions);
        }, cancellationToken);

        var metricsReport = parts.Select(part => part.metrics).Aggregate(TikTokReport.Merge);
        var conversionReport = granularity == TikTokGranularity.Daily
            ? parts.Select(part => part.conversions).Aggregate(TikTokReport.Merge)
            : TikTokReport.Empty;
        var spend = TikTokRules.ReadAdvertiserSpend(advertiser, [day]);
        var used = CampaignIds(metricsReport, conversionReport);
        var known = listed.Where(campaign => used.Contains(campaign.Id)).ToArray();
        return TikTokRules.Assemble(
            granularity,
            [day],
            currency,
            _advertiserId,
            metricsReport,
            granularity == TikTokGranularity.Daily ? conversionReport : null,
            spend,
            known);
    }

    private async Task<TikTokReport> FetchSplittingAsync(
        Func<IReadOnlyList<string>, TikTokQuery> query,
        IReadOnlyList<string> campaignIds,
        CancellationToken cancellationToken)
    {
        try
        {
            return await _client.GetReportAsync(query(campaignIds), cancellationToken);
        }
        catch (TikTokVolumeException) when (campaignIds.Count > 1)
        {
            var mid = campaignIds.Count / 2;
            var left = await FetchSplittingAsync(query, campaignIds.Take(mid).ToArray(), cancellationToken);
            var right = await FetchSplittingAsync(query, campaignIds.Skip(mid).ToArray(), cancellationToken);
            return TikTokReport.Merge(left, right);
        }
        catch (TikTokVolumeException)
        {
            throw new TikTokIncompleteException("A campanha " + campaignIds[0] + " ainda veio cortada em 20 mil anúncios.");
        }
    }

    private async Task<IReadOnlyList<TikTokCampaign>> CampaignsOrEmptyAsync(
        IReadOnlyCollection<string> ids,
        CancellationToken cancellationToken)
    {
        if (ids.Count == 0)
            return [];

        try
        {
            var batches = TikTokRules.Batches(ids.Order(StringComparer.Ordinal).ToArray(), TikTokRules.CampaignBatch);
            var parts = await TaskMap.All(
                batches,
                TikTokRules.PageConcurrency,
                (batch, _) => _client.ListCampaignsAsync(_advertiserId, batch, cancellationToken),
                cancellationToken);
            return parts.SelectMany(part => part).ToArray();
        }
        catch (Exception ex) when (ex is TikTokParameterException or TikTokIncompleteException or TikTokVolumeException or TikTokPermanentException)
        {
            Console.Error.WriteLine("[TikTok] Entidades não fechadas: " + ex.Message);
            return [];
        }
    }

    private static HashSet<string> CampaignIds(TikTokReport metrics, TikTokReport conversions)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in metrics.Rows)
        {
            if (!string.IsNullOrWhiteSpace(row.CampaignId))
                ids.Add(row.CampaignId);
        }

        foreach (var row in conversions.Rows)
        {
            if (!string.IsNullOrWhiteSpace(row.CampaignId))
                ids.Add(row.CampaignId);
        }

        return ids;
    }

    private static Exception Prefer(params AggregateException?[] errors)
    {
        var inner = errors
            .Where(error => error is not null)
            .SelectMany(error => error!.Flatten().InnerExceptions)
            .ToArray();
        return inner.FirstOrDefault(error => error is TikTokAuthException or TikTokPermissionException or TikTokQuotaException)
            ?? inner.FirstOrDefault(error => error is TikTokVolumeException)
            ?? inner.FirstOrDefault()
            ?? new TikTokIncompleteException("Falha na coleta do TikTok.");
    }

    private static async Task SafeFail(
        Func<IReadOnlyList<string>, string, CancellationToken, Task> fail,
        IReadOnlyList<string> days,
        string message,
        CancellationToken cancellationToken)
    {
        try
        {
            await fail(days, message, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Console.Error.WriteLine("[TikTok] Falha não registrada: " + ex.Message);
        }
    }
}
