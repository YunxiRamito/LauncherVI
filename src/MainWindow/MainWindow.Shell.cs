using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.System;

namespace LauncherVI;

// Stable keyboard IDs. The physical order is defined by ShellLinks and the active skin.
internal enum ShellPage { Home, Launch, Workshop, Settings, Multiplayer }

// Centre the three page titles in the same row as the workshop tabs.
internal static class ShellPageHeader
{
    internal const double Left = 24;
    internal const double RowHeight = 40;
    internal static double Top(bool shortPane) => shortPane ? 4 : 12;
    internal static double DetailTop(bool shortPane) => shortPane ? 10 : 28;
}

// Both navigation levels reuse their live controls. Keep only the departing
// frame and never queue captures behind a slow graphics device.
internal sealed class PageFrameCapture
{
    private bool _capturingPage;
    internal async Task<RenderTargetBitmap?> CaptureAsync(FrameworkElement viewport, int timeoutMs = 36)
    {
        if (_capturingPage || viewport.ActualWidth < 1 ||
            viewport.ActualHeight < 1) return null;
        _capturingPage = true;
        var capture = RenderPageAsync();
        return await Task.WhenAny(capture, Task.Delay(timeoutMs)) == capture ? await capture : null;

        async Task<RenderTargetBitmap?> RenderPageAsync()
        {
            try
            {
                double width = viewport.ActualWidth, height = viewport.ActualHeight;
                double scale = Math.Min(viewport.XamlRoot?.RasterizationScale ?? 1,
                    Math.Min(1920 / width, 1200 / height));
                var frame = new RenderTargetBitmap();
                await frame.RenderAsync(viewport, Math.Max(1, (int)(width * scale)), Math.Max(1, (int)(height * scale)));
                return frame.PixelWidth > 0 && frame.PixelHeight > 0 ? frame : null;
            }
            catch (Exception error) when (error is InvalidOperationException or ArgumentException or
                System.Runtime.InteropServices.COMException or OperationCanceledException or OutOfMemoryException)
            {
                return null;
            }
            finally { _capturingPage = false; }
        }
    }
}

public sealed partial class MainWindow
{
    private ShellPage _basePage, _visiblePage;
    private bool OnLaunchPage => _basePage == ShellPage.Launch;
    private int _navigationGeneration;
    private Storyboard? _navMotion, _pageMotion;
    private Image? _outgoingPage;
    private readonly PageFrameCapture _pageCapture = new();
    private Button[] _links = [];
    // Restore the page by making its XAML link visible. Ctrl+1..4 keep their stable IDs.
    private bool MultiplayerPageEnabled => NavMultiplayer.Visibility == Visibility.Visible;
    private bool ShellMotion => AnimateHome && !_highContrast && !_startupHomePending
        && !_hiddenInTray && !_themeSurfaceSuspended && Root.IsLoaded;

    private void InitializeShell()
    {
        _links = MultiplayerPageEnabled
            ? [NavHome, NavLaunch, NavWorkshop, NavSettings, NavMultiplayer]
            : [NavHome, NavLaunch, NavWorkshop, NavSettings];
        for (int i = 0; i < _links.Length; i++)
        {
            var button = _links[i];
            var shortcut = new KeyboardAccelerator
            {
                Key = (VirtualKey)((int)VirtualKey.Number1 + i),
                Modifiers = VirtualKeyModifiers.Control
            };
            shortcut.Invoked += (_, args) =>
            {
                if (!ShellOwnsShortcut()) args.Handled = true;
            };
            button.KeyboardAccelerators.Add(shortcut);
            button.SizeChanged += (_, _) => PositionPageMark(false);
        }
        ShellNav.SizeChanged += (_, _) => { PositionPageMark(false); UpdateTitleHitRegions(); };
        NavMark.SizeChanged += (_, _) => PositionPageMark(false);
        Root.SizeChanged += (_, args) =>
        {
            HideFramePreview();
            ResizeShellBar(args.NewSize.Width);
            if (_mountedLayout is { } layout && layout.Pack.Skin is { } skin)
            {
                var bar = SkinLayoutXml.ResolveLayout(skin.NavigationBars, "navigation." + layout.Page);
                if (layout.Left != CanShowSideNavigation(bar)) QueueSkinPresentation();
            }
        };
        TitleBarRight.SizeChanged += (_, _) => ResizeShellBar(Root.ActualWidth);
        CaptionInset.RegisterPropertyChangedCallback(ColumnDefinition.WidthProperty, (_, _) => ResizeShellBar(Root.ActualWidth));
        PreferencesPane.SectionChanged += SelectPageMark;
        _modules.Core.OnClose("settings.SectionChanged", () => PreferencesPane.SectionChanged -= SelectPageMark);
        PreferencesPane.ClosedNotifications.Subscribe(_modules.Core, "settings.navigation", _ =>
        {
            FinishPageMotion();
            SelectPageMark(_basePage);
        });
        PreferencesPane.ShellBackRequested += ReturnToPreviousPage;
        _modules.Core.OnClose("settings.ShellBackRequested", () => PreferencesPane.ShellBackRequested -= ReturnToPreviousPage);
        PreferencesPane.CommandPaletteRequested += OpenCommandPalette;
        _modules.Core.OnClose("settings.CommandPaletteRequested", () => PreferencesPane.CommandPaletteRequested -= OpenCommandPalette);
        RepositoryPickerPanel.CatalogChanged += InvalidateShelf;
        RepositoryPickerPanel.BeforeShow += () =>
        {
            if (!_pickerPalettePending || _closed) return;
            ApplyRepositoryPickerPalette(_shellPalette, _highContrast);
        };
        InitializeFramePreview();
        Root.PreviewKeyDown += ShellShortcutKeyDown;
        Root.PointerPressed += ShellBackPointerPressed;
        Root.PreviewKeyDown += ShellNavigationKeyDown;
        Activated += (_, args) =>
        {
            if (args.WindowActivationState == WindowActivationState.Deactivated) HideFramePreview();
        };
        RepositoryPickerPanel.Dismissed += (_, _) => MultiplayerRepositoryClosed();
        _modules.GameLaunch.OnClose("multiplayer.page", LeaveMultiplayerPage);
        _modules.Core.OnClose("Shell", () =>
        {
            ++_navigationGeneration;
            HideFramePreview();
            FinishPageMotion();
            FinishHorizonTransition();
            if (_navMotion is { } moving) StopHomeStoryboard(moving);
        });
    }

    private static VirtualKey ShellDirectionKey(VirtualKey key) => key switch
    {
        VirtualKey.GamepadDPadLeft or VirtualKey.GamepadLeftThumbstickLeft => VirtualKey.Left,
        VirtualKey.GamepadDPadRight or VirtualKey.GamepadLeftThumbstickRight => VirtualKey.Right,
        VirtualKey.GamepadDPadUp or VirtualKey.GamepadLeftThumbstickUp => VirtualKey.Up,
        VirtualKey.GamepadDPadDown or VirtualKey.GamepadLeftThumbstickDown => VirtualKey.Down,
        _ => key
    };

    private void ShellNavigationKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Handled || args.KeyStatus.IsMenuKeyDown || _closed || _startupHomePending ||
            _launchLoadingScreenOpen || _themePlaybackHidesCaption || _customRepositoryDialogOpen ||
            Root.XamlRoot is not { } root || FocusManager.GetFocusedElement(root) is not Button source) return;
        var key = ShellDirectionKey(args.Key);
        if (key is not (VirtualKey.Left or VirtualKey.Right or VirtualKey.Up or VirtualKey.Down) ||
            _spatialControls.Contains(source) || (source.Parent != ShellLinks &&
                (_visiblePage is not (ShellPage.Launch or ShellPage.Multiplayer) || MainInteractionBlocked)) ||
            !CanReceiveShellFocus(source) || !ShellOwnsShortcut()) return;
        if (ShellNeighbor(source, key) is not { } next)
        {
            // Do not let the default XY search wrap from the outer edge into the opposite page.
            if ((source.Parent == ShellLinks && (SideNavigationActive || key is VirtualKey.Up or VirtualKey.Down)) ||
                (BottomNavigationActive && key == VirtualKey.Up && _scoutTabs.Any(tab => tab.Tab == source)))
                args.Handled = true;
            return;
        }
        if (next.Focus(FocusState.Keyboard))
        {
            RememberShellEntry(source, next);
            args.Handled = true;
            PlayThemeSound("select");
        }
    }

    // Never keep recycled database or shelf controls alive. A new page navigation cancels
    // the return target, while moving sideways between unactivated links preserves it.
    private (int Navigation, WeakReference<Control> Target)? _shellEntry;

    private void RememberShellEntry(Control from, Control to)
    {
        if (to.Parent == ShellLinks && from.Parent != ShellLinks)
            _shellEntry = (_navigationGeneration, new WeakReference<Control>(from));
        else if (from.Parent == ShellLinks && to.Parent != ShellLinks)
            _shellEntry = null;
    }

    private Button? ActiveShellLink => AvailableButton(_links.ElementAtOrDefault((int)_visiblePage))
        ?? ShellLinks.Children.OfType<Button>().FirstOrDefault(CanReceiveShellFocus);

    private Button? AdjacentButton(Panel panel, Button current, int step)
    {
        int position = panel.Children.IndexOf(current);
        if (position < 0) return null;
        for (int i = position + step; i >= 0 && i < panel.Children.Count; i += step)
            if (panel.Children[i] is Button item && CanReceiveShellFocus(item)) return item;
        return null;
    }

    private Button? ReachableShelfButton() =>
        !OnLaunchPage || Stage.Visibility != Visibility.Visible || LaunchShelf.Visibility != Visibility.Visible ? null
        : AvailableButton(CurrentShelfButton()) ?? ShelfItems.Children.OfType<Button>().FirstOrDefault(CanReceiveShellFocus);

    private Button? ReachableBuildButton() =>
        !OnLaunchPage || Stage.Visibility != Visibility.Visible || LaunchBuilds.Visibility != Visibility.Visible ? null
        : AvailableButton(FirstBuildButton()) ?? BuildChoices.Children.OfType<Button>().FirstOrDefault(CanReceiveShellFocus);

    private Control? ShellNeighbor(Button source, VirtualKey key)
    {
        // Physical navigation follows the visible strip. _links keeps the stable page IDs for Ctrl+1..5.
        if (source.Parent == ShellLinks)
        {
            if (key == (SideNavigationActive ? VirtualKey.Up : VirtualKey.Left)) return AdjacentButton(ShellLinks, source, -1);
            if (key == (SideNavigationActive ? VirtualKey.Down : VirtualKey.Right)) return AdjacentButton(ShellLinks, source, 1);
            if (key != (SideNavigationActive ? VirtualKey.Right : BottomNavigationActive ? VirtualKey.Up : VirtualKey.Down)) return null;
            if (_skinEditorOverlay is { } editor) return editor.Picker.IsEnabled ? editor.Picker : editor.Cancel;
            if (PreferencesPane.IsOpenAndActive) return PreferencesPane.SectionFocusTarget;
            if (MainOverlayOpen) return null;
            if (_shellEntry is { } entry && entry.Navigation == _navigationGeneration &&
                entry.Target.TryGetTarget(out var previous) && CanReceiveShellFocus(previous)) return previous;
            if (_visiblePage == ShellPage.Multiplayer) return MultiplayerEdgeButton();
            if (DatabaseHost.Visibility == Visibility.Visible)
                return AvailableButton(_scoutTabs.ElementAtOrDefault((int)_scoutSection).Tab)
                    ?? _scoutTabs.Select(item => item.Tab).FirstOrDefault(CanReceiveShellFocus) ?? AvailableButton(DatabaseRefresh);
            if (OnLaunchPage) return ReachableShelfButton() ?? AvailableButton(ShelfBrowse);
            return BottomNavigationActive ? HomeActionTarget ?? FirstDockButton ?? HomeMenuTarget
                : HomeMenuTarget ?? HomeActionTarget ?? FirstDockButton;
        }
        if (_visiblePage == ShellPage.Multiplayer && !MainInteractionBlocked)
        {
            if (_mpView == MultiplayerView.Choice)
            {
                if (source == MpOfficial && key == VirtualKey.Right) return AvailableButton(MpExplore);
                if (source == MpExplore && key == VirtualKey.Left) return AvailableButton(MpOfficial);
            }
            var edge = SideNavigationActive ? VirtualKey.Left : BottomNavigationActive ? VirtualKey.Down : VirtualKey.Up;
            if (key != edge) return null;
            return source == MultiplayerEdgeButton() || (_mpView == MultiplayerView.Choice && source == MpExplore)
                ? ActiveShellLink : null;
        }
        if (!OnLaunchPage || MainInteractionBlocked) return null;
        if (SideNavigationActive && key == VirtualKey.Left &&
            (_scoutTabs.Any(t => t.Tab == source) || source == DatabaseRefresh || source == ShelfBrowse || source.Parent == ShelfItems))
            return ActiveShellLink;
        if (DatabaseHost.Visibility == Visibility.Visible)
        {
            var tabs = _scoutTabs.Select(entry => entry.Tab).Where(CanReceiveShellFocus).ToArray();
            int section = Array.IndexOf(tabs, source);
            if (section >= 0)
                return key switch
                {
                    VirtualKey.Up when section > 0 => tabs[section - 1],
                    VirtualKey.Up when !DetachedNavigation => ActiveShellLink,
                    VirtualKey.Down when section + 1 < tabs.Length => tabs[section + 1],
                    VirtualKey.Down => AvailableButton(DatabaseRefresh) ?? (BottomNavigationActive ? ActiveShellLink : null),
                    VirtualKey.Right when CanReceiveShellFocus(DatabaseSearch) => DatabaseSearch,
                    _ => null
                };
            if (source == DatabaseRefresh && key == VirtualKey.Up) return tabs.LastOrDefault();
            if (source == DatabaseRefresh && key == VirtualKey.Down && BottomNavigationActive) return ActiveShellLink;
            return null;
        }
        if (source == ShelfBrowse)
            return key switch
            {
                VirtualKey.Up when !DetachedNavigation => ActiveShellLink,
                VirtualKey.Right => HomeMenuTarget ?? ReachableBuildButton() ?? FirstDockButton,
                VirtualKey.Down => ReachableShelfButton() ?? (BottomNavigationActive ? ActiveShellLink : null),
                _ => null
            };

        if (source.Parent == ShelfItems)
            return key switch
            {
                VirtualKey.Up => AdjacentButton(ShelfItems, source, -1) ?? AvailableButton(ShelfBrowse),
                VirtualKey.Down => AdjacentButton(ShelfItems, source, 1) ?? (BottomNavigationActive ? ActiveShellLink : null),
                VirtualKey.Right => ReachableBuildButton() ?? FirstDockButton,
                _ => null
            };
        if (source.Parent != BuildChoices) return null;
        return key switch
        {
            VirtualKey.Left => AdjacentButton(BuildChoices, source, -1) ?? ReachableShelfButton(),
            VirtualKey.Right => AdjacentButton(BuildChoices, source, 1),
            VirtualKey.Down => FirstDockButton,
            VirtualKey.Up => HomeMenuTarget ?? (DetachedNavigation ? null : ActiveShellLink),
            _ => null
        };
    }

    // Skip the surrounding ScrollViewer when entering from a keyboard or gamepad.
    private Button? MultiplayerEdgeButton() => _mpView switch
    {
        MultiplayerView.Choice => AvailableButton(MpOfficial) ?? AvailableButton(MpExplore),
        MultiplayerView.Official when BottomNavigationActive => AvailableButton(MultiplayerJoin) ?? AvailableButton(MultiplayerPicker),
        MultiplayerView.Explore when BottomNavigationActive => AvailableButton(MpConnect) ?? AvailableButton(MpBack),
        _ => AvailableButton(MpBack)
    };

    private bool _shellIconsOnly;

    private LauncherThemePack? _shellArtPack;
    private bool _shellArtVisible;
    private void RefreshShellArtwork(double width)
    {
        var pack = ActiveSkinPack;
        if (pack?.Skin?.SlotIcons.Keys.Any(key => key.StartsWith("navigation.", StringComparison.Ordinal)) != true)
            pack = null;
        bool visible = pack is not null && (SideNavigationActive || width >= 870);
        if (ReferenceEquals(_shellArtPack, pack) && _shellArtVisible == visible) return;
        _shellArtPack = pack;
        _shellArtVisible = visible;
        SetShellLabels(SideNavigationActive);
    }

    private void SetShellLabels(bool vertical, bool iconsOnly = false)
    {
        _shellIconsOnly = iconsOnly;
        string[] titles = ["shellHome", "shellLaunch", "workshopSection", "settings", "shellMultiplayer"];
        string[] slots = ["navigation.home", "navigation.database", "navigation.workshop", "navigation.settings", "navigation.multiplayer"];
        string[] glyphs = ["\uE80F", "\uE9D9", "\uE719", "\uE713", "\uE716"];
        for (int i = 0; i < _links.Length; i++)
        {
            string label = _text.Get(titles[i]);
            var art = _shellArtVisible ? SkinSlotArt.Create(_shellArtPack, slots[i], glyphs[i], 27) : null;
            if (art is not null)
            {
                var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
                row.Children.Add(art);
                if (!iconsOnly) row.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center });
                _links[i].Content = row;
            }
            else if (vertical || iconsOnly)
            {
                var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
                row.Children.Add(new FontIcon { Glyph = glyphs[i], FontSize = 16,
                    FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets") });
                if (!iconsOnly) row.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center });
                _links[i].Content = row;
            }
            else _links[i].Content = label;
            AutomationProperties.SetName(_links[i], label);
            string hint = $"{label}  Ctrl+{i + 1}";
            if (_links[i] == NavSettings)
                hint += $"\n{_text.Get("commandPaletteTitle")}  Ctrl+K\n{_text.Get("taskCenterTitle")}  Ctrl+J";
            ToolTipService.SetToolTip(_links[i], hint);
        }
    }

    private void LocalizeShell()
    {
        SetShellLabels(SideNavigationActive);
        ShelfTitle.Text = _text.Get("shellProjects");
        BuildsTitle.Text = _text.Get("shellVersions");
        var browse = _text.Get("shellBrowse");
        AutomationProperties.SetName(ShelfBrowse, browse);
        ToolTipService.SetToolTip(ShelfBrowse, browse);
        SelectPageMark(_visiblePage);
        InvalidateShelf();
        ResizeShellBar(Root.ActualWidth);
    }

    private void ResizeShellBar(double width)
    {
        if (_closed || width <= 0) return;
        RefreshShellArtwork(width);
        // Root is already in DIPs. Keep the native caption slots intact, even on high-DPI monitors.
        double horizontal = Math.Clamp((width - 630) / 560, 0, 1);
        double vertical = Root.ActualHeight > 0 ? Math.Clamp((Root.ActualHeight - 350) / 250, 0, 1) : 1;
        double t = Math.Min(horizontal, vertical);
        double gutter = Math.Round(12 + 4 * t);
        double inset = Math.Round(6 + 2 * t);
        TitleBarContainer.MinHeight = Math.Round(48 + 8 * t);
        TitleBarContent.Margin = new Thickness(gutter, 0, 0, 0);
        TitleBarContent.ColumnSpacing = 6 + 5 * t;
        ShellBrand.FontSize = 15 + 6 * t;
        ShellLinks.Spacing = SideNavigationActive ? 6 : 2 + 2 * t;
        ShellLinks.Margin = new Thickness(0, inset, 0, inset);
        ShellLinks.MinHeight = 36;
        double markerLength = Math.Round(16 + 10 * t);
        double thickness = Math.Round(2 + t);
        NavMark.Width = SideNavigationActive ? thickness : markerLength;
        double markerHeight = SideNavigationActive ? markerLength : thickness;
        if (NavMark.Height != markerHeight)
        {
            NavMark.Height = markerHeight;
            LauncherCornerStyle.Apply(NavMark, Border.CornerRadiusProperty, new CornerRadius(1.5));
        }
        AiTitleButton.MaxWidth = MoreButton.MaxWidth = 36 + 24 * t;

        // Measure the localized links without the previous frame's column constraints.
        var space = new Windows.Foundation.Size(double.PositiveInfinity, TitleBarContainer.MinHeight);
        double MeasureLinks(double font, double padding)
        {
            foreach (var link in _links)
            {
                link.FontSize = font;
                link.Padding = new Thickness(padding, 0, padding, 0);
                link.MinWidth = 32 + 14 * t;
            }
            ShellNav.Measure(space);
            return Math.Ceiling(ShellNav.DesiredSize.Width);
        }

        TitleBarRight.Measure(space);
        double tools = Math.Ceiling(TitleBarRight.DesiredSize.Width);
        TitleBar.ColumnDefinitions[2].MinWidth = tools;
        double available = width - CaptionInset.Width.Value - tools;
        double fixedLeft = gutter + TitleBarContent.ColumnSpacing;
        // At high DPI translated labels may no longer fit even without the brand.
        // Keep shortcut tooltips and screen-reader names on the compact strip.
        bool iconsOnly = !DetachedNavigation && available - fixedLeft < 340;
        if (iconsOnly != _shellIconsOnly) SetShellLabels(SideNavigationActive, iconsOnly);
        VersionBadge.Visibility = width < 870 ? Visibility.Collapsed : Visibility.Visible;
        BrandFit.MaxWidth = double.PositiveInfinity;
        TitleBrand.Measure(space);
        double font = 12 + 4 * t;
        double padding = 7 + 9 * t;
        if (SideNavigationActive)
        {
            foreach (var link in _links)
            {
                link.FontSize = 15;
                link.MinWidth = 0;
                link.Padding = new Thickness(10, 0, 5, 0);
            }
            TitleBar.ColumnDefinitions[0].Width = new GridLength(1, GridUnitType.Star);
            UpdateTitleHitRegions();
            return;
        }
        double nav = MeasureLinks(font, padding);
        if (BottomNavigationActive)
        {
            if (nav > width - 36) MeasureLinks(12, 2);
            TitleBar.ColumnDefinitions[0].Width = new GridLength(1, GridUnitType.Star);
            UpdateTitleHitRegions();
            return;
        }
        // Keep long labels clear of the brand and window tools.
        double budget = Math.Floor(available - fixedLeft - TitleBrand.DesiredSize.Width) - 16;
        if (nav > budget && VersionBadge.Visibility == Visibility.Visible)
        {
            VersionBadge.Visibility = Visibility.Collapsed;
            TitleBrand.Measure(space);
            budget = Math.Floor(available - fixedLeft - TitleBrand.DesiredSize.Width) - 16;
        }
        if (nav > budget)
            nav = MeasureLinks(font, Math.Max(2, padding - Math.Ceiling((nav - budget) / (2 * _links.Length))));
        if (nav > budget)
            nav = MeasureLinks(12, 2);
        if (nav > budget)
        {
            // Keep the wordmark in the remaining space, even with long translations.
            BrandFit.MaxWidth = Math.Max(0, Math.Floor(available - fixedLeft - nav));
            TitleBrand.Measure(space);
        }

        // Balance the space between the wordmark and tools in compact windows. Gradually
        // return to the window centre once both sides have space for the full commands.
        double start = Math.Ceiling(fixedLeft + TitleBrand.DesiredSize.Width);
        double end = Math.Max(start, Math.Floor(available - nav));
        double balanced = (start + end) / 2;
        double centered = Math.Clamp((width - nav) / 2, start, end);
        TitleBar.ColumnDefinitions[0].Width = new GridLength(Math.Round(balanced + (centered - balanced) * horizontal));
        UpdateTitleHitRegions();
    }

    private void SelectPageMark(ShellPage page)
    {
        if (page == ShellPage.Multiplayer && !MultiplayerPageEnabled) return;
        bool move = page != _visiblePage;
        if (move) RememberShellPage(page);
        if (move && _visiblePage == ShellPage.Multiplayer) LeaveMultiplayerPage();
        bool settingsChanged = (_visiblePage == ShellPage.Settings) != (page == ShellPage.Settings);
        _visiblePage = page;
        if (settingsChanged) UpdateWallpaperPlaybackState();
        QueueSkinPresentation();
        // WinUI can apply the parent fade to each child separately. Keep the
        // underlying page arranged for a fast return, but out of the blend.
        Stage.Opacity = page == ShellPage.Home ? 1 : 0;
        MultiplayerPane.Visibility = page == ShellPage.Multiplayer ? Visibility.Visible : Visibility.Collapsed;
        MultiplayerPane.IsHitTestVisible = page == ShellPage.Multiplayer && !MainInteractionBlocked;
        if (page == ShellPage.Multiplayer) RefreshMultiplayerPage();
        // Repository and save settings share the database tab but own the entire content area.
        DatabaseHost.Opacity = page == ShellPage.Launch && !PreferencesPane.IsOpen ? 1 : 0;
        DatabaseHost.IsHitTestVisible = page == ShellPage.Launch &&
            !PreferencesPane.IsOpen && !MainInteractionBlocked;
        SyncServerPolling();
        SyncShellTitleSurface();
        HideFramePreview();
        // Restore the old title scope before applying the destination's active tab.
        SyncPosterTitle();
        for (int i = 0; i < _links.Length; i++)
        {
            var link = _links[i];
            bool selected = (ShellPage)i == page;
            if (!PosterTitle || DetachedNavigation || _mpTitle is null)
                link.Foreground = (Brush)Root.Resources[selected ? "GreetingAccentBrush" : "TextBrush"];
            link.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
            AutomationProperties.SetItemStatus(link, selected ? _text.Get("shellActive") : string.Empty);
        }
        // A same-page refresh rewrites the native foreground without remounting the layout.
        if (!move && _skinStyleScope is not null) RefreshSkinVisuals();
        PositionPageMark(move);
    }

    private void PositionPageMark(bool animate)
    {
        if (_links.Length == 0 || _closed || ShellNav.ActualWidth <= 0) return;
        var button = _links[(int)_visiblePage];
        if (!button.IsLoaded || button.ActualWidth <= 0) return;
        var position = button.TransformToVisual(ShellNav).TransformPoint(new(0, 0));
        bool vertical = SideNavigationActive;
        double target = vertical ? position.Y + (button.ActualHeight - NavMark.Height) / 2
            : position.X + (button.ActualWidth - NavMark.Width) / 2;
        double previous = vertical ? NavMotion.Y : NavMotion.X;
        if (_navMotion is { } motion) StopHomeStoryboard(motion);
        NavMotion.X = vertical ? 0 : target;
        NavMotion.Y = vertical ? target : 0;
        if (!animate || !ShellMotion || PagePreset == SkinMotionPreset.None || Math.Abs(target - previous) < 1) return;
        _navMotion = new Storyboard { FillBehavior = FillBehavior.Stop };
        var spec = SkinMotionPolicy.Spec(PagePreset);
        SkinMotionEffects.Tween(_navMotion, NavMotion, vertical ? "Y" : "X", previous, target, PagePreset == SkinMotionPreset.Native ? 167 : Math.Min(spec.EnterMs, 250), spec);
        _navMotion.Begin();
    }

    private void ShellLink_Click(object sender, RoutedEventArgs args) =>
        _ = _modules.Core.RunAsync("ShellLink_Click", () => ShellLinkAsync(sender));

    private async Task ShellLinkAsync(object sender)
    {
        if (sender is not Button target) return;
        int index = Array.IndexOf(_links, target);
        if (index >= 0) await NavigateToAsync((ShellPage)index);
    }

    private async Task NavigateToAsync(ShellPage page, ScoutSection? section = null)
    {
        if (page == ShellPage.Multiplayer && !MultiplayerPageEnabled) return;
        if (_closed || RequiredUpdateBlocking || _startupHomePending || _themePlaybackHidesCaption || _launchLoadingScreenOpen
            || _customRepositoryDialogOpen || PreferencesPane.HasOpenTransientPopup) return;
        int ticket = ++_navigationGeneration;
        if (!MpVisible && page != ShellPage.Multiplayer) ReleasePoster();
        HideFramePreview();
        if (RepositoryPicker.IsOpen) RepositoryPickerPanel.Dismiss();
        if (SavePickerPanel.IsOpen) SavePickerPanel.Dismiss();
        if (ConsolePane.IsOpen) ConsolePane.Dismiss();
        if (AiChatDrawer.IsOpen) AiChatDrawer.Dismiss();
        if (ParamsFlyout.IsOpen) ParamsFlyout.Dismiss();
        ShellPage previous = _visiblePage;
        int direction = ShellLinks.Children.IndexOf(_links[(int)page])
            .CompareTo(ShellLinks.Children.IndexOf(_links[(int)previous]));
        if (direction == 0 && PreferencesPane.IsOpenAndActive && page is ShellPage.Workshop or ShellPage.Settings)
        {
            if (page == ShellPage.Workshop || PreferencesPane.IsSettingsOverview) return;
            FinishPageMotion();
            PreferencesPane.ShowCategoryList();
            return;
        }
        // Settle the previous transition before capturing the next outgoing frame.
        FinishPageMotion();
        if (direction != 0) StopEntrance(DatabaseBody);
        // The full-bleed host lives outside ContentViewport. Arrange it invisibly
        // while the departing page is still live. Never wait for a directory request.
        bool enteringPoster = direction != 0 && page == ShellPage.Multiplayer && !_highContrast;
        Task? firstPaint = enteringPoster ? MountPoster()?.FirstPaint : null;
        var departing = direction != 0 && ShellMotion && PagePreset != SkinMotionPreset.None
            ? _pageCapture.CaptureAsync(ContentViewport) : null;
        if (firstPaint is { IsCompleted: false })
            await Task.WhenAny(firstPaint, Task.Delay(350));
        var outgoing = departing is null ? null : await departing;
        if (ticket != _navigationGeneration || _closed || RequiredUpdateBlocking || previous != _visiblePage || _startupHomePending ||
            _themePlaybackHidesCaption || _launchLoadingScreenOpen || _customRepositoryDialogOpen ||
            PreferencesPane.HasOpenTransientPopup)
        {
            if (enteringPoster && ticket == _navigationGeneration && !MpVisible) ReleasePoster();
            return;
        }
        FinishPageMotion();
        // Opening a section also cancels any previous in-flight dismissal.
        if (page is ShellPage.Workshop or ShellPage.Settings)
        {
            SetMainInteractive(false);
            PreferencesPane.Open(_links[(int)page], SuppressPageMotion, _text.Get,
                page == ShellPage.Workshop ? "workshopSection" : null, shellTransition: true);
            AnimatePage(direction, outgoing);
            return;
        }
        // Prepare the destination under the outgoing surface before it fades.
        // Otherwise the last base page shows through and its tab briefly lights up.
        bool dismissing = PreferencesPane.IsOpen;
        bool changed = _basePage != page;
        _basePage = page;
        if (changed || (page == ShellPage.Launch && section.HasValue)) SyncDatabasePage(section);
        else if (page == ShellPage.Launch) SyncDatabaseSources();
        if (changed) RefreshSelectedFps();
        SelectPageMark(page);
        if (changed)
        {
            SetShellBrushes();
            HomeWidgets.Visibility = OnLaunchPage ? Visibility.Collapsed : Visibility.Visible;
            LaunchShelf.Visibility = OnLaunchPage ? Visibility.Visible : Visibility.Collapsed;
            HomeProfile.Visibility = OnLaunchPage ? Visibility.Collapsed : Visibility.Visible;
            UpdateLayoutWidth(ScaledContent.Width);
            RenderRepositorySelection();
            ApplyOverlayVisibility();
            _spatialCentersValid = false;
            UpdateFocusTargets();
        }
        if (dismissing && !await PreferencesPane.DismissAsync(shellTransition: true)) return;
        if (ticket != _navigationGeneration || _closed || _themePlaybackHidesCaption || _launchLoadingScreenOpen) return;
        RefreshMainInteractive();
        _links[(int)page].Focus(FocusState.Programmatic);
        AnimatePage(direction, outgoing);
    }

    private static void ShellTween(Storyboard story, DependencyObject target, string property,
        double from, double to, int ms)
    {
        var animation = new DoubleAnimation
        {
            From = from, To = to, Duration = TimeSpan.FromMilliseconds(ms),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        Storyboard.SetTarget(animation, target);
        Storyboard.SetTargetProperty(animation, property);
        story.Children.Add(animation);
    }

    private void AnimatePage(int direction, RenderTargetBitmap? outgoing)
    {
        var preset = PagePreset;
        if (direction == 0) return;
        bool animate = ShellMotion && preset != SkinMotionPreset.None;
        bool blendPoster = false;
        if (MpVisible && _mpPoster is { } poster)
        {
            if (poster.FirstPaint.IsCompleted)
            {
                MpArtHost.OpacityTransition = null;
                MpArtHost.Opacity = 1;
                blendPoster = animate && PosterMotionEnabled;
            }
            else _ = _modules.Theme.RunAsync("multiplayer.poster.reveal", () => RevealLatePosterAsync(poster));
        }
        if (!animate) return;
        var spec = SkinMotionPolicy.Spec(preset);
        var story = new Storyboard { FillBehavior = FillBehavior.HoldEnd };
        _pageMotion = story;
        try
        {
            double distance = direction * Math.Clamp(ContentViewport.ActualWidth * .04, 24, 56);
            if (outgoing is not null)
            {
                var oldOffset = PageTransform();
                _outgoingPage = new Image
                {
                    Source = outgoing, Stretch = Stretch.Fill, IsHitTestVisible = false, Opacity = 0,
                    RenderTransform = oldOffset, HorizontalAlignment = HorizontalAlignment.Stretch,
                    VerticalAlignment = VerticalAlignment.Stretch
                };
                AutomationProperties.SetAccessibilityView(_outgoingPage, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
                ContentViewport.Children.Add(_outgoingPage);
                Move(oldOffset, entering: false);
                SkinMotionEffects.Tween(story, _outgoingPage, "Opacity", 1, 0, preset == SkinMotionPreset.Native ? 150 : spec.ExitMs, spec);
            }
            var incoming = PageTransform();
            PageMotionHost.RenderTransform = incoming;
            Move(incoming, entering: true);
            int enterMs = preset == SkinMotionPreset.Native ? 167 : spec.EnterMs;
            SkinMotionEffects.Tween(story, PageMotionHost, "Opacity", outgoing is null ? .65 : .20, 1, enterMs, spec);
            if (blendPoster)
                SkinMotionEffects.Tween(story, MpArtHost, "Opacity", 0, 1, enterMs, spec);

            CompositeTransform PageTransform() => new()
            {
                CenterX = ContentViewport.ActualWidth / 2,
                CenterY = ContentViewport.ActualHeight / 2
            };

            void Move(CompositeTransform transform, bool entering)
            {
                int ms = preset == SkinMotionPreset.Native ? (entering ? 250 : 167) : (entering ? spec.EnterMs : spec.ExitMs);
                double travel = entering ? distance : -distance * .60;
                Axis("TranslateX", 0, travel * spec.X);
                Axis("TranslateY", 0, travel * spec.Y);
                Axis("ScaleX", 1, spec.Scale);
                Axis("ScaleY", 1, spec.Scale);
                void Axis(string property, double resting, double moving) =>
                    SkinMotionEffects.Tween(story, transform, property, entering ? moving : resting,
                        entering ? resting : moving, ms, spec);
            }
            story.Completed += (_, _) =>
            {
                if (ReferenceEquals(_pageMotion, story)) FinishPageMotion();
            };
            story.Begin();
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            FinishPageMotion();
        }
    }

    private void FinishPageMotion()
    {
        if (_pageMotion is not { } motion) return;
        _pageMotion = null;
        if (_outgoingPage is { } outgoing)
        {
            _outgoingPage = null;
            ContentViewport.Children.Remove(outgoing);
            outgoing.Source = null;
        }
        StopHomeStoryboard(motion);
        if (_visiblePage == ShellPage.Home) QueueSyncOverlayGeometry();
    }
}
