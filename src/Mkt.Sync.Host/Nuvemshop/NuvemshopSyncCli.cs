using Mkt.Sync.Adapters.Ecommerce.Nuvemshop;
using Mkt.Sync.Core.Crypto;
using Mkt.Sync.Core.Ecommerce;
using Mkt.Sync.Core.Http;
using Mkt.Sync.Core.Integrity;
using Mkt.Sync.Persistence;
using Mkt.Sync.Persistence.Ecommerce;

namespace Mkt.Sync.Host.Nuvemshop;

public static class NuvemshopSyncCli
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
            Console.Error.WriteLine("Uso: dotnet run --project mkt-sync/src/Mkt.Sync.Host -- nuvemshop --account ID --from YYYY-MM-DD --to YYYY-MM-DD");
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

        using var cancellation = SyncCli.ListenForCancel("Nuvemshop");
        var cancellationToken = cancellation.Token;

        var env = DashboardEnvironment.LoadFrom(AppContext.BaseDirectory);
        var database = new SyncDatabase(env.GetValueOrDefault("DATABASE_URL"));
        var account = await new NuvemshopAccountStore(
                database,
                new TokenProtector(env.GetValueOrDefault("ENCRYPTION_KEY")),
                env.GetValueOrDefault("NUVEMSHOP_API_BASE"),
                env.GetValueOrDefault("NUVEMSHOP_USER_AGENT"))
            .RequireAsync(accountId, cancellationToken);
        var store = new EcommerceOrderStore(database);
        var ledger = new SyncLedgerStore(database);
        var runId = DayEvidence.NewRunId();
        using var http = SyncHttp.Create(maxConnectionsPerServer: 32);
        await using var client = new NuvemshopClient(http, account.ApiBase, account.AccessToken, account.UserAgent);
        using var fetchGate = new SemaphoreSlim(NuvemshopRules.DayConcurrency);
        using var persistGate = new SemaphoreSlim(1);
        var failedDays = 0;

        Console.WriteLine($"[Nuvemshop] {account.Name} {days[0]} → {days[^1]} ({days.Count} dia(s), {account.TimeZone}, loja {account.StoreId})");
        Console.WriteLine("[Nuvemshop] O token não rotaciona. O balde de 40 requisições, com recarga de 2/s, é da loja e é compartilhado com o sync do Next.");
        Console.WriteLine("[Nuvemshop] A listagem não apaga o dia: pedido que sumiu da API permanece no banco local.");

        var tasks = days.Select(async ymd =>
        {
            await fetchGate.WaitAsync(cancellationToken);
            try
            {
                try
                {
                    var fetched = await NuvemshopOrderFetcher.FetchDayAsync(
                        client,
                        ymd,
                        account.TimeZone,
                        preferredLanguage: null,
                        cancellationToken);
                    await persistGate.WaitAsync(cancellationToken);
                    try
                    {
                        var saved = await store.PersistAsync(
                            account.Id,
                            "nuvemshop",
                            account.TimeZone,
                            account.LookbackMonths,
                            fetched.Orders,
                            Evidence(account, ymd, fetched.Orders.Count, fetched.Truncated ? "Listagem interrompida no teto de páginas" : null, runId),
                            CancellationToken.None, syncCustomerHistory: false);

                        Console.WriteLine($"[Nuvemshop] ✓ {ymd}: {saved.Orders}/{fetched.ListedOrders} pedido(s), {saved.Items} item(ns), {fetched.SoldSkus} SKU(s)");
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
                    Console.Error.WriteLine($"[Nuvemshop] ⚠ Dia {ymd} falhou: {ex.Message}");
                    try
                    {
                        await ledger.MarkFailedAsync(account.Id, "nuvemshop", ymd, ex.Message, CancellationToken.None);
                    }
                    catch (Exception ledgerError)
                    {
                        Console.Error.WriteLine($"[Nuvemshop] Ledger {ymd} não atualizado: {ledgerError.Message}");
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
        Console.WriteLine("[Nuvemshop] Reconstruindo histórico de cliente...");
        await store.SyncCustomerHistoryAsync(account.Id, account.LookbackMonths, CancellationToken.None);

        if (cancellationToken.IsCancellationRequested)
        {
            Console.Error.WriteLine("[Nuvemshop] Interrompido a pedido.");
            return 130;
        }

        Console.WriteLine(failedDays == 0
            ? $"[Nuvemshop] Concluído: {days.Count} dia(s)."
            : $"[Nuvemshop] Concluído com {failedDays} dia(s) em falha.");
        return failedDays == 0 ? 0 : 1;
    }

    private static DayEvidence Evidence(
        NuvemshopAccount account,
        string ymd,
        int orders,
        string? partial,
        string runId)
        => DayEvidence.ForWrite(
            new DayWrite
            {
                AccountId = account.Id,
                Platform = "nuvemshop",
                Ymd = ymd,
                Granularity = DayStates.Daily,
                SettlesAt = DaySettle.SettleAt("nuvemshop", ymd, account.TimeZone),
                RunId = runId,
                RowsWritten = orders,
                DivergenceCode = partial is null ? null : "incomplete_listing",
                DivergenceReason = partial,
            },
            DateTime.UtcNow);
}
