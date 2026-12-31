using System.Globalization;
using Windows.Foundation;

namespace LauncherV.Danmaku;

internal readonly record struct DanmakuHistoryRow(DanmakuMessage Message, bool Continuation)
{
    // The archive and the live board share a newest-first cache. Only the flyout reverses it.
    internal static IEnumerable<DanmakuHistoryRow> FromCache(IReadOnlyList<DanmakuMessage> newestFirst)
    {
        DanmakuMessage? previous = null;
        for (int i = newestFirst.Count - 1; i >= 0; i--)
        {
            var current = newestFirst[i];
            yield return new(current, previous is not null && current.ContinuesHistoryOf(previous));
            previous = current;
        }
    }

    internal static bool AtBottom(double scrollableHeight, double offset) => scrollableHeight - offset <= 2;

    internal static IEnumerable<DanmakuMessage> WithArrivals(IReadOnlyList<DanmakuMessage> current,
        IReadOnlySet<string> beforeFetch, IReadOnlyList<DanmakuMessage> archive, bool partial = false)
    {
        // An in-flight history response can predate messages already delivered by the stream.
        var arrivals = partial ? current : current.Where(m => !beforeFetch.Contains(m.Id));
        return archive.Concat(arrivals).DistinctBy(m => m.Id)
            .OrderByDescending(m => DateTimeOffset.TryParse(m.CreatedAt, CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind, out var when) ? when : DateTimeOffset.MinValue);
    }
}

/// <summary>The toggle stays beside the account. Only the editor above it expands.</summary>
internal readonly record struct DanmakuDockLayout(Rect Button, Rect Editor)
{
    internal const double MaxEditorWidth = 560;
    internal const double HistoryInset = 6;
    internal const double HistoryFrame = 2 * (HistoryInset + 1);

    internal static double EditorWidth(Rect slot, double right, double viewportWidth, double minimum)
    {
        // Keep the commands at their native size. Only the text field stretches.
        double preferred = Math.Clamp(Math.Round(60 + .34 * viewportWidth), minimum, MaxEditorWidth);
        double available = right - slot.Left;
        double width = available >= minimum ? Math.Min(available, preferred) : preferred;
        return Math.Min(Math.Max(0, right - 8), width);
    }

    // Keep these native DIP dimensions in sync with MainWindow.ArrangeHomeDock.
    internal static Size ToggleSize(double width, double height)
    {
        double side = Math.Clamp(Math.Round(24 + width / 125 + height / 70), 34, 40);
        return new Size(width < 700 || height < 350 ? side : 80, side);
    }

    internal static DanmakuDockLayout BesideAccount(Rect slot, double right, Size editor, double gap, Size toggleSize)
    {
        // slot.Right is just left of the account, slot.Bottom is its vertical centre.
        // Older hosts may only leave a square slot. Drop the caption before the inset.
        double width = slot.Width >= toggleSize.Width ? toggleSize.Width : toggleSize.Height;
        double inset = Math.Clamp(slot.Width - width, 0, 5);
        Rect button = new(slot.Right - inset - width, slot.Bottom - toggleSize.Height / 2, width, toggleSize.Height);
        double left = right - editor.Width;
        // A skin can move the entire account group to the left. Do not open
        // a detached editor on the far side of the page over the launch controls.
        if (button.Left >= 0 && editor.Width > 0 && left >= button.Right) left = button.Left;
        double bottom = Math.Min(button.Top, slot.Bottom - 30);
        if (left < slot.Left - .5) bottom = Math.Min(bottom, slot.Top);
        return new(button, new Rect(left, Math.Max(0, bottom - gap - editor.Height), editor.Width, editor.Height));
    }

    internal bool UsesLeftColumn(double right) => Editor.Width > 0 && Editor.Right < right - .5;

    internal Rect FeedBesidePanel(Rect panel, double right, double reservedTop, double panelTop,
        double top, double left, double gap, bool scrolling)
    {
        // A side panel may leave only a sliver above it. Keep the whole card
        // column on the account side, clear of the ticket and the composer.
        if (UsesLeftColumn(right))
        {
            double limit = panel.Width > 0 && panel.Left - gap >= Button.Left + 210
                ? panel.Left - gap : Editor.Right;
            if (scrolling) return AccountFeed(limit, reservedTop, top, left, gap, true);
            double bottom = Math.Max(0, reservedTop - gap);
            double width = Math.Min(312, limit - Button.Left);
            return new Rect(Button.Left, Math.Min(top, bottom), width, Math.Max(0, bottom - top));
        }
        return AccountFeed(right, Math.Min(panelTop, reservedTop), top, left, gap, scrolling);
    }

    internal static Rect AccountFeed(double right, double reservedTop, double top, double left, double gap, bool scrolling)
    {
        double available = Math.Max(0, right - left);
        double width = scrolling ? available : Math.Min(available, Math.Clamp(available * .40, 210, 312));
        double bottom = Math.Max(0, reservedTop - gap);
        return new Rect(right - width, Math.Min(top, bottom), width, Math.Max(0, bottom - top));
    }

    internal static Size HistorySize(double editorWidth, double viewportHeight, double space)
    {
        // Both outer edges track the editor. Leave room above for the heading,
        // its retry command, the native flyout border and the gap to the dock.
        double height = Math.Min(Math.Round(viewportHeight * .48), 400);
        return new Size(Math.Max(0, editorWidth - HistoryFrame), Math.Clamp(space - 58, 0, height));
    }
}
