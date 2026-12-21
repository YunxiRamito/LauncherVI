namespace LauncherVI.Engine;

// VODKA 0.9 launcher/src/controls.ts. Aspect is derived from the output size,
// never a separate launch argument or stored preference.
internal static class VodkaAspectRatio
{
    private static readonly (int X, int Y)[] Ratios = [(16, 9), (16, 10), (21, 9), (32, 9), (3, 2), (4, 3)];
    internal static readonly string[] Groups = Ratios.Select(r => $"{r.X}:{r.Y}").ToArray();

    // Manual-only sizes must not change the engine's automatic resolution.
    private static readonly (int W, int H)[] AutoSizes =
    [
        (3840, 2400), (3840, 2160), (3440, 1440), (2560, 1600), (2560, 1440), (1920, 1200),
        (1920, 1080), (1680, 1050), (1664, 936), (1280, 800), (1280, 720),
    ];

    private static (int W, int H) Parse(string size)
    {
        int x = size.IndexOf('x');
        return x > 0 && int.TryParse(size.AsSpan(0, x), out int w)
            && int.TryParse(size.AsSpan(x + 1), out int h) ? (w, h) : default;
    }

    internal static string Group(string size)
    {
        var (w, h) = Parse(size);
        if (w <= 0 || h <= 0) return "default";
        for (int i = 0; i < Ratios.Length; i++)
        {
            long a = (long)w * Ratios[i].Y, b = (long)h * Ratios[i].X;
            // The 3% tolerance includes e.g. 3440x1440 and 3840x1600 under 21:9.
            if (Math.Max(a, b) * 100 <= Math.Min(a, b) * 103)
                return Groups[i];
        }
        return "default";
    }

    private static int AutoHeight(int width, int height, bool seriesX, bool ultrawide)
    {
        if (width <= 0 || height <= 0) return seriesX ? 2160 : 1080;
        if (ultrawide && width is >= 640 and <= 7680 && height is >= 360 and <= 4320)
            return height;
        int cap = seriesX ? 3840 * 2400 : 2560 * 1440;
        int? largest = null;
        foreach (var (w, h) in AutoSizes)
        {
            if (w > width || h > height || w * h > cap) continue;
            if (w * height == h * width) return h;
            largest ??= h;
        }
        return largest ?? 720;
    }

    internal static string Select(string aspect, string current, IEnumerable<string> sizes,
        int width, int height, bool seriesX, bool ultrawide)
    {
        if (aspect == "default") return "default";
        if (Group(current) == aspect) return current;
        int limit = current == "default" ? AutoHeight(width, height, seriesX, ultrawide) : Parse(current).H;
        string fallback = current;
        foreach (string size in sizes)
        {
            if (Group(size) != aspect) continue;
            var (w, h) = Parse(size);
            if (h <= limit && (width <= 0 || w <= width) && (height <= 0 || h <= height))
                return size;
            fallback = size;
        }
        return fallback;
    }
}
