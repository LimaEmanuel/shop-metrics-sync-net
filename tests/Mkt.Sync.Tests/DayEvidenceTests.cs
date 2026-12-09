using Mkt.Sync.Core.Integrity;

namespace Mkt.Sync.Tests;

public class DayEvidenceTests
{
    private const string Day = "2026-03-10";
    private static readonly DateTime Settle = DaySettle.SettleAt("meta", Day, "America/Sao_Paulo");

    private static DayWrite Write(DayControl? control = null) => new()
    {
        AccountId = "acct",
        Platform = "meta",
        Ymd = Day,
        Granularity = DayStates.Daily,
        SettlesAt = Settle,
        RunId = DayEvidence.NewRunId(),
        RowsWritten = 120,
        Control = control,
    };

    private static DayControl Fitting() => new()
    {
        Source = "insights:account",
        Currency = "BRL",
        StoredSpend = 1000m,
        ControlSpend = 1000m,
        TolerancePct = 1m,
    };

    /// <summary>
    /// O requisito: nenhum relógio promove um dia. Fechar contra o controle em
    /// D+0 deixa o dia <c>open</c>; o tempo passar não muda nada; só a coleta
    /// seguinte, já depois de <c>settles_at</c>, leva a <c>closed</c>.
    /// </summary>
    [Fact]
    public void Only_a_new_collection_after_the_deadline_closes_a_day()
    {
        var atWrite = Settle.AddDays(-9);
        var first = DayEvidence.ForWrite(Write(Fitting()), atWrite);
        Assert.Equal(DayState.Open, first.State);
        Assert.Equal("before_settle", first.ReasonCode);

        // Nove dias depois, sem recoletar: a linha gravada continua a mesma.
        Assert.Equal(DayState.Open, first.State);
        Assert.Equal(atWrite, first.WrittenAt);

        var second = DayEvidence.ForWrite(Write(Fitting()), Settle);
        Assert.Equal(DayState.Closed, second.State);
        Assert.Null(second.ReasonCode);
        Assert.Equal(Settle, second.WrittenAt);
    }

    [Fact]
    public void Control_that_does_not_close_diverges_even_past_the_deadline()
    {
        var control = Fitting() with { ControlSpend = 1200m };
        var evidence = DayEvidence.ForWrite(Write(control), Settle.AddDays(30));

        Assert.Equal(DayState.Diverged, evidence.State);
        Assert.Equal("control_mismatch", evidence.ReasonCode);
        Assert.Equal(200m, evidence.Control!.DiffAbs);
        Assert.Equal(200m / 1200m * 100m, evidence.Control.DiffPct);
    }

    [Fact]
    public void Tolerance_accommodates_the_rounding_the_platform_does()
    {
        var withinPct = Fitting() with { StoredSpend = 1009m };   // 0,9% de 1000
        Assert.Equal(DayState.Closed, DayEvidence.ForWrite(Write(withinPct), Settle).State);

        var withinAbs = new DayControl { StoredSpend = 0.03m, ControlSpend = 0m, ToleranceAbs = 0.05m };
        Assert.Equal(DayState.Closed, DayEvidence.ForWrite(Write(withinAbs), Settle).State);
    }

    /// <summary>Dia sem investimento fecha; é um <c>closed</c> com zero, não uma ausência.</summary>
    [Fact]
    public void A_day_with_no_spend_still_closes()
    {
        var zero = new DayControl { StoredSpend = 0m, ControlSpend = 0m, TolerancePct = 1m };
        var evidence = DayEvidence.ForWrite(Write(zero) with { RowsWritten = 0 }, Settle);

        Assert.Equal(DayState.Closed, evidence.State);
        Assert.Equal(0m, evidence.Control!.StoredSpend);
        Assert.Equal(0, evidence.RowsWritten);
    }

    /// <summary>Sem os dois números não há conferência, e o dia fecha pelo prazo.</summary>
    [Fact]
    public void No_control_means_no_verdict_from_the_control()
    {
        Assert.Null(new DayControl { StoredSpend = 10m }.Fits);
        Assert.Equal(DayState.Closed, DayEvidence.ForWrite(Write(), Settle).State);
        Assert.Equal(DayState.Open, DayEvidence.ForWrite(Write(), Settle.AddMinutes(-1)).State);
    }

    [Fact]
    public void A_lookup_that_failed_takes_the_day_out_of_closed()
    {
        var evidence = DayEvidence.ForWrite(Write(Fitting()) with { DegradedLookups = 3 }, Settle);
        Assert.Equal(DayState.Diverged, evidence.State);
        Assert.Equal("degraded_lookup", evidence.ReasonCode);
        Assert.Equal(3, evidence.DegradedLookups);
    }

    [Fact]
    public void The_collectors_own_reason_wins_over_the_numbers()
    {
        var evidence = DayEvidence.ForWrite(
            Write(Fitting()) with { DivergenceCode = "vtex_sku_lookup", DivergenceReason = "catálogo fora do ar" },
            Settle);

        Assert.Equal(DayState.Diverged, evidence.State);
        Assert.Equal("vtex_sku_lookup", evidence.ReasonCode);
        Assert.Equal("catálogo fora do ar", evidence.Reason);
    }

    [Fact]
    public void Failure_and_skip_do_not_claim_anything_about_the_data()
    {
        var failed = DayEvidence.ForFailure("acct", "meta", Day, DayStates.Daily, Settle, "r", "cancelled", null, Settle);
        Assert.Equal(DayState.Failed, failed.State);
        Assert.Null(failed.RowsWritten);
        Assert.Null(failed.Control);

        var skipped = DayEvidence.ForSkip("acct", "pinterest", Day, DayStates.Hourly, Settle, "r", "outside_window", Settle);
        Assert.Equal(DayState.Skipped, skipped.State);
        Assert.Null(skipped.RowsWritten);
    }

    [Fact]
    public void Ledger_projection_keeps_the_vocabulary_the_next_reads()
    {
        Assert.Equal("partial", DayStates.LedgerStatus(DayState.Open));
        Assert.Equal("complete", DayStates.LedgerStatus(DayState.Closed));
        Assert.Equal("error", DayStates.LedgerStatus(DayState.Diverged));
        Assert.Equal("error", DayStates.LedgerStatus(DayState.Failed));
        Assert.Null(DayStates.LedgerStatus(DayState.Legacy));
        Assert.Null(DayStates.LedgerStatus(DayState.Skipped));

        Assert.True(DayStates.RetriesImmediately(DayState.Diverged));
        Assert.False(DayStates.RetriesImmediately(DayState.Failed));
    }

    /// <summary>
    /// `sync_ledger` não tem granularidade: o horário projetando na mesma linha
    /// sobrescreveria o status do dia.
    /// </summary>
    [Fact]
    public void Only_the_daily_projects_to_the_ledger()
    {
        Assert.True(DayStates.ProjectsToLedger(DayState.Closed, DayStates.Daily));
        Assert.False(DayStates.ProjectsToLedger(DayState.Closed, DayStates.Hourly));
        Assert.False(DayStates.ProjectsToLedger(DayState.Legacy, DayStates.Daily));
        Assert.False(DayStates.ProjectsToLedger(DayState.Skipped, DayStates.Daily));
    }

    [Fact]
    public void State_round_trips_through_the_stored_value()
    {
        foreach (var state in Enum.GetValues<DayState>())
            Assert.Equal(state, DayStates.Parse(DayStates.ToValue(state)));
        Assert.Throws<ArgumentException>(() => DayStates.Parse("quase"));
    }
}
