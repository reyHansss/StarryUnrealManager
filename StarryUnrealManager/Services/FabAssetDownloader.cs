using System.Buffers;
using System.Diagnostics;
using System.Net;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

namespace StarryUnrealManager.Services;

// Live counters of one download. Workers only add to them; the page reads them a few times per second.
internal sealed class FabDownloadMonitor
{
    private long _total;
    private long _written;
    private long _received;
    private int _files;
    private int _filesDone;

    internal long TotalBytes => Interlocked.Read(ref _total);
    internal long WrittenBytes => Interlocked.Read(ref _written);
    internal long ReceivedBytes => Interlocked.Read(ref _received);
    internal int FileCount => Volatile.Read(ref _files);
    internal int FilesDone => Volatile.Read(ref _filesDone);

    internal void Start(long total, int files)
    {
        Interlocked.Exchange(ref _total, total);
        Volatile.Write(ref _files, files);
    }

    internal void Received(int bytes) => Interlocked.Add(ref _received, bytes);
    internal void Written(int bytes) => Interlocked.Add(ref _written, bytes);
    internal void FileDone() => Interlocked.Increment(ref _filesDone);
}

internal sealed class FabAssetDownloader(HttpClient? client = null, int concurrency = FabAssetDownloader.DefaultConcurrency,
    long memoryBudget = FabAssetDownloader.MemoryBudget)
{
    internal const int DefaultConcurrency = 24;
    private const int MaxAttempts = 8;
    internal const long MemoryBudget = 512L * 1024 * 1024;
    // Parallel asset downloads share these chunk requests instead of multiplying the connections.
    private static readonly SemaphoreSlim Requests = new(48);
    private readonly HttpClient _client = client ?? FabHttp.Client;

    internal async Task<string> DownloadAsync(FabManifestDescriptor descriptor, string folder, string title, string label,
        FabDownloadMonitor monitor, CancellationToken token)
    {
        var root = Path.GetFullPath(folder);
        CheckDirectories(root);
        if (!Directory.Exists(root)) throw new FabFailure("Fab 下载目录不存在，请在设置中重新选择。");
        var manifest = await FetchManifestAsync(descriptor, token).ConfigureAwait(false);
        ValidatePaths(manifest.Files.Select(file => file.Name));
        var stage = Path.Combine(root, ".fab-" + Guid.NewGuid().ToString("N") + ".partial");
        var content = Path.Combine(stage, "files");
        var targets = manifest.Files.Select(file => new Target(file, Path.Combine(content, file.Name.Replace('/', Path.DirectorySeparatorChar)))).ToArray();
        // Every use of a chunk is known up front, so each chunk is downloaded once and written straight to all of its file offsets.
        var chunks = manifest.Chunks.ToDictionary(chunk => chunk.Guid, StringComparer.Ordinal);
        var uses = new Dictionary<string, List<Use>>(StringComparer.Ordinal);
        var order = new List<FabChunk>();
        foreach (var target in targets)
        {
            long offset = 0;
            foreach (var part in target.File.Parts)
            {
                if (!uses.TryGetValue(part.Guid, out var list))
                {
                    uses.Add(part.Guid, list = []);
                    order.Add(chunks[part.Guid]);
                }
                list.Add(new Use(target, offset, part.Offset, part.Size));
                offset += part.Size;
            }
        }
        if (order.Sum(chunk => chunk.Size) > 512L * 1024 * 1024 * 1024) throw new FabFailure("Fab 下载超过了支持的最大尺寸。");
        var total = targets.Sum(target => target.Size);
        CheckFreeSpace(root, total);
        monitor.Start(total, targets.Length);

        var cdn = new CdnPool(descriptor.Candidates);
        var budget = new Budget(memoryBudget);
        using var work = CancellationTokenSource.CreateLinkedTokenSource(token);
        var workers = new List<Task>();
        Exception? failure = null;
        var next = -1;

        async Task WorkAsync()
        {
            try
            {
                for (var index = Interlocked.Increment(ref next); index < order.Count; index = Interlocked.Increment(ref next))
                    await SaveChunkAsync(order[index]).ConfigureAwait(false);
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                // The first real failure wins; the other workers only see the cancellation it triggers.
                Interlocked.CompareExchange(ref failure, ex, null);
                work.Cancel();
            }
        }

        async Task SaveChunkAsync(FabChunk chunk)
        {
            var reserved = chunk.Size + chunk.Window;
            await budget.WaitAsync(reserved, work.Token).ConfigureAwait(false);
            var raw = ArrayPool<byte>.Shared.Rent((int)chunk.Size);
            var payload = ArrayPool<byte>.Shared.Rent(chunk.Window);
            try
            {
                await FetchChunkAsync(chunk, manifest.Version, cdn, raw, payload, monitor, work.Token).ConfigureAwait(false);
                foreach (var use in uses[chunk.Guid])
                {
                    work.Token.ThrowIfCancellationRequested();
                    RandomAccess.Write(use.Target.Open(), payload.AsSpan(use.ChunkOffset, use.Size), use.FileOffset);
                    monitor.Written(use.Size);
                    if (Interlocked.Decrement(ref use.Target.Remaining) == 0)
                        Verify(use.Target, monitor, work.Token);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(raw);
                ArrayPool<byte>.Shared.Return(payload);
                budget.Release(reserved);
            }
        }

        try
        {
            Directory.CreateDirectory(content);
            foreach (var directory in targets.Select(target => Path.GetDirectoryName(target.FullPath)!).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                Directory.CreateDirectory(directory);
                CheckDirectories(directory);
            }
            foreach (var target in targets.Where(target => target.Remaining == 0))
                Verify(target, monitor, work.Token);
            for (var i = 0; i < Math.Min(concurrency, order.Count); i++)
                workers.Add(Task.Run(WorkAsync, CancellationToken.None));
            await Task.WhenAll(workers).ConfigureAwait(false);
            if (failure is not null) ExceptionDispatchInfo.Throw(failure);
            token.ThrowIfCancellationRequested();
            CheckDirectories(content);
            CheckDirectories(root);
            return Publish(content, root, title, label);
        }
        finally
        {
            work.Cancel();
            try { await Task.WhenAll(workers).ConfigureAwait(false); }
            catch (Exception) { } // The failure above is already on its way out; drain the writers before cleanup.
            foreach (var target in targets) target.Take()?.Dispose();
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

    private async Task<FabBuildPatch> FetchManifestAsync(FabManifestDescriptor descriptor, CancellationToken token)
    {
        for (var round = 0; round < 2; round++)
        {
            if (round > 0) await Task.Delay(1000, token).ConfigureAwait(false);
            foreach (var candidate in descriptor.Candidates)
            {
                try
                {
                    var bytes = await FetchAsync(candidate.ManifestUrl, FabBuildPatch.MaxManifestBytes, token).ConfigureAwait(false);
                    return await Task.Run(() => FabBuildPatch.Parse(bytes, token), token).ConfigureAwait(false);
                }
                catch (FabFailure ex)
                {
                    FabHttp.LogFailure("GET", candidate.ManifestUrl, ex.Message);
                }
            }
        }
        throw new FabFailure("无法从 Fab CDN 读取有效下载清单，请重试。");
    }

    private async Task FetchChunkAsync(FabChunk chunk, int version, CdnPool cdn, byte[] raw, byte[] payload,
        FabDownloadMonitor monitor, CancellationToken token)
    {
        var size = (int)chunk.Size;
        var previous = -1;
        for (var attempt = 1; ; attempt++)
        {
            var index = cdn.Pick(previous);
            var started = Stopwatch.GetTimestamp();
            var uri = ChunkUri(cdn.Candidates[index], chunk, version);
            try
            {
                await FetchChunkBytesAsync(uri, raw, size, monitor, token).ConfigureAwait(false);
                FabBuildPatch.DecodeChunk(raw, size, chunk, payload, token);
                cdn.Succeeded(index, size, Stopwatch.GetElapsedTime(started));
                return;
            }
            catch (FabFailure ex) when (!token.IsCancellationRequested)
            {
                if (attempt == MaxAttempts)
                {
                    FabHttp.LogFailure("GET", uri, $"{ex.Message}（第 {attempt} 次）");
                    throw new FabFailure($"{ex.Message.TrimEnd('。')}，已在可用 CDN 上重试 {MaxAttempts} 次。请稍后重新下载。");
                }
                cdn.Failed(index);
                previous = index;
                // One bad chunk backs off and moves to another CDN instead of failing the whole asset.
                await Task.Delay(Backoff(attempt), token).ConfigureAwait(false);
            }
        }
    }

    internal static TimeSpan Backoff(int attempt) =>
        TimeSpan.FromMilliseconds(Math.Min(8000, 250 << Math.Min(attempt - 1, 6)) * (0.75 + Random.Shared.NextDouble() / 2));

    internal static Uri ChunkUri(FabCdnCandidate candidate, FabChunk chunk, int version)
    {
        var directory = version >= 15 ? "ChunksV4" : version >= 6 ? "ChunksV3" : version >= 3 ? "ChunksV2" : "Chunks";
        return FabManifestDescriptor.ValidateCdnUri($"{candidate.BaseUrl.AbsoluteUri.TrimEnd('/')}/{directory}/{chunk.Group:D2}/{chunk.Hash:X16}_{chunk.Guid}.chunk{candidate.ChunkQuery}", allowQuery: true);
    }

    private async Task FetchChunkBytesAsync(Uri uri, byte[] buffer, int expected, FabDownloadMonitor monitor, CancellationToken token)
    {
        FabManifestDescriptor.ValidateCdnUri(uri.AbsoluteUri, allowQuery: true);
        await Requests.WaitAsync(token).ConfigureAwait(false);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(30 + expected / (64 * 1024)));
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentRange is not null
                || response.Content.Headers.ContentLength is { } length && length != expected)
                throw new FabFailure($"Fab CDN 没有返回完整的分块（HTTP {(int)response.StatusCode}）。");
            await using var input = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            for (var total = 0; total < expected;)
            {
                var read = await input.ReadAsync(buffer.AsMemory(total, expected - total), timeout.Token).ConfigureAwait(false);
                if (read == 0) throw new FabFailure("Fab CDN 响应在读取期间中断。");
                total += read;
                monitor.Received(read);
            }
            if (await input.ReadAsync(new byte[1], timeout.Token).ConfigureAwait(false) != 0)
                throw new FabFailure("Fab CDN 响应超出清单声明的尺寸。");
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new FabFailure("Fab CDN 下载超时。");
        }
        catch (HttpRequestException ex)
        {
            throw new FabFailure($"无法连接 Fab CDN：{FabHttp.Reason(ex)}。");
        }
        catch (IOException)
        {
            throw new FabFailure("Fab CDN 响应在读取期间中断。");
        }
        finally
        {
            Requests.Release();
        }
    }

    private async Task<byte[]> FetchAsync(Uri uri, int maximumBytes, CancellationToken token)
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
            }
            return output.ToArray();
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new FabFailure("Fab CDN 下载超时。");
        }
        catch (HttpRequestException ex)
        {
            throw new FabFailure($"无法连接 Fab CDN：{FabHttp.Reason(ex)}。");
        }
        catch (IOException)
        {
            throw new FabFailure("Fab CDN 响应在读取期间中断。");
        }
    }

    // A file is checked once its last part is on disk: size first, then the SHA-1 read back from the same handle.
    private static void Verify(Target target, FabDownloadMonitor monitor, CancellationToken token)
    {
        using var handle = target.Take() ?? File.OpenHandle(target.FullPath, FileMode.CreateNew, FileAccess.ReadWrite);
        if (RandomAccess.GetLength(handle) != target.Size)
            throw new FabFailure("Fab 文件校验失败，已停止保存。");
        if (target.File.Sha.Any(b => b != 0))
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
            var buffer = ArrayPool<byte>.Shared.Rent(1024 * 1024);
            try
            {
                for (long position = 0; position < target.Size;)
                {
                    token.ThrowIfCancellationRequested();
                    var read = RandomAccess.Read(handle, buffer.AsSpan(0, (int)Math.Min(buffer.Length, target.Size - position)), position);
                    if (read == 0) throw new FabFailure("Fab 文件校验失败，已停止保存。");
                    hash.AppendData(buffer, 0, read);
                    position += read;
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
            if (!CryptographicOperations.FixedTimeEquals(hash.GetHashAndReset(), target.File.Sha))
                throw new FabFailure("Fab 文件校验失败，已停止保存。");
        }
        monitor.FileDone();
    }

    // The staging folder sits in the download folder, so publishing is a rename on the same disk.
    private static string Publish(string content, string root, string title, string label)
    {
        var name = CleanName(title, 60);
        var suffix = CleanName(label, 40);
        name = name.Length == 0 ? "FabAsset" : name;
        var baseName = suffix.Length == 0 ? name : $"{name} ({suffix})";
        if (ReservedName.IsMatch(baseName.Split('.')[0])) baseName = "_" + baseName;
        for (var i = 1; i < 1000; i++)
        {
            var destination = Path.Combine(root, i == 1 ? baseName : $"{baseName} {i}");
            if (Directory.Exists(destination) || File.Exists(destination)) continue;
            try
            {
                Directory.Move(content, destination);
                return destination;
            }
            catch (IOException) when (Directory.Exists(destination) || File.Exists(destination)) { }
        }
        throw new FabFailure("Fab 下载目录中的同名文件夹过多，请整理后重试。");
    }

    private static string CleanName(string value, int length)
    {
        var text = Regex.Replace(value, "[<>:\"/\\\\|?*\\p{C}]", "_").Trim();
        return string.Concat(text.EnumerateRunes().Take(length).Select(rune => rune.ToString())).TrimEnd('.', ' ');
    }

    private static readonly Regex ReservedName = new("\\A(CON|PRN|AUX|NUL|CLOCK\\$|CONIN\\$|CONOUT\\$|COM[1-9]|LPT[1-9])\\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static void CheckFreeSpace(string root, long bytes)
    {
        long free;
        try { free = new DriveInfo(Path.GetPathRoot(root)!).AvailableFreeSpace; }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException) { return; }
        if (free < bytes + 64L * 1024 * 1024)
            throw new FabFailure($"下载目录所在的磁盘空间不足：需要 {FabSize.Format(bytes)}，剩余 {FabSize.Format(free)}。");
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
                    || ReservedName.IsMatch(normalized.Split('.')[0]))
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

    private readonly record struct Use(Target Target, long FileOffset, int ChunkOffset, int Size);

    private sealed class Target(FabFile file, string path)
    {
        private readonly object _gate = new();
        private SafeFileHandle? _handle;
        internal readonly FabFile File = file;
        internal readonly string FullPath = path;
        internal readonly long Size = file.Size;
        internal int Remaining = file.Parts.Length;

        // Opened on the first write and kept until the last part lands; the full size is reserved up front.
        internal SafeFileHandle Open()
        {
            lock (_gate)
                return _handle ??= System.IO.File.OpenHandle(FullPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
                    FileOptions.None, Size);
        }

        internal SafeFileHandle? Take()
        {
            lock (_gate)
            {
                var handle = _handle;
                _handle = null;
                return handle;
            }
        }
    }

    // Two random picks weighted by measured speed spread chunks over the CDNs and steer away from a slow or failing one.
    private sealed class CdnPool(FabCdnCandidate[] candidates)
    {
        private readonly object _gate = new();
        private readonly double[] _speed = candidates.Select(_ => double.PositiveInfinity).ToArray();
        private readonly int[] _failures = new int[candidates.Length];
        private readonly long[] _pausedUntil = new long[candidates.Length];

        internal FabCdnCandidate[] Candidates => candidates;

        internal int Pick(int previous)
        {
            var now = Environment.TickCount64;
            lock (_gate)
            {
                var usable = Enumerable.Range(0, candidates.Length).Where(i => i != previous && _pausedUntil[i] <= now).ToArray();
                if (usable.Length == 0)
                    usable = Enumerable.Range(0, candidates.Length).Where(i => i != previous).DefaultIfEmpty(0).ToArray();
                var first = usable[Random.Shared.Next(usable.Length)];
                var second = usable[Random.Shared.Next(usable.Length)];
                return _speed[first] >= _speed[second] ? first : second;
            }
        }

        internal void Succeeded(int index, int bytes, TimeSpan elapsed)
        {
            var speed = bytes / Math.Max(elapsed.TotalSeconds, 0.001);
            lock (_gate)
            {
                _failures[index] = 0;
                _speed[index] = double.IsPositiveInfinity(_speed[index]) ? speed : _speed[index] * 0.8 + speed * 0.2;
            }
        }

        internal void Failed(int index)
        {
            lock (_gate)
            {
                if (++_failures[index] < 3) return;
                _failures[index] = 0;
                _pausedUntil[index] = Environment.TickCount64 + 30_000;
            }
        }
    }

    // Caps decoded and compressed buffers across workers; a single oversized chunk may still run on its own.
    private sealed class Budget(long capacity)
    {
        private readonly object _gate = new();
        private readonly LinkedList<(long Bytes, TaskCompletionSource Ready)> _waiting = new();
        private long _used;

        internal async Task WaitAsync(long bytes, CancellationToken token)
        {
            LinkedListNode<(long Bytes, TaskCompletionSource Ready)> node;
            lock (_gate)
            {
                if (_waiting.Count == 0 && (_used == 0 || _used + bytes <= capacity))
                {
                    _used += bytes;
                    return;
                }
                node = _waiting.AddLast((bytes, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)));
            }
            using (token.Register(() =>
            {
                lock (_gate)
                    if (node.List is not null)
                    {
                        _waiting.Remove(node);
                        node.Value.Ready.TrySetCanceled(token);
                    }
            }))
                await node.Value.Ready.Task.ConfigureAwait(false);
        }

        internal void Release(long bytes)
        {
            lock (_gate)
            {
                _used -= bytes;
                while (_waiting.First is { } first && (_used == 0 || _used + first.Value.Bytes <= capacity))
                {
                    _waiting.RemoveFirst();
                    _used += first.Value.Bytes;
                    first.Value.Ready.TrySetResult();
                }
            }
        }
    }
}
