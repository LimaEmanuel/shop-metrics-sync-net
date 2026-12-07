using Mkt.Sync.Core.Limits;

namespace Mkt.Sync.Core.Meta;

/// <summary>
/// Teto local de requisições mais o freio do header de uso da Meta.
/// O fator do <see cref="RateGate"/> nunca passa de 1. Quem alonga a espera
/// é o tempo anunciado pela API, não um aumento do teto.
/// </summary>
public sealed class MetaPace : IDisposable
{
    private readonly RateGate _gate;
    private readonly Func<DateTime> _clock;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly Lock _sync = new();

    private DateTime _blockedUntil = DateTime.MinValue;
    private int _heavyLimit = MetaRules.HeavyInFlight;
    private int _heavyHeld;

    public MetaPace()
        : this(null, null)
    {
    }

    public MetaPace(Func<DateTime>? clock, Func<TimeSpan, CancellationToken, Task>? delay)
    {
        _clock = clock ?? (() => DateTime.UtcNow);
        _delay = delay ?? ((wait, cancellationToken) => Task.Delay(wait, cancellationToken));
        _gate = new RateGate(
            new RateLimits(MetaRules.Burst, MetaRules.RefillPerSecond, MetaRules.MaxPerMinute),
            _clock());
    }

    public async Task AcquireAsync(bool heavy, CancellationToken cancellationToken)
    {
        while (true)
        {
            TimeSpan wait;
            var held = false;
            lock (_sync)
            {
                var now = _clock();
                if (_blockedUntil > now)
                {
                    wait = _blockedUntil - now;
                }
                else if (heavy && _heavyHeld >= _heavyLimit)
                {
                    wait = TimeSpan.FromMilliseconds(25);
                }
                else
                {
                    wait = _gate.Reserve(now);
                    if (wait <= TimeSpan.Zero && heavy)
                    {
                        _heavyHeld++;
                        held = true;
                    }
                }
            }

            if (wait <= TimeSpan.Zero)
                return;

            if (held)
                ReleaseHeavy();
            await DelayAsync(wait, cancellationToken);
        }
    }

    public void ReleaseHeavy()
    {
        lock (_sync)
        {
            if (_heavyHeld > 0)
                _heavyHeld--;
        }
    }

    public Task DelayAsync(TimeSpan wait, CancellationToken cancellationToken)
    {
        if (wait <= TimeSpan.Zero)
            return Task.CompletedTask;
        return _delay(wait, cancellationToken);
    }

    /// <summary>
    /// Header de uma resposta que já entrou. Em 60% o voo pesado cai para 1.
    /// Em 80%, ou com tempo de bloqueio, nada de novo sai até esse tempo mais a folga.
    /// </summary>
    public void NoteUsage(double worstPct, TimeSpan regain)
    {
        var now = _clock();
        lock (_sync)
        {
            if (worstPct >= MetaRules.StopPct || regain > TimeSpan.Zero)
            {
                var wait = regain > TimeSpan.Zero ? regain + MetaRules.Safety : MetaRules.Safety;
                BlockUntil(now + wait);
                _heavyLimit = 1;
                _gate.NoteThrottled(null, now);
                return;
            }

            if (worstPct >= MetaRules.CutPct)
            {
                _heavyLimit = 1;
                _gate.NoteThrottled(null, now);
                return;
            }

            _heavyLimit = MetaRules.HeavyInFlight;
            _gate.NoteSuccess();
        }
    }

    /// <summary>Erro de limite: segura o processo e corta o ritmo pela metade.</summary>
    public void NoteRateLimit(TimeSpan wait)
    {
        var now = _clock();
        lock (_sync)
        {
            if (wait > TimeSpan.Zero)
                BlockUntil(now + wait);
            _heavyLimit = 1;
            _gate.NoteThrottled(null, now);
        }
    }

    public void Dispose() => _gate.Dispose();

    private void BlockUntil(DateTime until)
    {
        if (until > _blockedUntil)
            _blockedUntil = until;
    }
}
