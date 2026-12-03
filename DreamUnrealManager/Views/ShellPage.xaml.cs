using DreamUnrealManager.Helpers;
using DreamUnrealManager.Services;
using DreamUnrealManager.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Windows.Foundation;

namespace DreamUnrealManager.Views;

public sealed partial class ShellPage : Page
{
    // 顶栏左侧至少放得下 logo 和展开按钮
    private const double MinPaneHeaderWidth = 88;
    private double _paneWidth;

    public ShellViewModel ViewModel
    {
        get;
    }

    public ShellPage(ShellViewModel viewModel)
    {
        ViewModel = viewModel;
        AppearanceSettingsService.Instance.ApplyOpacity();
        InitializeComponent();

        ViewModel.NavigationService.Frame = NavigationFrame;
        ViewModel.NavigationViewService.Initialize(NavigationViewControl);
        // ShellViewModel 先订阅导航事件，这里读到的 Selected 已是新页面对应的侧栏项
        ViewModel.NavigationService.Navigated += OnNavigated;
        NavigationViewControl.DisplayModeChanged += (sender, _) => UpdatePaneLayout(sender.IsPaneOpen);
        NavigationViewControl.PaneOpening += (_, _) => UpdatePaneLayout(true);
        NavigationViewControl.PaneClosing += (_, _) => UpdatePaneLayout(false);
        _paneWidth = NavigationViewControl.CompactPaneLength;

        // TODO: Set the title bar icon by updating /Assets/WindowIcon.ico.
        // A custom title bar is required for full window theme and Mica support.
        // https://docs.microsoft.com/windows/apps/develop/title-bar?tabs=winui3#full-customization
        App.MainWindow.ExtendsContentIntoTitleBar = true;
        // 系统按钮和 48 高的顶栏一样高
        App.MainWindow.AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
        App.MainWindow.SetTitleBar(AppTitleBar);
        ActualThemeChanged += (_, _) => TitleBarHelper.UpdateTitleBar(ActualTheme);
        App.MainWindow.Activated += MainWindow_Activated;
    }

    private void OnLoaded(object sender, Microsoft.UI.Xaml.RoutedEventArgs e)
    {
        TitleBarHelper.UpdateTitleBar(ActualTheme);
        UpdatePaneLayout(NavigationViewControl.IsPaneOpen);
        UpdateCaptionInset();
        XamlRoot.Changed += (_, _) => UpdateCaptionInset();
    }

    private void MainWindow_Activated(object sender, WindowActivatedEventArgs args)
    {
        App.AppTitlebar = AppTitleBar;
    }

    // 顶栏显示当前页的图标、标题、副标题和操作，页面里不再放大标题
    private void OnNavigated(object sender, NavigationEventArgs e)
    {
        var item = ViewModel.Selected as NavigationViewItem;
        PageTitle.Text = item?.Content as string ?? string.Empty;
        PageIcon.Content = item?.Icon switch
        {
            FontIcon icon => new FontIcon { Glyph = icon.Glyph, FontFamily = icon.FontFamily, FontSize = 16 },
            BitmapIcon icon => new BitmapIcon { UriSource = icon.UriSource, Width = 16, Height = 16 },
            _ when ReferenceEquals(item, NavigationViewControl.SettingsItem) => new FontIcon { Glyph = "", FontSize = 16 },
            _ => null
        };
        var page = e.Content as DependencyObject;
        PageSubtitle.Text = page is null ? string.Empty : PageHeader.GetSubtitle(page) ?? string.Empty;
        PageActions.Content = page is null ? null : PageHeader.GetActions(page);
    }

    // 顶栏左侧和内容区的清晰壁纸都跟着侧栏宽度走：展开时是 OpenPaneLength，收起时只剩图标列
    private void UpdatePaneLayout(bool isPaneOpen)
    {
        var expanded = isPaneOpen && NavigationViewControl.DisplayMode == NavigationViewDisplayMode.Expanded;
        _paneWidth = expanded ? NavigationViewControl.OpenPaneLength : NavigationViewControl.CompactPaneLength;
        PaneHeaderColumn.Width = new GridLength(Math.Max(_paneWidth, MinPaneHeaderWidth));
        UpdateContentWallpaperClip();
    }

    private void ShellRoot_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateContentWallpaperClip();

    // 内容区的清晰壁纸只露在顶栏下方、侧栏右侧，外面一圈留给玻璃
    private void UpdateContentWallpaperClip()
    {
        var top = TitleBarRow.ActualHeight;
        ContentWallpaper.Clip = new RectangleGeometry
        {
            Rect = new Rect(_paneWidth, top, Math.Max(0, ShellRoot.ActualWidth - _paneWidth), Math.Max(0, ShellRoot.ActualHeight - top))
        };
    }

    // 页面操作避开右上角的系统按钮
    private void UpdateCaptionInset()
    {
        var scale = XamlRoot?.RasterizationScale ?? 1;
        PageActions.Margin = new Thickness(0, 0, App.MainWindow.AppWindow.TitleBar.RightInset / scale + 8, 0);
    }

    private void PaneToggle_Click(object sender, RoutedEventArgs e) =>
        NavigationViewControl.IsPaneOpen = !NavigationViewControl.IsPaneOpen;
}