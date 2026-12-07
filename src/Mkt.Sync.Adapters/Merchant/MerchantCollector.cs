using Mkt.Sync.Core.Merchant;

namespace Mkt.Sync.Adapters.Merchant;

/// <summary>
/// Um bloco pede totais e produtos. O snapshot (feed, preço, best sellers) roda uma vez por execução.
/// </summary>
public sealed class MerchantCollector
{
    private readonly MerchantClient _client;

    public MerchantCollector(MerchantClient client)
    {
        _client = client;
    }

    public async Task<IReadOnlyList<MerchantDayData>> CollectAsync(
        IReadOnlyList<string> days,
        CancellationToken cancellationToken)
    {
        if (days.Count == 0)
            return [];

        var from = days[0];
        var to = days[^1];
        var totalsTask = _client.TotalsAsync(from, to, cancellationToken);
        var productsTask = _client.ProductsAsync(from, to, cancellationToken);
        try
        {
            await Task.WhenAll(totalsTask, productsTask);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var gcp = Gcp(totalsTask) ?? Gcp(productsTask);
            _ = totalsTask.Exception;
            _ = productsTask.Exception;
            if (gcp is not null)
                throw gcp;
            throw;
        }

        return MerchantRules.Partition(days, totalsTask.Result, productsTask.Result);
    }

    public async Task<MerchantSnapshot> CollectSnapshotAsync(string capturedDate, CancellationToken cancellationToken)
    {
        var healthTask = _client.FeedHealthAsync(cancellationToken);
        var pricesTask = _client.PricesAsync(cancellationToken);
        var sellersTask = _client.BestSellersAsync(cancellationToken);
        try
        {
            await Task.WhenAll(healthTask, pricesTask, sellersTask);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var gcp = Gcp(healthTask) ?? Gcp(pricesTask) ?? Gcp(sellersTask);
            _ = healthTask.Exception;
            _ = pricesTask.Exception;
            _ = sellersTask.Exception;
            if (gcp is not null)
                throw gcp;
            throw;
        }

        return new MerchantSnapshot(capturedDate, healthTask.Result, pricesTask.Result, sellersTask.Result);
    }

    private static MerchantGcpNotRegisteredException? Gcp(Task task)
    {
        if (task.Exception is null)
            return null;
        foreach (var error in task.Exception.InnerExceptions)
        {
            if (error is MerchantGcpNotRegisteredException gcp)
                return gcp;
        }

        return null;
    }
}
