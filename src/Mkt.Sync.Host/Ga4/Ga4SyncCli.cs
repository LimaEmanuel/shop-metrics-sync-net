using Mkt.Sync.Adapters.Ga4;
using Mkt.Sync.Adapters.Probes;
using Mkt.Sync.Core.Connections;
using Mkt.Sync.Core.Crypto;
using Mkt.Sync.Core.Ecommerce;
using Mkt.Sync.Core.Ga4;
using Mkt.Sync.Core.Http;
using Mkt.Sync.Core.Integrity;
using Mkt.Sync.Persistence;
using Mkt.Sync.Persistence.Ecommerce;
using Mkt.Sync.Persistence.Ga4;

namespace Mkt.Sync.Host.Ga4;

public static class Ga4SyncCli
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
            Console.Error.WriteLine("Uso: dotnet run --project mkt-sync/src/Mkt.Sync.Host -- ga4 --account ID --from YYYY-MM-DD --to YYYY-MM-DD");
            return 2;
        }

        IReadOnlyList<string> requested;
        try
        {
            requested = AccountTime.CalendarYmds(from, to);
        }
        catch (ArgumentException ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 2;
        }

        var days = Ga4Rules.ExcludeUtcToday(requested, DateOnly.FromDateTime(DateTime.UtcNow));
        if (days.Count == 0)
        {
            Console.WriteLine("[GA4] Nenhum dia fechado no período. O dia corrente em UTC não entra.");
            return 0;
        }

        using var cancellation = SyncCli.ListenForCancel("GA4");
        var cancellationToken = cancellation.Token;
        var env = DashboardEnvironment.LoadFrom(AppContext.BaseDirectory);
        var database = new SyncDatabase(env.GetValueOrDefault("DATABASE_URL"));
        var account = await new Ga4AccountStore(database, new TokenProtector(env.GetValueOrDefault("ENCRYPTION_KEY")))
            .RequireAsync(accountId, cancellationToken);
        var store = new Ga4DayStore(database);
        var ledger = new SyncLedgerStore(database);
        var runId = DayEvidence.NewRunId();
        using var http = SyncHttp.Create(maxConnectionsPerServer: 32);
        using var client = new Ga4DataClient(http, Token(http, account), account.PropertyId);
        var collector = new Ga4Collector(client);
        using var persistGate = new SemaphoreSlim(1);
        using var fetchWindow = new SemaphoreSlim(2);
        var failedDays = 0;

        Console.WriteLine($"[GA4] {account.Name} {days[0]} → {days[^1]} ({days.Count} dia(s), propriedade {account.PropertyId})");

        var chunks = Ga4Rules.ConsecutiveChunks(days, Ga4Rules.RangeDays);
        var tasks = chunks.Select(async chunk =>
        {
            await fetchWindow.WaitAsync(cancellationToken);
            Ga4ChunkResult result;
            try
            {
                result = await collector.CollectAsync(account.Scope, chunk, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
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

            foreach (var failure in result.Failures)
                await FailAsync(ledger, account.Id, failure.Date, failure.Message, () => Interlocked.Increment(ref failedDays));

            foreach (var day in result.Days)
            {
                await persistGate.WaitAsync(CancellationToken.None);
                try
                {
                    var saved = await store.ReplaceAsync(
                        account.Id,
                        day,
                        Evidence(account, day, runId),
                        CancellationToken.None);
                    Console.WriteLine($"[GA4] ✓ {day.Date}: {saved.Sources} origem, {saved.Events} eventos, {saved.Transactions} transações, {saved.Items} itens");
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

        if (cancellationToken.IsCancellationRequested)
        {
            Console.Error.WriteLine("[GA4] Interrompido a pedido.");
            return 130;
        }

        Console.WriteLine(failedDays == 0
            ? $"[GA4] Concluído: {days.Count} dia(s)."
            : $"[GA4] Concluído com {failedDays} dia(s) em falha.");
        return failedDays == 0 ? 0 : 1;
    }

    private static Func<bool, CancellationToken, Task<string>> Token(HttpClient http, Ga4Account account)
    {
        var access = "";
        var issued = DateTime.MinValue;
        return async (force, cancellationToken) =>
        {
            if (!force && access.Length > 0 && DateTime.UtcNow - issued < Ga4Rules.TokenLifetime)
                return access;

            access = await GoogleProbe.RefreshAsync(http, new ConnectionTarget
            {
                AccountId = account.Id,
                AccountName = account.Name,
                AccountStatus = "active",
                Platform = "ga4",
                Target = account.PropertyId,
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

    private static DayEvidence Evidence(Ga4Account account, Ga4DayData day, string runId)
        => DayEvidence.ForWrite(
            new DayWrite
            {
                AccountId = account.Id,
                Platform = Ga4Rules.Platform,
                Ymd = day.Date,
                Granularity = DayStates.Daily,
                SettlesAt = DaySettle.SettleAt(Ga4Rules.Platform, day.Date, account.TimeZone),
                RunId = runId,
                RowsWritten = day.Sources.Count + day.Events.Count,
                ConversionRowsWritten = day.Transactions.Count,
            },
            DateTime.UtcNow);

    private static async Task FailAsync(SyncLedgerStore ledger, string accountId, string day, string message, Action count)
    {
        count();
        Console.Error.WriteLine($"[GA4] ⚠ Dia {day} falhou: {message}");
        try
        {
            await ledger.MarkFailedAsync(accountId, "ga4", day, message, CancellationToken.None);
        }
        catch (Exception ledgerError)
        {
            Console.Error.WriteLine($"[GA4] Ledger {day} não atualizado: {ledgerError.Message}");
        }
    }
}
