using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.Foundation;

namespace LauncherVI;

public sealed partial class AiActivityStar : UserControl
{
    private Storyboard? _cycle;
    private Storyboard? _attentionCycle;
    private bool _busy, _animate;
    private bool _attention;
    private bool _motionVisible;

    public AiActivityStar()
    {
        InitializeComponent();
        LoopingMotion.Track(this, visible =>
        {
            _motionVisible = visible;
            RefreshCycle();
            RefreshAttention();
        });
    }

    /// <summary>Pulse the emblem for a new assistant message without showing a busy state.</summary>
    internal void SetAttention(bool enabled, bool animate)
    {
        _attention = enabled && animate;
        RefreshAttention();
    }

    private void RefreshAttention()
    {
        if (!_attention || !_motionVisible || !IsLoaded)
        {
            StopAttention();
            return;
        }
        if (_attentionCycle is null)
            StartAttention();
    }

    private void StopAttention()
    {
        _attentionCycle?.Stop();
        _attentionCycle = null;
        AttentionScale.ScaleX = AttentionScale.ScaleY = 1;
    }

    private void StartAttention()
    {
        StopAttention();
        var pulse = new Storyboard
        {
            Duration = TimeSpan.FromMilliseconds(1800),
            RepeatBehavior = RepeatBehavior.Forever
        };
        foreach (var property in new[] { "ScaleX", "ScaleY" })
        {
            var scale = new DoubleAnimationUsingKeyFrames();
            scale.KeyFrames.Add(new DiscreteDoubleKeyFrame { KeyTime = TimeSpan.Zero, Value = 1 });
            scale.KeyFrames.Add(new SplineDoubleKeyFrame
            {
                KeyTime = TimeSpan.FromMilliseconds(220), Value = 1.18,
                KeySpline = new KeySpline { ControlPoint1 = new Point(.18, .82), ControlPoint2 = new Point(.24, 1) }
            });
            scale.KeyFrames.Add(new SplineDoubleKeyFrame
            {
                KeyTime = TimeSpan.FromMilliseconds(520), Value = 1,
                KeySpline = new KeySpline { ControlPoint1 = new Point(.4, 0), ControlPoint2 = new Point(.78, .3) }
            });
            Storyboard.SetTarget(scale, AttentionScale);
            Storyboard.SetTargetProperty(scale, property);
            pulse.Children.Add(scale);
        }
        _attentionCycle = pulse;
        pulse.Begin();
    }

    internal void ShowState(SolidColorBrush ink, bool busy, bool animate, bool succeeded)
    {
        Outline.Fill = ink;
        Trail.Color = Lead.Color = ink.Color;
        var clear = ink.Color;
        clear.A = 0;
        TrailClear.Color = LeadClear.Color = clear;
        if (_busy == busy && _animate == animate) return;
        bool finishing = _busy && !busy && _animate && animate && _motionVisible;
        _busy = busy;
        _animate = animate;
        if (finishing) FinishCycle(succeeded);
        else RefreshCycle();
    }

    private void StopCycle()
    {
        _cycle?.Stop();
        _cycle = null;
        Sweep.Opacity = 0;
        Core.Opacity = _busy ? 0 : 1;
    }

    // The dedicated drawer emblem shares the same silhouette and diagonal fill as the entry.
    internal void AddIntro(Storyboard intro, SolidColorBrush ink, bool fast)
    {
        ShowState(ink, busy: false, animate: false, succeeded: false);
        // The gap between the silhouettes lies at 59–64% of the diagonal.
        // Fade the original outline in two beats at full resolution, without scaling it.
        var outline = new LinearGradientBrush { StartPoint = new(0, 0), EndPoint = new(1, 1) };
        void FadeStar(double offset, int delay)
        {
            var clear = ink.Color;
            clear.A = 0;
            var stop = new GradientStop { Color = clear, Offset = offset };
            outline.GradientStops.Add(stop);
            var fade = new ColorAnimation
            {
                From = clear, To = ink.Color, BeginTime = TimeSpan.FromMilliseconds(delay),
                Duration = TimeSpan.FromMilliseconds(fast ? 110 : 190),
                EnableDependentAnimation = true,
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            Storyboard.SetTarget(fade, stop);
            Storyboard.SetTargetProperty(fade, "Color");
            intro.Children.Add(fade);
        }
        FadeStar(.59, 0);
        FadeStar(.64, fast ? 60 : 115);
        Outline.Fill = outline;
        int hold = fast ? 245 : 465;
        int fill = fast ? 260 : 470;
        AddPass(intro, LeadClear, "Offset", 1, 1, 0, 1);
        AddPass(intro, Lead, "Offset", 1, 1, 0, 1);
        AddPass(intro, Trail, "Offset", 0, 1, hold, fill);
        AddPass(intro, TrailClear, "Offset", 0, 1, hold, fill - 30);
        AddPass(intro, Sweep, "Opacity", 0, .66, hold, 100);
        AddPass(intro, SweepOffset, "X", -1, 1, fast ? 315 : 590, fast ? 310 : 540);
    }

    private void FinishCycle(bool succeeded)
    {
        // Read the animated positions before Stop restores their base values.
        double trail = Trail.Offset, trailClear = TrailClear.Offset;
        double leadClear = LeadClear.Offset, lead = Lead.Offset;
        StopCycle();
        var finish = new Storyboard();
        _cycle = finish;
        int fill = succeeded ? 235 : 155;
        AddPass(finish, Trail, "Offset", trail, 1, 0, fill);
        AddPass(finish, TrailClear, "Offset", trailClear, 1, 0, fill);
        AddPass(finish, LeadClear, "Offset", leadClear, 1, 0, fill);
        AddPass(finish, Lead, "Offset", lead, 1, 0, fill);
        if (succeeded)
        {
            Sweep.Opacity = .62;
            AddPass(finish, SweepOffset, "X", -1, 1, 45, 320);
            foreach (var axis in new[] { "ScaleX", "ScaleY" })
            {
                var pulse = AddPass(finish, FinishScale, axis, 1, 1.11, 55, 155);
                pulse.KeyFrames.Add(new SplineDoubleKeyFrame
                {
                    KeyTime = TimeSpan.FromMilliseconds(420), Value = 1,
                    KeySpline = new KeySpline { ControlPoint1 = new Point(.2, .8), ControlPoint2 = new Point(.3, 1) }
                });
            }
        }
        finish.Completed += (_, _) =>
        {
            if (_cycle == finish) RefreshCycle(afterTurn: true);
        };
        finish.Begin();
    }

    private void RefreshCycle(bool afterTurn = false)
    {
        StopCycle();
        if (!_motionVisible || !_animate) return;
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
            AddPass(_cycle, SweepOffset, "X", -1, 1, afterTurn ? 10000 : 1200, 1050);
        }
        _cycle.Begin();
    }

    private static DoubleAnimationUsingKeyFrames AddPass(Storyboard cycle, DependencyObject target, string property,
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
        return pass;
    }
}
