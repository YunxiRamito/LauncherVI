using Microsoft.UI;
using Windows.UI;

namespace LauncherVI;

// Native projection of .danmaku-rank in the site's assets/danmaku.css. Keep the
// IDs, gradient stops and sponsor color variants aligned with that stylesheet.
internal static class LauncherRankBadgeStyles
{
    internal sealed record Foil(Color Text, Color Stroke, Color Base, uint[] Stops,
        Color Grain, Color Top, Color Bottom, Color TextShadow);

    private static readonly float[] CommonOffsets = [0, .12f, .24f, .30f, .38f, .50f, .62f, .70f, .84f, 1];
    private static readonly float[] ViceCityOffsets = [0, .23f, .39f, .46f, .58f, .76f, 1];

    private static readonly IReadOnlyDictionary<string, Foil> ByRank = new Dictionary<string, Foil>(StringComparer.Ordinal)
    {
        ["owner"] = Style(0xFFF7F3, 0xD98985, 0x801E32,
            [0x4C101E, 0x77182E, 0x9E263F, 0xAB4B48, 0x8E1B32, 0x651424, 0xA22640, 0xA94C48, 0x78172B, 0x9A2943],
            0x12FFBFB5, 0x94FFAA9E, 0xB82D000D, 0xAD2D000D),
        ["admin"] = Style(0x10243A, 0xD4E6F2, 0x9FC5E2,
            [0x6F98BD, 0x86B1D8, 0xC7DEEF, 0xEAF5FB, 0xA9CBE5, 0x7398BC, 0x9FC5E2, 0xD9EBF6, 0x6B91B8, 0xA6C8E2],
            0x1FFFFFFF, 0xD1FFFFFF, 0x3D1B3750, 0x94FFFFFF),
        ["moderator"] = Style(0x2A1B38, 0xE5D6EF, 0xB8A0CA,
            [0x9B82AE, 0xB39CC3, 0xD6C5E1, 0xF4EEF8, 0xB8A0CA, 0xA28AB5, 0xDECEE8, 0xF0E8F5, 0x9A80AF, 0xC8B5D7],
            0x21FFFFFF, 0xD6FFFFFF, 0x383B244D, 0x9EFFFFFF),
        ["sponsor"] = Style(0x2B1A00, 0xF7E3A1, 0xD9A93B,
            [0xB9852D, 0xC9942C, 0xF6DD8A, 0xFFF4C4, 0xD9A93B, 0xBB8831, 0xF3D47A, 0xFFE9A6, 0xB07D12, 0xE8BD55],
            0x1AFFF8CD, 0xB8FFF1C0, 0x994A2A00, 0x66FFF8CD),
        ["star-scout"] = Style(0xFFF0FF, 0xE9A6FF, 0x702B9D,
            [0x3F145F, 0x63228B, 0xB65BE0, 0xF0B6FF, 0x7E30AD, 0x4B176D, 0xCF73EE, 0xF6C9FF, 0x5C1D83, 0xA948CA],
            0x14FFFFFF, 0xC7FFE5FF, 0xA82D0842, 0xA82D0842),
        ["vice-city"] = Style(0x74334B, 0xF3D17F, 0xF4A1C0,
            [0xDC7699, 0xF4A1C0, 0xFFE7A0, 0xFFF4D1, 0xE994B1, 0xF6C86F, 0xDA7899],
            0x33FFF8E6, 0xDBFFFFFF, 0x3864233B, 0x73FFFFFF),
        // AI 纪委：深蓝底 + 麦金渐变（弹幕里的鲸鲸）。玩家不能自选这枚称号
        // （LauncherPreferenceLabels.IsTitle("ai") 仍然是 false），只有插件按 rankId 借。
        ["ai"] = Style(0xFFF1C7, 0xD9AD65, 0x213993,
            [0x131F59, 0x243D9B, 0x3955BF, 0x5E472A, 0x2D468E, 0x192E76, 0x364FBA, 0x694F32, 0x243D9B, 0x182A70],
            0x24FFCD74, 0xA3FFE092, 0xA3040D37, 0xA3040D37),
    };

    private static readonly Foil SponsorTeal = Style(0x103B38, 0x8EE9DF, 0x39C5BB,
        [0x238E88, 0x39C5BB, 0x8EE9DF, 0xC4F7F0, 0x55D3C9, 0x21847F, 0x71DFD5, 0xB5F1EA, 0x207A76, 0x5FD6CD],
        0x1AFFFFFF, 0xC7FFFFFF, 0x8F05413D, 0x7AD7FFFA);
    private static readonly Foil SponsorRed = Style(0x3A101C, 0xF2C879, 0xC83E5B,
        [0x64162C, 0x9D263F, 0xD34B61, 0xF0BD78, 0xC83E5B, 0x78203A, 0xE27A70, 0xF3CE85, 0x7D1C37, 0xCF4C60],
        0x2EFFE5B2, 0xC7FFEABE, 0xB3360816, 0x80FFE6BE);

    private static Foil Metallic(uint background, uint foil, uint text) =>
        Style(text, foil, background,
            [background, background, foil, 0xFFF5CE, background, background, background, foil, background, background],
            0x33FFF8E6, 0xDBFFFFFF, 0x3810243A, 0x73FFFFFF);

    private static readonly Foil Creator = Metallic(0x66CCFF, 0xF4CB7D, 0x07344D);

    internal static Foil? Get(string rank, string? color) => LauncherRankStyles.Find(rank) is { } custom
        ? Metallic(custom.Base, custom.Foil, custom.Text)
        : rank == "creator" ? Creator : rank != "sponsor" ? ByRank.GetValueOrDefault(rank) : color switch
    {
        "hatsune-green" => SponsorTeal,
        "kotori-red" => SponsorRed,
        "tianyi-blue" => TintedSponsor(0x66CCFF),
        "default" => TintedSponsor(0x756690), "mint" => TintedSponsor(0x4FA980), "sky" => TintedSponsor(0x548FC6),
        "rose" => TintedSponsor(0xAE6CB5), "lemon" => TintedSponsor(0xA4B24A), "star-scout" => TintedSponsor(0xF3C0FF),
        "owner-red" => TintedSponsor(0xC55F76), "admin-teal" => TintedSponsor(0x527FAD), "moderator-teal" => TintedSponsor(0x8666A3),
        "orange" => TintedSponsor(0xCF6C39), "vice-city-pink" => TintedSponsor(0xF4A1C0),
        _ => ByRank["sponsor"],
    };

    internal static IReadOnlyList<float> Offsets(string rank) => rank == "vice-city" ? ViceCityOffsets : CommonOffsets;

    private static Foil TintedSponsor(uint value)
    {
        var accent = Rgb(value);
        Color Mix(uint other, double amount) => LauncherPalette.Mix(Rgb(other), accent, amount);
        uint Stop(uint other, double amount)
        {
            var color = Mix(other, amount);
            return ((uint)color.R << 16) | ((uint)color.G << 8) | color.B;
        }
        return new(Rgb(0x2A1B38), Mix(0xF7F2FB, .58), Mix(0x33263D, .58),
            [Stop(0x2B2136, .70), Stop(0xF5F0FA, .78), Stop(0xFFFFFF, .82), Stop(0xFFFFFF, .66), Stop(0x3A2A43, .76),
                Stop(0x211A2C, .78), Stop(0xF8F4FC, .84), Stop(0xFFFFFF, .68), Stop(0x2B2037, .72), Stop(0xEFE9F6, .78)],
            Argb(0x1FFFFFFF), Argb(0xB8FFFFFF), Mix(0x261C31, .42), Argb(0x70FFFFFF));
    }

    private static Foil Style(uint text, uint stroke, uint @base, uint[] stops, uint grain, uint top, uint bottom, uint shadow) =>
        new(Rgb(text), Rgb(stroke), Rgb(@base), stops, Argb(grain), Argb(top), Argb(bottom), Argb(shadow));

    internal static Color Rgb(uint rgb) => Argb(0xFF000000 | rgb);
    internal static Color Argb(uint argb) => ColorHelper.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb);
}
