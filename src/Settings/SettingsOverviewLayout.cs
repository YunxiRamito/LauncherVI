namespace LauncherVI;

// Use the available scroll viewport in effective pixels. Roll over to another
// row before reducing the space for a category's icon and two lines of text.
internal readonly record struct SettingsOverviewLayout(int Columns, int Rows, double RowGap, double TileMinHeight)
{
    internal bool IconBesideText => Columns <= 3;

    internal static SettingsOverviewLayout Measure(double width, double height, int count, double scale)
    {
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
        int rows = (count + columns - 1) / columns;
        bool horizontal = columns <= 3;
        double gap = horizontal ? 4 : height < 460 ? 8 : 12;
        double minHeight = horizontal ? 56 : 108;
        // Fit whole rows at the upper and lower scroll limits. Text can still
        // expand an Auto row if a translation or larger text needs more lines.
        double gapPixels = Math.Ceiling(gap * scale);
        double pixels = Math.Floor(height * scale);
        int visibleRows = Math.Clamp((int)((pixels + gapPixels) / (Math.Ceiling(minHeight * scale) + gapPixels)),
            1, Math.Max(1, rows));
        double rowHeight = Math.Floor((pixels - gapPixels * (visibleRows - 1)) / visibleRows) / scale;
        return new(columns, rows, gap, Math.Clamp(rowHeight, minHeight, horizontal ? 84 : 160));
    }

    // With a partial last row, Down reaches the nearest item in that row.
    // A second Down stays in the same column.
    internal int Below(int index, int count) =>
        index < 0 ? 0 : index / Columns >= Rows - 1 ? index : Math.Min(index + Columns, count - 1);
}
