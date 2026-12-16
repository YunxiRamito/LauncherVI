using Windows.Foundation;

namespace LauncherV.Danmaku;

/// <summary>Position always describes the collapsed button, including while the editor is visible.</summary>
internal readonly record struct DanmakuDockLayout(Rect Button, Rect Editor, bool AlignLeft, bool Below)
{
    internal static Point Ratios(Rect bounds, double x, double y, Size bubble)
    {
        static double Ratio(double offset, double span) => span > 0 ? Math.Clamp(offset / span, 0, 1) : 0;
        return new Point(Ratio(x - bounds.Left, bounds.Width - bubble.Width),
            Ratio(y - bounds.Top, bounds.Height - bubble.Height));
    }

    internal static DanmakuDockLayout Place(Rect bounds, Point? position, Point origin, Size bubble, Size editor)
    {
        double travelX = Math.Max(0, bounds.Width - bubble.Width);
        double travelY = Math.Max(0, bounds.Height - bubble.Height);
        double left = position is { } p ? bounds.Left + Math.Clamp(p.X, 0, 1) * travelX :
            Math.Clamp(origin.X, bounds.Left, bounds.Left + travelX);
        double top = position is { } q ? bounds.Top + Math.Clamp(q.Y, 0, 1) * travelY :
            Math.Clamp(origin.Y, bounds.Top, bounds.Top + travelY);
        Rect button = new(left, top, bubble.Width, bubble.Height);
        bool alignLeft = left - bounds.Left < travelX / 2;
        bool below = top - bounds.Top < travelY / 2;
        double x = Math.Clamp(alignLeft ? left : button.Right - editor.Width, bounds.Left,
            Math.Max(bounds.Left, bounds.Right - editor.Width));
        double y = Math.Clamp(below ? top : button.Bottom - editor.Height, bounds.Top,
            Math.Max(bounds.Top, bounds.Bottom - editor.Height));
        return new(button, new Rect(x, y, editor.Width, editor.Height), alignLeft, below);
    }

    // Pick the larger remaining strip, never the full window behind the controls.
    internal static Rect Band(Rect bounds, double reservedTop, double reservedBottom, double gap)
    {
        double above = Math.Max(0, reservedTop - gap - bounds.Top);
        double below = Math.Max(0, bounds.Bottom - reservedBottom - gap);
        return above >= below ? new Rect(bounds.Left, bounds.Top, bounds.Width, above)
            : new Rect(bounds.Left, bounds.Bottom - below, bounds.Width, below);
    }
}
