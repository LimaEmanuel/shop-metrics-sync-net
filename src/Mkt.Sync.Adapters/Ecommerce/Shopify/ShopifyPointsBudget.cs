using Mkt.Sync.Core.Ecommerce;

namespace Mkt.Sync.Adapters.Ecommerce.Shopify;

/// <summary>
/// Balde de pontos da Admin API, alimentado por <c>extensions.cost</c> de toda
/// resposta bem-sucedida. Antes o custo só era lido no caminho de erro, então o
/// cliente só descobria o teto levando THROTTLED. A reserva é local para que os
/// dias em paralelo não gastem o mesmo saldo duas vezes.
/// </summary>
internal sealed class ShopifyPointsBudget
{
    private readonly Lock _gate = new();
    private double _available = double.NaN;
    private double _restore = 50;
    private double _maximum = 1000;
    private double _needed;
    private DateTime _at = DateTime.UtcNow;

    public void Note(double? available, double? restore, double? maximum, double? cost)
    {
        lock (_gate)
        {
            if (maximum is > 0)
                _maximum = maximum.Value;
            if (restore is > 0)
                _restore = restore.Value;
            if (available is >= 0)
            {
                _available = available.Value;
                _at = DateTime.UtcNow;
            }

            // O custo fica preso ao teto: uma estimativa maior que o balde inteiro
            // nunca seria satisfeita e prenderia a espera.
            if (cost is > 0)
                _needed = Math.Min(cost.Value, _maximum);
        }
    }

    public async Task WaitAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            TimeSpan wait;
            lock (_gate)
            {
                if (double.IsNaN(_available) || _needed <= 0)
                    return;

                var elapsed = Math.Max(0, (DateTime.UtcNow - _at).TotalSeconds);
                var projected = Math.Min(_maximum, _available + (_restore * elapsed));
                wait = ShopifyRules.BudgetWait(projected, _restore, _needed);
                if (wait <= TimeSpan.Zero)
                {
                    _available = projected - _needed;
                    _at = DateTime.UtcNow;
                    return;
                }
            }

            await Task.Delay(wait, cancellationToken);
        }
    }
}
