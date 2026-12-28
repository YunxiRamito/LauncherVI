using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;

namespace LauncherVI;

internal static class LauncherButtonMotion
{
    internal static void AttachFade(UIElement button) => AttachFade(button, 120);

    internal static void AttachFade(UIElement button, int milliseconds)
    {
        var compositor = ElementCompositionPreview.GetElementVisual(button).Compositor;
        var ease = compositor.CreateCubicBezierEasingFunction(new(0.16f, 1f), new(0.30f, 1f));
        var showFade = compositor.CreateScalarKeyFrameAnimation();
        showFade.Target = "Opacity";
        showFade.InsertKeyFrame(0, 0);
        showFade.InsertKeyFrame(1, 1, ease);
        showFade.Duration = TimeSpan.FromMilliseconds(milliseconds);
        ElementCompositionPreview.SetImplicitShowAnimation(button, showFade);
        // Never attach an implicit hide animation: collapsing a page or reflowing a list
        // while the previous visual stays at partial opacity leaves cross-page ghosting.
        ElementCompositionPreview.SetImplicitHideAnimation(button, null);
        button.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, static (sender, _) =>
        {
            if (sender is not UIElement element) return;
            var visual = ElementCompositionPreview.GetElementVisual(element);
            visual.StopAnimation("Opacity");
            visual.Opacity = element.Visibility == Visibility.Visible ? 1f : 0f;
        });
    }
}
