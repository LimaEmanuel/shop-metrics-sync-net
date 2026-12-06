using System.Net;

namespace Mkt.Sync.Core.Http;

/// <summary>
/// Fábrica única do <see cref="HttpClient"/> das coletas de e-commerce.
///
/// O handler padrão do .NET não envia <c>Accept-Encoding</c> e não descomprime,
/// ao contrário do <c>fetch</c> do Node que o sync TypeScript usa. Os seis CLIs
/// criavam <c>new HttpClient { Timeout = Timeout.InfiniteTimeSpan }</c> e por isso
/// baixavam JSON cru onde o TS baixava gzip.
///
/// O timeout infinito é mantido de propósito: cada cliente já aplica o seu próprio
/// timeout por requisição com um <see cref="CancellationTokenSource"/> encadeado
/// (40 s na VTEX, Uappi, Uoou, Nuvemshop e Tray; 30 s na Shopify).
/// </summary>
public static class SyncHttp
{
    public static readonly TimeSpan ConnectionLifetime = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan IdleTimeout = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(15);

    /// <param name="maxConnectionsPerServer">
    /// Teto de sockets por host. Não substitui os semáforos de cada estágio, que
    /// continuam sendo quem limita a concorrência: serve para o pico da VTEX não
    /// abrir centenas de conexões novas, cada uma com handshake TLS.
    /// </param>
    /// <param name="http2">
    /// Desliga HTTP/2 numa plataforma sem mexer nas outras. Com ele ligado a
    /// política é <see cref="HttpVersionPolicy.RequestVersionOrLower"/>, então um
    /// endpoint que só fale HTTP/1.1 continua funcionando.
    /// </param>
    public static HttpClient Create(int maxConnectionsPerServer, bool http2 = true)
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
            PooledConnectionLifetime = ConnectionLifetime,
            PooledConnectionIdleTimeout = IdleTimeout,
            ConnectTimeout = ConnectTimeout,
            MaxConnectionsPerServer = Math.Max(1, maxConnectionsPerServer),
            EnableMultipleHttp2Connections = true,
        };

        var client = new HttpClient(handler, disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };

        if (http2)
        {
            client.DefaultRequestVersion = HttpVersion.Version20;
            client.DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower;
        }

        return client;
    }
}
