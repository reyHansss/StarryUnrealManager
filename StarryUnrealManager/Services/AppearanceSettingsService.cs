using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace StarryUnrealManager.Services;

public sealed class AppearanceSettingsService
{
    private const string PageOpacityKey = "App.Theme.PageOpacity";
    private const string CardOpacityKey = "App.Theme.CardOpacity";
    private const string ChromeOpacityKey = "App.Theme.ChromeOpacity";

    public static AppearanceSettingsService Instance { get; } = new();

    private readonly DispatcherTimer _saveTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private double _pageOpacity;
    private double _cardOpacity;
    private double _chromeOpacity;

    private AppearanceSettingsService()
    {
        _saveTimer.Tick += (_, _) => Save();
        _pageOpacity = Math.Clamp(SettingsService.Get(PageOpacityKey,
            SettingsService.Get("App.Theme.Acrylic.TintOpacity", 0.6)), 0, 1);
        _cardOpacity = Math.Clamp(SettingsService.Get(CardOpacityKey, 0.65), 0, 1);
        _chromeOpacity = Math.Clamp(SettingsService.Get(ChromeOpacityKey, 0.4), 0, 1);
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

    /// <summary>顶栏和侧栏的磨砂层，和卡片一样叠在页面底色上：0 只做模糊，1 为主题纯色。</summary>
    public double ChromeOpacity
    {
        get => _chromeOpacity;
        set => SetOpacity(ref _chromeOpacity, value);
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
            // 亚克力的明暗由 luminosity 层决定，tint 层只改色相和饱和度，两层一起调才像叠了一层这个不透明度的底色
            var chromeGlass = (AcrylicBrush)resources["ChromeGlassBrush"];
            chromeGlass.TintOpacity = _chromeOpacity;
            chromeGlass.TintLuminosityOpacity = _chromeOpacity;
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
            SettingsService.Set(ChromeOpacityKey, _chromeOpacity);
        }
        catch (Exception ex)
        {
            AppLogService.Error("保存外观不透明度设置失败", ex, "Settings");
        }
    }
}
