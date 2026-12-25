using System.Numerics;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Windows.Foundation;

namespace LauncherVI;

// Compiled into both the shell and the built-in overlay. Pointer coordinates
// always belong to the stationary parent, never to the moving/scaling card.
internal sealed class WidgetHoldGesture
{
    private const int HoldMs = 300;
    private const int MouseBlankHoldMs = 160;
    private const double Slop = 5;
    private readonly FrameworkElement _target;
    private readonly UIElement _space;
    private readonly Func<DependencyObject?, bool> _canStart;
    private readonly Func<bool> _animate;
    private readonly Action<string> _playSound;
    private readonly Action _begin;
    private readonly Action<Point> _move;
    private readonly Action<bool> _end;
    private readonly Action? _tap;
    private readonly DispatcherQueueTimer _timer;
    private uint? _pointer;
    private Point _origin;
    private bool _mouse;
    private int _holdMs = HoldMs;
    private NativePoint _screenOrigin;
    private NativePoint _lastScreen;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int X, Y; }

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out NativePoint point);
    private ulong _timestamp;
    private bool _held, _moved, _ignoreClick, _pendingClick;

    internal WidgetHoldGesture(FrameworkElement handle, FrameworkElement target, UIElement space,
        Func<DependencyObject?, bool> canStart, Func<bool> animate, Action<string> playSound,
        Action begin, Action<Point> move, Action<bool> end, Action? tap = null)
    {
        _target = target;
        _space = space;
        _canStart = canStart;
        _animate = animate;
        _playSound = playSound;
        _begin = begin;
        _move = move;
        _end = end;
        _tap = tap;
        _timer = target.DispatcherQueue.CreateTimer();
        _timer.Interval = TimeSpan.FromMilliseconds(HoldMs);
        _timer.IsRepeating = false;
        _timer.Tick += (_, _) => Hold();
        handle.IsHoldingEnabled = false;
        handle.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(Press), true);
        handle.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler(Move), true);
        handle.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(Release), true);
        handle.AddHandler(UIElement.PointerCanceledEvent, new PointerEventHandler((_, e) =>
        {
            if (Matches(e)) Cancel();
        }), true);
        handle.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler((_, e) =>
        {
            // ButtonBase can lose capture before it bubbles the release.
            if (!Matches(e)) return;
            var press = _timestamp;
            handle.DispatcherQueue.TryEnqueue(() => { if (_timestamp == press) Cancel(); });
        }), true);
        handle.Unloaded += (_, _) => Cancel();
        if (handle is ButtonBase button && tap is not null)
            button.Click += (_, _) =>
            {
                if (_ignoreClick) return;
                if (_pointer is null) tap(); // Keyboard, automation or release already delivered.
                else _pendingClick = true;
            };
    }

    private bool Matches(PointerRoutedEventArgs e) => _pointer == e.Pointer.PointerId;

    private void Press(object sender, PointerRoutedEventArgs e)
    {
        if (_pointer is not null) return;
        _ignoreClick = false;
        if (!_canStart(e.OriginalSource as DependencyObject)) return;
        var point = e.GetCurrentPoint(_space);
        if (!point.Properties.IsLeftButtonPressed || !point.Properties.IsPrimary) return;
        // Buttons handle capture themselves. Don't steal it from child controls.
        if (sender is not ButtonBase && !_target.CapturePointer(e.Pointer)) return;
        _pointer = e.Pointer.PointerId;
        _origin = point.Position;
        _mouse = point.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Mouse &&
            GetCursorPos(out _screenOrigin);
        _lastScreen = _screenOrigin;
        _timestamp = point.Timestamp;
        // 鼠标在卡片非交互空白区（无 tap 动作）按下时缩短触发阈值并提供蓄力微缩放提示。
        _holdMs = _mouse && _tap is null ? MouseBlankHoldMs : HoldMs;
        _timer.Interval = TimeSpan.FromMilliseconds(_holdMs);
        if (_mouse && _tap is null)
            ArmingFeedback(true);
        _timer.Start();
    }

    private void Hold()
    {
        if (_pointer is null || _ignoreClick) return;
        _ignoreClick = _held = true;
        _begin();
        _playSound("select");
        Feedback(true);
        if (_mouse) CompositionTarget.Rendering += FollowMouse;
    }

    // ButtonBase can coalesce every move between press and release. Sample
    // only during an active mouse hold, using the stationary host's scale.
    private void FollowMouse(object? sender, object args)
    {
        if (!_held || !_target.IsLoaded || _space.XamlRoot is not { } root)
        {
            Cancel();
            return;
        }
        if (!GetCursorPos(out var next) || (next.X == _lastScreen.X && next.Y == _lastScreen.Y)) return;
        _lastScreen = next;
        var transform = root.Content.TransformToVisual(_space);
        var zero = transform.TransformPoint(default);
        var delta = transform.TransformPoint(new Point((next.X - _screenOrigin.X) / root.RasterizationScale,
            (next.Y - _screenOrigin.Y) / root.RasterizationScale));
        ApplyDelta(delta.X - zero.X, delta.Y - zero.Y);
    }

    private void Move(object sender, PointerRoutedEventArgs e)
    {
        if (Matches(e) && !(_mouse && _held) && e.GetCurrentPoint(_space).Properties.IsLeftButtonPressed)
            Track(e);
    }

    private void Track(PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(_space);
        // Preserve the distinction on busy frames and on coalesced pointer moves.
        if (point.Timestamp >= _timestamp + (ulong)_holdMs * 1000UL) Hold();
        ApplyDelta(point.Position.X - _origin.X, point.Position.Y - _origin.Y);
        if (_moved) e.Handled = true;
    }

    private void ApplyDelta(double x, double y)
    {
        if (!_moved && x * x + y * y < Slop * Slop) return;
        _ignoreClick = true;
        if (!_held) return; // Swiping before the hold threshold cancels the tap.
        _moved = true;
        _move(new Point(x, y));
    }

    private void Release(object sender, PointerRoutedEventArgs e)
    {
        if (!Matches(e)) return;
        Track(e);
        Finish(true);
    }

    internal void Cancel() => Finish(false);

    private void Finish(bool commit)
    {
        if (_pointer is null) return;
        _timer.Stop();
        _pointer = null;
        bool held = _held, moved = _moved, click = _pendingClick;
        _held = _moved = _pendingClick = false;
        if (_tap is null) _target.ReleasePointerCaptures();
        if (held)
        {
            if (_mouse) CompositionTarget.Rendering -= FollowMouse;
            Feedback(false);
            _end(commit && moved);
        }
        else if (_mouse && _tap is null)
        {
            ArmingFeedback(false);
        }
        if (_ignoreClick || !commit)
        {
            _ignoreClick = true;
            _target.DispatcherQueue.TryEnqueue(() => { if (_pointer is null) _ignoreClick = false; });
        }
        else if (click) _tap?.Invoke();
    }

    private void ArmingFeedback(bool arming)
    {
        var visual = ElementCompositionPreview.GetElementVisual(_target);
        if (!_target.IsLoaded || !_animate())
        {
            visual.StopAnimation("Scale");
            visual.Scale = Vector3.One;
            return;
        }
        var size = new Vector3((float)_target.ActualWidth, (float)_target.ActualHeight, 0);
        visual.CenterPoint = size / 2;
        float scale = arming ? 0.99f : 1f;
        var animation = visual.Compositor.CreateVector3KeyFrameAnimation();
        animation.InsertKeyFrame(1, new Vector3(scale, scale, 1),
            visual.Compositor.CreateCubicBezierEasingFunction(new Vector2(.2f, .8f), new Vector2(.25f, 1f)));
        animation.Duration = TimeSpan.FromMilliseconds(arming ? _holdMs : 90);
        visual.StartAnimation("Scale", animation);
    }

    private void Feedback(bool held)
    {
        var visual = ElementCompositionPreview.GetElementVisual(_target);
        if (!_target.IsLoaded || !_animate())
        {
            visual.StopAnimation("Scale");
            visual.Scale = Vector3.One;
            return;
        }
        var size = new Vector3((float)_target.ActualWidth, (float)_target.ActualHeight, 0);
        visual.CenterPoint = size / 2;
        // Bound the extra width on large cards to avoid clipping adjacent widgets.
        float scale = held ? 1 + Math.Min(.08f, 8 / Math.Max(1, Math.Max(size.X, size.Y))) : 1;
        var animation = visual.Compositor.CreateVector3KeyFrameAnimation();
        animation.InsertKeyFrame(1, new Vector3(scale, scale, 1),
            visual.Compositor.CreateCubicBezierEasingFunction(new Vector2(.18f, .82f), new Vector2(.22f, 1)));
        animation.Duration = TimeSpan.FromMilliseconds(held ? 140 : 110);
        visual.StartAnimation("Scale", animation);
    }
}
