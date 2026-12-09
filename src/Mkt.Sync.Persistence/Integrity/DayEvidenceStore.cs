using Mkt.Sync.Core.Integrity;
using Mkt.Sync.Persistence.Ecommerce;
using MySqlConnector;

namespace Mkt.Sync.Persistence.Integrity;

/// <summary>
/// Grava <c>sync_day_evidence</c>.
///
/// O caminho de sucesso é <see cref="UpsertInTransactionAsync"/>: entra na mesma
/// transação que gravou o dado, logo depois dos INSERTs e antes do commit. Se a
/// evidência não puder ser gravada, a transação cai inteira e o dia não é
/// gravado — "falha de ledger engolida" deixa de existir por construção.
///
/// Falha e skip usam conexão própria porque aí não existe transação de dado.
/// </summary>
public sealed class DayEvidenceStore
{
    private readonly SyncDatabase _database;

    public DayEvidenceStore(SyncDatabase database)
    {
        _database = database;
    }

    private const string Columns = """
        `id`, `account_id`, `platform`, `date`, `granularity`, `state`, `reason_code`, `reason`,
        `settles_at`, `rows_written`, `conversion_rows_written`,
        `stored_spend`, `control_spend`, `control_source`,
        `stored_impressions`, `control_impressions`, `stored_clicks`, `control_clicks`,
        `diff_abs`, `diff_pct`, `tolerance_pct`, `tolerance_abs`, `currency`,
        `degraded_lookups`, `truncated_fields`, `enrichment_failed`,
        `run_id`, `job_id`, `collector`, `collector_version`,
        `written_at`, `first_written_at`, `last_closed_at`, `attempts`, `next_retry_at`
        """;

    public Task UpsertInTransactionAsync(
        MySqlConnection connection,
        MySqlTransaction transaction,
        DayEvidence evidence,
        CancellationToken cancellationToken)
    {
        const string sql = $"""
            INSERT INTO `sync_day_evidence` ({Columns})
            VALUES
              (@p0, @p1, @p2, @p3, @p4, @p5, @p6, @p7,
               @p8, @p9, @p10,
               @p11, @p12, @p13,
               @p14, @p15, @p16, @p17,
               @p18, @p19, @p20, @p21, @p22,
               @p23, @p24, @p25,
               @p26, @p27, @p28, @p29,
               @p30, @p30, IF(@p5 = 'closed', @p30, NULL), 0, NULL) AS new
            ON DUPLICATE KEY UPDATE
              `state` = new.`state`,
              `reason_code` = new.`reason_code`,
              `reason` = new.`reason`,
              `settles_at` = new.`settles_at`,
              `rows_written` = new.`rows_written`,
              `conversion_rows_written` = new.`conversion_rows_written`,
              `stored_spend` = new.`stored_spend`,
              `control_spend` = new.`control_spend`,
              `control_source` = new.`control_source`,
              `stored_impressions` = new.`stored_impressions`,
              `control_impressions` = new.`control_impressions`,
              `stored_clicks` = new.`stored_clicks`,
              `control_clicks` = new.`control_clicks`,
              `diff_abs` = new.`diff_abs`,
              `diff_pct` = new.`diff_pct`,
              `tolerance_pct` = new.`tolerance_pct`,
              `tolerance_abs` = new.`tolerance_abs`,
              `currency` = new.`currency`,
              `degraded_lookups` = new.`degraded_lookups`,
              `truncated_fields` = new.`truncated_fields`,
              `enrichment_failed` = new.`enrichment_failed`,
              `run_id` = new.`run_id`,
              `job_id` = new.`job_id`,
              `collector` = new.`collector`,
              `collector_version` = new.`collector_version`,
              `written_at` = new.`written_at`,
              `last_closed_at` = IF(new.`state` = 'closed', new.`written_at`, `sync_day_evidence`.`last_closed_at`),
              `attempts` = 0,
              `next_retry_at` = NULL
            """;

        return Sql.ExecAsync(connection, transaction, sql, Args(evidence), cancellationToken);
    }

    /// <summary>
    /// Registra a tentativa perdida sem mexer no que já estava gravado:
    /// <c>written_at</c>, as contagens, o controle e <c>last_closed_at</c> ficam
    /// como estavam, porque o dado anterior continua no banco e esta linha não
    /// fala por ele. O backoff é o mesmo de <c>sync_ledger</c>.
    /// </summary>
    public async Task MarkFailedAsync(DayEvidence evidence, CancellationToken cancellationToken)
    {
        if (evidence.State != DayState.Failed)
            throw new ArgumentException("MarkFailedAsync só aceita evidência em failed.", nameof(evidence));

        const string sql = $"""
            INSERT INTO `sync_day_evidence` ({Columns})
            VALUES
              (@p0, @p1, @p2, @p3, @p4, @p5, @p6, @p7,
               @p8, @p9, @p10,
               @p11, @p12, @p13,
               @p14, @p15, @p16, @p17,
               @p18, @p19, @p20, @p21, @p22,
               @p23, @p24, @p25,
               @p26, @p27, @p28, @p29,
               @p30, @p30, NULL, 1, DATE_ADD(UTC_TIMESTAMP(3), INTERVAL 5 MINUTE)) AS new
            ON DUPLICATE KEY UPDATE
              `state` = new.`state`,
              `reason_code` = new.`reason_code`,
              `reason` = new.`reason`,
              `settles_at` = new.`settles_at`,
              `run_id` = new.`run_id`,
              `job_id` = new.`job_id`,
              `collector` = new.`collector`,
              `attempts` = `sync_day_evidence`.`attempts` + 1,
              `next_retry_at` = DATE_ADD(
                UTC_TIMESTAMP(3),
                INTERVAL ELT(LEAST(`sync_day_evidence`.`attempts`, 5), 5, 15, 60, 180, 360) MINUTE
              )
            """;

        await using var connection = await _database.OpenWriteAsync(cancellationToken);
        await Sql.ExecAsync(connection, null, sql, Args(evidence), cancellationToken);
    }

    /// <summary>
    /// O dia foi gravado mas não fecha, e quem descobriu isso não estava na
    /// transação da escrita (a conferência veio depois). Mantém o que já estava
    /// gravado e pede releitura imediata, como <c>diverged</c> faz na projeção.
    /// </summary>
    public async Task MarkDivergedAsync(DayEvidence evidence, CancellationToken cancellationToken)
    {
        if (evidence.State != DayState.Diverged)
            throw new ArgumentException("MarkDivergedAsync só aceita evidência em diverged.", nameof(evidence));

        const string sql = $"""
            INSERT INTO `sync_day_evidence` ({Columns})
            VALUES
              (@p0, @p1, @p2, @p3, @p4, @p5, @p6, @p7,
               @p8, @p9, @p10,
               @p11, @p12, @p13,
               @p14, @p15, @p16, @p17,
               @p18, @p19, @p20, @p21, @p22,
               @p23, @p24, @p25,
               @p26, @p27, @p28, @p29,
               @p30, @p30, NULL, 0, UTC_TIMESTAMP(3)) AS new
            ON DUPLICATE KEY UPDATE
              `state` = new.`state`,
              `reason_code` = new.`reason_code`,
              `reason` = new.`reason`,
              `settles_at` = new.`settles_at`,
              `run_id` = new.`run_id`,
              `job_id` = new.`job_id`,
              `collector` = new.`collector`,
              `attempts` = 0,
              `next_retry_at` = UTC_TIMESTAMP(3)
            """;

        await using var connection = await _database.OpenWriteAsync(cancellationToken);
        await Sql.ExecAsync(connection, null, sql, Args(evidence), cancellationToken);
    }

    /// <summary>
    /// A plataforma não serve esse dia. Não zera o que já estava gravado, pelo
    /// mesmo motivo de <see cref="MarkFailedAsync"/>.
    /// </summary>
    public async Task MarkSkippedAsync(DayEvidence evidence, CancellationToken cancellationToken)
    {
        if (evidence.State != DayState.Skipped)
            throw new ArgumentException("MarkSkippedAsync só aceita evidência em skipped.", nameof(evidence));

        const string sql = $"""
            INSERT INTO `sync_day_evidence` ({Columns})
            VALUES
              (@p0, @p1, @p2, @p3, @p4, @p5, @p6, @p7,
               @p8, @p9, @p10,
               @p11, @p12, @p13,
               @p14, @p15, @p16, @p17,
               @p18, @p19, @p20, @p21, @p22,
               @p23, @p24, @p25,
               @p26, @p27, @p28, @p29,
               @p30, @p30, NULL, 0, NULL) AS new
            ON DUPLICATE KEY UPDATE
              `state` = new.`state`,
              `reason_code` = new.`reason_code`,
              `reason` = new.`reason`,
              `settles_at` = new.`settles_at`,
              `run_id` = new.`run_id`,
              `job_id` = new.`job_id`,
              `collector` = new.`collector`,
              `attempts` = 0,
              `next_retry_at` = NULL
            """;

        await using var connection = await _database.OpenWriteAsync(cancellationToken);
        await Sql.ExecAsync(connection, null, sql, Args(evidence), cancellationToken);
    }

    private static object?[] Args(DayEvidence e)
    {
        var control = e.Control;
        return
        [
            /* p0  */ Guid.NewGuid().ToString("N"),
            /* p1  */ e.AccountId,
            /* p2  */ e.Platform,
            /* p3  */ e.Ymd,
            /* p4  */ e.Granularity,
            /* p5  */ DayStates.ToValue(e.State),
            /* p6  */ Sql.Cut(e.ReasonCode, 40),
            /* p7  */ Sql.Cut(e.Reason, 4000),
            /* p8  */ Sql.ForDb(e.SettlesAt),
            /* p9  */ e.RowsWritten,
            /* p10 */ e.ConversionRowsWritten,
            /* p11 */ Sql.Money(control?.StoredSpend),
            /* p12 */ Sql.Money(control?.ControlSpend),
            /* p13 */ Sql.Cut(control?.Source, 40),
            /* p14 */ control?.StoredImpressions,
            /* p15 */ control?.ControlImpressions,
            /* p16 */ control?.StoredClicks,
            /* p17 */ control?.ControlClicks,
            /* p18 */ Sql.Money(control?.DiffAbs),
            /* p19 */ Sql.Money(control?.DiffPct),
            /* p20 */ Sql.Money(control?.TolerancePct),
            /* p21 */ Sql.Money(control?.ToleranceAbs),
            /* p22 */ Sql.Cut(control?.Currency, 3),
            /* p23 */ e.DegradedLookups,
            /* p24 */ e.TruncatedFields,
            /* p25 */ e.EnrichmentFailed ? 1 : 0,
            /* p26 */ e.RunId,
            /* p27 */ e.JobId,
            /* p28 */ e.Collector,
            /* p29 */ Sql.Cut(e.CollectorVersion, 20),
            /* p30 */ Sql.ForDb(e.WrittenAt),
        ];
    }
}
