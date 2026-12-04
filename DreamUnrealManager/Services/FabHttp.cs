using System.Net;

namespace DreamUnrealManager.Services;

internal static class FabHttp
{
    // Epic OAuth, the Fab download API and the CDNs share one pooled client, so every chunk reuses warm connections.
    internal static HttpClient Client { get; } = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        AutomaticDecompression = DecompressionMethods.None,
        ConnectTimeout = TimeSpan.FromSeconds(15),
        PooledConnectionIdleTimeout = TimeSpan.FromMinutes(1),
        PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        MaxConnectionsPerServer = 128
    }) { Timeout = Timeout.InfiniteTimeSpan };
}
