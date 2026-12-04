using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Web;

namespace StarryUnrealManager.Services;

internal sealed class FabOAuthClient
{
    internal const string ClientId = "34a02cf8f4414e29b15921876da36f9a";
    internal const string ClientSecret = "daafbccc737745039dffe53d94fc76cf";
    internal const string TokenEndpoint = "https://account-public-service-prod03.ol.epicgames.com/account/api/oauth/token";
    internal const string RedirectEndpoint = "https://www.epicgames.com/id/api/redirect";
    internal const string RedirectPath = "/id/api/redirect";
    private const string LauncherUserAgent = "UELauncher/11.0.1-14907503+++Portal+Release-Live Windows/10.0.19041.1.256.64bit";
    private const int MaxTokenResponseBytes = 1024 * 1024;

    private readonly HttpClient _client;

    internal FabOAuthClient(HttpClient? client = null)
    {
        _client = client ?? FabHttp.Client;
    }

    internal static FabLoginRequest CreateLoginRequest()
    {
        var query = HttpUtility.ParseQueryString("");
        query["clientId"] = ClientId;
        query["responseType"] = "code";
        return new FabLoginRequest(new UriBuilder(RedirectEndpoint) { Query = query.ToString() }.Uri);
    }

    internal static bool IsRedirectDocument(Uri? uri) =>
        uri is { Scheme: "https", Host: "www.epicgames.com", IsDefaultPort: true }
        && uri.UserInfo.Length == 0 && uri.Fragment.Length == 0 && uri.AbsolutePath == RedirectPath;

    // A signed-out Epic web session answers with "authorizationCode": null. That only means the login has to be shown.
    internal static string? ParseAuthorizationCode(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("authorizationCode", out var value)
            || value.ValueKind == JsonValueKind.Null)
            return null;
        if (value.ValueKind != JsonValueKind.String || value.GetString() is not { Length: >= 10 and <= 512 } code
            || code.Any(character => char.IsControl(character) || char.IsWhiteSpace(character)))
            throw new FabFailure("Epic 返回了无效的授权码，请重新登录。");
        return code;
    }

    internal async Task<FabAuthTokens> ExchangeAsync(string code, CancellationToken cancellationToken)
    {
        if (code.Length is < 10 or > 512 || code.Any(character => char.IsControl(character) || char.IsWhiteSpace(character)))
            throw new FabFailure("Epic 没有返回有效的授权码，请重试。");

        using var response = await PostTokenAsync(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["token_type"] = "eg1"
        }, cancellationToken).ConfigureAwait(false);
        return await ReadTokenResponseAsync(response, cancellationToken).ConfigureAwait(false);
    }

    internal async Task<FabAuthTokens> RefreshAsync(string refreshToken, CancellationToken cancellationToken)
    {
        if (!FabTokenRules.IsRefreshToken(refreshToken))
            throw new FabFailure("Epic 登录已过期，请重新登录。", expired: true);

        using var response = await PostTokenAsync(new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = refreshToken,
            ["token_type"] = "eg1"
        }, cancellationToken).ConfigureAwait(false);
        return await ReadTokenResponseAsync(response, cancellationToken).ConfigureAwait(false);
    }

    private async Task<HttpResponseMessage> PostTokenAsync(Dictionary<string, string> form, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, TokenEndpoint)
            {
                Content = new FormUrlEncodedContent(form)
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
                Convert.ToBase64String(Encoding.UTF8.GetBytes($"{ClientId}:{ClientSecret}")));
            request.Headers.UserAgent.ParseAdd(LauncherUserAgent);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Headers.CacheControl = new CacheControlHeaderValue { NoStore = true };
            var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.OK)
                return response;
            using (response)
            {
                // Epic names the reason in errorCode, such as an expired or already used code; the body holds no token.
                var errorCode = await ReadErrorCodeAsync(response, timeout.Token).ConfigureAwait(false);
                var status = $"HTTP {(int)response.StatusCode}{(errorCode.Length > 0 ? "，" + errorCode : "")}";
                FabHttp.LogFailure("POST", new Uri(TokenEndpoint), status);
                throw new FabFailure(response.StatusCode == HttpStatusCode.Unauthorized
                    ? $"Epic 登录已过期（{status}），请重新登录。"
                    : $"Epic 登录服务拒绝了令牌请求（{status}）。", response.StatusCode == HttpStatusCode.Unauthorized);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            FabHttp.LogFailure("POST", new Uri(TokenEndpoint), "30 秒没有响应");
            throw new FabFailure("Epic 登录服务 30 秒内没有响应。");
        }
        catch (HttpRequestException ex)
        {
            FabHttp.LogFailure("POST", new Uri(TokenEndpoint), $"{FabHttp.Reason(ex)}（{ex.Message}）");
            throw new FabFailure($"无法连接 Epic 登录服务：{FabHttp.Reason(ex)}。");
        }
    }

    private static async Task<string> ReadErrorCodeAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            if (response.Content.Headers.ContentLength is > 64 * 1024)
                return "";
            var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (text.Length > 64 * 1024)
                return "";
            using var json = JsonDocument.Parse(text);
            return json.RootElement.ValueKind == JsonValueKind.Object && json.RootElement.TryGetProperty("errorCode", out var code)
                && code.ValueKind == JsonValueKind.String && code.GetString() is { Length: <= 200 } value
                && value.All(character => character is >= '!' and <= '~') ? value : "";
        }
        catch (Exception ex) when (ex is JsonException or IOException or HttpRequestException or OperationCanceledException)
        {
            return "";
        }
    }

    private static async Task<FabAuthTokens> ReadTokenResponseAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            if (response.Content.Headers.ContentType?.MediaType is not { } mediaType
                || !mediaType.Equals("application/json", StringComparison.OrdinalIgnoreCase)
                || response.Content.Headers.ContentLength > MaxTokenResponseBytes)
                throw new FabFailure("Epic 登录服务返回了无法识别的响应。");

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var memory = new MemoryStream();
            var buffer = new byte[16 * 1024];
            while (true)
            {
                var read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                if (read == 0)
                    break;
                if (memory.Length + read > MaxTokenResponseBytes)
                    throw new FabFailure("Epic 登录服务返回了过大的响应。");
                memory.Write(buffer, 0, read);
            }
            using var json = JsonDocument.Parse(memory.ToArray(), new JsonDocumentOptions { MaxDepth = 8 });
            return ParseTokens(json.RootElement);
        }
        catch (JsonException)
        {
            throw new FabFailure("Epic 登录服务返回了无效的令牌响应。");
        }
    }

    internal static FabAuthTokens ParseTokens(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
            throw new FabFailure("Epic 登录服务返回了无效的令牌响应。");

        var access = ReadString(root, "access_token");
        var refresh = ReadString(root, "refresh_token");
        var account = ReadString(root, "account_id");
        var display = ReadString(root, "displayName");
        var missing = new List<string>();
        if (access.Length == 0) missing.Add("access_token");
        if (refresh.Length == 0) missing.Add("refresh_token");
        if (account.Length == 0) missing.Add("account_id");
        if (missing.Count > 0)
            throw new FabFailure($"Epic 令牌响应缺少有效字段：{string.Join("、", missing)}。请重新连接下载账号。");
        if (!FabTokenRules.IsAccessToken(access))
            throw new FabFailure($"Epic access_token 未通过格式校验（长度 {access.Length}，上限 {FabTokenRules.MaxTokenLength}）。");
        if (!FabTokenRules.IsRefreshToken(refresh))
            throw new FabFailure($"Epic refresh_token 未通过格式校验（长度 {refresh.Length}，上限 {FabTokenRules.MaxTokenLength}）。");
        if (account.Length > 256 || account.Any(character => character is '/' or '\\' or '?' or '#' || char.IsControl(character)))
            throw new FabFailure("Epic 令牌响应中的 account_id 格式无效。");

        var expiresAt = DateTimeOffset.UtcNow.AddHours(1);
        if (root.TryGetProperty("expires_at", out var expiresText) && expiresText.ValueKind == JsonValueKind.String
            && DateTimeOffset.TryParse(expiresText.GetString(), System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal, out var parsedExpires))
            expiresAt = parsedExpires;
        else if (root.TryGetProperty("expires_in", out var expiresIn) && expiresIn.ValueKind == JsonValueKind.Number
                 && expiresIn.TryGetInt32(out var seconds) && seconds is > 0 and <= 2592000)
            expiresAt = DateTimeOffset.UtcNow.AddSeconds(seconds);
        else
            throw new FabFailure("Epic 登录服务没有返回令牌有效期。");

        DateTimeOffset? refreshExpires = null;
        if (root.TryGetProperty("refresh_expires_at", out var refreshText) && refreshText.ValueKind == JsonValueKind.String
            && DateTimeOffset.TryParse(refreshText.GetString(), System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal, out var parsedRefresh))
            refreshExpires = parsedRefresh;

        return new FabAuthTokens(access!, refresh!, account, display.Length == 0 ? "Epic 用户" : display, expiresAt, refreshExpires);
    }

    private static string ReadString(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";
}
