using Mkt.Sync.Core.RtbHouse;

namespace Mkt.Sync.Adapters.RtbHouse;

/// <summary>
/// Um dia da loja só sai daqui quando todos os advertisers fecharam com o
/// summary. Advertisers e stats pesados vão um de cada vez. Dois blocos podem
/// estar em busca; a escrita fica com quem chama.
/// </summary>
public sealed class RtbHouseCollector
{
    private readonly RtbHouseClient _client;
    private readonly List<RtbHouseAdvertiserScope> _advertisers;
    private string _currency = "";
    private Dictionary<string, IReadOnlyList<RtbHouseCampaign>> _campaigns = new(StringComparer.Ordinal);
    private Dictionary<string, IReadOnlyList<RtbHouseCreative>> _creatives = new(StringComparer.Ordinal);
    private IReadOnlyList<RtbHouseEntity> _entities = [];

    public RtbHouseCollector(RtbHouseClient client, IReadOnlyList<RtbHouseAdvertiserScope> advertisers)
    {
        _client = client;
        _advertisers = [.. advertisers];
    }

    public async Task<RtbHouseRunResult> RunAsync(
        RtbHouseGranularity granularity,
        IReadOnlyList<string> days,
        Func<IReadOnlyList<RtbHouseEntity>, CancellationToken, Task> entitiesReady,
        Func<RtbHouseSlice, IReadOnlyList<string>, CancellationToken, Task> persist,
        Func<IReadOnlyList<string>, string, CancellationToken, Task> fail,
        CancellationToken cancellationToken)
    {
        if (_advertisers.Count == 0)
            throw new RtbHouseIncompleteException("Conta sem advertiser RTB House.");

        try
        {
            await PrepareAsync(entitiesReady, cancellationToken);
        }
        catch (Exception ex) when (ex is RtbHouseAuthException or RtbHouseQuotaException or RtbHousePermanentException)
        {
            await SafeFail(fail, days, ex.Message, CancellationToken.None);
            return new RtbHouseRunResult(days.Count, true);
        }
        catch (Exception ex) when (ex is RtbHouseIncompleteException or RtbHouseParameterException)
        {
            await SafeFail(fail, days, ex.Message, CancellationToken.None);
            return new RtbHouseRunResult(days.Count, false);
        }

        var blocks = RtbHouseRules.Blocks(days, granularity);
        using var run = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var window = new SemaphoreSlim(RtbHouseRules.BlockConcurrency, RtbHouseRules.BlockConcurrency);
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

        return new RtbHouseRunResult(failed, stopped == 1);
    }

    private async Task PrepareAsync(
        Func<IReadOnlyList<RtbHouseEntity>, CancellationToken, Task> entitiesReady,
        CancellationToken cancellationToken)
    {
        var infos = new List<RtbHouseAdvertiserInfo>(_advertisers.Count);
        for (var index = 0; index < _advertisers.Count; index++)
        {
            var info = await _client.GetAdvertiserAsync(_advertisers[index].Hash, cancellationToken);
            _advertisers[index] = _advertisers[index].WithName(info.Name);
            infos.Add(new RtbHouseAdvertiserInfo(_advertisers[index].Hash, _advertisers[index].Name, info.Currency));
        }

        _currency = RtbHouseRules.RequireCurrency(infos);
        var entities = new List<RtbHouseEntity>();
        var campaigns = new Dictionary<string, IReadOnlyList<RtbHouseCampaign>>(StringComparer.Ordinal);
        var creatives = new Dictionary<string, IReadOnlyList<RtbHouseCreative>>(StringComparer.Ordinal);
        foreach (var advertiser in _advertisers)
        {
            var listedCampaigns = await _client.ListCampaignsAsync(advertiser.Hash, cancellationToken);
            var listedCreatives = await _client.ListCreativesAsync(advertiser.Hash, cancellationToken);
            campaigns[advertiser.Hash] = listedCampaigns;
            creatives[advertiser.Hash] = listedCreatives;
            entities.AddRange(RtbHouseRules.BuildEntities(advertiser, listedCampaigns, listedCreatives));
        }

        _campaigns = campaigns;
        _creatives = creatives;
        _entities = entities;
        await entitiesReady(entities, CancellationToken.None);
    }

    private async Task ProcessAsync(
        RtbHouseGranularity granularity,
        IReadOnlyList<string> days,
        Func<RtbHouseSlice, IReadOnlyList<string>, CancellationToken, Task> persist,
        Func<IReadOnlyList<string>, string, CancellationToken, Task> fail,
        SemaphoreSlim window,
        CancellationTokenSource run,
        Action countFailure,
        Action stop,
        CancellationToken userCancellation)
    {
        try
        {
            RtbHouseSlice slice;
            try
            {
                slice = await CollectRangeAsync(granularity, days, run.Token);
            }
            catch (Exception ex) when (ex is RtbHouseIncompleteException && days.Count > 1)
            {
                foreach (var day in days)
                {
                    if (run.Token.IsCancellationRequested && !userCancellation.IsCancellationRequested)
                        break;
                    try
                    {
                        var one = await CollectRangeAsync(granularity, [day], run.Token);
                        await PublishAsync(one, [day], persist, fail, countFailure, CancellationToken.None);
                    }
                    catch (OperationCanceledException) when (userCancellation.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (Exception inner) when (inner is RtbHouseAuthException or RtbHouseQuotaException or RtbHousePermanentException)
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

            await PublishAsync(slice, days, persist, fail, countFailure, CancellationToken.None);
        }
        catch (OperationCanceledException) when (userCancellation.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (ex is RtbHouseAuthException or RtbHouseQuotaException or RtbHousePermanentException)
        {
            stop();
            run.Cancel();
            foreach (var _ in days)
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

    private async Task PublishAsync(
        RtbHouseSlice slice,
        IReadOnlyList<string> days,
        Func<RtbHouseSlice, IReadOnlyList<string>, CancellationToken, Task> persist,
        Func<IReadOnlyList<string>, string, CancellationToken, Task> fail,
        Action countFailure,
        CancellationToken cancellationToken)
    {
        var closed = days.Where(slice.ValidatedDays.Contains).ToArray();
        if (closed.Length > 0)
        {
            try
            {
                await persist(slice, closed, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                foreach (var _ in days)
                    countFailure();
                await SafeFail(fail, days, ex.Message, CancellationToken.None);
                return;
            }
        }

        foreach (var day in days)
        {
            if (slice.ValidatedDays.Contains(day))
                continue;
            countFailure();
            var why = slice.OpenDays.TryGetValue(day, out var message) ? message : "O dia não fechou.";
            await SafeFail(fail, [day], why, CancellationToken.None);
        }
    }

    private async Task<RtbHouseSlice> CollectRangeAsync(
        RtbHouseGranularity granularity,
        IReadOnlyList<string> days,
        CancellationToken cancellationToken)
    {
        var parts = new List<RtbHouseCloseResult>(_advertisers.Count);
        foreach (var advertiser in _advertisers)
        {
            var summary = await _client.SummaryAsync(advertiser.Hash, days[0], days[^1], cancellationToken);
            var detail = await DetailAsync(advertiser, granularity, days, cancellationToken);
            var campaigns = _campaigns.TryGetValue(advertiser.Hash, out var knownCampaigns) ? knownCampaigns : [];
            var creatives = _creatives.TryGetValue(advertiser.Hash, out var knownCreatives) ? knownCreatives : [];
            parts.Add(RtbHouseRules.Close(
                granularity,
                days,
                advertiser,
                _currency,
                summary,
                detail,
                campaigns,
                creatives));
        }

        return RtbHouseRules.Merge(days, _entities, parts);
    }

    private async Task<IReadOnlyList<RtbHouseStatsRow>> DetailAsync(
        RtbHouseAdvertiserScope advertiser,
        RtbHouseGranularity granularity,
        IReadOnlyList<string> days,
        CancellationToken cancellationToken)
    {
        try
        {
            return await _client.StatsAsync(advertiser.Hash, granularity, days[0], days[^1], null, cancellationToken);
        }
        catch (RtbHouseGroupByException)
        {
            return await SplitAsync(advertiser, granularity, days, cancellationToken);
        }
    }

    private async Task<IReadOnlyList<RtbHouseStatsRow>> SplitAsync(
        RtbHouseAdvertiserScope advertiser,
        RtbHouseGranularity granularity,
        IReadOnlyList<string> days,
        CancellationToken cancellationToken)
    {
        var campaigns = _campaigns.TryGetValue(advertiser.Hash, out var known) ? known : [];
        if (campaigns.Count == 0)
            throw new RtbHouseIncompleteException("O groupBy com criativo foi recusado e não há subcampanha para repartir.");

        var rows = new List<RtbHouseStatsRow>();
        foreach (var campaign in campaigns)
        {
            IReadOnlyList<RtbHouseStatsRow> part;
            try
            {
                part = await _client.StatsAsync(advertiser.Hash, granularity, days[0], days[^1], campaign.Hash, cancellationToken);
            }
            catch (RtbHouseGroupByException)
            {
                throw new RtbHouseIncompleteException("A subcampanha " + campaign.Hash + " recusou o groupBy com criativo.");
            }

            foreach (var row in part)
            {
                var subcampaign = row.Subcampaign?.Trim() ?? "";
                if (subcampaign.Length > 0 && !string.Equals(subcampaign, campaign.Hash, StringComparison.Ordinal))
                    throw new RtbHouseIncompleteException("A fatia da subcampanha " + campaign.Hash + " trouxe outra campanha.");
                rows.Add(subcampaign.Length == 0 ? row with { Subcampaign = campaign.Hash } : row);
            }
        }

        return rows;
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
            Console.Error.WriteLine("[RTB House] Falha não registrada: " + ex.Message);
        }
    }
}
