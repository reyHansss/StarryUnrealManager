using System.Diagnostics;
using System.Formats.Tar;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace DreamUnrealManager.Services;

internal sealed record FabAsset(string Id, string Name);
internal sealed record FabProgress(long Received, long Total, bool Saving);
internal sealed record FabOutput(string Path, bool CleanupSucceeded);

internal sealed class FabDownloadService(Uri service, HttpClient client)
{
    private const int JsonLimit = 1024 * 1024;
    private const int FileLimit = 1024;
    private const long GiB = 1024L * 1024 * 1024;
    private static readonly Regex AssetIdPattern = new("\\A[A-Za-z0-9][A-Za-z0-9_-]{0,63}\\z");
    private static readonly Regex VersionPattern = new("\\A[1-9][0-9]?\\.(0|[1-9][0-9]?)(\\.(0|[1-9][0-9]?))?\\z");
    private static readonly Regex ReservedName = new("\\A(CON|PRN|AUX|NUL|CONIN\\$|CONOUT\\$|CLOCK\\$|COM[0-9¹²³]|LPT[0-9¹²³])\\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public Task<FabAsset[]> GetLibraryAsync(string token, CancellationToken cancellationToken) =>
        QueryAsync("v1/assets", token, json =>
        {
            var assets = ReadArray(Fields(json, "assets")[0], 1024);
            var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            return assets.Select(asset =>
            {
                var fields = Fields(asset, "id", "name");
                var id = ReadString(fields[0], 64);
                var name = ReadString(fields[1], 160);
                if (!AssetIdPattern.IsMatch(id) || !ids.Add(id) || string.IsNullOrWhiteSpace(name) || name.Any(char.IsControl))
                    throw FabConnection.InvalidJson();
                return new FabAsset(id, name);
            }).ToArray();
        }, cancellationToken);

    public Task<string[]> GetVersionsAsync(string assetId, string token, CancellationToken cancellationToken)
    {
        if (!AssetIdPattern.IsMatch(assetId))
            throw FabConnection.InvalidJson();
        return QueryAsync($"v1/assets/{assetId}/versions", token, json =>
        {
            var fields = Fields(json, "assetId", "versions");
            if (ReadString(fields[0], 64) != assetId)
                throw FabConnection.InvalidJson();
            var versions = ReadArray(fields[1], 128).Select(item => ReadString(item, 8)).ToArray();
            if (versions.Any(version => !VersionPattern.IsMatch(version)) || versions.Distinct().Count() != versions.Length)
                throw FabConnection.InvalidJson();
            return versions;
        }, cancellationToken);
    }

    public async Task<FabOutput> DownloadAsync(string assetId, string version, string token, string folder,
        IProgress<FabProgress>? progress, CancellationToken cancellationToken)
    {
        if (!AssetIdPattern.IsMatch(assetId) || !VersionPattern.IsMatch(version))
            throw FabConnection.InvalidJson();
        using var job = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        job.CancelAfter(TimeSpan.FromHours(2));
        try
        {
            var files = await QueryAsync($"v1/assets/{assetId}/versions/{version}/manifest", token,
                json => ReadManifest(json, assetId, version), job.Token).ConfigureAwait(false);
            return await SaveAsync(files, folder, $"Fab-{assetId.ToLowerInvariant()}-UE-{version}.tar", progress, job.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new FabFailure("下载任务超时。");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw new FabFailure("无法写入或保存 TAR，请检查磁盘空间、目录权限和文件系统。");
        }
    }

    private async Task<T> QueryAsync<T>(string route, string token, Func<JsonElement, T> parse, CancellationToken cancellationToken)
    {
        if (!FabConnection.ValidBearer(token))
            throw new FabFailure("下载会话无效或已过期，请重新登录。", expired: true);
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(service, route));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var json = await FabConnection.ReadJsonAsync(client, request, oauth: false, JsonLimit, cancellationToken).ConfigureAwait(false);
        try { return parse(json.RootElement); }
        catch (InvalidOperationException) { throw FabConnection.InvalidJson(); }
    }

    private static ManifestFile[] ReadManifest(JsonElement json, string assetId, string version)
    {
        var fields = Fields(json, "assetId", "version", "files");
        if (ReadString(fields[0], 64) != assetId || ReadString(fields[1], 8) != version)
            throw FabConnection.InvalidJson();
        var files = ReadArray(fields[2], FileLimit);
        var paths = new Dictionary<string, (string Exact, bool File)>(StringComparer.OrdinalIgnoreCase);
        var result = new List<ManifestFile>();
        long total = 0;
        foreach (var file in files)
        {
            var items = Fields(file, "path", "url", "length", "sha256");
            var path = ReadString(items[0], 512);
            CheckPath(path, paths);
            var url = FabConnection.HttpsUri(ReadString(items[1], 4096), allowQuery: true);
            var hash = ReadString(items[3], 64);
            if (url is null || items[2].ValueKind != JsonValueKind.Number || !items[2].TryGetInt64(out var length)
                || length is < 0 or > 20 * GiB || (total += length) > 100 * GiB
                || hash.Length != 64 || !hash.All(Uri.IsHexDigit))
                throw FabConnection.InvalidJson();
            result.Add(new ManifestFile(path, url, length, Convert.FromHexString(hash)));
        }
        return result.Count > 0 ? result.ToArray() : throw FabConnection.InvalidJson();
    }

    private static void CheckPath(string path, Dictionary<string, (string Exact, bool File)> paths)
    {
        var parts = path.Split('/');
        if (parts.Length > 16)
            throw new FabFailure("清单包含不安全的文件路径。");
        var prefix = "";
        for (var i = 0; i < parts.Length; i++)
        {
            var part = parts[i];
            if (part.Length is 0 or > 128 || part[0] == ' ' || part[^1] is '.' or ' '
                || part.Any(c => char.IsControl(c) || "\\:<>\"|?*".Contains(c))
                || ReservedName.IsMatch(part.Split('.')[0].TrimEnd(' ')))
                throw new FabFailure("清单包含不安全的文件路径。");
            prefix = i == 0 ? part : prefix + "/" + part;
            var isFile = i == parts.Length - 1;
            if (!paths.TryAdd(prefix, (prefix, isFile))
                && (isFile || paths[prefix].File || paths[prefix].Exact != prefix))
                throw new FabFailure("清单包含重名或大小写冲突的文件路径。");
        }
    }

    private async Task<FabOutput> SaveAsync(ManifestFile[] files, string folder, string outputName,
        IProgress<FabProgress>? progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var total = files.Sum(file => file.Length);
        long received = 0;
        var pulse = Stopwatch.StartNew();
        progress?.Report(new FabProgress(0, total, Saving: false));
        var workspace = new FabDownloadDirectory(folder, outputName);
        FileStream? archive = null;
        try
        {
            archive = workspace.OpenArchive();
            await using (var payload = workspace.OpenPayload())
            await using (var writer = new TarWriter(archive, TarEntryFormat.Pax, leaveOpen: true))
            {
                var buffer = new byte[128 * 1024];
                foreach (var file in files)
                {
                    payload.Position = 0;
                    payload.SetLength(0);
                    await ReadFileAsync(file, payload, buffer, count =>
                    {
                        received += count;
                        if (pulse.ElapsedMilliseconds >= 100)
                        {
                            progress?.Report(new FabProgress(received, total, Saving: false));
                            pulse.Restart();
                        }
                    }, token).ConfigureAwait(false);
                    payload.Position = 0;
                    var entry = new PaxTarEntry(TarEntryType.RegularFile, file.Path) { DataStream = payload };
                    await writer.WriteEntryAsync(entry, token).ConfigureAwait(false);
                }
            }
            progress?.Report(new FabProgress(total, total, Saving: true));
            await archive.FlushAsync(token).ConfigureAwait(false);
            workspace.Publish(token);
        }
        catch
        {
            workspace.Dispose();
            if (!workspace.CleanupSucceeded)
                throw new FabFailure("下载未保存。本次暂存内容无法完全清理，请检查所选目录。");
            throw;
        }
        finally
        {
            workspace.Dispose();
            archive?.Dispose();
        }
        return new FabOutput(workspace.OutputPath, workspace.CleanupSucceeded);
    }

    private async Task ReadFileAsync(ManifestFile file, FileStream destination, byte[] buffer, Action<int> update, CancellationToken token)
    {
        using var transfer = CancellationTokenSource.CreateLinkedTokenSource(token);
        transfer.CancelAfter(TimeSpan.FromMinutes(30));
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(transfer.Token);
        idle.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, file.Url);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, idle.Token).ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.OK)
                throw new FabFailure(response.StatusCode switch
                {
                    HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.Gone => "文件地址无权访问或已过期，请重新下载以获取新清单。",
                    >= HttpStatusCode.MultipleChoices and < HttpStatusCode.BadRequest => "文件服务返回了重定向。",
                    _ => $"文件服务请求失败（HTTP {(int)response.StatusCode}）。"
                });
            if (!FabConnection.IsWholeIdentityResponse(response) || (response.Content.Headers.ContentLength is long length && length != file.Length))
                throw new FabFailure("文件响应格式或长度与清单不符。");

            await using var source = await response.Content.ReadAsStreamAsync(idle.Token).ConfigureAwait(false);
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long downloaded = 0;
            while (true)
            {
                idle.CancelAfter(TimeSpan.FromSeconds(30));
                var count = await source.ReadAsync(buffer.AsMemory(), idle.Token).ConfigureAwait(false);
                if (count == 0)
                    break;
                if ((downloaded += count) > file.Length)
                    throw new FabFailure("文件长度与清单不符。");
                sha.AppendData(buffer.AsSpan(0, count));
                await destination.WriteAsync(buffer.AsMemory(0, count), idle.Token).ConfigureAwait(false);
                update(count);
            }
            if (downloaded != file.Length || !CryptographicOperations.FixedTimeEquals(sha.GetHashAndReset(), file.Hash))
                throw new FabFailure("文件长度或 SHA-256 校验失败。");
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new FabFailure("文件连接或传输超时。");
        }
        catch (Exception ex) when (ex is HttpRequestException or HttpIOException)
        {
            throw new FabFailure("文件传输中断。请检查网络和 TLS 证书。");
        }
    }

    private static JsonElement[] Fields(JsonElement element, params string[] names)
    {
        if (element.ValueKind != JsonValueKind.Object)
            throw FabConnection.InvalidJson();
        var values = new JsonElement[names.Length];
        foreach (var field in element.EnumerateObject())
        {
            var index = Array.IndexOf(names, field.Name);
            if (index < 0 || values[index].ValueKind != JsonValueKind.Undefined)
                throw FabConnection.InvalidJson();
            values[index] = field.Value;
        }
        return values.Any(value => value.ValueKind == JsonValueKind.Undefined) ? throw FabConnection.InvalidJson() : values;
    }

    private static JsonElement.ArrayEnumerator ReadArray(JsonElement value, int max) =>
        value.ValueKind == JsonValueKind.Array && value.GetArrayLength() <= max ? value.EnumerateArray() : throw FabConnection.InvalidJson();

    private static string ReadString(JsonElement value, int max) => value.ValueKind == JsonValueKind.String
        && value.GetString() is { Length: > 0 } text && text.Length <= max ? text : throw FabConnection.InvalidJson();

    private sealed record ManifestFile(string Path, Uri Url, long Length, byte[] Hash);
}
