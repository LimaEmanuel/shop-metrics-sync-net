using Mkt.Sync.Core.Ga4;
using Mkt.Sync.Core.Integrity;
using Mkt.Sync.Persistence.Ecommerce;
using Mkt.Sync.Persistence.Integrity;
using MySqlConnector;

namespace Mkt.Sync.Persistence.Ga4;

public readonly record struct Ga4Persisted(int Sources, int Events, int Transactions, int Items);

public sealed class Ga4DayStore
{
    private readonly SyncDatabase _database;
    private readonly DayEvidenceStore _evidence;
    private readonly SyncLedgerStore _ledger;

    public Ga4DayStore(SyncDatabase database)
    {
        _database = database;
        _evidence = new DayEvidenceStore(database);
        _ledger = new SyncLedgerStore(database);
    }

    public async Task<Ga4Persisted> ReplaceAsync(
        string accountId,
        Ga4DayData day,
        DayEvidence evidence,
        CancellationToken cancellationToken)
    {
        RequireMatch(evidence, accountId, day.Date);
        var sources = day.Sources.ToArray();
        var events = day.Events.ToArray();
        var transactions = day.Transactions.ToArray();
        var items = day.Items.ToArray();

        await Sql.RetryAsync(async () =>
        {
            await using var connection = await _database.OpenWriteAsync(cancellationToken);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            await DeleteAsync(connection, transaction, accountId, day.Date, cancellationToken);
            await InsertSourcesAsync(connection, transaction, accountId, day.Date, sources, cancellationToken);
            await InsertEventsAsync(connection, transaction, accountId, day.Date, events, cancellationToken);
            await InsertTransactionsAsync(connection, transaction, accountId, day.Date, transactions, cancellationToken);
            await InsertItemsAsync(connection, transaction, accountId, day.Date, items, cancellationToken);
            await _evidence.UpsertInTransactionAsync(connection, transaction, evidence, cancellationToken);
            await _ledger.ProjectInTransactionAsync(connection, transaction, evidence, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }, cancellationToken);

        return new Ga4Persisted(sources.Length, events.Length, transactions.Length, items.Length);
    }

    /// <summary>A evidência tem de ser a deste dia; trocá-la gravaria um dia sob o estado de outro.</summary>
    private static void RequireMatch(DayEvidence evidence, string accountId, string day)
    {
        if (evidence.AccountId != accountId
            || evidence.Platform != Ga4Rules.Platform
            || evidence.Ymd != day
            || evidence.Granularity != DayStates.Daily)
        {
            throw new ArgumentException("A evidência não é deste dia.", nameof(evidence));
        }
    }

    private static async Task DeleteAsync(
        MySqlConnection connection,
        MySqlTransaction transaction,
        string accountId,
        string day,
        CancellationToken cancellationToken)
    {
        foreach (var sql in new[]
        {
            "DELETE FROM ga4_source_metrics WHERE account_id = @p0 AND granularity = 'daily' AND date = @p1",
            "DELETE FROM ga4_event_metrics WHERE account_id = @p0 AND granularity = 'daily' AND date = @p1",
            "DELETE FROM ga4_transactions WHERE account_id = @p0 AND date = @p1",
            "DELETE FROM ga4_transaction_items WHERE account_id = @p0 AND date = @p1",
            // Cache materializado de src/lib/product-study-ga4.ts: sem apagá-lo,
            // regravar o dia deixa o estudo de produto preso nos números velhos.
            "DELETE FROM ga4_product_event_daily WHERE account_id = @p0 AND date = @p1",
        })
        {
            await Sql.ExecAsync(connection, transaction, sql, [accountId, day], cancellationToken);
        }
    }

    private static async Task InsertSourcesAsync(
        MySqlConnection connection,
        MySqlTransaction transaction,
        string accountId,
        string day,
        IReadOnlyList<Ga4SourceRow> rows,
        CancellationToken cancellationToken)
    {
        await InsertAsync(connection, transaction, rows, 13, (row, args) =>
        {
            args.Add(Guid.NewGuid().ToString("N"));
            args.Add(accountId);
            args.Add("daily");
            args.Add(day);
            args.Add(Ga4Rules.DailyHour);
            args.Add(Ga4Rules.Fit(row.StreamId, 100, "streamId", day));
            args.Add(Ga4Rules.Fit(row.StreamName, 191, "streamName", day));
            args.Add(Ga4Rules.Fit(row.Source, 191, "source", day));
            args.Add(Ga4Rules.Fit(row.Medium, 191, "medium", day));
            args.Add(Ga4Rules.Fit(row.SourceMedium, 255, "sourceMedium", day));
            args.Add(row.Sessions);
            args.Add(row.EngagedSessions);
            args.Add(row.TotalUsers);
        },
        """
        INSERT INTO ga4_source_metrics
          (id, account_id, granularity, date, hour, stream_id, stream_name, source, medium,
           source_medium, sessions, engaged_sessions, total_users, created_at, updated_at)
        VALUES
        """,
        cancellationToken);
    }

    private static async Task InsertEventsAsync(
        MySqlConnection connection,
        MySqlTransaction transaction,
        string accountId,
        string day,
        IReadOnlyList<Ga4EventRow> rows,
        CancellationToken cancellationToken)
    {
        await InsertAsync(connection, transaction, rows, 12, (row, args) =>
        {
            args.Add(Guid.NewGuid().ToString("N"));
            args.Add(accountId);
            args.Add("daily");
            args.Add(day);
            args.Add(Ga4Rules.DailyHour);
            args.Add(Ga4Rules.Fit(row.StreamId, 100, "streamId", day));
            args.Add(Ga4Rules.Fit(row.StreamName, 191, "streamName", day));
            args.Add(Ga4Rules.Fit(row.Source, 191, "source", day));
            args.Add(Ga4Rules.Fit(row.Medium, 191, "medium", day));
            args.Add(Ga4Rules.Fit(row.SourceMedium, 255, "sourceMedium", day));
            args.Add(Ga4Rules.Fit(row.EventName, 191, "eventName", day));
            args.Add(row.EventCount);
        },
        """
        INSERT INTO ga4_event_metrics
          (id, account_id, granularity, date, hour, stream_id, stream_name, source, medium,
           source_medium, event_name, event_count, created_at, updated_at)
        VALUES
        """,
        cancellationToken);
    }

    private static async Task InsertTransactionsAsync(
        MySqlConnection connection,
        MySqlTransaction transaction,
        string accountId,
        string day,
        IReadOnlyList<Ga4TransactionRow> rows,
        CancellationToken cancellationToken)
    {
        await InsertAsync(connection, transaction, rows, 11, (row, args) =>
        {
            args.Add(Guid.NewGuid().ToString("N"));
            args.Add(accountId);
            args.Add(day);
            args.Add(Ga4Rules.Fit(row.StreamId, 100, "streamId", day));
            args.Add(Ga4Rules.Fit(row.StreamName, 191, "streamName", day));
            args.Add(Ga4Rules.Fit(row.Source, 191, "source", day));
            args.Add(Ga4Rules.Fit(row.Medium, 191, "medium", day));
            args.Add(Ga4Rules.Fit(row.SourceMedium, 255, "sourceMedium", day));
            args.Add(Ga4Rules.Fit(row.Campaign, 191, "campaign", day));
            args.Add(Ga4Rules.Fit(row.TransactionId, 191, "transactionId", day));
            args.Add(Sql.Money(row.PurchaseRevenue));
        },
        """
        INSERT INTO ga4_transactions
          (id, account_id, date, stream_id, stream_name, source, medium, source_medium,
           campaign, transaction_id, purchase_revenue, created_at, updated_at)
        VALUES
        """,
        cancellationToken);
    }

    private static async Task InsertItemsAsync(
        MySqlConnection connection,
        MySqlTransaction transaction,
        string accountId,
        string day,
        IReadOnlyList<Ga4ItemRow> rows,
        CancellationToken cancellationToken)
    {
        await InsertAsync(connection, transaction, rows, 6, (row, args) =>
        {
            args.Add(Guid.NewGuid().ToString("N"));
            args.Add(accountId);
            args.Add(day);
            args.Add(Ga4Rules.Fit(row.StreamId, 100, "streamId", day));
            args.Add(Ga4Rules.Fit(row.TransactionId, 191, "transactionId", day));
            args.Add(Ga4Rules.Fit(row.ItemId, 191, "itemId", day));
        },
        """
        INSERT INTO ga4_transaction_items
          (id, account_id, date, stream_id, transaction_id, item_id, created_at, updated_at)
        VALUES
        """,
        cancellationToken);
    }

    private static async Task InsertAsync<T>(
        MySqlConnection connection,
        MySqlTransaction transaction,
        IReadOnlyList<T> rows,
        int width,
        Action<T, List<object?>> fill,
        string insertSql,
        CancellationToken cancellationToken)
    {
        for (var offset = 0; offset < rows.Count; offset += Ga4Rules.InsertChunk)
        {
            var count = Math.Min(Ga4Rules.InsertChunk, rows.Count - offset);
            var args = new List<object?>(count * width);
            var groups = new string[count];
            for (var index = 0; index < count; index++)
            {
                var start = args.Count;
                fill(rows[offset + index], args);
                groups[index] = "(" + Sql.InClause(start, width) + ", UTC_TIMESTAMP(3), UTC_TIMESTAMP(3))";
            }

            await Sql.ExecAsync(
                connection,
                transaction,
                insertSql + string.Join(", ", groups),
                args,
                cancellationToken);
        }
    }
}
