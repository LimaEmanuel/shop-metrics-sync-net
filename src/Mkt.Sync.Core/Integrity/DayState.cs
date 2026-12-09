namespace Mkt.Sync.Core.Integrity;

/// <summary>
/// O que se sabe sobre um dia gravado. É a verdade; <c>sync_ledger</c> vira
/// projeção disto, mantendo o vocabulário que o Next já lê.
/// </summary>
public enum DayState
{
    /// <summary>Gravado pelo motor TS, sem conferência. Nunca é reescrito pela projeção.</summary>
    Legacy,

    /// <summary>Fechou contra o controle, mas o dia ainda se mexe: <c>agora &lt; settles_at</c>.</summary>
    Open,

    /// <summary>Fechou contra o controle depois de <c>settles_at</c>. É o único estado confiável.</summary>
    Closed,

    /// <summary>Gravado, mas alguma coisa não bate: o controle, um lookup perdido, a auditoria.</summary>
    Diverged,

    /// <summary>A tentativa falhou. O dado anterior, se havia, ficou como estava.</summary>
    Failed,

    /// <summary>A plataforma não serve esse dia. Não projeta nada no ledger.</summary>
    Skipped,
}

public static class DayStates
{
    public const string Daily = "daily";
    public const string Hourly = "hourly";

    /// <summary>Quem gravou a linha. <c>cs</c> é este worker; <c>ts</c>, o motor do Next.</summary>
    public const string CollectorCSharp = "cs";
    public const string CollectorTypeScript = "ts";

    public static string ToValue(DayState state) => state switch
    {
        DayState.Legacy => "legacy",
        DayState.Open => "open",
        DayState.Closed => "closed",
        DayState.Diverged => "diverged",
        DayState.Failed => "failed",
        DayState.Skipped => "skipped",
        _ => throw new ArgumentOutOfRangeException(nameof(state)),
    };

    public static DayState Parse(string? value) => value switch
    {
        "legacy" => DayState.Legacy,
        "open" => DayState.Open,
        "closed" => DayState.Closed,
        "diverged" => DayState.Diverged,
        "failed" => DayState.Failed,
        "skipped" => DayState.Skipped,
        _ => throw new ArgumentException("Estado de dia desconhecido: " + (value ?? "<null>"), nameof(value)),
    };

    /// <summary>
    /// O <c>status</c> que vai para <c>sync_ledger</c>, ou <c>null</c> quando a
    /// linha não deve ser tocada.
    ///
    /// <c>legacy</c> não projeta: reescrever uma linha dessas reabriria anos de
    /// histórico no dia da troca. <c>skipped</c> também não: um dia que a
    /// plataforma não serve nunca foi do ledger.
    /// </summary>
    public static string? LedgerStatus(DayState state) => state switch
    {
        DayState.Open => "partial",
        DayState.Closed => "complete",
        DayState.Diverged => "error",
        DayState.Failed => "error",
        DayState.Legacy => null,
        DayState.Skipped => null,
        _ => throw new ArgumentOutOfRangeException(nameof(state)),
    };

    /// <summary>
    /// <c>sync_ledger</c> não tem granularidade: a chave é
    /// <c>(account_id, platform, date)</c>. Só o diário projeta, como já é hoje —
    /// o horário projetando na mesma linha sobrescreveria o status do dia.
    /// </summary>
    public static bool ProjectsToLedger(DayState state, string granularity)
        => string.Equals(granularity, Daily, StringComparison.Ordinal) && LedgerStatus(state) is not null;

    /// <summary>
    /// <c>diverged</c> é dado gravado que não bate: o planner tem de reler já, não
    /// daqui a seis horas. <c>failed</c> é tentativa perdida e segue o backoff.
    /// </summary>
    public static bool RetriesImmediately(DayState state) => state == DayState.Diverged;
}
