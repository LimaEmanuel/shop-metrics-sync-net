using Mkt.Sync.Core.OpenAiAds;

namespace Mkt.Sync.Adapters.OpenAiAds;

/// <summary>
/// Uma fatia só substitui o dia que fechou contra o insight da conta.
/// Dois blocos podem estar em busca. A escrita fica com quem chama.
/// O horário que a API recusa não vira diário.
/// </summary>
public sealed class OpenAiAdsCollector
{
    private readonly OpenAiAdsClient _client;
    private readonly string _adAccountId;

    public OpenAiAdsCollector(OpenAiAdsClient client, string adAccountId)
    {
        _client = client;
        _adAccountId = adAccountId.Trim();
    }

    public async Task<OpenAiAdsRunResult> RunAsync(
        OpenAiAdsGranularity granularity,
        IReadOnlyList<string> days,
        string? connectionCurrency,
        Func<OpenAiAdsSlice, IReadOnlyList<string>, CancellationToken, Task> persist,
        Func<IReadOnlyList<string>, string, CancellationToken, Task> fail,
        CancellationToken cancellationToken)
    {
        if (_adAccountId.Length == 0)
            throw new OpenAiAdsIncompleteException("Conta sem anúncio OpenAI Ads.");

        OpenAiAdsProfile profile;
        try
        {
            profile = await _client.AccountAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is OpenAiAdsAuthException or OpenAiAdsPermissionException or OpenAiAdsQuotaException)
        {
            await SafeFail(fail, days, ex.Message, CancellationToken.None);
            return new OpenAiAdsRunResult(days.Count, true);
        }

        if (!string.Equals(profile.Id, _adAccountId, StringComparison.Ordinal))
        {
            await SafeFail(fail, days, "A API key responde, mas não é a conta vinculada.", CancellationToken.None);
            return new OpenAiAdsRunResult(days.Count, false);
        }

        string currency;
        try
        {
            currency = ResolveCurrency(connectionCurrency, profile.Currency);
        }
        catch (ArgumentException ex)
        {
            await SafeFail(fail, days, ex.Message, CancellationToken.None);
            return new OpenAiAdsRunResult(days.Count, false);
        }

        var apiCurrency = TryCurrency(profile.Currency);
        if (apiCurrency is not null && !string.Equals(apiCurrency, currency, StringComparison.Ordinal))
        {
            Console.WriteLine(
                "[OpenAI Ads] moeda da conexão="
                + currency
                + "; moeda da API="
                + apiCurrency
                + ". A coleta grava a da conexão.");
        }

        Console.WriteLine(
            "[OpenAI Ads] conta "
            + profile.Id
            + "; fuso da API="
            + (string.IsNullOrWhiteSpace(profile.TimeZone) ? "UTC" : profile.TimeZone.Trim())
            + "; moeda="
            + currency
            + ".");

        Catalog catalog;
        try
        {
            catalog = await LoadCatalogAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is OpenAiAdsAuthException or OpenAiAdsPermissionException or OpenAiAdsQuotaException)
        {
            await SafeFail(fail, days, ex.Message, CancellationToken.None);
            return new OpenAiAdsRunResult(days.Count, true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await SafeFail(fail, days, ex.Message, CancellationToken.None);
            return new OpenAiAdsRunResult(days.Count, false);
        }

        var blocks = OpenAiAdsRules.Blocks(days, granularity);
        using var run = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var window = new SemaphoreSlim(OpenAiAdsRules.BlockConcurrency, OpenAiAdsRules.BlockConcurrency);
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
            var listed = catalog;
            running.Add(AcceptAsync(
                granularity,
                captured,
                currency,
                listed,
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

        return new OpenAiAdsRunResult(failed, stopped == 1);
    }

    private async Task AcceptAsync(
        OpenAiAdsGranularity granularity,
        IReadOnlyList<string> days,
        string currency,
        Catalog catalog,
        Func<OpenAiAdsSlice, IReadOnlyList<string>, CancellationToken, Task> persist,
        Func<IReadOnlyList<string>, string, CancellationToken, Task> fail,
        SemaphoreSlim? window,
        CancellationTokenSource run,
        Action countFailure,
        Action stop,
        CancellationToken userCancellation)
    {
        try
        {
            OpenAiAdsAssembly assembly;
            try
            {
                assembly = await CollectAsync(granularity, days, currency, catalog, run.Token);
            }
            catch (OperationCanceledException) when (userCancellation.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (ex is OpenAiAdsAuthException or OpenAiAdsPermissionException or OpenAiAdsQuotaException)
            {
                stop();
                run.Cancel();
                foreach (var _ in days)
                    countFailure();
                await SafeFail(fail, days, ex.Message, CancellationToken.None);
                return;
            }
            catch (Exception ex) when (ex is OpenAiAdsIncompleteException && days.Count > 1)
            {
                foreach (var day in days)
                {
                    if (run.Token.IsCancellationRequested && !userCancellation.IsCancellationRequested)
                        break;
                    await AcceptAsync(
                        granularity,
                        [day],
                        currency,
                        catalog,
                        persist,
                        fail,
                        window: null,
                        run,
                        countFailure,
                        stop,
                        userCancellation);
                }

                return;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                foreach (var _ in days)
                    countFailure();
                await SafeFail(fail, days, ex.Message, CancellationToken.None);
                return;
            }

            await PersistClosed(assembly, persist);
            if (assembly.OpenDays.Count == 0)
                return;

            Catalog refreshed;
            try
            {
                refreshed = await LoadCatalogAsync(run.Token);
            }
            catch (Exception ex) when (ex is OpenAiAdsAuthException or OpenAiAdsPermissionException or OpenAiAdsQuotaException)
            {
                stop();
                run.Cancel();
                foreach (var _ in assembly.OpenDays)
                    countFailure();
                await SafeFail(fail, assembly.OpenDays.Keys.ToArray(), ex.Message, CancellationToken.None);
                return;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                foreach (var day in assembly.OpenDays.Keys)
                {
                    countFailure();
                    await SafeFail(fail, [day], ex.Message, CancellationToken.None);
                }

                return;
            }

            foreach (var day in assembly.OpenDays.Keys.ToArray())
            {
                if (run.Token.IsCancellationRequested && !userCancellation.IsCancellationRequested)
                    break;
                try
                {
                    var again = await CollectAsync(granularity, [day], currency, refreshed, run.Token);
                    await PersistClosed(again, persist);
                    if (again.OpenDays.TryGetValue(day, out var reason))
                    {
                        countFailure();
                        await SafeFail(fail, [day], reason, CancellationToken.None);
                    }
                }
                catch (OperationCanceledException) when (userCancellation.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex) when (ex is OpenAiAdsAuthException or OpenAiAdsPermissionException or OpenAiAdsQuotaException)
                {
                    stop();
                    run.Cancel();
                    countFailure();
                    await SafeFail(fail, [day], ex.Message, CancellationToken.None);
                    return;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    countFailure();
                    await SafeFail(fail, [day], ex.Message, CancellationToken.None);
                }
            }
        }
        finally
        {
            window?.Release();
        }
    }

    private static async Task PersistClosed(
        OpenAiAdsAssembly assembly,
        Func<OpenAiAdsSlice, IReadOnlyList<string>, CancellationToken, Task> persist)
    {
        if (assembly.Slice.ValidatedDays.Count == 0)
            return;
        var days = assembly.Slice.ValidatedDays.Order(StringComparer.Ordinal).ToArray();
        await persist(assembly.Slice, days, CancellationToken.None);
    }

    private async Task<OpenAiAdsAssembly> CollectAsync(
        OpenAiAdsGranularity granularity,
        IReadOnlyList<string> days,
        string currency,
        Catalog catalog,
        CancellationToken cancellationToken)
    {
        var since = days[0];
        var until = days[^1];
        var grain = granularity == OpenAiAdsGranularity.Hourly ? "hourly" : "daily";
        var detail = _client.InsightsAsync("ad", grain, since, until, cancellationToken);
        var account = _client.InsightsAsync("ad_account", grain, since, until, cancellationToken);
        var ids = catalog.Campaigns.Select(campaign => campaign.Id).Where(id => id.Length > 0).Distinct(StringComparer.Ordinal).ToArray();
        var conversions = granularity == OpenAiAdsGranularity.Daily
            ? _client.ConversionsAsync(since, until, ids, cancellationToken)
            : Task.FromResult<IReadOnlyList<OpenAiAdsConversionRow>?>([]);

        try
        {
            await Task.WhenAll(detail, account, conversions);
        }
        catch (Exception)
        {
            throw Prefer(detail, account, conversions);
        }

        return OpenAiAdsRules.Assemble(
            granularity,
            days,
            currency,
            detail.Result,
            account.Result,
            conversions.Result,
            catalog.Campaigns,
            catalog.AdGroups,
            catalog.Ads);
    }

    private async Task<Catalog> LoadCatalogAsync(CancellationToken cancellationToken)
    {
        var campaigns = _client.ListCampaignsAsync(cancellationToken);
        var groups = _client.ListAdGroupsAsync(cancellationToken);
        var ads = _client.ListAdsAsync(cancellationToken);
        try
        {
            await Task.WhenAll(campaigns, groups, ads);
        }
        catch (Exception)
        {
            throw Prefer(campaigns, groups, ads);
        }

        return new Catalog(campaigns.Result, groups.Result, ads.Result);
    }

    private static string ResolveCurrency(string? connectionCurrency, string? apiCurrency)
    {
        var connected = TryCurrency(connectionCurrency);
        if (connected is not null)
            return connected;
        return OpenAiAdsRules.RequireCurrency(apiCurrency);
    }

    private static string? TryCurrency(string? currency)
    {
        try
        {
            return OpenAiAdsRules.RequireCurrency(currency);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private static Exception Prefer(params Task[] tasks)
    {
        Exception? found = null;
        var rank = int.MaxValue;
        foreach (var task in tasks)
        {
            var error = task.Exception is null ? null : Unwrap(task.Exception);
            if (error is null)
                continue;
            var next = Rank(error);
            if (next < rank)
            {
                rank = next;
                found = error;
            }
        }

        return found ?? new OpenAiAdsIncompleteException("A consulta do OpenAI Ads falhou.");
    }

    private static Exception Unwrap(Exception exception)
    {
        if (exception is OpenAiAdsIncompleteException or OpenAiAdsAuthException or OpenAiAdsPermissionException
            or OpenAiAdsUnavailableException or OpenAiAdsQuotaException or OpenAiAdsParameterException or OpenAiAdsPermanentException)
            return exception;
        if (exception is AggregateException aggregate)
        {
            foreach (var inner in aggregate.Flatten().InnerExceptions)
                return Unwrap(inner);
        }

        if (exception.InnerException is Exception innerException)
            return Unwrap(innerException);
        return exception;
    }

    private static int Rank(Exception error)
        => error switch
        {
            OpenAiAdsAuthException => 0,
            OpenAiAdsPermissionException => 1,
            OpenAiAdsQuotaException => 2,
            OpenAiAdsIncompleteException => 3,
            OpenAiAdsParameterException => 4,
            OpenAiAdsUnavailableException => 5,
            _ => 6,
        };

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
            Console.Error.WriteLine("[OpenAI Ads] Falha não registrada: " + ex.Message);
        }
    }

    private sealed record Catalog(
        IReadOnlyList<OpenAiAdsCampaign> Campaigns,
        IReadOnlyList<OpenAiAdsAdGroup> AdGroups,
        IReadOnlyList<OpenAiAdsAd> Ads);
}
