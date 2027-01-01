namespace LauncherVI;

// Cubic with time-linear X and flat ends gives the same smoothstep as PosterFrame.Ramp.
internal readonly record struct ReturnHint(double Shade, double Arrow)
{
    internal static SkinMotionSpec Fade => new(220, 165, 0, 0, 1, 1, 1f / 3, 0, 2f / 3, 1);
    internal static ReturnHint For(bool over, bool keyboard, bool contrast) => contrast
        ? new(0, 1) : over ? new(.80, .82) : new(0, keyboard ? 1 : .06);
}

// The moving boundary reaches the edge. The gap between letters stays inside
// the artwork, reserving space for the back chevron at either end.
internal readonly record struct PosterFrame(float Official, float Explore, float Left, float Right)
{
    internal static PosterFrame Dusk => new(1, 0, 0, 0);
    internal static PosterFrame Bay => new(0, 1, 0, 0);
    internal float Direction => Official - Explore;
    private float Hover => .0275f * (Left - Right);
    internal float Split => Math.Clamp(.5f + .5f * Direction + Hover, 0, 1);
    internal float Mark => .5f + .28f * Official - .255f * Explore + Hover;
    internal float LetterScale => .90f * (1 - .275f * Official - .315f * Explore);
    internal const float VOrigin = -322, IOrigin = 4, VRight = 291, ILeft = 25, Stroke = 10;
    internal static float Unit(float width, float body) => Math.Min(width / 1672, body / 879);
    internal static double ReturnWidth(double width) => Math.Max(44, width * .105);

    internal float DividerOpacity => 1 - Ramp(.975f, 1, MathF.Abs(Direction));
    internal float ArrowOpacity => Ramp(.90f, .995f, MathF.Abs(Direction));

    internal static float Ramp(float start, float end, float value)
    {
        float t = Math.Clamp((value - start) / (end - start), 0f, 1f);
        return t * t * (3 - 2 * t);
    }

    internal static PosterFrame Sample(PosterFrame from, PosterFrame to, float progress)
    {
        if (progress <= 0) return from;
        if (progress >= 1) return to;
        // Accelerate gently from rest, then leave a little more time to settle.
        float t = progress, remaining = 1 - t;
        float eased = from.Direction == 0 && to.Direction == 0
            ? 1 - remaining * remaining * remaining
            : t * t * (3 - 2 * t + 1.25f * remaining * remaining);
        return new(from.Official + (to.Official - from.Official) * eased,
            from.Explore + (to.Explore - from.Explore) * eased,
            from.Left + (to.Left - from.Left) * eased,
            from.Right + (to.Right - from.Right) * eased);
    }

    internal PosterFrame WithHover(PosterFrame from, PosterFrame target, float progress)
    {
        float t = Ramp(0, 1, progress);
        return this with
        {
            Left = from.Left + (target.Left - from.Left) * t,
            Right = from.Right + (target.Right - from.Right) * t
        };
    }

    internal int TravelTime(PosterFrame to)
    {
        if (this == to) return 0;
        if (Direction == 0 && to.Direction == 0) return to == default ? 155 : 180;
        int full = to.Direction == 0 ? 460 : 600;
        // A reversal near the beginning should not take another full transition.
        float distance = MathF.Abs(Direction - to.Direction);
        return (int)MathF.Round(full * (.33f + .67f * MathF.Sqrt(distance)));
    }
}
