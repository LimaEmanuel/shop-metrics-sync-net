using Mkt.Sync.Adapters.Ecommerce.Tray;
using Mkt.Sync.Core.Crypto;
using Mkt.Sync.Core.Ecommerce;
using Mkt.Sync.Core.Http;
using Mkt.Sync.Core.Integrity;
using Mkt.Sync.Persistence;
using Mkt.Sync.Persistence.Ecommerce;

namespace Mkt.Sync.Host.Tray;

public static class TraySyncCli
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
            Console.Error.WriteLine("Uso: dotnet run --project mkt-sync/src/Mkt.Sync.Host -- tray --account ID --from YYYY-MM-DD --to YYYY-MM-DD");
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

        using var cancellation = SyncCli.ListenForCancel("Tray");
        var cancellationToken = cancellation.Token;

        var env = DashboardEnvironment.LoadFrom(AppContext.BaseDirectory);
        var database = new SyncDatabase(env.GetValueOrDefault("DATABASE_URL"));
        var account = await new TrayAccountStore(database, new TokenProtector(env.GetValueOrDefault("ENCRYPTION_KEY")))
            .RequireAsync(accountId, cancellationToken);
        var block = TrayRules.CallBlock(account.AccessTokenExpiresAt, account.RefreshTokenExpiresAt, DateTime.UtcNow);
        if (block is not null)
        {
            Console.Error.WriteLine("[Tray] " + block);
            return 1;
        }

        var store = new EcommerceOrderStore(database);
        var ledger = new SyncLedgerStore(database);
        var runId = DayEvidence.NewRunId();
        using var http = SyncHttp.Create(maxConnectionsPerServer: 32);
        await using var client = new TrayClient(
            http,
            account.ApiAddress,
            account.AccessToken,
            account.AccessTokenExpiresAt,
            account.RefreshTokenExpiresAt);
        using var fetchGate = new SemaphoreSlim(TrayRules.DayConcurrency);
        using var persistGate = new SemaphoreSlim(1);
        var failedDays = 0;

        Console.WriteLine($"[Tray] {account.Name} {days[0]} → {days[^1]} ({days.Count} dia(s), {account.TimeZone}, {TrayRules.Hostname(account.ApiAddress)})");
        Console.WriteLine("[Tray] O access token não é renovado. O teto local é 150 req/min, abaixo dos 180 da loja e dos 10 mil por dia, e é compartilhado com o sync do Next.");

        var tasks = days.Select(async ymd =>
        {
            await fetchGate.WaitAsync(cancellationToken);
            try
            {
                var bounds = AccountTime.DayBounds(account.TimeZone, ymd);
                try
                {
                    var fetched = await TrayOrderFetcher.FetchDayAsync(
                        client,
                        ymd,
                        account.TimeZone,
                        account.ApiAddress,
                        cancellationToken);
                    await persistGate.WaitAsync(cancellationToken);
                    try
                    {
                        var partial = PartialMessage(fetched);
                        var evidence = Evidence(account, ymd, fetched.Orders.Count, partial, runId);
                        // A evidência e o ledger saem na mesma transação do pedido.
                        var saved = partial is null
                            ? await store.PersistAsync(
                                account.Id, "tray", account.TimeZone, account.LookbackMonths, fetched.Orders, evidence, CancellationToken.None, bounds.From, bounds.To, syncCustomerHistory: false)
                            : await store.PersistAsync(
                                account.Id, "tray", account.TimeZone, account.LookbackMonths, fetched.Orders, evidence, CancellationToken.None, syncCustomerHistory: false);
                        Console.WriteLine($"[Tray] ✓ {ymd}: {saved.Orders}/{fetched.ListedOrders} pedido(s), {saved.Items} item(ns), {fetched.SoldSkus} SKU(s)");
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
                    Console.Error.WriteLine($"[Tray] ⚠ Dia {ymd} falhou: {Safe(ex.Message)}");
                    try
                    {
                        await ledger.MarkFailedAsync(account.Id, "tray", ymd, Safe(ex.Message), CancellationToken.None);
                    }
                    catch (Exception ledgerError)
                    {
                        Console.Error.WriteLine($"[Tray] Ledger {ymd} não atualizado: {ledgerError.Message}");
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
        Console.WriteLine("[Tray] Reconstruindo histórico de cliente...");
        await store.SyncCustomerHistoryAsync(account.Id, account.LookbackMonths, CancellationToken.None);

        if (cancellationToken.IsCancellationRequested)
        {
            Console.Error.WriteLine("[Tray] Interrompido a pedido.");
            return 130;
        }

        Console.WriteLine(failedDays == 0
            ? $"[Tray] Concluído: {days.Count} dia(s)."
            : $"[Tray] Concluído com {failedDays} dia(s) em falha.");
        return failedDays == 0 ? 0 : 1;
    }

    private static string? PartialMessage(TrayDayFetch fetched)
    {
        if (!fetched.Truncated && fetched.FailedOrderIds.Count == 0)
            return null;

        var parts = new List<string>();
        if (fetched.Truncated)
            parts.Add("Listagem interrompida no teto de páginas");
        if (fetched.FailedOrderIds.Count > 0)
        {
            var ids = string.Join(", ", fetched.FailedOrderIds.Take(10));
            parts.Add(fetched.FailedOrderIds.Count + " pedido(s) sem detalhe: " + ids);
        }

        return string.Join("; ", parts);
    }

    private static string Safe(string message)
        => message.Contains("access_token", StringComparison.OrdinalIgnoreCase)
            ? "Falha ao consultar a Tray."
            : message;

    private static DayEvidence Evidence(
        TrayAccount account,
        string ymd,
        int orders,
        string? partial,
        string runId)
        => DayEvidence.ForWrite(
            new DayWrite
            {
                AccountId = account.Id,
                Platform = "tray",
                Ymd = ymd,
                Granularity = DayStates.Daily,
                SettlesAt = DaySettle.SettleAt("tray", ymd, account.TimeZone),
                RunId = runId,
                RowsWritten = orders,
                DivergenceCode = partial is null ? null : "incomplete_listing",
                DivergenceReason = partial,
            },
            DateTime.UtcNow);
}
