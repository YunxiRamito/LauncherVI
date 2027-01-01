using System.Diagnostics;
using System.Numerics;
using InsetClip = Microsoft.UI.Composition.InsetClip;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.UI.ViewManagement;

namespace LauncherVI;

public sealed partial class SaveCloudIndicator : UserControl
{
    private readonly AccessibilitySettings _accessibility = new();
    private readonly UISettings _system = new();
    private readonly List<(UIElement Element, long Token)> _visibility = new();
    private Brush? _accent, _muted;
    private bool _enabled, _reduceMotion, _active, _animating;
    private double _progress;
    private long _lastFrame;
    private Storyboard? _sweep;

    public SaveCloudIndicator()
    {
        InitializeComponent();
        LoopingMotion.Track(this, TrackVisibility);
    }

    internal void SetState(bool enabled, bool reduceMotion, Brush accent, Brush muted)
    {
        bool changed = _accent is not null && _enabled != enabled;
        (_enabled, _reduceMotion, _accent, _muted) = (enabled, reduceMotion, accent, muted);
        Refresh(changed);
    }

    // 选档浮层收起时仍留在可视树中；同时处理窗口最小化和控件卸载。
    private void TrackVisibility(bool visible)
    {
        foreach (var (element, token) in _visibility)
            element.UnregisterPropertyChangedCallback(VisibilityProperty, token);
        _visibility.Clear();
        if (visible)
        {
            for (DependencyObject? node = this; node is not null; node = VisualTreeHelper.GetParent(node))
                if (node is UIElement element)
                    _visibility.Add((element, element.RegisterPropertyChangedCallback(VisibilityProperty, VisibilityChanged)));
        }
        VisibilityChanged(this, VisibilityProperty);
    }

    private void VisibilityChanged(DependencyObject sender, DependencyProperty property)
    {
        bool active = _visibility.Count > 0 && _visibility.All(item => item.Element.Visibility == Visibility.Visible);
        if (active == _active) return;
        _active = active;
        Refresh(false);
    }

    private void Refresh(bool changed)
    {
        if (_accent is null || _muted is null) return;
        bool contrast = _accessibility.HighContrast;
        Brush? foreground = contrast ? new SolidColorBrush(_system.GetColorValue(UIColorType.Foreground)) : null;
        CloudOutline.Stroke = OffLabel.Foreground = foreground ?? _muted;
        CloudFill.Fill = OnLightLabel.Foreground = OnLabel.Foreground = foreground ?? _accent;

        bool animate = _active && !_reduceMotion && !contrast && _system.AnimationsEnabled;
        if (animate && changed)
        {
            SetSweep(false);
            _lastFrame = Stopwatch.GetTimestamp();
            if (!_animating) CompositionTarget.Rendering += Advance;
            _animating = true;
            return;
        }
        // 刷新调色板不重播动画，也不打断正在进行的切换。
        if (animate && _animating) return;
        Settle(animate);
    }

    private void Settle(bool animate)
    {
        double target = _enabled ? 1 : 0;
        if (_animating || _progress != target)
        {
            if (_animating) CompositionTarget.Rendering -= Advance;
            _animating = false;
            _progress = target;
            Paint();
        }
        SetSweep(animate && _enabled);
    }

    // 两个方向共用一条时间线，反向时从当前帧继续，关闭加快回收。
    private void Advance(object? sender, object args)
    {
        long now = Stopwatch.GetTimestamp();
        double elapsed = Stopwatch.GetElapsedTime(_lastFrame, now).TotalMilliseconds;
        _lastFrame = now;
        _progress += elapsed / (_enabled ? 510 : -180);
        if (_enabled ? _progress >= 1 : _progress <= 0) Settle(true);
        else Paint();
    }

    private void Paint()
    {
        static double Ease(double t)
        {
            t = Math.Clamp(t, 0, 1);
            return t * t * (3 - 2 * t);
        }
        double cloud = Ease(_progress / .42);
        double label = Ease((_progress - .42) / .34);
        double weight = Ease((_progress - .76) / .24);
        Wipe(CloudOutline, cloud, false);
        Wipe(CloudFill, cloud, true);
        Wipe(OffLabel, label, false);
        Wipe(OnLightLabel, label, true);
        if (label == 1) OnLightLabel.Opacity = 1 - weight;
        OnLabel.Opacity = weight;
    }

    // 相邻两层使用同一条斜边。只在过渡中裁剪，不改动宿主传入的画刷或文字布局。
    private static void Wipe(FrameworkElement layer, double progress, bool incoming)
    {
        var visual = ElementCompositionPreview.GetElementVisual(layer);
        if (progress is 0 or 1)
        {
            layer.Opacity = incoming ? progress : 1 - progress;
            if (visual.Clip is InsetClip old)
            {
                visual.Clip = null;
                old.Dispose();
            }
            return;
        }
        layer.Opacity = 1;
        if (visual.Clip is not InsetClip clip)
        {
            clip = visual.Compositor.CreateInsetClip(-12, -4, -12, -4);
            clip.TransformMatrix = new Matrix3x2(1, 0, -.4f, 1, 5, 0);
            visual.Clip = clip;
        }
        float width = (float)layer.ActualWidth;
        float edge = (width + 12) * (float)progress - 6;
        if (incoming) clip.RightInset = width - edge;
        else clip.LeftInset = edge;
    }

    private void SetSweep(bool play)
    {
        if (play == (_sweep is not null)) return;
        if (!play)
        {
            _sweep?.Stop();
            _sweep = null;
            CloudSweep.Opacity = 0;
            return;
        }
        // 只移动细光带，首帧和循环接缝都停在云外，不闪动主体。
        CloudSweep.Opacity = .28;
        _sweep = new Storyboard { Duration = TimeSpan.FromSeconds(12), RepeatBehavior = RepeatBehavior.Forever };
        SkinMotionEffects.Tween(_sweep, SweepOffset, "X", -1, 1, 1050,
            SkinMotionPolicy.Spec(SkinMotionPreset.None), 9800, enableDependentAnimation: true);
        _sweep.Begin();
    }
}
