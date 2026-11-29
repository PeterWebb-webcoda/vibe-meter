using System.Windows;
using System.Windows.Controls;

namespace VibeMeter.Views;

/// <summary>
/// Lays the provider cards out in equal-width columns, dropping each card into whichever
/// column is currently shortest. A <see cref="WrapPanel"/> makes every row as tall as its
/// tallest card, so a provider that also shows another machine's account left a hole beside
/// it; packing by column closes that gap.
/// </summary>
internal sealed class ProviderCardPanel : Panel
{
    private const double MinColumnWidth = 328;
    private const int MaxColumns = 3;

    private static int ColumnCountFor(double width, int cardCount)
    {
        if (!double.IsFinite(width) || width <= 0)
            return 1;

        var columns = Math.Clamp((int)(width / MinColumnWidth), 1, MaxColumns);
        return Math.Max(1, Math.Min(columns, cardCount));
    }

    private static int ShortestColumn(double[] heights)
    {
        var shortest = 0;
        for (var i = 1; i < heights.Length; i++)
        {
            // Strictly shorter, so ties keep reading order (left column first).
            if (heights[i] < heights[shortest] - 0.5)
                shortest = i;
        }

        return shortest;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var columns = ColumnCountFor(availableSize.Width, InternalChildren.Count);
        var columnWidth = double.IsFinite(availableSize.Width)
            ? Math.Floor(availableSize.Width / columns)
            : double.PositiveInfinity;
        var heights = new double[columns];
        var widest = 0d;

        foreach (UIElement child in InternalChildren)
        {
            child.Measure(new Size(columnWidth, double.PositiveInfinity));
            heights[ShortestColumn(heights)] += child.DesiredSize.Height;
            widest = Math.Max(widest, child.DesiredSize.Width);
        }

        var width = double.IsFinite(availableSize.Width) ? availableSize.Width : widest;
        return new Size(width, heights.Max());
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var columns = ColumnCountFor(finalSize.Width, InternalChildren.Count);
        var columnWidth = Math.Floor(finalSize.Width / columns);
        var heights = new double[columns];

        foreach (UIElement child in InternalChildren)
        {
            var column = ShortestColumn(heights);
            child.Arrange(new Rect(column * columnWidth, heights[column], columnWidth, child.DesiredSize.Height));
            heights[column] += child.DesiredSize.Height;
        }

        return finalSize;
    }
}
