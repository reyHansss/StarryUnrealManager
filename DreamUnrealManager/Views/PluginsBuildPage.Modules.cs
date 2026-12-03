using System.ComponentModel;
using System.Diagnostics;
using DreamUnrealManager.Models;
using DreamUnrealManager.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace DreamUnrealManager.Views;

public sealed partial class PluginsBuildPage
{
    private ModuleCatalog? _moduleCatalog;
    private string? _moduleBuildCommand;
    private string? _scannedModuleEngine;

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
    }

    private void ModuleInput_Changed(object sender, RoutedEventArgs e)
    {
        if (CommandPreviewPanel is null || sender is ComboBox { SelectedItem: null })
            return;

        CommandPreviewPanel.Visibility = Visibility.Collapsed;
        if (_moduleCatalog is null || string.Equals(_scannedModuleEngine, GetSelectedEngine()?.EnginePath, StringComparison.OrdinalIgnoreCase))
            return;

        SetModuleCatalog(null);
        ModuleList.ItemsSource = null;
        ModuleTarget.ItemsSource = null;
        ModuleTarget.Text = "";
        SetModuleStatus("目标引擎已更改，请重新载入模块。");
    }

    private async void ScanModules_Click(object sender, RoutedEventArgs e)
    {
        var enginePath = GetSelectedEngine()?.EnginePath;
        if (string.IsNullOrWhiteSpace(enginePath))
        {
            SetModuleStatus("请先选择目标引擎。");
            return;
        }

        SetModuleScanning(true);
        SetModuleStatus("正在读取模块和 Target…");
        try
        {
            var catalog = await Task.Run(() => ModuleBuildService.Scan(enginePath));
            if (!string.Equals(enginePath, GetSelectedEngine()?.EnginePath, StringComparison.OrdinalIgnoreCase))
            {
                SetModuleStatus("目标引擎已更改，请重新载入模块。");
                return;
            }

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
            _scannedModuleEngine = enginePath;
            UpdateModuleFilter();
            CommandPreviewPanel.Visibility = Visibility.Collapsed;
        }
        catch (Exception ex)
        {
            SetModuleStatus($"载入模块失败：{ex.Message}");
        }
        finally
        {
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
        var visibleModules = _moduleCatalog.Modules.Where(module => (!selectedOnly || module.IsSelected)
            && module.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)).ToArray();
        ModuleList.ItemsSource = visibleModules;
        UpdateModuleCount(visibleModules.Length);
    }

    private void UpdateModuleCount(int visibleCount)
    {
        var modules = _moduleCatalog!.Modules;
        ModuleSelectedCount.Text = $"已选 {modules.Count(module => module.IsSelected)} 个";
        ModuleScanStatus.Text = visibleCount == modules.Count
            ? $" · 共 {modules.Count} 个" : $" · 显示 {visibleCount} / {modules.Count} 个";
        ModuleListEmpty.Visibility = visibleCount == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private (UnrealEngineInfo Engine, ProcessStartInfo Command) ReadModuleBuild()
    {
        var engine = GetSelectedEngine() ?? throw new InvalidOperationException("请先选择目标引擎。");
        if (_moduleCatalog is null || !string.Equals(_scannedModuleEngine, engine.EnginePath, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("请先载入当前引擎的模块列表。");
        if (!int.TryParse(ModuleMaxParallelActions.Text, out var maxParallelActions) || maxParallelActions < 0)
            throw new InvalidOperationException("并发上限应为非负整数。");

        var configuration = ModuleConfiguration.SelectedItem as string ?? "Development";
        var selectedModules = _moduleCatalog.Modules.Where(module => module.IsSelected).Select(module => module.Name);
        var command = ModuleBuildService.CreateCommand(engine.EnginePath, ModuleTarget.Text.Trim(), ModulePlatform.Text.Trim(),
            configuration, maxParallelActions, selectedModules);
        return (engine, command);
    }
}
