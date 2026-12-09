using Mkt.Sync.Core.Integrity;
using Mkt.Sync.Persistence;
using Mkt.Sync.Persistence.Ecommerce;
using Mkt.Sync.Persistence.Integrity;
using MySqlConnector;

namespace Mkt.Sync.Tests;

/// <summary>
/// A evidência e a projeção do ledger contra o MySQL local, na mesma transação.
/// A conta de teste é criada e removida aqui. Nenhuma API é chamada.
/// </summary>
public class DayEvidenceLocalTests
{
    private const string AccountId = "mkt-sync-test-evidence";
    private const string Platform = "meta";
    private const string Day = "2001-03-04";
    private static readonly DateTime Settle = DaySettle.SettleAt(Platform, Day, "America/Sao_Paulo");

    [Fact]
    public async Task Evidence_and_ledger_move_together_and_only_on_commit()
    {
        var databaseUrl = DashboardEnvironment.LoadFrom(AppContext.BaseDirectory).GetValueOrDefault("DATABASE_URL") ?? "";
        Assert.False(string.IsNullOrWhiteSpace(databaseUrl), "DATABASE_URL ausente em mkt-sync/.env.");
        var connectionString = MySqlUrl.ToConnectionString(databaseUrl);
        var database = new SyncDatabase(databaseUrl);
        var evidences = new DayEvidenceStore(database);
        var ledgers = new SyncLedgerStore(database);

        await CleanAsync(connectionString);
        await CreateAccountAsync(connectionString);
        try
        {
            // 1. Gravado antes do prazo: open no dia, partial no ledger.
            var beforeSettle = Settle.AddDays(-9);
            await CommitAsync(database, evidences, ledgers, Written(1000m), beforeSettle);
            var open = await ReadAsync(connectionString, DayStates.Daily);
            Assert.Equal("open", open.State);
            Assert.Equal("before_settle", open.ReasonCode);
            Assert.Equal(120, open.RowsWritten);
            Assert.Null(open.LastClosedAt);
            Assert.Equal("partial", await LedgerStatusAsync(connectionString));
            var firstWrittenAt = open.FirstWrittenAt;

            // 2. Relido depois do prazo, fechando contra o controle: closed.
            await CommitAsync(database, evidences, ledgers, Written(1000m), Settle);
            var closed = await ReadAsync(connectionString, DayStates.Daily);
            Assert.Equal("closed", closed.State);
            Assert.NotNull(closed.LastClosedAt);
            Assert.Equal(firstWrittenAt, closed.FirstWrittenAt);
            Assert.Equal(1, await CountAsync(connectionString, DayStates.Daily));
            Assert.Equal("complete", await LedgerStatusAsync(connectionString));

            // 3. O horário é outra linha e não encosta no ledger do dia.
            await CommitAsync(database, evidences, ledgers, Written(1000m) with { Granularity = DayStates.Hourly }, Settle);
            Assert.Equal(1, await CountAsync(connectionString, DayStates.Hourly));
            Assert.Equal("complete", await LedgerStatusAsync(connectionString));

            // 4. Controle que não fecha: diverged, e o ledger pede releitura já.
            await CommitAsync(database, evidences, ledgers, Written(1200m), Settle);
            var diverged = await ReadAsync(connectionString, DayStates.Daily);
            Assert.Equal("diverged", diverged.State);
            Assert.Equal("control_mismatch", diverged.ReasonCode);
            Assert.Equal("error", await LedgerStatusAsync(connectionString));
            Assert.NotNull(await LedgerRetryAsync(connectionString));

            // 5. Rollback não deixa resíduo: o dia continua como o passo 4 deixou.
            await RollbackAsync(database, evidences, ledgers, Written(1000m), Settle);
            var afterRollback = await ReadAsync(connectionString, DayStates.Daily);
            Assert.Equal("diverged", afterRollback.State);
            Assert.Equal(diverged.WrittenAt, afterRollback.WrittenAt);
            Assert.Equal("error", await LedgerStatusAsync(connectionString));

            // 6. Linha legacy não projeta: o backfill não reabre o histórico.
            await SetLedgerAsync(connectionString, "complete");
            await CommitAsync(database, evidences, ledgers, Legacy());
            Assert.Equal("complete", await LedgerStatusAsync(connectionString));

            // 7. Falha registra a tentativa sem apagar o que já estava gravado.
            var before = await ReadAsync(connectionString, DayStates.Daily);
            await evidences.MarkFailedAsync(
                DayEvidence.ForFailure(AccountId, Platform, Day, DayStates.Daily, Settle, DayEvidence.NewRunId(), "cancelled", "Ctrl-C", DateTime.UtcNow),
                CancellationToken.None);
            var failed = await ReadAsync(connectionString, DayStates.Daily);
            Assert.Equal("failed", failed.State);
            Assert.Equal("cancelled", failed.ReasonCode);
            Assert.Equal(before.RowsWritten, failed.RowsWritten);
            Assert.Equal(before.WrittenAt, failed.WrittenAt);
            Assert.Equal(1, failed.Attempts);
            Assert.NotNull(failed.NextRetryAt);
        }
        finally
        {
            await CleanAsync(connectionString);
        }
    }

    private static DayWrite Written(decimal storedSpend) => new()
    {
        AccountId = AccountId,
        Platform = Platform,
        Ymd = Day,
        Granularity = DayStates.Daily,
        SettlesAt = Settle,
        RunId = DayEvidence.NewRunId(),
        RowsWritten = 120,
        ConversionRowsWritten = 7,
        Control = new DayControl
        {
            Source = "insights:account",
            Currency = "BRL",
            StoredSpend = storedSpend,
            ControlSpend = 1000m,
            TolerancePct = 1m,
        },
    };

    private static DayEvidence Legacy() => new()
    {
        AccountId = AccountId,
        Platform = Platform,
        Ymd = Day,
        Granularity = DayStates.Daily,
        State = DayState.Legacy,
        SettlesAt = Settle,
        RunId = new string('0', 32),
        Collector = DayStates.CollectorTypeScript,
        WrittenAt = DateTime.UtcNow,
    };

    /// <summary>O relógio é argumento: é ele que decide entre open e closed.</summary>
    private static async Task CommitAsync(SyncDatabase database, DayEvidenceStore evidences, SyncLedgerStore ledgers, DayWrite write, DateTime now)
        => await RunAsync(database, evidences, ledgers, DayEvidence.ForWrite(write, now), commit: true);

    private static async Task CommitAsync(SyncDatabase database, DayEvidenceStore evidences, SyncLedgerStore ledgers, DayEvidence evidence)
        => await RunAsync(database, evidences, ledgers, evidence, commit: true);

    private static async Task RollbackAsync(SyncDatabase database, DayEvidenceStore evidences, SyncLedgerStore ledgers, DayWrite write, DateTime now)
        => await RunAsync(database, evidences, ledgers, DayEvidence.ForWrite(write, now), commit: false);

    private static async Task RunAsync(
        SyncDatabase database,
        DayEvidenceStore evidences,
        SyncLedgerStore ledgers,
        DayEvidence evidence,
        bool commit)
    {
        await using var connection = await database.OpenWriteAsync(CancellationToken.None);
        await using var transaction = await connection.BeginTransactionAsync(CancellationToken.None);
        await evidences.UpsertInTransactionAsync(connection, transaction, evidence, CancellationToken.None);
        await ledgers.ProjectInTransactionAsync(connection, transaction, evidence, CancellationToken.None);
        if (commit)
            await transaction.CommitAsync(CancellationToken.None);
        else
            await transaction.RollbackAsync(CancellationToken.None);
    }

    private sealed record Row(
        string State,
        string? ReasonCode,
        int? RowsWritten,
        DateTime WrittenAt,
        DateTime FirstWrittenAt,
        DateTime? LastClosedAt,
        int Attempts,
        DateTime? NextRetryAt);

    private static async Task<Row> ReadAsync(string connectionString, string granularity)
    {
        await using var connection = new MySqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new MySqlCommand(
            """
            SELECT state, reason_code, rows_written, written_at, first_written_at,
                   last_closed_at, attempts, next_retry_at
              FROM sync_day_evidence
             WHERE account_id = @a AND platform = @p AND date = @d AND granularity = @g
            """,
            connection);
        command.Parameters.AddWithValue("@a", AccountId);
        command.Parameters.AddWithValue("@p", Platform);
        command.Parameters.AddWithValue("@d", Day);
        command.Parameters.AddWithValue("@g", granularity);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync(), "Nenhuma evidência para " + granularity + ".");
        return new Row(
            reader.GetString(0),
            reader.IsDBNull(1) ? null : reader.GetString(1),
            reader.IsDBNull(2) ? null : reader.GetInt32(2),
            reader.GetDateTime(3),
            reader.GetDateTime(4),
            reader.IsDBNull(5) ? null : reader.GetDateTime(5),
            reader.GetInt32(6),
            reader.IsDBNull(7) ? null : reader.GetDateTime(7));
    }

    private static async Task<int> CountAsync(string connectionString, string granularity)
    {
        await using var connection = new MySqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new MySqlCommand(
            "SELECT COUNT(*) FROM sync_day_evidence WHERE account_id = @a AND granularity = @g",
            connection);
        command.Parameters.AddWithValue("@a", AccountId);
        command.Parameters.AddWithValue("@g", granularity);
        return Convert.ToInt32(await command.ExecuteScalarAsync());
    }

    private static async Task<string?> LedgerStatusAsync(string connectionString)
        => await LedgerScalarAsync(connectionString, "status") as string;

    private static async Task<object?> LedgerRetryAsync(string connectionString)
        => await LedgerScalarAsync(connectionString, "next_retry_at");

    private static async Task<object?> LedgerScalarAsync(string connectionString, string column)
    {
        await using var connection = new MySqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new MySqlCommand(
            $"SELECT {column} FROM sync_ledger WHERE account_id = @a AND platform = @p AND date = @d",
            connection);
        command.Parameters.AddWithValue("@a", AccountId);
        command.Parameters.AddWithValue("@p", Platform);
        command.Parameters.AddWithValue("@d", Day);
        var value = await command.ExecuteScalarAsync();
        return value is DBNull ? null : value;
    }

    private static async Task SetLedgerAsync(string connectionString, string status)
    {
        await using var connection = new MySqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new MySqlCommand(
            "UPDATE sync_ledger SET status = @s, next_retry_at = NULL WHERE account_id = @a AND platform = @p AND date = @d",
            connection);
        command.Parameters.AddWithValue("@s", status);
        command.Parameters.AddWithValue("@a", AccountId);
        command.Parameters.AddWithValue("@p", Platform);
        command.Parameters.AddWithValue("@d", Day);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task CreateAccountAsync(string connectionString)
    {
        await using var connection = new MySqlConnection(connectionString);
        await connection.OpenAsync();
        await using var agency = new MySqlCommand("SELECT agency_id FROM accounts LIMIT 1", connection);
        var agencyId = await agency.ExecuteScalarAsync() as string;
        Assert.False(string.IsNullOrEmpty(agencyId), "Nenhuma agência no banco local para pendurar a conta de teste.");

        await using var insert = new MySqlCommand(
            """
            INSERT INTO accounts (id, agency_id, name, updated_at)
            VALUES (@id, @agency, 'Conta de evidência de teste do Mkt.Sync', UTC_TIMESTAMP(3))
            """,
            connection);
        insert.Parameters.AddWithValue("@id", AccountId);
        insert.Parameters.AddWithValue("@agency", agencyId);
        await insert.ExecuteNonQueryAsync();
    }

    private static async Task CleanAsync(string connectionString)
    {
        await using var connection = new MySqlConnection(connectionString);
        await connection.OpenAsync();
        foreach (var sql in new[]
        {
            "DELETE FROM sync_day_evidence WHERE account_id = @a",
            "DELETE FROM sync_ledger WHERE account_id = @a",
            "DELETE FROM accounts WHERE id = @a",
        })
        {
            await using var command = new MySqlCommand(sql, connection);
            command.Parameters.AddWithValue("@a", AccountId);
            await command.ExecuteNonQueryAsync();
        }
    }
}
