using System.Text.Json;
using StarryUnrealManager.Helpers;

namespace StarryUnrealManager.Services;

// The last complete library of the last signed-in account. Only display metadata is stored, never tokens,
// so the page can show the library at once and refresh it in the background.
internal sealed record FabLibraryCache(int Version, string AccountId, string DisplayName, DateTimeOffset CachedAt, FabLibraryAsset[] Items)
{
    private const int CurrentVersion = 1;
    // Same lifetime as the extension's library cache.
    internal static readonly TimeSpan MaxAge = TimeSpan.FromHours(24);
    private static string FilePath => Path.Combine(ConfigBackupService.ConfigDirectory, "FabLibraryCache.json");

    internal static FabLibraryCache Create(string accountId, string displayName, FabLibraryAsset[] items) =>
        new(CurrentVersion, accountId, displayName, DateTimeOffset.UtcNow, items);

    internal bool IsFresh => DateTimeOffset.UtcNow - CachedAt is var age && age >= TimeSpan.Zero && age < MaxAge;

    internal static async Task<FabLibraryCache?> LoadAsync()
    {
        try
        {
            if (!File.Exists(FilePath))
                return null;
            await using var stream = File.OpenRead(FilePath);
            var cache = await JsonSerializer.DeserializeAsync<FabLibraryCache>(stream).ConfigureAwait(false);
            return cache is { Version: CurrentVersion, AccountId.Length: > 0, Items: not null } ? cache : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            return null;
        }
    }

    internal static async Task SaveAsync(FabLibraryCache cache)
    {
        try
        {
            await AtomicFile.WriteAllTextAsync(FilePath, JsonSerializer.Serialize(cache)).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLogService.Error("保存 Fab 资产库缓存失败", ex, "Fab");
        }
    }

    internal static void Delete()
    {
        try { File.Delete(FilePath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
