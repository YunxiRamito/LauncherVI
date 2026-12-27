using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace LauncherVI;

internal static class LauncherSearchTheme
{
    // Preserve the native two-DIP underline and update the brush in place so
    // an already focused control follows palette changes.
    internal static void Apply(TextBox box, Brush accent, Brush line, bool highContrast, Brush? selection = null)
    {
        if (accent is not SolidColorBrush stroke || line is not SolidColorBrush edge) return;
        const string key = "TextControlBorderBrushFocused";
        if (!box.Resources.TryGetValue(key, out var resource) || resource is not LinearGradientBrush border)
        {
            border = new LinearGradientBrush
            {
                MappingMode = BrushMappingMode.Absolute,
                StartPoint = new(0, 0),
                EndPoint = new(0, 2),
                RelativeTransform = new ScaleTransform { ScaleY = -1, CenterY = .5 },
                GradientStops = { new GradientStop { Offset = 1 }, new GradientStop { Offset = 1 } }
            };
            box.Resources[key] = border;
        }
        border.GradientStops[0].Color = stroke.Color;
        border.GradientStops[1].Color = highContrast ? stroke.Color : edge.Color;
        box.SelectionHighlightColor = selection as SolidColorBrush ?? stroke;
    }
}
