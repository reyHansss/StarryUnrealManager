using CommunityToolkit.Mvvm.ComponentModel;
using StarryUnrealManager.Services;

namespace StarryUnrealManager.ViewModels;

public enum FabCardState { Idle, Waiting, Preparing, Downloading, Cancelling, Done, Failed, Cancelled }

public sealed record FabBadge(string Label, string Tone);

internal interface IFabCardHost
{
    // The engine version the library is filtered to, if any; an expanded card picks the version made for it.
    string? PreferredEngine { get; }
    void Toggle(FabAssetCard card);
    void Download(FabAssetCard card, FabProjectVersion version);
    void Cancel(FabAssetCard card);
    void OpenResult(FabAssetCard card);
    void OpenListing(Guid id);
}

// One library asset on the Fab page. It outlives the card control that shows it, so a download keeps its progress while
// the grid recycles cards or the user is on another page.
public sealed class FabAssetCard : ObservableObject
{
    private FabLibraryAsset _asset;
    private bool _isExpanded;
    private FabCardState _state;
    private double _progress;
    private string _detail = "";

    internal FabAssetCard(FabLibraryAsset asset, IFabCardHost host)
    {
        _asset = asset;
        Host = host;
        Describe();
    }

    internal IFabCardHost Host { get; }
    internal FabLibraryAsset Asset => _asset;
    internal FabBadge[] Badges { get; private set; } = [];
    // Engine versions across all artifacts, newest first, as Fab writes them ("UE_5.7").
    internal string[] Engines { get; private set; } = [];
    internal FabProjectVersion? Version { get; private set; }
    // The version chosen in the card's picker; until the user picks one the picker shows DefaultVersion. A download keeps
    // its version here, so the picker still shows it after a cancel, a failure or "下载其他版本".
    internal FabProjectVersion? Picked { get; set; }
    internal string? Result { get; private set; }
    internal bool IsBusy => State is FabCardState.Waiting or FabCardState.Preparing or FabCardState.Downloading or FabCardState.Cancelling;

    public bool IsExpanded
    {
        get => _isExpanded;
        set => SetProperty(ref _isExpanded, value);
    }

    public FabCardState State
    {
        get => _state;
        private set => SetProperty(ref _state, value);
    }

    public double Progress
    {
        get => _progress;
        private set => SetProperty(ref _progress, value);
    }

    public string Detail
    {
        get => _detail;
        private set => SetProperty(ref _detail, value);
    }

    // The newest UE version, or, with an engine filter, the newest version that supports that engine.
    internal FabProjectVersion? DefaultVersion(string? engine)
    {
        static double Newest(FabProjectVersion version) => version.EngineVersions.Select(FabEngine.Order).DefaultIfEmpty(-1).Max();
        var versions = _asset.Versions.OrderByDescending(Newest).ToList();
        return (engine is null ? null : versions.FirstOrDefault(version => version.EngineVersions.Contains(engine, StringComparer.OrdinalIgnoreCase)))
            ?? versions.FirstOrDefault();
    }

    internal void Update(FabLibraryAsset asset)
    {
        // A refresh brings new records for the same assets; only real changes redraw the card and its thumbnail.
        if (Same(_asset, asset))
            return;
        _asset = asset;
        if (Picked is { } picked && !asset.Versions.Contains(picked))
            Picked = asset.Versions.FirstOrDefault(version => version.ArtifactId == picked.ArtifactId);
        Describe();
        OnPropertyChanged(nameof(Asset));
    }

    internal void Wait(FabProjectVersion version, string detail) => Enter(FabCardState.Waiting, version, 0, detail);

    internal void Prepare(FabProjectVersion version) => Enter(FabCardState.Preparing, version, 0, "正在获取下载信息…");

    internal void Report(double progress, string detail)
    {
        if (State is not (FabCardState.Preparing or FabCardState.Downloading))
            return;
        State = FabCardState.Downloading;
        Progress = progress;
        Detail = detail;
    }

    internal void BeginCancel()
    {
        State = FabCardState.Cancelling;
        Detail = "正在取消并清理临时文件…";
    }

    internal void Finish(FabCardState state, string detail, string? result = null)
    {
        Result = result;
        Progress = state == FabCardState.Done ? 100 : Progress;
        Detail = detail;
        State = state;
    }

    // "下载其他版本" on a finished card goes back to the picker.
    internal void PickAgain()
    {
        if (State != FabCardState.Done)
            return;
        Result = null;
        Progress = 0;
        Detail = "";
        State = FabCardState.Idle;
    }

    private void Enter(FabCardState state, FabProjectVersion version, double progress, string detail)
    {
        Version = Picked = version;
        Result = null;
        Progress = progress;
        Detail = detail;
        State = state;
        IsExpanded = true;
    }

    private static bool Same(FabLibraryAsset a, FabLibraryAsset b) =>
        a.Id == b.Id && a.ListingId == b.ListingId && a.Namespace == b.Namespace && a.Title == b.Title && a.Seller == b.Seller && a.ListingType == b.ListingType
        && a.DistributionMethod == b.DistributionMethod && a.Thumbnail == b.Thumbnail
        && a.Versions.Select(Key).SequenceEqual(b.Versions.Select(Key));

    private static string Key(FabProjectVersion version) =>
        version.ArtifactId + "|" + string.Join(",", version.EngineVersions) + "|" + string.Join(",", version.TargetPlatforms);

    private void Describe()
    {
        var listing = FabCategories.Badge(_asset.ListingType);
        var distribution = FabCategories.Badge(_asset.DistributionMethod);
        Badges = new[] { listing, distribution }.OfType<FabBadge>().DistinctBy(badge => badge.Label).ToArray();
        Engines = _asset.Versions.SelectMany(version => version.EngineVersions).Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(FabEngine.Order).ThenBy(version => version, StringComparer.OrdinalIgnoreCase).ToArray();
    }
}

// The library names categories in the account's language (the extension saw "工具与插件") or as slugs; every spelling
// maps to one short label and colour, and unknown ones keep their own name in grey.
internal static class FabCategories
{
    private static readonly Dictionary<string, FabBadge> Names = new(StringComparer.OrdinalIgnoreCase);
    private static readonly List<string> Labels = [];

    static FabCategories()
    {
        Add("3D", "Blue", "3D", "3D Assets", "3d-model", "3d-models");
        Add("插件", "Purple", "工具与插件", "Tools & Plugins", "Tools and Plugins", "tool-and-plugin", "tools-and-plugins");
        Add("代码插件", "Purple", "CODE_PLUGIN");
        Add("资产", "Blue", "ASSET_PACK");
        Add("项目", "Green", "COMPLETE_PROJECT");
        Add("游戏系统", "Indigo", "游戏系统", "Game Systems", "game-system", "game-systems");
        Add("模板", "Green", "游戏模板", "Game Templates", "game-template", "game-templates");
        Add("环境", "Green", "环境", "Environments", "environment", "environments");
        Add("材质", "Orange", "材质与纹理", "Materials & Textures", "Materials and Textures", "material", "materials");
        Add("贴花", "Orange", "贴花", "Decals", "decal", "decals");
        Add("笔刷", "Orange", "笔刷", "Brushes", "brush", "brushes");
        Add("特效", "Pink", "视觉效果", "Visual Effects", "VFX", "vfx");
        Add("动画", "Teal", "动画", "Animations", "Animation", "animation", "animations");
        Add("音频", "Teal", "音频", "Audio", "audio", "Sound Effects", "sfx", "Music", "music");
        Add("UI", "Indigo", "UI", "User Interface", "ui");
        Add("HDRI", "Blue", "HDRI", "hdri");
        Add("教程", "Gray", "教程和示例", "Tutorials & Examples", "Tutorials & Samples", "tutorial", "tutorials", "education-tutorial");
        Add("引擎", "Gray", "ENGINE");
        Add("旧版", "Gray", "Legacy", "legacy");
    }

    internal static FabBadge? Badge(string value) =>
        value.Length == 0 ? null : Names.TryGetValue(value, out var badge) ? badge : new FabBadge(value, "Gray");

    // Known categories keep the table order in the type filter; unknown ones follow alphabetically.
    internal static int Order(string label) => Labels.IndexOf(label) is >= 0 and var index ? index : int.MaxValue;

    private static void Add(string label, string tone, params string[] names)
    {
        var badge = new FabBadge(label, tone);
        Labels.Add(label);
        foreach (var name in names)
            Names[name] = badge;
    }
}
