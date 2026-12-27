using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace LauncherVI;

// Shared only by native WinUI surfaces. The theme supplies color data, never a brush, URI or XAML.
internal static class SkinGlass
{
    internal static AcrylicBrush Brush(Color tint)
    {
        var color = Opaque(tint);
        return new AcrylicBrush
        {
            TintColor = color,
            TintOpacity = tint.A == 255 ? .30 : tint.A / 255d,
            FallbackColor = color
        };
    }

    internal static LinearGradientBrush Edge() => new()
    {
        StartPoint = new(.08, 0), EndPoint = new(.92, 1),
        GradientStops =
        {
            new GradientStop { Offset = 0, Color = Color.FromArgb(220, 255, 255, 255) },
            new GradientStop { Offset = .35, Color = Color.FromArgb(56, 255, 255, 255) },
            new GradientStop { Offset = .64, Color = Color.FromArgb(48, 12, 26, 40) },
            new GradientStop { Offset = 1, Color = Color.FromArgb(185, 255, 255, 255) }
        }
    };

    internal static Color Opaque(Color tint) => Color.FromArgb(255, tint.R, tint.G, tint.B);
}
