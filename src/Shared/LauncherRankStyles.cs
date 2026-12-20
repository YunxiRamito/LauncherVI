using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LauncherVI;

// Appearance only. Neither a style nor its presence assigns a role, a color grant or an account title.
internal sealed record LauncherRankStyle(string Simplified, string Traditional, string English, string Japanese,
    uint Base, uint Foil, uint Text, LauncherRankMotion? Motion)
{
    internal string Label(string? language) => language switch
    {
        "zh-TW" or "zh-Hant" => Traditional, "en" => English, "ja" => Japanese, _ => Simplified
    };
}

internal sealed record LauncherRankMotion(string Effect, int DurationMs, double Angle, double Intensity,
    bool Reverse, uint[] Colors)
{
    internal static readonly LauncherRankMotion Static = new("none", 0, 0, 0, false, []);
    internal bool CanAnimate(bool reduceMotion) => !reduceMotion && Effect != "none" && Intensity > 0;

    internal static LauncherRankMotion Read(JsonElement motion)
    {
        try
        {
            var effect = motion.GetProperty("effect").GetString();
            if (effect is not ("foil" or "flow" or "pulse")) return Static;
            int duration = motion.GetProperty("durationMs").GetInt32();
            double angle = motion.GetProperty("angle").GetDouble();
            double intensity = motion.GetProperty("intensity").GetDouble();
            var colors = motion.GetProperty("colors");
            if (duration is < 1000 or > 15000 || angle is not (>= 0 and <= 360) ||
                intensity is not (>= 0 and <= 1) || colors.GetArrayLength() is < 2 or > 6) return Static;
            return new(effect, duration, angle, intensity, motion.GetProperty("reverse").GetBoolean(),
                colors.EnumerateArray().Select(LauncherRankStyles.ReadColor).ToArray());
        }
        catch (Exception ex) when (ex is InvalidOperationException or KeyNotFoundException or FormatException)
        {
            return Static;
        }
    }
}

internal static class LauncherRankStyles
{
    internal const int MaxBytes = 32 * 1024;
    internal const int MaxTags = 32;
    private static volatile Dictionary<string, LauncherRankStyle> _tags = new(StringComparer.Ordinal);
    private static readonly LauncherRankMotion CreatorFoil = new("foil", 3200, 115, 0.8, false,
        [0x249BDE, 0x66CCFF, 0xB6ECFF, 0xE6FAFF, 0x66CCFF, 0x39A9EA]);
    private static readonly LauncherRankStyle Creator = new("社区创作者", "社群創作者", "Community Creator",
        "コミュニティクリエイター", 0x66CCFF, 0xBDEEFF, 0x07344D, CreatorFoil);
    internal static LauncherRankStyle? Find(string id) =>
        _tags.GetValueOrDefault(id) ?? (id == "creator" ? Creator : null);

    internal static uint ReadColor(JsonElement item)
    {
        string value = item.GetString() ?? "";
        if (value.Length != 7 || value[0] != '#') throw new FormatException();
        return uint.Parse(value.AsSpan(1), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);
    }

    internal static bool TryApply(ReadOnlyMemory<byte> bytes)
    {
        if (bytes.Length is 0 or > MaxBytes) return false;
        try
        {
            using var doc = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 5 });
            var root = doc.RootElement;
            if (root.GetProperty("version").GetInt32() != 1) return false;
            var tags = root.GetProperty("tags");
            if (tags.GetArrayLength() > MaxTags) return false;
            Dictionary<string, LauncherRankStyle> next = new(StringComparer.Ordinal);
            foreach (var tag in tags.EnumerateArray())
            {
                string id = tag.GetProperty("id").GetString() ?? "";
                if (id.Length is 0 or > 32 || !Regex.IsMatch(id, @"\A[a-z][a-z0-9-]*\z")) return false;
                // Keep existing staff/special identities local, including the system-only AI badge.
                if (id is "owner" or "admin" or "moderator" or "sponsor" or "star-scout" or "vice-city"
                    or "ai" or "none" or "staff" or "moderation" or "auto") continue;
                var label = tag.GetProperty("label");
                string Name(string key)
                {
                    string value = label.GetProperty(key).GetString()?.Trim() ?? "";
                    if (value.Length is 0 or > 32 || !Regex.IsMatch(value, @"\A[\p{L}\p{M}\p{N} ·・_-]+\z"))
                        throw new FormatException();
                    return value;
                }
                uint Color(string key) => ReadColor(tag.GetProperty(key));
                var motion = tag.TryGetProperty("motion", out var effect) ? LauncherRankMotion.Read(effect) : null;
                var style = new LauncherRankStyle(Name("zh-CN"), Name("zh-TW"), Name("en"), Name("ja"),
                    Color("base"), Color("foil"), Color("text"), motion);
                // Older servers used a gold overlay. Retain subsequent custom palettes and motion settings.
                static bool OldGold(uint value) => value is 0xF4CB7D or 0xFFE19A or 0xFFF3CE;
                if (id == "creator" && (OldGold(style.Foil) || motion?.Colors.Any(OldGold) == true))
                    style = style with { Base = Creator.Base, Foil = Creator.Foil, Text = Creator.Text,
                        Motion = (motion ?? CreatorFoil) with { Colors = CreatorFoil.Colors } };
                if (!next.TryAdd(id, style)) return false;
            }
            if (next.Count == _tags.Count && next.All(p => _tags.GetValueOrDefault(p.Key) == p.Value)) return false;
            _tags = next;
            return true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or JsonException or KeyNotFoundException or FormatException)
        {
            return false;
        }
    }
}
