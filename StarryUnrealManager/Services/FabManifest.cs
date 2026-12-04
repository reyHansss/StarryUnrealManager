using System.Globalization;
using System.Text.Json;

namespace StarryUnrealManager.Services;

internal sealed record FabCdnCandidate(Uri ManifestUrl, Uri BaseUrl)
{
    public string ChunkQuery => ManifestUrl.Query;
}

internal sealed record FabManifestDescriptor(FabCdnCandidate[] Candidates, string BuildVersion, string ManifestHash)
{
    private const int MaxCandidates = 4;
    private const int MaxDownloadInfo = 16;
    private const int MaxDistributionPoints = 32;
    internal static readonly string[] ApprovedOrigins =
    [
        "https://egdownload.fastly-edge.com",
        "https://epicgames-download1.akamaized.net",
        "https://egs-cloudfront-chunks.epicgamescdn.com"
    ];

    internal static FabManifestDescriptor Parse(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object
            || !TryProperty(root, "downloadInfo", "download_info", out var downloads)
            || downloads.ValueKind != JsonValueKind.Array
            || downloads.GetArrayLength() is 0 or > MaxDownloadInfo)
            throw Invalid("Fab 下载清单响应没有可用的分发信息。");

        var candidates = new List<FabCdnCandidate>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var buildVersion = "";
        var manifestHash = "";
        foreach (var artifact in downloads.EnumerateArray())
        {
            if (artifact.ValueKind != JsonValueKind.Object)
                continue;
            if (buildVersion.Length == 0)
                buildVersion = ReadFirstString(artifact, "buildVersion", "build_version");
            if (manifestHash.Length == 0)
                manifestHash = ReadFirstString(artifact, "manifestHash", "manifest_hash");

            if (!TryProperty(artifact, "distributionPoints", "distribution_points", out var points)
                || !TryProperty(artifact, "distributionPointBaseUrls", "distribution_point_base_urls", out var bases)
                || points.ValueKind != JsonValueKind.Array
                || bases.ValueKind != JsonValueKind.Array
                || points.GetArrayLength() > MaxDistributionPoints
                || bases.GetArrayLength() > MaxDistributionPoints)
                continue;

            var pointsByOrigin = new Dictionary<string, Uri>(StringComparer.OrdinalIgnoreCase);
            foreach (var point in points.EnumerateArray())
            {
                if (point.ValueKind != JsonValueKind.Object)
                    continue;
                var raw = ReadFirstString(point, "manifestUrl", "manifest_url");
                if (raw.Length == 0)
                    continue;
                var manifest = ValidateCdnUri(raw, allowQuery: true);
                pointsByOrigin.TryAdd(Origin(manifest), manifest);
            }

            foreach (var rawBase in bases.EnumerateArray())
            {
                if (candidates.Count >= MaxCandidates)
                    break;
                if (rawBase.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(rawBase.GetString()))
                    continue;
                var baseUrl = ValidateCdnUri(rawBase.GetString()!, allowQuery: false, stripQuery: true);
                if (!pointsByOrigin.TryGetValue(Origin(baseUrl), out var manifestUrl))
                    continue;
                var key = baseUrl.AbsoluteUri + "\0" + manifestUrl.AbsoluteUri;
                if (seen.Add(key))
                    candidates.Add(new FabCdnCandidate(manifestUrl, baseUrl));
            }
            if (candidates.Count >= MaxCandidates)
                break;
        }

        return candidates.Count == 0
            ? throw Invalid("Fab 下载清单没有位于受支持 CDN 的下载地址。")
            : new FabManifestDescriptor(candidates.ToArray(), buildVersion, manifestHash);
    }

    internal static Uri ValidateCdnUri(string value, bool allowQuery, bool stripQuery = false)
    {
        if (value.Length is 0 or > 16384 || value.Any(character => char.IsControl(character) || char.IsWhiteSpace(character)))
            throw Invalid("Fab 返回了无效的 CDN 地址。");
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps
            || !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Fragment)
            || (!allowQuery && !stripQuery && !string.IsNullOrEmpty(uri.Query)) || !ApprovedOrigins.Contains(Origin(uri), StringComparer.OrdinalIgnoreCase))
            throw Invalid("Fab 返回了不受支持的 CDN 地址。");
        if (!stripQuery || string.IsNullOrEmpty(uri.Query))
            return uri;
        var builder = new UriBuilder(uri) { Query = "" };
        return builder.Uri;
    }

    internal static string Origin(Uri uri) => uri.GetLeftPart(UriPartial.Authority);

    internal static FabFailure Invalid(string message) => new(message);

    private static bool TryProperty(JsonElement element, string camel, string snake, out JsonElement value) =>
        element.TryGetProperty(camel, out value) || element.TryGetProperty(snake, out value);

    private static string ReadFirstString(JsonElement element, params string[] names)
    {
        foreach (var name in names)
            if (element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String)
                return value.GetString() ?? "";
        return "";
    }
}
