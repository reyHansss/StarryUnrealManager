using StarryUnrealManager.Helpers;

namespace StarryUnrealManager.Models;

/// <summary>GitHub 上的一个发布版本，只留应用内更新用得到的字段。</summary>
public sealed record AppRelease(
    SemanticVersion Version,
    string Tag,
    DateTimeOffset? PublishedAt,
    string Notes,
    string PageUrl,
    IReadOnlyList<AppReleaseAsset> Assets);

/// <summary>发布里的一个文件。Sha256 取自 API 的 digest（sha256:…），旧发布没有时为 null。</summary>
public sealed record AppReleaseAsset(string Name, Uri Url, long Size, string? Sha256);
