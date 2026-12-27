namespace LauncherVI;

internal readonly record struct SkinLayoutBounds(double X, double Y, double Width, double Height)
{
    // Recompute from the original anchor on each arrange. A temporary resize must never
    // overwrite coordinates stored in a theme or in the user's layout preferences.
    internal static SkinLayoutBounds Fit(SkinLayoutNode node, double width, double height, double desiredWidth, double desiredHeight)
    {
        // The first WinUI measure may be unconstrained. Keep both the measured size and
        // anchor arithmetic finite even before the host has been arranged.
        static double Extent(double value) => double.IsNaN(value) ? 0 : Math.Clamp(value, 0, 65536);
        width = Extent(width);
        height = Extent(height);
        var m = node.Margin;
        var anchor = node.Anchor ?? "topLeft";
        // Treat a large margin as a preference when it would otherwise swallow the launch/stop group.
        double minWidth = node.Id == "home.launch" ? Math.Min(width, 192) : 0;
        double minHeight = node.Id == "home.launch" ? Math.Min(height, 44) : 0;
        double w = Math.Max(minWidth, width - m.Left - m.Right);
        double h = Math.Max(minHeight, height - m.Top - m.Bottom);
        double itemWidth = Math.Clamp(node.Width ?? (anchor == "stretch" ? w : Extent(desiredWidth)), minWidth, w);
        double itemHeight = Math.Clamp(node.Height ?? (anchor == "stretch" ? h : Extent(desiredHeight)), minHeight, h);
        double horizontal = anchor switch
        {
            "topCenter" or "center" or "bottomCenter" => .5,
            "topRight" or "centerRight" or "bottomRight" => 1,
            _ => 0
        };
        double vertical = anchor switch
        {
            "centerLeft" or "center" or "centerRight" => .5,
            "bottomLeft" or "bottomCenter" or "bottomRight" => 1,
            _ => 0
        };
        double x = Math.Clamp((w - itemWidth) * horizontal + node.X, 0, w - itemWidth);
        double y = Math.Clamp((h - itemHeight) * vertical + node.Y, 0, h - itemHeight);
        return new(Math.Min(width - itemWidth, m.Left + x), Math.Min(height - itemHeight, m.Top + y), itemWidth, itemHeight);
    }

    // Nested cells can be smaller than the action group, or clipped by their ancestors.
    // Resolve the cell against the full page so Start and Stop stay accessible.
    internal static SkinLayoutBounds FitLaunch(double width, double height, double x, double y, double w, double h) =>
        Fit(new SkinLayoutNode("Slot", "home.launch")
        {
            X = double.IsFinite(x) ? x : 0,
            Y = double.IsFinite(y) ? y : 0
        }, width, height, w, h);

    internal static T[] Order<T>(IEnumerable<T> items, Func<T, int?> ordinal)
    {
        // Explicit positions displace their original occupant. Unmentioned controls retain
        // their relative order. Navigation shortcuts continue to use their original page IDs.
        var indexed = items.Select((value, index) => (value, index, requested: ordinal(value))).ToArray();
        var result = indexed.Where(item => item.requested is null).Select(item => item.value).ToList();
        int next = 0;
        foreach (var item in indexed.Where(item => item.requested.HasValue).OrderBy(item => item.requested).ThenBy(item => item.index))
        {
            int index = Math.Min(result.Count, Math.Max(next, item.requested!.Value));
            result.Insert(index, item.value);
            next = index + 1;
        }
        return result.ToArray();
    }
}
