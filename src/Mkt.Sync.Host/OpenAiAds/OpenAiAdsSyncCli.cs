using Mkt.Sync.Adapters.OpenAiAds;
using Mkt.Sync.Core.Crypto;
using Mkt.Sync.Core.Ecommerce;
using Mkt.Sync.Core.Http;
using Mkt.Sync.Core.Integrity;
using Mkt.Sync.Core.OpenAiAds;
using Mkt.Sync.Persistence;
using Mkt.Sync.Persistence.Ecommerce;
using Mkt.Sync.Persistence.OpenAiAds;

namespace Mkt.Sync.Host.OpenAiAds;

public static class OpenAiAdsSyncCli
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
            Console.Error.WriteLine("Uso: dotnet run --project mkt-sync/src/Mkt.Sync.Host -- openai-ads --account ID --from YYYY-MM-DD --to YYYY-MM-DD [--granularity daily|hourly|both]");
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

        using var cancellation = SyncCli.ListenForCancel("OpenAI Ads");
        var cancellationToken = cancellation.Token;
        var env = DashboardEnvironment.LoadFrom(AppContext.BaseDirectory);
        var database = new SyncDatabase(env.GetValueOrDefault("DATABASE_URL"));
        var account = await new OpenAiAdsAccountStore(database, new TokenProtector(env.GetValueOrDefault("ENCRYPTION_KEY")))
            .RequireAsync(accountId, cancellationToken);
        var store = new OpenAiAdsDayStore(database);
        var ledger = new SyncLedgerStore(database);
        var runId = DayEvidence.NewRunId();
        using var http = SyncHttp.Create(maxConnectionsPerServer: 8);
        using var client = new OpenAiAdsClient(http, account.ApiKey);
        var collector = new OpenAiAdsCollector(client, account.AdAccountId);
        using var persistGate = new SemaphoreSlim(1, 1);
        var failed = 0;
        var stopped = false;

        foreach (var mode in modes)
        {
            if (cancellationToken.IsCancellationRequested || stopped)
                break;

            Console.WriteLine($"[OpenAI Ads] {account.Name} {days[0]} → {days[^1]} ({days.Count} dia(s), {Label(mode)})");
            var result = await collector.RunAsync(
                mode,
                days,
                account.Currency,
                async (slice, block, _) =>
                {
                    await persistGate.WaitAsync(CancellationToken.None);
                    try
                    {
                        await store.UpsertEntitiesAsync(account.Id, slice.Entities, CancellationToken.None);
                        foreach (var day in block)
                        {
                            if (!slice.ValidatedDays.Contains(day))
                                throw new OpenAiAdsIncompleteException("O dia " + day + " não fechou.");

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
                            Console.WriteLine($"[OpenAI Ads] ✓ {day} {Label(mode)}: {metrics.Count} métricas, {conversions.Count} conversões");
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
            Console.Error.WriteLine("[OpenAI Ads] Interrompido a pedido.");
            return 130;
        }

        if (stopped)
            Console.Error.WriteLine("[OpenAI Ads] A OpenAI Ads recusou o acesso. O dia que não fechou não foi substituído.");

        if (failed == 0 && !stopped)
        {
            Console.WriteLine("[OpenAI Ads] Concluído.");
            return 0;
        }

        Console.Error.WriteLine(failed == 0
            ? "[OpenAI Ads] Encerrado antes do fim do período."
            : $"[OpenAI Ads] Concluído com {failed} dia(s) em falha.");
        return 1;
    }

    private static DayEvidence Evidence(
        OpenAiAdsAccount account,
        OpenAiAdsGranularity mode,
        string day,
        int metrics,
        int conversions,
        DayControl? control,
        string runId)
        => DayEvidence.ForWrite(
            new DayWrite
            {
                AccountId = account.Id,
                Platform = OpenAiAdsRules.Platform,
                Ymd = day,
                Granularity = Label(mode),
                SettlesAt = DaySettle.SettleAt(OpenAiAdsRules.Platform, day, account.ReportingTimeZone),
                RunId = runId,
                RowsWritten = metrics,
                ConversionRowsWritten = conversions,
                Control = control,
            },
            DateTime.UtcNow);

    private static bool Modes(string value, out IReadOnlyList<OpenAiAdsGranularity> modes)
    {
        switch (value.Trim().ToLowerInvariant())
        {
            case "daily":
                modes = [OpenAiAdsGranularity.Daily];
                return true;
            case "hourly":
                modes = [OpenAiAdsGranularity.Hourly];
                return true;
            case "both":
                modes = [OpenAiAdsGranularity.Daily, OpenAiAdsGranularity.Hourly];
                return true;
            default:
                modes = [];
                return false;
        }
    }

    private static string Label(OpenAiAdsGranularity granularity)
        => granularity == OpenAiAdsGranularity.Hourly ? "hourly" : "daily";

    private static async Task FailAsync(
        SyncLedgerStore ledger,
        string accountId,
        OpenAiAdsGranularity granularity,
        IReadOnlyList<string> days,
        string message)
    {
        foreach (var day in days)
        {
            Console.Error.WriteLine($"[OpenAI Ads] ⚠ Dia {day} falhou: {message}");
            if (granularity != OpenAiAdsGranularity.Daily)
                continue;
            try
            {
                await ledger.MarkFailedAsync(accountId, OpenAiAdsRules.Platform, day, message, CancellationToken.None);
            }
            catch (Exception error)
            {
                Console.Error.WriteLine($"[OpenAI Ads] Ledger {day} não atualizado: {error.Message}");
            }
        }
    }
}
