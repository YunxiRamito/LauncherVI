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

    private bool AnimateHome => SkinMotionAllowed && !_hiddenInTray && !IsWindowMinimized();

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
        var preset = LoadingPreset;
        if (preset == SkinMotionPreset.None || !AnimateHome || !LaunchButton.IsLoaded || _startupHomePending || _themePlaybackHidesCaption ||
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
            bool themed = UseSkinLoadingMedia;
            var spec = SkinMotionPolicy.Spec(preset);
            double overscan = LaunchButton.CornerRadius.TopLeft * 1.5;
            // The transient fill stays separate from the live controls and their hit targets.
            origin = preset switch
            {
                SkinMotionPreset.Fade => new Rect(-overscan, -overscan, width + 2 * overscan, height + 2 * overscan),
                SkinMotionPreset.Slide => new Rect(width, 0, width, height),
                SkinMotionPreset.Classic => new Rect(0, 0, 1, height),
                SkinMotionPreset.Layers => new Rect(origin.X, 0, origin.Width, height),
                SkinMotionPreset.Coast => new Rect(0, height * .75, width, height * .25),
                SkinMotionPreset.Blocks => new Rect(origin.X, origin.Y, origin.Width, origin.Width),
                _ => origin
            };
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
            bool fadeOnly = preset == SkinMotionPreset.Fade;
            opacity.KeyFrames.Add(new DiscreteDoubleKeyFrame { KeyTime = TimeSpan.Zero, Value = fadeOnly ? 0 : .9 });
            opacity.KeyFrames.Add(new LinearDoubleKeyFrame
            {
                KeyTime = TimeSpan.FromMilliseconds(spec.EnterMs * .56), Value = fadeOnly ? .40 : themed ? .94 : .84
            });
            opacity.KeyFrames.Add(new SplineDoubleKeyFrame
            {
                KeyTime = TimeSpan.FromMilliseconds(spec.EnterMs + spec.ExitMs * (themed ? .32 : .72)), Value = 0,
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

            void Animate(DependencyObject target, string property, double start, double end) =>
                SkinMotionEffects.Tween(motion, target, property, start, end, spec.EnterMs, spec);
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

    private void PersistWelcome(LauncherSettings settings, IEnumerable<string> seen, bool complete = false)
    {
        if (_settingsSession.SaveWelcome(settings, seen, complete)) return;
        ShowLauncherNotice("welcome.save", _text.Get("settings"), _text.Get("updatePreferenceSaveFailed"));
        LauncherLog.Write("welcome", "无法保存欢迎页进度");
    }

    private void MarkWelcomePageSeen(string page) => PersistWelcome(_settingsSession.Current, [page]);

    private void CompleteWelcomePages()
    {
        var seen = new HashSet<string>();
        _welcome.Complete(seen);
        PersistWelcome(_settingsSession.Current, seen, complete: true);
    }

    private void PlanWelcome()
    {
        var settings = _settingsSession.Current;
        var seen = new HashSet<string>(settings.WelcomeSeen);
        bool themeUsed = !seen.Contains("theme") && WelcomeTheme.WasUsed(_appearance, _installedThemePacks.Count);
        _welcome = WelcomePlan.Create(seen, settings.WelcomePending, !_themeStoreUnavailable && _themePackStore != null,
            themeUsed, settings.Telemetry.ConsentState, LauncherThemeSupport.IsSupported);
        PersistWelcome(settings, seen, complete: !_welcome.Any && settings.WelcomePending);
    }

    private void BeginHomeStartup()
    {
        if (!_hasProtocolActivation && !_listener.NotificationProbe &&
            string.IsNullOrEmpty(Environment.GetEnvironmentVariable("LAUNCHER_VI_PROBE")))
            PlanWelcome();
        bool welcome = _welcome.Any;
        bool intro = !_hasProtocolActivation && !_listener.NotificationProbe && UseSkinIntroMedia;
        _preparingHome = !welcome && !intro && !_hasProtocolActivation && !_listener.NotificationProbe;
        _startupHomePending = welcome || intro || _preparingHome;
        if (_preparingHome)
        {
            StartupCover.Background = new SolidColorBrush(LauncherPalette.WithAlpha(_shellPalette.Background, 255));
            if (!TryStartWordmark())
            {
                HomeLoading.Visibility = Visibility.Visible;
                HomeLoadingRing.IsActive = AnimateHome && IntroPreset != SkinMotionPreset.None;
            }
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
        if (welcome) WelcomeDrag.Visibility = WelcomeHost.Visibility = Visibility.Visible;
    }

    // Called after mounting the canvas and reading the local version/PortWatch caches.
    // A slow account renewal or missing renderer must never hold the window indefinitely.
    private async Task WaitForHomeAsync(Task accountRestore)
    {
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        while (!_closed && !IsWindowMinimized() && _wordmarkSkip?.IsCancellationRequested != true &&
               elapsed.ElapsedMilliseconds < 3500)
        {
            bool wallpaperPending = _wallpaperResolving || _systemUpdateQueued != 0 || !WallpaperLayer.HasStartupFrame;
            bool detailsPending = !accountRestore.IsCompleted || !_selectedIconLoad.IsCompleted ||
                RepositoryPicker.IsSelectionIconLoading || (_wordmarkSkip is not null && !_skinIconLoad.IsCompleted);
            if (!wallpaperPending && (!detailsPending || elapsed.ElapsedMilliseconds >= 1800)) break;
            await Task.Delay(40, _modules.Core.Token);
        }

        if (!_closed && !IsWindowMinimized() && _wordmarkSkip?.IsCancellationRequested != true)
            await AwaitShellPaintAsync();
    }

    private async Task CompleteHomeStartupAsync(Task? accountRestore = null)
    {
        bool welcome = WelcomeHost.Visibility == Visibility.Visible;
        try
        {
            Task consent = _modules.Core.RunAsync("telemetry-consent", () => InitializeTelemetryConsentAsync());
            // Only first-run choices affect which intro to play. Never wait on
            // the ordinary background Star Scout refresh to display the home UI.
            if (welcome)
            {
                await consent;
                // The final page may have selected a pack. Resolve exactly once
                // against that choice, while the guide still covers the shell.
                if (!_closed && TryStartWordmark())
                {
                    _preparingHome = true;
                    WelcomeDrag.Visibility = WelcomeHost.Visibility = Visibility.Collapsed;
                    StartupCover.Background = new SolidColorBrush(LauncherPalette.WithAlpha(_shellPalette.Background, 255));
                }
            }
            if (_preparingHome)
            {
                var ready = WaitForHomeAsync(accountRestore ?? Task.CompletedTask);
                if (_wordmarkSkip is not null)
                    await FinishWordmarkAsync(ready, _wordmarkSkip.Token);
                else
                    await ready;
            }
            else if (_startupHomePending && !_closed)
                await _modules.Theme.RunAsync("theme-intro", () => PlayStartupThemeIntroAsync());
        }
        finally
        {
            bool skipped = _wordmarkSkip?.IsCancellationRequested == true;
            ReleaseWordmark();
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
                    TransitionHomeChrome(show: true, instant: skipped);
                else if (startedBehindIntro && _homeMotion is null)
                {
                    // Minimize or a slow video teardown can finish the entrance early.
                    RestoreHomeCaption();
                }
                UpdateFocusTargets();
                ApplyOverlayVisibility();
                RefreshMainInteractive();
                if (_pendingProtocolRequest is { } request)
                {
                    _pendingProtocolRequest = null;
                    StartProtocolRequest(request);
                }
#if DEBUG
                else if (MultiplayerPageEnabled && Environment.GetEnvironmentVariable("LAUNCHER_VI_MP_PREVIEW") == "1")
                    _ = _modules.Core.RunAsync("multiplayer.preview", () => NavigateToAsync(ShellPage.Multiplayer));
#endif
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

    private void TransitionHomeChrome(bool show, bool instant = false)
    {
        if (_closed) return;
        try { AnimateHomeChrome(show, instant); }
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

    private void RestoreHomeCaption()
    {
        _holdNativeCaption = false;
        CaptionEntrance.Visibility = Visibility.Collapsed;
        OnMaximizeAllowedChanged(IsMaximizeAllowed);
    }

    private bool PrepareHomeCaption(bool show, bool animate, bool reserveOnly = false)
    {
        // Reserve the same inset whether we draw the temporary glyphs or hand off
        // directly to the system caption when the wordmark lands.
        bool entering = show && animate && AppWindowTitleBar.IsCustomizationSupported();
        _holdNativeCaption = !show || entering;
        CaptionEntrance.Opacity = reserveOnly ? 0 : 1;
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
        return entering;
    }

    private void AnimateHomeChrome(bool show, bool instant)
    {
        StopHomeStoryboard(_homeMotion);
        _homeMotion = null;
        var motion = new Storyboard { FillBehavior = FillBehavior.Stop };
        var preset = instant ? SkinMotionPreset.None : IntroPreset;
        bool animate = AnimateHome && preset != SkinMotionPreset.None;
        bool entering = PrepareHomeCaption(show, animate);
        TitleBarContent.Opacity = TitleBarRight.Opacity = show ? 1 : 0;
        TransitionHomeWidgets(show, preset);
        Move(TitleBarScrim, -7);
        Move(TitleBarContainer, -7);
        Move(DashboardCardsHost, -10);
        Move(BottomDock, 16);
        if (show && animate)
        {
            // Don't replace the user's draggable control transform.
            if (_horizonEnabled) FadeIn(HorizonHost, .45, 250);
            FadeIn(GreetingPanel, 0, 167);
            FadeIn(ControlPanel, 0, 200);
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
                RestoreHomeCaption();
        };
        motion.Begin();

        void FadeIn(FrameworkElement element, double from, int duration)
        {
            var spec = SkinMotionPolicy.Spec(preset);
            int ms = preset == SkinMotionPreset.Native ? duration : spec.EnterMs;
            SkinMotionEffects.Tween(motion, element, "Opacity", from, 1, ms, spec);
        }

        void Move(FrameworkElement element, double distance) =>
            AddHomeMove(motion, element, distance, show, animate, preset);
    }

    private void TransitionHomeWidgets(bool show, SkinMotionPreset? startup = null)
    {
        if (_closed || !_homeCanvasInitialized) return;
        StopHomeStoryboard(_widgetMotion);
        _widgetMotion = null;
        var preset = startup ?? ControlPreset;
        bool animate = AnimateHome && preset != SkinMotionPreset.None;
        var motion = new Storyboard { FillBehavior = FillBehavior.Stop };
        if (_widgetsSurface is not null && ReferenceEquals(PluginSurfaceHost.Content, _widgetsSurface))
            AddHomeMove(motion, _widgetsSurface, -10, show, animate, preset);
        foreach (var mount in _overlayMounts)
        {
            if (!mount.Plugin.IsDanmakuWidget) continue;
            AddHomeMove(motion, mount.Element, 16, show, animate, preset);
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

        SkipWordmark();
        StopLaunchExpansion();
        HideFramePreview();
        FinishPageMotion();
        StopEntrance(DatabaseBody);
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

    private static void AddHomeMove(Storyboard motion, FrameworkElement element, double distance, bool show,
        bool animate, SkinMotionPreset preset)
    {
        // Commit final values first. A cancelled animation never leaves a hidden home page,
        // or overwrites the user's own layout transform.
        element.Opacity = show ? 1 : 0;
        if (!animate) return;
        var spec = SkinMotionPolicy.Spec(preset);
        bool native = preset == SkinMotionPreset.Native;
        int duration = show ? spec.EnterMs : spec.ExitMs;
        if (element.RenderTransform is null) element.RenderTransform = new TranslateTransform();
        if (element.RenderTransform is TranslateTransform offset)
        {
            Move("X", offset.X, native ? 0 : distance * spec.X);
            Move("Y", offset.Y, native ? distance : distance * spec.Y);

            void Move(string property, double resting, double travel) =>
                SkinMotionEffects.Tween(motion, offset, property, show ? resting + travel : resting,
                    show ? resting : resting + travel * .24, native ? (show ? 250 : 150) : duration, spec);
        }
        SkinMotionEffects.Tween(motion, element, "Opacity", show ? 0 : 1, show ? 1 : 0,
            native ? (show ? 167 : 125) : duration, spec);
    }
}
