using Mkt.Sync.Core.Merchant;

namespace Mkt.Sync.Adapters.Merchant;

/// <summary>
/// Busca o recorte da tela direto na Merchant API. Nada disso é gravado.
/// </summary>
public sealed class MerchantCollector
{
    private readonly MerchantClient _client;

    public MerchantCollector(MerchantClient client)
    {
        _client = client;
    }

    public async Task<MerchantLiveReport> CollectAsync(
        string from,
        string to,
        string sortBy,
        CancellationToken cancellationToken)
    {
        var totalsTask = _client.TotalsAsync(from, to, cancellationToken);
        var productsTask = _client.TopProductsAsync(from, to, sortBy, cancellationToken);
        var healthTask = _client.FeedHealthAsync(cancellationToken);
        var pricesTask = _client.PricesAsync(cancellationToken);
        var sellersTask = _client.BestSellersAsync(cancellationToken);
        var tasks = new Task[] { totalsTask, productsTask, healthTask, pricesTask, sellersTask };
        try
        {
            await Task.WhenAll(tasks);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var gcp = tasks.Select(Gcp).FirstOrDefault(error => error is not null);
            foreach (var task in tasks)
                _ = task.Exception;
            if (gcp is not null)
                throw gcp;
            throw;
        }

        return MerchantRules.Report(
            sortBy,
            totalsTask.Result,
            productsTask.Result,
            healthTask.Result,
            pricesTask.Result,
            sellersTask.Result);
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
