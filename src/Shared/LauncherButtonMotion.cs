using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;

namespace LauncherVI;

internal static class LauncherButtonMotion
{
    internal const double SheetOffset = 6;
    internal const double SheetScale = 0.97;

    internal static void SetSheetState(UIElement sheet, ScaleTransform scale, TranslateTransform offset,
        bool open, UIElement scrim)
    {
        scrim.Opacity = sheet.Opacity = open ? 1 : 0;
        offset.Y = open ? 0 : SheetOffset;
        scale.ScaleX = scale.ScaleY = open ? 1 : SheetScale;
    }

    internal static Storyboard SheetTransition(UIElement sheet, ScaleTransform scale, TranslateTransform offset,
        bool opening, UIElement scrim)
    {
        var duration = TimeSpan.FromMilliseconds(opening ? 220 : 170);
        var easing = new CubicEase { EasingMode = opening ? EasingMode.EaseOut : EasingMode.EaseIn };
        var storyboard = new Storyboard();
        void Add(DependencyObject target, string property, double from, double to)
        {
            var animation = new DoubleAnimation { From = from, To = to, Duration = duration, EasingFunction = easing };
            Storyboard.SetTarget(animation, target);
            Storyboard.SetTargetProperty(animation, property);
            storyboard.Children.Add(animation);
        }
        Add(scrim, "Opacity", scrim.Opacity, opening ? 1 : 0);
        Add(sheet, "Opacity", sheet.Opacity, opening ? 1 : 0);
        Add(offset, "Y", offset.Y, opening ? 0 : SheetOffset);
        Add(scale, "ScaleX", scale.ScaleX, opening ? 1 : SheetScale);
        Add(scale, "ScaleY", scale.ScaleY, opening ? 1 : SheetScale);
        return storyboard;
    }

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
