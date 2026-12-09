namespace Mkt.Sync.Core.Integrity;

/// <summary>
/// O controle da própria plataforma para o dia, ao lado do que foi gravado.
/// Os coletores já pedem esse número e já decidem se o dia fecha — hoje a
/// decisão vira um <c>bool</c> e some. Aqui ela fica no banco.
/// </summary>
public sealed record DayControl
{
    public string? Source { get; init; }
    public string? Currency { get; init; }
    public decimal? StoredSpend { get; init; }
    public decimal? ControlSpend { get; init; }
    public long? StoredImpressions { get; init; }
    public long? ControlImpressions { get; init; }
    public long? StoredClicks { get; init; }
    public long? ControlClicks { get; init; }

    /// <summary>A tolerância aplicada, não a configurada.</summary>
    public decimal? TolerancePct { get; init; }
    public decimal? ToleranceAbs { get; init; }

    public decimal? DiffAbs => StoredSpend is null || ControlSpend is null
        ? null
        : Math.Abs(StoredSpend.Value - ControlSpend.Value);

    /// <summary>
    /// Diferença relativa ao controle. Controle zero com gravado zero é 0%;
    /// controle zero com gravado diferente de zero não tem percentual que
    /// signifique alguma coisa, e fica nulo — quem decide é <see cref="Fits"/>
    /// pela tolerância absoluta.
    /// </summary>
    public decimal? DiffPct
    {
        get
        {
            var abs = DiffAbs;
            if (abs is null)
                return null;
            if (ControlSpend!.Value == 0m)
                return abs.Value == 0m ? 0m : null;
            return abs.Value / Math.Abs(ControlSpend.Value) * 100m;
        }
    }

    /// <summary>
    /// Sem os dois números não há conferência, e o dia não pode fechar por
    /// conta deste controle: devolve <c>null</c>, e quem chama decide.
    /// Com os dois, basta uma das tolerâncias acomodar a diferença.
    /// </summary>
    public bool? Fits
    {
        get
        {
            var abs = DiffAbs;
            if (abs is null)
                return null;
            if (abs.Value == 0m)
                return true;
            if (ToleranceAbs is not null && abs.Value <= ToleranceAbs.Value)
                return true;
            var pct = DiffPct;
            return TolerancePct is not null && pct is not null && pct.Value <= TolerancePct.Value;
        }
    }
}

/// <summary>Os fatos de uma gravação, antes de virarem estado.</summary>
public sealed record DayWrite
{
    public required string AccountId { get; init; }
    public required string Platform { get; init; }
    public required string Ymd { get; init; }
    public required string Granularity { get; init; }
    public required DateTime SettlesAt { get; init; }
    public required string RunId { get; init; }
    public string Collector { get; init; } = DayStates.CollectorCSharp;
    public string? CollectorVersion { get; init; }
    public string? JobId { get; init; }

    public int? RowsWritten { get; init; }
    public int? ConversionRowsWritten { get; init; }
    public DayControl? Control { get; init; }

    /// <summary>Lookup que falhou e foi seguido em frente. Tira confiança sem derrubar o dia.</summary>
    public int DegradedLookups { get; init; }
    public int TruncatedFields { get; init; }
    public bool EnrichmentFailed { get; init; }

    /// <summary>
    /// Preenchido pelo coletor quando ele mesmo já sabe que o dia não fecha, por
    /// um motivo que os números do controle não contam.
    /// </summary>
    public string? DivergenceCode { get; init; }
    public string? DivergenceReason { get; init; }
}

/// <summary>
/// Uma linha de <c>sync_day_evidence</c>. Criada só pelas fábricas, para que o
/// estado nunca seja escolhido à mão no caminho de escrita.
/// </summary>
public sealed record DayEvidence
{
    public required string AccountId { get; init; }
    public required string Platform { get; init; }
    public required string Ymd { get; init; }
    public required string Granularity { get; init; }
    public required DayState State { get; init; }
    public string? ReasonCode { get; init; }
    public string? Reason { get; init; }
    public required DateTime SettlesAt { get; init; }
    public int? RowsWritten { get; init; }
    public int? ConversionRowsWritten { get; init; }
    public DayControl? Control { get; init; }
    public int DegradedLookups { get; init; }
    public int TruncatedFields { get; init; }
    public bool EnrichmentFailed { get; init; }
    public required string RunId { get; init; }
    public string? JobId { get; init; }
    public required string Collector { get; init; }
    public string? CollectorVersion { get; init; }
    public required DateTime WrittenAt { get; init; }

    /// <summary>
    /// A regra que responde ao pedido: nenhum relógio promove <c>open</c> a
    /// <c>closed</c>. Um dia só fica confiável porque uma coleta o fechou contra
    /// o controle da plataforma depois de <c>settles_at</c>. Envelhecer sozinho
    /// não muda nada — é por isso que não existe caminho de <c>open</c> para
    /// <c>closed</c> que não passe por aqui.
    /// </summary>
    public static DayEvidence ForWrite(DayWrite write, DateTime nowUtc)
    {
        var now = DaySettle.Utc(nowUtc);
        var (state, code, reason) = Resolve(write, now);
        return new DayEvidence
        {
            AccountId = write.AccountId,
            Platform = write.Platform,
            Ymd = write.Ymd,
            Granularity = write.Granularity,
            State = state,
            ReasonCode = code,
            Reason = reason,
            SettlesAt = DaySettle.Utc(write.SettlesAt),
            RowsWritten = write.RowsWritten,
            ConversionRowsWritten = write.ConversionRowsWritten,
            Control = write.Control,
            DegradedLookups = write.DegradedLookups,
            TruncatedFields = write.TruncatedFields,
            EnrichmentFailed = write.EnrichmentFailed,
            RunId = write.RunId,
            JobId = write.JobId,
            Collector = write.Collector,
            CollectorVersion = write.CollectorVersion,
            WrittenAt = now,
        };
    }

    private static (DayState State, string? Code, string? Reason) Resolve(DayWrite write, DateTime now)
    {
        if (!string.IsNullOrWhiteSpace(write.DivergenceCode))
            return (DayState.Diverged, write.DivergenceCode, write.DivergenceReason);

        if (write.Control?.Fits == false)
        {
            var control = write.Control;
            var reason = "gravado " + control.StoredSpend + " contra " + control.ControlSpend
                + " do controle" + (control.Source is null ? "" : " (" + control.Source + ")");
            return (DayState.Diverged, "control_mismatch", reason);
        }

        if (write.DegradedLookups > 0)
            return (DayState.Diverged, "degraded_lookup", write.DegradedLookups + " lookup(s) falharam e o dia seguiu");

        if (write.EnrichmentFailed)
            return (DayState.Diverged, "enrichment_failed", null);

        // Sem os dois números do controle o dia fecha pelo que a coleta trouxe, e
        // só por isso. Fica registrado, para que "confiável" não signifique a
        // mesma coisa num dia conferido e num dia que ninguém teve contra o quê
        // conferir (Apple Ads, por exemplo, não publica total de conta).
        var unchecked_ = write.Control?.Fits is not true ? "no_control" : null;
        return now >= DaySettle.Utc(write.SettlesAt)
            ? (DayState.Closed, unchecked_, null)
            : (DayState.Open, "before_settle", null);
    }

    /// <summary>
    /// Tentativa perdida. Não carrega contagem nem controle: o dado anterior,
    /// se havia, continua lá e esta linha não fala por ele.
    /// </summary>
    public static DayEvidence ForFailure(
        string accountId,
        string platform,
        string ymd,
        string granularity,
        DateTime settlesAt,
        string runId,
        string reasonCode,
        string? reason,
        DateTime nowUtc,
        string? jobId = null,
        string collector = DayStates.CollectorCSharp)
        => new()
        {
            AccountId = accountId,
            Platform = platform,
            Ymd = ymd,
            Granularity = granularity,
            State = DayState.Failed,
            ReasonCode = reasonCode,
            Reason = reason,
            SettlesAt = DaySettle.Utc(settlesAt),
            RunId = runId,
            JobId = jobId,
            Collector = collector,
            WrittenAt = DaySettle.Utc(nowUtc),
        };

    /// <summary>A plataforma não serve esse dia. Não é falha, e não projeta ledger.</summary>
    public static DayEvidence ForSkip(
        string accountId,
        string platform,
        string ymd,
        string granularity,
        DateTime settlesAt,
        string runId,
        string reasonCode,
        DateTime nowUtc,
        string? jobId = null,
        string collector = DayStates.CollectorCSharp)
        => new()
        {
            AccountId = accountId,
            Platform = platform,
            Ymd = ymd,
            Granularity = granularity,
            State = DayState.Skipped,
            ReasonCode = reasonCode,
            SettlesAt = DaySettle.Utc(settlesAt),
            RunId = runId,
            JobId = jobId,
            Collector = collector,
            WrittenAt = DaySettle.Utc(nowUtc),
        };

    /// <summary>Id de run: 32 hex, igual ao <c>CHAR(32)</c> da coluna.</summary>
    public static string NewRunId() => Guid.NewGuid().ToString("N");
}
