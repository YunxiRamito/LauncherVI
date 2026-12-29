using System.Runtime.InteropServices;
using LauncherVI.Engine;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private Storyboard? _wordmarkEntrance;
    private readonly List<(Visual Visual, InsetClip Clip)> _wordmarkClips = [];
    private readonly List<(FrameworkElement Element, TranslateTransform Offset)> _wordmarkOffsets = [];

    private void BeginWordmarkEntrance(LauncherWordmark wordmark)
    {
        EndWordmarkEntrance();
        if (_closed || !AnimateHome) return;

        // Schedule the overlap on the same frame as the flight. No dispatcher
        // round-trip or layout pass between the wordmark and the first reveal.
        const int lead = 170;
        var motion = new Storyboard { FillBehavior = FillBehavior.Stop };
        var curve = SkinMotionPolicy.Spec(SkinMotionPreset.Native);
        try
        {
            StartupCover.Opacity = 0;
            Tween(StartupCover, "Opacity", 1, 0, 0, 230);
            // Settle the brand's parent before the flying wordmark hands off to ShellBrand.
            Reveal(TitleBarScrim, -12, 0, 240);
            Reveal(TitleBarContainer, -12, 0, 240);
            Reveal(TitleBarRight, -6, 70, 220);
            Reveal(VersionBadge, -9, 185, 210, horizontal: true);
            if (SideNavigationActive)
                Reveal(SideNavigationHost, -20, 100, 300, horizontal: true);
            else if (BottomNavigationActive)
                Reveal(BottomNavigationHost, 20, 145, 300);
            else
                Reveal(ShellNav, -6, 45, 235);

            Reveal(LauncherAnnouncementBar, -16, 85, 280);
            Reveal(DashboardCardsHost, -28, 115, 340);
            Reveal(LaunchShelf, -28, 115, 340);
            Reveal(BottomDock, 36, 165, 360);
            Unfold(DashboardCardsHost, false, 115);
            // A surface plugin may position these children outside the dock.
            if (!Moved(ControlPanel) && !Moved(GreetingProfileRow))
                Unfold(BottomDock, true, 165);
            // Skin XML can move launch controls out of BottomDock into its own
            // panel. Preserve the authored layout and reveal that panel as a unit.
            foreach (var layout in HomeForeground.Children.OfType<SkinLayoutSurface>())
                Tween(layout, "Opacity", 0, layout.Opacity, 115, 230);

            // FitDefaultWidgets owns individual card opacity. Fade the common surface
            // and slide each card from its nearest edge without changing Canvas positions.
            if (_widgetsSurface is { } surface && ReferenceEquals(PluginSurfaceHost.Content, surface))
            {
                Tween(surface, "Opacity", 0, surface.Opacity, 205, 210);
                foreach (var card in surface.Cards)
                {
                    if (card.Visibility != Visibility.Visible || card.Opacity == 0) continue;
                    bool lower = Canvas.GetTop(card) + card.ActualHeight / 2 > surface.ActualHeight / 2;
                    Slide(card, lower ? 24 : -24, 205, 340);
                    Unfold(card, lower, 205);
                }
            }
            foreach (var mount in _overlayMounts)
                if (mount.Plugin.IsDanmakuWidget)
                    Reveal(mount.Element, 24, 235, 325);

            _wordmarkEntrance = _homeMotion = motion;
            motion.Completed += (_, _) =>
            {
                if (ReferenceEquals(_wordmarkEntrance, motion)) EndWordmarkEntrance();
            };
            wordmark.Dock(ShellBrand);
            motion.Begin();
        }
        catch
        {
            EndWordmarkEntrance();
            throw;
        }

        void Reveal(FrameworkElement element, double travel, int delay, int duration, bool horizontal = false)
        {
            if (element.Visibility != Visibility.Visible) return;
            Slide(element, travel, delay, duration, horizontal);
            Tween(element, "Opacity", 0, element.Opacity, delay, Math.Min(duration, 210));
        }

        static bool Moved(FrameworkElement element) => element.RenderTransform is TranslateTransform move &&
            (move.X != 0 || move.Y != 0);

        void Slide(FrameworkElement element, double travel, int delay, int duration, bool horizontal = false)
        {
            // WinUI can materialize an identity MatrixTransform for an unset value.
            if (element.ReadLocalValue(UIElement.RenderTransformProperty) == DependencyProperty.UnsetValue &&
                element.RenderTransform is null or MatrixTransform { Matrix.IsIdentity: true })
            {
                var temporary = new TranslateTransform();
                _wordmarkOffsets.Add((element, temporary));
                element.RenderTransform = temporary;
            }
            if (element.RenderTransform is not TranslateTransform offset) return;
            double rest = horizontal ? offset.X : offset.Y;
            Tween(offset, horizontal ? "X" : "Y", rest + travel, rest, delay, duration);
        }

        void Tween(DependencyObject target, string property, double from, double to, int delay, int duration) =>
            SkinMotionEffects.Tween(motion, target, property, from, to, duration, curve, delay + lead);

        void Unfold(FrameworkElement element, bool fromBottom, int delay)
        {
            if (element.Visibility != Visibility.Visible || element.ActualHeight <= 0 || element.Clip is not null) return;
            var visual = ElementCompositionPreview.GetElementVisual(element);
            if (visual.Clip is not null) return;
            var compositor = visual.Compositor;
            var clip = compositor.CreateInsetClip(-24, -24, -24, -24);
            var wipe = compositor.CreateScalarKeyFrameAnimation();
            wipe.InsertKeyFrame(0, (float)element.ActualHeight);
            wipe.InsertKeyFrame(1, -24, compositor.CreateCubicBezierEasingFunction(
                new(curve.X1, curve.Y1), new(curve.X2, curve.Y2)));
            wipe.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay;
            wipe.DelayTime = TimeSpan.FromMilliseconds(lead + delay);
            wipe.Duration = TimeSpan.FromMilliseconds(295);
            clip.StartAnimation(fromBottom ? "TopInset" : "BottomInset", wipe);
            _wordmarkClips.Add((visual, clip));
            visual.Clip = clip;
        }
    }

    private void EndWordmarkEntrance()
    {
        var motion = _wordmarkEntrance;
        _wordmarkEntrance = null;
        if (motion is not null && ReferenceEquals(_homeMotion, motion))
        {
            _homeMotion = null;
            StopHomeStoryboard(motion);
        }
        // The skin editor distinguishes an unset transform from a local identity.
        // Leave any binding, pre-existing transform or plugin replacement untouched.
        foreach (var (element, offset) in _wordmarkOffsets)
        {
            try
            {
                if (ReferenceEquals(element.ReadLocalValue(UIElement.RenderTransformProperty), offset))
                    element.ClearValue(UIElement.RenderTransformProperty);
            }
            catch (Exception error) when (error is COMException or InvalidOperationException) { }
        }
        _wordmarkOffsets.Clear();
        foreach (var (visual, clip) in _wordmarkClips)
        {
            try { if (visual.Clip == clip) visual.Clip = null; }
            catch (Exception error) when (error is COMException or InvalidOperationException) { }
        }
        _wordmarkClips.Clear();
        if (motion is not null) QueueSyncOverlayGeometry();
    }
}
