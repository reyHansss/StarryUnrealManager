using System.ComponentModel;
using System.Diagnostics;
using StarryUnrealManager.Models;
using StarryUnrealManager.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace StarryUnrealManager.Views;

public sealed partial class PluginsBuildPage
{
    private ModuleCatalog? _moduleCatalog;
    private string? _moduleBuildCommand;
    private string? _moduleCatalogEngine;
    private int _moduleLoadRevision;
    private readonly SemaphoreSlim _moduleLoadGate = new(1);
    private IReadOnlyList<string> _staleEngineFiles = [];

    private bool IsModuleBuild => BuildKind.SelectedIndex == 1;

    private void BuildKind_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (OpenOutputButton is null)
            return;

        var pluginVisibility = IsModuleBuild ? Visibility.Collapsed : Visibility.Visible;
        PluginBuildPanel.Visibility = PluginVersionModePanel.Visibility = PluginBuildConfiguration.Visibility =
            PluginOutputPanel.Visibility = OpenOutputButton.Visibility = pluginVisibility;
        ModuleBuildPanel.Visibility = ModuleBuildConfiguration.Visibility = IsModuleBuild ? Visibility.Visible : Visibility.Collapsed;
        CommandPreviewPanel.Visibility = Visibility.Collapsed;
        BuildModeRadio_Checked(sender, e);
        UpdateInstalledMarkerPanel();
        if (IsModuleBuild)
            _ = LoadModuleCatalogAsync();
    }

    private void ModuleInput_Changed(object sender, RoutedEventArgs e)
    {
        if (CommandPreviewPanel is null || sender is ComboBox { SelectedItem: null })
            return;

        CommandPreviewPanel.Visibility = Visibility.Collapsed;
        UpdateInstalledMarkerPanel();
        if (IsModuleBuild)
            _ = LoadModuleCatalogAsync();
    }

    // 只给源码引擎这个按钮：Epic 启动器装的引擎本来就该带构建版标记
    private void UpdateInstalledMarkerPanel()
    {
        var root = GetSelectedEngine()?.EnginePath;
        var sourceEngine = IsModuleBuild && !string.IsNullOrWhiteSpace(root) && InstalledBuildMarker.IsSourceEngine(root);
        InstalledMarkerPanel.Visibility = sourceEngine ? Visibility.Visible : Visibility.Collapsed;
        InstalledMarkerWarning.Visibility = sourceEngine && File.Exists(InstalledBuildMarker.MarkerPath(root!))
            ? Visibility.Visible : Visibility.Collapsed;
        ShowInstalledMarkerResult("");
    }

    private void ShowInstalledMarkerResult(string result)
    {
        InstalledMarkerResult.Text = result;
        InstalledMarkerResult.Visibility = result.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ClearInstalledMarkerFlyout_Opening(object sender, object e)
    {
        var root = GetSelectedEngine()?.EnginePath;
        _staleEngineFiles = string.IsNullOrWhiteSpace(root) ? [] : InstalledBuildMarker.FindStaleFiles(root);
        ClearInstalledMarkerSummary.Text = _staleEngineFiles.Count == 0
            ? "没有需要清除的文件。" : $"将删除{DescribeStaleFiles(_staleEngineFiles)}：";
        ClearInstalledMarkerList.Text = string.Join(Environment.NewLine,
            _staleEngineFiles.Select(path => Path.GetRelativePath(root!, path)));
        ClearInstalledMarkerFiles.Visibility = _staleEngineFiles.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        // 构建进行中 UBT 正在用这些 Makefile
        ConfirmClearInstalledMarkerButton.IsEnabled = _staleEngineFiles.Count > 0 && !_isBuildInProgress;
    }

    private async void ConfirmClearInstalledMarker_Click(object sender, RoutedEventArgs e)
    {
        ClearInstalledMarkerFlyout.Hide();
        var engine = GetSelectedEngine();
        var files = _staleEngineFiles;
        if (engine is null || files.Count == 0 || _isBuildInProgress)
            return;

        var root = engine.EnginePath;
        ClearInstalledMarkerButton.IsEnabled = false;
        try
        {
            var failures = await Task.Run(() => InstalledBuildMarker.Delete(root, files));
            foreach (var failure in failures)
                WriteToTerminal($"清除失败：{failure}", TerminalMessageType.Error);
            var result = failures.Count == 0
                ? $"已删除{DescribeStaleFiles(files)}" : $"有 {failures.Count} 项没删掉，详情见构建终端";
            WriteToTerminal($"{engine.DisplayName}：{result}",
                failures.Count == 0 ? TerminalMessageType.Success : TerminalMessageType.Warning);

            // 去掉标记后它就是源码版了，引擎列表里的标签跟着变
            engine.RefreshSourceBuildFlag();
            UpdateInstalledMarkerPanel();
            ShowInstalledMarkerResult(result);
        }
        finally
        {
            ClearInstalledMarkerButton.IsEnabled = true;
        }
    }

    private static string DescribeStaleFiles(IReadOnlyList<string> files)
    {
        var makefiles = files.Count(path => Path.GetFileName(path).Equals("Makefile.bin", StringComparison.OrdinalIgnoreCase));
        var marker = files.Count > makefiles ? "构建版标记" : "";
        return makefiles == 0 ? marker : marker.Length == 0 ? $" {makefiles} 个 Makefile" : $"{marker}和 {makefiles} 个 Makefile";
    }

    private async void ScanModules_Click(object sender, RoutedEventArgs e) =>
        await LoadModuleCatalogAsync(refresh: true);

    private async Task LoadModuleCatalogAsync(bool refresh = false)
    {
        var enginePath = GetSelectedEngine()?.EnginePath;
        var sameEngine = string.Equals(_moduleCatalogEngine, enginePath, StringComparison.OrdinalIgnoreCase);
        if (!refresh && sameEngine && enginePath is not null)
            return;

        if (!sameEngine)
        {
            SetModuleCatalog(null);
            ModuleList.ItemsSource = null;
            ModuleTarget.ItemsSource = null;
            ModuleTarget.Text = "";
        }

        var revision = ++_moduleLoadRevision;
        _moduleCatalogEngine = enginePath;
        if (string.IsNullOrWhiteSpace(enginePath))
        {
            SetModuleScanning(false);
            SetModuleStatus("请先选择目标引擎。");
            return;
        }

        SetModuleScanning(true);
        SetModuleStatus("正在读取模块和 Target…");
        await _moduleLoadGate.WaitAsync();
        try
        {
            if (revision != _moduleLoadRevision)
                return;

            var cacheDirectory = Path.Combine(ConfigBackupService.ConfigDirectory, "ModuleCatalogCache");
            var catalog = await Task.Run(() => ModuleBuildService.LoadCatalog(enginePath, cacheDirectory, refresh));
            if (revision != _moduleLoadRevision)
                return;

            var selectedPaths = (_moduleCatalog?.Modules ?? []).Where(module => module.IsSelected)
                .Select(module => module.RulesPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var module in catalog.Modules)
                module.IsSelected = selectedPaths.Contains(module.RulesPath);

            const string preferredTarget = "UnrealEditor";
            var previousTarget = ModuleTarget.Text;
            ModuleTarget.ItemsSource = catalog.Targets;
            ModuleTarget.SelectedItem = catalog.Targets.FirstOrDefault(target => target == previousTarget)
                ?? catalog.Targets.FirstOrDefault(target => target == preferredTarget)
                ?? catalog.Targets.FirstOrDefault();
            if (ModuleTarget.SelectedItem is null)
                ModuleTarget.Text = preferredTarget;

            SetModuleCatalog(catalog);
            UpdateModuleFilter();
            if (IsModuleBuild)
                CommandPreviewPanel.Visibility = Visibility.Collapsed;
        }
        catch (Exception ex)
        {
            if (revision == _moduleLoadRevision)
            {
                if (_moduleCatalog is null)
                    _moduleCatalogEngine = null;
                SetModuleStatus($"载入模块失败：{ex.Message}");
            }
        }
        finally
        {
            _moduleLoadGate.Release();
            if (revision == _moduleLoadRevision)
                SetModuleScanning(false);
        }
    }

    private void SetModuleScanning(bool scanning)
    {
        ScanModulesButton.IsEnabled = !scanning;
        ScanModulesIcon.Visibility = scanning ? Visibility.Collapsed : Visibility.Visible;
        ScanModulesProgress.IsActive = scanning;
    }

    private void SetModuleStatus(string status)
    {
        ModuleSelectedCount.Text = "";
        ModuleScanStatus.Text = status;
    }

    private void SetModuleCatalog(ModuleCatalog? catalog)
    {
        if (_moduleCatalog is not null)
            foreach (var module in _moduleCatalog.Modules)
                module.PropertyChanged -= ModuleSelection_Changed;
        _moduleCatalog = catalog;
        if (catalog is not null)
            foreach (var module in catalog.Modules)
                module.PropertyChanged += ModuleSelection_Changed;
        ModuleListArea.Visibility = catalog is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ModuleFilter_Changed(object sender, RoutedEventArgs e) => UpdateModuleFilter();

    // 换了 Target，能编的模块跟着变；选中项变化时 Text 还没跟上，排到下一轮再读
    private void ModuleTarget_Changed(object sender, object e)
    {
        CommandPreviewPanel.Visibility = Visibility.Collapsed;
        DispatcherQueue.TryEnqueue(UpdateModuleFilter);
    }

    private IEnumerable<BuildModule> BuildableModules
    {
        get
        {
            var catalog = _moduleCatalog!;
            var target = ModuleTarget.Text.Trim();
            return catalog.Modules.Where(module => catalog.CanBuild(module, target));
        }
    }

    private void ModuleFilter_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args) =>
        UpdateModuleFilter();

    private void ModuleSelection_Changed(object? sender, PropertyChangedEventArgs e)
    {
        CommandPreviewPanel.Visibility = Visibility.Collapsed;
        if (ModuleSelectedOnly.IsOn)
            DispatcherQueue.TryEnqueue(UpdateModuleFilter);
        else
            UpdateModuleCount(ModuleList.Items.Count);
    }

    private void UpdateModuleFilter()
    {
        if (_moduleCatalog is null)
            return;

        var filter = ModuleFilter.Text.Trim();
        var selectedOnly = ModuleSelectedOnly.IsOn;
        var visibleModules = BuildableModules.Where(module => (!selectedOnly || module.IsSelected)
            && module.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)).ToArray();
        ModuleList.ItemsSource = visibleModules;
        UpdateModuleCount(visibleModules.Length);
    }

    private void UpdateModuleCount(int visibleCount)
    {
        var modules = BuildableModules.ToArray();
        ModuleSelectedCount.Text = $"已选 {modules.Count(module => module.IsSelected)} 个";
        ModuleScanStatus.Text = visibleCount == modules.Length
            ? $" · 共 {modules.Length} 个" : $" · 显示 {visibleCount} / {modules.Length} 个";
        ModuleListEmpty.Visibility = visibleCount == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private (UnrealEngineInfo Engine, ProcessStartInfo Command) ReadModuleBuild()
    {
        var engine = GetSelectedEngine() ?? throw new InvalidOperationException("请先选择目标引擎。");
        if (_moduleCatalog is null || !string.Equals(_moduleCatalogEngine, engine.EnginePath, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("请先载入当前引擎的模块列表。");
        if (!int.TryParse(ModuleMaxParallelActions.Text, out var maxParallelActions) || maxParallelActions < 0)
            throw new InvalidOperationException("并发上限应为非负整数。");

        var configuration = ModuleConfiguration.SelectedItem as string ?? "Development";
        // 换 Target 后藏起来的已选模块不带进命令
        var selectedModules = BuildableModules.Where(module => module.IsSelected).Select(module => module.Name);
        var command = ModuleBuildService.CreateCommand(engine.EnginePath, ModuleTarget.Text.Trim(), ModulePlatform.Text.Trim(),
            configuration, maxParallelActions, selectedModules);
        return (engine, command);
    }
}
