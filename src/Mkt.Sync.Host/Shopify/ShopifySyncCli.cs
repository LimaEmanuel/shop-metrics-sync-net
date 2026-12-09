using Mkt.Sync.Adapters.Ecommerce.Shopify;
using Mkt.Sync.Core.Crypto;
using Mkt.Sync.Core.Ecommerce;
using Mkt.Sync.Core.Http;
using Mkt.Sync.Core.Integrity;
using Mkt.Sync.Persistence;
using Mkt.Sync.Persistence.Ecommerce;

namespace Mkt.Sync.Host.Shopify;

public static class ShopifySyncCli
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
            Console.Error.WriteLine("Uso: dotnet run --project mkt-sync/src/Mkt.Sync.Host -- shopify --account ID --from YYYY-MM-DD --to YYYY-MM-DD");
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

        using var cancellation = SyncCli.ListenForCancel("Shopify");
        var cancellationToken = cancellation.Token;

        var env = DashboardEnvironment.LoadFrom(AppContext.BaseDirectory);
        var database = new SyncDatabase(env.GetValueOrDefault("DATABASE_URL"));
        var account = await new ShopifyAccountStore(database, new TokenProtector(env.GetValueOrDefault("ENCRYPTION_KEY")))
            .RequireAsync(accountId, cancellationToken);
        var store = new EcommerceOrderStore(database);
        var ledger = new SyncLedgerStore(database);
        var runId = DayEvidence.NewRunId();
        using var http = SyncHttp.Create(maxConnectionsPerServer: 32);
        var client = new ShopifyAdminClient(http, account.Domain, account.AccessToken);
        using var fetchGate = new SemaphoreSlim(4);
        using var persistGate = new SemaphoreSlim(1);
        var failedDays = 0;

        Console.WriteLine($"[Shopify] {account.Name} {days[0]} → {days[^1]} ({days.Count} dia(s), {account.TimeZone})");

        var tasks = days.Select(async ymd =>
        {
            await fetchGate.WaitAsync(cancellationToken);
            try
            {
                var bounds = AccountTime.DayBounds(account.TimeZone, ymd);
                try
                {
                    var fetched = await ShopifyOrderFetcher.FetchDayAsync(client, bounds.From, bounds.To, cancellationToken);
                    await persistGate.WaitAsync(cancellationToken);
                    try
                    {
                        var saved = await store.PersistAsync(
                            account.Id, "shopify", account.TimeZone, account.LookbackMonths, fetched.Orders, Evidence(account, ymd, fetched.Orders.Count, fetched.Truncated ? "Listagem interrompida no teto de páginas" : null, runId), CancellationToken.None, syncCustomerHistory: false);

                        Console.WriteLine($"[Shopify] ✓ {ymd}: {saved.Orders}/{fetched.ListedOrders} pedido(s), {saved.Items} item(ns), {fetched.SoldSkus} SKU(s)");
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
                    Console.Error.WriteLine($"[Shopify] ⚠ Dia {ymd} falhou: {ex.Message}");
                    try
                    {
                        await ledger.MarkFailedAsync(account.Id, "shopify", ymd, ex.Message, CancellationToken.None);
                    }
                    catch (Exception ledgerError)
                    {
                        Console.Error.WriteLine($"[Shopify] Ledger {ymd} não atualizado: {ledgerError.Message}");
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
        Console.WriteLine("[Shopify] Reconstruindo histórico de cliente...");
        await store.SyncCustomerHistoryAsync(account.Id, account.LookbackMonths, CancellationToken.None);

        if (cancellationToken.IsCancellationRequested)
        {
            Console.Error.WriteLine("[Shopify] Interrompido a pedido.");
            return 130;
        }

        Console.WriteLine(failedDays == 0
            ? $"[Shopify] Concluído: {days.Count} dia(s)."
            : $"[Shopify] Concluído com {failedDays} dia(s) em falha.");
        return failedDays == 0 ? 0 : 1;
    }

    private static DayEvidence Evidence(
        ShopifyAccount account,
        string ymd,
        int orders,
        string? partial,
        string runId)
        => DayEvidence.ForWrite(
            new DayWrite
            {
                AccountId = account.Id,
                Platform = "shopify",
                Ymd = ymd,
                Granularity = DayStates.Daily,
                SettlesAt = DaySettle.SettleAt("shopify", ymd, account.TimeZone),
                RunId = runId,
                RowsWritten = orders,
                DivergenceCode = partial is null ? null : "incomplete_listing",
                DivergenceReason = partial,
            },
            DateTime.UtcNow);
}
