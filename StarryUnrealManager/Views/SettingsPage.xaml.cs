using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using System;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Drawing.Text;
using System.Linq;
using StarryUnrealManager.Models;
using StarryUnrealManager.Services;
using Windows.UI;
using StarryUnrealManager.Contracts.Services;
using StarryUnrealManager.Helpers;
using StarryUnrealManager.ViewModels;
using Microsoft.UI;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Documents;
using Microsoft.Windows.Storage.Pickers;
using Path = ABI.Microsoft.UI.Xaml.Shapes.Path;

namespace StarryUnrealManager.Views
{
    public sealed partial class SettingsPage : Page
    {
        public SettingsViewModel ViewModel
        {
            get;
        }

        private readonly EngineManagerService _engineManager;

        public ObservableCollection<FontOption> AvailableFonts
        {
            get;
        } = new();

        private bool _fontInitDone;
        private bool _loadingOpacitySettings = true;
        private bool _loadingFabScanMode = true;
        private readonly AppUpdateService _update = App.GetService<AppUpdateService>();
        private string? _shownNotes;

        private AppearanceSettingsService appearanceSettings
        {
            get;
        } = AppearanceSettingsService.Instance;

        public SettingsPage()
        {
            ViewModel = App.GetService<SettingsViewModel>();

            this.InitializeComponent();

            _engineManager = EngineManagerService.Instance;

            Loaded += SettingsPage_Loaded;
            Unloaded += (_, _) => appearanceSettings.Save();
            Unloaded += (_, _) => _update.Changed -= ShowUpdate;
        }


        private void SettingsPage_Loaded(object sender, RoutedEventArgs e)
        {
            UpdateFabDownloadFolder();
            _loadingFabScanMode = true;
            FabScanModeComboBox.SelectedIndex = FabScanStore.Mode == FabScanMode.Full ? 1 : 0;
            _loadingFabScanMode = false;
            LoadFonts();
            LoadIdeSettings();
            LoadDefaultIdeSetting();
            LoadRiderLaunchMethod();
            UpdateIdePathUI();
            if (CloseToBackgroundToggle != null)
            {
                CloseToBackgroundToggle.IsOn = SettingsService.Get(MainWindow.CloseToBackgroundKey, false);
            }

            if (BuildNotifyToggle != null)
            {
                BuildNotifyToggle.IsOn = BuildNotificationService.IsEnabled;
            }

            if (FileAssociationToggle != null)
            {
                // 以注册表实际状态为准，而不是另存一份设置——用户可能在系统里手动改过。
                _suppressAssociationToggle = true;
                FileAssociationToggle.IsOn = FileAssociationService.IsRegistered();
                _suppressAssociationToggle = false;
            }

            AutoDetectIdePaths();
            OnLoaded_SyncThemeSelection();

            _loadingOpacitySettings = true;
            PageOpacitySlider.Value = appearanceSettings.PageOpacity * 100;
            CardOpacitySlider.Value = appearanceSettings.CardOpacity * 100;
            ChromeOpacitySlider.Value = appearanceSettings.ChromeOpacity * 100;
            _loadingOpacitySettings = false;

            // 更新状态在服务里，离开设置页下载照常进行；回来时接着显示
            _update.Changed += ShowUpdate;
            ShowUpdate();
        }

        // 右边只有一个按钮，点了做什么看当前状态
        private async void UpdateButton_Click(object sender, RoutedEventArgs e)
        {
            switch (_update.Stage)
            {
                case AppUpdateStage.Downloading:
                    _update.CancelDownload();
                    break;
                case AppUpdateStage.Ready when _update.RestartPending:
                    _update.CancelRestart();
                    break;
                case AppUpdateStage.Ready:
                    _update.Restart();
                    break;
                default:
                    if (_update.HasUpdate)
                        _update.Download();
                    else
                        await _update.CheckAsync();
                    break;
            }
        }

        // 「关于」里的软件更新：收起时一行状态，右边只放现在该点的那一个按钮，重启会中断的任务写在状态里；展开是更新内容
        private void ShowUpdate()
        {
            var update = _update;
            var check = update.Check;
            var target = $"v{update.Target?.Version}";
            var work = string.Join("、", update.RunningWork());
            string status;
            string? primary = null;
            string? secondary = null;
            double? progress = null;
            var showProgress = false;

            switch (update.Stage)
            {
                case AppUpdateStage.Downloading:
                    status = $"正在下载 {target} · {Size(update.ReceivedBytes)} / {Size(update.TotalBytes)} · {Size(update.BytesPerSecond)}/s";
                    showProgress = true;
                    progress = update.TotalBytes > 0 ? 100.0 * update.ReceivedBytes / update.TotalBytes : null;
                    secondary = "取消";
                    break;
                case AppUpdateStage.Unpacking:
                    status = $"正在解压 {target}…";
                    showProgress = true;
                    break;
                case AppUpdateStage.Ready when update.RestartPending:
                    status = $"等{work}结束后自动重启并更新";
                    secondary = "取消";
                    break;
                case AppUpdateStage.Ready:
                    status = work.Length > 0
                        ? $"已下载 {target} · 现在重启会中断{work}，点「重启并更新」会等它们结束"
                        : $"已下载 {target}，重启后完成更新";
                    primary = "重启并更新";
                    break;
                case AppUpdateStage.Restarting:
                    status = $"正在重启并更新到 {target}…";
                    break;
                default:
                    var latest = check?.Release;
                    if (update.HasUpdate && latest is not null)
                    {
                        status = latest.PublishedAt is { } published
                            ? $"有新版本 v{latest.Version} · {published.ToLocalTime():MM-dd} 发布"
                            : $"有新版本 v{latest.Version}";
                        primary = update.IsChecking ? null : "更新";
                    }
                    else
                    {
                        status = update.JustUpdated is { } done ? $"已更新到 v{done.To}"
                            : update.IsChecking || check is null ? "正在检查更新…"
                            : check.Status switch
                            {
                                UpdateCheckStatus.UpToDate => $"已是最新 v{check.CurrentVersion}",
                                // 本地开发构建比已发布版本新，属正常情况，不该提示“有更新”。
                                UpdateCheckStatus.Ahead => $"本机 v{check.CurrentVersion} 比已发布的 v{check.LatestVersion} 新",
                                // 关键：检查失败绝不能走到“发现新版本”分支。
                                _ => $"检查更新失败：{check.Error}"
                            };
                        secondary = update.IsChecking || check is null ? null : "检查更新";
                    }
                    break;
            }

            if (update.Problem is { } problem)
                status += Environment.NewLine + problem;
            UpdateStatus.Text = status;
            UpdateProgress.Visibility = showProgress ? Visibility.Visible : Visibility.Collapsed;
            UpdateProgress.IsIndeterminate = showProgress && progress is null;
            UpdateProgress.Value = progress ?? 0;
            UpdatePrimaryButton.Content = primary;
            UpdatePrimaryButton.Visibility = primary is null ? Visibility.Collapsed : Visibility.Visible;
            UpdateSecondaryButton.Content = secondary;
            UpdateSecondaryButton.Visibility = secondary is null ? Visibility.Collapsed : Visibility.Visible;
            ShowReleaseNotes();
        }

        // 数字和单位之间用不换行空格，窄窗口折行时不会把「4.0 MB/s」拆开
        private static string Size(double bytes) => FabSize.Format(bytes).Replace(' ', (char)0xA0);

        // 展开里的更新内容：有新版本时是比本机新的每个版本，刚更新完是这次装上的版本，其余时候是最新发布的那一版。
        // 下载进度每秒刷新几次，内容只在换了版本时重画
        private void ShowReleaseNotes()
        {
            var check = _update.Check;
            IReadOnlyList<AppRelease> releases;
            string? from = null;
            if (_update.HasUpdate && check?.Release is { } latest)
            {
                releases = check.NewReleases.Count > 0 ? check.NewReleases : [latest];
                from = check.CurrentVersion;
            }
            else if (_update.JustUpdated is { } done)
            {
                releases = done.Releases;
                from = done.From;
            }
            else
            {
                releases = check?.Release is { } published ? [published] : [];
            }

            var shown = from + "|" + string.Join(",", releases.Select(release => release.Tag));
            if (shown == _shownNotes)
                return;
            _shownNotes = shown;
            if (releases.Count == 0)
            {
                ReleaseNotesText.Blocks.Clear();
                var hint = new Paragraph();
                hint.Inlines.Add(new Run { Text = "检查更新后在这里显示更新内容。" });
                ReleaseNotesText.Blocks.Add(hint);
                ReleaseChangesLink.Visibility = Visibility.Collapsed;
                return;
            }

            ReleaseNotes.Render(ReleaseNotesText, releases);
            // 跨了版本就看两个版本之间的完整变更，否则看这一版的发布页
            var page = from is null ? releases[0].PageUrl : $"{VersionCheckService.RepositoryUrl}/compare/v{from}...{releases[0].Tag}";
            ReleaseChangesLink.NavigateUri = Uri.TryCreate(page, UriKind.Absolute, out var uri) ? uri : null;
            ReleaseChangesLink.Visibility = Visibility.Visible;
        }

        private void UpdateFabDownloadFolder()
        {
            var folder = SettingsService.Get<string?>(SettingsService.FabDownloadDirectoryKey);
            FabDownloadFolderPath.Text = string.IsNullOrWhiteSpace(folder)
                ? "Fab_FolderNotSet".GetLocalized() : folder;
        }

        // 下次以「全部免费」一键入库时生效
        private void FabScanMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_loadingFabScanMode || (FabScanModeComboBox.SelectedItem as ComboBoxItem)?.Tag is not string mode)
                return;
            try
            {
                SettingsService.Set(SettingsService.FabAllFreeScanKey, mode);
            }
            catch (Exception ex)
            {
                AppLogService.Error("保存全部免费扫描方式失败", ex, "Settings");
            }
        }

        private async void FabDownloadFolder_Click(object sender, RoutedEventArgs e)
        {
            FabDownloadFolderButton.IsEnabled = false;
            try
            {
                var picker = new FolderPicker(App.MainWindow.AppWindow.Id)
                {
                    CommitButtonText = "Fab_ChooseFolder".GetLocalized()
                };
                if (await picker.PickSingleFolderAsync() is { } folder && !string.IsNullOrWhiteSpace(folder.Path))
                {
                    SettingsService.Set(SettingsService.FabDownloadDirectoryKey, folder.Path);
                    UpdateFabDownloadFolder();
                }
            }
            catch (Exception ex)
            {
                if (XamlRoot is not null)
                    await ShowResultAsync("Fab_SaveFolderError".GetLocalized(), ex.Message);
            }
            finally
            {
                FabDownloadFolderButton.IsEnabled = true;
            }
        }

        private async void WallpaperButton_Click(object sender, RoutedEventArgs e)
        {
            ChooseWallpaperButton.IsEnabled = false;
            ResetWallpaperButton.IsEnabled = false;
            try
            {
                string? path = null;
                if (ReferenceEquals(sender, ChooseWallpaperButton))
                {
                    var picker = new FileOpenPicker(App.MainWindow.AppWindow.Id);
                    foreach (var extension in new[] { ".png", ".jpg", ".jpeg", ".bmp" })
                        picker.FileTypeFilter.Add(extension);

                    var result = await picker.PickSingleFileAsync();
                    if (result is null)
                        return;

                    path = result.Path;
                }

                await ViewModel.BackgroundSettings.SetWallpaperAsync(path);
            }
            catch (Exception ex)
            {
                if (XamlRoot is not null)
                    await ShowResultAsync("Settings_WallpaperError".GetLocalized(), ex.Message);
            }
            finally
            {
                ChooseWallpaperButton.IsEnabled = true;
                ResetWallpaperButton.IsEnabled = true;
            }
        }

        private void OnLoaded_SyncThemeSelection()
        {
            SelectComboItemByTag(ViewModel.ElementTheme.ToString());
        }

        private void IdePathTextBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (sender is TextBox textBox)
            {
                var defaultIde = SettingsService.Get("Default.IDE", "VS");
                var idePathKey = $"IDE.Path.{defaultIde}";
                SettingsService.Set(idePathKey, textBox.Text);
            }
        }

        private async void AutoDetectIdeButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var defaultIde = SettingsService.Get("Default.IDE", "VS");
                var detectedPath = await DetectIdePath(defaultIde);

                if (!string.IsNullOrEmpty(detectedPath) && File.Exists(detectedPath))
                {
                    IdePathTextBox.Text = detectedPath;
                    var ideName = GetIdeDisplayName(defaultIde);
                    await App.GetService<IDialogService>().ShowErrorDialog("自动检测完成", $"已找到 {ideName} 的安装路径:\n{detectedPath}");
                }
                else
                {
                    await App.GetService<IDialogService>().ShowErrorDialog("自动检测完成", "未找到IDE的安装路径，请手动选择。");
                }
            }
            catch (Exception ex)
            {
                await App.GetService<IDialogService>().ShowErrorDialog("自动检测失败", ex.Message);
            }
            finally
            {
                UpdateIdePathUI(); // 恢复描述文本
            }
        }

        private async void BrowseIdePath_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                // 根据当前选择的IDE类型设置特定的文件过滤器
                var defaultIde = SettingsService.Get("Default.IDE", "VS");
                var pickerTitle = "选择 IDE 可执行文件";
                switch (defaultIde)
                {
                    case "VS":
                        pickerTitle = "选择 devenv.exe";
                        break;
                    case "RD":
                        pickerTitle = "选择 rider64.exe";
                        break;
                    case "VSCode":
                        pickerTitle = "选择 Code.exe";
                        break;
                }

                var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow);
                var filePath = Win32DialogHelper.PickSingleFile(hwnd, pickerTitle, "可执行文件 (*.exe)|*.exe");
                if (!string.IsNullOrWhiteSpace(filePath))
                {
                    if (ValidateIdeExecutable(filePath, defaultIde))
                    {
                        IdePathTextBox.Text = filePath;
                    }
                    else
                    {
                        await App.GetService<IDialogService>().ShowErrorDialog("文件选择错误",
                            $"请选择正确的IDE可执行文件。\n\n" +
                            $"当前选择的IDE: {GetIdeDisplayName(defaultIde)}\n" +
                            $"应选择的文件: {GetExpectedExecutableName(defaultIde)}");
                    }
                }
            }
            catch (Exception ex)
            {
                await App.GetService<IDialogService>().ShowErrorDialog("选择文件失败", ex.Message);
            }
        }

        private void FontCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_fontInitDone) return; // 忽略初始化阶段触发
            if (FontCombo.SelectedItem is FontOption opt)
            {
                // 仅保存到设置；不改页面字体
                SettingsService.Set("Console.Font", opt.Name);
            }
        }

        private void DefaultIdeComboBox_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (sender is ComboBox comboBox && comboBox.SelectedItem is ComboBoxItem item)
            {
                var ideTag = item.Tag?.ToString() ?? "VS";
                SettingsService.Set("Default.IDE", ideTag);

                // 更新IDE路径设置的UI显示
                UpdateIdePathUI();
            }
        }

        private bool ValidateIdeExecutable(string filePath, string ideType)
        {
            try
            {
                var fileName = System.IO.Path.GetFileName(filePath);

                return ideType switch
                {
                    "VS" => string.Equals(fileName, "devenv.exe", StringComparison.OrdinalIgnoreCase),
                    "RD" => string.Equals(fileName, "rider64.exe", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(fileName, "rider.exe", StringComparison.OrdinalIgnoreCase),
                    "VSCode" => string.Equals(fileName, "code.exe", StringComparison.OrdinalIgnoreCase),
                    _ => true // 对于未知类型，不进行验证
                };
            }
            catch
            {
                return false;
            }
        }

        private string GetExpectedExecutableName(string ideType)
        {
            return ideType switch
            {
                "VS" => "devenv.exe",
                "RD" => "rider64.exe 或 rider.exe",
                "VSCode" => "code.exe",
                _ => "IDE可执行文件"
            };
        }

        private string GetIdeDisplayName(string ideType)
        {
            return ideType switch
            {
                "VS" => "Visual Studio",
                "RD" => "Rider",
                "VSCode" => "Visual Studio Code",
                _ => "IDE"
            };
        }

        private void UpdateIdePathUI()
        {
            var defaultIde = SettingsService.Get("Default.IDE", "VS");

            switch (defaultIde)
            {
                case "VS":
                    IdePathTextBox.PlaceholderText = "例如: C:\\Program Files\\Microsoft Visual Studio\\2022\\Community\\Common7\\IDE\\devenv.exe";
                    IdePathTextBox.Text = SettingsService.Get("IDE.Path.VS", "");
                    RiderLauncherMethodSettingCard.Visibility = Visibility.Collapsed;
                    IdePathSettingCard.Header = "Visual Studio 可执行文件路径";
                    break;
                case "RD":
                    IdePathTextBox.PlaceholderText = "例如: C:\\Program Files\\JetBrains\\JetBrains Rider\\bin\\rider64.exe";
                    IdePathTextBox.Text = SettingsService.Get("IDE.Path.RD", "");
                    RiderLauncherMethodSettingCard.Visibility = Visibility.Visible;
                    IdePathSettingCard.Header = "Rider 可执行文件路径";
                    break;
                case "VSCode":
                    IdePathTextBox.PlaceholderText = "例如: C:\\Users\\{用户名}\\AppData\\Local\\Programs\\Microsoft VS Code\\Code.exe";
                    IdePathTextBox.Text = SettingsService.Get("IDE.Path.VSCode", "");
                    RiderLauncherMethodSettingCard.Visibility = Visibility.Collapsed;
                    IdePathSettingCard.Header = "VSCode 路径";
                    break;
                default:
                    IdePathTextBox.PlaceholderText = "请选择IDE可执行文件路径";
                    break;
            }
        }


        private void LoadFonts()
        {
            // 从设置读取；若无则用 Consolas
            var desiredName = SettingsService.Get("Console.Font", "Consolas");

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // 用 GDI 枚举已安装字体，并合并进去（去重 + 排序）
            try
            {
                using var collection = new InstalledFontCollection();
                var names = collection.Families
                    .Select(ff => ff.Name)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(n => n, StringComparer.OrdinalIgnoreCase);

                foreach (var name in names)
                    if (seen.Add(name))
                        AvailableFonts.Add(new FontOption(name));
            }
            catch
            {
                // 忽略：枚举失败就用上面的 preferred 列表
            }

            // 确保设置中保存的字体在列表里（即使没被枚举到）
            if (seen.Add(desiredName))
                AvailableFonts.Add(new FontOption(desiredName));

            // 只设置下拉框的选中项，不改变页面字体
            FontCombo.SelectedItem = AvailableFonts.FirstOrDefault(f =>
                                         string.Equals(f.Name, desiredName, StringComparison.OrdinalIgnoreCase))
                                     ?? AvailableFonts.FirstOrDefault();

            _fontInitDone = true;
        }

        private void LoadIdeSettings()
        {
            var defaultIde = SettingsService.Get("Default.IDE", "VS");
            var idePathKey = $"IDE.Path.{defaultIde}";
            var idePath = SettingsService.Get(idePathKey, "");
            if (!string.IsNullOrEmpty(idePath))
            {
                IdePathTextBox.Text = idePath;
            }
        }

        private void LoadDefaultIdeSetting()
        {
            // 加载已保存的默认 IDE 设置
            var defaultIde = SettingsService.Get("Default.IDE", "VS");

            // 根据保存的值设置选中项
            switch (defaultIde)
            {
                case "VS":
                    DefaultIdeComboBox.SelectedIndex = 0;
                    RiderLauncherMethodSettingCard.Visibility = Visibility.Collapsed;
                    break;
                case "RD":
                    DefaultIdeComboBox.SelectedIndex = 1;
                    RiderLauncherMethodSettingCard.Visibility = Visibility.Visible;
                    break;
                case "VSCode":
                    DefaultIdeComboBox.SelectedIndex = 2;
                    RiderLauncherMethodSettingCard.Visibility = Visibility.Collapsed;
                    break;
                default:
                    DefaultIdeComboBox.SelectedIndex = 3; // None
                    break;
            }
        }

        private void LoadRiderLaunchMethod()
        {
            var method = SettingsService.Get("IDE.Rider.LaunchMethod", "SOLUTION");
            switch (method)
            {
                case "SOLUTION":
                {
                    RiderLauncherMethodComboBox.SelectedIndex = 0;
                    break;
                }
                case "UPROJECT":
                {
                    RiderLauncherMethodComboBox.SelectedIndex = 1;
                    break;
                }
                default:
                {
                    RiderLauncherMethodComboBox.SelectedIndex = 0;
                    break;
                }
            }
        }

        private async void AutoDetectIdePaths()
        {
            try
            {
                // 检查是否已经设置过IDE路径，如果设置过则跳过自动检测
                var defaultIde = SettingsService.Get("Default.IDE", "VS");
                var idePathKey = $"IDE.Path.{defaultIde}";
                var existingPath = SettingsService.Get(idePathKey, "");

                // 如果当前IDE类型已经有设置的路径，则不进行自动检测
                if (!string.IsNullOrEmpty(existingPath) && File.Exists(existingPath))
                {
                    return;
                }

                // 根据默认IDE类型自动搜索路径
                var detectedPath = await DetectIdePath(defaultIde);
                if (!string.IsNullOrEmpty(detectedPath) && File.Exists(detectedPath))
                {
                    // 保存检测到的路径
                    SettingsService.Set(idePathKey, detectedPath);

                    // 更新UI
                    if (IdePathTextBox != null)
                    {
                        IdePathTextBox.Text = detectedPath;
                    }
                }
            }
            catch (Exception ex)
            {
                // 静默处理自动检测错误，不打扰用户
                System.Diagnostics.Debug.WriteLine($"自动检测IDE路径失败: {ex.Message}");
            }
        }

        private async Task<string> DetectIdePath(string ideType)
        {
            return ideType switch
            {
                "VS" => await DetectVisualStudioPath(),
                "RD" => await DetectRiderPath(),
                "VSCode" => await DetectVSCodePath(),
                _ => string.Empty
            };
        }

        private async Task<string> DetectVisualStudioPath()
        {
            // 获取所有驱动器
            var drives = DriveInfo.GetDrives().Where(d => d.IsReady && d.DriveType == DriveType.Fixed).ToArray();

            // 常见的Visual Studio安装相对路径
            var relativePaths = new[]
            {
                @"Program Files\Microsoft Visual Studio\2022\Community\Common7\IDE\devenv.exe",
                @"Program Files\Microsoft Visual Studio\2022\Professional\Common7\IDE\devenv.exe",
                @"Program Files\Microsoft Visual Studio\2022\Enterprise\Common7\IDE\devenv.exe",
                @"Program Files (x86)\Microsoft Visual Studio\2019\Community\Common7\IDE\devenv.exe",
                @"Program Files (x86)\Microsoft Visual Studio\2019\Professional\Common7\IDE\devenv.exe",
                @"Program Files (x86)\Microsoft Visual Studio\2019\Enterprise\Common7\IDE\devenv.exe",
                @"Program Files (x86)\Microsoft Visual Studio 14.0\Common7\IDE\devenv.exe", // VS 2015
            };

            // 遍历所有驱动器和路径组合
            foreach (var drive in drives)
            {
                foreach (var relativePath in relativePaths)
                {
                    var fullPath = System.IO.Path.Combine(drive.Name, relativePath);
                    if (File.Exists(fullPath))
                    {
                        return fullPath;
                    }
                }
            }

            return string.Empty;
        }

        private async Task<string> DetectRiderPath()
        {
            // 获取所有驱动器
            var drives = DriveInfo.GetDrives().Where(d => d.IsReady && d.DriveType == DriveType.Fixed).ToArray();

            // 常见的Rider安装相对路径
            var relativePaths = new[]
            {
                @"Program Files\JetBrains\JetBrains Rider\bin\rider64.exe",
                @"Program Files (x86)\JetBrains\JetBrains Rider\bin\rider64.exe",
                @"Program Files\JetBrains\Rider\bin\rider64.exe",
                @"Program Files (x86)\JetBrains\Rider\bin\rider64.exe",
            };

            // 遍历所有驱动器和路径组合
            foreach (var drive in drives)
            {
                foreach (var relativePath in relativePaths)
                {
                    var fullPath = System.IO.Path.Combine(drive.Name, relativePath);
                    if (File.Exists(fullPath))
                    {
                        return fullPath;
                    }
                }
            }

            return string.Empty;
        }

        private async Task<string> DetectVSCodePath()
        {
            // 获取所有驱动器
            var drives = DriveInfo.GetDrives().Where(d => d.IsReady && d.DriveType == DriveType.Fixed).ToArray();

            // 常见的VS Code安装相对路径
            var username = Environment.UserName;
            var relativePaths = new[]
            {
                $@"Users\{username}\AppData\Local\Programs\Microsoft VS Code\Code.exe",
                @"Program Files\Microsoft VS Code\Code.exe",
                @"Program Files (x86)\Microsoft VS Code\Code.exe",
            };

            // 遍历所有驱动器和路径组合
            foreach (var drive in drives)
            {
                foreach (var relativePath in relativePaths)
                {
                    var fullPath = System.IO.Path.Combine(drive.Name, relativePath);
                    if (File.Exists(fullPath))
                    {
                        return fullPath;
                    }
                }
            }

            return string.Empty;
        }

        private async void ExportConfigCard_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow);
                var target = Win32DialogHelper.SaveFile(
                    hwnd, "导出配置", "Zip 压缩包 (*.zip)|*.zip", ConfigBackupService.SuggestFileName());

                if (string.IsNullOrWhiteSpace(target))
                {
                    return;
                }

                var result = await ConfigBackupService.ExportAsync(target);
                await ShowResultAsync(
                    result.Success ? "导出完成" : "导出失败",
                    result.Success
                        ? $"已导出 {result.Files.Count} 个配置文件到:{Environment.NewLine}{target}"
                        : result.Error ?? "未知错误");
            }
            catch (Exception ex)
            {
                AppLogService.Error("导出配置失败", ex, "Settings");
                await ShowResultAsync("导出失败", ex.Message);
            }
        }

        private async void ImportConfigCard_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow);
                var source = Win32DialogHelper.PickSingleFile(
                    hwnd, "选择配置备份", "Zip 压缩包 (*.zip)|*.zip");

                if (string.IsNullOrWhiteSpace(source))
                {
                    return;
                }

                // 导入是覆盖操作，必须先确认。
                var confirm = new ContentDialog
                {
                    Title = "确认导入",
                    Content = new TextBlock
                    {
                        Text = "导入会覆盖当前的项目列表、引擎列表与设置。" + Environment.NewLine +
                               "覆盖前会自动在配置目录下备份一份现有配置。" + Environment.NewLine + Environment.NewLine +
                               "导入完成后需要重启程序才能生效。",
                        TextWrapping = TextWrapping.Wrap
                    },
                    PrimaryButtonText = "确认导入",
                    CloseButtonText = "取消",
                    DefaultButton = ContentDialogButton.Close,
                    XamlRoot = XamlRoot
                };

                if (await confirm.ShowAsync() != ContentDialogResult.Primary)
                {
                    return;
                }

                var result = await ConfigBackupService.ImportAsync(source);
                await ShowResultAsync(
                    result.Success ? "导入完成" : "导入失败",
                    result.Success
                        ? $"已导入 {result.Files.Count} 个配置文件：{string.Join("、", result.Files)}" +
                          Environment.NewLine + Environment.NewLine + "请重启程序使配置生效。"
                        : result.Error ?? "未知错误");
            }
            catch (Exception ex)
            {
                AppLogService.Error("导入配置失败", ex, "Settings");
                await ShowResultAsync("导入失败", ex.Message);
            }
        }

        private void OpenLogFolderCard_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                Directory.CreateDirectory(AppLogService.Directory);
                Process.Start(new ProcessStartInfo
                {
                    FileName = AppLogService.Directory,
                    UseShellExecute = true,
                    Verb = "open"
                });
            }
            catch (Exception ex)
            {
                AppLogService.Error("打开日志目录失败", ex, "Settings");
            }
        }

        private async Task ShowResultAsync(string title, string message)
        {
            var dialog = new ContentDialog
            {
                Title = title,
                Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
                CloseButtonText = "确定",
                XamlRoot = XamlRoot
            };
            await dialog.ShowAsync();
        }

        private void OpenConfigFolderButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                // 获取配置文件目录路径
                var configDir = ConfigBackupService.ConfigDirectory;

                // 确保目录存在
                Directory.CreateDirectory(configDir);

                // 使用资源管理器打开目录
                Process.Start(new ProcessStartInfo()
                {
                    FileName = configDir,
                    UseShellExecute = true,
                    Verb = "open"
                });
            }
            catch (Exception ex)
            {
                // 如果发生错误，显示一个内容对话框
                var dialog = new ContentDialog
                {
                    Title = "错误",
                    Content = $"无法打开配置文件目录: {ex.Message}",
                    CloseButtonText = "确定",
                    XamlRoot = this.XamlRoot
                };

                _ = dialog.ShowAsync();
            }
        }

        private void ThemeMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (ThemeModeComboBox?.SelectedItem is ComboBoxItem item && Enum.TryParse<ElementTheme>(item.Tag as string, out var theme))
            {
                ViewModel.SwitchThemeCommand.Execute(theme);
            }
        }

        private void SelectComboItemByTag(string tag)
        {
            if (ThemeModeComboBox is null) return;
            foreach (var obj in ThemeModeComboBox.Items)
            {
                if (obj is ComboBoxItem cbi &&
                    string.Equals(cbi.Tag as string, tag, StringComparison.OrdinalIgnoreCase))
                {
                    ThemeModeComboBox.SelectedItem = cbi;
                    break;
                }
            }
        }

        private void PageOpacitySlider_OnValueChanged(object sender, RangeBaseValueChangedEventArgs e)
        {
            if (!_loadingOpacitySettings)
                appearanceSettings.PageOpacity = e.NewValue / 100.0;
        }

        private void CardOpacitySlider_OnValueChanged(object sender, RangeBaseValueChangedEventArgs e)
        {
            if (!_loadingOpacitySettings)
                appearanceSettings.CardOpacity = e.NewValue / 100.0;
        }

        private void ChromeOpacitySlider_OnValueChanged(object sender, RangeBaseValueChangedEventArgs e)
        {
            if (!_loadingOpacitySettings)
                appearanceSettings.ChromeOpacity = e.NewValue / 100.0;
        }

        private void RiderLauncherMethodComboBox_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            var tag = ((ComboBoxItem)RiderLauncherMethodComboBox.SelectedItem).Tag as string;
            SettingsService.Set("IDE.Rider.LaunchMethod", tag);
        }

        private void BuildNotifyToggle_Toggled(object sender, RoutedEventArgs e)
        {
            SettingsService.Set(BuildNotificationService.EnabledKey, BuildNotifyToggle?.IsOn == true);
        }

        /// <summary>切换开关时用 _suppressAssociationToggle 屏蔽掉回滚赋值触发的二次回调。</summary>
        private bool _suppressAssociationToggle;

        private async void FileAssociationToggle_Toggled(object sender, RoutedEventArgs e)
        {
            if (_suppressAssociationToggle || FileAssociationToggle == null)
            {
                return;
            }

            var wantRegistered = FileAssociationToggle.IsOn;
            var ok = wantRegistered
                ? FileAssociationService.Register(out var error)
                : FileAssociationService.Unregister(out error);

            if (ok)
            {
                return;
            }

            // 失败时把开关拨回真实状态，别让 UI 显示一个并不成立的结果。
            _suppressAssociationToggle = true;
            FileAssociationToggle.IsOn = !wantRegistered;
            _suppressAssociationToggle = false;

            var dialog = new ContentDialog
            {
                Title = wantRegistered ? "注册文件关联失败" : "移除文件关联失败",
                Content = error ?? "未知错误",
                CloseButtonText = "确定",
                XamlRoot = XamlRoot
            };
            await dialog.ShowAsync();
        }

        private void CloseToBackgroundToggle_Toggled(object sender, RoutedEventArgs e)
        {
            SettingsService.Set(MainWindow.CloseToBackgroundKey, CloseToBackgroundToggle?.IsOn == true);

            // 立即同步托盘图标：关掉开关却留着托盘图标会让用户以为程序还在后台跑。
            if (App.MainWindow is MainWindow window)
            {
                window.SyncTrayIcon();
            }
        }
    }

    public sealed class FontOption
    {
        public string Name
        {
            get;
        }

        public FontFamily FontFamily
        {
            get;
        }

        public FontOption(string name)
        {
            Name = name;
            FontFamily = new FontFamily(name);
        }

        public override string ToString() => Name;
    }

    // 添加引擎对话框
    public sealed class AddEngineDialog : ContentDialog
    {
        private TextBox _displayNameTextBox = null!;
        private TextBox _pathTextBox = null!;
        private readonly UnrealEngineInfo? _editingEngine;

        public string EngineDisplayName => _displayNameTextBox?.Text ?? "";
        public string EnginePath => _pathTextBox?.Text ?? "";

        public AddEngineDialog(UnrealEngineInfo? editingEngine = null)
        {
            _editingEngine = editingEngine;

            Title = editingEngine == null ? "添加引擎" : "编辑引擎";
            PrimaryButtonText = editingEngine == null ? "添加" : "保存";
            CloseButtonText = "取消";

            CreateContent();
        }

        private void CreateContent()
        {
            var panel = new StackPanel { Spacing = 15 };

            // 显示名称
            panel.Children.Add(new TextBlock { Text = "显示名称:" });
            _displayNameTextBox = new TextBox
            {
                PlaceholderText = "例如: Unreal Engine 5.3",
                Text = _editingEngine?.DisplayName ?? ""
            };
            panel.Children.Add(_displayNameTextBox);

            // 引擎路径
            panel.Children.Add(new TextBlock { Text = "引擎路径:" });
            var pathPanel = new Grid();
            pathPanel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            pathPanel.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            _pathTextBox = new TextBox
            {
                PlaceholderText = "例如: C:\\Program Files\\Epic Games\\UE_5.3",
                Text = _editingEngine?.EnginePath ?? ""
            };
            Grid.SetColumn(_pathTextBox, 0);
            pathPanel.Children.Add(_pathTextBox);

            var browseButton = new Button
            {
                Content = "浏览...",
                Margin = new Thickness(10.0, 0, 0, 0)
            };
            browseButton.Click += BrowseButton_Click;
            Grid.SetColumn(browseButton, 1);
            pathPanel.Children.Add(browseButton);

            panel.Children.Add(pathPanel);

            Content = panel;
        }

        private void BrowseButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow);
                var folderPath = Win32DialogHelper.PickFolder(hwnd, "选择 Unreal 引擎目录");
                if (!string.IsNullOrWhiteSpace(folderPath))
                {
                    _pathTextBox!.Text = folderPath;

                    // 如果显示名称为空，尝试从路径自动生成
                    if (string.IsNullOrWhiteSpace(_displayNameTextBox!.Text))
                    {
                        var folderName = System.IO.Path.GetFileName(folderPath);
                        if (folderName.StartsWith("UE_"))
                        {
                            var version = folderName.Replace("UE_", "").Replace("_", ".");
                            _displayNameTextBox!.Text = $"Unreal Engine {version}";
                        }
                        else
                        {
                            _displayNameTextBox!.Text = folderName;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                // 忽略选择文件夹失败的情况
                System.Diagnostics.Debug.WriteLine($"Failed to pick folder: {ex.Message}");
            }
        }
    }
}
