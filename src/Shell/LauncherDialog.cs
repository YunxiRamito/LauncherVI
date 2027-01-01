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
    // Accent 用于文字，可能已调整对比度。填充需与原配的 OnAccent 成对使用。
    internal Color ControlAccent { get; init; } = Accent;

    internal static LauncherDialogTheme FromPalette(LauncherPalette palette, bool rounded) =>
        new(palette.Surface, palette.Line, palette.Text, palette.Text, palette.Muted, palette.AccentStrong,
            palette.AccentText, palette.IsDark, rounded) { ControlAccent = palette.Accent };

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
    internal static async Task<ContentDialogResult?> TryShowSerializedAsync(ContentDialog dialog, string logCategory = "ui",
        Func<bool>? canShow = null, CancellationToken cancellation = default)
    {
        var owner = dialog.XamlRoot;
        if (owner == null) return null;
        var gate = LauncherCornerStyle.State(owner.Content)?.Dialogs;
        if (gate != null)
        {
            try { await gate.WaitAsync(cancellation).ConfigureAwait(true); }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { return null; }
        }
        try
        {
            // Navigation or a catalog refresh can retire the caller while a prior dialog owns the gate.
            if (!ReferenceEquals(owner, dialog.XamlRoot) || canShow?.Invoke() == false)
                return null;
            if (cancellation.IsCancellationRequested) return null;
            var dispatcher = dialog.DispatcherQueue;
            using var registration = cancellation.Register(() => dispatcher.TryEnqueue(() =>
            {
                try { dialog.Hide(); }
                catch (Exception error) when (error is COMException or InvalidOperationException) { }
            }));
            var result = await dialog.ShowAsync();
            return cancellation.IsCancellationRequested ? null : result;
        }
        catch (Exception error) when (error is COMException or InvalidOperationException or UnauthorizedAccessException)
        {
            LauncherLog.Write(logCategory, $"弹窗展示被跳过或失败（{error.GetType().Name}）：{error.Message}");
            return null;
        }
        finally
        {
            gate?.Release();
        }
    }

    internal static ContentDialog Create(XamlRoot root, LauncherDialogTheme theme, string title, object content,
        string? primaryButtonText = null, string? secondaryButtonText = null, string? closeButtonText = null,
        ContentDialogButton defaultButton = ContentDialogButton.Primary, bool useNativeTitle = false)
    {
        bool highContrast = new Windows.UI.ViewManagement.AccessibilitySettings().HighContrast;
        var dialog = new ContentDialog
        {
            XamlRoot = root,
            RequestedTheme = highContrast ? ElementTheme.Default : theme.IsDark ? ElementTheme.Dark : ElementTheme.Light,
            Background = new SolidColorBrush(theme.Surface),
            BorderBrush = new SolidColorBrush(theme.Line),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(LauncherCornerStyle.State(root.Content)?.Resolve(theme.Rounded, 10) ?? (theme.Rounded ? 10 : 0)),
            // Forms with a native scrolling presenter must not share a title visual across templates.
            Title = useNativeTitle ? title : new TextBlock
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

        if (!highContrast)
        {
            dialog.Resources["ContentDialogBackground"] = dialog.Background;
            dialog.Resources["ContentDialogBorderBrush"] = dialog.BorderBrush;
            dialog.Resources["ContentDialogTopOverlay"] = new SolidColorBrush(Colors.Transparent);
            dialog.Resources["ContentDialogSeparatorBorderBrush"] = dialog.BorderBrush;
            dialog.Resources["ContentDialogForeground"] = new SolidColorBrush(theme.Text);
            ApplyControlPalette(dialog.Resources, theme);
        }
        SkinMotionEffects.AttachDialog(dialog);
        return dialog;
    }

    // Popup 有自己的资源查找范围。只设置 RequestedTheme 不能替代控件模板中的主题画刷。
    private static void ApplyControlPalette(ResourceDictionary resources, LauncherDialogTheme theme)
    {
        var text = new SolidColorBrush(theme.Text);
        var accent = new SolidColorBrush(theme.ControlAccent);
        var ink = new SolidColorBrush(theme.OnAccent);
        var line = new SolidColorBrush(theme.Line);
        resources["TextFillColorPrimaryBrush"] = text;
        resources["TextFillColorSecondaryBrush"] = new SolidColorBrush(theme.Muted);
        resources["TextControlBorderBrushFocused"] = accent;
        resources["TextControlSelectionHighlightColor"] = accent;
        resources["ComboBoxItemPillFillBrush"] = accent;
        resources["ComboBoxDropDownBackground"] = new SolidColorBrush(theme.Surface);
        resources["ComboBoxDropDownBorderBrush"] = line;
        foreach (var (state, amount) in new[] { ("", 0d), ("PointerOver", 0.08), ("Pressed", 0.16) })
        {
            var soft = new SolidColorBrush(LauncherPalette.Mix(theme.Surface, theme.ControlAccent, 0.06 + amount));
            // 加深浅色字下的底色、提亮深色字下的底色，避免悬停时损失对比度。
            var emphasis = amount == 0 ? accent : new SolidColorBrush(LauncherPalette.Mix(theme.ControlAccent,
                LauncherDialogTheme.Luminance(theme.OnAccent) > 0.5 ? Colors.Black : Colors.White, amount));
            resources["ButtonBackground" + state] = new SolidColorBrush(state switch
            {
                "PointerOver" => LauncherControlFill.Hover(theme.IsDark),
                "Pressed" => LauncherControlFill.Pressed(theme.IsDark),
                _ => LauncherControlFill.Rest(theme.IsDark)
            });
            resources["ButtonForeground" + state] = text;
            resources["ButtonBorderBrush" + state] = new SolidColorBrush(LauncherControlFill.Stroke(theme.IsDark));
            resources["AccentButtonBackground" + state] = emphasis;
            resources["AccentButtonForeground" + state] = ink;
            resources["AccentButtonBorderBrush" + state] = emphasis;
            resources["CheckBoxCheckBackgroundFillChecked" + state] = emphasis;
            resources["CheckBoxCheckBackgroundStrokeChecked" + state] = emphasis;
            resources["CheckBoxCheckGlyphForegroundChecked" + state] = ink;
            resources["CheckBoxCheckBackgroundFillIndeterminate" + state] = emphasis;
            resources["CheckBoxCheckBackgroundStrokeIndeterminate" + state] = emphasis;
            resources["CheckBoxCheckGlyphForegroundIndeterminate" + state] = ink;
            resources["ToggleSwitchFillOn" + state] = emphasis;
            resources["ToggleSwitchStrokeOn" + state] = emphasis;
            resources["ToggleSwitchKnobFillOn" + state] = ink;
            resources["SliderThumbBackground" + state] = emphasis;
            resources["SliderTrackValueFill" + state] = emphasis;
            resources["ComboBoxItemBackgroundSelected" + state] = soft;
            resources["ComboBoxItemForegroundSelected" + state] = text;
            if (amount == 0) continue;
            resources["CheckBoxCheckBackgroundFillUnchecked" + state] = soft;
            resources["CheckBoxCheckBackgroundStrokeUnchecked" + state] = accent;
            resources["ComboBoxItemBackground" + state] = soft;
            resources["ComboBoxItemForeground" + state] = text;
        }
    }

    // 在 Opening 时应用，避免每行列表都预建整套画刷；也允许延迟创建调色板等内容。
    internal static void ApplyFlyoutPalette(Flyout flyout, LauncherDialogTheme theme)
    {
        if (new Windows.UI.ViewManagement.AccessibilitySettings().HighContrast) return;
        flyout.FlyoutPresenterStyle = PresenterStyle(typeof(FlyoutPresenter), theme, LauncherCornerStyle.State(flyout.Target));
        if (flyout.Content is FrameworkElement content)
        {
            content.RequestedTheme = theme.IsDark ? ElementTheme.Dark : ElementTheme.Light;
            ApplyControlPalette(content.Resources, theme);
        }
    }

    internal static void ApplyFlyoutPalette(MenuFlyout flyout, LauncherDialogTheme theme,
        MenuFlyoutItem? criticalAction = null)
    {
        if (new Windows.UI.ViewManagement.AccessibilitySettings().HighContrast) return;
        var originalStyle = flyout.MenuFlyoutPresenterStyle;
        flyout.MenuFlyoutPresenterStyle = PresenterStyle(typeof(MenuFlyoutPresenter), theme, LauncherCornerStyle.State(flyout.Target));
        var text = new SolidColorBrush(theme.Text);
        var hover = new SolidColorBrush(LauncherPalette.Mix(theme.Surface, theme.ControlAccent, 0.14));
        var pressed = new SolidColorBrush(LauncherPalette.Mix(theme.Surface, theme.ControlAccent, 0.22));
        // A menu may be cached across theme and high contrast switches. Restore its
        // own values on close. Never write over the sign-out action's ThemeResource.
        var undo = new Stack<Action>();
        foreach (var item in flyout.Items.OfType<MenuFlyoutItem>())
        {
            var requested = item.RequestedTheme;
            item.RequestedTheme = theme.IsDark ? ElementTheme.Dark : ElementTheme.Light;
            undo.Push(() => item.RequestedTheme = requested);
            var resources = new ResourceDictionary
            {
                ["MenuFlyoutItemBackgroundPointerOver"] = hover,
                ["MenuFlyoutItemBackgroundPressed"] = pressed
            };
            if (item != criticalAction)
            {
                if (item.ReadLocalValue(Control.ForegroundProperty) == DependencyProperty.UnsetValue)
                {
                    item.Foreground = text;
                    undo.Push(() => item.ClearValue(Control.ForegroundProperty));
                }
                resources["MenuFlyoutItemForegroundPointerOver"] = text;
                resources["MenuFlyoutItemForegroundPressed"] = text;
            }
            var layers = item.Resources.MergedDictionaries;
            layers.Add(resources);
            undo.Push(() => layers.Remove(resources));
        }
        void Reset(object? sender, object args)
        {
            flyout.Closed -= Reset;
            flyout.MenuFlyoutPresenterStyle = originalStyle;
            while (undo.TryPop(out var restore)) restore();
        }
        flyout.Closed += Reset;
    }

    private static Style PresenterStyle(Type type, LauncherDialogTheme theme, WindowChromeState? state) => new(type)
    {
        Setters =
        {
            new Setter { Property = Control.BackgroundProperty, Value = new SolidColorBrush(theme.Surface) },
            new Setter { Property = Control.BorderBrushProperty, Value = new SolidColorBrush(theme.Line) },
            new Setter { Property = Control.ForegroundProperty, Value = new SolidColorBrush(theme.Text) },
            new Setter { Property = Control.CornerRadiusProperty, Value = new CornerRadius(state?.Resolve(theme.Rounded, 8) ?? (theme.Rounded ? 8 : 0)) },
        },
    };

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
