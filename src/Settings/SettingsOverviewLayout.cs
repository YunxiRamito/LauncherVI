namespace LauncherVI;

// Use the available scroll viewport in effective pixels. Roll over to another
// row before reducing the space for a category's icon and two lines of text.
internal readonly record struct SettingsOverviewLayout(int Columns, int Rows, double RowGap, double TileMinHeight)
{
    internal bool IconBesideText => Columns <= 3;
    internal const double TileWidthLimit = 808, ListWidthLimit = 608;
    internal const double AlbumWidthLimit = 824;
    internal const double ScrollBarWidth = 16;

    // Leave enough space for the field and its complete description, even when
    // the shell has already reserved a separate navigation column.
    internal static (double Width, double Height) CategoryStrip(string? preset, double width) => preset switch
    {
        "sidebar" when width >= 768 => (Math.Clamp(width * .265, 212, 264), 0),
        "sidebar" or "tabs" => (0, 52),
        _ => (0, 0)
    };

    // Search, results and categories share the first column. A real scrollbar
    // occupies part of the right gutter even when hidden, keeping that column stable.
    internal static (double Left, double Width, double Right) Frame(double width, bool inlineBack, string preset)
    {
        width = Math.Max(0, width);
        double gutter = Math.Min(width / 4, Math.Clamp(width * .04, ScrollBarWidth + 4, 28));
        double start = inlineBack ? Math.Min(width, Math.Max(62, gutter)) : gutter;
        if (preset == "list")
        {
            start = Math.Max(start, Math.Min(width / 4, Math.Clamp(width * .085, 18, 96)));
            double available = Math.Max(0, width - start - gutter);
            double content = Math.Min(ListWidthLimit, available);
            return (start, content, Math.Max(0, width - start - content - ScrollBarWidth));
        }
        double length = Math.Clamp(width - start - gutter, 0, preset == "album" ? AlbumWidthLimit : TileWidthLimit);
        double left = Math.Max(start, (width - length) / 2);
        return (left, length, Math.Max(0, width - left - length - ScrollBarWidth));
    }

    internal static SettingsOverviewLayout Measure(double width, double height, int count, double scale, string preset = "native")
    {
        if (preset == "album")
        {
            // Leave room around each illustration and allow translations to expand Auto rows.
            int across = width >= 784 ? 5 : width >= 608 ? 4 : width >= 450 ? 3 : width >= 294 ? 2 : 1;
            return FitRows(across, count, height, scale, across >= 4 ? 16 : 12, 122, 152)
                with { CenterLastRow = true };
        }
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

    internal static (double Maximum, double Page, double Value) ScrollRange(double viewport, double overflow, double offset) =>
        viewport > 0 && overflow > 0 ? (overflow, viewport, Math.Clamp(offset, 0, overflow)) : default;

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

    // Two equal tracks per album card let the final row start half a card in.
    private bool CenterLastRow { get; init; }
    internal int TrackSpan => CenterLastRow ? 2 : 1;
    private int Inset(int count) => CenterLastRow ? (Columns - count % Columns) % Columns : 0;
    internal int Track(int index, int count) =>
        index % Columns * TrackSpan + (index / Columns == Rows - 1 ? Inset(count) : 0);

    internal int Below(int index, int count)
    {
        if (index < 0) return 0;
        int row = index / Columns;
        if (row >= Rows - 1) return index;
        if (row < Rows - 2) return index + Columns;
        return Math.Clamp(index + Columns - Inset(count) / 2, (row + 1) * Columns, count - 1);
    }

    internal int Above(int index, int count) =>
        index - Columns + (index / Columns == Rows - 1 ? Inset(count) / 2 : 0);
}
