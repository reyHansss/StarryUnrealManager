using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace DreamUnrealManager.Services;

internal sealed record FabDownloadProgress(long Completed, long Total, string File, long ReceivedBytes = 0);

internal sealed class FabAssetDownloader(HttpClient? client = null)
{
    private const int MaxConcurrentChunks = 6;
    private const long PrefetchMemoryBudget = 256L * 1024 * 1024;
    private static readonly HttpClient CdnClient = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        ConnectTimeout = TimeSpan.FromSeconds(15)
    }) { Timeout = Timeout.InfiniteTimeSpan };
    private readonly HttpClient _client = client ?? CdnClient;

    internal async Task<string> DownloadAsync(FabManifestDescriptor descriptor, string folder, string title,
        IProgress<FabDownloadProgress>? progress, CancellationToken token)
    {
        var root = Path.GetFullPath(folder);
        CheckDirectories(root);
        if (!Directory.Exists(root)) throw new FabFailure("Fab 下载目录不存在，请在设置中重新选择。");
        FabBuildPatch? manifest = null;
        foreach (var candidate in descriptor.Candidates)
        {
            try
            {
                var bytes = await FetchAsync(candidate.ManifestUrl, FabBuildPatch.MaxManifestBytes, token).ConfigureAwait(false);
                manifest = await Task.Run(() => FabBuildPatch.Parse(bytes, token), token).ConfigureAwait(false);
                break;
            }
            catch (FabFailure) { }
        }
        if (manifest is null) throw new FabFailure("无法从 Fab CDN 读取有效下载清单，请重试。");
        ValidatePaths(manifest.Files.Select(file => file.Name));
        var total = manifest.Files.Sum(file => file.Size);
        var chunks = manifest.Chunks.ToDictionary(chunk => chunk.Guid, StringComparer.Ordinal);
        var uses = manifest.Files.SelectMany(file => file.Parts).GroupBy(part => part.Guid)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
        var chunkOrder = manifest.Files.SelectMany(file => file.Parts).Select(part => part.Guid).Distinct(StringComparer.Ordinal).ToArray();
        var networkSize = uses.Keys.Sum(guid => chunks[guid].Size);
        if (networkSize > 512L * 1024 * 1024 * 1024) throw new FabFailure("Fab 下载超过了支持的最大尺寸。");
        var stage = Path.Combine(root, ".fab-" + Guid.NewGuid().ToString("N") + ".partial");
        var content = Path.Combine(stage, "files");
        var cache = Path.Combine(stage, "chunks");
        var name = Regex.Replace(title, "[<>:\"/\\\\|?*\\p{C}]", "_").Trim().TrimEnd('.');
        if (name.Length == 0) name = "FabAsset";
        name = string.Concat(name.EnumerateRunes().Take(60).Select(rune => rune.ToString()));
        var destination = Path.Combine(root, name + "__" + Guid.NewGuid().ToString("N"));
        long completed = 0;
        long received = 0;
        long reservedBytes = 0;
        var nextChunk = 0;
        using var prefetch = CancellationTokenSource.CreateLinkedTokenSource(token);
        var pending = new Dictionary<string, (Task Work, long Bytes)>(StringComparer.Ordinal);
        var reportTimer = Stopwatch.StartNew();

        async Task SaveChunkAsync(FabChunk chunk)
        {
            var payload = await GetChunkAsync(chunk, manifest.Version, descriptor, prefetch.Token,
                bytes => Interlocked.Add(ref received, bytes)).ConfigureAwait(false);
            await File.WriteAllBytesAsync(Path.Combine(cache, chunk.Guid), payload, prefetch.Token).ConfigureAwait(false);
        }

        void FillPrefetch()
        {
            while (nextChunk < chunkOrder.Length && pending.Count < MaxConcurrentChunks)
            {
                prefetch.Token.ThrowIfCancellationRequested();
                var chunk = chunks[chunkOrder[nextChunk]];
                // Reserve compressed buffers and decoded payloads; a single large chunk can run alone.
                var bytes = 3 * chunk.Size + 2L * chunk.Window;
                if (pending.Count > 0 && reservedBytes + bytes > PrefetchMemoryBudget) break;
                pending.Add(chunk.Guid, (SaveChunkAsync(chunk), bytes));
                reservedBytes += bytes;
                nextChunk++;
            }
        }

        try
        {
            Directory.CreateDirectory(content);
            Directory.CreateDirectory(cache);
            FillPrefetch();
            foreach (var file in manifest.Files)
            {
                token.ThrowIfCancellationRequested();
                var path = Path.Combine(content, file.Name.Replace('/', Path.DirectorySeparatorChar));
                var parent = Path.GetDirectoryName(path)!;
                CheckDirectories(parent);
                Directory.CreateDirectory(parent);
                CheckDirectories(parent);
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
                await using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, useAsync: true))
                {
                    foreach (var part in file.Parts)
                    {
                        token.ThrowIfCancellationRequested();
                        var cached = Path.Combine(cache, part.Guid);
                        if (pending.TryGetValue(part.Guid, out var download))
                        {
                            await download.Work.ConfigureAwait(false);
                            pending.Remove(part.Guid);
                            reservedBytes -= download.Bytes;
                            FillPrefetch();
                        }
                        await using (var input = new FileStream(cached, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true))
                        {
                            input.Position = part.Offset;
                            var buffer = new byte[Math.Min(part.Size, 65536)];
                            var remaining = part.Size;
                            while (remaining > 0)
                            {
                                var read = await input.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, remaining)), token).ConfigureAwait(false);
                                if (read == 0) throw new FabFailure("Fab 分块数据不完整。");
                                hash.AppendData(buffer, 0, read);
                                await output.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
                                remaining -= read;
                                completed += read;
                                if (reportTimer.ElapsedMilliseconds >= 100 || completed == total)
                                {
                                    progress?.Report(new FabDownloadProgress(completed, total, file.Name, Interlocked.Read(ref received)));
                                    reportTimer.Restart();
                                }
                            }
                        }
                        if (--uses[part.Guid] == 0) File.Delete(cached);
                    }
                    if (output.Length != file.Size || (file.Sha.Any(b => b != 0)
                        && !CryptographicOperations.FixedTimeEquals(hash.GetHashAndReset(), file.Sha)))
                        throw new FabFailure("Fab 文件校验失败，已停止保存。");
                    await output.FlushAsync(token).ConfigureAwait(false);
                }
            }
            token.ThrowIfCancellationRequested();
            CheckDirectories(content);
            CheckDirectories(root);
            Directory.Move(content, destination);
            return destination;
        }
        finally
        {
            prefetch.Cancel();
            try { await Task.WhenAll(pending.Values.Select(download => download.Work)).ConfigureAwait(false); }
            catch (Exception) { } // The active download already reports the failure; drain writers before cleanup.
            if (Directory.Exists(stage))
            {
                try { Directory.Delete(stage, recursive: true); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    throw new FabFailure($"无法清理 Fab 临时目录，请手动检查：{stage}");
                }
            }
        }
    }

    private async Task<byte[]> GetChunkAsync(FabChunk chunk, int version, FabManifestDescriptor descriptor, CancellationToken token,
        Action<int> received)
    {
        foreach (var candidate in descriptor.Candidates)
        {
            try
            {
                var raw = await FetchAsync(ChunkUri(candidate, chunk, version), checked((int)chunk.Size), token, received).ConfigureAwait(false);
                return await Task.Run(() => FabBuildPatch.DecodeChunk(raw, chunk, token), token).ConfigureAwait(false);
            }
            catch (FabFailure) { }
        }
        throw new FabFailure("Fab 分块下载或校验失败，所有可用 CDN 均未成功。请重新获取下载信息后重试。");
    }

    internal static Uri ChunkUri(FabCdnCandidate candidate, FabChunk chunk, int version)
    {
        var directory = version >= 15 ? "ChunksV4" : version >= 6 ? "ChunksV3" : version >= 3 ? "ChunksV2" : "Chunks";
        return FabManifestDescriptor.ValidateCdnUri($"{candidate.BaseUrl.AbsoluteUri.TrimEnd('/')}/{directory}/{chunk.Group:D2}/{chunk.Hash:X16}_{chunk.Guid}.chunk{candidate.ChunkQuery}", allowQuery: true);
    }

    private async Task<byte[]> FetchAsync(Uri uri, int maximumBytes, CancellationToken token, Action<int>? received = null)
    {
        FabManifestDescriptor.ValidateCdnUri(uri.AbsoluteUri, allowQuery: true);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentRange is not null
                || response.Content.Headers.ContentLength > maximumBytes)
                throw new FabFailure("Fab CDN 没有返回完整的下载数据。");
            await using var input = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            using var output = new MemoryStream();
            var buffer = new byte[65536];
            while (true)
            {
                var read = await input.ReadAsync(buffer, timeout.Token).ConfigureAwait(false);
                if (read == 0) break;
                if (output.Length + read > maximumBytes) throw new FabFailure("Fab CDN 响应超出清单声明的尺寸。");
                output.Write(buffer, 0, read);
                received?.Invoke(read);
            }
            return output.ToArray();
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new FabFailure("Fab CDN 下载超时。");
        }
        catch (HttpRequestException)
        {
            throw new FabFailure("无法连接 Fab CDN，请检查网络。");
        }
        catch (IOException)
        {
            throw new FabFailure("Fab CDN 响应在读取期间中断。");
        }
    }

    internal static void ValidatePaths(IEnumerable<string> paths)
    {
        var entries = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in paths)
        {
            if (string.IsNullOrEmpty(path) || path.Length > 32000 || path.Contains('\\'))
                throw new FabFailure("Fab 清单包含不安全的文件路径。");
            var segments = path.Split('/');
            var key = "";
            for (var i = 0; i < segments.Length; i++)
            {
                var segment = segments[i];
                var normalized = segment.Normalize(NormalizationForm.FormKC);
                if (segment.Length is 0 or > 255 || normalized is "." or ".." || normalized.EndsWith('.') || normalized.EndsWith(' ')
                    || normalized.Any(c => char.IsControl(c) || "<>:\"|?*/\\".Contains(c))
                    || Regex.IsMatch(normalized.Split('.')[0], "\\A(CON|PRN|AUX|NUL|CLOCK\\$|CONIN\\$|CONOUT\\$|COM[1-9]|LPT[1-9])\\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                    throw new FabFailure("Fab 清单包含不安全的 Windows 文件路径。");
                key = key.Length == 0 ? normalized : key + "/" + normalized;
                var file = i == segments.Length - 1;
                if (entries.TryGetValue(key, out var existing) && (file || existing))
                    throw new FabFailure("Fab 清单包含重复文件、路径别名或文件与目录冲突。");
                entries[key] = file;
            }
        }
    }

    private static void CheckDirectories(string path)
    {
        for (var directory = new DirectoryInfo(path); directory is not null; directory = directory.Parent)
            if (directory.Exists && (directory.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new FabFailure("Fab 下载路径不能经过链接或重解析目录，请选择普通本地目录。");
    }
}
