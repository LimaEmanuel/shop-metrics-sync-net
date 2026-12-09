using Mkt.Sync.Core.Ecommerce;
using Mkt.Sync.Core.Integrity;
using MySqlConnector;

namespace Mkt.Sync.Persistence.Ecommerce;

public sealed class SyncLedgerStore
{
    private readonly SyncDatabase _database;

    public SyncLedgerStore(SyncDatabase database)
    {
        _database = database;
    }

    /// <summary>
    /// Grava o status já resolvido. Nenhum caminho de escrita do worker chama
    /// isto: quem projeta o ledger é <see cref="ProjectInTransactionAsync"/>, a
    /// partir da evidência, na mesma transação do dado. Fica para os testes e
    /// para as ferramentas de manutenção.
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

    /// <summary>
    /// Projeta a evidência em <c>sync_ledger</c>, na mesma transação do dado.
    /// O ledger continua com a mesma chave e o mesmo vocabulário, então nenhum
    /// leitor do Next muda.
    ///
    /// <c>legacy</c> e <c>skipped</c> não projetam: reescrever uma linha legacy
    /// reabriria anos de histórico no dia da troca, e um dia que a plataforma não
    /// serve nunca foi do ledger. <c>failed</c> não passa por aqui — na falha não
    /// existe transação de dado, e o caminho é <see cref="MarkFailedAsync"/>.
    /// </summary>
    public Task ProjectInTransactionAsync(
        MySqlConnection connection,
        MySqlTransaction transaction,
        DayEvidence evidence,
        CancellationToken cancellationToken)
    {
        if (evidence.State == DayState.Failed)
            throw new ArgumentException("Dia em failed vai por MarkFailedAsync, fora da transação.", nameof(evidence));

        if (!DayStates.ProjectsToLedger(evidence.State, evidence.Granularity))
            return Task.CompletedTask;

        var status = DayStates.LedgerStatus(evidence.State)!;
        var retryNow = DayStates.RetriesImmediately(evidence.State) ? 1 : 0;
        var error = retryNow == 1 ? Sql.Cut(evidence.Reason ?? evidence.ReasonCode, 4000) : null;

        return Sql.ExecAsync(
            connection,
            transaction,
            """
            INSERT INTO sync_ledger
              (id, account_id, platform, date, status, last_synced_at, created_at, attempts, next_retry_at, last_error)
            VALUES
              (@p0, @p1, @p2, @p3, @p4, @p5, UTC_TIMESTAMP(3), 0,
               IF(@p6 = 1, UTC_TIMESTAMP(3), NULL), @p7) AS new
            ON DUPLICATE KEY UPDATE
              status = new.status,
              last_synced_at = new.last_synced_at,
              attempts = IF(@p6 = 1, sync_ledger.attempts, 0),
              next_retry_at = IF(@p6 = 1, UTC_TIMESTAMP(3), NULL),
              last_error = new.last_error
            """,
            [
                Guid.NewGuid().ToString("N"),
                evidence.AccountId,
                evidence.Platform,
                evidence.Ymd,
                status,
                Sql.ForDb(evidence.WrittenAt),
                retryNow,
                error,
            ],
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
