using System.Collections.Concurrent;
using Mkt.Sync.Core.Connections;

namespace Mkt.Sync.Adapters.Probes;

public sealed class AccountConnectionProbe(HttpClient http)
{
    public async Task<IReadOnlyList<ConnectionCheck>> ProbeAllAsync(
        IReadOnlyList<ConnectionTarget> targets,
        CancellationToken cancellationToken)
    {
        var googleTokens = new ConcurrentDictionary<string, Lazy<Task<string>>>();
        var microsoftTokens = new ConcurrentDictionary<string, Lazy<Task<string>>>();
        var appleTokens = new ConcurrentDictionary<string, Lazy<Task<string>>>();
        var appsFlyerLists = new ConcurrentDictionary<string, Lazy<Task<AppsFlyerAppList>>>();
        var uappiGates = new ConcurrentDictionary<string, SemaphoreSlim>();
        var results = new ConcurrentBag<ConnectionCheck>();

        await Parallel.ForEachAsync(
            targets,
            new ParallelOptions { MaxDegreeOfParallelism = 6, CancellationToken = cancellationToken },
            async (target, token) =>
            {
                results.Add(await ProbeOneAsync(target, googleTokens, microsoftTokens, appleTokens, appsFlyerLists, uappiGates, token));
            });

        return results
            .OrderBy(check => check.AccountName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(check => check.Platform, StringComparer.Ordinal)
            .ThenBy(check => check.Target, StringComparer.Ordinal)
            .ToArray();
    }

    private async Task<ConnectionCheck> ProbeOneAsync(
        ConnectionTarget target,
        ConcurrentDictionary<string, Lazy<Task<string>>> googleTokens,
        ConcurrentDictionary<string, Lazy<Task<string>>> microsoftTokens,
        ConcurrentDictionary<string, Lazy<Task<string>>> appleTokens,
        ConcurrentDictionary<string, Lazy<Task<AppsFlyerAppList>>> appsFlyerLists,
        ConcurrentDictionary<string, SemaphoreSlim> uappiGates,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(target.CredentialError))
            return ProbeResults.Down(target, null, target.CredentialError);

        try
        {
            return target.Platform switch
            {
                ConnectionPlatforms.Meta => await MetaProbe.Run(http, target, cancellationToken),
                ConnectionPlatforms.GoogleAds => await GoogleProbe.Ads(http, target, await GoogleToken(target, googleTokens, cancellationToken), cancellationToken),
                ConnectionPlatforms.Ga4 => await GoogleProbe.Ga4(http, target, await GoogleToken(target, googleTokens, cancellationToken), cancellationToken),
                ConnectionPlatforms.TikTok => await TikTokProbe.Run(http, target, cancellationToken),
                ConnectionPlatforms.Pinterest => await PinterestProbe.Run(http, target, cancellationToken),
                ConnectionPlatforms.MicrosoftAds => await MicrosoftProbe.Account(http, target, await MicrosoftToken(target, microsoftTokens, cancellationToken), cancellationToken),
                ConnectionPlatforms.OpenAiAds => await OpenAiProbe.Run(http, target, cancellationToken),
                ConnectionPlatforms.RtbHouse => await RtbHouseProbe.Run(http, target, cancellationToken),
                ConnectionPlatforms.AppleAds => await AppleAdsProbe.Account(http, target, await AppleToken(target, appleTokens, cancellationToken), cancellationToken),
                ConnectionPlatforms.AppsFlyer => await AppsFlyerAsync(target, appsFlyerLists, cancellationToken),
                ConnectionPlatforms.Vtex => await VtexProbe.Run(http, target, cancellationToken),
                ConnectionPlatforms.Shopify => await ShopifyProbe.Run(http, target, cancellationToken),
                ConnectionPlatforms.Nuvemshop => await NuvemshopProbe.Run(http, target, cancellationToken),
                ConnectionPlatforms.Uappi => await WithGate(uappiGates, target.Field("apiKey") ?? target.AccountId, () => UappiProbe.Run(http, target, cancellationToken), cancellationToken),
                ConnectionPlatforms.Tray => await TrayProbe.Run(http, target, cancellationToken),
                ConnectionPlatforms.Uoou => await UoouProbe.Run(http, target, cancellationToken),
                _ => ProbeResults.Down(target, null, "Plataforma desconhecida."),
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return ProbeResults.Down(target, null, ex.Message);
        }
    }

    private Task<string> GoogleToken(
        ConnectionTarget target,
        ConcurrentDictionary<string, Lazy<Task<string>>> cache,
        CancellationToken cancellationToken)
    {
        var key = target.ConnectionId ?? target.AccountId;
        return cache.GetOrAdd(key, _ => new Lazy<Task<string>>(() => GoogleProbe.RefreshAsync(http, target, cancellationToken))).Value;
    }

    private Task<string> MicrosoftToken(
        ConnectionTarget target,
        ConcurrentDictionary<string, Lazy<Task<string>>> cache,
        CancellationToken cancellationToken)
    {
        var key = target.ConnectionId ?? target.AccountId;
        return cache.GetOrAdd(key, _ => new Lazy<Task<string>>(() => MicrosoftProbe.RefreshAsync(http, target, cancellationToken))).Value;
    }

    private async Task<ConnectionCheck> AppsFlyerAsync(
        ConnectionTarget target,
        ConcurrentDictionary<string, Lazy<Task<AppsFlyerAppList>>> cache,
        CancellationToken cancellationToken)
    {
        var token = target.Field("apiToken");
        if (string.IsNullOrWhiteSpace(token))
            return ProbeResults.Down(target, null, "API token da AppsFlyer ausente.");
        if (string.IsNullOrWhiteSpace(target.Target))
            return ProbeResults.Down(target, null, "Conexão AppsFlyer sem app ligado.");

        var key = target.ConnectionId ?? target.AccountId;
        var list = await cache.GetOrAdd(
            key,
            _ => new Lazy<Task<AppsFlyerAppList>>(() => AppsFlyerProbe.ListAsync(http, token, cancellationToken))).Value;
        return AppsFlyerProbe.Decide(target, list);
    }

    private Task<string> AppleToken(
        ConnectionTarget target,
        ConcurrentDictionary<string, Lazy<Task<string>>> cache,
        CancellationToken cancellationToken)
    {
        var key = target.ConnectionId ?? target.AccountId;
        return cache.GetOrAdd(key, _ => new Lazy<Task<string>>(() => AppleAdsProbe.TokenAsync(http, target, cancellationToken))).Value;
    }

    private static async Task<ConnectionCheck> WithGate(
        ConcurrentDictionary<string, SemaphoreSlim> gates,
        string key,
        Func<Task<ConnectionCheck>> action,
        CancellationToken cancellationToken)
    {
        var gate = gates.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            return await action();
        }
        finally
        {
            gate.Release();
        }
    }
}
