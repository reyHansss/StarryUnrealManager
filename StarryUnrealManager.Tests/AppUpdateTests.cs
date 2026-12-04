using System.Runtime.InteropServices;
using System.Text.Json;
using StarryUnrealManager.Helpers;
using StarryUnrealManager.Services;

namespace StarryUnrealManager.Tests;

/// <summary>
/// 应用内更新挑包和校验值：安装版要拿到 Setup.exe、zip 版拿到 zip，SHA-256 读错了会把好包当坏包删掉，
/// 或者让坏包通过校验；应用里只显示发布说明的「更新内容」一节。发布 JSON 照 v0.6.2 的真实返回裁剪。
/// </summary>
public class AppUpdateTests
{
    private const string SetupHash = "fb14a08b3ed75560baa60128ce702683158a354fe76fd2f3f6db674c31462f65";
    private const string ZipHash = "040dfcc3ac5a1683593da9e30acc92850bd5bb6d907963a5cc3bc58c73c336cc";

    private static readonly string ReleaseJson = $$"""
        {
          "tag_name": "v0.6.2",
          "html_url": "https://github.com/reyHansss/StarryUnrealManager/releases/tag/v0.6.2",
          "published_at": "2026-12-03T11:59:00Z",
          "body": "## 更新内容\r\n\r\n- 版本信息和检查更新移到「设置 → 关于」。\r\n",
          "assets": [
            { "name": "StarryUnrealManager-v0.6.2-win-x64-Setup.exe", "size": 78836845, "digest": "sha256:{{SetupHash}}",
              "browser_download_url": "https://github.com/reyHansss/StarryUnrealManager/releases/download/v0.6.2/StarryUnrealManager-v0.6.2-win-x64-Setup.exe" },
            { "name": "StarryUnrealManager-v0.6.2-win-x64-Setup.exe.sha256", "size": 111, "digest": null,
              "browser_download_url": "https://github.com/reyHansss/StarryUnrealManager/releases/download/v0.6.2/StarryUnrealManager-v0.6.2-win-x64-Setup.exe.sha256" },
            { "name": "StarryUnrealManager-v0.6.2-win-x64.zip", "size": 107172156, "digest": "sha256:{{ZipHash.ToUpperInvariant()}}",
              "browser_download_url": "https://github.com/reyHansss/StarryUnrealManager/releases/download/v0.6.2/StarryUnrealManager-v0.6.2-win-x64.zip" }
          ]
        }
        """;

    private static Models.AppRelease Release()
    {
        using var document = JsonDocument.Parse(ReleaseJson);
        Assert.True(SemanticVersion.TryParse("v0.6.2", out var version));
        return VersionCheckService.ReadRelease(document.RootElement, "v0.6.2", version);
    }

    [Fact]
    public void 发布信息读出日期_说明和每个文件的_SHA256()
    {
        var release = Release();

        Assert.Equal(new DateTimeOffset(2026, 12, 3, 11, 59, 0, TimeSpan.Zero), release.PublishedAt);
        Assert.StartsWith("## 更新内容", release.Notes);
        Assert.Equal("https://github.com/reyHansss/StarryUnrealManager/releases/tag/v0.6.2", release.PageUrl);
        Assert.Equal(3, release.Assets.Count);
        Assert.Equal(SetupHash, release.Assets[0].Sha256);
        Assert.Null(release.Assets[1].Sha256);
        Assert.Equal(ZipHash, release.Assets[2].Sha256);
        Assert.Equal(78836845, release.Assets[0].Size);
    }

    [Theory]
    [InlineData(true, Architecture.X64, "StarryUnrealManager-v0.6.2-win-x64-Setup.exe")]
    [InlineData(false, Architecture.X64, "StarryUnrealManager-v0.6.2-win-x64.zip")]
    [InlineData(true, Architecture.Arm64, null)]
    public void 安装版下安装包_免安装版下_zip(bool installed, Architecture architecture, string? expected)
    {
        Assert.Equal(expected, AppUpdateFiles.FindPackage(Release(), installed, architecture)?.Name);
    }

    [Theory]
    [InlineData("sha256:" + SetupHash, SetupHash)]
    [InlineData(SetupHash + "  StarryUnrealManager-v0.6.2-win-x64-Setup.exe\r\n", SetupHash)] // release.yml 生成的 .sha256
    [InlineData("FB14A08B3ED75560BAA60128CE702683158A354FE76FD2F3F6DB674C31462F65 *Setup.exe", SetupHash)]
    [InlineData("sha512:" + SetupHash, null)]
    [InlineData("fb14a08b", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void 校验值只认_64_位十六进制的_SHA256(string? text, string? expected)
    {
        Assert.Equal(expected, AppUpdateFiles.ParseSha256(text));
    }

    [Fact]
    public void 应用里只显示更新内容一节_安装说明和完整变更不显示()
    {
        const string body = "## 更新内容\r\n\r\n- 顶栏和侧栏共用毛玻璃背景，\r\n  随「页面不透明度」一起调整。\r\n- 版本信息移到「设置 → 关于」。\r\n  - 可以手动重新检查\r\n\r\n" +
                            "## Windows x64\r\n\r\n- 安装版运行 `Setup.exe`。\r\n- 两个包均附 SHA-256 校验文件。\r\n\r\n" +
                            "**完整变更** [v0.6.1 到 v0.6.2](https://github.com/reyHansss/StarryUnrealManager/compare/v0.6.1...v0.6.2)\r\n";

        Assert.Equal(
            new (int, string)[] { (0, "顶栏和侧栏共用毛玻璃背景，随「页面不透明度」一起调整。"), (0, "版本信息移到「设置 → 关于」。"), (1, "可以手动重新检查") },
            ReleaseNotes.Changes(body));
    }
}
