using DreamUnrealManager.Helpers;
using DreamUnrealManager.Services;
using DreamUnrealManager.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI;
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
        var inset = NavigationViewControl.CompactPaneLength;
        ContentWallpaper.Clip = new RectangleGeometry
        {
            Rect = new Rect(inset, inset, Math.Max(0, e.NewSize.Width - inset), Math.Max(0, e.NewSize.Height - inset))
        };
    }
}