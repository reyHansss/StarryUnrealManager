using System.Runtime.InteropServices;
using StarryUnrealManager.Models;

namespace StarryUnrealManager.Services;

/// <summary>
/// 应用内更新用到的发布文件：按安装方式和架构挑包，读出 SHA-256，找解压后的程序目录。
/// 文件名沿用 release.yml 的产物：StarryUnrealManager-v2.0.0-win-x64-Setup.exe 和 StarryUnrealManager-v2.0.0-win-x64.zip，
/// 各自带一个同名的 .sha256。
/// </summary>
internal static class AppUpdateFiles
{
    internal const string ExeName = "StarryUnrealManager.exe";

    /// <summary>安装版下安装包，解压即用的 zip 版下 zip。</summary>
    internal static AppReleaseAsset? FindPackage(AppRelease release, bool installed, Architecture architecture)
    {
        var suffix = $"-win-{architecture.ToString().ToLowerInvariant()}" + (installed ? "-Setup.exe" : ".zip");
        return release.Assets.FirstOrDefault(asset =>
            asset.Name.StartsWith("StarryUnrealManager-v", StringComparison.OrdinalIgnoreCase) &&
            asset.Name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));
    }

    internal static AppReleaseAsset? FindChecksum(AppRelease release, AppReleaseAsset package) =>
        release.Assets.FirstOrDefault(asset => string.Equals(asset.Name, package.Name + ".sha256", StringComparison.OrdinalIgnoreCase));

    /// <summary>从 API 的 digest（"sha256:…"）或 .sha256 文件（"哈希  文件名"）里取出小写的 64 位十六进制 SHA-256。</summary>
    internal static string? ParseSha256(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        var value = text.Trim();
        if (value.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
            value = value["sha256:".Length..];
        var hash = value.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries)[0];
        return hash.Length == 64 && hash.All(Uri.IsHexDigit) ? hash.ToLowerInvariant() : null;
    }

    /// <summary>从 zip 根目录沿唯一的包装目录查找程序。</summary>
    internal static string? FindAppRoot(string folder)
    {
        while (!File.Exists(Path.Combine(folder, ExeName)))
        {
            if (Directory.GetDirectories(folder) is not [var child])
                return null;
            folder = child;
        }
        return folder;
    }
}
