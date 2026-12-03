using DreamUnrealManager.Helpers;
using DreamUnrealManager.Services;
using DreamUnrealManager.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Windows.Foundation;

namespace DreamUnrealManager.Views;

public sealed partial class ShellPage : Page
{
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
    }

    private void MainWindow_Activated(object sender, WindowActivatedEventArgs args)
    {
        App.AppTitlebar = AppTitleBar;
    }

    // 内容区的清晰壁纸只露在顶栏下方、侧栏右侧，外面一圈留给玻璃
    private void ShellRoot_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        var left = NavigationViewControl.CompactPaneLength;
        var top = TitleBarRow.ActualHeight;
        ContentWallpaper.Clip = new RectangleGeometry
        {
            Rect = new Rect(left, top, Math.Max(0, e.NewSize.Width - left), Math.Max(0, e.NewSize.Height - top))
        };
    }

    private void PaneToggle_Click(object sender, RoutedEventArgs e) =>
        NavigationViewControl.IsPaneOpen = !NavigationViewControl.IsPaneOpen;
}