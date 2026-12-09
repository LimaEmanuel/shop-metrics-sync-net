using Mkt.Sync.Adapters.Ecommerce.Uappi;
using Mkt.Sync.Core.Crypto;
using Mkt.Sync.Core.Ecommerce;
using Mkt.Sync.Core.Http;
using Mkt.Sync.Core.Integrity;
using Mkt.Sync.Persistence;
using Mkt.Sync.Persistence.Ecommerce;

namespace Mkt.Sync.Host.Uappi;

public static class UappiSyncCli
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
            Console.Error.WriteLine("Uso: dotnet run --project mkt-sync/src/Mkt.Sync.Host -- uappi --account ID --from YYYY-MM-DD --to YYYY-MM-DD");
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

        using var cancellation = SyncCli.ListenForCancel("Uappi");
        var cancellationToken = cancellation.Token;

        var env = DashboardEnvironment.LoadFrom(AppContext.BaseDirectory);
        var database = new SyncDatabase(env.GetValueOrDefault("DATABASE_URL"));
        var account = await new UappiAccountStore(database, new TokenProtector(env.GetValueOrDefault("ENCRYPTION_KEY")))
            .RequireAsync(accountId, cancellationToken);
        var store = new EcommerceOrderStore(database);
        var ledger = new SyncLedgerStore(database);
        var runId = DayEvidence.NewRunId();
        using var http = SyncHttp.Create(maxConnectionsPerServer: 32);
        await using var client = new UappiClient(
            http,
            account.ApiBase,
            account.ApiKey,
            account.SecretKey,
            UappiRules.AppToken(env.GetValueOrDefault("UAPPI_APP_TOKEN")));
        using var fetchGate = new SemaphoreSlim(UappiRules.DayConcurrency);
        using var persistGate = new SemaphoreSlim(1);
        var failedDays = 0;

        Console.WriteLine($"[Uappi] {account.Name} {days[0]} → {days[^1]} ({days.Count} dia(s), {account.TimeZone})");
        Console.WriteLine("[Uappi] Autenticar revoga o JWT anterior. O sync do Next da mesma loja pode tomar 401. O limite de 120 req/min da listagem é da loja e é compartilhado.");

        var tasks = days.Select(async ymd =>
        {
            await fetchGate.WaitAsync(cancellationToken);
            try
            {
                var bounds = AccountTime.DayBounds(account.TimeZone, ymd);
                try
                {
                    var fetched = await UappiOrderFetcher.FetchDayAsync(client, ymd, account.TimeZone, cancellationToken);
                    await persistGate.WaitAsync(cancellationToken);
                    try
                    {
                        var saved = fetched.Truncated
                            ? await store.PersistAsync(
                                account.Id, "uappi", account.TimeZone, account.LookbackMonths, fetched.Orders, Evidence(account, ymd, fetched.Orders.Count, fetched.Truncated ? "Listagem interrompida no teto de páginas" : null, runId), CancellationToken.None, syncCustomerHistory: false)
                            : await store.PersistAsync(
                                account.Id, "uappi", account.TimeZone, account.LookbackMonths, fetched.Orders, Evidence(account, ymd, fetched.Orders.Count, fetched.Truncated ? "Listagem interrompida no teto de páginas" : null, runId), CancellationToken.None, bounds.From, bounds.To, syncCustomerHistory: false);

                        Console.WriteLine($"[Uappi] ✓ {ymd}: {saved.Orders}/{fetched.ListedOrders} pedido(s), {saved.Items} item(ns), {fetched.SoldSkus} SKU(s)");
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
                    Console.Error.WriteLine($"[Uappi] ⚠ Dia {ymd} falhou: {ex.Message}");
                    try
                    {
                        await ledger.MarkFailedAsync(account.Id, "uappi", ymd, ex.Message, CancellationToken.None);
                    }
                    catch (Exception ledgerError)
                    {
                        Console.Error.WriteLine($"[Uappi] Ledger {ymd} não atualizado: {ledgerError.Message}");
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
        Console.WriteLine("[Uappi] Reconstruindo histórico de cliente...");
        await store.SyncCustomerHistoryAsync(account.Id, account.LookbackMonths, CancellationToken.None);

        if (cancellationToken.IsCancellationRequested)
        {
            Console.Error.WriteLine("[Uappi] Interrompido a pedido.");
            return 130;
        }

        Console.WriteLine(failedDays == 0
            ? $"[Uappi] Concluído: {days.Count} dia(s)."
            : $"[Uappi] Concluído com {failedDays} dia(s) em falha.");
        return failedDays == 0 ? 0 : 1;
    }

    private static DayEvidence Evidence(
        UappiAccount account,
        string ymd,
        int orders,
        string? partial,
        string runId)
        => DayEvidence.ForWrite(
            new DayWrite
            {
                AccountId = account.Id,
                Platform = "uappi",
                Ymd = ymd,
                Granularity = DayStates.Daily,
                SettlesAt = DaySettle.SettleAt("uappi", ymd, account.TimeZone),
                RunId = runId,
                RowsWritten = orders,
                DivergenceCode = partial is null ? null : "incomplete_listing",
                DivergenceReason = partial,
            },
            DateTime.UtcNow);
}
