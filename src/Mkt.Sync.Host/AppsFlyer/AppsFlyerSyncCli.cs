using Mkt.Sync.Adapters.AppsFlyer;
using Mkt.Sync.Core.AppsFlyer;
using Mkt.Sync.Core.Crypto;
using Mkt.Sync.Core.Ecommerce;
using Mkt.Sync.Core.Http;
using Mkt.Sync.Core.Integrity;
using Mkt.Sync.Persistence;
using Mkt.Sync.Persistence.AppsFlyer;
using Mkt.Sync.Persistence.Ecommerce;
using Mkt.Sync.Persistence.Integrity;

namespace Mkt.Sync.Host.AppsFlyer;

public static class AppsFlyerSyncCli
{
    public static async Task<int> RunAsync(string[] args)
    {
        string? accountId = null;
        string? from = null;
        string? to = null;
        var metricsOnly = false;
        for (var i = 1; i < args.Length; i++)
        {
            if (args[i] == "--account" && i + 1 < args.Length)
                accountId = args[++i];
            else if (args[i] == "--from" && i + 1 < args.Length)
                from = args[++i];
            else if (args[i] == "--to" && i + 1 < args.Length)
                to = args[++i];
            else if (args[i] == "--metrics-only")
                metricsOnly = true;
        }

        if (string.IsNullOrWhiteSpace(accountId) || string.IsNullOrWhiteSpace(from) || string.IsNullOrWhiteSpace(to))
        {
            Console.Error.WriteLine("Uso: dotnet run --project mkt-sync/src/Mkt.Sync.Host -- appsflyer --account ID --from YYYY-MM-DD --to YYYY-MM-DD [--metrics-only]");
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

        using var cancellation = SyncCli.ListenForCancel("AppsFlyer");
        var cancellationToken = cancellation.Token;
        var env = DashboardEnvironment.LoadFrom(AppContext.BaseDirectory);
        var database = new SyncDatabase(env.GetValueOrDefault("DATABASE_URL"));
        var account = await new AppsFlyerAccountStore(database, new TokenProtector(env.GetValueOrDefault("ENCRYPTION_KEY")))
            .RequireAsync(accountId, cancellationToken);
        var store = new AppsFlyerDayStore(database);
        var ledger = new SyncLedgerStore(database);
        var evidenceStore = new DayEvidenceStore(database);
        var runId = DayEvidence.NewRunId();
        using var http = SyncHttp.Create(maxConnectionsPerServer: 4);
        using var client = new AppsFlyerClient(http, account.ApiToken);
        var collector = new AppsFlyerCollector(
            client,
            account.Apps,
            account.TimeZone,
            account.Currency,
            account.PurchaseEvent,
            metricsOnly,
            readPulls: (appId, day, token) => store.ReadPullsAsync(account.Id, appId, day, token));
        using var persistGate = new SemaphoreSlim(1, 1);
        var appIds = account.Apps.Select(app => app.AppId).ToArray();

        Console.WriteLine($"[AppsFlyer] {account.Name} {days[0]} → {days[^1]} ({days.Count} dia(s), {account.Apps.Count} app(s)" + (metricsOnly ? ", só métricas" : "") + ")");
        var result = await collector.RunAsync(
            days,
            async (slice, block, _) =>
            {
                await persistGate.WaitAsync(CancellationToken.None);
                try
                {
                    foreach (var day in block)
                    {
                        if (!slice.ValidatedDays.Contains(day))
                            throw new AppsFlyerIncompleteException("O dia " + day + " não fechou.");

                        var rows = slice.Metrics.Where(metric => metric.Date == day).ToArray();
                        await store.ReplaceMetricsAsync(
                            account.Id,
                            day,
                            appIds,
                            rows,
                            Evidence(account, day, rows.Length, null, runId),
                            CancellationToken.None);
                        Console.WriteLine($"[AppsFlyer] ✓ {day}: {rows.Length} métricas");
                    }
                }
                finally
                {
                    persistGate.Release();
                }
            },
            async (raw, _) =>
            {
                await persistGate.WaitAsync(CancellationToken.None);
                try
                {
                    await store.ApplyRawAsync(account.Id, raw, CancellationToken.None);
                    if (raw.Replace)
                        Console.WriteLine($"[AppsFlyer] ✓ {raw.Day} {raw.AppId}: {raw.Purchases.Count} compras");
                }
                finally
                {
                    persistGate.Release();
                }
            },
            async (day, message, _) =>
            {
                await persistGate.WaitAsync(CancellationToken.None);
                try
                {
                    // Dia sem recado já ganhou evidência e ledger na transação da
                    // escrita. Só o parcial precisa de uma correção depois dela.
                    if (message is not null)
                    {
                        await evidenceStore.MarkDivergedAsync(
                            Evidence(account, day, null, message, runId),
                            CancellationToken.None);
                        await ledger.MarkPartialAsync(account.Id, AppsFlyerRules.Platform, day, message, CancellationToken.None);
                        Console.Error.WriteLine($"[AppsFlyer] {day} parcial: {message}");
                    }
                }
                finally
                {
                    persistGate.Release();
                }
            },
            (block, message, _) => FailAsync(ledger, account.Id, block, message),
            cancellationToken);

        if (cancellationToken.IsCancellationRequested)
        {
            Console.Error.WriteLine("[AppsFlyer] Interrompido a pedido.");
            return 130;
        }

        if (result.Stopped)
            Console.Error.WriteLine("[AppsFlyer] A AppsFlyer recusou o acesso. O dia que não fechou não foi substituído.");

        if (result.FailedDays == 0 && !result.Stopped)
        {
            Console.WriteLine("[AppsFlyer] Concluído.");
            return 0;
        }

        Console.Error.WriteLine(result.FailedDays == 0
            ? "[AppsFlyer] Encerrado antes do fim do período."
            : $"[AppsFlyer] Concluído com {result.FailedDays} dia(s) em falha.");
        return 1;
    }

    private static DayEvidence Evidence(
        AppsFlyerAccount account,
        string day,
        int? rows,
        string? partial,
        string runId)
        => DayEvidence.ForWrite(
            new DayWrite
            {
                AccountId = account.Id,
                Platform = AppsFlyerRules.Platform,
                Ymd = day,
                Granularity = DayStates.Daily,
                SettlesAt = DaySettle.SettleAt(AppsFlyerRules.Platform, day, account.TimeZone),
                RunId = runId,
                RowsWritten = rows,
                DivergenceCode = partial is null ? null : "appsflyer_partial",
                DivergenceReason = partial,
            },
            DateTime.UtcNow);

    private static async Task FailAsync(
        SyncLedgerStore ledger,
        string accountId,
        IReadOnlyList<string> days,
        string message)
    {
        foreach (var day in days)
        {
            Console.Error.WriteLine($"[AppsFlyer] ⚠ Dia {day} falhou: {message}");
            try
            {
                await ledger.MarkFailedAsync(accountId, AppsFlyerRules.Platform, day, message, CancellationToken.None);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("[AppsFlyer] " + ex.Message);
            }
        }
    }
}
