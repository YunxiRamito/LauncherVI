namespace LauncherVI;

// All distances are in the stationary pane's DIPs. The arc lives entirely
// inside the form's left gutter, including its outermost focus indicator.
internal readonly record struct SettingsDialLayout(double CellWidth, double Bend, double Pitch, int Sides)
{
    // Keep the tick marks clear of the centred icon and the window edge.
    internal static double RevealWidth(double gutter) => Math.Min(24, Math.Max(0, gutter));

    // Use the existing margin first. On wide windows no form layout changes.
    internal double ExtraGutter(double inset) => Math.Max(0, Width + 8 - inset);

    // A ScrollViewer can snap its content independently. Keep both its starting
    // position and each step on the physical pixel grid, including Viewbox zoom.
    internal static double PixelCorrection(double width, double originPixels, double pixelsPerDip) =>
        pixelsPerDip > 0 ? (Math.Ceiling(originPixels) - originPixels +
            Math.Round(width * pixelsPerDip)) / pixelsPerDip - width : 0;

    internal double Leading => Math.Max(4, 29 - Bend);
    internal double Width => Leading + CellWidth + Bend + 2;
    internal double Height => (2 * Sides + 1) * Pitch;

    internal static SettingsDialLayout Measure(double width, double height, bool longLabels = false)
    {
        double available = Math.Max(1, height - 20);
        int sides = available >= 7 * 68 ? 3 : available >= 5 * 66 ? 2 : 1;
        double pitch = Math.Min(90, Math.Floor(available / (2 * sides + 1)));
        double bend = Math.Clamp(Math.Round((width - 580) * .042), 10, 26);
        double cell = width < 700 ? (longLabels ? 92 : 62) : (longLabels ? 104 : 76);
        return new(cell, bend, Math.Max(1, pitch), sides);
    }

    // Keep text upright and a constant vertical pitch so the same drag distance
    // always advances one category, even at either end of the shallow arc.
    internal double Inset(double distance) => Bend * Math.Max(0, 1 - distance * distance / (Sides * Sides));

    internal (double X, double Y) Position(double distance)
        => (Leading + CellWidth / 2 + Inset(distance), Height / 2 + distance * Pitch);

    // Four ticks per category. Feed the same fractional turn as the buttons,
    // including the half-step where the centre slot changes owner.
    internal int TickRadius => (Sides + 1) * 4;
    internal const double LabelGap = 1;
    internal (double X, double Y, double Length, double Alpha) Tick(
        int slot, double fraction, double labelHeight, double nextLabelHeight)
    {
        double distance = slot / 4d - fraction;
        double edge = Math.Clamp((Sides + .5 - Math.Abs(distance)) * 2, 0, 1);
        bool major = slot % 4 == 0;
        double focus = major ? Math.Max(0, 1 - Math.Abs(distance)) : 0;
        // The icon sits above the centre of its captioned button. Interpolate
        // between actual icon centres when one of the labels wraps.
        double part = (slot & 3) / 4d;
        double lift = (LabelGap + labelHeight + part * (nextLabelHeight - labelHeight)) / 2;
        double right = Leading - 2 + Inset(distance);
        double length = Math.Min(right, major ? 6 + 5 * focus : 3);
        return (right - length, Height / 2 + distance * Pitch - lift, length,
            edge * (major ? .52 + .34 * focus : .34));
    }

    internal static int Snap(double distance) => (int)Math.Round(distance, MidpointRounding.AwayFromZero);

    internal static int Wrap(int position, int count) => ((position % count) + count) % count;

    internal static double Distance(double delta, int count) =>
        delta - Math.Round(delta / count) * count;

    internal static int WheelSteps(ref int remainder, int delta)
    {
        if (Math.Sign(remainder) != Math.Sign(delta)) remainder = 0;
        remainder += delta;
        int steps = remainder / 120;
        remainder %= 120;
        return -steps;
    }
}
