using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace DreamUnrealManager.Services;

internal sealed class FabFailure(string message, bool expired = false) : Exception(message)
{
    public bool Expired { get; } = expired;
}

internal static class FabSize
{
    private static readonly string[] Units = ["B", "KB", "MB", "GB", "TB"];

    internal static string Format(double bytes)
    {
        var unit = 0;
        for (; bytes >= 1024 && unit < Units.Length - 1; unit++)
            bytes /= 1024;
        return bytes.ToString(unit == 0 ? "F0" : "F1", System.Globalization.CultureInfo.InvariantCulture) + " " + Units[unit];
    }
}

internal sealed record FabAuthTokens(
    string AccessToken,
    string RefreshToken,
    string AccountId,
    string DisplayName,
    DateTimeOffset ExpiresAt,
    DateTimeOffset? RefreshExpiresAt);

internal sealed record FabLoginRequest(Uri LoginUri);

internal sealed record FabProjectVersion(string ArtifactId, string[] EngineVersions, string[] TargetPlatforms)
{
    // The card's version picker reads "artifact — UE versions [platforms]".
    [JsonIgnore]
    public string Display => $"{ArtifactId} — {Engines} [{(TargetPlatforms.Length == 0 ? "全部平台" : string.Join(", ", TargetPlatforms))}]";

    [JsonIgnore]
    public string Engines => EngineVersions.Length == 0 ? "未标注 UE 版本" : FabEngine.Join(EngineVersions);
}

internal sealed record FabLibraryAsset(
    string Id,
    string Namespace,
    string Title,
    string Seller,
    string ListingType,
    string DistributionMethod,
    string Thumbnail,
    FabProjectVersion[] Versions);

// Fab lists engines as "UE_5.7"; cards show them newest first as "UE 5.7, 5.6".
internal static class FabEngine
{
    internal static string Short(string version) =>
        version.StartsWith("UE_", StringComparison.OrdinalIgnoreCase) ? version[3..] : version;

    internal static double Order(string version)
    {
        var parts = Short(version).Split('.');
        return parts.Length >= 2 && int.TryParse(parts[0], out var major) && int.TryParse(parts[1], out var minor) ? major * 1000 + minor : -1;
    }

    internal static string Join(IEnumerable<string> versions) => "UE " + string.Join(", ", versions.Select(Short));
}

internal sealed class FabAuthSession
{
    private readonly object _lock = new();
    private FabAuthTokens? _tokens;

    public string? DisplayName
    {
        get { lock (_lock) return _tokens?.DisplayName; }
    }

    public string? AccountId
    {
        get { lock (_lock) return _tokens?.AccountId; }
    }

    public bool IsSignedIn
    {
        get { lock (_lock) return _tokens is not null; }
    }

    public FabAuthTokens? Snapshot()
    {
        lock (_lock) return _tokens;
    }

    public void SignIn(FabAuthTokens tokens)
    {
        lock (_lock) _tokens = tokens;
    }

    public void SignOut()
    {
        lock (_lock) _tokens = null;
    }
}

internal static class FabTokenRules
{
    internal const int MaxTokenLength = 16 * 1024;
    private static readonly Regex AccessTokenPattern = new("\\A[A-Za-z0-9._~+/-]+=*\\z", RegexOptions.CultureInvariant);

    public static bool IsAccessToken(string? value) => value is { Length: > 0 and <= MaxTokenLength } && AccessTokenPattern.IsMatch(value);

    public static bool IsRefreshToken(string? value) => value is { Length: > 0 and <= MaxTokenLength }
        && value.All(character => character is >= '!' and <= '~');
}
