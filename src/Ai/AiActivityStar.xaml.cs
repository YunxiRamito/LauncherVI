using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.Foundation;

namespace LauncherVI;

public sealed partial class AiActivityStar : UserControl
{
    private Storyboard? _cycle;
    private bool _busy, _animate;

    public AiActivityStar()
    {
        InitializeComponent();
        Loaded += (_, _) => RefreshCycle();
        Unloaded += (_, _) => StopCycle();
    }

    internal void ShowState(SolidColorBrush ink, bool busy, bool animate)
    {
        Outline.Fill = ink;
        Trail.Color = Lead.Color = ink.Color;
        var clear = ink.Color;
        clear.A = 0;
        TrailClear.Color = LeadClear.Color = clear;
        if (_busy == busy && _animate == animate) return;
        _busy = busy;
        _animate = animate;
        RefreshCycle();
    }

    private void StopCycle()
    {
        _cycle?.Stop();
        _cycle = null;
        Sweep.Opacity = 0;
        Core.Opacity = _busy ? 0 : 1;
    }

    private void RefreshCycle()
    {
        StopCycle();
        if (!IsLoaded || !_animate) return;
        Core.Opacity = 1;
        _cycle = new Storyboard
        {
            Duration = TimeSpan.FromSeconds(_busy ? 2.4 : 12),
            RepeatBehavior = RepeatBehavior.Forever
        };
        if (_busy)
        {
            // A transparent band travels once across both stars. Each edge moves
            // from top left to bottom right, with a short hold while hollow.
            AddPass(_cycle, LeadClear, "Offset", 0, 1, 0, 800);
            AddPass(_cycle, Lead, "Offset", 0, 1, 0, 740);
            AddPass(_cycle, Trail, "Offset", 0, 1, 1150, 800);
            AddPass(_cycle, TrailClear, "Offset", 0, 1, 1150, 740);
        }
        else
        {
            Sweep.Opacity = 1;
            AddPass(_cycle, SweepOffset, "X", -1, 1, 1200, 1050);
        }
        _cycle.Begin();
    }

    private static void AddPass(Storyboard cycle, DependencyObject target, string property,
        double from, double to, int delay, int duration)
    {
        var pass = new DoubleAnimationUsingKeyFrames { EnableDependentAnimation = true };
        pass.KeyFrames.Add(new DiscreteDoubleKeyFrame { KeyTime = TimeSpan.FromMilliseconds(delay), Value = from });
        pass.KeyFrames.Add(new SplineDoubleKeyFrame
        {
            KeyTime = TimeSpan.FromMilliseconds(delay + duration), Value = to,
            KeySpline = new KeySpline { ControlPoint1 = new Point(.32, 0), ControlPoint2 = new Point(.5, 1) }
        });
        Storyboard.SetTarget(pass, target);
        Storyboard.SetTargetProperty(pass, property);
        cycle.Children.Add(pass);
    }
}
