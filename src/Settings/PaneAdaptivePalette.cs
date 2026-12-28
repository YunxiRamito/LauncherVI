using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace LauncherVI;

/// <summary>
/// 设置子页面（Mod / 创意工坊等）共用的自适应调色板辅助类：
/// 原地修改 <see cref="SolidColorBrush.Color"/> 以让 XAML 的 <c>{StaticResource}</c>
/// 绑定随浅色 / 深色 / 高对比度与主题色即时生效，并同步派生按钮在普通 / 悬停 / 按下态的对比色。
/// </summary>
internal static class PaneAdaptivePalette
{
    internal static void ApplyBase(
        ResourceDictionary resources,
        string prefix,
        Brush card,
        Brush line,
        Brush text,
        Brush muted,
        Brush accent,
        Brush accentSoft)
    {
        Color cardColor = LauncherDialogTheme.ColorOf(card, Color.FromArgb(0xFF, 0x21, 0x1B, 0x27));
        Color lineColor = LauncherDialogTheme.ColorOf(line, Color.FromArgb(0xFF, 0x3E, 0x31, 0x47));
        Color textColor = LauncherDialogTheme.ColorOf(text, Color.FromArgb(0xFF, 0xFB, 0xF2, 0xF7));
        Color mutedColor = LauncherDialogTheme.ColorOf(muted, Color.FromArgb(0xFF, 0xBC, 0xA6, 0xB6));
        Color accentColor = LauncherDialogTheme.ColorOf(accent, Color.FromArgb(0xFF, 0xFF, 0x5C, 0x9D));
        Color accentSoftColor = LauncherDialogTheme.ColorOf(accentSoft, Color.FromArgb(0xFF, 0x4D, 0x28, 0x3F));

        bool isDark = LauncherDialogTheme.Luminance(cardColor) < 0.45;
        Color surfaceColor = LauncherPalette.Mix(cardColor, isDark ? Color.FromArgb(255, 0, 0, 0) : Color.FromArgb(255, 255, 255, 255), isDark ? 0.16 : 0.45);
        Color onAccentSoftColor = LauncherPalette.ReadableAccent(accentColor, accentSoftColor, textColor);

        SetBrush(resources, $"{prefix}CardBrush", cardColor);
        SetBrush(resources, $"{prefix}SurfaceBrush", surfaceColor);
        SetBrush(resources, $"{prefix}LineBrush", lineColor);
        SetBrush(resources, $"{prefix}TextBrush", textColor);
        SetBrush(resources, $"{prefix}MutedBrush", mutedColor);
        SetBrush(resources, $"{prefix}AccentBrush", accentColor);
        SetBrush(resources, $"{prefix}AccentSoftBrush", accentSoftColor);
        SetBrush(resources, $"{prefix}OnAccentSoftBrush", onAccentSoftColor);
        UpdateInteractiveBrushes(resources, prefix, surfaceColor, lineColor, textColor, accentColor, accentSoftColor, onAccentSoftColor, isDark, highContrast: false);
    }

    internal static void ApplyExtended(
        ResourceDictionary resources,
        string prefix,
        Brush surface,
        Brush onAccentSoft,
        bool highContrast)
    {
        Color surfaceColor = LauncherDialogTheme.ColorOf(surface, ColorOf(resources, $"{prefix}SurfaceBrush", Color.FromArgb(0xFF, 0x21, 0x1B, 0x27)));
        Color onSoftColor = LauncherDialogTheme.ColorOf(onAccentSoft, ColorOf(resources, $"{prefix}OnAccentSoftBrush", Color.FromArgb(0xFF, 0xFB, 0xF2, 0xF7)));
        Color lineColor = ColorOf(resources, $"{prefix}LineBrush", Color.FromArgb(0xFF, 0x3E, 0x31, 0x47));
        Color textColor = ColorOf(resources, $"{prefix}TextBrush", Color.FromArgb(0xFF, 0xFB, 0xF2, 0xF7));
        Color accentColor = ColorOf(resources, $"{prefix}AccentBrush", Color.FromArgb(0xFF, 0xFF, 0x5C, 0x9D));
        Color accentSoftColor = ColorOf(resources, $"{prefix}AccentSoftBrush", Color.FromArgb(0xFF, 0x4D, 0x28, 0x3F));
        bool isDark = LauncherDialogTheme.Luminance(surfaceColor) < 0.45;

        SetBrush(resources, $"{prefix}SurfaceBrush", surfaceColor);
        SetBrush(resources, $"{prefix}OnAccentSoftBrush", onSoftColor);
        UpdateInteractiveBrushes(resources, prefix, surfaceColor, lineColor, textColor, accentColor, accentSoftColor, onSoftColor, isDark, highContrast);
    }

    private static void UpdateInteractiveBrushes(
        ResourceDictionary resources,
        string prefix,
        Color surfaceColor,
        Color lineColor,
        Color textColor,
        Color accentColor,
        Color accentSoftColor,
        Color onSoftColor,
        bool isDark,
        bool highContrast)
    {
        Color hoverFill = highContrast ? accentSoftColor : LauncherControlFill.Hover(isDark);
        Color pressedFill = highContrast ? accentSoftColor : LauncherControlFill.Pressed(isDark);
        Color borderHover = highContrast ? accentColor : LauncherControlFill.Stroke(isDark);
        Color hoverForeground = highContrast ? onSoftColor : textColor;
        Color accentHover = highContrast ? accentSoftColor : LauncherPalette.Mix(accentSoftColor, accentColor, isDark ? 0.18 : 0.14);
        Color accentPressed = highContrast ? accentSoftColor : LauncherPalette.Mix(accentSoftColor, accentColor, isDark ? 0.30 : 0.24);

        if (resources.ContainsKey($"{prefix}CommandBrush"))
            SetBrush(resources, $"{prefix}CommandBrush", highContrast ? surfaceColor : LauncherControlFill.Rest(isDark));
        if (resources.ContainsKey($"{prefix}CommandStrokeBrush"))
            SetBrush(resources, $"{prefix}CommandStrokeBrush", highContrast ? lineColor : LauncherControlFill.Stroke(isDark));
        SetBrush(resources, $"{prefix}ControlHoverBrush", hoverFill);
        SetBrush(resources, $"{prefix}ControlPressedBrush", pressedFill);
        SetBrush(resources, $"{prefix}BorderHoverBrush", borderHover);
        SetBrush(resources, $"{prefix}ControlHoverForegroundBrush", hoverForeground);
        SetBrush(resources, $"{prefix}AccentHoverBrush", accentHover);
        SetBrush(resources, $"{prefix}AccentPressedBrush", accentPressed);
    }

    private static Color ColorOf(ResourceDictionary resources, string key, Color fallback) =>
        resources.TryGetValue(key, out object? value) && value is SolidColorBrush brush
            ? brush.Color
            : fallback;

    /// <summary>Missing keys already reported, so a stale page doesn't spam the log on every theme switch.</summary>
    private static readonly HashSet<string> ReportedMissingKeys = new(StringComparer.OrdinalIgnoreCase);

    private static void SetBrush(ResourceDictionary resources, string key, Color color)
    {
        if (resources.TryGetValue(key, out object? value) && value is SolidColorBrush brush)
        {
            if (brush.Color != color)
                brush.Color = color;
            return;
        }

        // 资源不存在时以前是静默跳过：新页面漏声明一个 {prefix}xxxBrush，对应的控件就永远
        // 停在 XAML 的初始颜色上，而且没有任何提示。记一次日志，接新页面时能立刻发现。
        if (ReportedMissingKeys.Add(key))
            LauncherVI.Engine.LauncherLog.Write("settings", $"调色板资源缺失：{key}（页面 XAML 未声明，该项颜色不会随主题更新）");
    }
}
