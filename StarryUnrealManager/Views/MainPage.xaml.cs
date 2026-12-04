using System.Collections.ObjectModel;
using System.Diagnostics;
using Windows.ApplicationModel;
using Windows.ApplicationModel.DataTransfer;
using CommunityToolkit.WinUI.Controls;
using StarryUnrealManager.Contracts.Services;
using StarryUnrealManager.Helpers;
using StarryUnrealManager.Models;
using StarryUnrealManager.Services;
using StarryUnrealManager.ViewModels;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace StarryUnrealManager.Views;

public sealed partial class MainPage : Page
{
    private readonly IProjectRepositoryService _repo;
    private readonly IProjectFilterService _projectFilterService;
    private readonly IIdeLauncherService _ide;
    private readonly IUnrealProjectService _uproj;

    public ObservableCollection<ProjectInfo> FavoritesProjects
    {
        get;
        set;
    } = new ObservableCollection<ProjectInfo>();


    public MainViewModel ViewModel
    {
        get;
    }


    public MainPage()
    {
        ViewModel = App.GetService<MainViewModel>();

        _repo = App.GetService<IProjectRepositoryService>();
        _projectFilterService = App.GetService<IProjectFilterService>();
        _ide = App.GetService<IIdeLauncherService>();
        _uproj = App.GetService<IUnrealProjectService>();


        InitializeComponent();
        FabTileIcon.Data = FabLogo.Geometry();

        // 加载收藏项目
        LoadFavoriteProjects();

    }

    // 抬头卡太窄时去掉大图标，标题用整张卡的宽度按词换行
    private void HeroCard_SizeChanged(object sender, SizeChangedEventArgs e) =>
        HeroIcon.Visibility = e.NewSize.Width < 300 ? Visibility.Collapsed : Visibility.Visible;

    // 常用功能磁贴和「全部项目」的 Tag 是目标页面的 ViewModel 全名
    private void HomeTile_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string page })
            App.GetService<INavigationService>().NavigateTo(page);
    }

    private async void LoadFavoriteProjects()
    {
        // 从仓库加载项目列表
        var allProjects = await _repo.LoadAsync();

        // 使用过滤器筛选收藏项目
        var filteredProjects = _projectFilterService.FilterAndSort(allProjects, new ProjectFilterOptions { OnlyFavorites = true });

        // 清空并加载筛选后的收藏项目
        FavoritesProjects.Clear();
        foreach (var project in filteredProjects)
        {
            FavoritesProjects.Add(project);
        }
        EmptyFavorites.Visibility = FavoritesProjects.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void QuickLaunchFavoriteProject_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button button && button.Tag is ProjectInfo selectedProject)
        {
            // 启动项目（根据需要调用启动方法）
            _uproj.LaunchProject(selectedProject);
        }
    }

    private void ProjectImage_ImageFailed(object sender, ExceptionRoutedEventArgs e)
    {
        try
        {
            if (sender is Image img)
            {
                // 必须用 BaseDirectory 而不是 GetCurrentDirectory()：工作目录不等于安装目录，
                // 文件选择器等操作都会改动它，占位图会在用户第一次选过文件之后失效。
                var path = Path.Combine(AppContext.BaseDirectory, "Assets", "UnrealIcon.png");
                img.Source = new BitmapImage(new Uri(path));
            }
        }
        catch (Exception ex)
        {
            AppLogService.Warn($"加载项目占位图失败: {ex.Message}", "Image");
        }
    }

    private async void OpenWithIDE_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button item && item.Tag is ProjectInfo p) await _ide.LaunchAsync(p);
    }

}
