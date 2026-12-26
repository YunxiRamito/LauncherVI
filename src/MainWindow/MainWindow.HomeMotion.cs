using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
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
    private bool _preparingHome;
    private bool _revealingHome;
    private Storyboard? _launchExpansionMotion;

    private bool AnimateHome => !_closed && !_reduceMotion && !_highContrast && !_hiddenInTray &&
        _appearance.MotionEffects == AppearanceMotionEffects.Full && _systemColors.AnimationsEnabled &&
        !IsWindowMinimized();

    private void RevealHomeBehindIntro()
    {
        // The theme still owns focus, pointer capture and the real title bar until
        // it has detached. Restore the visual title row under it without resizing it.
        if (!_startupHomePending || _revealingHome) return;
        // Only the outgoing intro is allowed to reveal the shell underneath it.
        // On failure, cancellation or a missing first frame the finally below owns it.
        StartupCover.Visibility = Visibility.Collapsed;
        if (!AnimateHome) return;
        _revealingHome = true;
        Grid.SetRow(ThemePlayback, 0);
        Grid.SetRowSpan(ThemePlayback, 2);
        TransitionHomeChrome(show: true);
    }

    private void StopLaunchExpansion()
    {
        var previous = _launchExpansionMotion;
        _launchExpansionMotion = null;
        StopHomeStoryboard(previous);
        LaunchWash.Visibility = Visibility.Collapsed;
        LaunchWash.Background = null;
    }

    // Give WinUI a presentation opportunity before synchronous launch preparation.
    // Rendering may pause if the window is occluded or minimized while clicking.
    private Task AwaitLaunchPaintAsync() =>
        _launchExpansionMotion is null ? Task.CompletedTask : AwaitShellPaintAsync();

    private static async Task AwaitShellPaintAsync()
    {
        var painted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int frames = 0;
        void OnRender(object? sender, object args)
        {
            if (++frames == 2) painted.TrySetResult(true);
        }
        CompositionTarget.Rendering += OnRender;
        try { await Task.WhenAny(painted.Task, Task.Delay(120)); }
        finally { CompositionTarget.Rendering -= OnRender; }
    }

    private void ExpandLaunchButton()
    {
        if (!AnimateHome || !LaunchButton.IsLoaded || _startupHomePending || _themePlaybackHidesCaption ||
            PreferencesPane.IsOpen || BottomDock.Visibility != Visibility.Visible)
            return;
        StopLaunchExpansion();
        double width = Root.ActualWidth, height = Root.ActualHeight;
        if (width <= 0 || height <= 0) return;
        try
        {
            Rect origin = LaunchButton.TransformToVisual(Root).TransformBounds(
                new Rect(0, 0, LaunchButton.ActualWidth, LaunchButton.ActualHeight));
            if (origin.Width <= 0 || origin.Height <= 0 || origin.Right <= 0 || origin.Bottom <= 0 ||
                origin.Left >= width || origin.Top >= height) return;

            // Scale only two flat fills, never a live copy of the shell or a video.
            // The easing and the playback fade run together, outside the launch task.
            var motion = new Storyboard { FillBehavior = FillBehavior.Stop };
            bool themed = _activeThemePack is not null && _appearance.UseGameLoadingScreen;
            double overscan = LaunchButton.CornerRadius.TopLeft * 1.5;
            LaunchWash.CornerRadius = LaunchTint.CornerRadius = new CornerRadius(overscan);
            LaunchWash.Background = LaunchGradient(LauncherPalette.Mix(_palette.Background, _shellPalette.Accent, .28),
                _palette.Background);
            LaunchWash.Visibility = Visibility.Visible;
            Animate(LaunchExpansion, "TranslateX", origin.X, -overscan);
            Animate(LaunchExpansion, "TranslateY", origin.Y, -overscan);
            Animate(LaunchExpansion, "ScaleX", origin.Width / width, 1 + 2 * overscan / width);
            Animate(LaunchExpansion, "ScaleY", origin.Height / height, 1 + 2 * overscan / height);
            Animate(LaunchTint, "Opacity", .93, .12);
            var opacity = new DoubleAnimationUsingKeyFrames();
            opacity.KeyFrames.Add(new DiscreteDoubleKeyFrame { KeyTime = TimeSpan.Zero, Value = .9 });
            opacity.KeyFrames.Add(new LinearDoubleKeyFrame { KeyTime = TimeSpan.FromMilliseconds(180), Value = themed ? .94 : .84 });
            opacity.KeyFrames.Add(new SplineDoubleKeyFrame
            {
                KeyTime = TimeSpan.FromMilliseconds(themed ? 385 : 470), Value = 0,
                KeySpline = new KeySpline { ControlPoint1 = new Point(.32, 0), ControlPoint2 = new Point(.3, 1) }
            });
            Storyboard.SetTarget(opacity, LaunchWash);
            Storyboard.SetTargetProperty(opacity, "Opacity");
            motion.Children.Add(opacity);
            _launchExpansionMotion = motion;
            motion.Completed += (_, _) =>
            {
                if (ReferenceEquals(_launchExpansionMotion, motion)) StopLaunchExpansion();
            };
            motion.Begin();

            void Animate(DependencyObject target, string property, double start, double end)
            {
                var animation = new DoubleAnimation
                {
                    From = start, To = end, Duration = TimeSpan.FromMilliseconds(300),
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                };
                Storyboard.SetTarget(animation, target);
                Storyboard.SetTargetProperty(animation, property);
                motion.Children.Add(animation);
            }
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or COMException)
        {
            StopLaunchExpansion();
            LauncherLog.Write("appearance", $"跳过启动过渡：{error.Message}");
        }
    }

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
            _appearance.UseLauncherIntro || _appearance.UseGameLoadingScreen ||
            _appearance.LoadingStatusBarScalePercent != 100 ||
            new LauncherThemeInstallRecords(Path.Combine(LauncherPaths.CacheDir, "theme-packs", "installed.json")).ReadAll().Count != 0);
        _welcome = WelcomePlan.Create(seen, settings.WelcomePending, !_themeStoreUnavailable && _themePackStore != null,
            themeUsed, settings.Telemetry.ConsentState, LauncherThemeSupport.IsSupported);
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
            _appearance.UseLauncherIntro && _activeThemePack is { } pack && !LauncherSingleInstance.NotificationProbe &&
            (pack.LauncherIntroFrames.Count > 0 || pack.LauncherIntroVideo is not null || pack.SupportsLayeredScenePlayback);
        _preparingHome = !welcome && !intro && !_hasProtocolActivation && !LauncherSingleInstance.NotificationProbe;
        _startupHomePending = welcome || intro || _preparingHome;
        if (_preparingHome)
        {
            StartupCover.Background = new SolidColorBrush(LauncherPalette.WithAlpha(_shellPalette.Background, 255));
            HomeLoading.Visibility = Visibility.Visible;
            HomeLoadingRing.IsActive = AnimateHome;
        }
        if (!_startupHomePending)
        {
            StartupCover.Visibility = Visibility.Collapsed;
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

    // Called after mounting the canvas and reading the local version/PortWatch caches.
    // A slow account renewal or missing renderer must never hold the window indefinitely.
    private async Task WaitForHomeAsync(Task accountRestore)
    {
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        while (!_closed && !IsWindowMinimized() && elapsed.ElapsedMilliseconds < 3500)
        {
            bool wallpaperPending = _wallpaperResolving || _systemUpdateQueued != 0 || !WallpaperLayer.HasStartupFrame;
            bool detailsPending = !accountRestore.IsCompleted || !_selectedIconLoad.IsCompleted || RepositoryPicker.IsSelectionIconLoading;
            if (!wallpaperPending && (!detailsPending || elapsed.ElapsedMilliseconds >= 1800)) break;
            await Task.Delay(40, _lifetime.Token);
        }

        if (!_closed && !IsWindowMinimized())
            await AwaitShellPaintAsync();
    }

    private async Task CompleteHomeStartupAsync(Task? accountRestore = null)
    {
        bool welcome = WelcomeHost.Visibility == Visibility.Visible;
        try
        {
            Task consent = StartupStepAsync("telemetry-consent", InitializeTelemetryConsentAsync());
            // Only first-run choices affect which intro to play. Never wait on
            // the ordinary background Star Scout refresh to display the home UI.
            if (welcome) await consent;
            if (_preparingHome)
                await WaitForHomeAsync(accountRestore ?? Task.CompletedTask);
            else if (_startupHomePending && !_closed)
                await StartupStepAsync("theme-intro", PlayStartupThemeIntroAsync());
        }
        finally
        {
            if (_startupHomePending && !_closed)
            {
                _preparingHome = false;
                HomeLoadingRing.IsActive = false;
                HomeLoading.Visibility = Visibility.Collapsed;
                _startupHomePending = false;
                StartupCover.Visibility = Visibility.Collapsed;
                WelcomeDrag.Visibility = WelcomeHost.Visibility = Visibility.Collapsed;
                WelcomeHost.Children.Clear();
                TitleBarRight.IsHitTestVisible = true;
                bool startedBehindIntro = _revealingHome;
                _revealingHome = false;
                Grid.SetRow(ThemePlayback, 1);
                Grid.SetRowSpan(ThemePlayback, 1);
                if (!_themePlaybackHidesCaption && !startedBehindIntro)
                    TransitionHomeChrome(show: true);
                else if (startedBehindIntro && _homeMotion is null)
                {
                    // Minimize or a slow video teardown can finish the entrance early.
                    _holdNativeCaption = false;
                    CaptionEntrance.Visibility = Visibility.Collapsed;
                    OnMaximizeAllowedChanged(IsMaximizeAllowed);
                }
                ApplySettingsRail();
                ApplyOverlayVisibility();
                RefreshMainInteractive();
                if (_pendingProtocolRequest is { } request)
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

    private static void StopHomeStoryboard(Storyboard? motion)
    {
        try { motion?.Stop(); }
        catch (Exception error) when (error is InvalidOperationException or COMException)
        {
            LauncherLog.Write("appearance", $"过渡已中断：{error.Message}");
        }
    }

    private void TransitionHomeChrome(bool show)
    {
        if (_closed) return;
        try { AnimateHomeChrome(show); }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or COMException)
        {
            StopHomeStoryboard(_homeMotion);
            _homeMotion = null;
            _holdNativeCaption = !show;
            CaptionEntrance.Visibility = Visibility.Collapsed;
            TitleBarScrim.Opacity = TitleBarContainer.Opacity = TitleBarContent.Opacity = TitleBarRight.Opacity =
                DashboardCardsHost.Opacity = BottomDock.Opacity = show ? 1 : 0;
            if (!_startupHomePending) OnMaximizeAllowedChanged(IsMaximizeAllowed);
            LauncherLog.Write("appearance", $"已直接切换首页：{error.Message}");
        }
    }

    private void AnimateHomeChrome(bool show)
    {
        StopHomeStoryboard(_homeMotion);
        _homeMotion = null;
        var motion = new Storyboard { FillBehavior = FillBehavior.Stop };
        bool animate = AnimateHome;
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
        Move(TitleBarScrim, -10);
        Move(TitleBarContainer, -10);
        Move(DashboardCardsHost, -14);
        Move(BottomDock, 23);
        if (show && animate)
        {
            // Don't replace the user's draggable control transform.
            if (_horizonEnabled) FadeIn(HorizonHost, .32, 285);
            FadeIn(GreetingPanel, 0, 205);
            FadeIn(ControlPanel, 0, 315);
        }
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

        void FadeIn(FrameworkElement element, double from, int duration)
        {
            var fade = new DoubleAnimation
            {
                From = from, To = 1, Duration = TimeSpan.FromMilliseconds(duration),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            Storyboard.SetTarget(fade, element);
            Storyboard.SetTargetProperty(fade, "Opacity");
            motion.Children.Add(fade);
        }

        void Move(FrameworkElement element, double distance) =>
            AddHomeMove(motion, element, distance, show, animate);
    }

    private void TransitionHomeWidgets(bool show)
    {
        if (_closed || !_homeCanvasInitialized) return;
        StopHomeStoryboard(_widgetMotion);
        _widgetMotion = null;
        bool animate = AnimateHome;
        var motion = new Storyboard { FillBehavior = FillBehavior.Stop };
        if (_widgetsSurface is not null && ReferenceEquals(PluginSurfaceHost.Content, _widgetsSurface))
            AddHomeMove(motion, _widgetsSurface, -16, show, animate);
        foreach (var mount in _overlayMounts)
        {
            if (!mount.Plugin.IsDanmakuWidget) continue;
            AddHomeMove(motion, mount.Element, 23, show, animate);
        }
        if (motion.Children.Count == 0) return;
        _widgetMotion = motion;
        motion.Completed += (_, _) =>
        {
            if (!ReferenceEquals(_widgetMotion, motion) || _closed) return;
            _widgetMotion = null;
            SyncOverlayGeometry();
        };
        try { motion.Begin(); }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or COMException)
        {
            StopHomeStoryboard(motion);
            _widgetMotion = null;
            LauncherLog.Write("appearance", $"已直接切换小组件：{error.Message}");
        }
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

        StopLaunchExpansion();
        HideFramePreview();
        FinishPageMotion();
        FinishHorizonTransition();
        StopHomeStoryboard(_navMotion);
        _navMotion = null;
        // Stop 恢复已写入的终态。只有被打断的入场动画才需要交还标题栏。
        StopHomeStoryboard(_homeMotion);
        _homeMotion = null;
        StopHomeStoryboard(_widgetMotion);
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
        Add(offset, "Y", show ? distance : 0, show ? 0 : distance * .24, show ? 340 : 160);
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
