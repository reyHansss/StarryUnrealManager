using StarryUnrealManager.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace StarryUnrealManager.Views;

public sealed record FabCardRow(IReadOnlyList<FabAssetCard> Cards, int Columns);

// One row of the card grid. The page cuts the filtered library into rows of as many columns as fit, and a virtualizing
// list shows the rows, so a long library only creates the cards on screen. Every card in a row gets the same width and
// keeps its own height: an expanded card makes its row taller without stretching its neighbours.
public sealed class FabCardRowPanel : Panel
{
    internal const double Spacing = 12;
    private FabCardRow? _row;

    public FabCardRow? Row
    {
        get => _row;
        set
        {
            _row = value;
            var cards = value?.Cards ?? [];
            while (Children.Count > cards.Count)
                Children.RemoveAt(Children.Count - 1);
            for (var i = 0; i < cards.Count; i++)
            {
                if (i == Children.Count)
                    Children.Add(new FabAssetCardView());
                ((FabAssetCardView)Children[i]).Card = cards[i];
            }
            InvalidateMeasure();
        }
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var width = ColumnWidth(availableSize.Width);
        double height = 0;
        foreach (var child in Children)
        {
            child.Measure(new Size(width, double.PositiveInfinity));
            height = Math.Max(height, child.DesiredSize.Height);
        }
        return new Size(double.IsInfinity(availableSize.Width) ? 0 : availableSize.Width, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var width = ColumnWidth(finalSize.Width);
        for (var i = 0; i < Children.Count; i++)
            Children[i].Arrange(new Rect(i * (width + Spacing), 0, width, Children[i].DesiredSize.Height));
        return finalSize;
    }

    private double ColumnWidth(double available)
    {
        var columns = Math.Max(1, _row?.Columns ?? 1);
        return double.IsInfinity(available) ? 420 : Math.Max(0, (available - Spacing * (columns - 1)) / columns);
    }
}
