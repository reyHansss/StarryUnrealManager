using StarryUnrealManager.Contracts.Services;
using Microsoft.UI.Xaml;

namespace StarryUnrealManager.Services;

public class ThemeSelectorService : IThemeSelectorService
{
    private const string SettingsKey = "App.Theme";
    private const string LegacySettingsKey = "AppBackgroundRequestedTheme";

    public ElementTheme Theme { get; private set; }

    public Task InitializeAsync()
    {
        // ElementTheme preserves the existing numeric System / Light / Dark settings (0 / 1 / 2).
        var saved = SettingsService.Get<ElementTheme?>(SettingsKey);
        if (!saved.HasValue && Enum.TryParse<ElementTheme>(SettingsService.Get<string>(LegacySettingsKey), out var legacy))
        {
            saved = legacy;
        }
        Theme = saved switch
        {
            ElementTheme.Light => ElementTheme.Light,
            ElementTheme.Dark => ElementTheme.Dark,
            _ => ElementTheme.Default
        };
        return Task.CompletedTask;
    }

    public async Task SetThemeAsync(ElementTheme theme)
    {
        Theme = theme;
        await SetRequestedThemeAsync();
        SettingsService.Set(SettingsKey, Theme);
    }

    public Task SetRequestedThemeAsync()
    {
        if (App.MainWindow.Content is FrameworkElement rootElement)
        {
            rootElement.RequestedTheme = Theme;
        }

        return Task.CompletedTask;
    }
}
