using CommunityToolkit.Mvvm.ComponentModel;
using DreamUnrealManager.Services;

namespace DreamUnrealManager.ViewModels;

public partial class MainViewModel : ObservableRecipient
{
    public BackgroundSettingsService BackgroundSettings { get; } = BackgroundSettingsService.Instance;
}
