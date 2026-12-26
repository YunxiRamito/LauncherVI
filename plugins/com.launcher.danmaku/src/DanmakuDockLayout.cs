using Windows.Foundation;

namespace LauncherV.Danmaku;

/// <summary>The toggle stays beside the account. Only the editor above it expands.</summary>
internal readonly record struct DanmakuDockLayout(Rect Button, Rect Editor)
{
    internal static double EditorWidth(Rect slot, double right, double preferred, double minimum)
    {
        double available = right - slot.Left;
        double width = available >= minimum ? Math.Min(available, preferred) : preferred;
        return Math.Min(Math.Max(0, right - 8), Math.Min(336, width));
    }

    internal static DanmakuDockLayout BesideAccount(Rect slot, double right, Size editor, double gap)
    {
        // slot.Right is just left of the account, slot.Bottom is its vertical centre.
        Rect button = new(slot.Right - 45, slot.Bottom - 20, 40, 40);
        double left = right - editor.Width;
        double bottom = Math.Min(button.Top, slot.Bottom - 30);
        if (left < slot.Left - .5) bottom = Math.Min(bottom, slot.Top);
        return new(button, new Rect(left, Math.Max(0, bottom - gap - editor.Height), editor.Width, editor.Height));
    }

    internal static Rect AccountFeed(double right, double reservedTop, double top, double left, double gap, bool scrolling)
    {
        double available = Math.Max(0, right - left);
        double width = scrolling ? available : Math.Min(available, Math.Clamp(available * .40, 210, 312));
        double bottom = Math.Max(0, reservedTop - gap);
        return new Rect(right - width, Math.Min(top, bottom), width, Math.Max(0, bottom - top));
    }

    internal static Size HistorySize(double viewportWidth, double space)
    {
        // Allow for the native flyout border, vertical padding, header and gap.
        return new Size(Math.Clamp(viewportWidth - 40, 1, 316), Math.Clamp(space - 58, 60, 216));
    }
}
