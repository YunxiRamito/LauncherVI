namespace LauncherVI;

internal readonly record struct SkinFrame(double X, double Y, double Width, double Height)
{
    internal double Right => X + Width;
    internal double Bottom => Y + Height;
    internal bool Usable => Width >= 1 && Height >= 1 && double.IsFinite(X) && double.IsFinite(Y)
        && double.IsFinite(Right) && double.IsFinite(Bottom);
    internal bool Contains(double x, double y) => x >= X && y >= Y && x <= Right && y <= Bottom;
    internal bool Covers(SkinFrame other) => other.X >= X - .25 && other.Y >= Y - .25 &&
        other.Right <= Right + .25 && other.Bottom <= Bottom + .25;
    internal bool Overlaps(SkinFrame other) => X < other.Right - .25 && Right > other.X + .25 &&
        Y < other.Bottom - .25 && Bottom > other.Y + .25;
    internal SkinFrame Intersect(SkinFrame other) => new(Math.Max(X, other.X), Math.Max(Y, other.Y),
        Math.Min(Right, other.Right) - Math.Max(X, other.X), Math.Min(Bottom, other.Bottom) - Math.Max(Y, other.Y));
}

internal readonly record struct SkinEditorPlacement(SkinFrame Frame, SkinEditorOffset Offset,
    double? VerticalGuide = null, double? HorizontalGuide = null);

internal static class SkinEditorGeometry
{
    // A 32-DIP target must not turn into a tiny touch target. An already smaller
    // native label remains at its authored size or larger.
    internal static double MinimumScale(SkinFrame source) =>
        Math.Clamp(32 / Math.Min(source.Width, source.Height), .6, 1);

    internal static bool Project(SkinFrame source, SkinFrame area, SkinEditorOffset saved,
        IReadOnlyList<SkinFrame> obstacles, out SkinEditorPlacement result) =>
        Place(source, area, source.X + saved.X * area.Width, source.Y + saved.Y * area.Height,
            saved.Scale, obstacles, snap: false, out result);

    // Input is in the page's logical coordinates. The stored difference is never
    // rewritten when a transient size or a newly visible sibling forces a clamp.
    internal static bool Place(SkinFrame source, SkinFrame area, double x, double y, double scale,
        IReadOnlyList<SkinFrame> obstacles, bool snap, out SkinEditorPlacement result, SkinFrame? viewport = null)
    {
        result = default;
        if (!area.Usable || !source.Usable || !double.IsFinite(x) || !double.IsFinite(y) ||
            !double.IsFinite(scale) || !area.Covers(source)) return false;
        var extent = area;
        if (viewport is { } clip) area = area.Intersect(clip);
        if (!area.Usable) return false;
        double max = Math.Min(2, Math.Min(area.Width / source.Width, area.Height / source.Height));
        double min = MinimumScale(source);
        if (max < min - .00001) return false;
        scale = Math.Clamp(scale, min, Math.Max(min, max));
        double w = source.Width * scale, h = source.Height * scale;
        x = Math.Clamp(x, area.X, Math.Max(area.X, area.Right - w));
        y = Math.Clamp(y, area.Y, Math.Max(area.Y, area.Bottom - h));
        double? vx = null, hy = null;
        if (snap)
        {
            (x, vx) = Snap(x, w, area.X, area.Width, obstacles, horizontal: true);
            (y, hy) = Snap(y, h, area.Y, area.Height, obstacles, horizontal: false);
        }
        var frame = new SkinFrame(x, y, w, h);
        if (!area.Covers(frame)) return false;
        // Refuse to hide any sibling. Snap to the nearest free edge if the
        // pointer grazes it; never teleport across an occupied group of controls.
        double best = double.PositiveInfinity;
        SkinFrame? alternative = null;
        bool collision = false;
        foreach (var other in obstacles)
        {
            if (!frame.Overlaps(other)) continue;
            collision = true;
            TryEdge(frame with { X = other.X - w });
            TryEdge(frame with { X = other.Right });
            TryEdge(frame with { Y = other.Y - h });
            TryEdge(frame with { Y = other.Bottom });
        }
        void TryEdge(SkinFrame candidate)
        {
            double distance = Math.Abs(candidate.X - x) + Math.Abs(candidate.Y - y);
            if (distance > 12 || distance >= best || !area.Covers(candidate)) return;
            foreach (var peer in obstacles)
                if (candidate.Overlaps(peer)) return;
            alternative = candidate;
            best = distance;
        }
        if (collision)
        {
            if (alternative is null) return false;
            frame = alternative.Value;
            if (frame.X != x) vx = null;
            if (frame.Y != y) hy = null;
        }
        double Unit(double difference, double length) => Math.Abs(difference) < .01 ? 0 : difference / length;
        var offset = new SkinEditorOffset(Unit(frame.X - source.X, extent.Width),
            Unit(frame.Y - source.Y, extent.Height), scale);
        result = new SkinEditorPlacement(frame, offset, vx, hy);
        return offset.Valid;
    }

    // Resolve the whole page at once. Swapped slots must not block each other at
    // their old coordinates. A control with no saved adjustment keeps its space.
    internal static Dictionary<string, SkinEditorPlacement> Resolve(
        IReadOnlyList<(string Slot, SkinFrame Source, SkinFrame Area, SkinEditorOffset Offset)> slots,
        IReadOnlyList<SkinFrame>? reserved = null, IReadOnlyDictionary<string, SkinFrame>? clips = null)
    {
        var resolved = new Dictionary<string, SkinEditorPlacement>(StringComparer.Ordinal);
        SkinFrame Visible(string id, SkinFrame frame) =>
            clips != null && clips.TryGetValue(id, out var clip) ? frame.Intersect(clip) : frame;
        foreach (var slot in slots)
        {
            if (slot.Offset == SkinEditorOffset.Identity ||
                !Project(slot.Source, slot.Area, slot.Offset, [], out var placed)) continue;
            var visible = Visible(slot.Slot, placed.Frame);
            if (visible.Usable && reserved != null && reserved.Any(visible.Overlaps)) continue;
            resolved[slot.Slot] = placed;
        }
        bool changed;
        do
        {
            changed = false;
            for (int i = 0; i < slots.Count; i++)
            {
                string key = slots[i].Slot;
                if (!resolved.TryGetValue(key, out var placed)) continue;
                for (int j = 0; j < slots.Count; j++)
                {
                    if (i == j) continue;
                    var other = slots[j];
                    bool moving = resolved.TryGetValue(other.Slot, out var peer);
                    if (moving && j > i) continue;
                    var first = Visible(key, placed.Frame);
                    var second = Visible(other.Slot, moving ? peer.Frame : other.Source);
                    if (!first.Usable || !second.Usable || !first.Overlaps(second)) continue;
                    resolved.Remove(key);
                    changed = true;
                    break;
                }
            }
        } while (changed);
        return resolved;
    }

    private static (double Position, double? Guide) Snap(double position, double size, double start, double length,
        IReadOnlyList<SkinFrame> peers, bool horizontal)
    {
        double best = 6.01, target = position;
        double? guide = null;
        void Consider(double edge, double anchor)
        {
            double candidate = edge - anchor;
            double distance = Math.Abs(position - candidate);
            if (distance >= best || candidate < start || candidate + size > start + length) return;
            target = candidate;
            guide = edge;
            best = distance;
        }
        Consider(start, 0);
        Consider(start + length / 2, size / 2);
        Consider(start + length, size);
        foreach (var peer in peers)
        {
            var at = horizontal ? peer.X : peer.Y;
            var extent = horizontal ? peer.Width : peer.Height;
            Consider(at, 0);
            Consider(at + extent / 2, size / 2);
            Consider(at + extent, size);
            Consider(at, size);
            Consider(at + extent, 0);
        }
        return (target, guide);
    }
}
