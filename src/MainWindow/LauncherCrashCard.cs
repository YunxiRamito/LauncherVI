namespace LauncherVI;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;

/// <summary>弹窗底部的按钮：文案、自动化 id、是否强调色，以及点下去做什么（<c>null</c> = 摆设）。</summary>
internal readonly record struct LauncherCrashCardButton(string Text, string AutomationId, bool Accent, Action? Invoke);

/// <summary>
/// 崩溃弹窗那张「卡片」的构造：真弹窗和截图诱饵共用同一套排版，
/// 差别只在传进去的文字（和按钮点不点得动）。
/// <para>
/// 两边的卡片尺寸刻意保持一致 —— 诱饵窗口要和弹窗窗口严丝合缝地重合，
/// 文字长短不一把卡片撑高就会露馅，所以正文在上、按钮贴底，多出来的高度留给中间。
/// </para>
/// </summary>
internal static class LauncherCrashCard
{
    /// <summary>卡片宽度（DIP）。ContentDialog 的默认最大宽度就是 548，观感一致。</summary>
    internal const double Width = 548;

    private const double SidePadding = 26;
    private const double VerticalPadding = 24;

    internal static Border Build(IReadOnlyList<UIElement> lines, IReadOnlyList<Button> buttons,
        LauncherPalette palette, bool rounded)
    {
        var body = new StackPanel { Spacing = 10 };
        foreach (UIElement line in lines)
            body.Children.Add(line);

        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        foreach (Button button in buttons)
            row.Children.Add(button);

        var footer = new Grid { Margin = new Thickness(0, 18, 0, 0) };
        footer.Children.Add(row);

        // 正文在上、按钮贴底：多出来的高度留给中间那一行，卡片本身不会被文字撑变形。
        var layout = new Grid();
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid.SetRow(body, 0);
        Grid.SetRow(footer, 2);
        layout.Children.Add(body);
        layout.Children.Add(footer);

        return new Border
        {
            Background = new SolidColorBrush(palette.Surface),
            BorderBrush = new SolidColorBrush(palette.Line),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(rounded ? 10 : 0),
            Padding = new Thickness(SidePadding, VerticalPadding, SidePadding, VerticalPadding),
            Child = layout,
        };
    }

    internal static TextBlock Line(string text, double fontSize, Windows.UI.Color color,
        Windows.UI.Text.FontWeight weight) => new()
        {
            Text = text,
            FontSize = fontSize,
            FontWeight = weight,
            Foreground = new SolidColorBrush(color),
            TextWrapping = TextWrapping.Wrap,
            FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI"),
        };

    /// <summary>一句话里只有一段重点加粗（诱饵第三行的「务必」）：切成三段内联。</summary>
    internal static TextBlock Emphasis(string prefix, string strong, string suffix, double fontSize,
        Windows.UI.Color color)
    {
        TextBlock line = Line(string.Empty, fontSize, color, Microsoft.UI.Text.FontWeights.Normal);
        if (strong.Length == 0)
        {
            line.Text = prefix + suffix;
            return line;
        }

        line.Inlines.Add(new Run { Text = prefix });
        line.Inlines.Add(new Run { Text = strong, FontWeight = Microsoft.UI.Text.FontWeights.Bold });
        line.Inlines.Add(new Run { Text = suffix });
        return line;
    }

    internal static Button CreateButton(LauncherCrashCardButton descriptor, LauncherPalette palette,
        bool rounded = true)
    {
        Windows.UI.Color background = descriptor.Accent ? palette.AccentStrong : palette.Surface;
        Windows.UI.Color foreground = descriptor.Accent ? palette.AccentText : palette.Text;
        Windows.UI.Color border = descriptor.Accent ? palette.AccentStrong : palette.Line;
        Windows.UI.Color hover = descriptor.Accent ? palette.Accent : palette.AccentSoft;

        var button = new Button
        {
            Content = descriptor.Text,
            MinWidth = 104,
            Padding = new Thickness(14, 6, 14, 7),
            CornerRadius = new CornerRadius(rounded ? 6 : 0),
            Background = new SolidColorBrush(background),
            Foreground = new SolidColorBrush(foreground),
            BorderBrush = new SolidColorBrush(border),
            BorderThickness = new Thickness(1),
        };
        // 模板自带的指针/按下画刷不会跟着 Background 走，这里把用得到的那几个键覆盖掉。
        button.Resources["ButtonBackgroundPointerOver"] = new SolidColorBrush(hover);
        button.Resources["ButtonBackgroundPressed"] = new SolidColorBrush(hover);
        button.Resources["ButtonBorderBrushPointerOver"] = new SolidColorBrush(border);
        button.Resources["ButtonBorderBrushPressed"] = new SolidColorBrush(border);
        button.Resources["ButtonForegroundPointerOver"] = new SolidColorBrush(foreground);
        button.Resources["ButtonForegroundPressed"] = new SolidColorBrush(foreground);
        AutomationProperties.SetAutomationId(button, descriptor.AutomationId);

        if (descriptor.Invoke is { } invoke)
            button.Click += (_, _) => invoke();
        else
            button.IsHitTestVisible = false;   // 诱饵上的按钮只是长得一样，点不动
        return button;
    }


}
