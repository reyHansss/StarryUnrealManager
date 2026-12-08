using System.Numerics;
using StarryUnrealManager.Helpers;
using StarryUnrealManager.Services;
using StarryUnrealManager.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Windows.Foundation;

namespace StarryUnrealManager.Views;

public sealed partial class ShellPage : Page
{
    // 窗口窄于这个宽度时侧栏自动收起，和 CC Switch 一样
    private const double AutoCollapseWidth = 960;
    // 窗口窄于这个宽度时顶栏只留标题
    private const double SubtitleMinWidth = 800;
    // 展开时收起按钮离侧栏右边缘的距离
    private const double ToggleRightGap = 8;
    // 顶栏跟着侧栏开合平移的时长，和侧栏推开正文的动画一样长
    private static readonly TimeSpan PaneMotion = TimeSpan.FromMilliseconds(200);
    private bool? _wasWide;
    private bool _userCollapsed;
    private bool _paneExpanded;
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
        FabNavIcon.Data = FabLogo.Geometry();

        ViewModel.NavigationService.Frame = NavigationFrame;
        ViewModel.NavigationViewService.Initialize(NavigationViewControl);
        // ShellViewModel 先订阅导航事件，这里读到的 Selected 已是新页面对应的侧栏项
        ViewModel.NavigationService.Navigated += OnNavigated;
        NavigationViewControl.DisplayModeChanged += (sender, _) => UpdatePaneLayout(sender.IsPaneOpen);
        NavigationViewControl.PaneOpening += (_, _) => UpdatePaneLayout(true);
        NavigationViewControl.PaneClosing += (_, _) => UpdatePaneLayout(false);
        PaneToggleChevrons.SizeChanged += (_, e) =>
            PaneToggleChevrons.CenterPoint = new Vector3((float)e.NewSize.Width / 2, (float)e.NewSize.Height / 2, 0);
        // 构建在后台跑的时候，侧栏的「构建」上挂一个圆点
        PluginsBuildPage.BuildRunningChanged += running => SetStatusDot(PluginsBuildNavItem, running);
        // Fab 下载或入库在后台跑的时候同样挂一个
        FabPage.ActivityChanged += running => SetStatusDot(FabNavItem, running);
        // 有新版本时侧栏的「设置」也挂一个，更新在「设置 → 关于」里
        App.GetService<AppUpdateService>().Changed += UpdateSettingsBadge;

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
        UpdateSettingsBadge();
        // 先摆好初始位置再加过渡，启动时不会滑一下
        PageHeading.TranslationTransition = new Vector3Transition { Duration = PaneMotion };
        PaneToggleButton.TranslationTransition = new Vector3Transition { Duration = PaneMotion };
        PaneToggleChevrons.RotationTransition = new ScalarTransition { Duration = PaneMotion };
        UpdateCaptionInset();
        XamlRoot.Changed += (_, _) => UpdateCaptionInset();
        // 启动时焦点会落到顶栏第一个按钮上并画出键盘焦点框，改成指针焦点就不画；按 Tab 时照常显示
        PaneToggleButton.Focus(FocusState.Pointer);
    }

    private void MainWindow_Activated(object sender, WindowActivatedEventArgs args)
    {
        App.AppTitlebar = AppTitleBar;
    }

    // 设置项由 NavigationView 自己生成，加载后才拿得到
    private void UpdateSettingsBadge()
    {
        if (NavigationViewControl.SettingsItem is NavigationViewItem settings)
            SetStatusDot(settings, App.GetService<AppUpdateService>().HasUpdate);
    }

    // 所有页签的状态圆点同一个样式、同一个位置：展开时 InfoBadge 本来就在行右侧垂直居中、右边距一样，只再往右挪一点；
    // 收起时 InfoBadge 会贴到整行的右上角，离图标很远，这里挪到图标右上角
    private void SetStatusDot(NavigationViewItem item, bool visible)
    {
        if (!visible)
        {
            item.InfoBadge = null;
            return;
        }
        item.InfoBadge ??= new InfoBadge { Style = (Style)Resources["SidebarStatusDotStyle"] };
        item.InfoBadge.Margin = StatusDotMargin();
    }

    private Thickness StatusDotMargin()
    {
        if (_paneExpanded)
            return new Thickness(0, 0, -2, 0);

        // 收起时 InfoBadge 的容器贴在行内容区右上角，外边距 0,2,2,0；行内容区比侧栏窄 8（左右各 4 的边距），
        // 图标在里面水平居中、在行高里垂直居中。圆点圆心落在图标右上角往右 3、往上 1 的位置，少压住一点图标的线条
        var dot = (double)Resources["SidebarDotSize"];
        var icon = (double)Resources["NavigationViewItemOnLeftIconBoxHeight"];
        var row = (double)Resources["NavigationViewItemOnLeftMinHeight"];
        var width = NavigationViewControl.CompactPaneLength - 8;
        var iconRight = (width + icon) / 2;
        var iconTop = (row - icon) / 2;
        return new Thickness(0, iconTop - 1 - dot / 2 - 2, width - 2 - (iconRight + 3 + dot / 2), 0);
    }

    private IEnumerable<NavigationViewItem> NavigationItems() => NavigationViewControl.MenuItems
        .Concat(NavigationViewControl.FooterMenuItems).Append(NavigationViewControl.SettingsItem)
        .OfType<NavigationViewItem>();

    // 顶栏显示当前页的图标、标题、副标题和操作，页面里不再放大标题
    private void OnNavigated(object sender, NavigationEventArgs e)
    {
        var item = ViewModel.Selected as NavigationViewItem;
        PageTitle.Text = item?.Content as string ?? string.Empty;
        PageIcon.Content = item?.Icon switch
        {
            FontIcon icon => new FontIcon { Glyph = icon.Glyph, FontFamily = icon.FontFamily, FontSize = 24 },
            // Fab's is the only path icon in the pane.
            PathIcon => new Viewbox { Width = 24, Height = 24, Child = new PathIcon { Data = FabLogo.Geometry() } },
            _ when ReferenceEquals(item, NavigationViewControl.SettingsItem) => new FontIcon { Glyph = "\uE713", FontSize = 24 },
            _ => null
        };
        var page = e.Content as DependencyObject;
        _pageSubtitle = page is null ? string.Empty : PageHeader.GetSubtitle(page) ?? string.Empty;
        UpdateSubtitle();
        PageActions.Content = page is null ? null : PageHeader.GetActions(page);
    }

    // 侧栏展开时把顶栏标题和收起按钮平移过去，和侧栏动画一起走；双箭头转半圈换方向
    private void UpdatePaneLayout(bool isPaneOpen)
    {
        var expanded = isPaneOpen && NavigationViewControl.DisplayMode == NavigationViewDisplayMode.Expanded;
        var shift = expanded ? NavigationViewControl.OpenPaneLength - NavigationViewControl.CompactPaneLength : 0;
        PageHeading.Translation = new Vector3((float)shift, 0, 0);
        PageHeading.Margin = new Thickness(24, 0, shift, 0);
        // 拖动区域让开展开后的收起按钮，不然按钮点不到
        AppTitleBar.Margin = new Thickness(shift, 0, 0, 0);
        var toggleShift = expanded
            ? NavigationViewControl.OpenPaneLength - ToggleRightGap - PaneToggleButton.Width - PaneToggleButton.Margin.Left
            : 0;
        PaneToggleButton.Translation = new Vector3((float)toggleShift, 0, 0);
        PaneToggleChevrons.Rotation = expanded ? 0 : 180;
        BrandName.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        _paneExpanded = expanded;
        foreach (var item in NavigationItems())
        {
            if (item.InfoBadge is { } dot)
                dot.Margin = StatusDotMargin();
        }
        var toggleLabel = expanded ? "收起侧栏" : "展开侧栏";
        ToolTipService.SetToolTip(PaneToggleButton, toggleLabel);
        AutomationProperties.SetName(PaneToggleButton, toggleLabel);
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
    }

    // 内容区按自身边界裁剪，切页和侧栏开合时的动画不会画到侧栏和顶栏上
    private void ContentHost_SizeChanged(object sender, SizeChangedEventArgs e) =>
        ContentHost.Clip = new RectangleGeometry { Rect = new Rect(0, 0, e.NewSize.Width, e.NewSize.Height) };

    // 副标题跟在标题后面，中间隔一个全角空格
    private void UpdateSubtitle() =>
        PageSubtitle.Text = _pageSubtitle.Length > 0 && ShellRoot.ActualWidth >= SubtitleMinWidth ? "\u3000" + _pageSubtitle : string.Empty;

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
