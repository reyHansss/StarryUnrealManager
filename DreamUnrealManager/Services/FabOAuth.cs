using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Web;

namespace DreamUnrealManager.Services;

internal sealed class FabOAuth
{
    internal const string CallbackPath = "/fab/oauth/callback";
    private static readonly HttpClient Client = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        ConnectTimeout = TimeSpan.FromSeconds(15),
        MaxResponseHeadersLength = 32,
        ActivityHeadersPropagator = null
    }) { Timeout = Timeout.InfiniteTimeSpan };

    private readonly FabOAuthEndpoints _endpoints;
    private readonly FabOAuthSettings _settings;
    private readonly HttpClient _client;

    private FabOAuth(FabOAuthEndpoints endpoints, FabOAuthSettings settings, HttpClient client)
        => (_endpoints, _settings, _client) = (endpoints, settings, client);

    internal static FabOAuth? CreateForBuild() =>
        Create(FabOAuthOptions.ReadBuildEndpoints(), FabOAuthOptions.ForBuild);

    internal static FabOAuth? Create(FabOAuthEndpoints? endpoints, FabOAuthSettings settings, HttpClient? client = null) =>
        endpoints is not null && settings.IsValid ? new(endpoints, settings, client ?? Client) : null;

    public async Task<(string Token, DateTimeOffset Expires)> SignInAsync(
        Func<Uri, Task> openBrowser, CancellationToken cancellationToken)
    {

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(3));
        var listener = new TcpListener(IPAddress.Loopback, 0) { ExclusiveAddressUse = true };
        try
        {
            timeout.Token.ThrowIfCancellationRequested();
            listener.Start(backlog: 4);
            var redirect = $"http://{listener.LocalEndpoint}{CallbackPath}";
            var state = Base64Url(RandomNumberGenerator.GetBytes(32));
            var verifier = Base64Url(RandomNumberGenerator.GetBytes(32));
            var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
            var query = HttpUtility.ParseQueryString("");
            query["response_type"] = "code";
            query["client_id"] = _settings.ClientId;
            if (_settings.Scope.Length > 0)
                query["scope"] = _settings.Scope;
            query["redirect_uri"] = redirect;
            query["state"] = state;
            query["code_challenge"] = challenge;
            query["code_challenge_method"] = "S256";
            try
            {
                await openBrowser(new UriBuilder(_endpoints.Authorize) { Query = query.ToString() }.Uri)
                    .WaitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                throw new FabOAuthFailure("无法打开系统浏览器。");
            }

            var code = await ReceiveCodeAsync(listener, new Uri(redirect).Authority, state, timeout.Token).ConfigureAwait(false);
            listener.Stop();
            using var request = new HttpRequestMessage(HttpMethod.Post, _endpoints.Token)
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["grant_type"] = "authorization_code",
                    ["client_id"] = _settings.ClientId,
                    ["code"] = code,
                    ["redirect_uri"] = redirect,
                    ["code_verifier"] = verifier
                })
            };
            using var json = await ReadTokenResponseAsync(request, timeout.Token).ConfigureAwait(false);
            return ReadToken(json.RootElement, _settings);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new FabOAuthFailure("浏览器登录超时。请重新登录。");
        }
        catch (SocketException)
        {
            throw new FabOAuthFailure("无法打开本机 OAuth 回调监听。");
        }
        finally
        {
            listener.Stop();
        }
    }

    private static async Task<string> ReceiveCodeAsync(TcpListener listener, string host, string state, CancellationToken cancellationToken)
    {
        while (true)
        {
            using var connection = await listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
            using var socketTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            socketTimeout.CancelAfter(TimeSpan.FromSeconds(3));
            var stream = connection.GetStream();
            try
            {
                var target = await ReadRequestTargetAsync(stream, host, socketTimeout.Token).ConfigureAwait(false);
                if (target is null || !target.StartsWith(CallbackPath + "?", StringComparison.Ordinal))
                {
                    await ReplyAsync(stream, "404 Not Found", "OAuth callback only.", socketTimeout.Token).ConfigureAwait(false);
                    continue;
                }

                var query = HttpUtility.ParseQueryString(target[(CallbackPath.Length + 1)..]);
                var states = query.GetValues("state");
                if (states is not [var received] || received.Length != state.Length
                    || !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(received), Encoding.ASCII.GetBytes(state)))
                    throw new FabOAuthFailure("OAuth 回调的 state 无效。请重新登录。");

                if (query.GetValues("error") is not null)
                    throw new FabOAuthFailure("浏览器登录未获得授权。");
                if (query.GetValues("code") is not [var code] || code.Length is 0 or > 2048 || code.Any(c => c is < '!' or > '~'))
                    throw new FabOAuthFailure("OAuth 回调缺少有效授权码。");

                await ReplyAsync(stream, "200 OK", "Callback received. Return to Dream Unreal Manager.", socketTimeout.Token).ConfigureAwait(false);
                return code;
            }
            catch (FabOAuthFailure)
            {
                try { await ReplyAsync(stream, "400 Bad Request", "Authorization failed. Return to Dream Unreal Manager.", socketTimeout.Token).ConfigureAwait(false); }
                catch (Exception ex) when (ex is IOException or OperationCanceledException) { }
                throw;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { }
            catch (IOException) { }
        }
    }

    private static async Task<string?> ReadRequestTargetAsync(NetworkStream stream, string host, CancellationToken token)
    {
        var bytes = new byte[8192];
        var used = 0;
        while (used < bytes.Length)
        {
            var count = await stream.ReadAsync(bytes.AsMemory(used), token).ConfigureAwait(false);
            if (count == 0)
                return null;
            var index = bytes.AsSpan(Math.Max(0, used - 3), count + Math.Min(used, 3)).IndexOf("\r\n\r\n"u8);
            if (index >= 0)
            {
                var lines = Encoding.ASCII.GetString(bytes, 0, Math.Max(0, used - 3) + index).Split("\r\n");
                var request = lines[0].Split(' ');
                var hosts = lines.Skip(1).Where(line => line.StartsWith("Host:", StringComparison.OrdinalIgnoreCase)).ToArray();
                return request is ["GET", var target, "HTTP/1.1"] && hosts is [var header]
                    && header[5..].Trim().Equals(host, StringComparison.OrdinalIgnoreCase)
                    && target.All(c => c is >= '!' and <= '~' and not '#') ? target : null;
            }
            used += count;
        }
        return null;
    }

    private static ValueTask ReplyAsync(NetworkStream stream, string status, string text, CancellationToken token) =>
        stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nContent-Type: text/plain; charset=utf-8\r\nContent-Length: {text.Length}\r\nCache-Control: no-store\r\nReferrer-Policy: no-referrer\r\nConnection: close\r\n\r\n{text}"), token);

    private static (string Token, DateTimeOffset Expires) ReadToken(JsonElement json, FabOAuthSettings settings)
    {
        if (json.ValueKind != JsonValueKind.Object)
            throw InvalidTokenResponse();
        var fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var field in json.EnumerateObject())
            if (!fields.TryAdd(field.Name, field.Value))
                throw InvalidTokenResponse();
        var token = fields.GetValueOrDefault("access_token");
        var type = fields.GetValueOrDefault("token_type");
        var expires = fields.GetValueOrDefault("expires_in");
        try
        {
            if (token.ValueKind != JsonValueKind.String || token.GetString() is not string value || !ValidBearer(value)
                || type.ValueKind != JsonValueKind.String || !string.Equals(type.GetString(), "Bearer", StringComparison.OrdinalIgnoreCase)
                || expires.ValueKind != JsonValueKind.Number || !expires.TryGetInt32(out var seconds) || seconds is <= 0 or > 2592000)
                throw InvalidTokenResponse();
            if (fields.TryGetValue("scope", out var scope)
                && (scope.ValueKind != JsonValueKind.String || scope.GetString() is not string grantedScope
                    || !FabOAuthSettings.IsValidScope(grantedScope)
                    || (settings.Scope.Length > 0 && settings.Scope.Split(' ').Except(grantedScope.Split(' '), StringComparer.Ordinal).Any())))
                throw new FabOAuthFailure("OAuth 授权未包含设置要求的 scope。");
            return (value, DateTimeOffset.UtcNow.AddSeconds(seconds));
        }
        catch (InvalidOperationException)
        {
            throw InvalidTokenResponse();
        }
    }

    private static bool ValidBearer(string token) => token.Length is > 0 and <= 4096
        && Regex.IsMatch(token, "\\A[A-Za-z0-9._~+/-]+=*\\z");

    private async Task<JsonDocument> ReadTokenResponseAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        const int maxBytes = 16 * 1024;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.OK)
                throw new FabOAuthFailure("OAuth 服务拒绝了令牌交换。请检查应用注册和 scope。");

            if (response.Content.Headers.ContentType?.MediaType is not string type
                || !type.Equals("application/json", StringComparison.OrdinalIgnoreCase)
                || (response.Content.Headers.ContentType.CharSet?.Trim('"') is string charset
                    && !charset.Equals("utf-8", StringComparison.OrdinalIgnoreCase))
                || response.Content.Headers.ContentLength > maxBytes || !IsWholeIdentityResponse(response))
                throw InvalidTokenResponse();

            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            var bytes = new byte[maxBytes + 1];
            var length = await stream.ReadAtLeastAsync(bytes, bytes.Length, false, timeout.Token).ConfigureAwait(false);
            if (length == bytes.Length)
                throw InvalidTokenResponse();
            return JsonDocument.Parse(bytes.AsMemory(0, length), new JsonDocumentOptions { MaxDepth = 8 });
        }
        catch (JsonException)
        {
            throw InvalidTokenResponse();
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new FabOAuthFailure("令牌请求超时。");
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException)
        {
            throw new FabOAuthFailure("无法连接 OAuth 令牌端点。请检查 TLS 证书和网络。");
        }
    }

    private static bool IsWholeIdentityResponse(HttpResponseMessage response) => response.Content.Headers.ContentRange is null
        && response.Content.Headers.ContentEncoding.All(encoding => encoding.Equals("identity", StringComparison.OrdinalIgnoreCase));

    private static FabOAuthFailure InvalidTokenResponse() => new("OAuth 令牌响应不符合约定。");

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
