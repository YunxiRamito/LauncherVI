using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private LauncherWordmark? _wordmark;
    private CancellationTokenSource? _wordmarkSkip;
    private Task _wordmarkDraw = Task.CompletedTask;

    private bool CanShowWordmark => SkinMotionPolicy.UseWordmark(
        _appearance.IntroMotion, SkinRecommendation("intro"), AnimateHome, UseSkinIntroMedia,
        _hasProtocolActivation, LauncherSingleInstance.NotificationProbe || IsUpdateHealthProbeActive() ||
        !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("LAUNCHER_VI_PROBE")));

    // Start drawing on the first shell frame, in parallel with local catalog,
    // wallpaper and account preparation. A theme with its own intro still owns it.
    private bool TryStartWordmark()
    {
        if (!CanShowWordmark) return false;
        try
        {
            WordmarkHost.Visibility = Visibility.Visible;
            Root.UpdateLayout();
            if (WordmarkHost.ActualWidth <= 0 || WordmarkHost.ActualHeight <= 0)
            {
                WordmarkHost.Visibility = Visibility.Collapsed;
                return false;
            }
            _wordmark = new LauncherWordmark(WordmarkHost,
                (SolidColorBrush)Root.Resources["TextBrush"],
                (SolidColorBrush)Root.Resources["GreetingAccentBrush"], _shellPalette.IsDark);
            // Windows can paint the restored caption before SetTitleBar returns.
            // Prime its transparent button backgrounds while the caption is still hidden.
            try { SetCaptionColors(prepareWordmark: true); }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or System.Runtime.InteropServices.COMException)
            {
                LauncherLog.Write("appearance", $"将在恢复标题栏时设置按钮颜色：{error.Message}");
            }
            _wordmarkSkip = new CancellationTokenSource();
            _wordmarkDraw = Task.Delay(860, _wordmarkSkip.Token);
            WordmarkHost.Focus(FocusState.Programmatic);
            return true;
        }
        catch (Exception error)
        {
            LauncherLog.Write("appearance", $"已回退到普通加载画面：{error.GetType().Name} {error.Message}");
            WordmarkHost.Visibility = Visibility.Collapsed;
            ReleaseWordmark();
            return false;
        }
    }

    private async Task FinishWordmarkAsync(Task prepared, CancellationToken skip)
    {
        try
        {
            await Task.WhenAll(_wordmarkDraw, prepared);
            if (skip.IsCancellationRequested || _closed || _wordmark is null || !CanShowWordmark) return;
            bool handOffCaption = PrepareHomeCaption(show: true, animate: true, reserveOnly: true);
            ShellBrand.Opacity = 0;
            ResizeShellBar(Root.ActualWidth);

            // The opaque cover still hides the first layout. Install each starting
            // keyframe in this same UI turn before fading out the cover.
            TitleBarScrim.Opacity = TitleBarContainer.Opacity = TitleBarContent.Opacity = TitleBarRight.Opacity =
                DashboardCardsHost.Opacity = BottomDock.Opacity = 1;
            _revealingHome = true;
            ApplyOverlayVisibility();
            TransitionHomeWidgets(true, SkinMotionPreset.None);
            Root.UpdateLayout();
            BeginWordmarkEntrance(_wordmark);
            await Task.Delay(440, skip);
            skip.ThrowIfCancellationRequested();
            // One-frame handoff. The real title is already at rest under the visual.
            ShellBrand.Opacity = 1;
            DetachWordmark();
            // Show one set of buttons. DWM can update before the preceding XAML frame retires.
            if (handOffCaption && !_themePlaybackHidesCaption) RestoreHomeCaption();
            await Task.Delay(350, skip);
        }
        catch (OperationCanceledException) when (skip.IsCancellationRequested || _closed) { }
        catch (Exception error)
        {
            LauncherLog.Write("appearance", $"已直接显示首页：{error.GetType().Name} {error.Message}");
        }
    }

    private void WordmarkPressed(object sender, PointerRoutedEventArgs args)
    {
        args.Handled = true;
        SkipWordmark();
    }

    private void WordmarkSizeChanged(object sender, SizeChangedEventArgs args)
    {
        // A resize or cross-monitor DPI change makes a cached landing point stale.
        if (args.PreviousSize.Width > 0 && args.PreviousSize.Height > 0)
            SkipWordmark();
    }

    private void SkipWordmark() => _wordmarkSkip?.Cancel();

    private void DetachWordmark()
    {
        var mark = _wordmark;
        _wordmark = null;
        try { mark?.Dispose(); }
        catch (Exception error) when (error is InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            LauncherLog.Write("appearance", $"开场图层已断开：{error.Message}");
        }
    }

    private void ReleaseWordmark()
    {
        if (_wordmarkSkip is null && _wordmark is null) return;
        _wordmarkSkip?.Dispose();
        _wordmarkSkip = null;
        _wordmarkDraw = Task.CompletedTask;
        if (_revealingHome) EndWordmarkEntrance();
        ShellBrand.Opacity = 1;
        WordmarkHost.Visibility = Visibility.Collapsed;
        DetachWordmark();
    }
}
