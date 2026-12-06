namespace Mkt.Sync.Core.Limits;

/// <summary>
/// Teto de requisições de uma plataforma, no formato que as quatro APIs usam:
/// um balde de fichas (rajada + recarga por segundo) e, quando a plataforma
/// também publica um teto por minuto, uma janela deslizante por cima.
///
/// <paramref name="Capacity"/> é a rajada. <paramref name="RefillPerSecond"/> é o
/// ritmo sustentado. Os dois juntos não podem passar do que a plataforma
/// documenta — o <see cref="RateGate"/> nunca sobe acima disso.
/// </summary>
public sealed record RateLimits(
    double Capacity,
    double RefillPerSecond,
    int? MaxPerMinute = null,
    TimeSpan Safety = default)
{
    /// <summary>Piso do fator AIMD: nem a pior sequência de 429 derruba o ritmo abaixo disto.</summary>
    public double MinFactor { get; init; } = 0.25;

    /// <summary>Sucessos seguidos antes de devolver um passo de ritmo.</summary>
    public int RecoverAfterSuccesses { get; init; } = 20;

    /// <summary>Quanto o fator sobe a cada passo de recuperação.</summary>
    public double RecoveryStep { get; init; } = 0.1;

    /// <summary>Piso da espera devolvida, para uma fração de ficha não virar laço ocupado.</summary>
    public TimeSpan MinWait { get; init; } = TimeSpan.FromMilliseconds(25);
}

/// <summary>
/// Limitador compartilhado das coletas de e-commerce.
///
/// Três coisas que os limitadores anteriores não faziam igual:
///
/// 1. <b>Rajada.</b> A Uappi era um pacer estritamente serial de 500 ms, que só
///    chega aos 120 req/min documentados se o RTT for zero. Com balde de fichas,
///    o teto é alcançado mesmo com latência alta — e nunca ultrapassado.
/// 2. <b>Solta o semáforo antes de dormir.</b> Uappi e Uoou seguravam o gate
///    durante o <c>Task.Delay</c>; Nuvemshop e Tray já soltavam. Aqui a reserva é
///    atômica e curta, e a espera acontece fora do gate.
/// 3. <b>AIMD.</b> Cada 429 corta o ritmo pela metade; sucessos seguidos devolvem
///    em passos. O fator é limitado a 1,0, então o teto documentado é o limite
///    superior absoluto.
/// </summary>
public sealed class RateGate : IDisposable
{
    private readonly RateLimits _limits;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Queue<DateTime> _window = new();

    private double _tokens;
    private DateTime _lastRefill;
    private DateTime _blockedUntil = DateTime.MinValue;
    private double _factor = 1.0;
    private int _successes;

    public RateGate(RateLimits limits, DateTime? startUtc = null)
    {
        _limits = limits;
        _tokens = limits.Capacity;
        _lastRefill = startUtc ?? DateTime.UtcNow;
    }

    /// <summary>Ritmo atual em requisições por segundo, já com o fator AIMD aplicado.</summary>
    public double EffectiveRefillPerSecond => _limits.RefillPerSecond * _factor;

    /// <summary>Fator AIMD corrente, entre <c>MinFactor</c> e 1,0.</summary>
    public double Factor => _factor;

    public async Task AcquireAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            TimeSpan wait;
            await _gate.WaitAsync(cancellationToken);
            try
            {
                wait = Reserve(DateTime.UtcNow);
            }
            finally
            {
                _gate.Release();
            }

            if (wait <= TimeSpan.Zero)
                return;

            await Task.Delay(wait, cancellationToken);
        }
    }

    /// <summary>
    /// Tenta debitar uma ficha. <see cref="TimeSpan.Zero"/> significa autorizado e já
    /// debitado; qualquer outro valor é quanto falta esperar. Público para que o
    /// comportamento do balde seja testável sem relógio de parede.
    /// </summary>
    public TimeSpan Reserve(DateTime nowUtc)
    {
        if (nowUtc < _blockedUntil)
            return Floor(_blockedUntil - nowUtc + _limits.Safety);

        Refill(nowUtc);
        Prune(nowUtc);

        if (_limits.MaxPerMinute is int perMinute && _window.Count >= perMinute)
            return Floor(_window.Peek() + TimeSpan.FromMinutes(1) - nowUtc + _limits.Safety);

        if (_tokens < 1)
        {
            var rate = EffectiveRefillPerSecond;
            if (rate <= 0)
                return TimeSpan.FromSeconds(1);
            return Floor(TimeSpan.FromSeconds((1 - _tokens) / rate) + _limits.Safety);
        }

        _tokens -= 1;
        if (_limits.MaxPerMinute is not null)
            _window.Enqueue(nowUtc);
        return TimeSpan.Zero;
    }

    /// <summary>Resposta boa: conta para a recuperação do ritmo.</summary>
    public void NoteSuccess()
    {
        if (_factor >= 1.0)
            return;

        if (++_successes < _limits.RecoverAfterSuccesses)
            return;

        _successes = 0;
        _factor = Math.Min(1.0, _factor + _limits.RecoveryStep);
    }

    /// <summary>
    /// 429 ou equivalente: corta o ritmo pela metade e, se a plataforma disse
    /// quando voltar, segura até lá.
    /// </summary>
    public void NoteThrottled(TimeSpan? retryAfter, DateTime? nowUtc = null)
    {
        _successes = 0;
        _factor = Math.Max(_limits.MinFactor, _factor / 2);
        _tokens = 0;

        if (retryAfter is { } delay && delay > TimeSpan.Zero)
            BlockUntil((nowUtc ?? DateTime.UtcNow) + delay);
    }

    /// <summary>
    /// Realimentação dos headers da plataforma (a Nuvemshop publica
    /// <c>x-rate-limit-remaining</c> e <c>x-rate-limit-reset</c>). Só aperta,
    /// nunca afrouxa: o balde local pode estar atrás do real, nunca à frente.
    /// </summary>
    public void NoteBudget(int? remaining, TimeSpan? reset, DateTime? nowUtc = null)
    {
        var now = nowUtc ?? DateTime.UtcNow;

        if (remaining is int left)
            _tokens = Math.Min(_tokens, Math.Max(0, left));

        if (reset is { } delay && delay > TimeSpan.Zero && remaining is <= 0)
            BlockUntil(now + delay);
    }

    private TimeSpan Floor(TimeSpan wait)
        => wait < _limits.MinWait ? _limits.MinWait : wait;

    public void Dispose() => _gate.Dispose();

    private void BlockUntil(DateTime until)
    {
        if (until > _blockedUntil)
            _blockedUntil = until;
    }

    private void Refill(DateTime nowUtc)
    {
        var elapsed = (nowUtc - _lastRefill).TotalSeconds;
        if (elapsed <= 0)
            return;

        _lastRefill = nowUtc;
        _tokens = Math.Min(_limits.Capacity, _tokens + (elapsed * EffectiveRefillPerSecond));
    }

    private void Prune(DateTime nowUtc)
    {
        var cutoff = nowUtc - TimeSpan.FromMinutes(1);
        while (_window.Count > 0 && _window.Peek() <= cutoff)
            _window.Dequeue();
    }
}
