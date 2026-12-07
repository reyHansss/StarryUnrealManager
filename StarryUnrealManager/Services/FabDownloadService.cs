using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace StarryUnrealManager.Services;

internal sealed class FabDownloadService
{
    private const string FabOrigin = "https://www.fab.com";
    private const int MaxJsonBytes = 32 * 1024 * 1024;
    private static readonly TimeSpan RefreshWindow = TimeSpan.FromMinutes(5);

    private readonly HttpClient _client;
    private readonly FabAuthSession _session;
    private readonly FabOAuthClient _oauth;
    private readonly Uri _fabOrigin;

    internal FabDownloadService(FabAuthSession session, HttpClient? client = null, FabOAuthClient? oauth = null, Uri? fabOrigin = null)
    {
        _session = session;
        _oauth = oauth ?? new FabOAuthClient(client);
        _client = client ?? FabHttp.Client;
        _fabOrigin = fabOrigin ?? new Uri(FabOrigin);
    }

    internal async Task<FabLibraryAsset[]> GetLibraryAsync(CancellationToken cancellationToken)
    {
        var items = new List<FabLibraryAsset>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        var cursor = "";
        var refreshed = false;
        for (var page = 0; page < 500; page++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var uri = BuildLibraryUri(cursor);
            HttpResponseMessage response;
            for (var attempt = 0; ; attempt++)
            {
                response = await SendAuthorizedAsync(HttpMethod.Get, uri, null, cancellationToken).ConfigureAwait(false);
                if (response.StatusCode == HttpStatusCode.Unauthorized && !refreshed)
                {
                    response.Dispose();
                    await RefreshOnceAsync(cancellationToken).ConfigureAwait(false);
                    refreshed = true;
                    continue;
                }
                // Like the extension, a busy or rate-limited page is retried a few times before the refresh fails.
                if ((response.StatusCode == HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500) && attempt < 3)
                {
                    var wait = response.Headers.RetryAfter is { } retry
                        ? retry.Delta ?? (retry.Date - DateTimeOffset.UtcNow) ?? TimeSpan.Zero : TimeSpan.Zero;
                    response.Dispose();
                    await Task.Delay(wait > TimeSpan.Zero ? TimeSpan.FromSeconds(Math.Min(wait.TotalSeconds, 30))
                        : TimeSpan.FromMilliseconds(500 << attempt), cancellationToken).ConfigureAwait(false);
                    continue;
                }
                break;
            }
            using (response)
            {
                if (response.StatusCode != HttpStatusCode.OK)
                    throw Logged("GET", uri, $"HTTP {(int)response.StatusCode}", HttpFailure(response.StatusCode));
                using var json = await ReadJsonAsync(response, "GET", uri, cancellationToken).ConfigureAwait(false);
                FabLibraryPage pageResult;
                try
                {
                    pageResult = ParseLibraryPage(json.RootElement);
                }
                catch (FabFailure ex)
                {
                    throw Logged("GET", uri, ex.Message, ex);
                }
                catch (Exception ex) when (ex is InvalidOperationException or FormatException)
                {
                    // A field of an unexpected type; the library is read again once this is fixed, nothing is lost.
                    AppLogService.Error($"Fab 资产库响应无法解析：GET {FabHttp.Redact(uri)}", ex, "Fab");
                    throw new FabFailure("Fab 资产库返回的数据格式和本应用预期的不一样，没能读出资产列表，详情已写入日志。");
                }
                foreach (var item in pageResult.Items)
                {
                    if (!ids.Add(item.Id))
                        continue;
                    if (items.Count >= 50000)
                        throw new FabFailure("Fab 资产库超过了支持的最大数量。");
                    items.Add(item);
                }
                if (string.IsNullOrEmpty(pageResult.Next))
                    return items.ToArray();
                if (!cursors.Add(pageResult.Next))
                    throw new FabFailure("Fab 资产库分页游标重复。");
                cursor = pageResult.Next;
            }
        }
        throw new FabFailure("Fab 资产库分页超过了支持的最大页数。");
    }

    internal async Task<FabManifestDescriptor> GetManifestDescriptorAsync(
        FabLibraryAsset asset, FabProjectVersion version, CancellationToken cancellationToken)
    {
        if (asset.Versions.All(option => option.ArtifactId != version.ArtifactId))
            throw new FabFailure("所选版本不属于这个 Fab 资产。");
        var body = JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["item_id"] = asset.Id,
            ["namespace"] = asset.Namespace,
            ["platform"] = "Windows"
        });
        var uri = new Uri(_fabOrigin, $"/e/artifacts/{Uri.EscapeDataString(version.ArtifactId)}/manifest");
        var refreshed = false;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            using var response = await SendAuthorizedAsync(HttpMethod.Post, uri, body, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.Unauthorized && !refreshed)
            {
                await RefreshOnceAsync(cancellationToken).ConfigureAwait(false);
                refreshed = true;
                continue;
            }
            if (response.StatusCode != HttpStatusCode.OK)
                throw Logged("POST", uri, $"HTTP {(int)response.StatusCode}", HttpFailure(response.StatusCode));
            using var json = await ReadJsonAsync(response, "POST", uri, cancellationToken).ConfigureAwait(false);
            return FabManifestDescriptor.Parse(json.RootElement);
        }
        throw Logged("POST", uri, "HTTP 401", new FabFailure("Epic 登录已过期（Fab 返回 401），请重新登录。", expired: true));
    }

    private async Task<HttpResponseMessage> SendAuthorizedAsync(HttpMethod method, Uri uri, string? jsonBody,
        CancellationToken cancellationToken)
    {
        var tokens = await GetAccessTokenAsync(cancellationToken).ConfigureAwait(false);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        using var request = new HttpRequestMessage(method, uri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", tokens.AccessToken);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.CacheControl = new CacheControlHeaderValue { NoStore = true };
        if (jsonBody is not null)
            request.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
        try
        {
            return await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw Logged(method.Method, uri, "30 秒没有响应", new FabFailure($"{uri.Host} 30 秒内没有响应。"));
        }
        catch (HttpRequestException ex)
        {
            throw Logged(method.Method, uri, $"{FabHttp.Reason(ex)}（{ex.Message}）", new FabFailure($"无法连接 {uri.Host}：{FabHttp.Reason(ex)}。"));
        }
    }

    private static FabFailure Logged(string method, Uri uri, string outcome, FabFailure failure)
    {
        FabHttp.LogFailure(method, uri, outcome);
        return failure;
    }

    private async Task<FabAuthTokens> GetAccessTokenAsync(CancellationToken cancellationToken)
    {
        var tokens = _session.Snapshot() ?? throw new FabFailure("请先登录 Epic 账号。", expired: true);
        if (tokens.ExpiresAt > DateTimeOffset.UtcNow + RefreshWindow)
            return tokens;
        return await RefreshSessionAsync(tokens, cancellationToken).ConfigureAwait(false);
    }

    private async Task RefreshOnceAsync(CancellationToken cancellationToken)
    {
        var tokens = _session.Snapshot() ?? throw new FabFailure("Epic 登录已过期，请重新登录。", expired: true);
        await RefreshSessionAsync(tokens, cancellationToken).ConfigureAwait(false);
    }

    private async Task<FabAuthTokens> RefreshSessionAsync(FabAuthTokens tokens, CancellationToken cancellationToken)
    {
        if (tokens.RefreshExpiresAt is { } refreshExpires && refreshExpires <= DateTimeOffset.UtcNow)
        {
            _session.SignOut();
            throw new FabFailure("Epic 登录已过期，请重新登录。", expired: true);
        }
        try
        {
            var refreshed = await _oauth.RefreshAsync(tokens.RefreshToken, cancellationToken).ConfigureAwait(false);
            _session.SignIn(refreshed);
            return refreshed;
        }
        catch (FabFailure)
        {
            _session.SignOut();
            throw new FabFailure("Epic 登录已过期，请重新登录。", expired: true);
        }
    }

    private Uri BuildLibraryUri(string cursor)
    {
        var tokens = _session.Snapshot() ?? throw new FabFailure("请先登录 Epic 账号。", expired: true);
        var url = $"{_fabOrigin.GetLeftPart(UriPartial.Authority)}/e/accounts/{Uri.EscapeDataString(tokens.AccountId)}/ue/library?count=100";
        if (!string.IsNullOrEmpty(cursor))
            url += "&cursor=" + Uri.EscapeDataString(cursor);
        return new Uri(url);
    }

    private static async Task<JsonDocument> ReadJsonAsync(HttpResponseMessage response, string method, Uri uri,
        CancellationToken cancellationToken)
    {
        // A page that is not JSON is usually a proxy or Cloudflare page standing in for Fab's answer.
        var mediaType = response.Content.Headers.ContentType?.MediaType ?? "没有类型";
        if (!mediaType.Equals("application/json", StringComparison.OrdinalIgnoreCase))
            throw Logged(method, uri, $"HTTP 200，内容类型 {mediaType}",
                new FabFailure($"Fab 返回的不是数据而是 {mediaType} 页面，可能被代理或 Cloudflare 验证拦下了。"));
        if (response.Content.Headers.ContentLength > MaxJsonBytes || response.Content.Headers.ContentRange is not null)
            throw Logged(method, uri, "响应过大或不完整", new FabFailure("Fab 返回的数据过大或不完整。"));
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var memory = new MemoryStream();
        var buffer = new byte[32 * 1024];
        while (true)
        {
            var read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read == 0)
                break;
            if (memory.Length + read > MaxJsonBytes)
                throw Logged(method, uri, "响应过大", new FabFailure("Fab 返回的数据过大。"));
            memory.Write(buffer, 0, read);
        }
        try { return JsonDocument.Parse(memory.ToArray(), new JsonDocumentOptions { MaxDepth = 32 }); }
        catch (JsonException) { throw Logged(method, uri, "JSON 无效", new FabFailure("Fab 返回的数据不是有效的 JSON。")); }
    }

    internal static FabLibraryPage ParseLibraryPage(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("results", out var results)
            || results.ValueKind != JsonValueKind.Array
            || results.GetArrayLength() > 1000)
            throw new FabFailure("Fab 资产库响应无效。");
        var next = "";
        if (root.TryGetProperty("cursors", out var cursors) && cursors.ValueKind == JsonValueKind.Object
            && cursors.TryGetProperty("next", out var nextElement) && nextElement.ValueKind != JsonValueKind.Null)
        {
            if (nextElement.ValueKind != JsonValueKind.String || nextElement.GetString() is not { Length: <= 4096 } value)
                throw new FabFailure("Fab 资产库分页游标无效。");
            next = value;
        }
        var items = new List<FabLibraryAsset>();
        foreach (var element in results.EnumerateArray())
        {
            if (element.ValueKind != JsonValueKind.Object)
                throw new FabFailure("Fab 资产库包含无效的资产项。");
            var id = FirstString(element, "assetId", "asset_id", "id");
            var ns = FirstString(element, "assetNamespace", "asset_namespace", "namespace");
            if (!SafeId(id) || !SafeId(ns))
                throw new FabFailure("Fab 资产库包含无效的资产标识。");
            var title = FirstString(element, "title", "name");
            var seller = Person(element, "seller") is { Length: > 0 } sellerName ? sellerName : Person(element, "publisher");
            var versions = new List<FabProjectVersion>();
            if (element.TryGetProperty("projectVersions", out var versionArray)
                || element.TryGetProperty("project_versions", out versionArray)
                || element.TryGetProperty("versions", out versionArray))
            {
                if (versionArray.ValueKind != JsonValueKind.Array || versionArray.GetArrayLength() > 256)
                    throw new FabFailure("Fab 资产库包含无效的版本列表。");
                foreach (var versionElement in versionArray.EnumerateArray())
                {
                    if (versionElement.ValueKind != JsonValueKind.Object)
                        continue;
                    var artifact = FirstString(versionElement, "artifactId", "artifact_id", "id");
                    if (!SafeId(artifact))
                        continue;
                    versions.Add(new FabProjectVersion(artifact,
                        StringList(versionElement, "engineVersions", "engine_versions"),
                        StringList(versionElement, "targetPlatforms", "target_platforms")));
                }
            }
            items.Add(new FabLibraryAsset(id, ns, Clip(title, 512) is { Length: > 0 } name ? name : "未命名资产",
                Clip(seller, 512), Clip(FirstString(element, "listingType", "listing_type", "type"), 128).Trim(),
                Clip(FirstString(element, "distributionMethod", "distribution_method"), 128).Trim(), Thumbnail(element), versions.ToArray(),
                ReadListingId(element)));
        }
        return new FabLibraryPage(items.ToArray(), next);
    }

    private static Guid? ReadListingId(JsonElement item)
    {
        if (item.TryGetProperty("customAttributes", out var attributes) && attributes.ValueKind == JsonValueKind.Array)
        {
            foreach (var attribute in attributes.EnumerateArray())
            {
                if (attribute.ValueKind == JsonValueKind.Object
                    && Guid.TryParseExact(FirstString(attribute, "ListingIdentifier"), "D", out var id) && id != Guid.Empty)
                    return id;
            }
        }
        return null;
    }

    private static string Person(JsonElement element, string name) =>
        !element.TryGetProperty(name, out var value) ? ""
        : value.ValueKind == JsonValueKind.Object ? FirstString(value, "name", "displayName", "sellerName")
        : value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";

    // The smallest listed image that still fills a card thumbnail keeps a large library light to load.
    private static string Thumbnail(JsonElement element)
    {
        var images = new List<(string Url, int Width)>();
        void Add(JsonElement image)
        {
            var url = image.ValueKind == JsonValueKind.String ? image.GetString()
                : image.ValueKind == JsonValueKind.Object ? FirstString(image, "url", "src") : null;
            var width = image.ValueKind == JsonValueKind.Object && image.TryGetProperty("width", out var size) ? Pixels(size) : 0;
            if (url is { Length: <= 4096 } && Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps
                && uri.UserInfo.Length == 0)
                images.Add((uri.AbsoluteUri, width));
        }
        if (element.TryGetProperty("images", out var list) && list.ValueKind == JsonValueKind.Array)
            foreach (var image in list.EnumerateArray().Take(32))
                Add(image);
        foreach (var name in new[] { "thumbnail", "thumbnailUrl", "thumbnail_url" })
            if (element.TryGetProperty(name, out var image))
                Add(image);
        return images.Where(image => image.Width >= 300).OrderBy(image => image.Width).Select(image => image.Url).FirstOrDefault()
            ?? images.Select(image => image.Url).FirstOrDefault() ?? "";
    }

    // Fab gives image widths as numbers in some listings and as strings like "1920" in others.
    private static int Pixels(JsonElement size) => size.ValueKind switch
    {
        JsonValueKind.Number when size.TryGetInt32(out var pixels) => pixels,
        JsonValueKind.String when int.TryParse(size.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out var pixels) => pixels,
        _ => 0
    };

    private static string[] StringList(JsonElement element, string camel, string snake)
    {
        if (!element.TryGetProperty(camel, out var value) && !element.TryGetProperty(snake, out value))
            return [];
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() > 256)
            return [];
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String)
                continue;
            var text = Clip(item.GetString() ?? "", 256).Trim();
            if (text.Length > 0 && seen.Add(text))
                result.Add(text);
        }
        return result.ToArray();
    }

    private static string FirstString(JsonElement element, params string[] names)
    {
        foreach (var name in names)
            if (element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String)
                return value.GetString() ?? "";
        return "";
    }

    private static string Clip(string value, int max) => value.Length <= max ? value : value[..max];

    private static bool SafeId(string value) => value.Length is > 0 and <= 256
        && value.All(character => !char.IsControl(character) && !char.IsWhiteSpace(character)
            && character is not '/' and not '\\' and not '?' and not '#');

    private static FabFailure HttpFailure(HttpStatusCode status) => (int)status switch
    {
        401 => new FabFailure("Epic 登录已过期（Fab 返回 401），请重新登录。", expired: true),
        403 => new FabFailure("Fab 返回 403，拒绝了这个账号的请求。"),
        404 => new FabFailure("Fab 返回 404，没有找到这个资源。"),
        429 => new FabFailure("Fab 返回 429，请求太频繁，请稍后再试。"),
        var code and >= 500 => new FabFailure($"Fab 服务出错（HTTP {code}），请稍后再试。"),
        var code => new FabFailure($"Fab 返回 HTTP {code}。")
    };
}

internal sealed record FabLibraryPage(FabLibraryAsset[] Items, string Next);
