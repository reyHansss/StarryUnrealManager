using System.Net;
using System.Text.RegularExpressions;

namespace StarryUnrealManager.Services;

internal static class FabHttp
{
    private static readonly Regex AccountSegment = new("(?<=/accounts/)[^/]+", RegexOptions.CultureInvariant);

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

    // A failed request goes to the log by method, address and outcome. Tokens and cookies never travel in an address;
    // the account id is masked and the query dropped, since CDN queries carry signatures.
    internal static void LogFailure(string method, Uri uri, string outcome) =>
        AppLogService.Warn($"Fab 请求失败：{method} {Redact(uri)} → {outcome}", "Fab");

    internal static string Redact(Uri uri) =>
        $"{uri.Scheme}://{uri.Authority}{AccountSegment.Replace(uri.AbsolutePath, "…")}{(uri.Query.Length > 1 ? "?…" : "")}";

    // Why a request never got an answer, in words a user can act on.
    internal static string Reason(HttpRequestException ex) => ex.HttpRequestError switch
    {
        HttpRequestError.NameResolutionError => "域名解析失败",
        HttpRequestError.ConnectionError => "连接被拒绝或中断",
        HttpRequestError.SecureConnectionError => "TLS 安全连接失败",
        HttpRequestError.ProxyTunnelError => "代理服务器连接失败",
        HttpRequestError.ResponseEnded => "连接在返回结果前断开",
        HttpRequestError.InvalidResponse => "返回的 HTTP 响应无效",
        _ => "网络请求失败"
    };
}
