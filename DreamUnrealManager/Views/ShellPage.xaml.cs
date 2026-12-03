using DreamUnrealManager.Helpers;
using DreamUnrealManager.Services;
using DreamUnrealManager.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Windows.Foundation;

namespace DreamUnrealManager.Views;

public sealed partial class ShellPage : Page
{
    // 窗口窄于这个宽度时侧栏自动收起，和 CC Switch 一样
    private const double AutoCollapseWidth = 960;
    // 窗口窄于这个宽度时顶栏只留标题
    private const double SubtitleMinWidth = 800;
    // 收起时 logo(23~45) 和按钮(53~85) 在 108 宽的图标栏里居中，和 XAML 里的位置一致
    private const double CollapsedToggleLeft = 53;
    private double _paneWidth;
    private bool? _wasWide;
    private bool _userCollapsed;
    private string _pageSubtitle = string.Empty;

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
        // 启动时焦点会落到顶栏第一个按钮上并画出键盘焦点框，改成指针焦点就不画；按 Tab 时照常显示
        PaneToggleButton.Focus(FocusState.Pointer);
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
            FontIcon icon => new FontIcon { Glyph = icon.Glyph, FontFamily = icon.FontFamily, FontSize = 24 },
            BitmapIcon icon => new BitmapIcon { UriSource = icon.UriSource, Width = 24, Height = 24 },
            _ when ReferenceEquals(item, NavigationViewControl.SettingsItem) => new FontIcon { Glyph = "\uE713", FontSize = 24 },
            _ => null
        };
        var page = e.Content as DependencyObject;
        _pageSubtitle = page is null ? string.Empty : PageHeader.GetSubtitle(page) ?? string.Empty;
        UpdateSubtitle();
        PageActions.Content = page is null ? null : PageHeader.GetActions(page);
    }

    // 顶栏左侧和内容区的清晰壁纸都跟着侧栏宽度走：展开时是 OpenPaneLength，收起时只剩图标列
    private void UpdatePaneLayout(bool isPaneOpen)
    {
        var expanded = isPaneOpen && NavigationViewControl.DisplayMode == NavigationViewDisplayMode.Expanded;
        _paneWidth = expanded ? NavigationViewControl.OpenPaneLength : NavigationViewControl.CompactPaneLength;
        PaneHeaderColumn.Width = new GridLength(_paneWidth);
        PaneToggleChevronLeft.Glyph = PaneToggleChevronRight.Glyph = expanded ? "\uE76B" : "\uE76C";
        // \u5C55\u5F00\u65F6\u6536\u8D77\u6309\u94AE\u9760\u4FA7\u680F\u53F3\u4FA7\uFF0C\u6536\u8D77\u540E\u56DE\u5230 logo \u65C1\u8FB9\uFF0C\u548C logo \u4E00\u8D77\u5728\u56FE\u6807\u680F\u91CC\u5C45\u4E2D
        PaneToggleButton.Margin = new Thickness(expanded ? _paneWidth - PaneToggleButton.Width - 8 : CollapsedToggleLeft, 0, 0, 0);
        var toggleLabel = expanded ? "收起侧栏" : "展开侧栏";
        ToolTipService.SetToolTip(PaneToggleButton, toggleLabel);
        AutomationProperties.SetName(PaneToggleButton, toggleLabel);
        UpdateContentWallpaperClip();
    }

    private void ShellRoot_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        // 跨过阈值时才自动开合，展开状态以用户最后一次手动选择为准
        var wide = e.NewSize.Width >= AutoCollapseWidth;
        if (wide != _wasWide)
        {
            _wasWide = wide;
            NavigationViewControl.IsPaneOpen = wide && !_userCollapsed;
        }
        UpdateSubtitle();
        UpdateContentWallpaperClip();
    }

    // 副标题跟在标题后面，中间隔一个全角空格
    private void UpdateSubtitle() =>
        PageSubtitle.Text = _pageSubtitle.Length > 0 && ShellRoot.ActualWidth >= SubtitleMinWidth ? "\u3000" + _pageSubtitle : string.Empty;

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

    private void PaneToggle_Click(object sender, RoutedEventArgs e)
    {
        NavigationViewControl.IsPaneOpen = !NavigationViewControl.IsPaneOpen;
        _userCollapsed = !NavigationViewControl.IsPaneOpen;
    }
}