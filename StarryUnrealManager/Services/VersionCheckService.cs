using System;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using StarryUnrealManager.Contracts.Services;
using StarryUnrealManager.Helpers;
using StarryUnrealManager.Models;

namespace StarryUnrealManager.Services
{
    /// <summary>
    /// 通过 GitHub Releases API 检查新版本。
    ///
    /// 关键修正：网络失败时返回 Failed 状态而不是把错误信息当版本号返回，
    /// 否则调用方的 latest != current 恒为真，离线用户会永远看到“发现新版本”。
    /// </summary>
    public sealed class VersionCheckService : IVersionCheckService
    {
        private const string Owner = "reyHansss";
        private const string Repo = "StarryUnrealManager";
        internal const string RepositoryUrl = $"https://github.com/{Owner}/{Repo}";
        private const string ReleasesPage = $"{RepositoryUrl}/releases/latest";
        private const string Api = $"https://api.github.com/repos/{Owner}/{Repo}";
        // 只看正式版：/releases/latest 不返回预发布和草稿
        private const string LatestReleaseApi = $"{Api}/releases/latest";
        // 跳过了几个版本时，从发布列表里找出中间的版本
        private const string ReleasesApi = $"{Api}/releases?per_page=30";

        // 静态复用：每次检查都 new HttpClient 会耗尽 socket，且丢失连接池与 DNS 刷新。
        // 默认处理器按系统代理设置联网。
        private static readonly HttpClient Client = CreateClient();

        private static HttpClient CreateClient()
        {
            var client = new HttpClient
            {
                Timeout = TimeSpan.FromSeconds(10)
            };
            // GitHub API 强制要求 User-Agent，缺失会直接 403。
            client.DefaultRequestHeaders.UserAgent.ParseAdd("StarryUnrealManager");
            client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
            return client;
        }

        public async Task<UpdateCheckResult> CheckAsync(CancellationToken cancellationToken = default)
        {
            var currentText = App.AppVersion;

            if (!SemanticVersion.TryParse(currentText, out var current))
            {
                AppLogService.Warn($"无法解析本机版本号: {currentText}", "Update");
                return new UpdateCheckResult
                {
                    Status = UpdateCheckStatus.Failed,
                    CurrentVersion = currentText,
                    Error = "无法解析本机版本号",
                    ReleaseUrl = ReleasesPage
                };
            }

            try
            {
                using var response = await Client.GetAsync(LatestReleaseApi, cancellationToken).ConfigureAwait(false);

                if (!response.IsSuccessStatusCode)
                {
                    // 限流（403 + rate limit）在没配 token 时很常见，单独给一句人话提示。
                    var reason = response.StatusCode == HttpStatusCode.Forbidden
                        ? "GitHub API 请求频率受限，请稍后再试"
                        : $"GitHub 返回 {(int)response.StatusCode} {response.ReasonPhrase}";

                    AppLogService.Warn($"检查更新失败: {reason}", "Update");
                    return Failed(currentText, reason);
                }

                var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                using var document = JsonDocument.Parse(json);

                if (!document.RootElement.TryGetProperty("tag_name", out var tagElement) ||
                    tagElement.GetString() is not { Length: > 0 } tag)
                {
                    return Failed(currentText, "响应中没有 tag_name 字段");
                }

                if (!SemanticVersion.TryParse(tag, out var latest))
                {
                    AppLogService.Warn($"无法解析远端 tag: {tag}", "Update");
                    return Failed(currentText, $"无法解析远端版本号 {tag}");
                }

                var release = ReadRelease(document.RootElement, tag, latest);

                var status = latest.CompareTo(current) switch
                {
                    > 0 => UpdateCheckStatus.UpdateAvailable,
                    < 0 => UpdateCheckStatus.Ahead,
                    _ => UpdateCheckStatus.UpToDate
                };

                AppLogService.Info($"检查更新完成: 本机 {current}，远端 {latest}，结果 {status}", "Update");

                return new UpdateCheckResult
                {
                    Status = status,
                    CurrentVersion = current.ToString(),
                    LatestVersion = latest.ToString(),
                    ReleaseUrl = release.PageUrl,
                    Release = release,
                    NewReleases = status == UpdateCheckStatus.UpdateAvailable
                        ? await ReadNewReleasesAsync(current, release, cancellationToken).ConfigureAwait(false)
                        : []
                };
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (TaskCanceledException)
            {
                // HttpClient 超时也走 TaskCanceledException，这里与用户取消区分开。
                return Failed(currentText, "请求超时");
            }
            catch (Exception ex)
            {
                AppLogService.Error("检查更新异常", ex, "Update");
                return Failed(currentText, ex.Message);
            }
        }

        /// <summary>读出应用内更新要用的字段：发布日期、更新说明，以及各文件的下载地址、大小和 SHA-256。</summary>
        internal static AppRelease ReadRelease(JsonElement root, string tag, SemanticVersion version)
        {
            var assets = new List<AppReleaseAsset>();
            if (root.TryGetProperty("assets", out var list) && list.ValueKind == JsonValueKind.Array)
            {
                foreach (var asset in list.EnumerateArray())
                {
                    if (Text(asset, "name") is not { Length: > 0 } name ||
                        !Uri.TryCreate(Text(asset, "browser_download_url"), UriKind.Absolute, out var url))
                    {
                        continue;
                    }

                    var size = asset.TryGetProperty("size", out var sizeElement) && sizeElement.TryGetInt64(out var bytes) ? bytes : 0;
                    assets.Add(new AppReleaseAsset(name, url, size, AppUpdateFiles.ParseSha256(Text(asset, "digest"))));
                }
            }

            DateTimeOffset? published = DateTimeOffset.TryParse(Text(root, "published_at"), CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal, out var date) ? date : null;
            var page = Text(root, "html_url");
            return new AppRelease(version, tag, published, Text(root, "body") ?? string.Empty,
                string.IsNullOrWhiteSpace(page) ? ReleasesPage : page, assets);
        }

        // 读不到发布列表时只列最新的那一版，不影响更新本身
        private static async Task<IReadOnlyList<AppRelease>> ReadNewReleasesAsync(SemanticVersion current, AppRelease latest,
            CancellationToken cancellationToken)
        {
            try
            {
                using var response = await Client.GetAsync(ReleasesApi, cancellationToken).ConfigureAwait(false);
                if (response.IsSuccessStatusCode)
                {
                    using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
                    return ReadNewReleases(document.RootElement, current, latest);
                }

                AppLogService.Warn($"读取发布列表失败: GitHub 返回 {(int)response.StatusCode}", "Update");
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                AppLogService.Warn($"读取发布列表失败: {ex.Message}", "Update");
            }

            return [latest];
        }

        /// <summary>比本机新、不晚于最新版的正式版，从新到旧，跳过了几个版本时每个版本的更新说明都要列出来。</summary>
        internal static IReadOnlyList<AppRelease> ReadNewReleases(JsonElement list, SemanticVersion current, AppRelease latest)
        {
            var releases = new List<AppRelease>();
            if (list.ValueKind == JsonValueKind.Array)
            {
                foreach (var element in list.EnumerateArray())
                {
                    if (Flag(element, "draft") || Flag(element, "prerelease") ||
                        Text(element, "tag_name") is not { Length: > 0 } tag || !SemanticVersion.TryParse(tag, out var version) ||
                        version <= current || version > latest.Version)
                    {
                        continue;
                    }

                    releases.Add(version == latest.Version ? latest : ReadRelease(element, tag, version));
                }
            }

            if (!releases.Any(release => release.Version == latest.Version))
            {
                releases.Add(latest);
            }

            return releases.OrderByDescending(release => release.Version).ToList();
        }

        private static string? Text(JsonElement element, string name) =>
            element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

        private static bool Flag(JsonElement element, string name) =>
            element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

        private static UpdateCheckResult Failed(string currentVersion, string error) => new()
        {
            Status = UpdateCheckStatus.Failed,
            CurrentVersion = currentVersion,
            Error = error,
            ReleaseUrl = ReleasesPage
        };
    }
}
