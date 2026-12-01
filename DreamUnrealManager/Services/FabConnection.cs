using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace DreamUnrealManager.Services;

internal sealed record FabEndpoints(Uri Manifest, Uri Authorize, Uri Token);
internal sealed class FabSession
{
    private string? _accessToken;
    private DateTimeOffset _expires;

    public string? AccessToken
    {
        get
        {
            if (DateTimeOffset.UtcNow >= _expires)
                SignOut();
            return _accessToken;
        }
    }

    public void SignIn(string accessToken, DateTimeOffset expires) => (_accessToken, _expires) = (accessToken, expires);

    public void SignOut() => (_accessToken, _expires) = (null, default);
}

internal sealed class FabFailure(string message, bool expired = false) : Exception(message)
{
    public bool Expired { get; } = expired;
}

internal static class FabConnection
{
    public static FabEndpoints? Endpoints { get; } = LoadEndpoints();
    public static FabSession Session { get; } = new();
    public static HttpClient Client => SharedClient.Value;

    private static readonly Lazy<HttpClient> SharedClient = new(() =>
    {
        X509Certificate2? fixture = null;
#if FAB_FIXTURE_TLS
        using var certificate = typeof(FabConnection).Assembly.GetManifestResourceStream("FabFixtureCertificate.cer")!;
        using var bytes = new MemoryStream();
        certificate.CopyTo(bytes);
        fixture = new X509Certificate2(bytes.ToArray());
#endif
        return new HttpClient(CreateHandler(fixture)) { Timeout = Timeout.InfiniteTimeSpan };
    });

    public static SocketsHttpHandler CreateHandler(X509Certificate2? fixture = null)
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            ConnectTimeout = TimeSpan.FromSeconds(15),
            MaxResponseHeadersLength = 32,
            ActivityHeadersPropagator = null
        };
        if (fixture is not null)
        {
            handler.UseProxy = false;
            handler.SslOptions.CertificateChainPolicy = new X509ChainPolicy
            {
                TrustMode = X509ChainTrustMode.CustomRootTrust,
                CustomTrustStore = { fixture },
                RevocationMode = X509RevocationMode.NoCheck
            };
        }
        return handler;
    }

    private static FabEndpoints? LoadEndpoints()
    {
        if (!FabOAuthOptions.ForBuild.IsValid)
            return null;
        var settings = typeof(FabConnection).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>();
        string? Read(string name) => settings.FirstOrDefault(setting => setting.Key == name)?.Value;
        var manifest = HttpsUri(Read("FabManifestServiceUrl"), allowQuery: false);
        var authorize = HttpsUri(Read("FabOAuthAuthorizeUrl"), allowQuery: false);
        var token = HttpsUri(Read("FabOAuthTokenUrl"), allowQuery: false);
        return manifest is null || authorize is null || token is null
            ? null
            : new FabEndpoints(new Uri(manifest.AbsoluteUri.TrimEnd('/') + "/"), authorize, token);
    }

    public static Uri? HttpsUri(string? text, bool allowQuery)
    {
        const string scheme = "https://";
        if (text is null || text.Length > 4096 || !text.StartsWith(scheme, StringComparison.OrdinalIgnoreCase)
            || text.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c is '\\' or '#')
            || (!allowQuery && text.Contains('?'))
            || !Uri.TryCreate(text, UriKind.Absolute, out var uri) || !uri.IsWellFormedOriginalString()
            || uri.HostNameType is not (UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6)
            || uri.GetLeftPart(UriPartial.Authority).Contains('@')
            || text[scheme.Length..].Split('/', '?')[0].Contains('@'))
            return null;
        return uri;
    }

    public static bool ValidBearer(string token) => token.Length is > 0 and <= 4096
        && Regex.IsMatch(token, "\\A[A-Za-z0-9._~+/-]+=*\\z");

    public static async Task<JsonDocument> ReadJsonAsync(HttpClient client, HttpRequestMessage request, bool oauth,
        int maxBytes, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.OK)
                throw ResponseError(response.StatusCode, oauth);

            if (response.Content.Headers.ContentType?.MediaType is not string type
                || !type.Equals("application/json", StringComparison.OrdinalIgnoreCase)
                || (response.Content.Headers.ContentType.CharSet?.Trim('"') is string charset
                    && !charset.Equals("utf-8", StringComparison.OrdinalIgnoreCase))
                || response.Content.Headers.ContentLength > maxBytes || !IsWholeIdentityResponse(response))
                throw InvalidJson(oauth);

            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            var bytes = new byte[maxBytes + 1];
            var length = await stream.ReadAtLeastAsync(bytes, bytes.Length, false, timeout.Token).ConfigureAwait(false);
            if (length == bytes.Length)
                throw InvalidJson(oauth);
            return JsonDocument.Parse(bytes.AsMemory(0, length), new JsonDocumentOptions { MaxDepth = 8 });
        }
        catch (JsonException)
        {
            throw InvalidJson(oauth);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new FabFailure(oauth ? "令牌请求超时。" : "清单服务请求超时。");
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException)
        {
            throw new FabFailure(oauth ? "无法连接 OAuth 令牌端点。请检查服务和 TLS 证书。" : "无法连接清单服务。请检查服务和 TLS 证书。");
        }
    }

    public static bool IsWholeIdentityResponse(HttpResponseMessage response) => response.Content.Headers.ContentRange is null
        && response.Content.Headers.ContentEncoding.All(encoding => encoding.Equals("identity", StringComparison.OrdinalIgnoreCase));

    public static FabFailure InvalidJson(bool oauth = false) => new(oauth ? "OAuth 令牌响应不符合约定。" : "清单服务响应不符合约定。");

    private static FabFailure ResponseError(HttpStatusCode status, bool oauth) => status switch
    {
        >= HttpStatusCode.MultipleChoices and < HttpStatusCode.BadRequest => new FabFailure("服务返回了重定向。"),
        _ when oauth => new FabFailure("OAuth 服务拒绝了令牌交换。请检查应用注册和 scope。"),
        HttpStatusCode.Unauthorized => new FabFailure("下载会话无效或已过期，请重新登录。", expired: true),
        HttpStatusCode.Forbidden => new FabFailure("当前账号无权读取这个资源。"),
        HttpStatusCode.NotFound => new FabFailure("服务未找到这个资源或 UE 版本。"),
        _ => new FabFailure($"清单服务请求失败（HTTP {(int)status}）。")
    };
}
