using System.ComponentModel;
using DreamUnrealManager.Services;
using DreamUnrealManager.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Foundation;
using Windows.UI;
using Windows.UI.ViewManagement;

namespace DreamUnrealManager.Views;

// One library card: thumbnail, title, coloured categories, engine versions and author; clicking it opens the version
// picker, and the download starts with the button next to it.
public sealed partial class FabAssetCardView : UserControl
{
    // Text colour per theme; the badge fill is the same colour at low opacity, so it sits on any card opacity.
    private static readonly Dictionary<string, (uint Dark, uint Light)> Tones = new()
    {
        ["Blue"] = (0xFF73A7E6, 0xFF1F5FAD),
        ["Purple"] = (0xFFA897E0, 0xFF5E45B0),
        ["Green"] = (0xFF4CC497, 0xFF1B7A52),
        ["Orange"] = (0xFFDB9A60, 0xFF9A5218),
        ["Pink"] = (0xFFD982AA, 0xFFA3346B),
        ["Teal"] = (0xFF4DBDAE, 0xFF13756A),
        ["Indigo"] = (0xFF8C8CE3, 0xFF4343AD),
        ["Gray"] = (0xFFA0A0AE, 0xFF5A5A66)
    };
    private static readonly Dictionary<(string Tone, bool Dark), (Brush Text, Brush Fill)> ToneBrushes = [];
    private static readonly AccessibilitySettings Accessibility = new();
    private FabAssetCard? _card;
    private FabLibraryAsset? _shown;
    private double _enginesWidth;
    private bool _syncing;

    public FabAssetCardView()
    {
        InitializeComponent();
        ActualThemeChanged += (_, _) => RenderBadges();
    }

    public FabAssetCard? Card
    {
        get => _card;
        set
        {
            if (ReferenceEquals(_card, value))
                return;
            if (_card is not null)
                _card.PropertyChanged -= Card_PropertyChanged;
            _card = value;
            if (_card is not null)
                _card.PropertyChanged += Card_PropertyChanged;
            _shown = null;
            Render();
        }
    }

    private void Card_PropertyChanged(object? sender, PropertyChangedEventArgs e) => Render();

    private void Render()
    {
        if (_card is not { } card)
            return;
        if (!ReferenceEquals(_shown, card.Asset))
            RenderAsset(card.Asset);
        VisualStateManager.GoToState(this, card.IsExpanded ? "Expanded" : "Collapsed", false);
        VisualStateManager.GoToState(this, card.State.ToString(), false);
        ProgressBar.Value = card.Progress;
        DetailText.Text = card.Detail;
        CancelButton.IsEnabled = card.State != FabCardState.Cancelling;
        // While a download runs the picker row gives way to its progress; the label names the version being fetched.
        PickerLabel.Text = card.IsBusy && card.Version is { } running ? running.Display : "选择要下载的版本";
        VersionPicker.IsEnabled = card.Asset.Versions.Length > 0;
        _syncing = true;
        VersionPicker.SelectedItem = card.Picked ?? card.DefaultVersion(card.Host.PreferredEngine);
        _syncing = false;
        DownloadButton.IsEnabled = VersionPicker.SelectedItem is FabProjectVersion;
    }

    private void RenderAsset(FabLibraryAsset asset)
    {
        _shown = asset;
        TitleText.Text = asset.Title;
        ToolTipService.SetToolTip(TitleText, asset.Title);
        SellerText.Text = asset.Seller.Length == 0 ? "" : "作者 " + asset.Seller;
        AutomationProperties.SetName(Header, asset.Seller.Length == 0 ? asset.Title : $"{asset.Title}，{asset.Seller}");
        InitialText.Text = asset.Title.Length == 0 ? "?" : char.ToUpperInvariant(asset.Title[0]).ToString();
        Thumbnail.Visibility = asset.Thumbnail.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        // Decoding at the shown height keeps a long library light; Fab hosts these images publicly.
        Thumbnail.Source = asset.Thumbnail.Length == 0 ? null : new BitmapImage(new Uri(asset.Thumbnail))
        {
            DecodePixelHeight = 72,
            DecodePixelType = DecodePixelType.Logical
        };
        _syncing = true;
        VersionPicker.ItemsSource = asset.Versions;
        _syncing = false;
        VersionPicker.PlaceholderText = asset.Versions.Length == 0 ? "Fab 没有返回可下载的版本" : "选择版本…";
        RenderBadges();
        RenderEngines();
    }

    private void RenderBadges()
    {
        BadgePanel.Children.Clear();
        if (_card is null)
            return;
        var dark = ActualTheme == ElementTheme.Dark;
        foreach (var badge in _card.Badges)
        {
            var (text, fill) = Brushes(badge.Tone, dark);
            BadgePanel.Children.Add(new Border
            {
                Background = fill,
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(8, 2, 8, 3),
                Child = new TextBlock { Text = badge.Label, FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = text }
            });
        }
    }

    private static (Brush Text, Brush Fill) Brushes(string tone, bool dark)
    {
        if (Accessibility.HighContrast)
            return ((Brush)Application.Current.Resources["SystemControlForegroundBaseHighBrush"], new SolidColorBrush(Microsoft.UI.Colors.Transparent));
        if (ToneBrushes.TryGetValue((tone, dark), out var brushes))
            return brushes;
        var argb = dark ? Tones.GetValueOrDefault(tone, Tones["Gray"]).Dark : Tones.GetValueOrDefault(tone, Tones["Gray"]).Light;
        var color = Color.FromArgb(255, (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb);
        brushes = (new SolidColorBrush(color), new SolidColorBrush(Color.FromArgb(dark ? (byte)0x2E : (byte)0x1F, color.R, color.G, color.B)));
        ToneBrushes[(tone, dark)] = brushes;
        return brushes;
    }

    // Shows as many engine versions as fit on one line and folds the rest into "+N".
    private void RenderEngines()
    {
        var engines = _card?.Engines ?? [];
        if (engines.Length == 0)
        {
            EnginesText.Text = "未标注 UE 版本";
            return;
        }
        string Text(int count) => FabEngine.Join(engines.Take(count)) + (count < engines.Length ? $" +{engines.Length - count}" : "");
        // The column width; the text block itself only reports the width of its current text.
        var width = InfoPanel.ActualWidth;
        if (width <= 0)
        {
            EnginesText.Text = Text(Math.Min(engines.Length, 8));
            return;
        }
        var (low, high) = (1, engines.Length);
        while (low < high)
        {
            var middle = (low + high + 1) / 2;
            if (Fits(Text(middle), width))
                low = middle;
            else
                high = middle - 1;
        }
        EnginesText.Text = Text(low);
    }

    // Measured on the line itself, so font, scale and DPI match what is drawn; the next layout pass measures it normally again.
    private bool Fits(string text, double width)
    {
        EnginesText.Text = text;
        EnginesText.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        return EnginesText.DesiredSize.Width <= width;
    }

    private void InfoPanel_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (Math.Abs(e.NewSize.Width - _enginesWidth) < 0.5)
            return;
        _enginesWidth = e.NewSize.Width;
        RenderEngines();
    }

    private void Thumbnail_Failed(object sender, ExceptionRoutedEventArgs e) => Thumbnail.Visibility = Visibility.Collapsed;

    private void Header_Click(object sender, RoutedEventArgs e) => _card?.Host.Toggle(_card);

    private void VersionPicker_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_syncing && _card is { } card && VersionPicker.SelectedItem is FabProjectVersion version)
            card.Picked = version;
        DownloadButton.IsEnabled = VersionPicker.SelectedItem is FabProjectVersion;
    }

    private void Download_Click(object sender, RoutedEventArgs e)
    {
        if (_card is { } card && VersionPicker.SelectedItem is FabProjectVersion version)
            card.Host.Download(card, version);
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => _card?.Host.Cancel(_card);

    private void Open_Click(object sender, RoutedEventArgs e) => _card?.Host.OpenResult(_card);
}
