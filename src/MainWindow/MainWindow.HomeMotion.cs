using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.Foundation;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private Storyboard? _homeMotion;
    private bool _startupHomePending;

    private WelcomePlan _welcome;
    private bool WelcomeShowTheme => _welcome.Theme;
    private bool WelcomeShowDanmaku => _welcome.Danmaku;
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

        // Reserve the native caption for dragging and closing. The transparent
        // home controls must not take clicks or keyboard focus behind the guide.
        TitleBarRight.IsHitTestVisible = false;
        SetMainInteractive(false);
        SetSettingsRailVisible(false, animate: false);
        if (welcome) WelcomeHost.Visibility = Visibility.Visible;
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
                WelcomeHost.Visibility = Visibility.Collapsed;
                WelcomeHost.Children.Clear();
                TitleBarRight.IsHitTestVisible = true;
                if (!_themePlaybackHidesCaption)
                {
                    OnMaximizeAllowedChanged(IsMaximizeAllowed);
                    TransitionHomeChrome(show: true);
                }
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

    private void TransitionHomeChrome(bool show)
    {
        _homeMotion?.Stop();
        _homeMotion = null;
        var motion = new Storyboard { FillBehavior = FillBehavior.Stop };
        bool animate = !_reduceMotion && _appearance.MotionEffects == AppearanceMotionEffects.Full;
        // Keep the native drag surface and hit-test bounds fixed. The dock moves
        // as a single group, independently of its children's hover/focus scales.
        Move(TitleBarContent, -48);
        Move(TitleBarRight, -48);
        Move(DashboardCardsHost, -Math.Max(64, DashboardCardsHost.ActualHeight + 24));
        Move(BottomDock, Math.Max(112, BottomDock.ActualHeight + 24));
        if (!animate) return;
        _homeMotion = motion;
        motion.Completed += (_, _) =>
        {
            if (ReferenceEquals(_homeMotion, motion)) _homeMotion = null;
        };
        motion.Begin();

        void Move(FrameworkElement element, double distance)
        {
            // Commit final values first so interrupted playback cannot strand
            // the homepage offscreen or expose it under the fading scene.
            element.Opacity = show ? 1 : 0;
            if (!animate || element.Visibility != Visibility.Visible) return;
            if (element.RenderTransform is not TranslateTransform offset)
                element.RenderTransform = offset = new TranslateTransform();
            Add(offset, "Y", show ? distance : 0, show ? 0 : distance * .24, show ? 460 : 160);
            Add(element, "Opacity", show ? 0 : 1, show ? 1 : 0, show ? 240 : 130);
        }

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
