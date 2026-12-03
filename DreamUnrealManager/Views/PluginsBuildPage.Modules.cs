using System.Diagnostics;
using DreamUnrealManager.Models;
using DreamUnrealManager.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;

namespace DreamUnrealManager.Views;

public sealed partial class PluginsBuildPage
{
    private ModuleCatalog? _moduleCatalog;
    private string? _moduleBuildCommands;
    private (string Engine, string Project, string Plugin) _scannedModuleInputs;

    private bool IsModuleBuild => BuildKind.SelectedIndex == 1;

    private void BuildKind_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (OpenOutputButton is null)
            return;

        var pluginVisibility = IsModuleBuild ? Visibility.Collapsed : Visibility.Visible;
        PluginBuildPanel.Visibility = PluginVersionModePanel.Visibility = PluginBuildConfiguration.Visibility =
            PluginOutputPanel.Visibility = OpenOutputButton.Visibility = pluginVisibility;
        ModuleBuildPanel.Visibility = IsModuleBuild ? Visibility.Visible : Visibility.Collapsed;
        CommandPreviewPanel.Visibility = Visibility.Collapsed;
        BuildModeRadio_Checked(sender, e);
    }

    private (string Engine, string Project, string Plugin) ReadModuleInputs() =>
        (GetSelectedEngine()?.EnginePath ?? "", ModuleProjectPath.Text.Trim(), ModulePluginPath.Text.Trim());

    private void ModuleInput_Changed(object sender, RoutedEventArgs e)
    {
        if (ModulePluginPath is null || CommandPreviewPanel is null ||
            sender is ComboBox { SelectedItem: null })
            return;

        CommandPreviewPanel.Visibility = Visibility.Collapsed;
        if (_moduleCatalog is null || _scannedModuleInputs == ReadModuleInputs())
            return;

        _moduleCatalog = null;
        ModuleList.ItemsSource = null;
        ModuleTarget.ItemsSource = null;
        ModuleTarget.Text = "";
        ModuleScanStatus.Text = "构建路径已更改，请载入模块。";
        ScanModulesButton.Content = "载入模块";
    }

    private async void BrowseModuleDescriptor_Click(object sender, RoutedEventArgs e)
    {
        var isProject = ReferenceEquals(sender, BrowseModuleProjectButton);
        var picker = new FileOpenPicker(App.MainWindow.AppWindow.Id);
        picker.FileTypeFilter.Add(isProject ? ".uproject" : ".uplugin");
        try
        {
            var selected = await picker.PickSingleFileAsync();
            if (selected is not null)
                (isProject ? ModuleProjectPath : ModulePluginPath).Text = selected.Path;
        }
        catch (Exception ex)
        {
            ModuleScanStatus.Text = ex.Message;
        }
    }

    private async void ScanModules_Click(object sender, RoutedEventArgs e)
    {
        var inputs = ReadModuleInputs();
        if (inputs.Engine.Length == 0)
        {
            ModuleScanStatus.Text = "请先选择目标引擎。";
            return;
        }

        ScanModulesButton.IsEnabled = false;
        ModuleScanStatus.Text = "正在读取模块和 Target…";
        try
        {
            var catalog = await Task.Run(() => ModuleBuildService.Scan(inputs.Engine, inputs.Project, inputs.Plugin));
            if (inputs != ReadModuleInputs())
            {
                ModuleScanStatus.Text = "构建路径已更改，请重新载入模块。";
                return;
            }

            var selectedPaths = (_moduleCatalog?.Modules ?? []).Where(module => module.IsSelected)
                .Select(module => module.RulesPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var module in catalog.Modules)
                module.IsSelected = selectedPaths.Contains(module.RulesPath);

            var previousTarget = ModuleTarget.Text;
            var preferredTarget = inputs.Project.Length > 0 ? Path.GetFileNameWithoutExtension(inputs.Project) + "Editor" : "UnrealEditor";
            ModuleTarget.ItemsSource = catalog.Targets;
            ModuleTarget.SelectedItem = catalog.Targets.FirstOrDefault(target => target == previousTarget)
                ?? catalog.Targets.FirstOrDefault(target => target == preferredTarget)
                ?? catalog.Targets.FirstOrDefault();
            if (ModuleTarget.SelectedItem is null)
                ModuleTarget.Text = preferredTarget;

            _moduleCatalog = catalog;
            _scannedModuleInputs = inputs;
            UpdateModuleFilter();
            ScanModulesButton.Content = "刷新模块";
        }
        catch (Exception ex)
        {
            ModuleScanStatus.Text = $"载入模块失败：{ex.Message}";
        }
        finally
        {
            ScanModulesButton.IsEnabled = true;
        }
    }

    private void ModuleFilter_Changed(object sender, TextChangedEventArgs e) => UpdateModuleFilter();

    private void UpdateModuleFilter()
    {
        if (_moduleCatalog is null)
            return;

        var filter = ModuleFilter.Text.Trim();
        var visibleModules = _moduleCatalog.Modules.Where(module => module.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)).ToArray();
        ModuleList.ItemsSource = visibleModules;
        ModuleScanStatus.Text = $"显示 {visibleModules.Length} / {_moduleCatalog.Modules.Count} 个模块";
    }

    private (UnrealEngineInfo Engine, IReadOnlyList<ProcessStartInfo> Plan) ReadModulePlan()
    {
        var engine = GetSelectedEngine() ?? throw new InvalidOperationException("请先选择目标引擎。");
        var inputs = ReadModuleInputs();
        if (_moduleCatalog is null || _scannedModuleInputs != inputs)
            throw new InvalidOperationException("请先载入当前引擎和路径的模块列表。");
        if (!int.TryParse(ModuleMaxParallelActions.Text, out var maxParallelActions) || maxParallelActions < 0)
            throw new InvalidOperationException("并发上限应为非负整数。");

        var configuration = (ModuleConfiguration.SelectedItem as ComboBoxItem)?.Content as string ?? "Development";
        var selectedModules = _moduleCatalog.Modules.Where(module => module.IsSelected).Select(module => module.Name);
        var plan = ModuleBuildService.CreatePlan(inputs.Engine, inputs.Project, inputs.Plugin,
            ModuleTarget.Text.Trim(), ModulePlatform.Text.Trim(), configuration, (ModuleBuildMode)ModuleMode.SelectedIndex,
            maxParallelActions, selectedModules);
        return (engine, plan);
    }
}
