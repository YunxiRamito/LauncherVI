namespace LauncherVI;

internal enum AppearanceEdit { Selection, Reset, RemoveMissingTheme }

internal readonly record struct AppearanceCommit(LauncherAppearanceSettings Display, bool Saved, bool HasPreview);

/// <summary>
/// Owned by one window on its UI thread. A failed selection remains visible for this session.
/// Only the difference made by the next gesture is eligible for persistence.
/// </summary>
internal sealed class LauncherAppearanceSession
{
    private LauncherAppearanceSettings _saved = LauncherAppearanceSettings.Defaults;
    private LauncherAppearanceSettings _display = LauncherAppearanceSettings.Defaults;

    // Even A -> B -> A or an explicit reload supersedes a scan of the first A.
    internal int ThemeSelectionVersion { get; private set; }

    internal LauncherAppearanceSettings Reload()
    {
        ++ThemeSelectionVersion;
        return _display = _saved = LauncherAppearanceFile.Load();
    }

    internal static LauncherAppearanceSettings WithoutThemePack(LauncherAppearanceSettings settings) =>
        settings with
        {
            ActiveThemePackId = null,
            UseLauncherIntro = false,
            UseThemeColorOverride = false,
            UseGameLoadingScreen = false
        };

    internal AppearanceCommit? RemoveMissingTheme(int scanSelectionVersion)
    {
        if (scanSelectionVersion != ThemeSelectionVersion || string.IsNullOrEmpty(_display.ActiveThemePackId))
            return null;
        return Commit(_display, WithoutThemePack(_display), AppearanceEdit.RemoveMissingTheme);
    }

    internal AppearanceCommit Commit(LauncherAppearanceSettings before, LauncherAppearanceSettings requested,
        AppearanceEdit kind = AppearanceEdit.Selection)
    {
        // The viewport can change the effective scale without changing a preference.
        before = Preferences(before);
        requested = Preferences(requested);
        if (before != _display || requested.DiskRevision != before.DiskRevision)
            return new(_display, false, _display != _saved);

        var baseline = _saved;
        bool saved = LauncherAppearanceFile.TryWrite(latest =>
        {
            // A removed preview can differ from the installed selection on disk.
            bool pinningProvider = before.SelectedKeySoundPackId is null && requested.SelectedKeySoundPackId is not null &&
                before.SelectedKeySoundProfileId == requested.SelectedKeySoundProfileId;
            if ((kind == AppearanceEdit.RemoveMissingTheme || pinningProvider) && latest.ActiveThemePackId != before.ActiveThemePackId)
                return null;
            var changed = ApplyChanges(before, requested, latest, baseline, out bool conflict);
            return conflict ? null : changed == latest ? latest : changed;
        }, out var disk);

        _saved = disk ?? baseline;
        // A rejected reset never requests a second write to roll back. Keep prior session
        // previews on unrelated successful edits, without importing them into the file.
        var display = saved || kind == AppearanceEdit.Selection ? requested : before;
        _display = ApplyChanges(baseline, display, _saved, null, out _);
        if (_display.ActiveThemePackId != before.ActiveThemePackId) ++ThemeSelectionVersion;
        return new(_display, saved, _display != _saved);
    }

    private static LauncherAppearanceSettings Preferences(LauncherAppearanceSettings value) =>
        value.ScaleMode != AppearanceScaleMode.Custom && value.UiScale is not null
            ? value with { UiScale = null } : value;

    // Group fields whose individual values have no independent meaning, e.g. a sound
    // profile id belongs to its provider. A conflict rejects the entire gesture.
    private static LauncherAppearanceSettings ApplyChanges(LauncherAppearanceSettings from,
        LauncherAppearanceSettings to, LauncherAppearanceSettings latest, LauncherAppearanceSettings? expected,
        out bool conflict)
    {
        bool stale = false;
        T Pick<T>(Func<LauncherAppearanceSettings, T> read)
        {
            var comparer = EqualityComparer<T>.Default;
            T next = read(to), current = read(latest);
            if (comparer.Equals(next, read(from))) return current;
            if (expected is not null && !comparer.Equals(current, read(expected)) && !comparer.Equals(current, next))
                stale = true;
            return next;
        }

        var scale = Pick(x => (x.ScaleMode, x.UiScale));
        var sound = Pick(x => (x.SelectedKeySoundProfileId, x.SelectedKeySoundPackId, x.SoundMode, x.ResumeManualSound));
        var accent = Pick(x => (x.AccentMode, x.LauncherAccentId));
        var wallpaper = Pick(x => (x.WallpaperMode, x.WallpaperSource, x.WallpaperKind, x.WallpaperTitle));
        var result = latest with
        {
            Theme = Pick(x => x.Theme),
            WindowStyle = Pick(x => x.WindowStyle),
            Material = Pick(x => x.Material),
            MotionEffects = Pick(x => x.MotionEffects),
            ScaleMode = scale.ScaleMode,
            UiScale = scale.UiScale,
            WindowRatio = Pick(x => x.WindowRatio),
            RememberWindowBounds = Pick(x => x.RememberWindowBounds),
            ActiveThemePackId = Pick(x => x.ActiveThemePackId),
            UseThemeColorOverride = Pick(x => x.UseThemeColorOverride),
            SelectedKeySoundPackId = sound.SelectedKeySoundPackId,
            SelectedKeySoundProfileId = sound.SelectedKeySoundProfileId,
            SoundMode = sound.SoundMode,
            ResumeManualSound = sound.ResumeManualSound,
            IntroMotion = Pick(x => x.IntroMotion),
            UseLauncherIntro = Pick(x => x.UseLauncherIntro),
            LoadingMotion = Pick(x => x.LoadingMotion),
            UseGameLoadingScreen = Pick(x => x.UseGameLoadingScreen),
            LoadingStatusBarScalePercent = Pick(x => x.LoadingStatusBarScalePercent),
            PageMotion = Pick(x => x.PageMotion),
            DialogMotion = Pick(x => x.DialogMotion),
            ControlMotion = Pick(x => x.ControlMotion),
            AccentMode = accent.AccentMode,
            LauncherAccentId = accent.LauncherAccentId,
            WallpaperMode = wallpaper.WallpaperMode,
            WallpaperSource = wallpaper.WallpaperSource,
            WallpaperKind = wallpaper.WallpaperKind,
            WallpaperTitle = wallpaper.WallpaperTitle,
            WallpaperDimPercent = Pick(x => x.WallpaperDimPercent),
            WallpaperFps = Pick(x => x.WallpaperFps),
            WallpaperFit = Pick(x => x.WallpaperFit)
        };
        conflict = stale;
        return result;
    }
}
