using Mkt.Sync.Adapters.AppleAds;
using Mkt.Sync.Core.AppleAds;
using Mkt.Sync.Core.Crypto;
using Mkt.Sync.Core.Ecommerce;
using Mkt.Sync.Core.Http;
using Mkt.Sync.Core.Integrity;
using Mkt.Sync.Persistence;
using Mkt.Sync.Persistence.AppleAds;
using Mkt.Sync.Persistence.Ecommerce;

namespace Mkt.Sync.Host.AppleAds;

public static class AppleAdsSyncCli
{
    public static async Task<int> RunAsync(string[] args)
    {
        string? accountId = null;
        string? from = null;
        string? to = null;
        var granularity = "daily";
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
            Console.Error.WriteLine("Uso: dotnet run --project mkt-sync/src/Mkt.Sync.Host -- apple-ads --account ID --from YYYY-MM-DD --to YYYY-MM-DD [--granularity daily|hourly|both]");
            return 2;
        }

        IReadOnlyList<string> days;
        try
        {
            days = AccountTime.CalendarYmds(from, to);
            foreach (var mode in modes)
                AppleAdsRules.RequireWindow(days, mode, DateTime.UtcNow);
        }
        catch (Exception ex) when (ex is ArgumentException or AppleAdsLookbackException)
        {
            Console.Error.WriteLine(ex.Message);
            return 2;
        }

        using var cancellation = SyncCli.ListenForCancel("Apple Ads");
        var cancellationToken = cancellation.Token;
        var env = DashboardEnvironment.LoadFrom(AppContext.BaseDirectory);
        var database = new SyncDatabase(env.GetValueOrDefault("DATABASE_URL"));
        var account = await new AppleAdsAccountStore(database, new TokenProtector(env.GetValueOrDefault("ENCRYPTION_KEY")))
            .RequireAsync(accountId, cancellationToken);
        var store = new AppleAdsDayStore(database);
        var ledger = new SyncLedgerStore(database);
        var runId = DayEvidence.NewRunId();
        using var http = SyncHttp.Create(maxConnectionsPerServer: 4);
        using var client = new AppleAdsClient(http, account.Credentials);
        var collector = new AppleAdsCollector(
            client,
            account.AdAccountId,
            account.Currency,
            account.ReportingTimezone,
            account.StoreTimezone,
            account.Families);
        using var persistGate = new SemaphoreSlim(1, 1);
        var failed = 0;
        var stopped = false;

        foreach (var mode in modes)
        {
            if (cancellationToken.IsCancellationRequested || stopped)
                break;

            Console.WriteLine($"[Apple Ads] {account.Name} {days[0]} → {days[^1]} ({days.Count} dia(s), {Label(mode)})");
            var result = await collector.RunAsync(
                mode,
                days,
                async (entities, _) =>
                {
                    await persistGate.WaitAsync(CancellationToken.None);
                    try
                    {
                        await store.UpsertEntitiesAsync(account.Id, entities, CancellationToken.None);
                    }
                    finally
                    {
                        persistGate.Release();
                    }
                },
                async (slice, block, _) =>
                {
                    await persistGate.WaitAsync(CancellationToken.None);
                    try
                    {
                        await store.UpsertEntitiesAsync(account.Id, slice.Entities, CancellationToken.None);
                        foreach (var day in block)
                        {
                            if (!slice.ValidatedDays.Contains(day))
                                throw new AppleAdsIncompleteException("O dia " + day + " não fechou.");

                            var metrics = slice.ForDay(day);
                            await store.ReplaceAsync(
                                account.Id,
                                day,
                                Label(mode),
                                metrics,
                                replaceWhenEmpty: true,
                                Evidence(account, mode, day, metrics.Count, 0, null, runId),
                                CancellationToken.None);
                            Console.WriteLine($"[Apple Ads] ✓ {day} {Label(mode)}: {metrics.Count} métricas");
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
            stopped |= result.Stopped;
        }

        if (!cancellationToken.IsCancellationRequested && !stopped)
            await store.RenameCampaignsAsync(account.Id, CancellationToken.None);

        if (cancellationToken.IsCancellationRequested)
        {
            Console.Error.WriteLine("[Apple Ads] Interrompido a pedido.");
            return 130;
        }

        if (stopped)
            Console.Error.WriteLine("[Apple Ads] A Apple recusou o acesso ou a cota. O dia que não fechou não foi substituído.");

        if (failed == 0 && !stopped)
        {
            Console.WriteLine("[Apple Ads] Concluído.");
            return 0;
        }

        Console.Error.WriteLine(failed == 0
            ? "[Apple Ads] Encerrado antes do fim do período."
            : $"[Apple Ads] Concluído com {failed} dia(s) em falha.");
        return 1;
    }

    private static DayEvidence Evidence(
        AppleAdsAccount account,
        AppleAdsGranularity mode,
        string day,
        int metrics,
        int conversions,
        DayControl? control,
        string runId)
        => DayEvidence.ForWrite(
            new DayWrite
            {
                AccountId = account.Id,
                Platform = AppleAdsRules.Platform,
                Ymd = day,
                Granularity = Label(mode),
                SettlesAt = DaySettle.SettleAt(AppleAdsRules.Platform, day, account.ReportingTimezone),
                RunId = runId,
                RowsWritten = metrics,
                ConversionRowsWritten = conversions,
                Control = control,
            },
            DateTime.UtcNow);

    private static bool Modes(string value, out IReadOnlyList<AppleAdsGranularity> modes)
    {
        switch (value.Trim().ToLowerInvariant())
        {
            case "daily":
                modes = [AppleAdsGranularity.Daily];
                return true;
            case "hourly":
                modes = [AppleAdsGranularity.Hourly];
                return true;
            case "both":
                modes = [AppleAdsGranularity.Daily, AppleAdsGranularity.Hourly];
                return true;
            default:
                modes = [];
                return false;
        }
    }

    private static string Label(AppleAdsGranularity granularity)
        => granularity == AppleAdsGranularity.Hourly ? "hourly" : "daily";

    private static async Task FailAsync(
        SyncLedgerStore ledger,
        string accountId,
        AppleAdsGranularity granularity,
        IReadOnlyList<string> days,
        string message)
    {
        foreach (var day in days)
        {
            Console.Error.WriteLine($"[Apple Ads] ⚠ Dia {day} falhou: {message}");
            if (granularity != AppleAdsGranularity.Daily)
                continue;
            try
            {
                await ledger.MarkFailedAsync(accountId, AppleAdsRules.Platform, day, message, CancellationToken.None);
            }
            catch (Exception error)
            {
                Console.Error.WriteLine($"[Apple Ads] Ledger {day} não atualizado: {error.Message}");
            }
        }
    }
}
