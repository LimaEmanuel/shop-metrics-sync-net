using Mkt.Sync.Core.Control;

namespace Mkt.Sync.Host.Hosting;

/// <summary>
/// Processo do dispatcher no mesmo host da API.
/// Despachar exige as duas coisas: <c>Sync:DispatcherEnabled</c> ligado neste
/// processo e <c>sync_control.owner = 'worker'</c> no banco. Enquanto o laço da
/// etapa 9 não existir, ele só registra em que estado subiu — e não toca na fila.
/// </summary>
public sealed class DispatcherWorker : BackgroundService
{
    private readonly ILogger<DispatcherWorker> _logger;
    private readonly IConfiguration _configuration;
    private readonly SyncControlReader _control;

    public DispatcherWorker(
        ILogger<DispatcherWorker> logger,
        IConfiguration configuration,
        SyncControlReader control)
    {
        _logger = logger;
        _configuration = configuration;
        _control = control;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var enabled = _configuration.GetValue("Sync:DispatcherEnabled", false);
        var owner = await _control.RefreshAsync(stoppingToken);

        if (enabled && owner == SyncOwner.Worker)
        {
            _logger.LogWarning(
                "Chave em worker e Sync:DispatcherEnabled=true, mas o dispatcher ainda não existe: a fila segue parada deste lado.");
        }
        else
        {
            _logger.LogInformation(
                "Dispatcher ocioso: owner={Owner}, Sync:DispatcherEnabled={Enabled}. A fila continua com o Next.",
                SyncOwners.ToValue(owner),
                enabled);
        }

        try
        {
            await Task.Delay(Timeout.Infinite, stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }
}
