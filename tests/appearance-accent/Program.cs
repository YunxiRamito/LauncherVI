using LauncherVI;
using Windows.UI;

static void Check(bool pass, string message)
{
    if (!pass) throw new InvalidOperationException(message);
}

var directory = Directory.CreateTempSubdirectory("launcher-accent-");
Environment.SetEnvironmentVariable("LAUNCHER_APPEARANCE_DIR", directory.FullName);
var path = LauncherAppearanceFile.FilePath();
try
{
    File.WriteAllText(path, """{"enableSettingsRail":true,"pinnedSettingsPages":["general"],"uiScale":110}""");
    Check(LauncherAppearanceFile.Load() is { EnableSettingsRail: false, UiScale: 110 }, "legacy rail stays disabled without resetting scale");
    File.WriteAllText(path, """{"scaleMode":"System","uiScale":125}""");
    Check(LauncherAppearanceFile.Load() is { ScaleMode: AppearanceScaleMode.System, UiScale: null }, "system scale clears stale custom value");
    File.WriteAllText(path, """{"scaleMode":"Adaptive","uiScale":125}""");
    Check(LauncherAppearanceFile.Load() is { ScaleMode: AppearanceScaleMode.Adaptive, UiScale: null }, "adaptive scale clears stale custom value");
    var custom = LauncherAppearanceSettings.Defaults with
    {
        WallpaperMode = "custom", WallpaperSource = "sample.png", AccentMode = "custom", LauncherAccentId = "#05aBcD"
    };
    LauncherAppearanceSettings RoundTrip(LauncherAppearanceSettings settings)
    {
        Check(LauncherAppearanceFile.Save(settings), "save failed");
        return LauncherAppearanceFile.Load();
    }

    Check(RoundTrip(custom).EffectiveLauncherAccentId == "#05ABCD" && File.ReadAllText(path).Contains("#05ABCD"), "RGB round trip");
    Check(RoundTrip(custom with { LauncherAccentId = "mint" }).EffectiveLauncherAccentId == "mint", "legacy preset");
    foreach (var mode in new[] { "none", "we", "material" })
    {
        var other = RoundTrip(custom with { WallpaperMode = mode });
        Check(other.LauncherAccentId == "#05ABCD" && other.EffectiveLauncherAccentId is null, "custom background only");
    }
    Check(RoundTrip(custom with { WallpaperSource = " " }).EffectiveLauncherAccentId is null, "blank source");
    Check(RoundTrip(custom with { AccentMode = "account" }).AccentMode == "wallpaper", "retired mode");
    Check(!LauncherPalette.IsValidAccentPreset("#123456") && !LauncherPalette.TryGetAccentPresetColor("#123456", out _),
        "hex is not a preset name");
    foreach (var id in new[] { null, "repository", "#000", "123456", "#123456FF", "#12345\0", "#A1234 ", "#ABCDEG" })
        Check(!LauncherPalette.TryGetLauncherAccentColor(id, out _) &&
            RoundTrip(custom with { LauncherAccentId = id }) is { LauncherAccentId: null, AccentMode: "wallpaper" }, "invalid accent");
    File.WriteAllText(path, """{"launcherAccentId":42,"accentMode":"custom","theme":"Light"}""");
    Check(LauncherAppearanceFile.Load() is { Theme: AppearanceTheme.Light, LauncherAccentId: null }, "invalid field reset the theme");
    Check(!LauncherPalette.IsFixedAccent("#123456"), "CLI preset validation");
    File.WriteAllText(path, """{"launcherAccentId":"mint","accentMode":"account","wallpaperMode":"custom","wallpaperSource":"sample.png"}""");
    Check(LauncherAppearanceFile.Load() is { AccentMode: "wallpaper", EffectiveLauncherAccentId: null }, "account migration");
    Console.WriteLine("PASS accent persistence, legacy modes, invalid input and preset validation");

    foreach (bool dark in new[] { false, true })
    foreach (var id in new[] { "#000000", "#FFFFFF", "#05ABCD", "mint" })
    {
        var palette = LauncherPalette.Create(null!, dark, false, id, "custom", "#804040");
        Check(LauncherPalette.TryGetLauncherAccentColor(id, out var color) && palette.Accent.Equals(color) &&
            color.A == 255 && LauncherPalette.Contrast(palette.Accent, palette.AccentText) >= 4.5, "palette or contrast");
    }
    Console.WriteLine("PASS dark and light palette rendering");
}
finally
{
    File.Delete(path);
    directory.Delete();
}

// No WinUI window or personal data folder is required. Use the real Windows color struct.
namespace Microsoft.UI
{
    static class ColorHelper { public static Color FromArgb(byte a, byte r, byte g, byte b) => Color.FromArgb(a, r, g, b); }
    static class Colors
    {
        public static Color White => Color.FromArgb(255, 255, 255, 255);
        public static Color Black => Color.FromArgb(255, 0, 0, 0);
    }
}
namespace Microsoft.UI.Xaml.Media { record AcrylicBrush(Color TintColor, double TintOpacity); }
namespace LauncherVI.Engine
{
    static class LauncherPaths { public static string DataDir => throw new InvalidOperationException("unexpected data access"); }
    static class LauncherLog { public static void Write(string area, string message) => throw new InvalidOperationException(message); }
}
namespace LauncherVI
{
    record ThemeSoundSelection(string? ProfileId, string? PackId) { public const string BuiltInPackId = "@builtin"; }
    static class LauncherThemeDefaults { public const string SoundProfileId = "builtin"; }
}
