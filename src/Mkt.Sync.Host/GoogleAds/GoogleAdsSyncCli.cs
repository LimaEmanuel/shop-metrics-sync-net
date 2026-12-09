using System.Collections.Concurrent;
using Mkt.Sync.Adapters.GoogleAds;
using Mkt.Sync.Adapters.Probes;
using Mkt.Sync.Core.Connections;
using Mkt.Sync.Core.Crypto;
using Mkt.Sync.Core.Ecommerce;
using Mkt.Sync.Core.GoogleAds;
using Mkt.Sync.Core.Http;
using Mkt.Sync.Core.Integrity;
using Mkt.Sync.Persistence;
using Mkt.Sync.Persistence.Ecommerce;
using Mkt.Sync.Persistence.GoogleAds;

namespace Mkt.Sync.Host.GoogleAds;

public static class GoogleAdsSyncCli
{
    public static async Task<int> RunAsync(string[] args)
    {
        string? accountId = null;
        string? from = null;
        string? to = null;
        var granularity = "both";
        for (var i = 1; i < args.Length; i++)
        {
            if (args[i] == "--account" && i + 1 < args.Length)
                accountId = args[++i];
            else if (args[i] == "--from" && i + 1 < args.Length)
                from = args[++i];
            else if (args[i] == "--to" && i + 1 < args.Length)
                to = args[++i];
            else if (args[i] == "--granularity" && i + 1 < args.Length)
                granularity = args[++i];
        }

        if (string.IsNullOrWhiteSpace(accountId) || string.IsNullOrWhiteSpace(from) || string.IsNullOrWhiteSpace(to) || !Modes(granularity, out var modes))
        {
            Console.Error.WriteLine("Uso: dotnet run --project mkt-sync/src/Mkt.Sync.Host -- google-ads --account ID --from YYYY-MM-DD --to YYYY-MM-DD [--granularity daily|hourly|both]");
            return 2;
        }

        IReadOnlyList<string> days;
        try
        {
            days = AccountTime.CalendarYmds(from, to);
        }
        catch (ArgumentException ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 2;
        }

        using var cancellation = SyncCli.ListenForCancel("Google Ads");
        var cancellationToken = cancellation.Token;
        var env = DashboardEnvironment.LoadFrom(AppContext.BaseDirectory);
        var database = new SyncDatabase(env.GetValueOrDefault("DATABASE_URL"));
        var account = await new GoogleAdsAccountStore(database, new TokenProtector(env.GetValueOrDefault("ENCRYPTION_KEY")))
            .RequireAsync(accountId, cancellationToken);
        var store = new GoogleAdsDayStore(database);
        var ledger = new SyncLedgerStore(database);
        var runId = DayEvidence.NewRunId();
        using var http = SyncHttp.Create(maxConnectionsPerServer: 32);
        using var client = new GoogleAdsClient(
            http,
            Token(http, account),
            account.CustomerId,
            account.LoginCustomerId,
            account.DeveloperToken);
        var collector = new GoogleAdsCollector(client);
        using var persistGate = new SemaphoreSlim(1, 1);
        var adIds = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
        var failed = 0;
        var budget = false;
        var quota = false;

        foreach (var mode in modes)
        {
            if (cancellationToken.IsCancellationRequested || budget || quota)
                break;

            Console.WriteLine($"[Google Ads] {account.Name} {days[0]} → {days[^1]} ({days.Count} dia(s), cliente {account.CustomerId}, {Label(mode)})");
            var result = await collector.RunAsync(
                mode,
                days,
                async (slice, block, _) =>
                {
                    await persistGate.WaitAsync(CancellationToken.None);
                    try
                    {
                        await store.UpsertEntitiesAsync(account.Id, slice.Entities, CancellationToken.None);
                        foreach (var entity in slice.Entities)
                        {
                            if (entity.EntityType == "ad" && entity.PlatformEntityId.Length > 0)
                                adIds.TryAdd(entity.PlatformEntityId, 0);
                        }

                        foreach (var day in block)
                        {
                            // O dia que não fecha contra o gasto da conta não é gravado.
                            if (!slice.ValidatedDays.Contains(day))
                                throw new GoogleAdsIncompleteException("O dia " + day + " não fechou.");

                            var (metrics, conversions) = slice.ForDay(day);
                            await store.ReplaceAsync(
                                account.Id,
                                day,
                                Label(mode),
                                metrics,
                                conversions,
                                replaceWhenEmpty: true,
                                Evidence(account, mode, day, metrics.Count, conversions.Count, slice.ControlFor(day), runId),
                                CancellationToken.None);
                            foreach (var metric in metrics)
                            {
                                if (metric.AdPlatformId.Length > 0)
                                    adIds.TryAdd(metric.AdPlatformId, 0);
                            }

                            Console.WriteLine($"[Google Ads] ✓ {day} {Label(mode)}: {metrics.Count} métricas, {conversions.Count} conversões");
                        }
                    }
                    finally
                    {
                        persistGate.Release();
                    }
                },
                (block, message, _) => FailAsync(ledger, account.Id, mode, block, message),
                cancellationToken);

            failed += result.FailedDays;
            budget |= result.BudgetStopped;
            quota |= result.QuotaStopped;
        }

        if (!cancellationToken.IsCancellationRequested && !quota)
        {
            try
            {
                var creatives = await collector.CreativesAsync(adIds.Keys.ToArray(), cancellationToken);
                await store.MergeCreativesAsync(account.Id, creatives, CancellationToken.None);
                if (creatives.Count > 0)
                    Console.WriteLine($"[Google Ads] {creatives.Count} criativo(s) gravados.");
            }
            catch (GoogleAdsQuotaException ex)
            {
                quota = true;
                Console.Error.WriteLine("[Google Ads] ⚠ Criativos interrompidos: " + ex.Message);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
            }
        }

        if (!cancellationToken.IsCancellationRequested)
            await store.RenameCampaignsAsync(account.Id, CancellationToken.None);

        Console.WriteLine($"[Google Ads] {client.Operations} operações.");
        if (cancellationToken.IsCancellationRequested)
        {
            Console.Error.WriteLine("[Google Ads] Interrompido a pedido.");
            return 130;
        }

        if (quota)
            Console.Error.WriteLine("[Google Ads] Cota do developer token esgotada. O que já tinha entrado na gravação ficou.");
        if (budget || client.BudgetExhausted)
            Console.Error.WriteLine("[Google Ads] Orçamento local de " + GoogleAdsRules.OpsBudget + " operações atingido.");

        if (failed == 0 && !budget && !quota && !client.BudgetExhausted)
        {
            Console.WriteLine("[Google Ads] Concluído.");
            return 0;
        }

        Console.Error.WriteLine(failed == 0
            ? "[Google Ads] Encerrado antes do fim do período."
            : $"[Google Ads] Concluído com {failed} dia(s) em falha.");
        return 1;
    }

    private static DayEvidence Evidence(
        GoogleAdsAccount account,
        GoogleAdsGranularity mode,
        string day,
        int metrics,
        int conversions,
        DayControl? control,
        string runId)
        => DayEvidence.ForWrite(
            new DayWrite
            {
                AccountId = account.Id,
                Platform = GoogleAdsRules.Platform,
                Ymd = day,
                Granularity = Label(mode),
                SettlesAt = DaySettle.SettleAt(GoogleAdsRules.Platform, day, account.TimeZone),
                RunId = runId,
                RowsWritten = metrics,
                ConversionRowsWritten = conversions,
                Control = control,
            },
            DateTime.UtcNow);

    private static bool Modes(string value, out IReadOnlyList<GoogleAdsGranularity> modes)
    {
        switch (value.Trim().ToLowerInvariant())
        {
            case "daily":
                modes = [GoogleAdsGranularity.Daily];
                return true;
            case "hourly":
                modes = [GoogleAdsGranularity.Hourly];
                return true;
            case "both":
                modes = [GoogleAdsGranularity.Daily, GoogleAdsGranularity.Hourly];
                return true;
            default:
                modes = [];
                return false;
        }
    }

    private static string Label(GoogleAdsGranularity granularity)
        => granularity == GoogleAdsGranularity.Hourly ? "hourly" : "daily";

    private static Func<bool, CancellationToken, Task<string>> Token(HttpClient http, GoogleAdsAccount account)
    {
        var access = "";
        var issued = DateTime.MinValue;
        return async (force, cancellationToken) =>
        {
            if (!force && access.Length > 0 && DateTime.UtcNow - issued < GoogleAdsRules.TokenLifetime)
                return access;

            access = await GoogleProbe.RefreshAsync(http, new ConnectionTarget
            {
                AccountId = account.Id,
                AccountName = account.Name,
                AccountStatus = "active",
                Platform = GoogleAdsRules.Platform,
                Target = account.CustomerId,
                Fields = new Dictionary<string, string>
                {
                    ["clientId"] = account.ClientId,
                    ["clientSecret"] = account.ClientSecret,
                    ["refreshToken"] = account.RefreshToken,
                },
            }, cancellationToken);
            issued = DateTime.UtcNow;
            return access;
        };
    }

    private static async Task FailAsync(
        SyncLedgerStore ledger,
        string accountId,
        GoogleAdsGranularity granularity,
        IReadOnlyList<string> days,
        string message)
    {
        foreach (var day in days)
        {
            Console.Error.WriteLine($"[Google Ads] ⚠ Dia {day} falhou: {message}");
            if (granularity != GoogleAdsGranularity.Daily)
                continue;
            try
            {
                await ledger.MarkFailedAsync(accountId, GoogleAdsRules.Platform, day, message, CancellationToken.None);
            }
            catch (Exception error)
            {
                Console.Error.WriteLine($"[Google Ads] Ledger {day} não atualizado: {error.Message}");
            }
        }
    }
}
