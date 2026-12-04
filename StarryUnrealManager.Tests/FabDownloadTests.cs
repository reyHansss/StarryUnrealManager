using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using StarryUnrealManager.Services;

namespace StarryUnrealManager.Tests;

public sealed class FabDownloadTests
{
    private const string GuidText = "00000001000000020000000300000004";
    private const ulong RollingHash = 0x1234567890ABCDEF;
    private static readonly byte[] Payload = Enumerable.Range(0, 1024 * 1024).Select(i => (byte)(i % 251)).ToArray();
    private static readonly byte[] FileBytes = Payload[3..19];
    private const string FileName = "Content/合成测试.uasset";
    private static readonly FabCdnCandidate Candidate = new(new Uri("https://egdownload.fastly-edge.com/build/test.manifest?signature=test"),
        new Uri("https://egdownload.fastly-edge.com/build"));
    private static readonly FabManifestDescriptor Descriptor = new([Candidate], "test", "");

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task BinaryAndJsonDownloadsVerifyAndPublishFiles(bool binary, bool compressed)
    {
        var chunk = MakeChunk(compressed);
        var manifest = binary ? BinaryManifest(chunk.Length, compressed) : JsonManifest(chunk.Length);
        var calls = new List<Uri>();
        using var client = new HttpClient(new Handler(request =>
        {
            Assert.Null(request.Headers.Authorization);
            calls.Add(request.RequestUri!);
            return Response(request.RequestUri!.AbsolutePath.EndsWith(".manifest") ? manifest : chunk);
        }));
        var folder = TempFolder();
        try
        {
            var downloader = new FabAssetDownloader(client);
            var result = await downloader.DownloadAsync(Descriptor, folder, "Synthetic", "Artifact", new FabDownloadMonitor(), default);
            Assert.Equal(Path.Combine(folder, "Synthetic (Artifact)"), result);
            Assert.Equal(FileBytes, await File.ReadAllBytesAsync(Path.Combine(result, FileName)));
            Assert.Single(Directory.GetDirectories(folder));
            Assert.Equal(2, calls.Count);
            Assert.Equal("?signature=test", calls[1].Query);
            Assert.Contains(binary ? "/ChunksV4/" : "/ChunksV3/", calls[1].AbsolutePath);
            var second = await downloader.DownloadAsync(Descriptor, folder, "Synthetic", "Artifact", new FabDownloadMonitor(), default);
            Assert.Equal(Path.Combine(folder, "Synthetic (Artifact) 2"), second);
            Assert.Equal(FileBytes, await File.ReadAllBytesAsync(Path.Combine(result, FileName)));
        }
        finally { Directory.Delete(folder, true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellationAndFailedHashCleanStagingWithoutTouchingExistingFiles(bool cancel)
    {
        var chunk = MakeChunk(false);
        var manifest = JsonManifest(chunk.Length, badFileHash: !cancel);
        using var cancellation = new CancellationTokenSource();
        using var client = new HttpClient(new Handler(request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith(".manifest")) return Response(manifest);
            if (cancel) cancellation.Cancel();
            return Response(chunk);
        }));
        var folder = TempFolder();
        var existing = Path.Combine(folder, "existing.txt");
        await File.WriteAllTextAsync(existing, "keep");
        try
        {
            var task = new FabAssetDownloader(client).DownloadAsync(Descriptor, folder, "test", "a", new FabDownloadMonitor(), cancellation.Token);
            if (cancel) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
            else await Assert.ThrowsAsync<FabFailure>(() => task);
            Assert.Empty(Directory.GetDirectories(folder));
            Assert.Equal("keep", await File.ReadAllTextAsync(existing));
            Assert.Single(Directory.GetFiles(folder));
        }
        finally { Directory.Delete(folder, true); }
    }

    [Fact]
    public async Task DownloadsChunksInParallelAndReusedChunksOnlyOnce()
    {
        var chunks = Enumerable.Range(1, 12).Select(index => MakeChunk(true, (uint)index)).ToArray();
        var manifest = MultiChunkManifest(chunks);
        var firstBatch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = new Dictionary<string, int>();
        var active = 0;
        var peak = 0;
        using var client = new HttpClient(new AsyncHandler(async (request, token) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith(".manifest")) return Response(manifest);
            var guid = Path.GetFileNameWithoutExtension(request.RequestUri.AbsolutePath).Split('_')[1];
            lock (requests)
            {
                requests[guid] = requests.GetValueOrDefault(guid) + 1;
                peak = Math.Max(peak, ++active);
                if (active == 8) firstBatch.TrySetResult();
            }
            try
            {
                await firstBatch.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
                return Response(chunks[Convert.ToInt32(guid[..8], 16) - 1]);
            }
            finally { lock (requests) active--; }
        }));
        var folder = TempFolder();
        var monitor = new FabDownloadMonitor();
        try
        {
            var result = await new FabAssetDownloader(client, concurrency: 8).DownloadAsync(Descriptor, folder, "parallel", "a", monitor, default);
            Assert.Equal(8, peak);
            Assert.Equal(0, active);
            Assert.Equal(chunks.Length, requests.Count);
            Assert.All(requests.Values, count => Assert.Equal(1, count));
            Assert.Equal(chunks.Sum(chunk => (long)chunk.Length), monitor.ReceivedBytes);
            Assert.Equal(monitor.TotalBytes, monitor.WrittenBytes);
            Assert.Equal(13, monitor.FilesDone);
            Assert.Equal(13, Directory.GetFiles(Path.Combine(result, "Content")).Length);
            foreach (var path in Directory.GetFiles(Path.Combine(result, "Content")))
                Assert.Equal(FileBytes, await File.ReadAllBytesAsync(path));
            Assert.Single(Directory.GetDirectories(folder));
        }
        finally { Directory.Delete(folder, true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellationAndFailedFileHashDrainWorkersBeforeDeletingStaging(bool cancel)
    {
        var chunks = Enumerable.Range(1, 8).Select(index => MakeChunk(true, (uint)index)).ToArray();
        var manifest = MultiChunkManifest(chunks, badFirstFileHash: !cancel);
        var started = 0;
        var active = 0;
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var client = new HttpClient(new AsyncHandler(async (request, token) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith(".manifest")) return Response(manifest);
            Interlocked.Increment(ref active);
            if (Interlocked.Increment(ref started) == 6) waiting.TrySetResult();
            try
            {
                if (request.RequestUri.AbsolutePath.Contains(GuidText))
                {
                    await waiting.Task.WaitAsync(token);
                    if (cancel) cancellation.Cancel();
                    return Response(chunks[0]);
                }
                await Task.Delay(Timeout.Infinite, token);
                throw new InvalidOperationException("Pending request must be canceled.");
            }
            finally { Interlocked.Decrement(ref active); }
        }));
        var folder = TempFolder();
        var marker = Path.Combine(folder, "existing.txt");
        await File.WriteAllTextAsync(marker, "keep");
        try
        {
            var task = new FabAssetDownloader(client, concurrency: 6).DownloadAsync(Descriptor, folder, "parallel", "a",
                new FabDownloadMonitor(), cancellation.Token);
            if (cancel) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
            else await Assert.ThrowsAsync<FabFailure>(() => task);
            Assert.Equal(0, active);
            Assert.Equal(6, started);
            Assert.Empty(Directory.GetDirectories(folder));
            Assert.Equal("keep", await File.ReadAllTextAsync(marker));
        }
        finally { Directory.Delete(folder, true); }
    }

    [Fact]
    public async Task MemoryBudgetLimitsLargeDeclaredChunks()
    {
        var manifest = MultiChunkManifest(Enumerable.Range(1, 3).Select(index => MakeChunk(true, (uint)index)).ToArray(),
            declaredChunkSize: 1536 * 1024);
        var requests = 0;
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        using var client = new HttpClient(new AsyncHandler(async (request, token) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith(".manifest")) return Response(manifest);
            Interlocked.Increment(ref requests);
            await Task.Delay(Timeout.Infinite, token);
            throw new InvalidOperationException("Pending request must be canceled.");
        }));
        var folder = TempFolder();
        try
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new FabAssetDownloader(client, memoryBudget: 3 * 1024 * 1024)
                .DownloadAsync(Descriptor, folder, "large", "a", new FabDownloadMonitor(), cancellation.Token));
            Assert.Equal(1, requests);
            Assert.Empty(Directory.GetDirectories(folder));
        }
        finally { Directory.Delete(folder, true); }
    }

    [Fact]
    public async Task RetriesAFailedChunkWithBackoffInsteadOfFailingTheDownload()
    {
        var chunk = MakeChunk(true);
        var manifest = JsonManifest(chunk.Length);
        var chunkRequests = 0;
        using var client = new HttpClient(new Handler(request =>
            request.RequestUri!.AbsolutePath.EndsWith(".manifest") ? Response(manifest)
            : Interlocked.Increment(ref chunkRequests) <= 2 ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) : Response(chunk)));
        var folder = TempFolder();
        try
        {
            var result = await new FabAssetDownloader(client).DownloadAsync(Descriptor, folder, "retry", "a", new FabDownloadMonitor(), default);
            Assert.Equal(FileBytes, await File.ReadAllBytesAsync(Path.Combine(result, FileName)));
            Assert.Equal(3, chunkRequests);
        }
        finally { Directory.Delete(folder, true); }
    }

    [Theory]
    [InlineData("../outside")]
    [InlineData("/absolute")]
    [InlineData("C:/absolute")]
    [InlineData("a//b")]
    [InlineData("a\\b")]
    [InlineData("a/CON.txt")]
    [InlineData("a/COM¹.txt")]
    [InlineData("a/file.")]
    [InlineData("a/file ")]
    [InlineData("a/file:stream")]
    [InlineData("a/\u0001bad")]
    public void RejectsUnsafeWindowsPaths(string path) => Assert.Throws<FabFailure>(() => FabAssetDownloader.ValidatePaths([path]));

    [Fact]
    public void RejectsDuplicateAliasesAndFileDirectoryConflicts()
    {
        FabAssetDownloader.ValidatePaths(["Content/a.uasset", "Content/b.uasset"]);
        Assert.Throws<FabFailure>(() => FabAssetDownloader.ValidatePaths(["Content/a", "content/A"]));
        Assert.Throws<FabFailure>(() => FabAssetDownloader.ValidatePaths(["Content/a", "Content/a/b"]));
        Assert.Throws<FabFailure>(() => FabAssetDownloader.ValidatePaths(["Content/a/b", "Content/a"]));
        Assert.Throws<FabFailure>(() => FabAssetDownloader.ValidatePaths(["Content/Ａ", "Content/A"]));
    }

    [Fact]
    public void ChecksBinaryManifestAndChunkIntegrity()
    {
        var chunk = MakeChunk(true);
        var binary = BinaryManifest(chunk.Length, true);
        var parsed = FabBuildPatch.Parse(binary);
        Assert.Equal(21, parsed.Version);
        Assert.Equal(Payload, FabBuildPatch.DecodeChunk(chunk, Assert.Single(parsed.Chunks), default));
        binary[^1] ^= 1;
        Assert.Throws<FabFailure>(() => FabBuildPatch.Parse(binary));
        chunk[^1] ^= 1;
        Assert.Throws<FabFailure>(() => FabBuildPatch.DecodeChunk(chunk, parsed.Chunks[0], default));
        Assert.Throws<FabFailure>(() => FabBuildPatch.Parse("{}"u8.ToArray()));
        Assert.Throws<FabFailure>(() => FabBuildPatch.Parse("{\"ManifestFileVersion\":null}"u8.ToArray()));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void SupportsUncompressedChunkHeaderGenerations(int version)
    {
        var bytes = Write(writer =>
        {
            writer.Write(0xb1fe3aa2u); writer.Write(version); writer.Write(version == 3 ? 66 : version == 2 ? 62 : 41);
            writer.Write(Payload.Length); WriteGuid(writer); writer.Write(RollingHash); writer.Write((byte)0);
            if (version >= 2) { writer.Write(SHA1.HashData(Payload)); writer.Write((byte)2); }
            if (version >= 3) writer.Write(Payload.Length);
            writer.Write(Payload);
        });
        var expected = new FabChunk(GuidText, RollingHash, SHA1.HashData(Payload), 7, Payload.Length, bytes.Length);
        Assert.Equal(Payload, FabBuildPatch.DecodeChunk(bytes, expected, default));
        bytes[4] = bytes[5] = bytes[6] = bytes[7] = 255;
        Assert.Throws<FabFailure>(() => FabBuildPatch.DecodeChunk(bytes, expected, default));
    }

    [Theory]
    [InlineData(13)]
    [InlineData(14)]
    [InlineData(15)]
    [InlineData(16)]
    [InlineData(21)]
    public void ReadsBothLegacyAndVersionedBinaryHeaders(int version)
    {
        var chunk = MakeChunk(true);
        var parsed = FabBuildPatch.Parse(BinaryManifest(chunk.Length, true, version));
        Assert.Equal(version, parsed.Version);
        Assert.Equal(FileName, Assert.Single(parsed.Files).Name);
        Assert.Equal(Payload, FabBuildPatch.DecodeChunk(chunk, Assert.Single(parsed.Chunks), default));
    }

    [Fact]
    public async Task SwitchesCdnAfterInvalidManifestAndChunkWithoutExposingSignedUrls()
    {
        var chunk = MakeChunk(true);
        var manifest = JsonManifest(chunk.Length);
        var second = new FabCdnCandidate(new Uri("https://epicgames-download1.akamaized.net/test.manifest?signature=second"),
            new Uri("https://epicgames-download1.akamaized.net/build"));
        var requests = new List<Uri>();
        using var client = new HttpClient(new Handler(request =>
        {
            lock (requests) requests.Add(request.RequestUri!);
            return Response(request.RequestUri!.Host == Candidate.BaseUrl.Host ? new byte[] { 0 } : request.RequestUri.AbsolutePath.EndsWith(".manifest") ? manifest : chunk);
        }));
        var folder = TempFolder();
        try
        {
            var result = await new FabAssetDownloader(client).DownloadAsync(new([Candidate, second], "", ""), folder, "test", "a", new FabDownloadMonitor(), default);
            Assert.Equal(FileBytes, await File.ReadAllBytesAsync(Path.Combine(result, FileName)));
            Assert.InRange(requests.Count, 3, 4);
            Assert.Equal("?signature=second", requests[^1].Query);
            Assert.All(requests, uri => Assert.Equal(uri.Host == Candidate.BaseUrl.Host ? "?signature=test" : "?signature=second", uri.Query));
        }
        finally { Directory.Delete(folder, true); }
    }

    [Fact]
    public void DescriptorKeepsManifestSignatureAndStripsBaseQuery()
    {
        using var json = JsonDocument.Parse("""
            {"downloadInfo":[{"distributionPoints":[{"manifestUrl":"https://egdownload.fastly-edge.com/build/test.manifest?signature=test"}],
              "distributionPointBaseUrls":["https://egdownload.fastly-edge.com/build?other=ignored"]}]}
            """);
        var candidate = Assert.Single(FabManifestDescriptor.Parse(json.RootElement).Candidates);
        Assert.Equal("", candidate.BaseUrl.Query);
        Assert.Equal("?signature=test", candidate.ChunkQuery);
        Assert.Throws<FabFailure>(() => FabManifestDescriptor.ValidateCdnUri("https://evil.invalid/build", true));
        Assert.Throws<FabFailure>(() => FabManifestDescriptor.ValidateCdnUri("https://egdownload.fastly-edge.com:444/build", true));
        Assert.Throws<FabFailure>(() => FabManifestDescriptor.ValidateCdnUri("https://user@egdownload.fastly-edge.com/build", true));
    }

    [Fact]
    public void ImageWidthsGivenAsTextStillPickTheThumbnail()
    {
        // The signed-in library lists some image widths as strings; that once failed the whole library.
        using var json = JsonDocument.Parse("""
            {"results":[{"assetId":"item","assetNamespace":"ns","title":"test","images":[
              {"url":"https://media.fab.com/a.jpg","width":"144"},{"url":"https://media.fab.com/b.jpg","width":"320"},
              {"url":"https://media.fab.com/c.jpg","width":{"px":1280}},{"url":"https://media.fab.com/d.jpg","width":true}]}],
             "cursors":{"next":null}}
            """);
        Assert.Equal("https://media.fab.com/b.jpg", Assert.Single(FabDownloadService.ParseLibraryPage(json.RootElement).Items).Thumbnail);
    }

    [Fact]
    public void NullCursorEndsLibraryPaginationLikeTheExtension()
    {
        using var json = JsonDocument.Parse("""{"results":[],"cursors":{"next":null}}""");
        Assert.Equal("", FabDownloadService.ParseLibraryPage(json.RootElement).Next);
    }

    [Fact]
    public async Task UsesExistingLibraryAndManifestRequestProtocol()
    {
        var session = new FabAuthSession();
        session.SignIn(new FabAuthTokens("test-access", "test-refresh", "account", "test", DateTimeOffset.UtcNow.AddHours(1), null));
        var requests = new List<(string Method, string Path, string? Body)>();
        using var client = new HttpClient(new Handler(request =>
        {
            Assert.Equal("test-access", request.Headers.Authorization!.Parameter);
            requests.Add((request.Method.Method, request.RequestUri!.PathAndQuery, request.Content?.ReadAsStringAsync().GetAwaiter().GetResult()));
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(request.Method == HttpMethod.Get
                ? """{"results":[{"assetId":"item","assetNamespace":"ns","title":"test","seller":{"name":"Studio"},"listingType":"工具与插件","distributionMethod":"CODE_PLUGIN","images":[{"url":"https://media.fab.com/a.jpg","width":144},{"url":"https://media.fab.com/b.jpg","width":320},{"url":"https://media.fab.com/c.jpg","width":1280}],"projectVersions":[{"artifactId":"artifact","engineVersions":["5.5"]}]}],"cursors":{"next":""}}"""
                : """{"downloadInfo":[{"distributionPoints":[{"manifestUrl":"https://egdownload.fastly-edge.com/test.manifest"}],"distributionPointBaseUrls":["https://egdownload.fastly-edge.com/build"]}]}""", Encoding.UTF8, "application/json") };
        }));
        var service = new FabDownloadService(session, client);
        var asset = Assert.Single(await service.GetLibraryAsync(default));
        Assert.Equal(("Studio", "工具与插件", "CODE_PLUGIN", "https://media.fab.com/b.jpg"), (asset.Seller, asset.ListingType, asset.DistributionMethod, asset.Thumbnail));
        await service.GetManifestDescriptorAsync(asset, Assert.Single(asset.Versions), default);
        Assert.Equal("/e/accounts/account/ue/library?count=100", requests[0].Path);
        Assert.Equal("POST", requests[1].Method);
        Assert.Equal("/e/artifacts/artifact/manifest", requests[1].Path);
        using var body = JsonDocument.Parse(requests[1].Body!);
        Assert.Equal("item", body.RootElement.GetProperty("item_id").GetString());
        Assert.Equal("ns", body.RootElement.GetProperty("namespace").GetString());
        Assert.Equal("Windows", body.RootElement.GetProperty("platform").GetString());
    }

    [Fact]
    public async Task UnauthorizedLibraryRefreshesOnceUsingTheExistingTokenProtocol()
    {
        var session = new FabAuthSession();
        session.SignIn(new FabAuthTokens("old-access", "old-refresh", "account", "test", DateTimeOffset.UtcNow.AddHours(1), null));
        var libraryRequests = 0;
        var refreshRequests = 0;
        using var client = new HttpClient(new Handler(request =>
        {
            if (request.RequestUri!.AbsoluteUri == FabOAuthClient.TokenEndpoint)
            {
                refreshRequests++;
                Assert.Equal(HttpMethod.Post, request.Method);
                Assert.Equal("Basic", request.Headers.Authorization!.Scheme);
                Assert.Equal("grant_type=refresh_token&refresh_token=old-refresh&token_type=eg1",
                    request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
                return new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new
                {
                    access_token = "new-access", refresh_token = "new-refresh", account_id = "account", expires_in = 3600
                }), Encoding.UTF8, "application/json") };
            }
            libraryRequests++;
            Assert.Equal("/e/accounts/account/ue/library?count=100", request.RequestUri.PathAndQuery);
            Assert.Equal(libraryRequests == 1 ? "old-access" : "new-access", request.Headers.Authorization!.Parameter);
            return libraryRequests == 1 ? new(HttpStatusCode.Unauthorized)
                : new(HttpStatusCode.OK) { Content = new StringContent("""{"results":[],"cursors":{"next":null}}""", Encoding.UTF8, "application/json") };
        }));
        Assert.Empty(await new FabDownloadService(session, client).GetLibraryAsync(default));
        Assert.Equal(2, libraryRequests);
        Assert.Equal(1, refreshRequests);
        Assert.Equal("new-refresh", session.Snapshot()!.RefreshToken);
        var login = FabOAuthClient.CreateLoginRequest().LoginUri;
        Assert.Equal(FabOAuthClient.RedirectEndpoint, login.GetLeftPart(UriPartial.Path));
        Assert.Equal($"?clientId={FabOAuthClient.ClientId}&responseType=code", login.Query);
    }

    private static byte[] JsonManifest(int chunkSize, bool badFileHash = false) => JsonSerializer.SerializeToUtf8Bytes(new
    {
        ManifestFileVersion = Decimal(BitConverter.GetBytes(13)),
        ChunkHashList = new Dictionary<string, string> { [GuidText] = Decimal(BitConverter.GetBytes(RollingHash)) },
        ChunkShaList = new Dictionary<string, string> { [GuidText] = Convert.ToHexString(SHA1.HashData(Payload)) },
        ChunkFilesizeList = new Dictionary<string, string> { [GuidText] = Decimal(BitConverter.GetBytes((long)chunkSize)) },
        DataGroupList = new Dictionary<string, string> { [GuidText] = "7" },
        FileManifestList = new[] { new { Filename = FileName, FileHash = Convert.ToHexString(SHA1.HashData(badFileHash ? new byte[] { 0 } : FileBytes)),
            FileChunkParts = new[] { new { Guid = GuidText, Offset = Decimal(BitConverter.GetBytes(3)), Size = Decimal(BitConverter.GetBytes(FileBytes.Length)) } } } }
    });

    private static byte[] MakeChunk(bool compressed, uint firstGuidWord = 1)
    {
        var stored = compressed ? Compress(Payload) : Payload;
        return Write(writer =>
        {
            writer.Write(0xb1fe3aa2u); writer.Write(3); writer.Write(66); writer.Write(stored.Length);
            WriteGuid(writer, firstGuidWord); writer.Write(RollingHash); writer.Write((byte)(compressed ? 1 : 0));
            writer.Write(SHA1.HashData(Payload)); writer.Write((byte)2); writer.Write(Payload.Length); writer.Write(stored);
        });
    }

    private static byte[] MultiChunkManifest(byte[][] chunks, bool badFirstFileHash = false, int? declaredChunkSize = null)
    {
        var guids = Enumerable.Range(1, chunks.Length).Select(index => $"{index:X8}000000020000000300000004").ToArray();
        return JsonSerializer.SerializeToUtf8Bytes(new
        {
            ManifestFileVersion = Decimal(BitConverter.GetBytes(13)),
            ChunkHashList = guids.ToDictionary(guid => guid, _ => Decimal(BitConverter.GetBytes(RollingHash))),
            ChunkShaList = guids.ToDictionary(guid => guid, _ => Convert.ToHexString(SHA1.HashData(Payload))),
            ChunkFilesizeList = guids.Select((guid, index) => (guid, index)).ToDictionary(item => item.guid,
                item => Decimal(BitConverter.GetBytes((long)(declaredChunkSize ?? chunks[item.index].Length)))),
            DataGroupList = guids.ToDictionary(guid => guid, _ => "7"),
            FileManifestList = guids.Append(guids[0]).Select((guid, index) => new
            {
                Filename = $"Content/asset-{index}.uasset",
                FileHash = Convert.ToHexString(SHA1.HashData(badFirstFileHash && index == 0 ? new byte[] { 0 } : FileBytes)),
                FileChunkParts = new[] { new { Guid = guid, Offset = Decimal(BitConverter.GetBytes(3)), Size = Decimal(BitConverter.GetBytes(FileBytes.Length)) } }
            }).ToArray()
        });
    }

    private static byte[] BinaryManifest(int chunkSize, bool compressed, int version = 21)
    {
        var body = Write(writer =>
        {
            Section(writer, section =>
            {
                section.Write((byte)2); section.Write(version); section.Write((byte)0); section.Write(0);
                for (var i = 0; i < 4; i++) FString(section, "test");
                section.Write(0);
                for (var i = 0; i < 6; i++) FString(section, "");
            });
            Section(writer, section =>
            {
                section.Write((byte)0); section.Write(1); WriteGuid(section); section.Write(RollingHash);
                section.Write(SHA1.HashData(Payload)); section.Write((byte)7);
                if (version >= 16) section.Write(Payload.Length);
                section.Write((long)chunkSize);
            });
            Section(writer, section =>
            {
                section.Write((byte)0); section.Write(1); FString(section, FileName); FString(section, "");
                section.Write(SHA1.HashData(FileBytes)); section.Write((byte)0); section.Write(0); section.Write(1);
                Section(section, part => { WriteGuid(part); part.Write(3); part.Write(FileBytes.Length); });
            });
            Section(writer, section => section.Write((byte)99));
        });
        var stored = compressed ? Compress(body) : body;
        return Write(writer =>
        {
            writer.Write(0x44bec00cu); writer.Write(version >= 14 ? 41 : 37); writer.Write(body.Length); writer.Write(stored.Length);
            writer.Write(SHA1.HashData(body)); writer.Write((byte)(compressed ? 1 : 0));
            if (version >= 14) writer.Write(version);
            writer.Write(stored);
        });
    }

    private static byte[] Write(Action<BinaryWriter> action)
    {
        using var memory = new MemoryStream();
        using (var writer = new BinaryWriter(memory, Encoding.UTF8, leaveOpen: true)) action(writer);
        return memory.ToArray();
    }
    private static void Section(BinaryWriter writer, Action<BinaryWriter> action)
    {
        var bytes = Write(action); writer.Write(bytes.Length + 4); writer.Write(bytes);
    }
    private static void FString(BinaryWriter writer, string text)
    {
        if (text.Any(c => c > 127))
        {
            var bytes = Encoding.Unicode.GetBytes(text + "\0"); writer.Write(-bytes.Length / 2); writer.Write(bytes);
        }
        else
        {
            var bytes = Encoding.UTF8.GetBytes(text); writer.Write(bytes.Length + 1); writer.Write(bytes); writer.Write((byte)0);
        }
    }
    private static void WriteGuid(BinaryWriter writer, uint first = 1) { writer.Write(first); for (uint i = 2; i <= 4; i++) writer.Write(i); }
    private static string Decimal(byte[] bytes) => string.Concat(bytes.Select(value => value.ToString("D3")));
    private static byte[] Compress(byte[] bytes)
    {
        using var memory = new MemoryStream();
        using (var compressor = new ZLibStream(memory, CompressionLevel.Fastest, leaveOpen: true)) compressor.Write(bytes);
        return memory.ToArray();
    }
    private static HttpResponseMessage Response(byte[] bytes) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
    private static string TempFolder()
    {
        var folder = Path.Combine(Path.GetTempPath(), "FabDownloadTests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        return folder;
    }
    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(response(request));
    }
    private sealed class AsyncHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => response(request, cancellationToken);
    }
}
