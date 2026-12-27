using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.System;

namespace LauncherVI;

internal enum ShellPage { Home, Launch, Workshop, Settings }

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
    private bool ShellMotion => AnimateHome && !_highContrast && !_startupHomePending
        && !_hiddenInTray && !_themeSurfaceSuspended && Root.IsLoaded;

    private void InitializeShell()
    {
        _links = [NavHome, NavLaunch, NavWorkshop, NavSettings];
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
        };
        TitleBarRight.SizeChanged += (_, _) => ResizeShellBar(Root.ActualWidth);
        CaptionInset.RegisterPropertyChangedCallback(ColumnDefinition.WidthProperty, (_, _) => ResizeShellBar(Root.ActualWidth));
        PreferencesPane.SectionChanged += page => SelectPageMark(page);
        PreferencesPane.Dismissed += (_, _) =>
        {
            FinishPageMotion();
            SelectPageMark(_basePage);
        };
        PreferencesPane.ShellBackRequested += ReturnToPreviousPage;
        PreferencesPane.CommandPaletteRequested += OpenCommandPalette;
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
        Closed += (_, _) =>
        {
            ++_navigationGeneration;
            HideFramePreview();
            FinishPageMotion();
            FinishHorizonTransition();
            if (_navMotion is { } moving) StopHomeStoryboard(moving);
        };
    }

    private void ShellNavigationKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Handled || args.KeyStatus.IsMenuKeyDown || _closed || _startupHomePending ||
            _launchLoadingScreenOpen || _themePlaybackHidesCaption || _customRepositoryDialogOpen ||
            Root.XamlRoot is not { } root || FocusManager.GetFocusedElement(root) is not Button source) return;
        var key = args.Key switch
        {
            VirtualKey.GamepadDPadLeft => VirtualKey.Left,
            VirtualKey.GamepadDPadRight => VirtualKey.Right,
            VirtualKey.GamepadDPadUp => VirtualKey.Up,
            VirtualKey.GamepadDPadDown => VirtualKey.Down,
            _ => args.Key
        };
        if (key is not (VirtualKey.Left or VirtualKey.Right or VirtualKey.Up or VirtualKey.Down)) return;
        if (ShellNeighbor(source, key) is not { } next) return;
        if (next.Focus(FocusState.Keyboard))
        {
            args.Handled = true;
            PlayThemeSound("select");
        }
    }

    private Control? ShellNeighbor(Button source, VirtualKey key)
    {
        // Physical navigation follows the visible strip. _links keeps the stable page IDs for Ctrl+1..4.
        int index = ShellLinks.Children.IndexOf(source);
        if (index >= 0)
        {
            if (key == VirtualKey.Left && index > 0) return ShellLinks.Children[index - 1] as Control;
            if (key == VirtualKey.Right && index + 1 < ShellLinks.Children.Count) return ShellLinks.Children[index + 1] as Control;
            if (key != VirtualKey.Down) return null;
            if (_skinEditorOverlay is { } editor) return editor.Picker.IsEnabled ? editor.Picker : editor.Cancel;
            if (PreferencesPane.IsOpenAndActive) return PreferencesPane.SectionFocusTarget;
            if (MainOverlayOpen) return null;
            if (DatabaseHost.Visibility == Visibility.Visible && _scoutTabs.Count > 0)
                return _scoutTabs[(int)_scoutSection].Tab;
            if (OnLaunchPage) return CurrentShelfButton() ?? ShelfBrowse;
            return LaunchButton.IsEnabled ? LaunchButton : RepositoryPicker.FocusTargetButton;
        }
        if (!OnLaunchPage || MainInteractionBlocked) return null;
        if (DatabaseHost.Visibility == Visibility.Visible)
        {
            int section = _scoutTabs.FindIndex(entry => entry.Tab == source);
            if (section >= 0)
                return key switch
                {
                    VirtualKey.Up => section == 0 ? NavLaunch : _scoutTabs[section - 1].Tab,
                    VirtualKey.Down => section + 1 == _scoutTabs.Count ? DatabaseRefresh : _scoutTabs[section + 1].Tab,
                    VirtualKey.Right when DatabaseSearch.Visibility == Visibility.Visible => DatabaseSearch,
                    _ => null
                };
            if (source == DatabaseRefresh && key == VirtualKey.Up && _scoutTabs.Count > 0) return _scoutTabs[^1].Tab;
        }
        if (source == ShelfBrowse)
            return key switch
            {
                VirtualKey.Up => NavLaunch,
                VirtualKey.Right => HomeGraphics,
                VirtualKey.Down => CurrentShelfButton(),
                _ => null
            };

        // The lists are rebuilt as the selected version changes. Resolve each
        // neighbor from the current children, without retaining recycled items.
        if (source.Parent == ShelfItems)
        {
            int i = ShelfItems.Children.IndexOf(source);
            return key switch
            {
                VirtualKey.Up => i > 0 ? ShelfItems.Children[i - 1] as Control : ShelfBrowse,
                VirtualKey.Down when i >= 0 && i + 1 < ShelfItems.Children.Count => ShelfItems.Children[i + 1] as Control,
                VirtualKey.Right => FirstBuildButton() ?? FirstDockButton,
                _ => null
            };
        }
        if (source.Parent != BuildChoices) return null;
        int slot = BuildChoices.Children.IndexOf(source);
        return key switch
        {
            VirtualKey.Left => slot > 0 ? BuildChoices.Children[slot - 1] as Control : CurrentShelfButton(),
            VirtualKey.Right when slot >= 0 && slot + 1 < BuildChoices.Children.Count => BuildChoices.Children[slot + 1] as Control,
            VirtualKey.Down => FirstDockButton,
            VirtualKey.Up => HomeGraphics,
            _ => null
        };
    }

    private void LocalizeShell()
    {
        string[] titles = ["shellHome", "shellLaunch", "workshopSection", "settings"];
        for (int i = 0; i < _links.Length; i++)
        {
            string label = _text.Get(titles[i]);
            _links[i].Content = label;
            AutomationProperties.SetName(_links[i], label);
            string hint = $"{label}  Ctrl+{i + 1}";
            if (_links[i] == NavSettings)
                hint += $"\n{_text.Get("commandPaletteTitle")}  Ctrl+K\n{_text.Get("taskCenterTitle")}  Ctrl+J";
            ToolTipService.SetToolTip(_links[i], hint);
        }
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
        ShellLinks.Spacing = 2 + 2 * t;
        ShellLinks.Margin = new Thickness(0, inset, 0, inset);
        ShellLinks.MinHeight = 36;
        NavMark.Width = Math.Round(16 + 10 * t);
        double thickness = Math.Round(2 + t);
        if (NavMark.Height != thickness)
        {
            NavMark.Height = thickness;
            LauncherCornerStyle.Apply(NavMark, Border.CornerRadiusProperty, new CornerRadius(1.5));
        }
        AiTitleButton.MaxWidth = ConsoleButton.MaxWidth = 36 + 24 * t;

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
        VersionBadge.Visibility = width < 870 ? Visibility.Collapsed : Visibility.Visible;
        BrandFit.MaxWidth = double.PositiveInfinity;
        TitleBrand.Measure(space);
        double font = 12 + 4 * t;
        double padding = 7 + 9 * t;
        double nav = MeasureLinks(font, padding);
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
        bool move = page != _visiblePage;
        if (move) RememberShellPage(page);
        bool settingsChanged = (_visiblePage == ShellPage.Settings) != (page == ShellPage.Settings);
        _visiblePage = page;
        if (settingsChanged) UpdateWallpaperPlaybackState();
        QueueSkinPresentation();
        // WinUI can apply the parent fade to each child separately. Keep the
        // underlying page arranged for a fast return, but out of the blend.
        Stage.Opacity = page == ShellPage.Home ? 1 : 0;
        // Repository and save settings share the database tab but own the entire content area.
        DatabaseHost.Opacity = page == ShellPage.Launch && !PreferencesPane.IsOpen ? 1 : 0;
        SyncServerPolling();
        SyncShellTitleSurface();
        HideFramePreview();
        for (int i = 0; i < _links.Length; i++)
        {
            var link = _links[i];
            bool selected = (ShellPage)i == page;
            link.Foreground = (Brush)Root.Resources[selected ? "GreetingAccentBrush" : "TextBrush"];
            link.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
            AutomationProperties.SetItemStatus(link, selected ? _text.Get("shellActive") : string.Empty);
        }
        PositionPageMark(move);
    }

    private void PositionPageMark(bool animate)
    {
        if (_links.Length == 0 || _closed || ShellNav.ActualWidth <= 0) return;
        var button = _links[(int)_visiblePage];
        if (!button.IsLoaded || button.ActualWidth <= 0) return;
        double x = button.TransformToVisual(ShellNav).TransformPoint(new(0, 0)).X +
            (button.ActualWidth - NavMark.Width) / 2;
        double previous = NavMotion.X;
        if (_navMotion is { } motion) StopHomeStoryboard(motion);
        NavMotion.X = x;
        if (!animate || !ShellMotion || PagePreset == SkinMotionPreset.None || Math.Abs(x - previous) < 1) return;
        _navMotion = new Storyboard { FillBehavior = FillBehavior.Stop };
        var spec = SkinMotionPolicy.Spec(PagePreset);
        SkinMotionEffects.Tween(_navMotion, NavMotion, "X", previous, x, Math.Min(spec.EnterMs, 250), spec);
        _navMotion.Begin();
    }

    private async void ShellLink_Click(object sender, RoutedEventArgs args)
    {
        if (sender is not Button target) return;
        int index = Array.IndexOf(_links, target);
        if (index >= 0) await NavigateToAsync((ShellPage)index);
    }

    private async Task NavigateToAsync(ShellPage page, ScoutSection? section = null)
    {
        if (_closed || RequiredUpdateBlocking || _startupHomePending || _themePlaybackHidesCaption || _launchLoadingScreenOpen
            || _customRepositoryDialogOpen || PreferencesPane.HasOpenTransientPopup) return;
        int ticket = ++_navigationGeneration;
        HideFramePreview();
        if (RepositoryPicker.IsOpen) RepositoryPickerPanel.Dismiss();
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
        // A rapid second click must not capture the previous home snapshot again.
        if (previous != ShellPage.Home && page != ShellPage.Home) FinishPageMotion();
        var outgoing = direction != 0 && ShellMotion && PagePreset != SkinMotionPreset.None
            ? await _pageCapture.CaptureAsync(ContentViewport) : null;
        if (ticket != _navigationGeneration || _closed || RequiredUpdateBlocking || previous != _visiblePage || _startupHomePending ||
            _themePlaybackHidesCaption || _launchLoadingScreenOpen || _customRepositoryDialogOpen ||
            PreferencesPane.HasOpenTransientPopup) return;
        FinishPageMotion();
        // Opening a section also cancels any previous in-flight dismissal.
        if (page is ShellPage.Workshop or ShellPage.Settings)
        {
            SetMainInteractive(false);
            SetSettingsRailVisible(false, animate: false);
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
        if (changed || page == ShellPage.Launch) SyncDatabasePage(section);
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
        if (direction == 0 || !ShellMotion || preset == SkinMotionPreset.None) return;
        var spec = SkinMotionPolicy.Spec(preset);
        var story = new Storyboard { FillBehavior = FillBehavior.HoldEnd };
        _pageMotion = story;
        try
        {
            double distance = direction * Math.Clamp(ContentViewport.ActualWidth * .08, 44, 112);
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
                SkinMotionEffects.Tween(story, _outgoingPage, "Opacity", 1, 0, spec.ExitMs, spec);
            }
            var incoming = PageTransform();
            PageMotionHost.RenderTransform = incoming;
            Move(incoming, entering: true);
            SkinMotionEffects.Tween(story, PageMotionHost, "Opacity", outgoing is null ? .48 : .12, 1,
                preset == SkinMotionPreset.Native ? 230 : spec.EnterMs, spec);

            CompositeTransform PageTransform() => new()
            {
                CenterX = ContentViewport.ActualWidth / 2,
                CenterY = ContentViewport.ActualHeight / 2
            };

            void Move(CompositeTransform transform, bool entering)
            {
                int ms = entering ? spec.EnterMs : preset == SkinMotionPreset.Native ? 250 : spec.ExitMs;
                double travel = entering ? distance : -distance * .72;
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
