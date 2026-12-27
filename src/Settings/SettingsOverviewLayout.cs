namespace LauncherVI;

// Use the available scroll viewport in effective pixels. Roll over to another
// row before reducing the space for a category's icon and two lines of text.
internal readonly record struct SettingsOverviewLayout(int Columns, int Rows, double RowGap, double TileMinHeight)
{
    internal bool IconBesideText => Columns <= 3;
    internal const double TileWidthLimit = 808, ListWidthLimit = 608;

    // The search row (including More), search results and scroll viewer use the same
    // frame. A back button on a very short page gets its own gutter, outside the frame.
    internal static (double Left, double Width, double Right) Frame(double width, bool inlineBack, string preset)
    {
        width = Math.Max(0, width);
        double gutter = Math.Min(width / 4, Math.Clamp(width * .04, 12, 28));
        double start = inlineBack ? Math.Min(width, Math.Max(62, gutter)) : gutter;
        if (preset == "list")
        {
            start = Math.Max(start, Math.Min(width / 4, Math.Clamp(width * .085, 18, 96)));
            double available = Math.Max(0, width - start - gutter);
            double content = Math.Min(ListWidthLimit, available);
            return (start, content, Math.Max(0, width - start - content));
        }
        double length = Math.Clamp(width - start - gutter, 0, TileWidthLimit);
        double left = Math.Max(start, (width - length) / 2);
        return (left, length, Math.Max(0, width - left - length));
    }

    internal static SettingsOverviewLayout Measure(double width, double height, int count, double scale, string preset = "native")
    {
        if (preset is "tiles" or "list")
        {
            bool tiles = preset == "tiles";
            // Two equal 240 DIP keys and a 12 DIP gutter. Extra title/description
            // lines are measured by Auto rows, never by shrinking or clipping text.
            int across = tiles && width >= 492 ? 2 : 1;
            return FitRows(across, count, height, scale, tiles ? 6 : 0, tiles ? 56 : 49, tiles ? 62 : 54);
        }
        int columns = width switch
        {
            // Five 168 DIP tiles and four 12 DIP gaps keep all 14 entries in
            // three rows in a 1440 x 810 window at 150% display scaling.
            >= 888 => 5,
            >= 770 => 4,
            >= 660 => 3,
            >= 400 => 2,
            _ => 1
        };
        bool horizontal = columns <= 3;
        double gap = horizontal ? 4 : height < 460 ? 8 : 12;
        return FitRows(columns, count, height, scale, gap, horizontal ? 56 : 108, horizontal ? 84 : 160);
    }

    internal static (double Top, double Height) ScrollHint(double viewport, double overflow, double offset)
    {
        if (viewport <= 0 || overflow < 1) return default;
        double height = Math.Min(viewport, Math.Max(18, viewport * viewport / (viewport + overflow)));
        return ((viewport - height) * Math.Clamp(offset / overflow, 0, 1), height);
    }

    private static SettingsOverviewLayout FitRows(int columns, int count, double height, double scale,
        double gap, double minHeight, double maxHeight)
    {
        int rows = (count + columns - 1) / columns;
        // Fit whole rows at the upper and lower scroll limits. Text can still
        // expand an Auto row if a translation or larger text needs more lines.
        double gapPixels = Math.Ceiling(gap * scale);
        double pixels = Math.Floor(height * scale);
        int visibleRows = Math.Clamp((int)((pixels + gapPixels) / (Math.Ceiling(minHeight * scale) + gapPixels)),
            1, Math.Max(1, rows));
        double rowHeight = Math.Floor((pixels - gapPixels * (visibleRows - 1)) / visibleRows) / scale;
        return new(columns, rows, gap, Math.Clamp(rowHeight, minHeight, maxHeight));
    }

    // With a partial last row, Down reaches the nearest item in that row.
    // A second Down stays in the same column.
    internal int Below(int index, int count) =>
        index < 0 ? 0 : index / Columns >= Rows - 1 ? index : Math.Min(index + Columns, count - 1);
}
