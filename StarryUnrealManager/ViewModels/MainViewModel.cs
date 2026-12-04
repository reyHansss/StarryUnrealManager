using CommunityToolkit.Mvvm.ComponentModel;
using StarryUnrealManager.Services;

namespace StarryUnrealManager.ViewModels;

public partial class MainViewModel : ObservableRecipient
{
    public BackgroundSettingsService BackgroundSettings { get; } = BackgroundSettingsService.Instance;
}
