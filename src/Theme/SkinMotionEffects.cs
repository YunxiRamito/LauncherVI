using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.Foundation;

namespace LauncherVI;

internal static class SkinMotionEffects
{
    internal static void FadeInArtwork(UIElement element)
    {
        var fade = new DoubleAnimation
        {
            From = 0, To = 1, Duration = new Duration(TimeSpan.FromMilliseconds(180)),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }, FillBehavior = FillBehavior.Stop
        };
        Storyboard.SetTarget(fade, element);
        Storyboard.SetTargetProperty(fade, "Opacity");
        var transition = new Storyboard();
        transition.Children.Add(fade);
        transition.Begin();
    }

    internal static void Tween(Storyboard story, DependencyObject target, string property,
        double from, double to, int milliseconds, SkinMotionSpec spec, int delay = 0,
        bool enableDependentAnimation = false)
    {
        if (from == to) return;
        var animation = new DoubleAnimationUsingKeyFrames { EnableDependentAnimation = enableDependentAnimation };
        animation.KeyFrames.Add(new DiscreteDoubleKeyFrame { KeyTime = TimeSpan.Zero, Value = from });
        // Hold the hidden pose throughout a stagger. BeginTime would expose the resting layout.
        if (delay > 0)
            animation.KeyFrames.Add(new DiscreteDoubleKeyFrame { KeyTime = TimeSpan.FromMilliseconds(delay), Value = from });
        animation.KeyFrames.Add(new SplineDoubleKeyFrame
        {
            KeyTime = TimeSpan.FromMilliseconds(delay + milliseconds), Value = to,
            KeySpline = new KeySpline
            {
                ControlPoint1 = new Point(spec.X1, spec.Y1),
                ControlPoint2 = new Point(spec.X2, spec.Y2)
            }
        });
        Storyboard.SetTarget(animation, target);
        Storyboard.SetTargetProperty(animation, property);
        story.Children.Add(animation);
    }

    // A ContentDialog lives in a separate Popup. Route it back to the owning XamlRoot
    // without sharing motion preferences or input hooks between launcher windows.
    private sealed record DialogScope(Func<SkinMotionPreset> Preset, Action<UIElement> AttachInput);
    private static readonly ConditionalWeakTable<UIElement, DialogScope> DialogScopes = new();

    internal static void BindDialogs(UIElement root, Func<SkinMotionPreset> preset, Action<UIElement> attachInput)
    {
        if (root.XamlRoot?.Content is { } host)
            DialogScopes.AddOrUpdate(host, new(preset, attachInput));
    }

    internal static void AttachDialog(ContentDialog dialog)
    {
        dialog.Opened += static (sender, _) => AnimateDialog(sender, opening: true);
        dialog.Closing += static (sender, args) =>
        {
            if (!args.Cancel) AnimateDialog(sender, opening: false);
        };
    }

    private static void AnimateDialog(ContentDialog dialog, bool opening)
    {
        if (dialog.XamlRoot?.Content is not { } host || !DialogScopes.TryGetValue(host, out var scope) ||
            AutomationProperties.GetAutomationId(dialog) is "LauncherRequiredUpdateDialog" or "LauncherAnnouncementDialog")
            return;
        if (opening) scope.AttachInput(dialog);
        var target = dialog.Content as FrameworkElement ?? dialog.Title as FrameworkElement ?? dialog;
        Pulse(target, scope.Preset(), opening, isDialog: true);
    }

    // Use only compositor properties on the target. Never replace the XAML transform
    // used by drag/layout, take a close deferral or leave cancelled dialogs dimmed.
    internal static void Pulse(FrameworkElement target, SkinMotionPreset preset, bool opening = false, bool isDialog = false)
    {
        if (preset is SkinMotionPreset.None or SkinMotionPreset.Native || !target.IsLoaded)
            return;
        try
        {
            var visual = ElementCompositionPreview.GetElementVisual(target);
            if (visual.Scale != Vector3.One || Math.Abs(visual.Opacity - 1) > .001f) return;
            var spec = SkinMotionPolicy.Spec(preset);
            var compositor = visual.Compositor;
            var ease = compositor.CreateCubicBezierEasingFunction(
                new Vector2(spec.X1, spec.Y1), new Vector2(spec.X2, spec.Y2));
            var duration = TimeSpan.FromMilliseconds(opening ? spec.EnterMs : spec.ExitMs);
            var fade = compositor.CreateScalarKeyFrameAnimation();
            fade.Duration = duration;
            if (opening)
                fade.InsertKeyFrame(0, .42f);
            else
                fade.InsertKeyFrame(.32f, isDialog ? .78f : .82f, ease);
            fade.InsertKeyFrame(1, 1, ease);
            visual.StartAnimation("Opacity", fade);

            if (spec.PressScale >= 1 || visual.Size.X <= 0 || visual.Size.Y <= 0) return;
            var scale = compositor.CreateVector3KeyFrameAnimation();
            scale.Duration = duration;
            var factor = (float)spec.PressScale;
            scale.InsertKeyFrame(opening ? 0 : .32f, new Vector3(factor, factor, 1), ease);
            scale.InsertKeyFrame(1, Vector3.One, ease);
            visual.CenterPoint = new Vector3(visual.Size / 2, 0);
            visual.StartAnimation("Scale", scale);
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or COMException)
        {
            // Unloading a popup or navigating during the pointer event is harmless.
        }
    }
}
