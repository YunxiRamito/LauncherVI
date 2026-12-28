using Microsoft.UI;
using Microsoft.UI.Xaml.Media;
using Color = Windows.UI.Color;

namespace LauncherVI;

/// <summary>Neutral layers for controls sitting on a readable panel. Never use for popup backplates.</summary>
internal static class LauncherControlFill
{
    internal static bool IsDark(Brush surface) =>
        LauncherDialogTheme.Luminance(LauncherDialogTheme.ColorOf(surface, Colors.Black)) < .45;

    private static Color Layer(bool isDark, byte darkAlpha, byte lightAlpha) =>
        LauncherPalette.WithAlpha(isDark ? Colors.White : Colors.Black, isDark ? darkAlpha : lightAlpha);

    internal static Color Rest(bool isDark) => Layer(isDark, 16, 9);
    internal static Color Hover(bool isDark) => Layer(isDark, 27, 17);
    internal static Color Pressed(bool isDark) => Layer(isDark, 38, 25);
    internal static Color Stroke(bool isDark) => Layer(isDark, 21, 18);
}
