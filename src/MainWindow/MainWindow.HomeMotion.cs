using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Windowing;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.Foundation;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private Storyboard? _homeMotion;
    private Storyboard? _widgetMotion;
    private bool _startupHomePending;

    private WelcomePlan _welcome;
    private bool WelcomeShowTheme => _welcome.Theme;
    private bool WelcomeShowScout => _welcome.Scout;
    private bool WelcomeShowDirectory => _welcome.Directory;

    private static void MarkWelcomePageSeen(string page)
    {
        if (LauncherRuntime.Settings.WelcomeSeen.Add(page))
            LauncherRuntime.Save();
    }

    private void CompleteWelcomePages()
    {
        var settings = LauncherRuntime.Settings;
        _welcome.Complete(settings.WelcomeSeen);
        settings.WelcomePending = false;
        LauncherRuntime.Save();
    }

    private void PlanWelcome()
    {
        var settings = LauncherRuntime.Settings;
        var seen = settings.WelcomeSeen;
        int before = seen.Count;
        bool themeUsed = !seen.Contains("theme") && (
            _installedThemePacks.Count != 0 || !string.IsNullOrEmpty(_appearance.ActiveThemePackId) ||
            _appearance.UseLauncherIntro || _appearance.UseThemeColorOverride || _appearance.UseGameLoadingScreen ||
            _appearance.LoadingStatusBarScalePercent != 100 ||
            _appearance.SelectedKeySoundProfileId is { Length: > 0 } sound && sound != LauncherThemeDefaults.SoundProfileId ||
            new LauncherThemeInstallRecords(Path.Combine(LauncherPaths.CacheDir, "theme-packs", "installed.json")).ReadAll().Count != 0);
        _welcome = WelcomePlan.Create(seen, settings.WelcomePending, !_themeStoreUnavailable && _themePackStore != null,
            themeUsed, settings.Telemetry.ConsentState);
        if (!_welcome.Any && settings.WelcomePending)
            CompleteWelcomePages();
        else if (before != seen.Count)
            LauncherRuntime.Save();
    }

    private void BeginHomeStartup()
    {
        if (!_hasProtocolActivation && !LauncherSingleInstance.NotificationProbe &&
            string.IsNullOrEmpty(Environment.GetEnvironmentVariable("LAUNCHER_VI_PROBE")))
            PlanWelcome();
        bool welcome = _welcome.Any;
        bool intro = !_hasProtocolActivation && !_reduceMotion && !_highContrast &&
            _appearance.UseLauncherIntro && _activeThemePack is not null && !LauncherSingleInstance.NotificationProbe;
        _startupHomePending = welcome || intro;
        if (!_startupHomePending)
        {
            if (!_themePlaybackHidesCaption)
            {
                TransitionHomeChrome(show: true);
                if (!MainInteractionBlocked) LaunchButton.Focus(FocusState.Programmatic);
            }
            return;
        }

        // No caption or inactive button hit targets over the guide or intro.
        OnMaximizeAllowedChanged(IsMaximizeAllowed);
        TitleBarRight.IsHitTestVisible = false;
        SetMainInteractive(false);
        SetSettingsRailVisible(false, animate: false);
        if (welcome) WelcomeDrag.Visibility = WelcomeHost.Visibility = Visibility.Visible;
    }

    private async Task CompleteHomeStartupAsync()
    {
        bool welcome = WelcomeHost.Visibility == Visibility.Visible;
        try
        {
            Task consent = StartupStepAsync("telemetry-consent", InitializeTelemetryConsentAsync());
            // Only first-run choices affect which intro to play. Never wait on
            // the ordinary background Star Scout refresh to display the home UI.
            if (welcome) await consent;
            if (_startupHomePending && !_closed)
                await StartupStepAsync("theme-intro", PlayStartupThemeIntroAsync());
        }
        finally
        {
            if (_startupHomePending && !_closed)
            {
                _startupHomePending = false;
                WelcomeDrag.Visibility = WelcomeHost.Visibility = Visibility.Collapsed;
                WelcomeHost.Children.Clear();
                TitleBarRight.IsHitTestVisible = true;
                if (!_themePlaybackHidesCaption)
                    TransitionHomeChrome(show: true);
                ApplySettingsRail();
                ApplyOverlayVisibility();
                RefreshMainInteractive();
                if (welcome && _pendingProtocolRequest is { } request)
                {
                    _pendingProtocolRequest = null;
                    StartProtocolRequest(request);
                }
                else if (!MainInteractionBlocked && !_hasProtocolActivation)
                    LaunchButton.Focus(FocusState.Programmatic);
            }
        }
    }

    // Forward a real pointer press from the XAML child to the native move loop.
    // A top-level WM_NCHITTEST handler never sees the child's pointer messages.
    [DllImport("user32.dll", EntryPoint = "ReleaseCapture")]
    private static extern bool ReleaseWelcomeCapture();
    [DllImport("user32.dll", EntryPoint = "GetMessagePos")]
    private static extern int WelcomeMessagePos();
    [DllImport("user32.dll", EntryPoint = "PostMessageW")]
    private static extern bool PostWelcomeMove(nint hwnd, uint message, nuint hit, nint position);

    private void WelcomeDragPressed(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (!_startupHomePending || !e.GetCurrentPoint(WelcomeDrag).Properties.IsLeftButtonPressed) return;
        e.Handled = true;
        int position = WelcomeMessagePos();
        ReleaseWelcomeCapture();
        PostWelcomeMove(WinRT.Interop.WindowNative.GetWindowHandle(this), 0x00A1, HitTestCaption, position);
    }

    private void TransitionHomeChrome(bool show)
    {
        if (_closed) return;
        _homeMotion?.Stop();
        _homeMotion = null;
        var motion = new Storyboard { FillBehavior = FillBehavior.Stop };
        bool animate = !_reduceMotion && _appearance.MotionEffects == AppearanceMotionEffects.Full && !IsWindowMinimized();
        // Native caption buttons live outside XAML. Animate the matching system glyphs with
        // the whole bar, then let Windows handle the real caption (including Snap Layouts).
        bool entering = show && animate && AppWindowTitleBar.IsCustomizationSupported();
        _holdNativeCaption = !show || entering;
        CaptionEntrance.Visibility = entering ? Visibility.Visible : Visibility.Collapsed;
        if (entering)
        {
            MaximizeMark.Glyph = AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Maximized }
                ? "\uE923" : "\uE922";
            MaximizeMark.Opacity = IsMaximizeAllowed ? 1 : .4;
            CaptionInset.Width = new GridLength(MinimizeMark.Width * 3);
            UpdateCaptionInset();
        }
        OnMaximizeAllowedChanged(IsMaximizeAllowed);
        TitleBarContent.Opacity = TitleBarRight.Opacity = show ? 1 : 0;
        TransitionHomeWidgets(show);
        Move(TitleBarContainer, -48);
        Move(DashboardCardsHost, -Math.Max(64, DashboardCardsHost.ActualHeight + 24));
        Move(BottomDock, Math.Max(112, BottomDock.ActualHeight + 24));
        if (!animate)
        {
            SyncOverlayGeometry();
            return;
        }
        _homeMotion = motion;
        motion.Completed += (_, _) =>
        {
            if (!ReferenceEquals(_homeMotion, motion) || _closed) return;
            _homeMotion = null;
            SyncOverlayGeometry();
            if (entering && !_themePlaybackHidesCaption && !_startupHomePending)
            {
                _holdNativeCaption = false;
                CaptionEntrance.Visibility = Visibility.Collapsed;
                OnMaximizeAllowedChanged(IsMaximizeAllowed);
            }
        };
        motion.Begin();

        void Move(FrameworkElement element, double distance) =>
            AddHomeMove(motion, element, distance, show, animate);
    }

    private void TransitionHomeWidgets(bool show)
    {
        if (_closed || !_homeCanvasInitialized) return;
        _widgetMotion?.Stop();
        _widgetMotion = null;
        bool animate = !_reduceMotion && _appearance.MotionEffects == AppearanceMotionEffects.Full && !IsWindowMinimized();
        var motion = new Storyboard { FillBehavior = FillBehavior.Stop };
        if (_widgetsSurface is not null && ReferenceEquals(PluginSurfaceHost.Content, _widgetsSurface))
            AddHomeMove(motion, _widgetsSurface, -176, show, animate);
        foreach (var mount in _overlayMounts)
        {
            if (!mount.Plugin.IsDanmakuWidget) continue;
            double distance = _danmakuPosition is { Y: < .5 } ? -176 : Math.Max(192, ControlPanel.ActualHeight + 72);
            AddHomeMove(motion, mount.Element, distance, show, animate);
        }
        if (motion.Children.Count == 0) return;
        _widgetMotion = motion;
        motion.Completed += (_, _) =>
        {
            if (!ReferenceEquals(_widgetMotion, motion) || _closed) return;
            _widgetMotion = null;
            SyncOverlayGeometry();
        };
        motion.Begin();
    }

    private void SyncHomeMotionWithWindow(bool minimized)
    {
        if (_closed) return;
        if (!minimized)
        {
            if (_titleBarUpdateDeferredWhileMinimized)
                OnMaximizeAllowedChanged(IsMaximizeAllowed);
            return;
        }

        // Stop 恢复已写入的终态。只有被打断的入场动画才需要交还标题栏。
        _homeMotion?.Stop();
        _homeMotion = null;
        _widgetMotion?.Stop();
        _widgetMotion = null;
        if (CaptionEntrance.Visibility == Visibility.Visible)
        {
            CaptionEntrance.Visibility = Visibility.Collapsed;
            _holdNativeCaption = false;
            _titleBarUpdateDeferredWhileMinimized = true;
        }
    }

    private static void AddHomeMove(Storyboard motion, FrameworkElement element, double distance, bool show, bool animate)
    {
        // Commit final values first so interrupted playback cannot strand
        // the homepage offscreen or expose it under the fading scene.
        element.Opacity = show ? 1 : 0;
        if (element.RenderTransform is TranslateTransform existing)
            existing.Y = 0;
        if (!animate) return;
        if (element.RenderTransform is not TranslateTransform offset)
            element.RenderTransform = offset = new TranslateTransform();
        Add(offset, "Y", show ? distance : 0, show ? 0 : distance * .24, show ? 460 : 160);
        Add(element, "Opacity", show ? 0 : 1, show ? 1 : 0, show ? 240 : 130);

        void Add(DependencyObject target, string property, double start, double end, double duration)
        {
            var frames = new DoubleAnimationUsingKeyFrames();
            frames.KeyFrames.Add(new DiscreteDoubleKeyFrame { KeyTime = TimeSpan.Zero, Value = start });
            frames.KeyFrames.Add(new SplineDoubleKeyFrame
            {
                KeyTime = TimeSpan.FromMilliseconds(duration), Value = end,
                KeySpline = new KeySpline { ControlPoint1 = new Point(.18, .82), ControlPoint2 = new Point(.22, 1) }
            });
            Storyboard.SetTarget(frames, target);
            Storyboard.SetTargetProperty(frames, property);
            motion.Children.Add(frames);
        }
    }
}
