using LauncherVI.Engine;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace LauncherVI;

public sealed partial class MainWindow
{
    // Only the local process command line can request a recovery session. Never parse this from a theme or URL.
    private bool _skinRecovery = Environment.GetCommandLineArgs() is [_, "--safe-appearance"];
    private bool _skinPresentationQueued;
    private bool _showingSkinBackground;
    private SkinBackgroundLayer? _skinBackground;
    private long _lastSkinNavigation;
    private LauncherThemePack? ActiveSkinPack =>
        LauncherSkinPolicy.AllowsSkin(_appearance, _highContrast, _skinRecovery) ? _activeThemePack : null;

    private string CurrentSkinPageKey
    {
        get
        {
            string page = _visiblePage switch
            {
                ShellPage.Settings => "settings",
                ShellPage.Workshop => "workshop",
                ShellPage.Launch => "database",
                ShellPage.Multiplayer => "multiplayer",
                _ => "home",
            };
            if (PreferencesPane.IsOpen && PreferencesPane.CurrentSkinSection is { Length: > 0 } section)
                return page + "." + section.ToLowerInvariant();
            return _visiblePage == ShellPage.Launch && !PreferencesPane.IsOpen
                ? page + "." + (_scoutRepo is null ? _scoutSection.ToString().ToLowerInvariant() : "detail")
                : page;
        }
    }

    private bool HasPageSkinBackground => ActiveSkinPack?.Skin is { } skin &&
        LauncherSkinPolicy.FindBackground(skin, CurrentSkinPageKey, _palette.IsDark) is not null;

    private void InitializeSkinPresentation()
    {
        PreferencesPane.ThemeArtworkRequested = PreviewSkinArtworkAsync;
        PreferencesPane.ThemeIconRequested = pack => ReferenceEquals(pack, _iconPack) ? SkinBrandIcon.Source : null;
        PreferencesPane.LayoutEditRequested += EditCurrentSkin;
        PreferencesPane.SkinSectionChanged += QueueSkinPresentation;
        PreferencesPane.OverviewPrepared += PrepareSettingsOverview;
        Root.Loaded += SkinRootLoaded;
    }

    private async Task<SkinArtworkPreview?> PreviewSkinArtworkAsync(LauncherThemePack pack)
    {
        if (_skinBackground is { } background && await background.PreviewAsync(pack) is { } current)
            return current;
        // A home-only pack has no browser or current frame while Settings is visible.
        return await SkinBackgroundLayer.PreviewHomeAsync(pack, _palette.IsDark);
    }

    private void SkinRootLoaded(object sender, RoutedEventArgs args)
    {
        Root.Loaded -= SkinRootLoaded;
        QueueSkinPresentation();
    }

    private void EditCurrentSkin()
    {
        if (_closed || RequiredUpdateBlocking || ActiveSkinPack is null || SkinEditorOpen || _highContrast ||
            GameOrLaunchActive || _launchLoadingScreenOpen || _updateHandoffInProgress) return;
        // Defer until the settings flyout/dialog has left its visual tree.
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            if (!_closed && ActiveSkinPack is not null && !RequiredUpdateBlocking && !SkinEditorOpen &&
                !GameOrLaunchActive && !HasOtherOpenContentDialog()) OpenSkinEditor();
        });
    }

    private void QueueSkinPresentation()
    {
        if (_closed || _skinPresentationQueued || !Root.IsLoaded) return;
        _skinPresentationQueued = DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, RefreshSkinPresentation);
    }

    private void PrepareSettingsOverview()
    {
        // The overview is visible as soon as the transition starts. Mount its
        // ordered tiles/styles now, before the first frame, not on an idle tick.
        if (_visiblePage == ShellPage.Settings && ActiveSkinPack?.Skin is not null)
            ApplySkinPresentation();
    }

    private void RefreshSkinPresentation()
    {
        _skinPresentationQueued = false;
        ApplySkinPresentation();
    }

    private void ApplySkinPresentation()
    {
        if (_closed || !Root.IsLoaded) return;
        var pack = ActiveSkinPack;
        try
        {
            UpdateSkinIcon(pack);
            if (pack is null && SkinEditorOpen) CloseSkinEditor();
            string page = CurrentSkinPageKey;
            bool artwork = HasPageSkinBackground;
            if (_showingSkinBackground != artwork)
            {
                _showingSkinBackground = artwork;
                // A subpage can have its own backdrop while its siblings retain the stock artwork.
                ApplyStageAppearance();
            }
            if (artwork && _skinBackground is null)
            {
                _skinBackground = new SkinBackgroundLayer(SkinBackdropHost);
                _skinBackground.NavigationRequested += SkinNavigationRequested;
                _skinBackground.ArtworkReady += PreferencesPane.RefreshInstalledThemeArtwork;
            }
            _skinBackground?.Apply(artwork ? pack : null, page, _palette.IsDark, _highContrast,
                _reduceMotion || !_systemColors.AnimationsEnabled || SolidBackground);
            UpdateSkinPlaybackState();
            ApplySkinLayout(pack, page);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // Faults in a third-party layout cannot leave the shell inaccessible or change the saved preference.
            LauncherLog.Write("theme", $"Skin unavailable, restoring native UI ({error.GetType().Name})");
            if (!_skinRecovery)
            {
                _skinRecovery = true;
                ApplyAppearance();
            }
        }
    }

    private void SkinNavigationRequested(string key)
    {
        if (_closed || !_windowActive || ActiveSkinPack is null || !HasPageSkinBackground ||
            _hiddenInTray || _themeSurfaceSuspended || _themePlaybackHidesCaption || _launchLoadingScreenOpen ||
            SkinEditorOpen || GameOrLaunchActive || !ShellOwnsShortcut() || TransientOverlayOpen ||
            _updateHandoffInProgress || HasOtherOpenContentDialog()) return;
        ShellPage? page = key switch
        {
            "home" => ShellPage.Home,
            "database" => ShellPage.Launch,
            "workshop" => ShellPage.Workshop,
            "settings" => ShellPage.Settings,
            _ => null,
        };
        if (page is null || page == _visiblePage) return;
        long now = Environment.TickCount64;
        if (now - _lastSkinNavigation < 1500) return;
        _lastSkinNavigation = now;
        _ = _modules.Core.RunAsync("NavigateTo", () => NavigateToAsync(page.Value));
    }

    private void UpdateSkinPlaybackState()
    {
        bool paused = _closed || !_windowActive || _themeSurfaceSuspended || _hiddenInTray ||
            _themePlaybackHidesCaption || _launchLoadingScreenOpen || _settingsSession.Game.IsRunning || _energySaver;
        _skinBackground?.SetPaused(paused);
        _lobbyVideo?.SetPlayback(!paused && MpVisible);
    }

    private bool CanRestoreNativeSkin => !_closed && !RequiredUpdateBlocking && !_updateHandoffInProgress &&
        !_themePlaybackHidesCaption && !_launchLoadingScreenOpen && _appearance.ActiveThemePackId is not null &&
        _appearance.WallpaperMode is not ("we" or "custom");

    private void RestoreNativeSkin()
    {
        if (!CanRestoreNativeSkin) return;
        if (SkinEditorOpen) CloseSkinEditor();
        // Keep the downloaded files, the user's manual animation/sound choices and all layout edits.
        AppearanceChanged(this, WithoutThemePack(_appearance));
    }

    private void ReleaseSkinMemoryForTray() => _skinBackground?.ReleaseIdleBrowserNow();

    private void DisposeSkinPresentation()
    {
        Root.Loaded -= SkinRootLoaded;
        PreferencesPane.ThemeArtworkRequested = null;
        PreferencesPane.ThemeIconRequested = null;
        UpdateSkinIcon(null);
        PreferencesPane.LayoutEditRequested -= EditCurrentSkin;
        PreferencesPane.SkinSectionChanged -= QueueSkinPresentation;
        PreferencesPane.OverviewPrepared -= PrepareSettingsOverview;
        if (SkinEditorOpen) CloseSkinEditor();
        ClearSkinLayout();
        if (_skinBackground is { } background)
        {
            background.ArtworkReady -= PreferencesPane.RefreshInstalledThemeArtwork;
            background.NavigationRequested -= SkinNavigationRequested;
            background.Dispose();
            _skinBackground = null;
        }
        LauncherCornerStyle.State(Root)?.Set(null, null);
    }
}
