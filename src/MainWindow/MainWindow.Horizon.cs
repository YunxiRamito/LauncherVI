using LauncherVI.Engine;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.Foundation;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private bool _horizonEnabled;
    private string _homeRepository = string.Empty;
    private RepositoryHorizon? _activeHorizon;
    private RepositoryHorizon? _spareHorizon;
    private bool _horizonSuspended;
    private LauncherPalette _paintedPalette;
    private bool _paintedLightCity;
    private SunsetTheme? _sunsetTheme;
    private Storyboard? _horizonMotion;
    private double _homeMenuWidth;
    private double _compactMenuWidth;
    private readonly List<FrameworkElement> _homeMenuSymbols = [];
    private readonly List<TextBlock> _homeMenuLabels = [];
    private LinearGradientBrush? _readingSurface;

    private void DatabaseArtwork_SizeChanged(object sender, SizeChangedEventArgs args)
    {
        // Keep the rose circular. Reserve the tab stack and the update action
        // first. The engraving is hidden in compact navigation.
        double size = Math.Min(166, Math.Floor(args.NewSize.Height - 423));
        bool fits = args.NewSize.Width >= 695 && size >= 82;
        SurveyRose.Visibility = fits ? Visibility.Visible : Visibility.Collapsed;
        if (!fits) return;
        SurveyRose.Width = SurveyRose.Height = size;
        SurveyRose.Margin = new Thickness((226 - size) / 2, 0, 0, 62);
    }

    private void SyncTitleBarScrimVisibility() =>
        TitleBarScrim.Visibility = !_highContrast && _visiblePage == ShellPage.Home
            ? TitleBarContainer.Visibility : Visibility.Collapsed;

    private void SyncShellTitleSurface()
    {
        SyncTitleBarScrimVisibility();
        bool shared = _visiblePage == ShellPage.Home && !_highContrast;
        RepositoryPickerPanel.SetShellBackgroundEnabled(shared);
        ParamsFlyout.SetShellBackgroundEnabled(shared);
        ConsolePane.SetShellBackgroundEnabled(shared);
        SyncHomePanelShade();
    }

    private void SyncHomePanelShade()
    {
        if (_closed) return;
        // Keep the anchors arranged for the picker. Fade just the home controls,
        // never the wallpaper or the interactive title row.
        bool open = _visiblePage == ShellPage.Home && !_highContrast &&
            (SavePickerPanel.IsOpen || RepositoryPickerPanel.Visibility == Visibility.Visible ||
             ParamsFlyout.Visibility == Visibility.Visible || ConsolePane.Visibility == Visibility.Visible);
        SyncArtworkBackground(open);
        if (HomePanelShade.Opacity == (open ? 1 : 0)) return;
        var fade = ShellMotion ? new ScalarTransition { Duration = TimeSpan.FromMilliseconds(150) } : null;
        HomeForeground.OpacityTransition = HomePanelShade.OpacityTransition = fade;
        HomeForeground.Opacity = open ? 0 : 1;
        HomePanelShade.Opacity = open ? 1 : 0;
    }

    private LauncherOverlayBlur? _artworkBlur;

    private void SyncArtworkBackground(bool homePanel)
    {
        // Retain the departing page's backdrop under the full-window fade.
        // Removing its reading surface here exposes the home wallpaper for a frame.
        if (MpVisible && !_highContrast && _mpPoster is not null) return;
        bool reading = _visiblePage is ShellPage.Launch or ShellPage.Workshop;
        // The default bay has its own quiet surfaces. User wallpapers keep
        // the shell's existing full-window blur or WebView frost.
        var theme = _horizonEnabled && !_highContrast ? _sunsetTheme : null;
        var chart = _visiblePage == ShellPage.Launch && !PreferencesPane.IsOpen ? theme?.Chart : null;
        if (DatabaseArtwork.Background != chart)
        {
            DatabaseArtwork.Background = chart;
            ChartQuietZone.Background = chart is null ? null : theme?.ChartShade;
            if (theme is not null) SurveyRose.Foreground = theme.CompassInk;
            DatabaseArtwork.Visibility = chart is null ? Visibility.Collapsed : Visibility.Visible;
        }
        if (theme is not null)
            SectionBackground.Background = _visiblePage == ShellPage.Workshop ? theme.DockWash : _readingSurface;
        bool skinBackground = HasPageSkinBackground;
        bool showArtwork = !_highContrast && ((reading && theme is null) || homePanel ||
            (skinBackground && _visiblePage == ShellPage.Settings)) &&
            (skinBackground || WallpaperLayer.HasActiveWallpaper || BackdropLayer.Visibility == Visibility.Visible || _horizonEnabled);
        SectionBackground.Visibility = (_visiblePage == ShellPage.Settings && !skinBackground) || (reading && !showArtwork)
            ? Visibility.Visible : Visibility.Collapsed;
        ArtworkTint.Visibility = showArtwork ? Visibility.Visible : Visibility.Collapsed;
        if (showArtwork)
            ArtworkTint.Background = new SolidColorBrush(LauncherPalette.WithAlpha(_shellPalette.Background,
                homePanel ? (byte)0 : _shellPalette.IsDark ? (byte)144 : (byte)160));

        bool frost = showArtwork && !SolidBackground && _systemColors.AdvancedEffectsEnabled;
        bool web = WallpaperLayer.HasWebWallpaper;
        WallpaperLayer.SetFrosted(frost && web);
        if (frost && !web && !skinBackground)
        {
            _artworkBlur ??= new LauncherOverlayBlur(ArtworkBlur, ArtworkTint, "Shell", blurAmount: 12f);
            _artworkBlur.Update(true, _shellPalette.Background);
        }
        else _artworkBlur?.Release();
    }

    private void SyncReadingSurface()
    {
        // A single opaque surface also covers the title row while images decode.
        if (_horizonEnabled)
        {
            bool initial = _readingSurface is null;
            _readingSurface ??= new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
            if (initial)
            {
                _readingSurface.GradientStops.Add(new GradientStop { Offset = .12 });
                _readingSurface.GradientStops.Add(new GradientStop { Offset = .56 });
                _readingSurface.GradientStops.Add(new GradientStop { Offset = 1 });
            }
            _readingSurface.GradientStops[0].Color = SunsetTheme.Upper(_palette.IsDark);
            _readingSurface.GradientStops[1].Color = _shellPalette.Background;
            _readingSurface.GradientStops[2].Color = SunsetTheme.Lower(_palette.IsDark);
            if (!initial) return;
            SectionBackground.Background = _readingSurface;
        }
        else
        {
            // Settings stays opaque over artwork. Preserve native window materials.
            SectionBackground.Background = _appearance.WallpaperMode == "material" && !_highContrast
                ? DbBrush("SurfaceBrush")
                : new SolidColorBrush(LauncherPalette.WithAlpha(_shellPalette.Background, 255));
            if (_readingSurface is null) return;
            _readingSurface = null;
        }
        ParamsFlyout.SetReadingSurface(_readingSurface);
        ConsolePane.SetReadingSurface(_readingSurface);
        AiChatDrawer.SetReadingSurface(_readingSurface);
        RepositoryPickerPanel.SetReadingSurface(_readingSurface);
    }

    private void FitHomeIdentity(double width, double height, bool compact)
    {
        double room = Math.Max(0, width);
        double headroom = height - (OnLaunchPage ? _shortHomeStack ? 206 : 274
            : BottomDock.Margin.Bottom + BottomDock.RowSpacing +
              RepositoryRow.Height.Value + ActionsRow.Height.Value);
        headroom -= HomeHintRow.Height.Value;
        if (CenteredHome) headroom -= HomeProfile.MinHeight + HomeProfile.Margin.Top + BottomDock.RowSpacing;
        bool showMenu = OnLaunchPage || _skinRequestsHomeMenu;
        if (showMenu && !ReferenceEquals(_homeArtPack, ActiveSkinPack)) SetHomeShortcutLabels(ActiveSkinPack);
        if (showMenu && _homeMenuWidth <= 0 && _homeMenuSymbols.Count > 0)
        {
            SetHomeMenuVisible(true);
            var unconstrained = new Size(double.PositiveInfinity, double.PositiveInfinity);
            HomeMenu.Measure(unconstrained);
            _homeMenuWidth = HomeMenu.DesiredSize.Width;
            foreach (var icon in _homeMenuSymbols) icon.Visibility = Visibility.Collapsed;
            HomeMenu.Measure(unconstrained);
            _compactMenuWidth = HomeMenu.DesiredSize.Width;
        }
        // Keep every destination reachable on a narrow display. Labels already
        // have tooltips and accessible names independent of the visual text.
        bool iconsOnly = room < _compactMenuWidth;
        var iconState = iconsOnly || room >= _homeMenuWidth ? Visibility.Visible : Visibility.Collapsed;
        if (showMenu)
            foreach (var icon in _homeMenuSymbols)
                if (icon.Visibility != iconState) icon.Visibility = iconState;
        var labelState = iconsOnly ? Visibility.Collapsed : Visibility.Visible;
        if (showMenu)
            foreach (var label in _homeMenuLabels)
                if (label.Visibility != labelState) label.Visibility = labelState;
        bool showActions = showMenu && _homeMenuLabels.Count != 0;
        SetHomeMenuVisible(showActions);
        GreetingPanel.MaxWidth = room;
        bool progress = LaunchProgressCard.Visibility == Visibility.Visible;
        LaunchBuilds.Visibility = OnLaunchPage && !(progress && height < 455) ? Visibility.Visible : Visibility.Collapsed;
        PositionSelectedFps();
        RepositoryIdentity.Visibility = headroom >= (OnLaunchPage ? 40 : 55)
            && !(progress && height < 500) && room >= 160 ? Visibility.Visible : Visibility.Collapsed;
        _identitySpace = room;
        _identityHeight = headroom;
        FitRepositoryName();
        _activeHorizon?.SetShadeLayout(compact, OnLaunchPage);
        _spareHorizon?.SetShadeLayout(compact, OnLaunchPage);
    }

    private void FitRepositoryName()
    {
        double room = _identitySpace, headroom = _identityHeight;
        if (room <= 0 || _wordmarkEm <= 0) return;
        double size = OnLaunchPage ? Math.Clamp(headroom / 3.15, 36, 90)
            : Math.Clamp(Math.Min(headroom * .34, room * .105), 36, 124);
        double max = OnLaunchPage ? Math.Min(room, Math.Max(337, room * .93))
            : CenteredHome ? Math.Min(room * .74, ControlPanel.Width * 1.05)
            : LeftHome ? Math.Min(room * .48, ControlPanel.Width)
            : Math.Min(room, Math.Min(ControlPanel.Width * 1.25, room * .65));
        if (_wordmarkEm > 0) size = Math.Min(size, max / _wordmarkEm);
        // The author's size is a ceiling. Narrow spaces and long translated names still fit.
        RepositoryHeadline.FontSize = Math.Min(_skinTitleSize ?? double.PositiveInfinity, Math.Max(22, size));
        HeadlineFit.MaxWidth = max;
        FitWordmarkShade();
    }

    private void FitWordmarkShade()
    {
        if (_activeHorizon is null || !(ScaledContent.Width > 0 && ScaledContent.Height > 0)) return;
        double title = RepositoryHeadline.FontSize;
        double right = BottomDock.Margin.Left + Math.Min(HeadlineFit.MaxWidth, _wordmarkEm * title);
        double bottom = BottomDock.Margin.Bottom + HomeHintRow.Height.Value + RepositoryRow.Height.Value
            + ActionsRow.Height.Value + BottomDock.RowSpacing + title * .64;
        double fraction = ContentViewport.ActualHeight / Math.Max(Root.ActualHeight, 1);
        _activeHorizon.SetWordmark(right / ScaledContent.Width,
            1 - bottom / ScaledContent.Height * fraction, title * fraction / ScaledContent.Height);
    }

    private double? _skinTitleSize;
    private void MeasureRepositoryName()
    {
        // Measure only when face or name changes. Resizing uses the cached ratio.
        HeadlineFit.MaxWidth = double.PositiveInfinity;
        RepositoryHeadline.FontSize = 80;
        RepositoryHeadline.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        _wordmarkEm = (RepositoryHeadline.DesiredSize.Width + 9) / 80;
        _measuredLabel = RepositoryHeadline.Text;
        FitRepositoryName();
    }

    private string _measuredLabel = string.Empty;
    private double _wordmarkEm, _identitySpace, _identityHeight;
    private readonly Dictionary<string, FontFamily> _displayFaces = new(StringComparer.Ordinal);
    private FontFamily DisplayFace(string source)
    {
        if (!_displayFaces.TryGetValue(source, out var font))
            _displayFaces[source] = font = new FontFamily(source);
        return font;
    }

    private LauncherPalette _shellPalette;
    private bool _pickerPalettePending;

    private LauncherPalette GetShellPalette()
    {
        if (!_horizonEnabled || HasChosenAccent) return _palette;
        bool dark = _palette.IsDark;
        var key = SunsetTheme.Key(dark);
        var ground = SunsetTheme.Ground(dark);
        var surface = SunsetTheme.Surface(dark);
        var line = LauncherPalette.Mix(surface, key, dark ? .18 : .15);
        var tone = LauncherPalette.ReadableAccent(key, surface, _palette.Text);
        var label = LauncherPalette.Mix(dark ? Colors.White : RepositoryColors.Rgb(0x0C1F37), tone, .19);
        var muted = LauncherPalette.Mix(label, surface, dark ? .22 : .12);
        var themed = _palette with
        {
            Background = ground, Surface = surface, Line = line,
            Text = label, Muted = LauncherPalette.ReadableAccent(muted, surface, label)
        };
        var soft = LauncherPalette.Mix(surface, tone, .16);
        return themed with
        {
            Accent = tone, AccentStrong = LauncherPalette.Mix(label, tone, dark ? .79 : .22),
            AccentSoft = soft, AccentText = dark ? Colors.Black : Colors.White,
            OnAccentSoft = LauncherPalette.ReadableAccent(tone, soft, label)
        };
    }

    private void SetShellBrushes()
    {
        var colors = _shellPalette;
        // Use a quiet, nearly opaque tint on the homepage only. The existing
        // accent preference determines the hue, including wallpaper sampling.
        bool artwork = !_highContrast && (HasPageSkinBackground || WallpaperLayer.HasActiveWallpaper || BackdropLayer.Visibility == Visibility.Visible);
        var surface = ((SolidColorBrush)Root.Resources["SurfaceBrush"]).Color;
        var home = artwork ? LauncherPalette.WithAlpha(
            LauncherPalette.Mix(surface, colors.Accent, colors.IsDark ? .10 : .115), 244) : surface;
        SetBrush(Root.Resources, "HomeSurfaceBrush", home);
        SetBrush(Root.Resources, "SurfaceActionEdgeBrush", _highContrast ? colors.Accent :
            LauncherPalette.WithAlpha(colors.AccentStrong, colors.IsDark ? (byte)152 : (byte)128));
        SetBrush(Root.Resources, "DatabaseLineBrush", colors.Line);
        SetBrush(Root.Resources, "DatabaseCardBrush", _highContrast ? colors.Surface :
            LauncherPalette.Mix(colors.Surface, colors.Background, colors.IsDark ? .16 : .045));
        SetBrush(Root.Resources, "TextBrush", colors.Text);
        SetBrush(Root.Resources, "MutedBrush", colors.Muted);
        SetBrush(Root.Resources, "GreetingAccentBrush", colors.AccentStrong);
        SetBrush(Root.Resources, "GreetingOnlineBrush", _highContrast ? colors.Text : colors.AccentStrong);
        SetBrush(Root.Resources, "AccentBrush", colors.Accent);
        SetBrush(Root.Resources, "AccentLabelBrush", colors.AccentText);
        LauncherSearchTheme.Apply(DatabaseSearch,
            (Brush)Root.Resources[_highContrast ? "AccentBrush" : "GreetingAccentBrush"],
            (Brush)Root.Resources["DatabaseLineBrush"], _highContrast, (Brush)Root.Resources["AccentBrush"]);
        SetBrush(Root.Resources, "BadgeBrush", colors.AccentSoft);
        SetBrush(Root.Resources, "BadgeLabelBrush", colors.OnAccentSoft);
        SetBrush(Root.Resources, "RailButtonHoverBrush", colors.AccentSoft);
        var railPressed = _highContrast ? colors.AccentSoft :
            LauncherPalette.Mix(colors.AccentSoft, colors.Accent, colors.IsDark ? .22 : .16);
        SetBrush(Root.Resources, "RailButtonPressedBrush", railPressed);
        SetBrush(Root.Resources, "RailButtonHoverForegroundBrush", _horizonEnabled && !_highContrast
            ? LauncherPalette.ReadableAccent(colors.OnAccentSoft, railPressed, colors.Text) : colors.OnAccentSoft);
        SetBrush(Root.Resources, "FocusBrush", colors.AccentStrong);
        var edge = colors.AccentText.R > 128 ? Colors.Black : Colors.White;
        SetBrush(Root.Resources, "LaunchHoverBrush", _highContrast ? colors.Accent : LauncherPalette.Mix(colors.Accent, edge, .18));
        SetBrush(Root.Resources, "LaunchPressedBrush", _highContrast ? colors.Accent : LauncherPalette.Mix(colors.Accent, edge, .32));
        SetBrush(Root.Resources, "LaunchBorderBrush", _highContrast ? colors.AccentText : LauncherPalette.Mix(colors.Accent, edge, .28));
        // The home action alone has a gold finish. Other primary buttons
        // retain the shell's accessible accent and their existing template.
        bool gold = _horizonEnabled && !HasChosenAccent;
        var finish = LaunchButton.Resources;
        var template = (ControlTemplate)(gold ? finish["GoldLaunchButtonTemplate"] : Root.Resources["LaunchButtonTemplate"]);
        if (LaunchButton.Template != template) LaunchButton.Template = template;
        LaunchButton.Foreground = LaunchGlyph.Foreground = LaunchProgressBar.Foreground =
            gold ? (Brush)finish["LaunchGoldInk"] : (Brush)Root.Resources["AccentLabelBrush"];
        LaunchButton.BorderBrush = gold ? (Brush)finish["LaunchGoldEdge"] : (Brush)Root.Resources["CommandEdgeBrush"];
        var fillBrush = gold ? (Brush)finish["LaunchGoldBrush"] : (Brush)Root.Resources["AccentBrush"];
        LaunchTint.Background = fillBrush;
        LaunchButton.Background = gold ? fillBrush :
            _highContrast ? new SolidColorBrush(colors.Accent)
            : LaunchGradient(LauncherPalette.Mix(colors.Accent, edge, .15), colors.Accent);
        if (_horizonEnabled)
        {
            // Keep version links and the parameter control legible even over the sun.
            var fill = OnLaunchPage ? LauncherPalette.WithAlpha(colors.Surface, colors.IsDark ? (byte)205 : (byte)218)
                : LauncherPalette.WithAlpha(colors.Text, colors.IsDark ? (byte)25 : (byte)16);
            SetBrush(Root.Resources, "CommandFillBrush", fill);
        }
        else
        {
            SetBrush(Root.Resources, "CommandFillBrush", _highContrast ? colors.Surface :
                LauncherPalette.WithAlpha(colors.Text, colors.IsDark ? (byte)22 : (byte)15));
        }
    }

    private void ApplyProjectIdentity()
    {
        _skinStyleScope?.Dispose();
        _skinStyleScope = null;
        var style = RepositoryColors.Style(_homeRepository);
        bool artistic = !_highContrast;
        string family = artistic ? style?.Typeface ?? (_homeRepository == CustomRepositoryId ? RepositoryColors.Han : RepositoryColors.Display) : "Segoe UI";
        RepositoryHeadline.FontFamily = DisplayFace(family);
        var (face, tracking, bold) = RepositoryColors.Heading(style, _text.Language);
        var display = DisplayFace(artistic ? face : "Segoe UI");
        ShelfTitle.FontFamily = display;
        ShelfTitle.CharacterSpacing = artistic ? tracking : 0;
        ShelfTitle.FontWeight = !artistic || bold ?
            Microsoft.UI.Text.FontWeights.Bold : Microsoft.UI.Text.FontWeights.Normal;
        if (_horizonEnabled && _sunsetTheme?.IsDark != _palette.IsDark)
            _sunsetTheme = new SunsetTheme(_palette.IsDark);
        var heading = _horizonEnabled && !HasChosenAccent ? _sunsetTheme?.Heading : null;
        // Smiley Sans is intrinsically oblique. Keep it on the home shelf only.
        var pageFace = artistic && face == RepositoryColors.Han
            ? (FontFamily)Application.Current.Resources["PageHeadingFontFamily"] : display;
        PreferencesPane.SetProjectHeadings(pageFace, ShelfTitle.CharacterSpacing, ShelfTitle.FontWeight, heading);
        DatabaseTitle.Foreground = DatabaseHeading.Foreground = heading ?? (Brush)Root.Resources["TextBrush"];
        DatabaseTitle.FontFamily = DatabaseHeading.FontFamily = pageFace;
        DatabaseTitle.CharacterSpacing = DatabaseHeading.CharacterSpacing = ShelfTitle.CharacterSpacing;
        DatabaseTitle.FontWeight = DatabaseHeading.FontWeight = ShelfTitle.FontWeight;
        RepositoryHeadline.FontWeight = !artistic
            ? Microsoft.UI.Text.FontWeights.Bold : Microsoft.UI.Text.FontWeights.Normal;
        RepositoryHeadline.CharacterSpacing = artistic ? style?.Tracking ?? -18 : 0;
        WordmarkSkew.AngleX = artistic ? style?.Slant ?? 0 : 0;
        RepositoryHeadline.Margin = new Thickness(Math.Abs(WordmarkSkew.AngleX) * .62, 0, 0, 0);
        _shellPalette = GetShellPalette();
        ThemePlayback.SetPalette(_shellPalette, _highContrast);
        SetShellBrushes();
        ApplyTitleUpdatesAppearance();
        RepositoryHeadline.Foreground = _horizonEnabled && !HasChosenAccent && _sunsetTheme is not null
            ? _sunsetTheme.Wordmark : (Brush)Root.Resources["TextBrush"];
        MeasureRepositoryName();
    }

    private LauncherPalette _nativePalette;
    private LauncherSkin? _nativeCaptionSkin;

    private void CommitNativePalette()
    {
        // The XAML brushes already reflect the new selection. Native caption
        // setters incur synchronous window redraws, so commit the final palette
        // once after the transition. Superseded selections need no native write.
        var skin = ActiveSkinPack?.Skin;
        if (_closed || (_nativePalette == _shellPalette && ReferenceEquals(_nativeCaptionSkin, skin))) return;
        _nativeCaptionSkin = skin;
        if (_nativePalette == default || _nativePalette.Accent != _shellPalette.Accent)
            Application.Current.Resources["SystemAccentColor"] = _shellPalette.Accent;
        _nativePalette = _shellPalette;
        SetCaptionColors();
        UpdateAiEntrySweep();
    }

    private void SetHomeMenuVisible(bool visible)
    {
        var state = visible ? Visibility.Visible : Visibility.Collapsed;
        if (HomeMenu.Visibility == state && HomeGraphics.Visibility == state) return;
        HomeMenu.Visibility = state;
        foreach (Button command in HomeMenu.Children)
            command.Visibility = state;
        _spatialCentersValid = false;
    }

    private void SetHorizonEnabled(bool enabled)
    {
        bool changed = _horizonEnabled != enabled;
        _horizonEnabled = enabled;
        _shelfDirty = true;
        ApplyProjectIdentity();
        CommitNativePalette();
        if (changed)
        {
            _toolPalettePending = true;
            PreferencesPane.QueueProjectPalette(_shellPalette);
            ApplyRepositoryPickerPalette(_shellPalette, _highContrast);
        }
        SyncReadingSurface();
        PreferencesPane.SetPageArtwork(enabled ? _sunsetTheme : null);
        PreferencesPane.SetShellBackgroundEnabled(!_highContrast);
        ApplyTitleBarGradient();
        SyncShellTitleSurface();
        if (changed)
        {
            RepositoryPicker.SetCommandSurface(
                enabled ? (Brush)Root.Resources["CommandFillBrush"] : null,
                enabled ? (Brush)Root.Resources["CommandEdgeBrush"] : null);
            _widgetsSurface?.RefreshHomeSurfaces();
        }
        RefreshSkinVisuals();
        if (!enabled)
        {
            FinishHorizonTransition();
            HorizonHost.Visibility = Visibility.Collapsed;
            HorizonHost.Children.Clear();
            _activeHorizon = _spareHorizon = null;
            return;
        }

        HorizonHost.Visibility = Visibility.Visible;
        bool changeScene = _paintedLightCity != (_appearance.Theme == AppearanceTheme.Light);
        if (_activeHorizon is null || changeScene || _paintedPalette != _palette)
            PaintHorizon(changeScene && ShellMotion && !_launchLoadingScreenOpen && !_themePlaybackHidesCaption);
    }

    private void ShowHomeRepository(string repository, string placeholder)
    {
        bool changed = !string.Equals(repository, _homeRepository, StringComparison.OrdinalIgnoreCase);
        _homeRepository = repository;
        string label = repository switch
        {
            "" => "Launcher VI",
            CustomRepositoryId => _text.Get("customRepository"),
            _ => RepositoryColors.Label(repository)
        };
        if (label.Length == 0) label = placeholder;
        if (RepositoryHeadline.Text != label)
        {
            // All-caps wordmarks have no descenders. Preserve the full line box for other scripts and mixed case.
            RepositoryHeadline.TextLineBounds = label.All(c => char.IsAsciiLetterUpper(c) || char.IsAsciiDigit(c) || c == ' ')
                ? TextLineBounds.TrimToBaseline : TextLineBounds.Full;
            RepositoryHeadline.Text = label;
            var info = new ToolTip { Content = label };
            info.Opened += (_, _) => _ = _modules.GameLaunch.RunAsync("reports.tooltip", async () =>
            {
                string current = _homeRepository;
                await EnsurePersonalReportsAsync();
                if (_closed || current != _homeRepository || !info.IsOpen) return;
                string lastPlay = LastPersonalRunText(current);
                info.Content = lastPlay.Length == 0 ? label : $"{label}\n{lastPlay}";
            });
            ToolTipService.SetToolTip(RepositoryHeadline, info);
        }
        if (_closed) return;
        if (changed || _wordmarkEm == 0 || label != _measuredLabel)
        {
            HideFramePreview();
            FinishPageMotion();
            ApplyProjectIdentity();
            if (_horizonEnabled)
            {
                PreferencesPane.QueueProjectPalette(_shellPalette);
                ApplyRepositoryPickerTrigger(_shellPalette, _highContrast);
                _pickerPalettePending = true;
                _mainFocusFrost.UpdateTheme(_shellPalette, _highContrast, _reduceMotion);
                _toolPalettePending = true;
                if (_dashboardCards.Count > 0) ApplyDashboardCardsPalette(_shellPalette, _highContrast);
            }
            RefreshSkinVisuals();
        }
        RefreshShelf();
    }

    private void PaintHorizon(bool animate)
    {
        // A theme or repository can change while the window is hidden. Rebuild
        // from the current palette and dimensions on restore, never from stale state.
        if (_horizonSuspended) return;
        // If the incoming layer has barely appeared, replace only that layer.
        // Forcing it to full opacity before every fast repeat would flash all
        // intermediate colors and reattach the tree for each key repeat.
        bool replace = animate && _horizonMotion is not null && _activeHorizon is { Opacity: < .46 };
        if (replace)
        {
            var interrupted = _horizonMotion;
            _horizonMotion = null;
            StopHomeStoryboard(interrupted);
        }
        else FinishHorizonTransition(commit: false);
        _paintedPalette = _palette;
        _paintedLightCity = _appearance.Theme == AppearanceTheme.Light;
        if (!animate || _activeHorizon is null)
        {
            _activeHorizon ??= new RepositoryHorizon();
            _activeHorizon.SetShadeLayout(_compactLayout, OnLaunchPage);
            _activeHorizon.PaintCity(_appearance.Theme, _palette.IsDark);
            FitWordmarkShade();
            if (HorizonHost.Children.Count == 0) HorizonHost.Children.Add(_activeHorizon);
            CommitNativePalette();
            return;
        }

        // Reuse two visual trees even during rapid keyboard navigation. The old one
        // stays opaque underneath until the new one covers it, avoiding a flash.
        var next = replace ? _activeHorizon : _spareHorizon ?? new RepositoryHorizon();
        next.SetShadeLayout(_compactLayout, OnLaunchPage);
        next.PaintCity(_appearance.Theme, _palette.IsDark);
        if (!replace)
        {
            _spareHorizon = _activeHorizon;
            _activeHorizon = next;
            HorizonHost.Children.Add(next);
        }
        FitWordmarkShade();
        var transition = new Storyboard { FillBehavior = FillBehavior.Stop };
        void Change(DependencyObject target, string property, double from, double to, int ms) =>
            ShellTween(transition, target, property, from, to, ms);
        next.Animate(Change, _travelDirection);
        Change(next, "Opacity", 0, 1, 250);
        Change(RepositoryOffset, "X", 20 * _travelDirection, 0, 250);
        Change(RepositoryOffset, "Y", 5, 0, 200);
        Change(RepositoryIdentity, "Opacity", replace ? .54 : .10, 1, replace ? 125 : 167);
        _travelDirection = 1;
        transition.Completed += (_, _) =>
        {
            if (ReferenceEquals(_horizonMotion, transition)) FinishHorizonTransition();
        };
        _horizonMotion = transition;
        try { transition.Begin(); }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException or System.Runtime.InteropServices.COMException)
        {
            FinishHorizonTransition();
            LauncherLog.Write("appearance", $"城市场景切换已直接完成：{error.Message}");
        }
    }

    private void FinishHorizonTransition(bool commit = true)
    {
        if (_horizonMotion is not { } motion) return;
        _horizonMotion = null;
        StopHomeStoryboard(motion);
        if (_spareHorizon is not null)
        {
            HorizonHost.Children.Remove(_spareHorizon);
            _spareHorizon = null;
        }
        if (commit) CommitNativePalette();
    }

    private void SuspendHorizon()
    {
        FinishHorizonTransition();
        _horizonSuspended = true;
        HorizonHost.Children.Clear();
        _activeHorizon = _spareHorizon = null;
    }

    private void ResumeHorizon()
    {
        if (!_horizonSuspended) return;
        _horizonSuspended = false;
        if (_horizonEnabled) PaintHorizon(animate: false);
    }
}
