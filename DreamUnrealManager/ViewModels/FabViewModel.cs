using CommunityToolkit.Mvvm.ComponentModel;
using DreamUnrealManager.Services;

namespace DreamUnrealManager.ViewModels;

public partial class FabViewModel : ObservableRecipient
{
    public FabViewModel()
    {
    }
}

internal sealed partial class FabLibraryCard(FabAsset asset) : ObservableObject
{
    public string Name => asset.Name;
    public string Id => asset.Id;

    [ObservableProperty]
    private bool _isExpanded;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSelectVersion), nameof(CanDownload))]
    private bool _isEnabled;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSelectVersion), nameof(CanDownload))]
    private string[] _versions = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanDownload))]
    private string? _selectedVersion;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanDownload))]
    private bool _hasFolder;

    [ObservableProperty]
    private string _status = "";

    [ObservableProperty]
    private bool _canCancel;

    [ObservableProperty]
    private bool _isDownloading;

    [ObservableProperty]
    private bool _isIndeterminate;

    [ObservableProperty]
    private double _progressValue;

    public bool CanSelectVersion => IsEnabled && Versions.Length > 0;
    public bool CanDownload => IsEnabled && HasFolder && SelectedVersion is not null && Versions.Contains(SelectedVersion);

    public bool Matches(string query) => Name.Contains(query, StringComparison.OrdinalIgnoreCase)
        || Id.Contains(query, StringComparison.OrdinalIgnoreCase);
}
