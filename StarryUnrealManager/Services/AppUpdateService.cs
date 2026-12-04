using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using StarryUnrealManager.Contracts.Services;
using StarryUnrealManager.Helpers;
using StarryUnrealManager.Models;
using StarryUnrealManager.Views;

namespace StarryUnrealManager.Services;

public enum AppUpdateStage
{
    /// <summary>没有下载中或下载好的更新包。</summary>
    None,
    Downloading,
    /// <summary>zip 版下完后解压。</summary>
    Unpacking,
    /// <summary>已下载并校验，等用户点「重启并更新」。</summary>
    Ready,
    /// <summary>安装包或更新脚本已经启动，应用正在退出。</summary>
    Restarting
}

/// <summary>一次更新：从哪个版本更新到哪个版本，以及这次装上的各版本（从新到旧）。</summary>
public sealed record AppUpdateRecord(string From, string To, IReadOnlyList<AppRelease> Releases);

/// <summary>
/// 应用内更新。启动后在后台静默检查一次 GitHub 上的最新发布；用户点「更新」后按安装方式下载安装包或 zip，
/// 边下边算 SHA-256，和发布里的 digest（没有时读同名的 .sha256）比对，不符就删掉。
/// 「重启并更新」时安装版交给安装包静默安装，zip 版交给 AppUpdateZip.ps1 等本进程退出后替换文件，两种都会重新打开应用，
/// 重新打开后「关于」显示已更新到哪个版本。构建、Fab 下载或一键入库进行中时先等它们结束。
/// 状态都放在这里，离开设置页下载照常进行。
/// </summary>
public sealed class AppUpdateService
{
    // 下载中这么久没收到数据就当网络断了
    private static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ProgressInterval = TimeSpan.FromMilliseconds(250);
    private static readonly HttpClient Http = CreateClient();

    private readonly IVersionCheckService _versionCheck;
    private readonly Queue<(long Time, long Bytes)> _samples = new();
    private Task _cleanup = Task.CompletedTask;
    private CancellationTokenSource? _download;
    // 本次更新的工作目录 Updates\<tag>，以及下载好的安装包或 zip 解压出的新版本目录
    private string? _folder;
    private string? _package;

    public AppUpdateService(IVersionCheckService versionCheck) => _versionCheck = versionCheck;

    /// <summary>状态有变化，总在界面线程触发。</summary>
    public event Action? Changed;

    public UpdateCheckResult? Check { get; private set; }

    public bool IsChecking { get; private set; }

    public bool HasUpdate => Check?.HasUpdate == true;

    public AppUpdateStage Stage { get; private set; }

    /// <summary>正在下载或已经下载好的版本。</summary>
    public AppRelease? Target { get; private set; }

    /// <summary>更新后第一次启动时，这次是从哪个版本更新过来的、装上了哪些版本；之后的启动没有。</summary>
    public AppUpdateRecord? JustUpdated { get; private set; }

    public long ReceivedBytes { get; private set; }

    public long TotalBytes { get; private set; }

    public double BytesPerSecond { get; private set; }

    /// <summary>上一次下载或启动更新失败的原因。</summary>
    public string? Problem { get; private set; }

    /// <summary>点了「重启并更新」，正在等构建和 Fab 任务结束。</summary>
    public bool RestartPending { get; private set; }

    /// <summary>Inno Setup 装的目录里有卸载程序 unins000.exe；没有就是解压即用的 zip 版。</summary>
    public bool IsInstalled { get; } = Directory.EnumerateFiles(AppContext.BaseDirectory, "unins*.exe").Any();

    private static string UpdatesDirectory => Path.Combine(ConfigBackupService.ConfigDirectory, "Updates");

    // 重启更新前写下这次从哪个版本到哪个版本和各版本的说明，更新后第一次启动读出来就删掉
    private static string RecordFile => Path.Combine(ConfigBackupService.ConfigDirectory, "LastUpdate.json");

    private static string AppDirectory => Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);

    private static HttpClient CreateClient()
    {
        // 默认处理器按系统代理设置联网；下载地址会跳转到 GitHub 的文件服务器，超时由 StallTimeout 管
        var client = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("StarryUnrealManager");
        return client;
    }

    /// <summary>应用启动后调用：读出上次更新的结果，稍后在后台静默检查一次，并清掉上次更新留下的文件。</summary>
    public void Start()
    {
        PluginsBuildPage.BuildRunningChanged += _ => UiDispatcherService.Enqueue(OnWorkChanged);
        FabPage.ActivityChanged += _ => UiDispatcherService.Enqueue(OnWorkChanged);
        ReadRecord();
        // 让开启动时的加载；刚更新完时安装包还要过一会儿才退出
        var delay = Task.Delay(TimeSpan.FromSeconds(3));
        _cleanup = delay.ContinueWith(_ => CleanUp(), TaskScheduler.Default);
        _ = CheckLaterAsync(delay);
    }

    private void ReadRecord()
    {
        try
        {
            if (!File.Exists(RecordFile))
                return;
            var record = JsonSerializer.Deserialize<UpdateRecord>(File.ReadAllText(RecordFile));
            File.Delete(RecordFile);
            if (record is null || !SemanticVersion.TryParse(record.To, out var to) || !SemanticVersion.TryParse(App.AppVersion, out var current))
                return;
            if (current == to)
            {
                JustUpdated = new AppUpdateRecord(record.From, record.To, record.Releases
                    .Select(release => SemanticVersion.TryParse(release.Tag, out var version)
                        ? new AppRelease(version, release.Tag, release.PublishedAt, release.Notes, release.PageUrl, [])
                        : null)
                    .OfType<AppRelease>()
                    .ToList());
                AppLogService.Info($"已从 v{record.From} 更新到 v{record.To}", "Update");
            }
            else if (current < to)
            {
                // 安装包或更新脚本没装成，重新打开的是原来的版本
                Problem = $"上次没能更新到 v{record.To}，可以重新更新。";
                AppLogService.Warn($"没能从 v{record.From} 更新到 v{record.To}", "Update");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            AppLogService.Warn($"读取上次的更新记录失败: {ex.Message}", "Update");
        }
    }

    private void WriteRecord()
    {
        try
        {
            var releases = Check?.NewReleases is { Count: > 0 } list ? list : [Target!];
            var record = new UpdateRecord(App.AppVersion, Target!.Version.ToString(),
                releases.Select(release => new UpdateRecordRelease(release.Tag, release.PublishedAt, release.Notes, release.PageUrl)).ToList());
            File.WriteAllText(RecordFile, JsonSerializer.Serialize(record));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 只影响更新后显示「已更新到」，不拦着更新
            AppLogService.Warn($"写更新记录失败: {ex.Message}", "Update");
        }
    }

    // 检查结果只体现在侧栏圆点和「关于」里，失败也不打断
    private async Task CheckLaterAsync(Task delay)
    {
        await delay;
        await CheckAsync();
    }

    public async Task CheckAsync()
    {
        if (IsChecking || Stage != AppUpdateStage.None)
            return;
        IsChecking = true;
        Raise();
        try
        {
            Check = await _versionCheck.CheckAsync();
        }
        catch (Exception ex)
        {
            AppLogService.Error("检查更新异常", ex, "Update");
            Check = new UpdateCheckResult { Status = UpdateCheckStatus.Failed, CurrentVersion = App.AppVersion, Error = ex.Message };
        }
        finally
        {
            IsChecking = false;
            // 上次下载失败的原因只在还能重新更新时留着
            if (!HasUpdate)
                Problem = null;
            Raise();
        }
    }

    /// <summary>「更新」：先重新取一次最新版本，再按安装方式下载安装包或 zip，zip 下完后解压。</summary>
    public async void Download()
    {
        if (!HasUpdate || IsChecking || Stage != AppUpdateStage.None)
            return;
        Problem = null;
        // 发布页可能在这之后又出了新版本
        await CheckAsync();
        if (!HasUpdate || Check?.Release is not { } release || Stage != AppUpdateStage.None)
            return;
        var package = AppUpdateFiles.FindPackage(release, IsInstalled, RuntimeInformation.ProcessArchitecture);
        if (package is null)
            Problem = $"v{release.Version} 的发布里没有{(IsInstalled ? "安装包" : " zip 包")}，可以到发布页手动下载。";
        else if (!IsInstalled && !CanWrite(AppDirectory))
            Problem = "程序目录没有写入权限，无法原地更新，可以到发布页下载后手动替换。";
        if (package is null || Problem is not null)
        {
            Raise();
            return;
        }

        var cancel = _download = new CancellationTokenSource();
        Stage = AppUpdateStage.Downloading;
        Target = release;
        ReceivedBytes = 0;
        TotalBytes = package.Size;
        BytesPerSecond = 0;
        _samples.Clear();
        Raise();
        try
        {
            await _cleanup;
            var folder = _folder = Path.Combine(UpdatesDirectory, string.Concat(release.Tag.Split(Path.GetInvalidFileNameChars())));
            DeleteTree(folder);
            Directory.CreateDirectory(folder);
            var expected = package.Sha256 ?? await ReadChecksumAsync(release, package, cancel.Token)
                ?? throw new AppUpdateFailure("发布里没有这个文件的 SHA-256，无法校验，已停止更新。");
            var path = Path.Combine(folder, package.Name);
            var actual = await DownloadAsync(package.Url, path, new Progress<long>(OnProgress), cancel.Token);
            if (actual != expected)
            {
                File.Delete(path);
                throw new AppUpdateFailure($"校验失败：文件的 SHA-256 是 {actual[..12]}…，发布的是 {expected[..12]}…，已删除下载的文件，请重试。");
            }

            if (!IsInstalled)
            {
                Stage = AppUpdateStage.Unpacking;
                Raise();
                path = await Task.Run(() => Unpack(path, folder));
            }

            _package = path;
            Stage = AppUpdateStage.Ready;
            AppLogService.Info($"更新包已下载并校验: {package.Name}", "Update");
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            Stage = AppUpdateStage.None;
            Target = null;
            DeleteTree(_folder);
        }
        catch (Exception ex)
        {
            AppLogService.Error($"下载更新失败: {package.Name}", ex, "Update");
            Stage = AppUpdateStage.None;
            Target = null;
            Problem = Describe(ex);
            DeleteTree(_folder);
        }
        finally
        {
            _download = null;
            cancel.Dispose();
            Raise();
        }
    }

    public void CancelDownload() => _download?.Cancel();

    /// <summary>「重启并更新」：没有会被打断的任务就马上开始，否则等它们结束。</summary>
    public void Restart()
    {
        if (Stage != AppUpdateStage.Ready)
            return;
        if (RunningWork().Count > 0)
        {
            RestartPending = true;
            Raise();
            return;
        }
        RestartNow();
    }

    public void CancelRestart()
    {
        RestartPending = false;
        Raise();
    }

    /// <summary>重启会打断的任务，在按钮旁说明。</summary>
    public IReadOnlyList<string> RunningWork()
    {
        var work = new List<string>();
        if (PluginsBuildPage.IsBuildRunning)
            work.Add("构建");
        if (FabPage.DownloadCount > 0)
            work.Add($"{FabPage.DownloadCount} 个 Fab 下载");
        if (FabPage.IsClaiming)
            work.Add("一键入库");
        return work;
    }

    // 构建、Fab 下载或一键入库开始或结束：在等的话，全部结束后稍等收尾再重启
    private async void OnWorkChanged()
    {
        Raise();
        if (!RestartPending || RunningWork().Count > 0)
            return;
        await Task.Delay(TimeSpan.FromSeconds(2));
        if (RestartPending && Stage == AppUpdateStage.Ready && RunningWork().Count == 0)
            RestartNow();
    }

    private void RestartNow()
    {
        RestartPending = false;
        WriteRecord();
        try
        {
            if (IsInstalled)
                StartSetup(_package!);
            else
                StartZipUpdate(_package!);
        }
        catch (Exception ex)
        {
            AppLogService.Error("启动更新失败", ex, "Update");
            File.Delete(RecordFile);
            Problem = $"无法启动更新：{ex.Message}";
            Raise();
            return;
        }

        Stage = AppUpdateStage.Restarting;
        Raise();
        AppLogService.Info($"退出并更新到 v{Target?.Version}（{(IsInstalled ? "安装版" : "免安装版")}）", "Update");
        (App.MainWindow as MainWindow)?.ExitApplication();
    }

    // 安装包的 /WAITPID 和 /RELAUNCH 在 installer\StarryUnrealManager.iss 里：等本进程退出再安装，装完重新打开应用。
    // 按原来的安装方式（当前用户或所有用户）装回原来的目录，所有用户安装时会弹系统的管理员授权
    private static void StartSetup(string setup)
    {
        Directory.CreateDirectory(AppLogService.Directory);
        var log = Path.Combine(AppLogService.Directory, "update-setup.log");
        Process.Start(new ProcessStartInfo(setup)
        {
            UseShellExecute = true,
            WorkingDirectory = Path.GetTempPath(),
            Arguments = $"/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /NOCANCEL /SP- /WAITPID={Environment.ProcessId} /RELAUNCH /LOG=\"{log}\""
        });
    }

    // 免安装版：AppUpdateZip.ps1 等本进程退出后把新版本的文件复制进程序目录，再重新打开应用
    private void StartZipUpdate(string source)
    {
        var script = Path.Combine(_folder!, "update.ps1");
        using (var resource = typeof(AppUpdateService).Assembly.GetManifestResourceStream("AppUpdateZip.ps1")!)
        using (var reader = new StreamReader(resource))
        {
            // Windows PowerShell 5.1 只在有 BOM 时按 UTF-8 读脚本
            File.WriteAllText(script, reader.ReadToEnd(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        }

        Directory.CreateDirectory(AppLogService.Directory);
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            // 不占着更新目录，下次启动才删得掉
            WorkingDirectory = Path.GetTempPath()
        };
        foreach (var argument in new[]
                 {
                     "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script,
                     "-ProcessId", Environment.ProcessId.ToString(CultureInfo.InvariantCulture),
                     "-Source", source,
                     "-Target", AppDirectory,
                     "-Log", Path.Combine(AppLogService.Directory, "update-zip.log")
                 })
        {
            start.ArgumentList.Add(argument);
        }
        Process.Start(start);
    }

    // 速度取最近 3 秒的平均，和 Fab 下载一样
    private void OnProgress(long received)
    {
        if (Stage != AppUpdateStage.Downloading)
            return;
        var now = Stopwatch.GetTimestamp();
        _samples.Enqueue((now, received));
        while (_samples.Count > 1 && Stopwatch.GetElapsedTime(_samples.Peek().Time, now) > TimeSpan.FromSeconds(3))
            _samples.Dequeue();
        var (since, bytes) = _samples.Peek();
        var seconds = Stopwatch.GetElapsedTime(since, now).TotalSeconds;
        if (seconds > 0.2)
            BytesPerSecond = (received - bytes) / seconds;
        ReceivedBytes = received;
        Raise();
    }

    // 边下边算 SHA-256；先写到 .partial，下完再改名
    private static async Task<string> DownloadAsync(Uri url, string path, IProgress<long> progress, CancellationToken token)
    {
        var partial = path + ".partial";
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(token);
        try
        {
            stall.CancelAfter(StallTimeout);
            using var response = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, stall.Token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            await using var source = await response.Content.ReadAsStreamAsync(stall.Token).ConfigureAwait(false);
            await using var target = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, FileOptions.Asynchronous);
            var buffer = new byte[1 << 16];
            long received = 0;
            var reported = Stopwatch.GetTimestamp();
            while (true)
            {
                stall.CancelAfter(StallTimeout);
                var read = await source.ReadAsync(buffer, stall.Token).ConfigureAwait(false);
                if (read == 0)
                    break;
                hash.AppendData(buffer, 0, read);
                await target.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
                received += read;
                if (Stopwatch.GetElapsedTime(reported) >= ProgressInterval)
                {
                    progress.Report(received);
                    reported = Stopwatch.GetTimestamp();
                }
            }
            progress.Report(received);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new AppUpdateFailure($"下载中断：{StallTimeout.TotalSeconds:0} 秒没有收到数据，请检查网络后重试。");
        }

        File.Move(partial, path, overwrite: true);
        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }

    // 旧发布的文件没有 digest 时，读同名的 .sha256（"哈希  文件名"）
    private static async Task<string?> ReadChecksumAsync(AppRelease release, AppReleaseAsset package, CancellationToken token)
    {
        if (AppUpdateFiles.FindChecksum(release, package) is not { } checksum)
            return null;
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(token);
        stall.CancelAfter(StallTimeout);
        return AppUpdateFiles.ParseSha256(await Http.GetStringAsync(checksum.Url, stall.Token).ConfigureAwait(false));
    }

    // zip 解压到更新目录下的 app，解压完删掉 zip；返回含 StarryUnrealManager.exe 的那一层
    private static string Unpack(string zip, string folder)
    {
        var target = Path.Combine(folder, "app");
        ZipFile.ExtractToDirectory(zip, target);
        File.Delete(zip);
        return AppUpdateFiles.FindAppRoot(target) ?? throw new AppUpdateFailure("zip 包里没有 StarryUnrealManager.exe，无法更新。");
    }

    // zip 版要在原地替换文件，先确认程序目录能写
    private static bool CanWrite(string folder)
    {
        try
        {
            var probe = Path.Combine(folder, $".update-check-{Guid.NewGuid():N}");
            File.WriteAllBytes(probe, []);
            File.Delete(probe);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    // 上次更新留下的安装包、解压的新版本和脚本，以及 zip 更新时的备份：应用已经重新打开，都用不上了
    private static void CleanUp()
    {
        DeleteTree(UpdatesDirectory);
        DeleteTree(Path.Combine(AppDirectory, ".update-backup"));
    }

    // 删不掉的（比如还没退出的安装包）留到下次启动
    private static void DeleteTree(string? path)
    {
        if (path is null || !Directory.Exists(path))
            return;
        try
        {
            Directory.Delete(path, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLogService.Warn($"没能清理 {path}: {ex.Message}", "Update");
        }
    }

    private static string Describe(Exception ex) => ex switch
    {
        AppUpdateFailure => ex.Message,
        HttpRequestException { StatusCode: { } status } => $"下载失败：GitHub 返回 {(int)status}，请稍后重试。",
        HttpRequestException => "下载失败：连不上 GitHub，请检查网络和代理。",
        // 用户取消在前面单独处理了，走到这里的是超时
        OperationCanceledException => "下载失败：连接 GitHub 超时，请检查网络后重试。",
        InvalidDataException => "zip 包已损坏，无法解压，请重试。",
        IOException or UnauthorizedAccessException => "无法保存更新文件，请检查磁盘空间和权限。",
        _ => $"更新没有完成：{ex.Message}"
    };

    private void Raise() => Changed?.Invoke();

    private sealed record UpdateRecord(string From, string To, List<UpdateRecordRelease> Releases);

    private sealed record UpdateRecordRelease(string Tag, DateTimeOffset? PublishedAt, string Notes, string PageUrl);
}

internal sealed class AppUpdateFailure(string message) : Exception(message);
