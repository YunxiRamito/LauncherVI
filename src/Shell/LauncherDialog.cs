using System.Runtime.InteropServices;
using LauncherVI.Engine;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace LauncherVI;

/// <summary>
/// 弹窗配色：主窗口调色板（或设置页画刷）转成 ContentDialog 需要的颜色集合。
/// 圆角跟随窗口风格，暗色跟随调色板，避免弹窗和主界面两套观感。
/// </summary>
internal readonly record struct LauncherDialogTheme(
    Color Surface,
    Color Line,
    Color Title,
    Color Text,
    Color Muted,
    Color Accent,
    Color OnAccent,
    bool IsDark,
    bool Rounded)
{
    internal static LauncherDialogTheme FromPalette(LauncherPalette palette, bool rounded) =>
        new(palette.Surface, palette.Line, palette.Text, palette.Text, palette.Muted, palette.AccentStrong,
            palette.AccentText, palette.IsDark, rounded);

    /// <summary>设置页只有画刷：暗色按卡片底色的亮度推断，圆角默认跟主窗口一致。</summary>
    internal static LauncherDialogTheme FromBrushes(Brush surface, Brush line, Brush title, Brush text, Brush muted,
        Brush accent, bool rounded)
    {
        Color card = ColorOf(surface, Colors.White);
        Color accentColor = ColorOf(accent, Colors.DodgerBlue);
        return new LauncherDialogTheme(
            card,
            ColorOf(line, Colors.Gray),
            ColorOf(title, Colors.Black),
            ColorOf(text, Colors.Black),
            ColorOf(muted, Colors.Gray),
            accentColor,
            ContrastOn(accentColor),
            Luminance(card) < 0.45,
            rounded);
    }

    /// <summary>外壳把 ControlCornerRadius 写成 0 就是直角模式，弹窗跟着走。</summary>
    internal static bool RoundedFromResources() =>
        Application.Current.Resources.TryGetValue("ControlCornerRadius", out object? value)
        && value is CornerRadius radius
        && radius.TopLeft > 0;

    internal static Color ColorOf(Brush? brush, Color fallback) =>
        brush is SolidColorBrush solid ? solid.Color : fallback;

    /// <summary>强调色上的文字颜色：亮底用黑字，暗底用白字。</summary>
    internal static Color ContrastOn(Color background) => Luminance(background) > 0.55 ? Colors.Black : Colors.White;

    internal static double Luminance(Color color) =>
        (0.299 * color.R + 0.587 * color.G + 0.114 * color.B) / 255d;
}

/// <summary>
/// 所有应用内弹窗的统一工厂：背景 / 边框 / 标题字色 / 正文 / 按钮强调色都走调色板，
/// 主题跟随 <see cref="LauncherDialogTheme.IsDark"/>，圆角跟随窗口风格。
/// </summary>
internal static class LauncherDialog
{
    private static readonly SemaphoreSlim _dialogGate = new(1, 1);

    /// <summary>
    /// 串行展示应用内 <see cref="ContentDialog"/>：WinUI 3 同一时间只允许打开一个弹窗，
    /// 并发调用会抛出 <see cref="COMException"/> (0x80000019)。这里通过信号量串行排队，
    /// 并在遇到未受控弹窗或窗口已关闭时捕获 <see cref="COMException"/> 安全返回。
    /// </summary>
    internal static async Task<ContentDialogResult> ShowSerializedAsync(ContentDialog dialog, string logCategory = "ui") =>
        await TryShowSerializedAsync(dialog, logCategory).ConfigureAwait(true) ?? ContentDialogResult.None;

    /// <summary>
    /// 与 <see cref="ShowSerializedAsync"/> 共用同一把串行锁，但在弹窗未能展示时返回 <see langword="null"/>，
    /// 供需要区分「用户主动取消」与「弹窗展示失败」的调用方（如遥测授权提示）使用。
    /// </summary>
    internal static async Task<ContentDialogResult?> TryShowSerializedAsync(ContentDialog dialog, string logCategory = "ui")
    {
        await _dialogGate.WaitAsync().ConfigureAwait(true);
        try
        {
            if (dialog.XamlRoot is null)
                return null;
            return await dialog.ShowAsync();
        }
        catch (Exception error) when (error is COMException or InvalidOperationException or UnauthorizedAccessException)
        {
            LauncherLog.Write(logCategory, $"弹窗展示被跳过或失败（{error.GetType().Name}）：{error.Message}");
            return null;
        }
        finally
        {
            _dialogGate.Release();
        }
    }

    internal static ContentDialog Create(XamlRoot root, LauncherDialogTheme theme, string title, object content,
        string? primaryButtonText = null, string? secondaryButtonText = null, string? closeButtonText = null,
        ContentDialogButton defaultButton = ContentDialogButton.Primary)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = root,
            RequestedTheme = theme.IsDark ? ElementTheme.Dark : ElementTheme.Light,
            Background = new SolidColorBrush(theme.Surface),
            BorderBrush = new SolidColorBrush(theme.Line),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(theme.Rounded ? 10 : 0),
            Title = new TextBlock
            {
                Text = title,
                FontSize = 18,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = new SolidColorBrush(theme.Title),
                TextWrapping = TextWrapping.Wrap,
            },
            Content = content,
            DefaultButton = defaultButton,
        };

        if (primaryButtonText is not null)
            dialog.PrimaryButtonText = primaryButtonText;
        if (secondaryButtonText is not null)
            dialog.SecondaryButtonText = secondaryButtonText;
        if (closeButtonText is not null)
            dialog.CloseButtonText = closeButtonText;

        // 模板里的默认画刷不会因为我们给元素赋值就跟着变，这里直接覆盖模板用到的几个键。
        SolidColorBrush accent = new(theme.Accent);
        SolidColorBrush onAccent = new(theme.OnAccent);
        dialog.Resources["ContentDialogBackground"] = new SolidColorBrush(theme.Surface);
        dialog.Resources["ContentDialogBorderBrush"] = new SolidColorBrush(theme.Line);
        dialog.Resources["ContentDialogTopOverlay"] = new SolidColorBrush(Colors.Transparent);
        dialog.Resources["ContentDialogSeparatorBorderBrush"] = new SolidColorBrush(theme.Line);
        dialog.Resources["AccentButtonBackground"] = accent;
        dialog.Resources["AccentButtonBackgroundPointerOver"] = accent;
        dialog.Resources["AccentButtonBackgroundPressed"] = accent;
        dialog.Resources["AccentButtonForeground"] = onAccent;
        dialog.Resources["AccentButtonForegroundPointerOver"] = onAccent;
        dialog.Resources["AccentButtonForegroundPressed"] = onAccent;
        return dialog;
    }

    /// <summary>可滚动的正文（错误详情、更新日志都走这里）。</summary>
    internal static ScrollViewer Scroll(object content, double maxHeight = 340) => new()
    {
        Content = content,
        MaxHeight = maxHeight,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
    };

    /// <summary>一段弹窗正文：默认正文字号，<paramref name="monospace"/> 时用等宽（日志 / 堆栈）。</summary>
    internal static TextBlock Text(string text, LauncherDialogTheme theme, bool monospace = false, double fontSize = 13) =>
        new()
        {
            Text = text,
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true,
            FontSize = monospace ? Math.Min(fontSize, 12) : fontSize,
            Foreground = new SolidColorBrush(theme.Text),
            FontFamily = monospace
                ? new FontFamily("Consolas, Segoe UI Variable Text, Segoe UI")
                : new FontFamily("Segoe UI Variable Text, Segoe UI"),
        };
}
