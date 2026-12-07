using Mkt.Sync.Adapters.Merchant;
using Mkt.Sync.Adapters.Probes;
using Mkt.Sync.Core.Connections;
using Mkt.Sync.Core.Crypto;
using Mkt.Sync.Core.Ecommerce;
using Mkt.Sync.Core.Http;
using Mkt.Sync.Core.Merchant;
using Mkt.Sync.Persistence;
using Mkt.Sync.Persistence.Ecommerce;
using Mkt.Sync.Persistence.Merchant;

namespace Mkt.Sync.Host.Merchant;

public static class MerchantSyncCli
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
            Console.Error.WriteLine("Uso: dotnet run --project mkt-sync/src/Mkt.Sync.Host -- merchant --account ID --from YYYY-MM-DD --to YYYY-MM-DD");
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

        using var cancellation = SyncCli.ListenForCancel("Merchant");
        var cancellationToken = cancellation.Token;
        var env = DashboardEnvironment.LoadFrom(AppContext.BaseDirectory);
        var database = new SyncDatabase(env.GetValueOrDefault("DATABASE_URL"));
        var account = await new MerchantAccountStore(database, new TokenProtector(env.GetValueOrDefault("ENCRYPTION_KEY")))
            .RequireAsync(accountId, cancellationToken);
        var store = new MerchantDayStore(database);
        var ledger = new SyncLedgerStore(database);
        using var http = SyncHttp.Create(maxConnectionsPerServer: 32);
        using var client = new MerchantClient(http, Token(http, account), account.MerchantId);
        var collector = new MerchantCollector(client);
        using var persistGate = new SemaphoreSlim(1, 1);
        using var fetchWindow = new SemaphoreSlim(MerchantRules.BlockConcurrency, MerchantRules.BlockConcurrency);
        var failedDays = 0;
        var gcpStopped = 0;
        var gcpMessage = "GCP project is not registered with the merchant account.";

        Console.WriteLine($"[Merchant] {account.Name} {days[0]} → {days[^1]} ({days.Count} dia(s), merchant {account.MerchantId})");

        var chunks = MerchantRules.Blocks(days);
        var tasks = chunks.Select(async chunk =>
        {
            if (Volatile.Read(ref gcpStopped) == 1)
            {
                foreach (var day in chunk)
                    await FailAsync(ledger, account.Id, day, gcpMessage, () => Interlocked.Increment(ref failedDays));
                return;
            }

            await fetchWindow.WaitAsync(cancellationToken);
            IReadOnlyList<MerchantDayData> result;
            try
            {
                if (Volatile.Read(ref gcpStopped) == 1)
                {
                    foreach (var day in chunk)
                        await FailAsync(ledger, account.Id, day, gcpMessage, () => Interlocked.Increment(ref failedDays));
                    return;
                }

                result = await collector.CollectAsync(chunk, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (MerchantGcpNotRegisteredException ex)
            {
                gcpMessage = ex.Message;
                Interlocked.Exchange(ref gcpStopped, 1);
                foreach (var day in chunk)
                    await FailAsync(ledger, account.Id, day, gcpMessage, () => Interlocked.Increment(ref failedDays));
                return;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                foreach (var day in chunk)
                    await FailAsync(ledger, account.Id, day, ex.Message, () => Interlocked.Increment(ref failedDays));
                return;
            }
            finally
            {
                fetchWindow.Release();
            }

            foreach (var day in result)
            {
                await persistGate.WaitAsync(CancellationToken.None);
                try
                {
                    var saved = await store.ReplaceDayAsync(account.Id, day, CancellationToken.None);
                    await ledger.MarkStatusAsync(
                        account.Id,
                        MerchantRules.Platform,
                        day.Date,
                        MerchantRules.CompletionStatus(day.Date, DateTime.UtcNow),
                        CancellationToken.None);
                    Console.WriteLine($"[Merchant] ✓ {day.Date}: {saved.Totals} totais, {saved.Products} produtos");
                }
                catch (Exception ex)
                {
                    await FailAsync(ledger, account.Id, day.Date, ex.Message, () => Interlocked.Increment(ref failedDays));
                }
                finally
                {
                    persistGate.Release();
                }
            }
        });

        try
        {
            await Task.WhenAll(tasks);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }

        var snapshotFailed = false;
        if (!cancellationToken.IsCancellationRequested && Volatile.Read(ref gcpStopped) == 0)
        {
            try
            {
                var capturedDate = MerchantRules.Today(account.Timezone, DateTime.UtcNow);
                var snapshot = await collector.CollectSnapshotAsync(capturedDate, CancellationToken.None);
                await store.ReplaceSnapshotAsync(account.Id, account.MerchantId, snapshot, CancellationToken.None);
                Console.WriteLine($"[Merchant] Snapshot {capturedDate}: {snapshot.FeedHealth.Total} produtos no feed, {snapshot.Prices.Count} preços, {snapshot.BestSellers.Count} best sellers, {snapshot.FeedHealth.Issues.Count} issues");
            }
            catch (MerchantGcpNotRegisteredException ex)
            {
                snapshotFailed = true;
                Console.Error.WriteLine("[Merchant] ⚠ Snapshot: " + ex.Message);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                snapshotFailed = true;
                Console.Error.WriteLine("[Merchant] ⚠ Snapshot: " + ex.Message);
            }
        }

        if (cancellationToken.IsCancellationRequested)
        {
            Console.Error.WriteLine("[Merchant] Interrompido a pedido.");
            return 130;
        }

        Console.WriteLine(failedDays == 0 && !snapshotFailed
            ? $"[Merchant] Concluído: {days.Count} dia(s)."
            : $"[Merchant] Concluído com {failedDays} dia(s) em falha.");
        return failedDays == 0 && !snapshotFailed ? 0 : 1;
    }

    private static Func<bool, CancellationToken, Task<string>> Token(HttpClient http, MerchantAccount account)
    {
        var access = "";
        var issued = DateTime.MinValue;
        return async (force, cancellationToken) =>
        {
            if (!force && access.Length > 0 && DateTime.UtcNow - issued < MerchantRules.TokenLifetime)
                return access;

            access = await GoogleProbe.RefreshAsync(http, new ConnectionTarget
            {
                AccountId = account.Id,
                AccountName = account.Name,
                AccountStatus = "active",
                Platform = MerchantRules.Platform,
                Target = account.MerchantId,
                Fields = new Dictionary<string, string>
                {
                    ["clientId"] = account.ClientId,
                    ["clientSecret"] = account.ClientSecret,
                    ["refreshToken"] = account.RefreshToken,
                },
            }, cancellationToken);
            issued = DateTime.UtcNow;
            return access;
        };
    }

    private static async Task FailAsync(SyncLedgerStore ledger, string accountId, string day, string message, Action count)
    {
        count();
        Console.Error.WriteLine($"[Merchant] ⚠ Dia {day} falhou: {message}");
        try
        {
            await ledger.MarkFailedAsync(accountId, MerchantRules.Platform, day, message, CancellationToken.None);
        }
        catch (Exception ledgerError)
        {
            Console.Error.WriteLine($"[Merchant] Ledger {day} não atualizado: {ledgerError.Message}");
        }
    }
}
