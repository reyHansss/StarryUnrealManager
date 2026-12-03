using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace DreamUnrealManager.Services;

public sealed class AppearanceSettingsService
{
    private const string PageOpacityKey = "App.Theme.PageOpacity";
    private const string CardOpacityKey = "App.Theme.CardOpacity";

    public static AppearanceSettingsService Instance { get; } = new();

    private readonly DispatcherTimer _saveTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private double _pageOpacity;
    private double _cardOpacity;

    private AppearanceSettingsService()
    {
        _saveTimer.Tick += (_, _) => Save();
        _pageOpacity = Math.Clamp(SettingsService.Get(PageOpacityKey,
            SettingsService.Get("App.Theme.Acrylic.TintOpacity", 0.6)), 0, 1);
        _cardOpacity = Math.Clamp(SettingsService.Get(CardOpacityKey, 0.65), 0, 1);
    }

    public double PageOpacity
    {
        get => _pageOpacity;
        set => SetOpacity(ref _pageOpacity, value);
    }

    public double CardOpacity
    {
        get => _cardOpacity;
        set => SetOpacity(ref _cardOpacity, value);
    }

    private void SetOpacity(ref double current, double value)
    {
        value = Math.Clamp(value, 0, 1);
        if (current == value)
            return;

        current = value;
        ApplyOpacity();
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    internal void ApplyOpacity()
    {
        var themes = Application.Current.Resources.MergedDictionaries
            .Single(dictionary => dictionary.Source?.AbsolutePath == "/Styles/Cards.xaml").ThemeDictionaries;
        foreach (var theme in new[] { "Dark", "Light" })
        {
            var resources = (ResourceDictionary)themes[theme];
            SetBrushAlpha((SolidColorBrush)resources["NavigationViewContentBackground"], _pageOpacity);
            // 顶栏和侧栏的磨砂玻璃和页面底色用同一个不透明度，整个窗口透出多少壁纸由一个值决定
            ((AcrylicBrush)resources["ChromeGlassBrush"]).TintOpacity = _pageOpacity;
            SetBrushAlpha((SolidColorBrush)resources["CardBackgroundFillColorDefaultBrush"], _cardOpacity);
            SetBrushAlpha((SolidColorBrush)resources["CardBackgroundFillColorSecondaryBrush"], _cardOpacity);
            SetBrushAlpha((SolidColorBrush)resources["SettingsCardBackground"], _cardOpacity);
            SetBrushAlpha((SolidColorBrush)resources["SettingsCardBackgroundPointerOver"], _cardOpacity);
            SetBrushAlpha((SolidColorBrush)resources["SettingsCardBackgroundPressed"], _cardOpacity);
            SetBrushAlpha((SolidColorBrush)resources["SettingsCardBackgroundDisabled"], _cardOpacity);
            SetBrushAlpha((SolidColorBrush)resources["ExpanderContentBackground"], _cardOpacity);
        }
    }

    private static void SetBrushAlpha(SolidColorBrush brush, double opacity)
    {
        var color = brush.Color;
        color.A = (byte)Math.Round(opacity * byte.MaxValue);
        brush.Color = color;
    }

    internal void Save()
    {
        if (!_saveTimer.IsEnabled)
            return;

        _saveTimer.Stop();
        try
        {
            SettingsService.Set(PageOpacityKey, _pageOpacity);
            SettingsService.Set(CardOpacityKey, _cardOpacity);
        }
        catch (Exception ex)
        {
            AppLogService.Error("保存外观不透明度设置失败", ex, "Settings");
        }
    }
}
