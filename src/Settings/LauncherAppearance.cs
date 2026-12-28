using System.Globalization;
using System.Linq;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.UI;
using Microsoft.UI.Xaml.Media;
using LauncherVI.Engine;
using Windows.UI.ViewManagement;
using Color = Windows.UI.Color;

namespace LauncherVI;

internal enum AppearanceTheme { Light, Dark, System }
internal enum AppearanceWindowStyle { Windows10, Windows11 }
internal enum AppearanceMaterial { Solid, Mica, MicaAlt, AcrylicThin, AcrylicBase }
// 「动态效果」只有两档：完整保留 in-app 毛玻璃；极速把每一层毛玻璃换成等效的半透明实色。
// 默认 Full，旧配置文件没有这个字段时也按 Full 读，避免升级后界面突然变得更平。
internal enum AppearanceMotionEffects { Full, Speed }
internal enum AppearanceAspectRatio { Ratio16x9, Ratio16x10, Free }
internal enum AppearanceScaleMode { System, Adaptive, Custom }

internal sealed record LauncherAppearanceSettings(AppearanceTheme Theme, AppearanceWindowStyle WindowStyle,
    AppearanceMaterial Material, AppearanceMotionEffects MotionEffects, int? UiScale, AppearanceAspectRatio WindowRatio,
    AppearanceScaleMode ScaleMode, string? ActiveThemePackId, bool UseLauncherIntro, bool UseThemeColorOverride,
    bool UseGameLoadingScreen, string? SelectedKeySoundProfileId, int LoadingStatusBarScalePercent,
    bool EnableSettingsRail, string[] PinnedSettingsPages, string? LauncherAccentId, bool RememberWindowBounds = true)
{
    public string? SelectedKeySoundPackId { get; init; }
    // Persist the user's choices independently of the active theme's recommendations.
    public string SoundMode { get; init; } = "theme";
    public string IntroMotion { get; init; } = "theme";
    public string LoadingMotion { get; init; } = "theme";
    public string PageMotion { get; init; } = "theme";
    public string DialogMotion { get; init; } = "theme";
    public string ControlMotion { get; init; } = "theme";

    internal static string NormalizeMotionPreset(string? value) => value switch
    {
        "native" or "none" or "fade" or "slide" or "classic" or "layers" or "coast" or "blocks" => value,
        _ => "theme",
    };

    internal static string NormalizeSoundMode(string? value) => value is "manual" or "off" ? value : "theme";

    public string AccentMode { get; init; } = "wallpaper";
    public string WallpaperMode { get; init; } = "none";
    public string? WallpaperSource { get; init; }
    public string? WallpaperKind { get; init; }
    public string? WallpaperTitle { get; init; }
    public int WallpaperDimPercent { get; init; } = 35;
    public int WallpaperFps { get; init; } = 30;
    public string WallpaperFit { get; init; } = "stretch";
    internal bool HasWallpaper => WallpaperMode is ("we" or "custom") &&
        !string.IsNullOrWhiteSpace(WallpaperSource);
    internal bool CanCustomizeBackgroundAccent => WallpaperMode == "custom" && HasWallpaper;
    internal string? EffectiveLauncherAccentId => CanCustomizeBackgroundAccent && AccentMode == "custom"
        ? LauncherPalette.NormalizeLauncherAccentId(LauncherAccentId) : null;
    internal ThemeSoundSelection KeySound => new(SelectedKeySoundProfileId, SelectedKeySoundPackId);
    internal LauncherAppearanceSettings WithKeySound(ThemeSoundSelection sound) =>
        this with { SelectedKeySoundProfileId = sound.ProfileId, SelectedKeySoundPackId = sound.PackId };

    internal const int MinimumUiScale = 75;
    internal const int MaximumUiScale = 125;
    internal static readonly string[] DefaultPinnedSettingsPages = ["general", "account", "personalization", "widgets", "connection", "updates", "about"];

    /// <summary>
    /// Canonical order of the first-level settings pages: basics / game / launcher.
    /// The category menu, the rail list, the rail page check boxes and the keyboard order
    /// all read this one list so a reorder never drifts between them.
    /// </summary>
    internal static readonly string[] SettingsRailPageOrder =
    [
        "general", "notifications", "account", "personalization", "widgets", "connection",
        "gameDirectory", "launchParams", "savesSection", "repositorySection", "precompile", "modsSection",
        "updates", "workshopSection", "pluginsSection", "themesSection", "aiIntegration", "about",
    ];
    internal static LauncherAppearanceSettings Defaults { get; } = new(AppearanceTheme.Dark,
        OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000) ? AppearanceWindowStyle.Windows11 : AppearanceWindowStyle.Windows10,
        // 材质默认云母（Mica）：纯色底在 Win11 上显得"没做好"，而云母是系统原生的；
   // 极速动态效果会把生效材质强制成纯色，但**不改用户存的这个值**。
   AppearanceMaterial.Mica, AppearanceMotionEffects.Full, null, AppearanceAspectRatio.Ratio16x9,
        AppearanceScaleMode.System, null, false, false, false, null, 100, false, DefaultPinnedSettingsPages, null, true);

    /// <summary>
    /// 动态效果的非法值兜底。用字符串解析而不是让 JSON 转换器抛异常：一个写坏的字段
    /// 不应该把整份外观设置（主题、材质、缩放…）一起打回默认值。
    /// </summary>
    internal static AppearanceMotionEffects NormalizeMotionEffects(string? value) =>
        Enum.TryParse(value, ignoreCase: true, out AppearanceMotionEffects effects) &&
        Enum.IsDefined(effects) ? effects : AppearanceMotionEffects.Full;

    /// <summary>
    /// 只有启动器壁纸的材质选项使用系统背景。切换来源或启用极速档时保留上次选择。
    /// </summary>
    internal AppearanceMaterial EffectiveMaterial =>
        WallpaperMode == "material" && MotionEffects == AppearanceMotionEffects.Full ? Material : AppearanceMaterial.Solid;

    internal LauncherAppearanceSettings WithLauncherBackground(AppearanceMaterial? material) => this with
    {
        Material = material ?? Material,
        WallpaperMode = material is null ? "none" : "material",
        WallpaperSource = null,
        WallpaperKind = null,
        WallpaperTitle = null
    };

    internal static string[] NormalizePinnedSettingsPages(string[]? pages)
    {
        if (pages is null)
            return DefaultPinnedSettingsPages;

        string[] known = pages.Where(page => SettingsRailPageOrder.Contains(page, StringComparer.Ordinal))
            .Distinct(StringComparer.Ordinal).Take(SettingsRailPageOrder.Length).ToArray();
        // A stored list can filter down to nothing: it may hold only ids this build no
        // longer ships (the removed cloudSources page), or every page was unchecked.
        // An empty rail removes the only settings entry point, so fall back to defaults.
        return known.Length == 0 ? DefaultPinnedSettingsPages : known;
    }

    internal int EffectiveScalePercent(double viewportWidth, double viewportHeight)
    {
        if (ScaleMode == AppearanceScaleMode.Custom && UiScale is int custom)
            return Math.Clamp(custom, MinimumUiScale, MaximumUiScale);
        if (ScaleMode != AppearanceScaleMode.Adaptive)
            return 100;

        // Keep the launcher legible at the minimum window size while allowing
        // larger work areas to use the extra space without oversized controls.
        double widthRatio = viewportWidth / 1280d;
        double heightRatio = viewportHeight / (WindowRatio == AppearanceAspectRatio.Ratio16x10 ? 800d : 720d);
        return Math.Clamp((int)Math.Round(Math.Min(widthRatio, heightRatio) * 100d,
            MidpointRounding.AwayFromZero), MinimumUiScale, MaximumUiScale);
    }
}

internal static class LauncherAppearanceFile
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(namingPolicy: null, allowIntegerValues: false) }
    };

    private sealed record StoredAppearance(string? Theme, AppearanceWindowStyle? WindowStyle,
        AppearanceMaterial? Material, string? MotionEffects, int? UiScale, AppearanceAspectRatio? WindowRatio,
        AppearanceScaleMode? ScaleMode, string? ActiveThemePackId, bool? UseLauncherIntro, bool? UseThemeColorOverride,
        bool? UseGameLoadingScreen, int? LoadingStatusBarScalePercent,
        bool? EnableSettingsRail, string[]? PinnedSettingsPages, JsonElement? LauncherAccentId, bool? RememberWindowBounds = null)
    {
        // Missing and explicit null both mean no UI sounds.
        public string? SelectedKeySoundProfileId { get; init; }
        public string? SelectedKeySoundPackId { get; init; }
        public JsonElement? SoundMode { get; init; }
        public JsonElement? IntroMotion { get; init; }
        public JsonElement? LoadingMotion { get; init; }
        public JsonElement? PageMotion { get; init; }
        public JsonElement? DialogMotion { get; init; }
        public JsonElement? ControlMotion { get; init; }
        public string? AccentMode { get; init; }
        public string? WallpaperMode { get; init; }
        public string? WallpaperSource { get; init; }
        public string? WallpaperKind { get; init; }
        public string? WallpaperTitle { get; init; }
        public int? WallpaperDimPercent { get; init; }
        public int? WallpaperFps { get; init; }
        public string? WallpaperFit { get; init; }
    }

    // 1.x wrote "none" (or no wallpaper field) for every system material. Alpha 1
    // writes all six preferences even when selecting the city with a remembered material.
    private static bool LegacyMaterial(StoredAppearance stored) =>
        stored.WallpaperMode is null or "none" && string.IsNullOrWhiteSpace(stored.WallpaperSource) &&
        stored.Material is { } material && material != LauncherAppearanceSettings.Defaults.Material &&
        stored.SoundMode is null && stored.IntroMotion is null && stored.LoadingMotion is null &&
        stored.PageMotion is null && stored.DialogMotion is null && stored.ControlMotion is null;

    internal static void NormalizeBackupBackground(System.Text.Json.Nodes.JsonObject backup)
    {
        if (backup.Deserialize<StoredAppearance>(Json) is { } stored && LegacyMaterial(stored))
            backup["wallpaperMode"] = "material";
    }

    internal static LauncherAppearanceSettings Load()
    {
        var defaults = LauncherAppearanceSettings.Defaults;
        try
        {
            var path = ReadPath();
            MigrateLegacyFileIfNeeded(path);
            using var file = File.OpenRead(path);
            if (file.Length > 16384 || JsonSerializer.Deserialize<StoredAppearance>(file, Json) is not { } stored)
                return defaults;

            // The old default had no provider or used @builtin. Never silently
            // redirect it to an installed pack with the same profile name.
            string? profile = stored.SelectedKeySoundProfileId is { Length: > 0 and <= 64 } id ? id : null;
            string? provider = stored.SelectedKeySoundPackId is { Length: > 0 and <= 64 } packId ? packId : null;
            if (provider == ThemeSoundSelection.BuiltInPackId ||
                (provider is null && profile == LauncherThemeDefaults.SoundProfileId))
                profile = null;

            var mode = stored.ScaleMode ?? (stored.UiScale.HasValue ? AppearanceScaleMode.Custom : defaults.ScaleMode);
            string? accent = stored.LauncherAccentId is { ValueKind: JsonValueKind.String } value
                ? LauncherPalette.NormalizeLauncherAccentId(value.GetString()) : null;
            string? source = stored.WallpaperMode is ("we" or "custom") &&
                stored.WallpaperSource is { Length: <= 1024 } pathValue && !string.IsNullOrWhiteSpace(pathValue)
                ? pathValue : null;
            string wallpaperMode = stored.WallpaperMode == "material" || LegacyMaterial(stored) ? "material"
                : source is not null ? stored.WallpaperMode! : "none";
            // Earlier builds saved "Wallpaper" in the light/dark setting. Keep the user's
            // wallpaper and follow its colors instead of activating an old account or preset.
            bool legacy = string.Equals(stored.Theme, "Wallpaper", StringComparison.OrdinalIgnoreCase);
            var theme = legacy ? AppearanceTheme.System :
                Enum.TryParse<AppearanceTheme>(stored.Theme, true, out var parsed) && Enum.IsDefined(parsed) ? parsed : defaults.Theme;
            bool customColor = !legacy && stored.AccentMode == "custom" && accent is not null;
            static string? Choice(JsonElement? element) =>
                element is { ValueKind: JsonValueKind.String } choice ? choice.GetString() : null;
            string MediaPreset(JsonElement? element, bool? enabled) =>
                element is null && enabled == false && !string.IsNullOrWhiteSpace(stored.ActiveThemePackId)
                    ? "none" : LauncherAppearanceSettings.NormalizeMotionPreset(Choice(element));
            int? loadedScale = mode == AppearanceScaleMode.Custom &&
                stored.UiScale is >= LauncherAppearanceSettings.MinimumUiScale and <= LauncherAppearanceSettings.MaximumUiScale
                    ? stored.UiScale : null;
            return new LauncherAppearanceSettings(theme, stored.WindowStyle ?? defaults.WindowStyle,
                stored.Material ?? defaults.Material, LauncherAppearanceSettings.NormalizeMotionEffects(stored.MotionEffects),
                loadedScale,
                stored.WindowRatio ?? defaults.WindowRatio, mode,
                stored.ActiveThemePackId is { Length: <= 64 } themeId ? themeId : defaults.ActiveThemePackId,
                stored.UseLauncherIntro ?? defaults.UseLauncherIntro,
                false, // Read legacy packs without adopting their color.
                stored.UseGameLoadingScreen ?? defaults.UseGameLoadingScreen,
                profile,
                stored.LoadingStatusBarScalePercent is >= 75 and <= 140 ? stored.LoadingStatusBarScalePercent.Value : defaults.LoadingStatusBarScalePercent,
                // The legacy rail is retired in the 2.0 shell. Keep the JSON field
                // readable for downgrade compatibility, but never restore it into
                // the running layout.
                false,
                LauncherAppearanceSettings.NormalizePinnedSettingsPages(stored.PinnedSettingsPages),
                accent,
                stored.RememberWindowBounds ?? defaults.RememberWindowBounds)
            {
                SelectedKeySoundPackId = profile is null ? null : provider,
                SoundMode = stored.SoundMode is null
                    ? profile is not null ? "manual" : stored.ActiveThemePackId is { Length: > 0 } ? "off" : "theme"
                    : LauncherAppearanceSettings.NormalizeSoundMode(Choice(stored.SoundMode)),
                IntroMotion = MediaPreset(stored.IntroMotion, stored.UseLauncherIntro),
                LoadingMotion = MediaPreset(stored.LoadingMotion, stored.UseGameLoadingScreen),
                PageMotion = LauncherAppearanceSettings.NormalizeMotionPreset(Choice(stored.PageMotion)),
                DialogMotion = LauncherAppearanceSettings.NormalizeMotionPreset(Choice(stored.DialogMotion)),
                ControlMotion = LauncherAppearanceSettings.NormalizeMotionPreset(Choice(stored.ControlMotion)),
                AccentMode = customColor ? "custom" : "wallpaper",
                WallpaperMode = wallpaperMode,
                WallpaperSource = source,
                WallpaperKind = source is not null && stored.WallpaperKind is ("image" or "video" or "scene" or "web")
                    ? stored.WallpaperKind : null,
                WallpaperTitle = source is not null && stored.WallpaperTitle is { Length: > 0 and <= 200 } wpTitle ? wpTitle : null,
                WallpaperDimPercent = stored.WallpaperDimPercent is >= 0 and <= 80 ? stored.WallpaperDimPercent.Value : defaults.WallpaperDimPercent,
                WallpaperFps = stored.WallpaperFps is 15 or 30 or 60 ? stored.WallpaperFps.Value : defaults.WallpaperFps,
                WallpaperFit = stored.WallpaperFit is "cover" or "stretch" or "contain" ? stored.WallpaperFit : defaults.WallpaperFit,
            };
        }
        catch (Exception error) when (IsPathError(error) || error is JsonException)
        {
            return defaults;
        }
    }

    private static string ReadPath() => LauncherSettingsPaths.ForRead("appearance.json",
        Environment.GetEnvironmentVariable("LAUNCHER_APPEARANCE_DIR"), FilePath, CanRead);

    internal static bool Save(LauncherAppearanceSettings settings)
    {
        string? temporaryPath = null;
        try
        {
            string? directory = Environment.GetEnvironmentVariable("LAUNCHER_APPEARANCE_DIR");
            // The previous live file becomes the rolling backup. Only retire a copy
            // when it leaves that backup as well. A failed roll must retain its media.
            string? backup = string.IsNullOrEmpty(directory) ? LauncherSettingsPaths.Backup("appearance.json") : null;
            string? retire = null;
            if (backup is not null) TryReadCustomSource(backup, out retire);
            string path = LauncherSettingsPaths.ForWrite("appearance.json", directory, FilePath, CanRead);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            temporaryPath = $"{path}.{Guid.NewGuid():N}.tmp";
            string? accent = LauncherPalette.NormalizeLauncherAccentId(settings.LauncherAccentId);
            settings = settings with
            {
                LauncherAccentId = accent,
                SoundMode = LauncherAppearanceSettings.NormalizeSoundMode(settings.SoundMode),
                IntroMotion = LauncherAppearanceSettings.NormalizeMotionPreset(settings.IntroMotion),
                LoadingMotion = LauncherAppearanceSettings.NormalizeMotionPreset(settings.LoadingMotion),
                PageMotion = LauncherAppearanceSettings.NormalizeMotionPreset(settings.PageMotion),
                DialogMotion = LauncherAppearanceSettings.NormalizeMotionPreset(settings.DialogMotion),
                ControlMotion = LauncherAppearanceSettings.NormalizeMotionPreset(settings.ControlMotion),
                AccentMode = settings.AccentMode == "custom" && accent is not null ? "custom" : "wallpaper"
            };
            using (var file = new FileStream(temporaryPath, FileMode.CreateNew))
                JsonSerializer.Serialize(file, settings, Json);
            File.Move(temporaryPath, path, overwrite: true);
            temporaryPath = null;
            if (backup is not null && retire is not null && !SameWallpaper(retire, settings.WallpaperSource) &&
                TryReadCustomSource(backup, out var retained) && !SameWallpaper(retire, retained))
                LauncherWallpaperStore.RemoveImportedCopy(retire);
            return true;
        }
        catch (Exception error) when (IsPathError(error))
        {
            return false;
        }
        finally
        {
            if (temporaryPath is not null)
            {
                try { File.Delete(temporaryPath); }
                catch (Exception error) when (IsPathError(error)) { }
            }
        }
    }

    private static bool SameWallpaper(string name, string? source) =>
        string.Equals(name, Path.GetFileName(source), StringComparison.OrdinalIgnoreCase);

    private static bool TryReadCustomSource(string path, out string? source)
    {
        source = null;
        try
        {
            if (!File.Exists(path)) return true;
            using var file = File.OpenRead(path);
            if (file.Length > 16384 || JsonSerializer.Deserialize<StoredAppearance>(file, Json) is not { } stored)
                return false;
            if (stored.WallpaperMode == "custom") source = stored.WallpaperSource;
            return true;
        }
        catch (Exception error) when (IsPathError(error) || error is JsonException) { return false; }
    }

    private static bool CanRead(string path)
    {
        using var file = File.OpenRead(path);
        return file.Length <= 16384 && JsonSerializer.Deserialize<StoredAppearance>(file, Json) is not null;
    }

    internal static string FilePath()
    {
        string? directory = Environment.GetEnvironmentVariable("LAUNCHER_APPEARANCE_DIR");
        string root;
        if (directory is not null && Path.IsPathFullyQualified(directory))
        {
            root = directory;
        }
        else
        {
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(localAppData) || !Path.IsPathFullyQualified(localAppData))
                throw new IOException("Local application data is unavailable.");
#if LAUNCHER_PREVIEW
            root = global::LauncherVI.Engine.LauncherPaths.DataDir;
#else
            root = Path.Combine(localAppData, "Ramirinko", "LauncherVI");
#endif
        }
        return Path.Combine(root, "appearance.json");
    }

    private static void MigrateLegacyFileIfNeeded(string destination)
    {
        // Environment overrides are commonly used by isolated runs; never migrate into them.
        if (Environment.GetEnvironmentVariable("LAUNCHER_APPEARANCE_DIR") is not null || File.Exists(destination))
            return;

        string legacy = Path.Combine(AppContext.BaseDirectory, "appearance.json");
        if (!File.Exists(legacy) || string.Equals(Path.GetFullPath(legacy), Path.GetFullPath(destination), StringComparison.OrdinalIgnoreCase))
            return;

        string destinationDirectory = Path.GetDirectoryName(destination)!;
        Directory.CreateDirectory(destinationDirectory);
        string temporaryPath = Path.Combine(destinationDirectory, $"appearance-migration-{Guid.NewGuid():N}.tmp");
        try
        {
            File.Copy(legacy, temporaryPath, overwrite: false);
            try
            {
                // Non-overwriting rename is atomic and preserves a concurrently created destination.
                File.Move(temporaryPath, destination, overwrite: false);
            }
            catch (IOException) when (File.Exists(destination))
            {
                // Another launcher instance completed the one-time migration first.
            }
        }
        finally
        {
            try { File.Delete(temporaryPath); }
            catch (Exception error) when (IsPathError(error)) { }
        }
    }

    private static bool IsPathError(Exception error) => error is IOException or UnauthorizedAccessException
        or ArgumentException or NotSupportedException or System.Security.SecurityException;
}

internal readonly record struct LauncherPalette(Color Background, Color Surface, Color Title, Color Text, Color Muted,
    Color Line, Color Accent, Color AccentText, Color AccentStrong, Color AccentSoft, Color OnAccentSoft, bool IsDark)
{
    private static readonly IReadOnlyDictionary<string, string> AccentPresets = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["default"] = "#D8D0E7",
        ["mint"] = "#A9E7C1",
        ["sky"] = "#A8D5FF",
        ["rose"] = "#DFB6E4",
        ["lemon"] = "#D7E69B",
        ["star-scout"] = "#D65BFF",
        ["owner-red"] = "#E53935",
        ["tianyi-blue"] = "#66CCFF",
        ["admin-teal"] = "#6F98BD",
        ["moderator-teal"] = "#A28AB5",
        ["hatsune-green"] = "#39C5BB",
        ["gold"] = "#F4CB7D",
        ["orange"] = "#ED9E65",
        ["kotori-red"] = "#C83E5B",
        ["vice-city-pink"] = "#FF5C9D"
    };

    internal const string RepositoryAccentId = "repository";
    internal static IReadOnlyList<string> AccentPresetIds { get; } = [RepositoryAccentId, .. AccentPresets.Keys];

    internal static bool IsValidAccentPreset(string? id) =>
        id is not null && (id == RepositoryAccentId || AccentPresets.ContainsKey(id));

    // The settings CLI validates preset names without initializing WinUI.
    internal static bool IsFixedAccent(string? id) => id is not null && AccentPresets.ContainsKey(id);

    // Custom backgrounds also accept an opaque RGB value. Keep preset-only callers strict.
    internal static bool IsValidLauncherAccent(string? id) =>
        id is not null && (AccentPresets.ContainsKey(id) || TryParseRgb(id, out _));

    internal static string? NormalizeLauncherAccentId(string? id) =>
        !IsValidLauncherAccent(id) ? null : id![0] == '#' ? id.ToUpperInvariant() : id;

    internal static bool TryGetLauncherAccentColor(string? id, out Color color) =>
        TryGetAccentPresetColor(id, out color) || TryParseColor(id, out color);

    internal static bool TryGetAccentPresetColor(string? id, out Color color) =>
        id is not null && AccentPresets.TryGetValue(id, out var hex) && TryParseColor(hex, out color)
            ? true
            : ReturnNoAccent(out color);

    private static bool ReturnNoAccent(out Color color)
    {
        color = default;
        return false;
    }

    internal static LauncherPalette Create(UISettings ui, bool dark, bool highContrast,
        string? launcherAccentId = null,
        string? accentMode = null, string? wallpaperAccentHex = null,
        string? skinBackground = null, string? skinText = null)
    {
        if (highContrast)
        {
            var canvas = ui.GetColorValue(UIColorType.Background);
            var content = ui.GetColorValue(UIColorType.Foreground);
            var highlight = ui.UIElementColor(UIElementType.Highlight);
            var onHighlight = ui.UIElementColor(UIElementType.HighlightText);
            return new(canvas, canvas, canvas, content, content, content,
                highlight, onHighlight, content, highlight, onHighlight, Luminance(canvas) < 0.5);
        }

        Color customAccent = default;
        bool useCustomAccent = accentMode == "custom" && TryGetLauncherAccentColor(launcherAccentId, out customAccent);
        Color wallpaperAccent = default;
        bool useWallpaperPalette = !useCustomAccent && TryParseColor(wallpaperAccentHex, out wallpaperAccent);
        bool neutralBase = useWallpaperPalette || useCustomAccent;
        var background = neutralBase
            ? (dark ? Rgb(0x16181C) : Rgb(0xF6F7F9))
            : (dark ? Rgb(0x16121A) : Rgb(0xF8F5F8));
        var surface = neutralBase
            ? (dark ? Rgb(0x21242B) : Colors.White)
            : (dark ? Rgb(0x211B27) : Colors.White);
        var title = neutralBase
            ? (dark ? Rgb(0x1B1E24) : Rgb(0xFBFCFD))
            : (dark ? Rgb(0x1B1620) : Rgb(0xFCF9FC));
        var text = neutralBase
            ? (dark ? Rgb(0xF2F4F8) : Rgb(0x1F2329))
            : (dark ? Rgb(0xFBF2F7) : Rgb(0x241822));
        var muted = neutralBase
            ? (dark ? Rgb(0xAEB6C2) : Rgb(0x5E6672))
            : (dark ? Rgb(0xBCA6B6) : Rgb(0x6C5566));
        var line = neutralBase
            ? (dark ? Rgb(0x3B414D) : Rgb(0xDCE0E6))
            : (dark ? Rgb(0x3E3147) : Rgb(0xE8D6E1));

        // Default accent: GTA Vice City Pink (vibrant rose-magenta with crisp white text in Light >=4.5:1, neon pink in Dark).
        var defaultVicePink = dark ? Rgb(0xFF5C9D) : Rgb(0xD62B6C);
        if (useCustomAccent && string.Equals(launcherAccentId, "vice-city-pink", StringComparison.Ordinal))
            customAccent = defaultVicePink;

        Color accent;
        if (useWallpaperPalette)
        {
            accent = dark ? wallpaperAccent : Mix(wallpaperAccent, Rgb(0x1A1D24), 0.14);
            // Coherently re-tint every surface across the entire launcher from the wallpaper accent.
            background = Mix(background, accent, dark ? 0.10 : 0.08);
            surface = Mix(surface, accent, dark ? 0.09 : 0.04);
            title = Mix(title, accent, dark ? 0.12 : 0.07);
            muted = Mix(muted, accent, dark ? 0.14 : 0.12);
            line = Mix(line, accent, dark ? 0.24 : 0.26);
        }
        else if (useCustomAccent)
        {
            accent = customAccent;
        }
        else
        {
            accent = defaultVicePink;
        }

        // Apply the author palette only for a native launcher skin. System contrast took priority above.
        if (TryParseColor(skinBackground, out var canvasColor))
        {
            background = canvasColor;
            var foreground = Contrast(Colors.White, background) > Contrast(Colors.Black, background)
                ? Colors.White : Colors.Black;
            surface = Mix(background, foreground, 0.045);
            title = Mix(background, foreground, 0.022);
            line = Mix(background, foreground, 0.19);
        }
        if (skinBackground is not null || skinText is not null)
        {
            if (TryParseColor(skinText, out var copy)) text = copy;
            if (Contrast(text, surface) < 4.5 || Contrast(text, background) < 4.5)
                text = Contrast(Colors.White, background) > Contrast(Colors.Black, background) ? Colors.White : Colors.Black;
            // Near middle gray, even pure black or white can fail on the neighboring surface.
            // Keep the authored canvas and collapse the tint only on surfaces that need it.
            if (Contrast(text, surface) < 4.5) surface = background;
            if (Contrast(text, title) < 4.5) title = background;
            muted = ReadableAccent(Mix(text, surface, 0.28), surface, text);
            if (Contrast(muted, background) < 4.5 || Contrast(muted, title) < 4.5) muted = text;
        }

        // Soften 1px card/button stroke alpha (matching Win11 Fluent CardStrokeColorDefault)
        // to eliminate harsh stair-stepping on rounded corners against dark/light surfaces.
        line = WithAlpha(line, dark ? (byte)0x9E : (byte)0xB8);

        var soft = Mix(surface, accent, dark ? 0.22 : 0.15);
        var strong = Contrast(accent, surface) >= 4.5 ? accent : ReadableAccent(accent, surface, text);
        var ink = Rgb(0x210F1B);
        var onAccent = Contrast(Colors.White, accent) >= 4.5 ? Colors.White
            : Contrast(ink, accent) >= 4.5 ? ink
            : Contrast(Colors.Black, accent) > Contrast(Colors.White, accent) ? Colors.Black : Colors.White;
        return new(background, surface, title, text, muted, line, accent, onAccent, strong, soft,
            ReadableAccent(strong, soft, text), dark);
    }

    /// <summary>
    /// 仓库行状态标签 / New 标记的淡色底不透明度（<c>0x22</c> ≈ 13%）。
    /// 标签底就是同一个语义色按这个不透明度铺在表面上，所以下面的对比度也按这个底算。
    /// 面板画标签底时必须用同一个值，否则算出来的对比度对不上。
    /// </summary>
    internal const byte StatusTintAlpha = 0x22;

    /// <summary>
    /// 仓库行状态标签「可部署」的颜色。以强调色的可读版本（<see cref="AccentStrong"/>）为起点，
    /// 再按标签自身那层淡底校一次 4.5:1 —— 换主题色 / 深浅主题都跟着走，面板不必自己挑色。
    /// </summary>
    internal Color DeployableStatus => Semantic(AccentStrong);

    /// <summary>
    /// 「已部署」的低饱和绿。深色主题用亮一点的起点，浅色主题用暗一点的起点，
    /// 再统一朝正文色混到与标签淡底 4.5:1 —— 只靠一个色值在两种主题里必然有一边糊掉。
    /// </summary>
    internal Color InstalledStatus => Semantic(IsDark ? Rgb(0x4F9E78) : Rgb(0x2F6B4F));

    /// <summary>
    /// 仓库列表「New」红标。同理分深浅两套起点，保证在白底与深色底上都是 ≥4.5:1 的红，
    /// 而不是那种亮到发粉、浅色模式看不清的警示红。
    /// </summary>
    internal Color NewBadge => Semantic(IsDark ? Rgb(0xF26B61) : Rgb(0xB3261E));

    /// <summary>把一个语义色朝正文色混到与"它自己那层淡底"≥4.5:1。起点不够亮就一步步往正文色靠。</summary>
    private Color Semantic(Color seed)
    {
        for (var step = 0; step < 10; step++)
        {
            var candidate = step == 0 ? seed : Mix(seed, Text, step / 10d);
            if (Contrast(candidate, TintedSurface(candidate)) >= 4.5)
                return candidate;
        }
        return Text;
    }

    /// <summary>语义色铺 13% 不透明度在表面上的合成色（与面板画标签底用的是同一个算式）。</summary>
    private Color TintedSurface(Color tint) => Mix(Surface, tint, StatusTintAlpha / 255d);

    internal static Color ReadableAccent(Color accent, Color surface, Color text)
    {
        for (var i = 0; i < 10; i++)
        {
            var candidate = Mix(accent, text, i / 10d);
            if (Contrast(candidate, surface) >= 4.5)
                return candidate;
        }
        return text;
    }

    private static bool TryParseRgb(string? hex, out uint rgb)
    {
        rgb = 0;
        return hex is { Length: 7 } && hex[0] == '#' && !hex.Contains('\0') &&
            uint.TryParse(hex.AsSpan(1), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out rgb);
    }

    internal static bool TryParseColor(string? hex, out Color color)
    {
        if (TryParseRgb(hex, out var rgb))
        {
            color = Rgb(rgb);
            return true;
        }
        color = default;
        return false;
    }

    internal static Color WithAlpha(Color color, byte alpha) => ColorHelper.FromArgb(alpha, color.R, color.G, color.B);

    /// <summary>
    /// 「极速」档把一层 AcrylicBrush 换成等效的压暗实色：颜色取它的 TintColor，
    /// 不透明度取 TintOpacity（Acrylic 的着色层强度）。刻意不参考 FallbackColor ——
    /// 那是系统不支持毛玻璃时的兜底，拿它当速度档的近似会把半透明遮罩变成一堵实心墙。
    /// </summary>
    internal static Color SpeedTint(AcrylicBrush acrylic) =>
        WithAlpha(acrylic.TintColor, (byte)Math.Round(Math.Clamp(acrylic.TintOpacity, 0d, 1d) * 255d));

    /// <summary>
    /// 设置面板用的不透明压暗：设置抽屉本身要"平"，不能透出后面的内容，
    /// 而它下面那层背景遮罩仍然保持半透明压暗。所以这里单独给一个全不透明的折算式。
    /// </summary>
    internal static Color OpaqueSpeedTint(AcrylicBrush acrylic) => WithAlpha(acrylic.TintColor, 255);

    internal static Color Mix(Color from, Color to, double amount)
    {
        byte Channel(byte a, byte b) => (byte)Math.Round(a + (b - a) * amount);
        return ColorHelper.FromArgb(255, Channel(from.R, to.R), Channel(from.G, to.G), Channel(from.B, to.B));
    }

    private static Color Rgb(uint rgb) => Color.FromArgb(255, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);

    internal static double Contrast(Color a, Color b)
    {
        double x = Luminance(a), y = Luminance(b);
        return (Math.Max(x, y) + 0.05) / (Math.Min(x, y) + 0.05);
    }

    private static double Luminance(Color color)
    {
        static double Linear(byte channel)
        {
            var value = channel / 255d;
            return value <= 0.04045 ? value / 12.92 : Math.Pow((value + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Linear(color.R) + 0.7152 * Linear(color.G) + 0.0722 * Linear(color.B);
    }
}


