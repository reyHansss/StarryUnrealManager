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
    public string Display
    {
        get
        {
            var engines = EngineVersions.Length == 0
                ? "无 UE 版本"
                : string.Join(", ", EngineVersions.Select(version => version.StartsWith("UE_", StringComparison.OrdinalIgnoreCase) ? version : $"UE {version}"));
            return TargetPlatforms.Length == 0 ? engines : $"{engines} · {string.Join(", ", TargetPlatforms)}";
        }
    }
}

internal sealed record FabLibraryAsset(
    string Id,
    string Namespace,
    string Title,
    string Seller,
    FabProjectVersion[] Versions)
{
    public string Subtitle => string.IsNullOrWhiteSpace(Seller) ? Namespace : $"{Seller} · {Namespace}";
    public string VersionSummary => Versions.Length == 0 ? "无 UE 版本" : $"{Versions.Length} 个 UE 版本";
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
