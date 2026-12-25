namespace LauncherVI;

internal static class RepositoryColors
{
    internal const string Display = "ms-appx:///Resources/fonts/RussoOne-Regular.ttf#Russo One, Arial Black, Segoe UI";
    internal const string Han = "ms-appx:///Resources/fonts/SmileySans-Oblique.ttf#Smiley Sans, Microsoft YaHei UI, Segoe UI";

    private const string Serif = "ms-appx:///Resources/fonts/DMSerifDisplay-Regular.ttf#DM Serif Display, Georgia";
    private const string Speed = "ms-appx:///Resources/fonts/RacingSansOne-Regular.ttf#Racing Sans One, Segoe UI";
    private const string Narrow = "ms-appx:///Resources/fonts/BarlowCondensed-ExtraBold.ttf#Barlow Condensed, Segoe UI";
    private const string Wide = "ms-appx:///Resources/fonts/Audiowide-Regular.ttf#Audiowide, Segoe UI";

    // Only sampled swatches and locally composed art direction ship with the app.
    // Match the entire project id. Two owners can publish identically named forks.
    internal enum Coast { Causeway, Keys, Harbor, Night, Boulevard, Ridge }

    internal sealed record Identity(string Name, uint Sky, uint Light, uint Glow,
        string Typeface = Display, int Tracking = -24, int Slant = 0, int Sun = 0,
        Coast Scene = Coast.Causeway, int Elevation = 0, double DiscSize = 1);

    private static readonly Dictionary<string, Identity> Identities = new(StringComparer.OrdinalIgnoreCase)
    {
        ["gamingwithhomie/larp"] = new("LarpCity", 0x774052, 0xD8C283, 0xFFA668, Serif, -35, -7, -62, Coast.Boulevard, 42, 1.14),
        ["TrustNo1/Darner"] = new("Darner", 0x03190B, 0x63D635, 0xCCF987, Speed, -18, -2, 12, Coast.Keys, -28, 0.79),
        ["iceboerg00/larp-amd"] = new("LARP AMD", 0x245856, 0x94AF5C, 0xFFE298, Narrow, 12, -6, 64, Coast.Ridge, -51, 0.84),
        ["Decbuan/Larp-D"] = new("Larp-D", 0x2D426D, 0x6ED1C7, 0x8EF9E4, Speed, -24, -3, -30, Coast.Harbor, 10, 1.08),
        ["skuza-oss/vodka"] = new("VODKA", 0x202D2E, 0xB2845F, 0xFFC172, Display, -32, 0, 48, Coast.Causeway, 0, 1),
        ["kodachromez/nerr-kodachrome"] = new("Larp-nerr", 0x000099, 0x7089EE, 0xFF9184, Serif, -19, -6, 22, Coast.Night, -59, 0.65),
        ["cgz12345/larp-nomesh-patch"] = new("NoMesh", 0x5A394C, 0xB29164, 0xFFD279, Wide, -35, 0, -44, Coast.Boulevard, -45, 0.86),
        ["naixue2233/yukibare"] = new("Yukibare", 0x373D85, 0x8EAEE2, 0xF3CFFF, Han, 16, 0, -5, Coast.Night, -64, 0.76),
        ["VGLALALA/vodka-rdna"] = new("VODKA RDNA", 0x0F63A8, 0x42BEDE, 0x90FDF5, Wide, -34, -8, 70, Coast.Harbor, -39, 0.74),
        ["ByBogdy/victory-bogdy"] = new("VIctory Bogdy", 0x601D45, 0xD61512, 0xFF995F, Narrow, 6, -12, 40, Coast.Causeway, 50, 1.14),
        ["larp-more-better/larp-more-better"] = new("LMB", 0x553565, 0x996600, 0xFFBD52, Speed, -20, -4, -14, Coast.Harbor, 50, 1.15),
        ["gimzzy/GimzzyLarp"] = new("GimzzyLarp", 0x344532, 0xFFF300, 0xFFC06A, Han, 0, 0, 12, Coast.Keys, -14, 1.07),
        ["RedLightDOWN/VIvidia"] = new("VIvidia", 0x512C77, 0xB766DA, 0xFAB462, Serif, -29, -4, 30, Coast.Night, -2, 1),
        ["DKSus17/Suspect"] = new("SUSPECT", 0x28313F, 0x8F949C, 0xD6E5F1, Narrow, 46, 0, 60, Coast.Ridge, -28, 0.7),
        ["MishuMocha/LarpSandwich"] = new("LarpSandwich", 0x784472, 0xE0949C, 0xFFCE92, Speed, -31, 0, -42, Coast.Boulevard, 8, 0.97),
        ["EternalEXE/coroq"] = new("coroq", 0x613652, 0xD07A3D, 0xFFE486, Wide, -23, -5, -18, Coast.Keys, -5, 0.87)
    };

    // Use the repository face for Latin display text. Pair it with a readable
    // local CJK face in the same style. Body copy stays in the system UI font.
    internal static (string Family, int Spacing, bool Bold) Heading(Identity? identity, string language)
    {
        if (identity is null) return (Han, 0, false);
        if (language == "en") return (identity.Typeface, Math.Max(identity.Tracking, -10), false);
        if (language == "ja")
            return (identity.Typeface == Serif ? "Yu Mincho, Yu Gothic UI" : "Yu Gothic UI, Meiryo UI",
                identity.Tracking / 2, true);
        return identity.Typeface switch
        {
            Serif => ("STZhongsong, SimSun, Microsoft JhengHei UI, Microsoft YaHei UI", 38, true),
            Narrow => (Han, 48, false),
            Speed => (Han, 8, false),
            Han => (Han, 28, false),
            Wide => ("Microsoft JhengHei UI, Microsoft YaHei UI, Segoe UI", 44, true),
            _ => ("Microsoft YaHei UI, Microsoft JhengHei UI, Segoe UI", 2, true)
        };
    }

    internal static Identity? Style(string repository) => Identities.GetValueOrDefault(repository);
    internal static string Label(string repository) => Style(repository)?.Name ?? repository[(repository.LastIndexOf('/') + 1)..];

    internal static (uint Sky, uint Light, uint Glow) For(string repository)
    {
        if (Style(repository) is { } identity) return (identity.Sky, identity.Light, identity.Glow);
        if (repository.Length == 0) return (0x453A80, 0xEF659C, 0xFFAC70);
        uint seed = 17;
        foreach (char ch in repository)
            seed = unchecked(seed * 31 + char.ToUpperInvariant(ch));
        return (Hue(seed % 360, 52, 136), Hue((seed % 360 + 32) % 360, 108, 239),
            Hue((seed % 360 + 74) % 360, 174, 255));
    }

    internal static Windows.UI.Color Rgb(uint rgb) =>
        Windows.UI.Color.FromArgb(255, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);

    internal static Windows.UI.Color Highlight(string repository, bool dark)
    {
        var (sky, light, glow) = For(repository);
        var accent = LauncherPalette.Mix(Rgb(light), Rgb(glow), .32);
        return dark ? LauncherPalette.Mix(accent, Microsoft.UI.Colors.White, .28)
            : LauncherPalette.Mix(accent, LauncherPalette.Mix(Rgb(sky), Microsoft.UI.Colors.Black, .48), .73);
    }

    private static uint Hue(uint angle, uint low, uint high)
    {
        uint up = low + (high - low) * (angle % 60) / 60;
        uint down = high + low - up;
        var (r, g, b) = (angle / 60) switch
        {
            0 => (high, up, low), 1 => (down, high, low), 2 => (low, high, up),
            3 => (low, down, high), 4 => (up, low, high), _ => (high, low, down)
        };
        return r << 16 | g << 8 | b;
    }
}
