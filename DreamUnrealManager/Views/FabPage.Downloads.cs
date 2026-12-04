using System.Diagnostics;
using DreamUnrealManager.Services;
using DreamUnrealManager.ViewModels;
using Microsoft.UI.Dispatching;

namespace DreamUnrealManager.Views;

public sealed partial class FabPage
{
    private readonly List<DownloadJob> _jobs = [];
    // Versions picked before the account or the download folder was ready; they start as soon as it is.
    private readonly List<(FabAssetCard Card, FabProjectVersion Version)> _pending = [];
    private DispatcherQueueTimer? _progressTimer;

    void IFabCardHost.Download(FabAssetCard card, FabProjectVersion version)
    {
        if (card.State is FabCardState.Preparing or FabCardState.Downloading or FabCardState.Cancelling)
            return;
        _pending.RemoveAll(item => item.Card == card);
        if (!_session.IsSignedIn)
        {
            Defer(card, version, _connecting ? "正在连接 Epic 账号，连接后开始下载。" : "登录后开始下载。");
            if (!_connecting)
                BeginLogin();
            return;
        }
        if (DownloadFolder() is not { } folder)
        {
            Defer(card, version, "在上方选择下载目录后开始下载。");
            UpdateFolderNotice();
            return;
        }
        _ = DownloadAsync(card, version, folder);
    }

    private void Defer(FabAssetCard card, FabProjectVersion version, string reason)
    {
        _pending.Add((card, version));
        card.Wait(version, reason);
    }

    private void ResumePendingDownloads()
    {
        var pending = _pending.ToList();
        _pending.Clear();
        foreach (var (card, version) in pending.Where(item => item.Card.State == FabCardState.Waiting))
            ((IFabCardHost)this).Download(card, version);
    }

    private void CancelPendingDownloads()
    {
        foreach (var (card, _) in _pending.Where(item => item.Card.State == FabCardState.Waiting))
            card.Finish(FabCardState.Cancelled, "已取消。");
        _pending.Clear();
        UpdateFolderNotice();
    }

    void IFabCardHost.Cancel(FabAssetCard card)
    {
        if (card.State == FabCardState.Waiting)
        {
            _pending.RemoveAll(item => item.Card == card);
            card.Finish(FabCardState.Cancelled, "已取消。");
            UpdateFolderNotice();
        }
        else if (_jobs.FirstOrDefault(job => job.Card == card) is { } job && !job.Cancellation.IsCancellationRequested)
        {
            job.Cancellation.Cancel();
            card.BeginCancel();
        }
    }

    async void IFabCardHost.OpenResult(FabAssetCard card)
    {
        if (card.Result is { } path)
            await OpenFolderAsync(path);
    }

    // No confirmation and no folder dialog: the asset goes to its own folder under the download folder at once.
    private async Task DownloadAsync(FabAssetCard card, FabProjectVersion version, string folder)
    {
        var job = new DownloadJob(card);
        _jobs.Add(job);
        card.Prepare(version);
        UpdateActivity();
        UpdateAccount();
        if (_progressTimer is null)
        {
            _progressTimer = DispatcherQueue.CreateTimer();
            _progressTimer.Interval = TimeSpan.FromMilliseconds(250);
            _progressTimer.Tick += (_, _) => ReportProgress();
        }
        _progressTimer.Start();
        try
        {
            var descriptor = await Service.GetManifestDescriptorAsync(card.Asset, version, job.Cancellation.Token);
            var result = await new FabAssetDownloader().DownloadAsync(descriptor, folder, card.Asset.Title, version.ArtifactId,
                job.Monitor, job.Cancellation.Token);
            card.Finish(FabCardState.Done, $"已下载 {version.ArtifactId} · {FabSize.Format(job.Monitor.TotalBytes)}", result);
        }
        catch (OperationCanceledException) when (job.Cancellation.IsCancellationRequested)
        {
            card.Finish(FabCardState.Cancelled, "已取消，临时文件已清理。");
        }
        catch (FabFailure ex) when (ex.Expired)
        {
            _session.SignOut();
            card.Finish(FabCardState.Failed, "Epic 登录已过期，请重新登录后再下载。");
        }
        catch (Exception ex)
        {
            AppLogService.Error($"下载 Fab 资产失败：{card.Asset.Title}", ex, "Fab");
            card.Finish(FabCardState.Failed, Describe(ex));
        }
        finally
        {
            _jobs.Remove(job);
            job.Cancellation.Dispose();
            if (_jobs.Count == 0)
                _progressTimer.Stop();
            UpdateActivity();
            UpdateAccount();
        }
    }

    // "文件 138/433 · 4.1 MB/s · 133.4 MB": speed over the last few seconds, size as verified bytes on disk.
    private void ReportProgress()
    {
        var now = Stopwatch.GetTimestamp();
        foreach (var job in _jobs)
        {
            var monitor = job.Monitor;
            if (monitor.TotalBytes == 0 || job.Card.State is not (FabCardState.Preparing or FabCardState.Downloading))
                continue;
            var received = monitor.ReceivedBytes;
            job.Samples.Enqueue((now, received));
            while (job.Samples.Count > 1 && Stopwatch.GetElapsedTime(job.Samples.Peek().Time, now) > TimeSpan.FromSeconds(3))
                job.Samples.Dequeue();
            var (since, bytes) = job.Samples.Peek();
            var seconds = Stopwatch.GetElapsedTime(since, now).TotalSeconds;
            var speed = seconds > 0.2 ? (received - bytes) / seconds : 0;
            job.Card.Report(100.0 * monitor.WrittenBytes / monitor.TotalBytes,
                $"文件 {monitor.FilesDone}/{monitor.FileCount} · {FabSize.Format(speed)}/s · {FabSize.Format(monitor.WrittenBytes)}");
        }
    }

    private sealed class DownloadJob(FabAssetCard card)
    {
        internal FabAssetCard Card { get; } = card;
        internal CancellationTokenSource Cancellation { get; } = new();
        internal FabDownloadMonitor Monitor { get; } = new();
        internal Queue<(long Time, long Bytes)> Samples { get; } = new();
    }
}
