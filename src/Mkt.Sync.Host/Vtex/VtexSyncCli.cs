using Mkt.Sync.Adapters.Ecommerce.Vtex;
using Mkt.Sync.Core.Ecommerce;
using Mkt.Sync.Core.Http;
using Mkt.Sync.Core.Integrity;
using Mkt.Sync.Persistence;
using Mkt.Sync.Persistence.Ecommerce;

namespace Mkt.Sync.Host.Vtex;

public static class VtexSyncCli
{
    public static async Task<int> RunAsync(string[] args)
    {
        string? accountId = null;
        string? from = null;
        string? to = null;
        for (var i = 1; i < args.Length; i++)
        {
            if (args[i] == "--account" && i + 1 < args.Length)
                accountId = args[++i];
            else if (args[i] == "--from" && i + 1 < args.Length)
                from = args[++i];
            else if (args[i] == "--to" && i + 1 < args.Length)
                to = args[++i];
        }

        if (string.IsNullOrWhiteSpace(accountId) || string.IsNullOrWhiteSpace(from) || string.IsNullOrWhiteSpace(to))
        {
            Console.Error.WriteLine("Uso: dotnet run --project mkt-sync/src/Mkt.Sync.Host -- vtex --account ID --from YYYY-MM-DD --to YYYY-MM-DD");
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

        using var cancellation = SyncCli.ListenForCancel("VTEX");
        var cancellationToken = cancellation.Token;

        var env = DashboardEnvironment.LoadFrom(AppContext.BaseDirectory);
        var database = new SyncDatabase(env.GetValueOrDefault("DATABASE_URL"));
        var account = await new VtexAccountStore(database).RequireAsync(accountId, cancellationToken);
        var store = new EcommerceOrderStore(database);
        var ledger = new SyncLedgerStore(database);
        var runId = DayEvidence.NewRunId();
        using var http = SyncHttp.Create(maxConnectionsPerServer: 512);
        var transport = new VtexHttpTransport(http, VtexEndpoints.BaseUrl(account.AccountName, account.Environment), account.AppKey, account.AppToken);
        var channels = await VtexOrderFetcher.LoadSalesChannelsAsync(transport, cancellationToken);
        var skuCache = new VtexSkuCache();
        var linkCache = new VtexProductLinkCache();
        using var fetchGate = new SemaphoreSlim(8);
        using var persistGate = new SemaphoreSlim(1);
        var failedDays = 0;

        Console.WriteLine($"[VTEX] {account.Name} {days[0]} → {days[^1]} ({days.Count} dia(s), {account.TimeZone})");

        var tasks = days.Select(async ymd =>
        {
            await fetchGate.WaitAsync(cancellationToken);
            try
            {
                var bounds = AccountTime.DayBounds(account.TimeZone, ymd);
                try
                {
                    var fetched = await VtexOrderFetcher.FetchDayAsync(
                        transport, bounds.From, bounds.To, account.Hostname, skuCache, linkCache, channels, cancellationToken);
                    var identified = await VtexIdentity.ApplyAsync(
                        fetched.Orders,
                        account.Hostname,
                        (docs, token) => store.LoadKnownDocumentsAsync(account.Id, docs, token),
                        transport,
                        cancellationToken);

                    await persistGate.WaitAsync(cancellationToken);
                    try
                    {
                        var reasons = new List<string>();
                        if (fetched.FailedOrderIds.Count > 0)
                        {
                            var preview = string.Join(", ", fetched.FailedOrderIds.Take(10));
                            reasons.Add($"{fetched.FailedOrderIds.Count} pedido(s) sem detalhe: {preview}");
                        }

                        // Janela indivisível deixa pedidos para trás. Antes o dia era
                        // marcado como sucesso mesmo assim.
                        if (fetched.Truncation is { } truncation)
                            reasons.Add(truncation);

                        // A evidência e o ledger saem na mesma transação do pedido.
                        var saved = await store.PersistAsync(
                            account.Id,
                            "vtex",
                            account.TimeZone,
                            account.LookbackMonths,
                            identified,
                            Evidence(account, ymd, identified.Count, reasons, runId),
                            CancellationToken.None,
                            syncCustomerHistory: false);

                        Console.WriteLine($"[VTEX] ✓ {ymd}: {saved.Orders}/{fetched.ListedOrders} pedido(s), {saved.Items} item(ns), {fetched.SoldSkus} SKU(s)");
                    }
                    finally
                    {
                        persistGate.Release();
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    Interlocked.Increment(ref failedDays);
                }
                catch (Exception ex)
                {
                    Interlocked.Increment(ref failedDays);
                    Console.Error.WriteLine($"[VTEX] ⚠ Dia {ymd} falhou: {ex.Message}");
                    try
                    {
                        await ledger.MarkFailedAsync(account.Id, "vtex", ymd, ex.Message, CancellationToken.None);
                    }
                    catch (Exception ledgerError)
                    {
                        Console.Error.WriteLine($"[VTEX] Ledger {ymd} não atualizado: {ledgerError.Message}");
                    }
                }
            }
            finally
            {
                fetchGate.Release();
            }
        });

        try
        {
            await Task.WhenAll(tasks);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }

        // Escopo de conta, não de dia: roda uma vez, no fim, em vez de uma vez
        // por dia atrás do gate de escrita. É idempotente, então um run
        // interrompido é corrigido pelo seguinte.
        Console.WriteLine("[VTEX] Reconstruindo histórico de cliente...");
        await store.SyncCustomerHistoryAsync(account.Id, account.LookbackMonths, CancellationToken.None);

        if (cancellationToken.IsCancellationRequested)
        {
            Console.Error.WriteLine("[VTEX] Interrompido a pedido.");
            return 130;
        }

        Console.WriteLine(failedDays == 0
            ? $"[VTEX] Concluído: {days.Count} dia(s)."
            : $"[VTEX] Concluído com {failedDays} dia(s) em falha.");
        return failedDays == 0 ? 0 : 1;
    }

    private static DayEvidence Evidence(
        VtexAccount account,
        string ymd,
        int orders,
        IReadOnlyList<string> reasons,
        string runId)
        => DayEvidence.ForWrite(
            new DayWrite
            {
                AccountId = account.Id,
                Platform = "vtex",
                Ymd = ymd,
                Granularity = DayStates.Daily,
                SettlesAt = DaySettle.SettleAt("vtex", ymd, account.TimeZone),
                RunId = runId,
                RowsWritten = orders,
                DivergenceCode = reasons.Count == 0 ? null : "vtex_incomplete_day",
                DivergenceReason = reasons.Count == 0 ? null : string.Join(" | ", reasons),
            },
            DateTime.UtcNow);
}
