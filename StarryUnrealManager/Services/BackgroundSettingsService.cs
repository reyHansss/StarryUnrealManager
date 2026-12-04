using System.ComponentModel;
using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml.Media.Imaging;

namespace StarryUnrealManager.Services;

public sealed class BackgroundSettingsService : INotifyPropertyChanged
{
    private const string WallpaperKey = "App.Theme.Background.ImagePath";
    private const string OpacityKey = "App.Theme.Background.Opacity";
    private const double DefaultOpacity = 1;
    private static readonly Uri DefaultWallpaperUri = new("ms-appx:///Assets/DefaultWallpaper.png");

    public static BackgroundSettingsService Instance { get; } = new();

    private double _backgroundOpacity = Math.Clamp(SettingsService.Get(OpacityKey, DefaultOpacity), 0, 1);

    private BackgroundSettingsService()
    {
    }

    public BitmapImage Wallpaper { get; private set; } = new(DefaultWallpaperUri);
    public string? WallpaperPath { get; private set; }
    public string WallpaperFileName => WallpaperPath is null ? "孤独摇滚.png" : Path.GetFileName(WallpaperPath);

    public double BackgroundOpacity => ShowBackground ? 1 : 0;

    public bool ShowBackground
    {
        get => _backgroundOpacity > 0;
        set
        {
            if (ShowBackground == value)
                return;

            var opacity = value ? DefaultOpacity : 0;
            SettingsService.Set(OpacityKey, opacity);
            _backgroundOpacity = opacity;
            OnPropertyChanged();
            OnPropertyChanged(nameof(BackgroundOpacity));
        }
    }

    internal async Task LoadSavedWallpaperAsync()
    {
        var path = SettingsService.Get<string?>(WallpaperKey);
        if (string.IsNullOrWhiteSpace(path))
            return;

        try
        {
            ApplyWallpaper(path, await ReadWallpaperAsync(path));
        }
        catch (Exception ex)
        {
            AppLogService.Warn($"无法加载已保存的背景图片: {ex.Message}", "Wallpaper");
        }
    }

    internal async Task SetWallpaperAsync(string? path)
    {
        var bitmap = path is null ? new BitmapImage(DefaultWallpaperUri) : await ReadWallpaperAsync(path);
        SettingsService.Set(WallpaperKey, path);
        ApplyWallpaper(path, bitmap);
    }

    private static async Task<BitmapImage> ReadWallpaperAsync(string path)
    {
        if (!Path.IsPathFullyQualified(path))
            throw new ArgumentException("请选择本地图片文件。", nameof(path));

        using var file = File.OpenRead(path);
        using var stream = file.AsRandomAccessStream();
        var bitmap = new BitmapImage { DecodePixelWidth = 3840 };
        await bitmap.SetSourceAsync(stream);
        return bitmap;
    }

    private void ApplyWallpaper(string? path, BitmapImage bitmap)
    {
        WallpaperPath = path;
        Wallpaper = bitmap;
        OnPropertyChanged(nameof(WallpaperPath));
        OnPropertyChanged(nameof(WallpaperFileName));
        OnPropertyChanged(nameof(Wallpaper));
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
