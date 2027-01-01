using LauncherVI;
using Windows.UI;

static void Check(bool pass, string message)
{
    if (!pass) throw new InvalidOperationException(message);
}

static void CheckSoundPreferences()
{
    var directory = Directory.CreateTempSubdirectory("launcher-sound-");
    string? previous = Environment.GetEnvironmentVariable("LAUNCHER_APPEARANCE_DIR");
    Environment.SetEnvironmentVariable("LAUNCHER_APPEARANCE_DIR", directory.FullName);
    try
    {
        var session = new LauncherAppearanceSession();
        LauncherAppearanceSettings Load(string json)
        {
            File.WriteAllText(LauncherAppearanceFile.FilePath(), json);
            return session.Reload();
        }
        Check(session.Reload().SoundMode == "theme" && Load("{}").SoundMode == "theme", "new and missing settings follow theme");
        foreach (string json in new[]
        {
            """{"selectedKeySoundProfileId":"gta-vi"}""",
            """{"selectedKeySoundProfileId":"gta-vi","selectedKeySoundPackId":"@builtin"}"""
        })
            Check(Load(json) is { SoundMode: "manual", SelectedKeySoundProfileId: "gta-vi", SelectedKeySoundPackId: "@builtin" },
                "legacy GTA VI never binds to a matching installed provider");
        Check(Load("""{"selectedKeySoundProfileId":"gta-vi","selectedKeySoundPackId":"custom"}""") is
            { SoundMode: "manual", SelectedKeySoundPackId: "custom" }, "keep a pinned same-name provider");
        Check(Load("""{"soundMode":"off","selectedKeySoundProfileId":"gta-vi","selectedKeySoundPackId":"@builtin"}""") is
            { SoundMode: "off" } muted && muted.WithSoundEnabled(true).SoundMode == "theme", "legacy mute has no implicit manual resume");
        foreach (string mode in new[] { "manual", "theme" })
        {
            var current = Load($$"""{"soundMode":"{{mode}}","selectedKeySoundProfileId":"night","selectedKeySoundPackId":"midnight"}""");
            Check(current.WithSoundEnabled(true) == current, "enable is idempotent");
            Check(session.Commit(current, current.WithSoundEnabled(false)).Saved, "mute commits");
            var off = session.Reload();
            Check(off.SoundMode == "off" && off.WithSoundEnabled(false) == off, "mute survives restart and repeated mute");
            Check(session.Commit(off, off.WithSoundEnabled(true)).Saved, "unmute commits");
            var restored = session.Reload();
            Check(restored.SoundMode == mode && (mode != "manual" || restored.KeySound == current.KeySound),
                "restore the actual mode, not stale identifiers");
        }
        Console.WriteLine("PASS sound defaults, migration, provider pinning and mute across restarts");
    }
    finally
    {
        Environment.SetEnvironmentVariable("LAUNCHER_APPEARANCE_DIR", previous);
        directory.Delete(recursive: true);
    }
}

if (!args.Contains("--writes-only")) CheckSoundPreferences();
if (args.Contains("--sounds")) return;
AppearanceWriteChecks.Run();
if (args.Contains("--writes-only")) return;

foreach (double size in new double[] { 2, 3, 4, 6, 8 })
{
    foreach (double radius in new double[] { 0, 1, 1.5, 2, 13, 48 })
    {
        foreach (double length in new double[] { 16, 26, double.NaN })
        {
            var expected = Math.Min(radius, size / 2);
            Check(Math.Min(radius, LauncherSkinPolicy.IndicatorRadiusLimit(length, size)) == expected, "horizontal mark");
            Check(Math.Min(radius, LauncherSkinPolicy.IndicatorRadiusLimit(size, length)) == expected, "vertical mark");
        }
    }
}
Check(double.IsPositiveInfinity(LauncherSkinPolicy.IndicatorRadiusLimit(80, 32)), "button radius unchanged");
Check(double.IsPositiveInfinity(LauncherSkinPolicy.IndicatorRadiusLimit(double.NaN, double.NaN)), "auto layout");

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

    File.WriteAllText(path, """{"material":"MicaAlt"}""");
    Check(LauncherAppearanceFile.Load().EffectiveMaterial == AppearanceMaterial.MicaAlt, "pre-wallpaper 1.x selection");
    File.WriteAllText(path, """{"wallpaperMode":"none","material":"Mica"}""");
    Check(LauncherAppearanceFile.Load().WallpaperMode == "none", "indistinguishable old default keeps city");
    File.WriteAllText(path, """{"wallpaperMode":"none","material":"AcrylicThin","motionEffects":"Full"}""");
    var oldMaterial = LauncherAppearanceFile.Load();
    Check(oldMaterial is { WallpaperMode: "material", EffectiveMaterial: AppearanceMaterial.AcrylicThin },
        "1.x selected material persists");
    var city = RoundTrip(oldMaterial.WithLauncherBackground(null));
    Check(city is { WallpaperMode: "none", Material: AppearanceMaterial.AcrylicThin }, "explicit 2.0 city survives reload");
    Check(RoundTrip(city.WithLauncherBackground(AppearanceMaterial.AcrylicBase)).EffectiveMaterial ==
        AppearanceMaterial.AcrylicBase, "switching from city enables the material");
    var legacyBackup = System.Text.Json.Nodes.JsonNode.Parse("""{"wallpaperMode":"none","material":"Solid"}""")!.AsObject();
    LauncherAppearanceFile.NormalizeBackupBackground(legacyBackup);
    Check(legacyBackup["wallpaperMode"]?.GetValue<string>() == "material", "old backup maps to explicit solid background");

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

    File.WriteAllText(path, """{"activeThemePackId":"old","useLauncherIntro":false,"useGameLoadingScreen":true,"selectedKeySoundProfileId":"night","selectedKeySoundPackId":"midnight"}""");
    var old = LauncherAppearanceFile.Load();
    Check(old is { IntroMotion: "none", LoadingMotion: "theme", SoundMode: "manual", SelectedKeySoundPackId: "midnight" },
        "explicit legacy preferences must survive migration");
    var next = RoundTrip(old with { ActiveThemePackId = "new", IntroMotion = "classic", LoadingMotion = "layers",
        PageMotion = "fade", DialogMotion = "slide", ControlMotion = "blocks", WallpaperMode = "we", WallpaperSource = "scene" });
    Check(next is { IntroMotion: "classic", LoadingMotion: "layers", PageMotion: "fade", DialogMotion: "slide",
        ControlMotion: "blocks", SelectedKeySoundPackId: "midnight", SoundMode: "manual", ActiveThemePackId: "new" },
        "changing the skin and wallpaper must not rewrite motion overrides or the selected sound provider");
    File.WriteAllText(path, """{"theme":"Light","pageMotion":false,"controlMotion":"unknown","dialogMotion":"none","soundMode":"off"}""");
    Check(LauncherAppearanceFile.Load() is { Theme: AppearanceTheme.Light, PageMotion: "theme", ControlMotion: "theme",
        DialogMotion: "none", SoundMode: "off" }, "invalid choices only reset the affected field");
    foreach (bool dark in new[] { false, true })
    {
        string canvas = dark ? "#191728" : "#F8F8FC";
        var palette = LauncherPalette.Create(null!, dark, false, dark ? "#FF99BF" : "#A42260", "custom", null, canvas, canvas);
        Check(LauncherPalette.TryParseColor(canvas, out var expected) && palette.Background.Equals(expected), "theme background");
        Check(LauncherPalette.Contrast(palette.Text, palette.Surface) >= 4.5 &&
            LauncherPalette.Contrast(palette.Muted, palette.Surface) >= 4.5, "guard against unreadable custom colors");
    }
    for (int gray = 0; gray <= 255; gray++)
    {
        string shade = $"#{gray:X2}{gray:X2}{gray:X2}";
        var palette = LauncherPalette.Create(null!, gray < 128, false, "#A42260", "custom", null, shade, "#777777");
        foreach (var face in new[] { palette.Background, palette.Title, palette.Surface })
            Check(LauncherPalette.Contrast(palette.Text, face) >= 4.5 && LauncherPalette.Contrast(palette.Muted, face) >= 4.5,
                $"middle-gray fallback failed at {shade}");
    }
    Console.WriteLine("PASS independent skin preferences, migration, light/dark and contrast");

    var basePreferences = LauncherAppearanceSettings.Defaults with
    {
        Theme = AppearanceTheme.Light, WindowStyle = AppearanceWindowStyle.Windows10,
        ActiveThemePackId = "studio-coast"
    };
    var skin = new LauncherSkin
    {
        Appearance = new() { Mode = "dark", WindowStyle = "custom", CornerRadius = 17,
            Dark = new() { Accent = "#C05081" }, Light = new() { Accent = "#521A35" } },
        Backgrounds = new() { ["settings"] = "images/page.png", ["settings.updates"] = "images/update.png",
            ["default"] = "images/base.png" }
    };
    var active = LauncherSkinPolicy.Resolve(basePreferences, skin, false, false, false);
    Check(active is { Dark: true, Radius: 17, Colors.Accent: "#C05081", WindowStyle: AppearanceWindowStyle.Windows11 },
        "custom radius and fixed dark theme");
    foreach (string mode in new[] { "we", "custom", "safe", "highContrast" })
    {
        var settings = basePreferences with { WallpaperMode = mode is "we" or "custom" ? mode : "none" };
        Check(LauncherSkinPolicy.Resolve(settings, skin, true, mode == "highContrast", mode == "safe") is
            { Dark: false, Radius: null, Colors: null, WindowStyle: AppearanceWindowStyle.Windows10 },
            "restore native layout and preferences " + mode);
        Check(settings.ActiveThemePackId == "studio-coast", "theme id must survive native fallback");
    }
    var dual = new LauncherSkin { Appearance = new() { Light = skin.Appearance.Light, Dark = skin.Appearance.Dark } };
    foreach (bool systemDark in new[] { false, true })
    {
        var follow = LauncherSkinPolicy.Resolve(basePreferences with { Theme = AppearanceTheme.System },
            dual, systemDark, false, false);
        Check(follow.Dark == systemDark && follow.Colors?.Accent == (systemDark ? "#C05081" : "#521A35"),
            "dual palettes follow system");
    }
    Check(LauncherSkinPolicy.FindBackground(skin, "settings.updates") == "images/update.png" &&
        LauncherSkinPolicy.FindBackground(skin, "settings.general") == "images/page.png" &&
        LauncherSkinPolicy.FindBackground(skin, "workshop") == "images/base.png", "background fallback order");
    skin.Backgrounds["default.light"] = "images/paper.jpg";
    Check(LauncherSkinPolicy.FindBackground(skin, "workshop", false) == "images/paper.jpg" &&
        LauncherSkinPolicy.FindBackground(skin, "workshop", true) == "images/base.png", "mode-specific default");
    skin.Backgrounds["default"] = "scene.html";
    Check(LauncherSkinPolicy.FindBackground(skin, "workshop", false) == "scene.html", "poster does not replace active HTML");
    Console.WriteLine("PASS theme locks, custom radius, native restoration and page backgrounds");

    // With a dedicated data root, exercise real backup rotation and capture cleanup requests.
    LauncherVI.Engine.LauncherPaths.DataDir = directory.FullName;
    Environment.SetEnvironmentVariable("LAUNCHER_APPEARANCE_DIR", null);
    bool SelectCity() => LauncherAppearanceFile.Save(LauncherAppearanceFile.Load().WithLauncherBackground(null));
    Check(LauncherAppearanceFile.Save(custom) && SelectCity(), "replace imported wallpaper");
    Check(LauncherWallpaperStore.Released.Count == 0, "backup retains imported image");
    Check(LauncherAppearanceFile.Save(custom) && LauncherWallpaperStore.Released.Count == 0,
        "resurrected live selection remains available");
    Check(SelectCity() && SelectCity() &&
        LauncherWallpaperStore.Released.SequenceEqual(["sample.png"]), "retire copy only after backup rotates");
    Console.WriteLine("PASS 1.x material migration, city selection and retained wallpaper copies");
}
finally
{
    File.Delete(path);
    File.Delete(path + ".bak");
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
    static class LauncherPaths { public static string DataDir { get; set; } = null!; }
    static class LauncherLog { public static void Write(string area, string message) => throw new InvalidOperationException(message); }
}
namespace LauncherVI
{
    static class LauncherWallpaperStore
    {
        internal static List<string?> Released { get; } = [];
        internal static void RemoveImportedCopy(string? source) => Released.Add(source);
    }
    record ThemeSoundSelection(string? ProfileId, string? PackId) { public const string BuiltInPackId = "@builtin"; }
    static class LauncherThemeDefaults { public const string SoundProfileId = "gta-vi"; }
}
