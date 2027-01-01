namespace LauncherVI;

// Use the same rounded edge for adjacent cards and their hit-test exclusions.
internal readonly record struct WidgetGeometry(double Scale)
{
    internal int Edge(double dip) => checked((int)Math.Round(dip * Scale));
    internal int Span(double start, double end) => Edge(end) - Edge(start);

    internal static bool Above(int siblingZ, int cardZ, bool later) =>
        siblingZ > cardZ || (siblingZ == cardZ && later);
}
