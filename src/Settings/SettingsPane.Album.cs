using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;

namespace LauncherVI;

public sealed partial class SettingsPane
{
    // Keep the original search field, clear button and keyboard handling.
    private void AddAlbumSearchTrim(Brush blue, Brush red, SkinLayoutScope scope)
    {
        if (NavSearchHost.Children.OfType<FontIcon>().FirstOrDefault() is not { } icon) return;
        scope.Set(icon, FrameworkElement.MarginProperty, new Thickness(39, 0, 0, 0));
        scope.Set(icon, FontIcon.GlyphProperty, "\uE715");
        scope.Set(icon, FontIcon.FontSizeProperty, 17d);
        scope.Set(icon, IconElement.ForegroundProperty, blue);
        scope.Set(NavSearchBox, Control.PaddingProperty, new Thickness(64, 5, 10, 5));
        var trim = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 4, Margin = new Thickness(12, 0, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center,
            RenderTransform = new SkewTransform { AngleX = -23, CenterY = 9 },
            IsHitTestVisible = false, Opacity = .78
        };
        foreach (var ink in new[] { red, blue, red })
            trim.Children.Add(new Border { Width = 3, Height = 18, Background = ink });
        AutomationProperties.SetAccessibilityView(trim, AccessibilityView.Raw);
        NavSearchHost.Children.Add(trim);
        scope.OnReset(() => NavSearchHost.Children.Remove(trim));
    }

    private static void AddAlbumSeal(Button button, Grid face, Brush ink, bool animate, SkinLayoutScope scope)
    {
        var seal = new Grid
        {
            Width = 31, Height = 21, IsHitTestVisible = false, HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top, Opacity = 0,
            RenderTransform = new RotateTransform { CenterX = 20, CenterY = 10, Angle = -12 }
        };
        // Three cancellation lines end at the circular stamp. The seal stays out of the hit target.
        var lines = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Left };
        foreach (double width in new[] { 12d, 11d, 12d })
            lines.Children.Add(new Border { Background = ink, Width = width, Height = 1, HorizontalAlignment = HorizontalAlignment.Right });
        seal.Children.Add(lines);
        seal.Children.Add(new Border
        {
            Width = 21, Height = 21, HorizontalAlignment = HorizontalAlignment.Right,
            CornerRadius = new CornerRadius(11), BorderThickness = new Thickness(1.4), BorderBrush = ink,
            Child = new FontIcon { Glyph = "\uE73E", FontSize = 11, Foreground = ink,
                FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets") }
        });
        Grid.SetColumnSpan(seal, 2);
        AutomationProperties.SetAccessibilityView(seal, AccessibilityView.Raw);
        face.Children.Add(seal);
        var original = face.Translation;
        var transition = face.TranslationTransition;
        if (animate) face.TranslationTransition = new Vector3Transition { Duration = TimeSpan.FromMilliseconds(125) };
        void Refresh(DependencyObject _, DependencyProperty __)
        {
            bool active = button.IsPressed || button.FocusState == FocusState.Keyboard;
            seal.Opacity = active ? 1 : button.IsPointerOver ? .58 : 0;
            if (animate) face.Translation = original + new System.Numerics.Vector3(0,
                button.IsPressed ? 0 : button.IsPointerOver ? -2 : 0, 0);
        }
        long over = button.RegisterPropertyChangedCallback(ButtonBase.IsPointerOverProperty, Refresh);
        long press = button.RegisterPropertyChangedCallback(ButtonBase.IsPressedProperty, Refresh);
        long focus = button.RegisterPropertyChangedCallback(Control.FocusStateProperty, Refresh);
        scope.OnReset(() =>
        {
            button.UnregisterPropertyChangedCallback(ButtonBase.IsPointerOverProperty, over);
            button.UnregisterPropertyChangedCallback(ButtonBase.IsPressedProperty, press);
            button.UnregisterPropertyChangedCallback(Control.FocusStateProperty, focus);
            face.Children.Remove(seal);
            if (!animate) return;
            face.TranslationTransition = transition;
            face.Translation = original;
        });
        Refresh(button, Control.FocusStateProperty);
    }
}
