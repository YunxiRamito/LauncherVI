using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace LauncherVI;

// LinedFlowLayout can redistribute the widths within a line. Rank tags need
// their exact measured text width so CJK and longer translations never elide.
public sealed class LauncherRankBadgeWrapPanel : Panel
{
    private const double ColumnSpacing = 5;
    private const double RowSpacing = 4;

    protected override Size MeasureOverride(Size availableSize) => Flow(availableSize.Width, arrange: false);

    protected override Size ArrangeOverride(Size finalSize)
    {
        // Auto-sized columns can round the measured row down to a device pixel.
        // Keep the measured line break instead of clipping a new row at fractional DPI.
        Flow(finalSize.Width + 0.99, arrange: true);
        return finalSize;
    }

    private Size Flow(double availableWidth, bool arrange)
    {
        double rowWidth = 0, rowHeight = 0, widest = 0, top = 0;
        foreach (UIElement child in Children)
        {
            if (child.Visibility == Visibility.Collapsed) continue;
            if (!arrange) child.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            var size = child.DesiredSize;
            if (rowWidth > 0 && rowWidth + ColumnSpacing + size.Width > availableWidth)
            {
                top += rowHeight + RowSpacing;
                rowWidth = rowHeight = 0;
            }

            double left = rowWidth == 0 ? 0 : rowWidth + ColumnSpacing;
            if (arrange) child.Arrange(new Rect(left, top, size.Width, size.Height));
            rowWidth = left + size.Width;
            rowHeight = Math.Max(rowHeight, size.Height);
            widest = Math.Max(widest, rowWidth);
        }
        return new Size(Math.Min(widest, availableWidth), top + rowHeight);
    }
}
