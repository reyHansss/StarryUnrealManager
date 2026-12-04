using System.Text.Json;
using StarryUnrealManager.Helpers;

namespace StarryUnrealManager.Services;

// Where an unfinished full scan of "all free" stopped, next to the other Fab files. It holds feed cursors, page counts and
// times only, no account data; a finished scan removes it so the next full scan starts from the newest listings.
internal static class FabScanStore
{
    private static string FilePath => Path.Combine(ConfigBackupService.ConfigDirectory, "FabClaimScan.json");

    internal static FabScanMode Mode =>
        SettingsService.Get(SettingsService.FabAllFreeScanKey, nameof(FabScanMode.NewOnly)) == nameof(FabScanMode.Full)
            ? FabScanMode.Full : FabScanMode.NewOnly;

    internal static FabScanProgress? Load()
    {
        try
        {
            if (!File.Exists(FilePath))
                return null;
            var progress = JsonSerializer.Deserialize<FabScanProgress>(File.ReadAllText(FilePath));
            return progress is { Version: 1, Feeds: not null } ? progress : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            return null;
        }
    }

    internal static void Save(FabScanProgress progress)
    {
        try
        {
            AtomicFile.WriteAllText(FilePath, JsonSerializer.Serialize(progress));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLogService.Error("保存全部免费扫描进度失败", ex, "Fab");
        }
    }

    internal static void Delete()
    {
        try { File.Delete(FilePath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
