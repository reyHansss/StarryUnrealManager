using System.Xml;
using StarryUnrealManager.Helpers;
using StarryUnrealManager.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace StarryUnrealManager.Views;

public sealed partial class UnrealHordePage
{
    private readonly HordeBuildConfiguration _buildConfiguration = App.GetService<HordeBuildConfiguration>();
    private HordeBuildConfigurationSnapshot? _buildConfigSnapshot;
    private bool _buildConfigBusy;

    private async Task ReadBuildConfigurationAsync()
    {
        if (_buildConfigBusy)
        {
            return;
        }

        SetBuildConfigBusy(true);
        SetBuildConfigStatus("HordeConfig_Reading");
        try
        {
            _buildConfigSnapshot = await Task.Run(_buildConfiguration.Read);
            ShowBuildConfigDraft(_buildConfigSnapshot.Settings);
            SetBuildConfigStatus(_buildConfigSnapshot.Version is null ? "HordeConfig_Missing" : "HordeConfig_Loaded");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or XmlException)
        {
            _buildConfigSnapshot = null;
            var message = error switch
            {
                XmlException => "HordeConfig_InvalidXml",
                UnauthorizedAccessException => "HordeConfig_ReadDenied",
                _ => "HordeConfig_ReadFailed"
            };
            SetBuildConfigStatus(message, InfoBarSeverity.Error);
        }
        finally
        {
            SetBuildConfigBusy(false);
        }
    }

    private async void BuildConfigRead_Click(object sender, RoutedEventArgs e) => await ReadBuildConfigurationAsync();

    private void BuildConfigDefaults_Click(object sender, RoutedEventArgs e)
    {
        ShowBuildConfigDraft(GetBuildConfigDraft().RestoreDefaults());
        SetBuildConfigStatus("HordeConfig_DraftDefaults");
    }

    private async void BuildConfigSave_Click(object sender, RoutedEventArgs e)
    {
        if (_buildConfigBusy || _buildConfigSnapshot is not { } previous)
        {
            return;
        }

        var draft = GetBuildConfigDraft();
        SetBuildConfigBusy(true);
        SetBuildConfigStatus("HordeConfig_Saving");
        try
        {
            var result = await Task.Run(() => _buildConfiguration.Save(previous.Version, draft));
            _buildConfigSnapshot = result.Snapshot;
            ShowBuildConfigDraft(result.Snapshot.Settings);
            if (result.BackupPath is { } backup)
            {
                BuildConfigStatus.Severity = InfoBarSeverity.Success;
                BuildConfigStatus.Message = string.Format("HordeConfig_SavedBackup".GetLocalized(), Path.GetFileName(backup));
            }
            else
            {
                SetBuildConfigStatus("HordeConfig_Saved", InfoBarSeverity.Success);
            }
        }
        catch (HordeBuildConfigurationConflictException)
        {
            _buildConfigSnapshot = null;
            SetBuildConfigStatus("HordeConfig_Conflict", InfoBarSeverity.Warning);
        }
        catch (ArgumentException error) when (error.ParamName == nameof(HordeBuildSettings.Server))
        {
            SetBuildConfigStatus("HordeConfig_InvalidServer", InfoBarSeverity.Error);
        }
        catch (UnauthorizedAccessException)
        {
            SetBuildConfigStatus("HordeConfig_SaveDenied", InfoBarSeverity.Error);
        }
        catch (Exception error) when (error is IOException or ArgumentException or XmlException)
        {
            SetBuildConfigStatus("HordeConfig_SaveFailed", InfoBarSeverity.Error);
        }
        finally
        {
            SetBuildConfigBusy(false);
        }
    }

    private HordeBuildSettings GetBuildConfigDraft() => new(
        BuildConfigAllowUba.IsChecked == true, BuildConfigServer.Text, BuildConfigPool.Text,
        BuildConfigVisualizer.IsChecked == true, BuildConfigForceRemote.IsChecked == true);

    private void ShowBuildConfigDraft(HordeBuildSettings settings)
    {
        BuildConfigAllowUba.IsChecked = settings.AllowUba;
        BuildConfigServer.Text = settings.Server;
        BuildConfigPool.Text = settings.WindowsPool;
        BuildConfigVisualizer.IsChecked = settings.LaunchVisualizer;
        BuildConfigForceRemote.IsChecked = settings.ForceRemote;
    }

    private void SetBuildConfigBusy(bool busy)
    {
        _buildConfigBusy = busy;
        var canEdit = !busy && _buildConfigSnapshot is not null;
        BuildConfigReadButton.IsEnabled = !busy;
        BuildConfigFields.IsEnabled = canEdit;
        BuildConfigDefaultsButton.IsEnabled = canEdit;
        BuildConfigSaveButton.IsEnabled = canEdit;
    }

    private void SetBuildConfigStatus(string key, InfoBarSeverity severity = InfoBarSeverity.Informational)
    {
        BuildConfigStatus.Severity = severity;
        BuildConfigStatus.Message = key.GetLocalized();
    }
}
