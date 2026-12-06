namespace Mkt.Sync.Host;

/// <summary>
/// Peças comuns aos seis CLIs de coleta.
/// </summary>
internal static class SyncCli
{
    /// <summary>
    /// Ctrl-C passa a encerrar o run depois do dia em andamento, em vez de matar o
    /// processo no meio de uma gravação. O segundo Ctrl-C encerra na hora, como antes.
    /// </summary>
    public static CancelListener ListenForCancel(string tag) => new(tag);
}

/// <summary>
/// Assina <see cref="Console.CancelKeyPress"/> enquanto o run existe e desassina no
/// fim — um handler sobrevivente chamaria <c>Cancel</c> num token já descartado.
/// </summary>
internal sealed class CancelListener : IDisposable
{
    private readonly CancellationTokenSource _cancellation = new();
    private readonly ConsoleCancelEventHandler _handler;

    public CancelListener(string tag)
    {
        _handler = (_, eventArgs) =>
        {
            if (_cancellation.IsCancellationRequested)
                return;
            eventArgs.Cancel = true;
            Console.Error.WriteLine($"[{tag}] Interrompendo depois do dia em andamento. Ctrl-C de novo encerra na hora.");
            _cancellation.Cancel();
        };
        Console.CancelKeyPress += _handler;
    }

    public CancellationToken Token => _cancellation.Token;

    public void Dispose()
    {
        Console.CancelKeyPress -= _handler;
        _cancellation.Dispose();
    }
}
