using Mkt.Sync.Core.Control;
using Mkt.Sync.Persistence.Control;

namespace Mkt.Sync.Host.Hosting;

/// <summary>
/// Mantém o dono da coleta em memória, relendo <c>sync_control</c> a cada 15 s —
/// o mesmo passo da renovação do lock do dispatcher, para que virar a chave tenha
/// efeito dentro de um lease.
/// </summary>
public sealed class SyncControlReader : BackgroundService
{
    public static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(15);

    private readonly SyncControlStore _store;
    private readonly ILogger<SyncControlReader> _logger;

    // Começa em Next: até a primeira leitura dar certo, o worker não se acha dono.
    private int _owner = (int)SyncOwner.Next;

    public SyncControlReader(SyncControlStore store, ILogger<SyncControlReader> logger)
    {
        _store = store;
        _logger = logger;
    }

    public SyncOwner Owner => (SyncOwner)Volatile.Read(ref _owner);

    /// <summary>
    /// Relê agora. Falha de leitura mantém o último valor conhecido: banco fora do
    /// ar não é a chave ter virado, e quem perde o banco perde também a renovação
    /// do lock, que já devolve a posse ao Next por conta própria.
    /// </summary>
    public async Task<SyncOwner> RefreshAsync(CancellationToken cancellationToken)
    {
        SyncOwner owner;
        try
        {
            owner = await _store.ReadOwnerAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Não consegui ler sync_control; mantendo owner={Owner}.", SyncOwners.ToValue(Owner));
            return Owner;
        }

        var previous = (SyncOwner)Interlocked.Exchange(ref _owner, (int)owner);
        if (previous != owner)
        {
            _logger.LogWarning(
                "Chave virou: owner {Previous} -> {Owner}.",
                SyncOwners.ToValue(previous),
                SyncOwners.ToValue(owner));
        }

        return owner;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await RefreshAsync(stoppingToken);
        _logger.LogInformation("sync_control.owner = {Owner}.", SyncOwners.ToValue(Owner));

        using var timer = new PeriodicTimer(PollInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
                await RefreshAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }
}
