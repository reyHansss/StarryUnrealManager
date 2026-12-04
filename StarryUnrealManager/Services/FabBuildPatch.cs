using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace StarryUnrealManager.Services;

internal sealed record FabChunk(string Guid, ulong Hash, byte[] Sha, byte Group, int Window, long Size);
internal sealed record FabChunkPart(string Guid, int Offset, int Size);
internal sealed record FabFile(string Name, byte[] Sha, FabChunkPart[] Parts)
{
    internal long Size => Parts.Sum(part => (long)part.Size);
}
internal sealed record FabBuildPatch(int Version, FabChunk[] Chunks, FabFile[] Files)
{
    internal const int MaxChunkBytes = 128 * 1024 * 1024;
    internal const int MaxManifestBytes = 64 * 1024 * 1024;

    // Protocol layouts follow the user's fab-chrome-extension-main/lib/browser-manifest-parser.js.
    internal static FabBuildPatch Parse(byte[] bytes, CancellationToken token = default)
    {
        try
        {
            Require(bytes.Length is > 0 and <= MaxManifestBytes);
            var first = bytes.AsSpan().StartsWith(new byte[] { 239, 187, 191 }) ? 3 : 0;
            while (first < bytes.Length && bytes[first] is 9 or 10 or 13 or 32) first++;
            if (first < bytes.Length && bytes[first] == '{')
                return ParseJson(bytes.AsMemory(first), token).Validate(token);
            var reader = new Reader(bytes);
            Require(reader.U32() == 0x44bec00c);
            var header = reader.Int();
            var unpacked = reader.Int();
            var packed = reader.Int();
            var sha = reader.Bytes(20);
            var flags = reader.U8();
            Require(header is 37 or 41 && packed == bytes.Length - header);
            var version = header == 41 ? reader.Int() : (int?)null;
            Require(version is null or >= 0 and <= 21);
            var body = Unpack(reader.Bytes(packed), flags, unpacked, token);
            CheckSha(body, sha);
            return ParseBinary(new Reader(body), version, token).Validate(token);
        }
        catch (Exception ex) when (ex is JsonException or FormatException or OverflowException or DecoderFallbackException
            or ArgumentException or InvalidDataException or KeyNotFoundException or InvalidOperationException)
        {
            throw new FabFailure("Fab 下载清单损坏或使用了暂不支持的格式。");
        }
    }

    private FabBuildPatch Validate(CancellationToken token)
    {
        Require(Chunks.Length <= 65536 && Files.Length is > 0 and <= 65536);
        var chunks = new Dictionary<string, FabChunk>(StringComparer.Ordinal);
        foreach (var chunk in Chunks)
        {
            token.ThrowIfCancellationRequested();
            Require(chunk.Window is > 0 and <= MaxChunkBytes && chunk.Size is > 0 and <= MaxChunkBytes + 65536);
            Require(chunks.TryAdd(chunk.Guid, chunk));
        }
        long total = 0;
        var parts = 0;
        foreach (var file in Files)
        {
            token.ThrowIfCancellationRequested();
            parts = checked(parts + file.Parts.Length);
            Require(parts <= 524288);
            foreach (var part in file.Parts)
            {
                Require(chunks.TryGetValue(part.Guid, out var chunk));
                Require(part.Offset >= 0 && part.Size > 0 && (long)part.Offset + part.Size <= chunk!.Window);
            }
            total = checked(total + file.Size);
            Require(total <= 512L * 1024 * 1024 * 1024);
        }
        return this;
    }

    private static FabBuildPatch ParseJson(ReadOnlyMemory<byte> bytes, CancellationToken token)
    {
        Require(bytes.Length <= 32 * 1024 * 1024);
        using var json = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 32 });
        var root = json.RootElement;
        var version = checked((int)DecimalNumber(root.GetProperty("ManifestFileVersion"), 4));
        if (version == 255) version = 8;
        Require(version <= 13);
        var hashes = GuidMap(root.GetProperty("ChunkHashList"));
        var sizes = GuidMap(root.GetProperty("ChunkFilesizeList"));
        var groups = GuidMap(root.GetProperty("DataGroupList"));
        var shas = root.TryGetProperty("ChunkShaList", out var shaList) ? GuidMap(shaList) : [];
        Require(sizes.Keys.Concat(groups.Keys).Concat(shas.Keys).All(hashes.ContainsKey));
        var chunks = hashes.Select(pair =>
        {
            token.ThrowIfCancellationRequested();
            Require(sizes.ContainsKey(pair.Key) && groups.ContainsKey(pair.Key));
            return new FabChunk(pair.Key, DecimalNumber(pair.Value, 8),
                shas.TryGetValue(pair.Key, out var sha) ? JsonSha(sha) : [],
                byte.Parse(groups[pair.Key].GetString()!, CultureInfo.InvariantCulture), 1024 * 1024,
                checked((long)DecimalNumber(sizes[pair.Key], 8)));
        }).ToArray();
        var filesJson = root.GetProperty("FileManifestList");
        Require(filesJson.ValueKind == JsonValueKind.Array && filesJson.GetArrayLength() <= 65536);
        var totalParts = 0;
        var files = filesJson.EnumerateArray().Select(file =>
        {
            token.ThrowIfCancellationRequested();
            Require(!file.TryGetProperty("SymlinkTarget", out var link) || link.GetString() is null or "");
            var partsJson = file.GetProperty("FileChunkParts");
            Require(partsJson.ValueKind == JsonValueKind.Array);
            totalParts = checked(totalParts + partsJson.GetArrayLength());
            Require(totalParts <= 524288);
            var parts = partsJson.EnumerateArray().Select(part => new FabChunkPart(
                GuidText(part.GetProperty("Guid").GetString()!),
                checked((int)DecimalNumber(part.GetProperty("Offset"), 4)),
                checked((int)DecimalNumber(part.GetProperty("Size"), 4)))).ToArray();
            return new FabFile(file.GetProperty("Filename").GetString()!,
                file.TryGetProperty("FileHash", out var sha) ? JsonSha(sha) : [], parts);
        }).ToArray();
        return new FabBuildPatch(version, chunks, files);
    }

    private static Dictionary<string, JsonElement> GuidMap(JsonElement json)
    {
        Require(json.ValueKind == JsonValueKind.Object);
        var map = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var item in json.EnumerateObject())
            Require(map.Count < 65536 && map.TryAdd(GuidText(item.Name), item.Value));
        return map;
    }

    private static byte[] DecimalBytes(string? value, int size)
    {
        if (value is null) throw new FabFailure("Fab 清单缺少有效的数值字段。");
        Require(value.Length == size * 3 && value.All(c => c is >= '0' and <= '9'));
        var bytes = new byte[size];
        for (var i = 0; i < size; i++) bytes[i] = byte.Parse(value.AsSpan(i * 3, 3), CultureInfo.InvariantCulture);
        return bytes;
    }

    private static ulong DecimalNumber(JsonElement value, int size)
    {
        var bytes = DecimalBytes(value.GetString()!, size);
        return size == 4 ? BinaryPrimitives.ReadUInt32LittleEndian(bytes) : BinaryPrimitives.ReadUInt64LittleEndian(bytes);
    }

    private static byte[] JsonSha(JsonElement value)
    {
        var text = value.GetString() ?? "";
        return text.Length == 0 ? [] : text.Length == 40 ? Convert.FromHexString(text) : DecimalBytes(text, 20);
    }

    private static string GuidText(string? text)
    {
        var guid = (text ?? "").Replace("-", "").ToUpperInvariant();
        Require(guid.Length == 32 && guid.All(Uri.IsHexDigit));
        return guid;
    }

    private static FabBuildPatch ParseBinary(Reader reader, int? headerVersion, CancellationToken token)
    {
        var meta = reader.Section();
        var metaVersion = meta.U8();
        var version = meta.Int();
        Require(metaVersion <= 2 && version <= 21 && (headerVersion is null ? version < 14 : headerVersion == version && version >= 14));
        Require(meta.U8() == 0); // File-data manifests do not use the chunk protocol.
        meta.U32();
        for (var i = 0; i < 4; i++) meta.String();
        var prereqs = meta.Count(16384, 4);
        for (var i = 0; i < prereqs; i++) meta.String();
        for (var i = 0; i < 3 + (metaVersion >= 1 ? 1 : 0) + (metaVersion >= 2 ? 2 : 0); i++) meta.String();

        var data = reader.Section();
        Require(data.U8() == 0);
        var count = data.Count(65536, version >= 16 ? 57 : 53);
        var guids = new string[count];
        var hashes = new ulong[count];
        var shas = new byte[count][];
        var groups = new byte[count];
        var windows = new int[count];
        for (var i = 0; i < count; i++) guids[i] = data.Guid();
        for (var i = 0; i < count; i++) hashes[i] = data.U64();
        for (var i = 0; i < count; i++) shas[i] = data.Bytes(20);
        for (var i = 0; i < count; i++) groups[i] = data.U8();
        for (var i = 0; i < count; i++) windows[i] = version >= 16 ? data.Int() : 1024 * 1024;
        var chunks = new FabChunk[count];
        for (var i = 0; i < count; i++)
        {
            token.ThrowIfCancellationRequested();
            chunks[i] = new FabChunk(guids[i], hashes[i], shas[i], groups[i], windows[i], checked((long)data.U64()));
        }

        data = reader.Section();
        Require(data.U8() <= 2);
        count = data.Count(65536, 4);
        var names = new string[count];
        shas = new byte[count][];
        for (var i = 0; i < count; i++) names[i] = data.String();
        for (var i = 0; i < count; i++) Require(data.String().Length == 0);
        for (var i = 0; i < count; i++) shas[i] = data.Bytes(20);
        for (var i = 0; i < count; i++) Require((data.U8() & ~7) == 0);
        var totalTags = 0;
        for (var i = 0; i < count; i++)
        {
            var tags = data.Count(4096, 4);
            totalTags = checked(totalTags + tags);
            Require(totalTags <= 262144);
            for (var tag = 0; tag < tags; tag++) data.String();
        }
        var files = new FabFile[count];
        var totalParts = 0;
        for (var i = 0; i < count; i++)
        {
            token.ThrowIfCancellationRequested();
            var partsCount = data.Count(524288, 28);
            totalParts = checked(totalParts + partsCount);
            Require(totalParts <= 524288);
            var parts = new FabChunkPart[partsCount];
            for (var part = 0; part < partsCount; part++)
            {
                var section = data.Section();
                parts[part] = new FabChunkPart(section.Guid(), section.Int(), section.Int());
            }
            files[i] = new FabFile(names[i], shas[i], parts);
        }
        var extensions = 0;
        while (reader.Remaining > 0)
        {
            Require(++extensions <= 17);
            reader.Section();
        }
        return new FabBuildPatch(version, chunks, files);
    }

    internal static byte[] DecodeChunk(byte[] bytes, FabChunk expected, CancellationToken token)
    {
        var output = new byte[expected.Window];
        DecodeChunk(bytes, bytes.Length, expected, output, token);
        return output;
    }

    // Decodes into a caller-owned buffer, so the downloader reuses pooled memory for every chunk.
    internal static void DecodeChunk(byte[] bytes, int length, FabChunk expected, byte[] output, CancellationToken token)
    {
        try { ReadChunk(bytes, length, expected, output, token); }
        catch (OverflowException) { throw new FabFailure("Fab 分块头包含超出范围的尺寸。"); }
    }

    private static void ReadChunk(byte[] bytes, int length, FabChunk expected, byte[] output, CancellationToken token)
    {
        var reader = new Reader(bytes, 0, length);
        Require(length == expected.Size && output.Length >= expected.Window && reader.U32() == 0xb1fe3aa2);
        var version = reader.Int();
        Require(version is >= 1 and <= 3);
        var header = reader.Int();
        var storedSize = reader.Int();
        Require(header == (version == 3 ? 66 : version == 2 ? 62 : 41));
        Require(reader.Guid() == expected.Guid && reader.U64() == expected.Hash);
        var flags = reader.U8();
        var sha = version >= 2 ? reader.Bytes(20) : [];
        var hashType = version >= 2 ? reader.U8() : 0;
        Require((hashType & ~3) == 0 && ((hashType & 2) == 0 || sha.Any(b => b != 0)));
        var unpackedSize = version >= 3 ? reader.Int() : expected.Window;
        Require(unpackedSize == expected.Window && storedSize == length - header);
        Require((flags & 1) == 0 || storedSize <= 64 * 1024 * 1024);
        Unpack(bytes, header, storedSize, flags, output, unpackedSize, token);
        CheckSha(output.AsSpan(0, unpackedSize), sha);
        CheckSha(output.AsSpan(0, unpackedSize), expected.Sha);
    }

    private static byte[] Unpack(byte[] bytes, byte flags, int expected, CancellationToken token)
    {
        Require(expected is >= 0 and <= MaxChunkBytes);
        var output = new byte[expected];
        Unpack(bytes, 0, bytes.Length, flags, output, expected, token);
        return output;
    }

    private static void Unpack(byte[] bytes, int offset, int count, byte flags, byte[] output, int expected, CancellationToken token)
    {
        Require((flags & ~1) == 0 && expected is >= 0 and <= MaxChunkBytes && output.Length >= expected);
        if (flags == 0)
        {
            Require(count == expected);
            Buffer.BlockCopy(bytes, offset, output, 0, count);
            return;
        }
        using var input = new MemoryStream(bytes, offset, count, writable: false);
        var zlib = count >= 2 && (bytes[offset] & 15) == 8 && ((bytes[offset] << 8) + bytes[offset + 1]) % 31 == 0;
        using Stream inflater = zlib ? new ZLibStream(input, CompressionMode.Decompress) : new DeflateStream(input, CompressionMode.Decompress);
        var position = 0;
        try
        {
            while (position < expected)
            {
                token.ThrowIfCancellationRequested();
                var read = inflater.Read(output, position, expected - position);
                Require(read > 0);
                position += read;
            }
            Require(inflater.ReadByte() == -1);
        }
        catch (InvalidDataException) { throw new FabFailure("Fab 压缩数据损坏，无法完成校验。"); }
    }

    internal static void CheckSha(ReadOnlySpan<byte> bytes, byte[] expected)
    {
        if (expected.Any(b => b != 0))
            Require(CryptographicOperations.FixedTimeEquals(SHA1.HashData(bytes), expected));
    }

    private static void Require(bool valid)
    {
        if (!valid) throw new FabFailure("Fab 下载数据的格式、尺寸或校验和不符合清单。");
    }

    private sealed class Reader(byte[] data, int start = 0, int? end = null)
    {
        private int _position = start;
        private readonly int _end = end ?? data.Length;
        internal int Remaining => _end - _position;
        internal byte[] Bytes(int count)
        {
            Require(count >= 0 && count <= Remaining);
            var bytes = data.AsSpan(_position, count).ToArray();
            _position += count;
            return bytes;
        }
        internal byte U8() => Bytes(1)[0];
        internal uint U32() => BinaryPrimitives.ReadUInt32LittleEndian(Bytes(4));
        internal int Int() => checked((int)U32());
        internal ulong U64() => BinaryPrimitives.ReadUInt64LittleEndian(Bytes(8));
        internal string Guid() => $"{U32():X8}{U32():X8}{U32():X8}{U32():X8}";
        internal int Count(int max, int bytesPerItem)
        {
            var count = Int();
            Require(count <= max && (long)count * bytesPerItem <= Remaining);
            return count;
        }
        internal Reader Section()
        {
            var size = Int();
            Require(size >= 4 && size - 4 <= Remaining);
            var section = new Reader(data, _position, _position + size - 4);
            _position += size - 4;
            return section;
        }
        internal string String()
        {
            var length = unchecked((int)U32());
            Require(length is >= -131073 and <= 262145);
            if (length == 0) return "";
            var bytes = Bytes(length > 0 ? length : checked(-length * 2));
            Require(bytes[^1] == 0 && (length > 0 || bytes[^2] == 0));
            return length > 0 ? new UTF8Encoding(false, true).GetString(bytes, 0, bytes.Length - 1)
                : new UnicodeEncoding(false, false, true).GetString(bytes, 0, bytes.Length - 2);
        }
    }
}
