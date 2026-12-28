namespace LauncherVI;

/// <summary>Computes rendering choices without mutating the preferences that survive a skin change.</summary>
internal readonly record struct LauncherSkinPolicy(
    bool Dark, AppearanceWindowStyle WindowStyle, double? Radius, LauncherSkinColors? Colors)
{
    internal static bool AllowsSkin(LauncherAppearanceSettings settings, bool highContrast, bool safeMode) =>
        !safeMode && !highContrast && settings.WallpaperMode is not ("we" or "custom");

    internal static LauncherSkinPolicy Resolve(LauncherAppearanceSettings settings, LauncherSkin? skin,
        bool systemDark, bool highContrast, bool safeMode)
    {
        var options = AllowsSkin(settings, highContrast, safeMode) ? skin?.Appearance : null;
        bool dark = options?.Mode switch
        {
            "light" => false,
            "dark" => true,
            _ => settings.Theme == AppearanceTheme.Dark || (settings.Theme == AppearanceTheme.System && systemDark)
        };
        double? radius = options is { WindowStyle: "custom", CornerRadius: >= 0 and <= 48 }
            ? options.CornerRadius : null;
        var style = options?.WindowStyle switch
        {
            "windows10" => AppearanceWindowStyle.Windows10,
            "windows11" => AppearanceWindowStyle.Windows11,
            "custom" => radius == 0 ? AppearanceWindowStyle.Windows10 : AppearanceWindowStyle.Windows11,
            _ => settings.WindowStyle
        };
        return new(dark, style, radius, dark ? options?.Dark : options?.Light);
    }

    // WinUI stretches oversized radii on a 26 x 3 indicator into a lens. Clamp only thin
    // accents, even if the long side stretches (NaN). Leave the theme's control sizes alone.
    internal static double IndicatorRadiusLimit(double width, double height)
    {
        double shortSide = Math.Min(width > 0 ? width : double.PositiveInfinity,
                                    height > 0 ? height : double.PositiveInfinity);
        return shortSide <= 8 ? shortSide / 2 : double.PositiveInfinity;
    }

    internal static string? FindBackground(LauncherSkin? skin, string pageKey, bool dark = false)
    {
        if (skin is null) return null;
        var backgrounds = skin.Backgrounds;
        if (backgrounds.TryGetValue(pageKey, out string? file)) return file;
        int separator = pageKey.IndexOf('.');
        if (separator > 0 && backgrounds.TryGetValue(pageKey[..separator], out file)) return file;
        var fallback = backgrounds.GetValueOrDefault("default");
        // Animated defaults retain their own playback. Mode-specific stills are used underneath.
        if (fallback is not null && System.IO.Path.GetExtension(fallback).ToLowerInvariant() is not (".jpg" or ".jpeg" or ".png"))
            return fallback;
        return backgrounds.GetValueOrDefault(dark ? "default.dark" : "default.light") ?? fallback;
    }
}
