using Mkt.Sync.Core.Ecommerce;

namespace Mkt.Sync.Persistence.Ecommerce;

public sealed class SyncLedgerStore
{
    private readonly SyncDatabase _database;

    public SyncLedgerStore(SyncDatabase database)
    {
        _database = database;
    }

    public Task MarkSucceededAsync(string accountId, string platform, string ymd, DateTime nowUtc, CancellationToken cancellationToken)
    {
        var status = AccountTime.VtexCompletionStatus(ymd, nowUtc);
        return UpsertAsync(accountId, platform, ymd, status, null, clearError: true, cancellationToken);
    }

    /// <summary>
    /// Grava o status já resolvido. O Google Ads usa a regra de anúncio
    /// (ontem continua partial), não a da VTEX.
    /// </summary>
    public Task MarkStatusAsync(string accountId, string platform, string ymd, string status, CancellationToken cancellationToken)
        => UpsertAsync(accountId, platform, ymd, status, null, clearError: true, cancellationToken);

    public Task MarkPartialAsync(string accountId, string platform, string ymd, string message, CancellationToken cancellationToken)
    {
        return UpsertAsync(accountId, platform, ymd, "partial", message, clearError: false, cancellationToken);
    }

    public async Task MarkFailedAsync(string accountId, string platform, string ymd, string message, CancellationToken cancellationToken)
    {
        var error = message.Length > 4000 ? message[..4000] : message;
        await using var connection = await _database.OpenWriteAsync(cancellationToken);
        await Sql.ExecAsync(
            connection,
            null,
            """
            INSERT INTO sync_ledger
              (id, account_id, platform, date, status, last_synced_at, created_at,
               attempts, next_retry_at, last_error)
            VALUES
              (@p0, @p1, @p2, @p3, 'error', '1970-01-01 00:00:00.000', UTC_TIMESTAMP(3),
               1, DATE_ADD(UTC_TIMESTAMP(3), INTERVAL 5 MINUTE), @p4) AS new
            ON DUPLICATE KEY UPDATE
              attempts = sync_ledger.attempts + 1,
              status = 'error',
              next_retry_at = DATE_ADD(
                UTC_TIMESTAMP(3),
                INTERVAL ELT(LEAST(sync_ledger.attempts, 5), 5, 15, 60, 180, 360) MINUTE
              ),
              last_error = new.last_error
            """,
            [Guid.NewGuid().ToString("N"), accountId, platform, ymd, error],
            cancellationToken);
    }

    private async Task UpsertAsync(
        string accountId,
        string platform,
        string ymd,
        string status,
        string? message,
        bool clearError,
        CancellationToken cancellationToken)
    {
        var error = message is null ? null : message.Length > 4000 ? message[..4000] : message;
        await using var connection = await _database.OpenWriteAsync(cancellationToken);
        await Sql.ExecAsync(
            connection,
            null,
            """
            INSERT INTO sync_ledger
              (id, account_id, platform, date, status, last_synced_at, created_at, attempts, next_retry_at, last_error)
            VALUES
              (@p0, @p1, @p2, @p3, @p4, UTC_TIMESTAMP(3), UTC_TIMESTAMP(3), 0, NULL, @p5) AS new
            ON DUPLICATE KEY UPDATE
              status = new.status,
              last_synced_at = new.last_synced_at,
              attempts = IF(@p6 = 1, 0, sync_ledger.attempts),
              next_retry_at = IF(@p6 = 1, NULL, sync_ledger.next_retry_at),
              last_error = IF(@p6 = 1, NULL, new.last_error)
            """,
            [Guid.NewGuid().ToString("N"), accountId, platform, ymd, status, error, clearError ? 1 : 0],
            cancellationToken);
    }
}
