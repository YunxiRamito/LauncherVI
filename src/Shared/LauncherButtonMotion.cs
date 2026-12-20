using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;

namespace LauncherVI;

internal static class LauncherButtonMotion
{
    internal static void AttachFade(UIElement button)
    {
        var compositor = ElementCompositionPreview.GetElementVisual(button).Compositor;
        var ease = compositor.CreateCubicBezierEasingFunction(new(0.16f, 1f), new(0.30f, 1f));
        Microsoft.UI.Composition.ScalarKeyFrameAnimation Fade(float from, float to, int ms)
        {
            var fade = compositor.CreateScalarKeyFrameAnimation();
            fade.Target = "Opacity";
            fade.InsertKeyFrame(0, from);
            fade.InsertKeyFrame(1, to, ease);
            fade.Duration = TimeSpan.FromMilliseconds(ms);
            return fade;
        }
        ElementCompositionPreview.SetImplicitShowAnimation(button, Fade(0, 1, 175));
        ElementCompositionPreview.SetImplicitHideAnimation(button, Fade(1, 0, 120));
        // Rapid reflow can coalesce hide/show into one frame without starting a new show animation.
        button.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, static (sender, _) =>
        {
            if (sender is not UIElement { Visibility: Visibility.Visible } element) return;
            var visual = ElementCompositionPreview.GetElementVisual(element);
            visual.StopAnimation("Opacity");
            visual.Opacity = 1;
        });
    }
}
