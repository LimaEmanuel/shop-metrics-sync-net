namespace Mkt.Sync.Host.Hosting;

/// <summary>
/// Processo do dispatcher no mesmo host da API.
/// Enquanto <c>Sync:DispatcherEnabled</c> estiver falso, não toca na fila.
/// </summary>
public sealed class DispatcherWorker : BackgroundService
{
    private readonly ILogger<DispatcherWorker> _logger;
    private readonly IConfiguration _configuration;

    public DispatcherWorker(ILogger<DispatcherWorker> logger, IConfiguration configuration)
    {
        _logger = logger;
        _configuration = configuration;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_configuration.GetValue("Sync:DispatcherEnabled", false))
        {
            _logger.LogInformation("Dispatcher desligado (Sync:DispatcherEnabled=false).");
            return;
        }

        _logger.LogInformation("Dispatcher ainda sem implementação.");
        try
        {
            await Task.Delay(Timeout.Infinite, stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }
}
