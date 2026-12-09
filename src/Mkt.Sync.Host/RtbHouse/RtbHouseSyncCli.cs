using Mkt.Sync.Adapters.RtbHouse;
using Mkt.Sync.Core.Crypto;
using Mkt.Sync.Core.Ecommerce;
using Mkt.Sync.Core.Http;
using Mkt.Sync.Core.Integrity;
using Mkt.Sync.Core.RtbHouse;
using Mkt.Sync.Persistence;
using Mkt.Sync.Persistence.Ecommerce;
using Mkt.Sync.Persistence.RtbHouse;

namespace Mkt.Sync.Host.RtbHouse;

public static class RtbHouseSyncCli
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
            Console.Error.WriteLine("Uso: dotnet run --project mkt-sync/src/Mkt.Sync.Host -- rtb-house --account ID --from YYYY-MM-DD --to YYYY-MM-DD [--granularity daily|hourly|both]");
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

        using var cancellation = SyncCli.ListenForCancel("RTB House");
        var cancellationToken = cancellation.Token;
        var env = DashboardEnvironment.LoadFrom(AppContext.BaseDirectory);
        var database = new SyncDatabase(env.GetValueOrDefault("DATABASE_URL"));
        var account = await new RtbHouseAccountStore(database, new TokenProtector(env.GetValueOrDefault("ENCRYPTION_KEY")))
            .RequireAsync(accountId, cancellationToken);
        var store = new RtbHouseDayStore(database);
        var ledger = new SyncLedgerStore(database);
        var runId = DayEvidence.NewRunId();
        using var http = SyncHttp.Create(maxConnectionsPerServer: 4);
        using var client = new RtbHouseClient(http, account.Email, account.Password);
        var collector = new RtbHouseCollector(client, account.Advertisers);
        using var persistGate = new SemaphoreSlim(1, 1);
        var failed = 0;
        var stopped = false;

        foreach (var mode in modes)
        {
            if (cancellationToken.IsCancellationRequested || stopped)
                break;

            Console.WriteLine($"[RTB House] {account.Name} {days[0]} → {days[^1]} ({days.Count} dia(s), {Label(mode)})");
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
                                throw new RtbHouseIncompleteException("O dia " + day + " não fechou.");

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
                            Console.WriteLine($"[RTB House] ✓ {day} {Label(mode)}: {metrics.Count} métricas, {conversions.Count} conversões");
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
            Console.Error.WriteLine("[RTB House] Interrompido a pedido.");
            return 130;
        }

        if (stopped)
            Console.Error.WriteLine("[RTB House] A RTB House recusou o acesso ou a moeda. O dia que não fechou não foi substituído.");

        if (failed == 0 && !stopped)
        {
            Console.WriteLine("[RTB House] Concluído.");
            return 0;
        }

        Console.Error.WriteLine(failed == 0
            ? "[RTB House] Encerrado antes do fim do período."
            : $"[RTB House] Concluído com {failed} dia(s) em falha.");
        return 1;
    }

    private static DayEvidence Evidence(
        RtbHouseAccount account,
        RtbHouseGranularity mode,
        string day,
        int metrics,
        int conversions,
        DayControl? control,
        string runId)
        => DayEvidence.ForWrite(
            new DayWrite
            {
                AccountId = account.Id,
                Platform = RtbHouseRules.Platform,
                Ymd = day,
                Granularity = Label(mode),
                SettlesAt = DaySettle.SettleAt(RtbHouseRules.Platform, day, account.TimeZone),
                RunId = runId,
                RowsWritten = metrics,
                ConversionRowsWritten = conversions,
                Control = control,
            },
            DateTime.UtcNow);

    private static bool Modes(string value, out IReadOnlyList<RtbHouseGranularity> modes)
    {
        switch (value.Trim().ToLowerInvariant())
        {
            case "daily":
                modes = [RtbHouseGranularity.Daily];
                return true;
            case "hourly":
                modes = [RtbHouseGranularity.Hourly];
                return true;
            case "both":
                modes = [RtbHouseGranularity.Daily, RtbHouseGranularity.Hourly];
                return true;
            default:
                modes = [];
                return false;
        }
    }

    private static string Label(RtbHouseGranularity granularity)
        => granularity == RtbHouseGranularity.Hourly ? "hourly" : "daily";

    private static async Task FailAsync(
        SyncLedgerStore ledger,
        string accountId,
        RtbHouseGranularity granularity,
        IReadOnlyList<string> days,
        string message)
    {
        foreach (var day in days)
        {
            Console.Error.WriteLine($"[RTB House] ⚠ Dia {day} falhou: {message}");
            if (granularity != RtbHouseGranularity.Daily)
                continue;
            try
            {
                await ledger.MarkFailedAsync(accountId, RtbHouseRules.Platform, day, message, CancellationToken.None);
            }
            catch (Exception error)
            {
                Console.Error.WriteLine($"[RTB House] Ledger {day} não atualizado: {error.Message}");
            }
        }
    }
}
