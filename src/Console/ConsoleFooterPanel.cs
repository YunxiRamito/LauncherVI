using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace LauncherVI;

public sealed class ConsoleFooterPanel : Panel
{
    private const double Gap = 12;
    private const double RowGap = 8;
    private bool _wrapped;

    protected override Size MeasureOverride(Size availableSize)
    {
        if (Children.Count != 2) return default;
        foreach (var child in Children) child.Measure(availableSize);
        var filter = Children[0].DesiredSize;
        var commands = Children[1].DesiredSize;
        double width = filter.Width + Gap + commands.Width;
        _wrapped = width > availableSize.Width;
        return _wrapped
            ? new Size(Math.Max(filter.Width, commands.Width), filter.Height + RowGap + commands.Height)
            : new Size(width, Math.Max(filter.Height, commands.Height));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (Children.Count != 2) return finalSize;
        var filter = Children[0].DesiredSize;
        var commands = Children[1].DesiredSize;
        double center = finalSize.Height / 2;
        Children[0].Arrange(new Rect(0, _wrapped ? 0 : center - filter.Height / 2, filter.Width, filter.Height));
        Children[1].Arrange(new Rect(finalSize.Width - commands.Width,
            _wrapped ? filter.Height + RowGap : center - commands.Height / 2, commands.Width, commands.Height));
        return finalSize;
    }
}
