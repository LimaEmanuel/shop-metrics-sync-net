using System.Collections.Concurrent;
using Mkt.Sync.Adapters.Meta;
using Mkt.Sync.Core.Crypto;
using Mkt.Sync.Core.Ecommerce;
using Mkt.Sync.Core.Http;
using Mkt.Sync.Core.Integrity;
using Mkt.Sync.Core.Meta;
using Mkt.Sync.Persistence;
using Mkt.Sync.Persistence.Ecommerce;
using Mkt.Sync.Persistence.Meta;

namespace Mkt.Sync.Host.Meta;

public static class MetaSyncCli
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
            Console.Error.WriteLine("Uso: dotnet run --project mkt-sync/src/Mkt.Sync.Host -- meta --account ID --from YYYY-MM-DD --to YYYY-MM-DD [--granularity daily|hourly|both]");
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

        using var cancellation = SyncCli.ListenForCancel("Meta");
        var cancellationToken = cancellation.Token;
        var env = DashboardEnvironment.LoadFrom(AppContext.BaseDirectory);
        var database = new SyncDatabase(env.GetValueOrDefault("DATABASE_URL"));
        var account = await new MetaAccountStore(database, new TokenProtector(env.GetValueOrDefault("ENCRYPTION_KEY")))
            .RequireAsync(accountId, cancellationToken);
        var store = new MetaDayStore(database);
        var ledger = new SyncLedgerStore(database);
        using var http = SyncHttp.Create(maxConnectionsPerServer: 8);
        using var client = new MetaClient(http, account.AccessToken);
        var collector = new MetaCollector(client, account.AdAccountIds);
        using var persistGate = new SemaphoreSlim(1, 1);
        var adIds = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
        // Um id por execução: liga as fatias gravadas a esta coleta.
        var runId = DayEvidence.NewRunId();
        var failed = 0;
        var stopped = false;
        var creativesFailed = false;

        foreach (var mode in modes)
        {
            if (cancellationToken.IsCancellationRequested || stopped)
                break;

            Console.WriteLine($"[Meta] {account.Name} {days[0]} → {days[^1]} ({days.Count} dia(s), {account.AdAccountIds.Count} conta(s), {Label(mode)})");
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
                            if (!slice.ValidatedDays.Contains(day))
                                throw new MetaIncompleteException("O dia " + day + " não fechou.");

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

                            Console.WriteLine($"[Meta] ✓ {day} {Label(mode)}: {metrics.Count} métricas, {conversions.Count} conversões");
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

        if (!cancellationToken.IsCancellationRequested && !stopped && modes.Contains(MetaGranularity.Daily))
        {
            try
            {
                var creatives = await collector.CreativesAsync(adIds.Keys.ToArray(), cancellationToken);
                await store.MergeCreativesAsync(account.Id, creatives, CancellationToken.None);
                if (creatives.Count > 0)
                    Console.WriteLine($"[Meta] {creatives.Count} criativo(s) gravados.");
            }
            catch (Exception ex) when (ex is MetaCreativeException or MetaIncompleteException or MetaPermanentException or MetaVolumeException)
            {
                creativesFailed = true;
                Console.Error.WriteLine("[Meta] Criativos não fechados: " + ex.Message);
            }
            catch (MetaAuthException ex)
            {
                creativesFailed = true;
                stopped = true;
                Console.Error.WriteLine("[Meta] Criativos não fechados: " + ex.Message);
            }
            catch (MetaPermissionException ex)
            {
                creativesFailed = true;
                stopped = true;
                Console.Error.WriteLine("[Meta] Criativos não fechados: " + ex.Message);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
            }
        }

        if (!cancellationToken.IsCancellationRequested && !stopped)
            await store.RenameCampaignsAsync(account.Id, CancellationToken.None);

        if (cancellationToken.IsCancellationRequested)
        {
            Console.Error.WriteLine("[Meta] Interrompido a pedido.");
            return 130;
        }

        if (stopped)
            Console.Error.WriteLine("[Meta] A Meta recusou o acesso. O dia que não fechou não foi substituído.");

        if (failed == 0 && !stopped && !creativesFailed)
        {
            Console.WriteLine("[Meta] Concluído.");
            return 0;
        }

        if (creativesFailed && failed == 0 && !stopped)
            Console.Error.WriteLine("[Meta] Métricas gravadas. Criativos não fecharam.");
        else
            Console.Error.WriteLine(failed == 0
                ? "[Meta] Encerrado antes do fim do período."
                : $"[Meta] Concluído com {failed} dia(s) em falha.");
        return 1;
    }

    /// <summary>
    /// O controle que o <c>Assemble</c> já conferiu, agora gravado: o gasto que a
    /// conta de anúncio informa contra a soma das linhas de insight, com a mesma
    /// tolerância que decide se o dia fecha. O estado sai de
    /// <see cref="DayEvidence.ForWrite"/>, não de uma regra de calendário.
    /// </summary>
    private static DayEvidence Evidence(
        MetaAccount account,
        MetaGranularity mode,
        string day,
        int metrics,
        int conversions,
        DayControl? control,
        string runId)
        => DayEvidence.ForWrite(
            new DayWrite
            {
                AccountId = account.Id,
                Platform = MetaRules.Platform,
                Ymd = day,
                Granularity = Label(mode),
                SettlesAt = DaySettle.SettleAt(MetaRules.Platform, day, account.TimeZone),
                RunId = runId,
                RowsWritten = metrics,
                ConversionRowsWritten = conversions,
                Control = control,
            },
            DateTime.UtcNow);

    private static bool Modes(string value, out IReadOnlyList<MetaGranularity> modes)
    {
        switch (value.Trim().ToLowerInvariant())
        {
            case "daily":
                modes = [MetaGranularity.Daily];
                return true;
            case "hourly":
                modes = [MetaGranularity.Hourly];
                return true;
            case "both":
                modes = [MetaGranularity.Daily, MetaGranularity.Hourly];
                return true;
            default:
                modes = [];
                return false;
        }
    }

    private static string Label(MetaGranularity granularity)
        => granularity == MetaGranularity.Hourly ? "hourly" : "daily";

    private static async Task FailAsync(
        SyncLedgerStore ledger,
        string accountId,
        MetaGranularity granularity,
        IReadOnlyList<string> days,
        string message)
    {
        foreach (var day in days)
        {
            Console.Error.WriteLine($"[Meta] ⚠ Dia {day} falhou: {message}");
            if (granularity != MetaGranularity.Daily)
                continue;
            try
            {
                await ledger.MarkFailedAsync(accountId, MetaRules.Platform, day, message, CancellationToken.None);
            }
            catch (Exception error)
            {
                Console.Error.WriteLine($"[Meta] Ledger {day} não atualizado: {error.Message}");
            }
        }
    }
}
