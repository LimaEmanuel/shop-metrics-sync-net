using Mkt.Sync.Adapters.Ecommerce.Uoou;
using Mkt.Sync.Core.Crypto;
using Mkt.Sync.Core.Ecommerce;
using Mkt.Sync.Core.Http;
using Mkt.Sync.Core.Integrity;
using Mkt.Sync.Persistence;
using Mkt.Sync.Persistence.Ecommerce;

namespace Mkt.Sync.Host.Uoou;

public static class UoouSyncCli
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
            Console.Error.WriteLine("Uso: dotnet run --project mkt-sync/src/Mkt.Sync.Host -- uoou --account ID --from YYYY-MM-DD --to YYYY-MM-DD");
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

        using var cancellation = SyncCli.ListenForCancel("Uoou");
        var cancellationToken = cancellation.Token;

        var env = DashboardEnvironment.LoadFrom(AppContext.BaseDirectory);
        var database = new SyncDatabase(env.GetValueOrDefault("DATABASE_URL"));
        var account = await new UoouAccountStore(
                database,
                new TokenProtector(env.GetValueOrDefault("ENCRYPTION_KEY")),
                env.GetValueOrDefault("UOOU_API_BASE"))
            .RequireAsync(accountId, cancellationToken);
        var store = new EcommerceOrderStore(database);
        var ledger = new SyncLedgerStore(database);
        var runId = DayEvidence.NewRunId();
        using var http = SyncHttp.Create(maxConnectionsPerServer: 32);
        await using var client = new UoouClient(http, account.ApiBase, account.Token, account.ChannelCode);
        using var fetchGate = new SemaphoreSlim(UoouRules.DayConcurrency);
        using var persistGate = new SemaphoreSlim(1);
        var failedDays = 0;

        Console.WriteLine($"[Uoou] {account.Name} {days[0]} → {days[^1]} ({days.Count} dia(s), {account.TimeZone}, canal {account.ChannelCode})");
        Console.WriteLine(account.ExcludeExchangeCredit
            ? "[Uoou] Crédito de troca sai da receita deste dia."
            : "[Uoou] Crédito de troca permanece na receita deste dia.");
        Console.WriteLine("[Uoou] O limite de 3 req/s e 180 req/min é do token e é compartilhado com o sync do Next.");

        var tasks = days.Select(async ymd =>
        {
            await fetchGate.WaitAsync(cancellationToken);
            try
            {
                var bounds = AccountTime.DayBounds(account.TimeZone, ymd);
                try
                {
                    var fetched = await UoouOrderFetcher.FetchDayAsync(
                        client,
                        ymd,
                        account.TimeZone,
                        account.ChannelCode,
                        account.StoreUrl,
                        account.ExcludeExchangeCredit,
                        cancellationToken);
                    await persistGate.WaitAsync(cancellationToken);
                    try
                    {
                        var saved = fetched.Truncated
                            ? await store.PersistAsync(
                                account.Id, "uoou", account.TimeZone, account.LookbackMonths, fetched.Orders, Evidence(account, ymd, fetched.Orders.Count, fetched.Truncated ? "Listagem interrompida no teto de páginas" : null, runId), CancellationToken.None, syncCustomerHistory: false)
                            : await store.PersistAsync(
                                account.Id, "uoou", account.TimeZone, account.LookbackMonths, fetched.Orders, Evidence(account, ymd, fetched.Orders.Count, fetched.Truncated ? "Listagem interrompida no teto de páginas" : null, runId), CancellationToken.None, bounds.From, bounds.To, syncCustomerHistory: false);

                        Console.WriteLine($"[Uoou] ✓ {ymd}: {saved.Orders}/{fetched.ListedOrders} pedido(s), {saved.Items} item(ns), {fetched.SoldSkus} SKU(s)");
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
                    Console.Error.WriteLine($"[Uoou] ⚠ Dia {ymd} falhou: {ex.Message}");
                    try
                    {
                        await ledger.MarkFailedAsync(account.Id, "uoou", ymd, ex.Message, CancellationToken.None);
                    }
                    catch (Exception ledgerError)
                    {
                        Console.Error.WriteLine($"[Uoou] Ledger {ymd} não atualizado: {ledgerError.Message}");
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
        Console.WriteLine("[Uoou] Reconstruindo histórico de cliente...");
        await store.SyncCustomerHistoryAsync(account.Id, account.LookbackMonths, CancellationToken.None);

        if (cancellationToken.IsCancellationRequested)
        {
            Console.Error.WriteLine("[Uoou] Interrompido a pedido.");
            return 130;
        }

        Console.WriteLine(failedDays == 0
            ? $"[Uoou] Concluído: {days.Count} dia(s)."
            : $"[Uoou] Concluído com {failedDays} dia(s) em falha.");
        return failedDays == 0 ? 0 : 1;
    }

    private static DayEvidence Evidence(
        UoouAccount account,
        string ymd,
        int orders,
        string? partial,
        string runId)
        => DayEvidence.ForWrite(
            new DayWrite
            {
                AccountId = account.Id,
                Platform = "uoou",
                Ymd = ymd,
                Granularity = DayStates.Daily,
                SettlesAt = DaySettle.SettleAt("uoou", ymd, account.TimeZone),
                RunId = runId,
                RowsWritten = orders,
                DivergenceCode = partial is null ? null : "incomplete_listing",
                DivergenceReason = partial,
            },
            DateTime.UtcNow);
}
