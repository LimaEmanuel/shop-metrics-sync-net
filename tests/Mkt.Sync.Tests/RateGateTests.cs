using Mkt.Sync.Core.Limits;

namespace Mkt.Sync.Tests;

public class RateGateTests
{
    private static readonly DateTime T0 = new(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);

    /// Nuvemshop: balde de 40 com recarga de 2/s.
    private static RateGate Nuvemshop() => new(new RateLimits(Capacity: 40, RefillPerSecond: 2), T0);

    /// Uoou: 3 req/s e 180 req/min no mesmo token.
    private static RateGate Uoou() => new(new RateLimits(Capacity: 3, RefillPerSecond: 3, MaxPerMinute: 180), T0);

    [Fact]
    public void Bucket_allows_the_documented_burst_and_then_paces()
    {
        var gate = Nuvemshop();

        for (var i = 0; i < 40; i++)
            Assert.Equal(TimeSpan.Zero, gate.Reserve(T0));

        // A 41ª no mesmo instante espera meio segundo: é a recarga de 2/s.
        var wait = gate.Reserve(T0);
        Assert.InRange(wait.TotalMilliseconds, 400, 600);
    }

    [Fact]
    public void Refill_follows_elapsed_time_and_never_passes_capacity()
    {
        var gate = Nuvemshop();
        for (var i = 0; i < 40; i++)
            gate.Reserve(T0);

        // Um segundo depois há exatamente duas fichas.
        Assert.Equal(TimeSpan.Zero, gate.Reserve(T0.AddSeconds(1)));
        Assert.Equal(TimeSpan.Zero, gate.Reserve(T0.AddSeconds(1)));
        Assert.True(gate.Reserve(T0.AddSeconds(1)) > TimeSpan.Zero);

        // Uma hora parada não acumula mais que a rajada documentada.
        var later = T0.AddHours(1);
        for (var i = 0; i < 40; i++)
            Assert.Equal(TimeSpan.Zero, gate.Reserve(later));
        Assert.True(gate.Reserve(later) > TimeSpan.Zero);
    }

    [Fact]
    public void Per_minute_window_caps_the_bucket()
    {
        var gate = Uoou();
        var now = T0;

        // 180 requisições ao longo de um minuto, no ritmo de 3/s.
        for (var i = 0; i < 180; i++)
        {
            now = T0.AddMilliseconds(i * 333.4);
            Assert.Equal(TimeSpan.Zero, gate.Reserve(now));
        }

        // A 181ª só sai quando a mais antiga sair da janela de um minuto.
        var wait = gate.Reserve(now);
        Assert.True(wait > TimeSpan.Zero);
        Assert.Equal(TimeSpan.Zero, gate.Reserve(T0.AddMinutes(1).AddMilliseconds(1)));
    }

    [Fact]
    public void Throttle_halves_the_rate_and_never_drops_below_the_floor()
    {
        var gate = Nuvemshop();
        Assert.Equal(1.0, gate.Factor);

        gate.NoteThrottled(null, T0);
        Assert.Equal(0.5, gate.Factor);

        gate.NoteThrottled(null, T0);
        Assert.Equal(0.25, gate.Factor);

        for (var i = 0; i < 10; i++)
            gate.NoteThrottled(null, T0);

        Assert.Equal(0.25, gate.Factor);
        Assert.Equal(0.5, gate.EffectiveRefillPerSecond);
    }

    [Fact]
    public void Retry_after_blocks_until_the_platform_says_so()
    {
        var gate = Nuvemshop();
        gate.NoteThrottled(TimeSpan.FromSeconds(30), T0);

        Assert.True(gate.Reserve(T0.AddSeconds(10)) > TimeSpan.Zero);
        Assert.True(gate.Reserve(T0.AddSeconds(29)) > TimeSpan.Zero);
        Assert.Equal(TimeSpan.Zero, gate.Reserve(T0.AddSeconds(31)));
    }

    [Fact]
    public void Recovery_climbs_in_steps_and_stops_at_the_documented_ceiling()
    {
        var limits = new RateLimits(Capacity: 40, RefillPerSecond: 2) { RecoverAfterSuccesses = 5, RecoveryStep = 0.25 };
        var gate = new RateGate(limits, T0);

        gate.NoteThrottled(null, T0);
        Assert.Equal(0.5, gate.Factor);

        for (var i = 0; i < 4; i++)
            gate.NoteSuccess();
        Assert.Equal(0.5, gate.Factor);

        gate.NoteSuccess();
        Assert.Equal(0.75, gate.Factor);

        for (var i = 0; i < 100; i++)
            gate.NoteSuccess();

        // Nunca passa de 1,0: o teto documentado é limite superior absoluto.
        Assert.Equal(1.0, gate.Factor);
        Assert.Equal(2, gate.EffectiveRefillPerSecond);
    }

    [Fact]
    public void Header_budget_only_tightens()
    {
        var gate = Nuvemshop();

        // A loja diz que sobraram 3 fichas, embora o balde local achasse 40.
        gate.NoteBudget(remaining: 3, reset: null, nowUtc: T0);
        for (var i = 0; i < 3; i++)
            Assert.Equal(TimeSpan.Zero, gate.Reserve(T0));
        Assert.True(gate.Reserve(T0) > TimeSpan.Zero);

        // Um header generoso não infla o balde acima do que o tempo já recarregou.
        gate.NoteBudget(remaining: 999, reset: null, nowUtc: T0);
        Assert.True(gate.Reserve(T0) > TimeSpan.Zero);
    }

    [Fact]
    public void Exhausted_budget_with_reset_blocks_until_the_bucket_drains()
    {
        var gate = Nuvemshop();
        gate.NoteBudget(remaining: 0, reset: TimeSpan.FromSeconds(5), nowUtc: T0);

        Assert.True(gate.Reserve(T0.AddSeconds(4)) > TimeSpan.Zero);
        Assert.Equal(TimeSpan.Zero, gate.Reserve(T0.AddSeconds(6)));
    }

    [Fact]
    public async Task Acquire_waits_without_holding_the_gate()
    {
        // Capacidade 1 e recarga de 20/s: quatro chamadas concorrentes têm que
        // sair, nenhuma pode ficar presa atrás do Task.Delay de outra.
        var gate = new RateGate(new RateLimits(Capacity: 1, RefillPerSecond: 20));

        var started = DateTime.UtcNow;
        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => gate.AcquireAsync(CancellationToken.None)));

        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(2));
    }
}
