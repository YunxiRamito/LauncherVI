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
    private LauncherPalette _paintedPalette;
    private Storyboard? _horizonMotion;
    private double _homeMenuWidth;
    private double _compactMenuWidth;
    private readonly List<FontIcon> _homeMenuSymbols = [];
    private readonly List<TextBlock> _homeMenuLabels = [];
    private LinearGradientBrush? _readingSurface;

    private void SyncShellTitleSurface()
    {
        // Continue the first colour of the page into the caption. Reusing the
        // gradient brush here would repeat the whole gradient in just 48 DIP.
        // Colors.Transparent is transparent white. A BrushTransition interpolates
        // its RGB channels too, so keep the page tint and fade just its alpha.
        var tint = _readingSurface?.GradientStops[0].Color ?? _shellPalette.Background;
        var color = _visiblePage == ShellPage.Home ? LauncherPalette.WithAlpha(tint, 0) : tint;
        if (!_horizonEnabled)
            color = _backdropController is null ? _palette.Title :
                LauncherPalette.WithAlpha(_palette.Title, _palette.IsDark ? (byte)112 : (byte)138);
        if (TitleBar.Background is SolidColorBrush current && current.Color == color) return;
        TitleBar.BackgroundTransition = _horizonEnabled && ShellMotion
            ? new BrushTransition { Duration = TimeSpan.FromMilliseconds(180) } : null;
        TitleBar.Background = new SolidColorBrush(color);
    }

    private void SyncReadingSurface()
    {
        // Share one opaque, vertically aligned wash across the navigation and content.
        // No per-panel backdrop sampling. Changing repo only changes its three stops.
        if (_horizonEnabled)
        {
            bool initial = _readingSurface is null;
            _readingSurface ??= new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
            if (initial)
            {
                _readingSurface.GradientStops.Add(new GradientStop { Offset = 0 });
                _readingSurface.GradientStops.Add(new GradientStop { Offset = .56 });
                _readingSurface.GradientStops.Add(new GradientStop { Offset = 1 });
            }
            var (sky, light, _) = RepositoryColors.For(_homeRepository);
            Windows.UI.Color Shade(uint rgb, double amount) =>
                LauncherPalette.Mix(_shellPalette.Background, RepositoryColors.Rgb(rgb), amount);
            _readingSurface.GradientStops[0].Color = Shade(sky, _palette.IsDark ? .26 : .12);
            _readingSurface.GradientStops[1].Color = _shellPalette.Background;
            _readingSurface.GradientStops[2].Color = Shade(light, _palette.IsDark ? .08 : .10);
            SyncShellTitleSurface();
            if (!initial) return;
        }
        else
        {
            if (_readingSurface is null) return;
            _readingSurface = null;
        }
        DatabaseHost.Background = (Brush?)_readingSurface ?? DbBrush("SurfaceBrush");
        PreferencesPane.SetReadingSurface(_readingSurface);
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
              ControlPanel.RowDefinitions[1].Height.Value + ControlPanel.RowDefinitions[2].Height.Value);
        if (OnLaunchPage && _homeMenuWidth <= 0 && _homeMenuSymbols.Count > 0)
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
        if (OnLaunchPage)
            foreach (var icon in _homeMenuSymbols)
                if (icon.Visibility != iconState) icon.Visibility = iconState;
        var labelState = iconsOnly ? Visibility.Collapsed : Visibility.Visible;
        if (OnLaunchPage)
            foreach (var label in _homeMenuLabels)
                if (label.Visibility != labelState) label.Visibility = labelState;
        bool showActions = OnLaunchPage && _homeMenuLabels.Count != 0;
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
        _activeHorizon?.SetCompact(compact, OnLaunchPage);
        _spareHorizon?.SetCompact(compact, OnLaunchPage);
    }

    private void FitRepositoryName()
    {
        double room = _identitySpace, headroom = _identityHeight;
        if (room <= 0 || _wordmarkEm <= 0) return;
        double size = OnLaunchPage ? Math.Clamp(headroom / 3.15, 36, 90)
            : Math.Clamp(Math.Min(headroom * .34, room * .105), 36, 124);
        double max = OnLaunchPage ? Math.Min(room, Math.Max(337, room * .93))
            : Math.Min(room, Math.Min(ControlPanel.Width * 1.25, room * .65));
        if (_wordmarkEm > 0) size = Math.Min(size, max / _wordmarkEm);
        RepositoryHeadline.FontSize = Math.Max(22, size);
        RepositoryHeadline.MaxWidth = max;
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
        if (!_horizonEnabled) return _palette;
        bool dark = _palette.IsDark;
        var key = RepositoryColors.Highlight(_homeRepository, dark);
        var tint = RepositoryColors.Rgb(RepositoryColors.For(_homeRepository).Sky);
        // Remove the old violet on the workshop cards and dividers. Keep the
        // light and dark reading surfaces in a narrow luminance range.
        var ground = LauncherPalette.Mix(dark ? RepositoryColors.Rgb(0x111317) : RepositoryColors.Rgb(0xFAFAFC),
            tint, dark ? .12 : .044);
        var surface = LauncherPalette.Mix(dark ? RepositoryColors.Rgb(0x191B20) : Colors.White, key, dark ? .052 : .016);
        var line = LauncherPalette.Mix(surface, key, dark ? .18 : .15);
        var tone = LauncherPalette.ReadableAccent(key, surface, _palette.Text);
        var label = LauncherPalette.Mix(dark ? Colors.White : RepositoryColors.Rgb(0x17171C), tone, .19);
        var muted = LauncherPalette.Mix(label, surface, dark ? .26 : .24);
        var themed = _palette with
        {
            Background = ground, Surface = surface, Line = line,
            Text = label, Muted = LauncherPalette.ReadableAccent(muted, surface, label)
        };
        // Explicit user colors and a selected theme-pack override stay authoritative.
        bool account = _appearance.LauncherAccentId is null &&
            LauncherPalette.TryParseColor(_account?.DanmakuStyle?.DisplayAccent, out _);
        bool preset = _appearance.LauncherAccentId is not (null or LauncherPalette.RepositoryAccentId);
        if (account || preset ||
            (_appearance.UseThemeColorOverride && LauncherPalette.TryParseColor(_activeThemePack?.DanmakuAccent, out _)))
        {
            var userSoft = LauncherPalette.Mix(surface, _palette.Accent, dark ? .20 : .14);
            return themed with
            {
                AccentStrong = LauncherPalette.ReadableAccent(_palette.Accent, surface, label),
                AccentSoft = userSoft, OnAccentSoft = LauncherPalette.ReadableAccent(_palette.Accent, userSoft, label)
            };
        }
        var soft = LauncherPalette.Mix(surface, tone, .16);
        return themed with
        {
            Accent = tone, AccentStrong = LauncherPalette.Mix(label, tone, .79),
            AccentSoft = soft, AccentText = dark ? Colors.Black : Colors.White,
            OnAccentSoft = LauncherPalette.ReadableAccent(tone, soft, label)
        };
    }

    private void SetShellBrushes()
    {
        var colors = _shellPalette;
        SetBrush(Root.Resources, "DatabaseLineBrush", colors.Line);
        SetBrush(Root.Resources, "DatabaseCardBrush", _highContrast ? colors.Surface :
            LauncherPalette.Mix(colors.Surface, colors.Background, colors.IsDark ? .16 : .045));
        SetBrush(Root.Resources, "TextBrush", colors.Text);
        SetBrush(Root.Resources, "MutedBrush", colors.Muted);
        SetBrush(Root.Resources, "GreetingAccentBrush", colors.AccentStrong);
        SetBrush(Root.Resources, "GreetingOnlineBrush", _highContrast ? colors.Text : colors.AccentStrong);
        SetBrush(Root.Resources, "AccentBrush", colors.Accent);
        SetBrush(Root.Resources, "AccentLabelBrush", colors.AccentText);
        SetBrush(Root.Resources, "BadgeBrush", colors.AccentSoft);
        SetBrush(Root.Resources, "BadgeLabelBrush", colors.OnAccentSoft);
        SetBrush(Root.Resources, "RailButtonHoverBrush", colors.AccentSoft);
        SetBrush(Root.Resources, "RailButtonPressedBrush", _highContrast ? colors.AccentSoft :
            LauncherPalette.Mix(colors.AccentSoft, colors.Accent, colors.IsDark ? .22 : .16));
        SetBrush(Root.Resources, "RailButtonHoverForegroundBrush", colors.OnAccentSoft);
        SetBrush(Root.Resources, "FocusBrush", colors.AccentStrong);
        var edge = colors.AccentText.R > 128 ? Colors.Black : Colors.White;
        SetBrush(Root.Resources, "LaunchHoverBrush", _highContrast ? colors.Accent : LauncherPalette.Mix(colors.Accent, edge, .18));
        SetBrush(Root.Resources, "LaunchPressedBrush", _highContrast ? colors.Accent : LauncherPalette.Mix(colors.Accent, edge, .32));
        SetBrush(Root.Resources, "LaunchBorderBrush", _highContrast ? colors.AccentText : LauncherPalette.Mix(colors.Accent, edge, .28));
        LaunchButton.Background = _highContrast ? new SolidColorBrush(colors.Accent)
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
        PreferencesPane.SetProjectHeadings(display, ShelfTitle.CharacterSpacing, ShelfTitle.FontWeight);
        DatabaseTitle.FontFamily = DatabaseHeading.FontFamily = display;
        DatabaseTitle.CharacterSpacing = DatabaseHeading.CharacterSpacing = ShelfTitle.CharacterSpacing;
        DatabaseTitle.FontWeight = DatabaseHeading.FontWeight = ShelfTitle.FontWeight;
        RepositoryHeadline.FontWeight = !artistic
            ? Microsoft.UI.Text.FontWeights.Bold : Microsoft.UI.Text.FontWeights.Normal;
        RepositoryHeadline.CharacterSpacing = artistic ? style?.Tracking ?? -18 : 0;
        WordmarkSkew.AngleX = artistic ? style?.Slant ?? 0 : 0;
        RepositoryHeadline.Margin = new Thickness(Math.Abs(WordmarkSkew.AngleX) * .62, 0, 0, 0);
        // Measure only when face or name changes. Resizing uses the cached ratio.
        RepositoryHeadline.MaxWidth = double.PositiveInfinity;
        RepositoryHeadline.FontSize = 80;
        RepositoryHeadline.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        _wordmarkEm = (RepositoryHeadline.DesiredSize.Width + 9) / 80;
        _measuredLabel = RepositoryHeadline.Text;
        _shellPalette = GetShellPalette();
        SetShellBrushes();
        ApplyTitleUpdatesAppearance();
        RepositoryHeadline.Foreground = _horizonEnabled
            ? new SolidColorBrush(LauncherPalette.Mix(_shellPalette.Text, RepositoryColors.Highlight(_homeRepository, _palette.IsDark), .55))
            : (Brush)Root.Resources["TextBrush"];
        FitRepositoryName();
    }

    private LauncherPalette _nativePalette;

    private void CommitNativePalette()
    {
        // The XAML brushes already reflect the new selection. Native caption
        // setters incur synchronous window redraws, so commit the final palette
        // once after the transition. Superseded selections need no native write.
        if (_closed || _nativePalette == _shellPalette) return;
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
        TitleBarContainer.BorderThickness = enabled ? new Thickness(0) : new Thickness(0, 0, 0, 1);
        SyncShellTitleSurface();
        if (changed)
        {
            RepositoryPicker.SetCommandSurface(
                enabled ? (Brush)Root.Resources["CommandFillBrush"] : null,
                enabled ? (Brush)Root.Resources["CommandEdgeBrush"] : null);
            _widgetsSurface?.RefreshHomeSurfaces();
        }
        if (!enabled)
        {
            FinishHorizonTransition();
            SyncReadingSurface();
            HorizonHost.Visibility = Visibility.Collapsed;
            HorizonHost.Children.Clear();
            _activeHorizon = _spareHorizon = null;
            return;
        }

        HorizonHost.Visibility = Visibility.Visible;
        if (_activeHorizon is null || _paintedPalette != _palette)
            PaintHorizon(false);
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
            ToolTipService.SetToolTip(RepositoryHeadline, label);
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
        }
        RefreshShelf();
        if (!changed || !_horizonEnabled) return;
        PaintHorizon(!_reduceMotion && _systemColors.AnimationsEnabled && Root.IsLoaded
            && !_startupHomePending && !_launchLoadingScreenOpen && !_themePlaybackHidesCaption
            && !_themeSurfaceSuspended && !_hiddenInTray && ReadMinimizedState() == false);
    }

    private void PaintHorizon(bool animate)
    {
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
        SyncReadingSurface();
        if (!animate || _activeHorizon is null)
        {
            _activeHorizon ??= new RepositoryHorizon();
            _activeHorizon.SetCompact(_compactLayout, OnLaunchPage);
            _activeHorizon.Paint(_homeRepository, _palette);
            if (HorizonHost.Children.Count == 0) HorizonHost.Children.Add(_activeHorizon);
            CommitNativePalette();
            return;
        }

        // Reuse two visual trees even during rapid keyboard navigation. The old one
        // stays opaque underneath until the new one covers it, avoiding a flash.
        var next = replace ? _activeHorizon : _spareHorizon ?? new RepositoryHorizon();
        next.SetCompact(_compactLayout, OnLaunchPage);
        next.Paint(_homeRepository, _palette);
        if (!replace)
        {
            _spareHorizon = _activeHorizon;
            _activeHorizon = next;
            HorizonHost.Children.Add(next);
        }
        var transition = new Storyboard { FillBehavior = FillBehavior.Stop };
        void Change(DependencyObject target, string property, double from, double to, int ms) =>
            ShellTween(transition, target, property, from, to, ms);
        next.Animate(Change, _travelDirection);
        Change(next, "Opacity", 0, 1, 430);
        Change(RepositoryOffset, "X", 34 * _travelDirection, 0, 360);
        Change(RepositoryOffset, "Y", 9, 0, 310);
        Change(RepositoryIdentity, "Opacity", replace ? .54 : .10, 1, replace ? 175 : 290);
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
            LauncherLog.Write("appearance", $"仓库切换已直接完成：{error.Message}");
        }
    }

    private void FinishHorizonTransition(bool commit = true)
    {
        if (_horizonMotion is not { } motion) return;
        _horizonMotion = null;
        StopHomeStoryboard(motion);
        if (_spareHorizon is not null) HorizonHost.Children.Remove(_spareHorizon);
        if (commit) CommitNativePalette();
    }
}
