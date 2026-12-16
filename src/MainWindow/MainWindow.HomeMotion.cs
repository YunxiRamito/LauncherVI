using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.Foundation;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private Storyboard? _homeMotion;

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
