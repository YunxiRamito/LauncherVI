using LauncherVI.Plugins;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;
using Windows.UI.ViewManagement;

namespace LauncherV.Danmaku;

/// <summary>
/// 启动器个性化样式同步桥：实时跟随宿主的深色 / 浅色 / 高对比度、主题色与 Win11 圆角 / Win10 方角，
/// 并为弹幕卡片与浮层控件提供对比度达标的 WinUI Fluent 语义色。
/// </summary>
internal sealed class DanmakuTheme : IDisposable
{
    private static readonly FontFamily FluentIconFont = new("Segoe Fluent Icons, Segoe MDL2 Assets");
    private static readonly FontFamily LegacyIconFont = new("Segoe MDL2 Assets");

    private readonly IOverlayContext _context;
    private readonly DispatcherQueue? _dispatcher;
    private readonly List<(DependencyObject Target, DependencyProperty Property, long Token)> _callbacks = [];

    private FrameworkElement? _hostRoot;
    private Border? _cornerSentinel;
    private const string WidgetResourceKey = "LauncherVI.BuiltIn.Danmaku.Appearance";
    private Windows.Foundation.Collections.PropertySet? _widgetOptions;
    internal WidgetPaint? Widget { get; private set; }
    private bool _refreshQueued;
    private bool _disposed;

    internal DanmakuTheme(IOverlayContext context)
    {
        _context = context;
        _dispatcher = DispatcherQueue.GetForCurrentThread();

        SurfaceBrush = ResolveBrush("SurfaceBrush", Color.FromArgb(255, 0x21, 0x1B, 0x27));
        SurfaceHoverBrush = ResolveBrush("SurfaceHoverBrush", Color.FromArgb(255, 0x2D, 0x25, 0x35));
        SurfacePressedBrush = ResolveBrush("SurfacePressedBrush", Color.FromArgb(255, 0x38, 0x2D, 0x42));
        SurfaceHoverBorderBrush = ResolveBrush("SurfaceHoverBorderBrush", Color.FromArgb(255, 0x7A, 0x5B, 0x76));
        LineBrush = ResolveBrush("LineBrush", Color.FromArgb(255, 0x3E, 0x31, 0x47));
        TextBrush = ResolveBrush("TextBrush", Color.FromArgb(255, 0xFB, 0xF2, 0xF7));
        MutedBrush = ResolveBrush("MutedBrush", Color.FromArgb(255, 0xBC, 0xA6, 0xB6));
        AccentBrush = ResolveBrush("AccentBrush", Color.FromArgb(255, 0xFF, 0x5C, 0x9D));
        AccentLabelBrush = ResolveBrush("AccentLabelBrush", Colors.White);
        LaunchHoverBrush = ResolveBrush("LaunchHoverBrush", Color.FromArgb(255, 0xFF, 0x73, 0xAB));
        LaunchPressedBrush = ResolveBrush("LaunchPressedBrush", Color.FromArgb(255, 0xD9, 0x45, 0x80));
        LaunchBorderBrush = ResolveBrush("LaunchBorderBrush", Color.FromArgb(255, 0xF0, 0x6A, 0x9F));
        AccentStrongBrush = ResolveBrush("GreetingAccentBrush", Color.FromArgb(255, 0xFF, 0x5C, 0x9D));
        BadgeBrush = ResolveBrush("BadgeBrush", Color.FromArgb(255, 0x3D, 0x26, 0x3A));
        BadgeLabelBrush = ResolveBrush("BadgeLabelBrush", Color.FromArgb(255, 0xFF, 0xB4, 0xD2));
        FocusBrush = ResolveBrush("FocusBrush", Color.FromArgb(255, 0xFF, 0x5C, 0x9D));
        FocusHaloBrush = ResolveBrush("FocusHaloBrush", Color.FromArgb(255, 0x16, 0x12, 0x1A));

        WatchBrushColor(SurfaceBrush);
        WatchBrushColor(AccentBrush);
        WatchBrushColor(LineBrush);
        WatchBrushColor(TextBrush);
        WatchBrushColor(MutedBrush);
        WatchBrushColor(AccentStrongBrush);
    }

    /// <summary>宿主深浅主题、主题色或圆角/方角切换后触发（已合并到同一帧 UI 回调）。</summary>
    internal event EventHandler? Changed;

    internal Brush SurfaceBrush { get; }
    internal Brush SurfaceHoverBrush { get; }
    internal Brush SurfacePressedBrush { get; }
    internal Brush SurfaceHoverBorderBrush { get; }
    internal Brush LineBrush { get; }
    internal Brush TextBrush { get; }
    internal Brush MutedBrush { get; }
    internal Brush AccentBrush { get; }
    internal Brush AccentLabelBrush { get; }
    internal Brush LaunchHoverBrush { get; }
    internal Brush LaunchPressedBrush { get; }
    internal Brush LaunchBorderBrush { get; }
    internal Brush AccentStrongBrush { get; }
    internal Brush BadgeBrush { get; }
    internal Brush BadgeLabelBrush { get; }
    internal Brush FocusBrush { get; }
    internal Brush FocusHaloBrush { get; }

    internal Color SurfaceColor => ColorOf(SurfaceBrush, Color.FromArgb(255, 0x21, 0x1B, 0x27));
    internal Color SurfaceHoverColor => ColorOf(SurfaceHoverBrush, Mix(SurfaceColor, AccentColor, 0.08));
    internal Color SurfacePressedColor => ColorOf(SurfacePressedBrush, Mix(SurfaceColor, AccentColor, 0.16));
    internal Color SurfaceHoverBorderColor => ColorOf(SurfaceHoverBorderBrush, Mix(LineColor, AccentColor, 0.35));
    internal Color LineColor => ColorOf(LineBrush, Color.FromArgb(255, 0x3E, 0x31, 0x47));
    internal Color TextColor => ColorOf(TextBrush, Color.FromArgb(255, 0xFB, 0xF2, 0xF7));
    internal Color MutedColor => ColorOf(MutedBrush, Color.FromArgb(255, 0xBC, 0xA6, 0xB6));
    internal Color AccentColor => ColorOf(AccentBrush, Color.FromArgb(255, 0xFF, 0x5C, 0x9D));
    internal Color AccentLabelColor => ColorOf(AccentLabelBrush, Colors.White);
    internal Color AccentStrongColor => ColorOf(AccentStrongBrush, AccentColor);
    internal Color BadgeColor => ColorOf(BadgeBrush, Mix(SurfaceColor, AccentColor, 0.16));
    internal Color BadgeLabelColor => ColorOf(BadgeLabelBrush, AccentStrongColor);

    internal bool IsDark => Luminance(SurfaceColor) < 0.5;

    // Keep the reading surface neutral even when the launcher artwork changes hue.
    internal Color MessageSurface => Widget?.Fill ?? (IsHighContrast ? SurfaceColor :
        IsDark ? Color.FromArgb(255, 34, 35, 37) : Color.FromArgb(255, 250, 250, 250));

    internal bool IsHighContrast
    {
        get
        {
            try
            {
                return new AccessibilitySettings().HighContrast;
            }
            catch (Exception error) when (error is InvalidOperationException or System.Runtime.InteropServices.COMException)
            {
                return false;
            }
        }
    }

    internal bool SquareCorners => Widget?.CornerRadius is double corner ? corner == 0 :
        Application.Current.Resources.TryGetValue("ControlCornerRadius", out object? value) &&
        value is CornerRadius radius && radius.TopLeft <= 0;

    internal FontFamily IconFont => SquareCorners ? LegacyIconFont : FluentIconFont;

    internal CornerRadius Radius(double native, double zoom = 1) =>
        new(Widget?.CornerRadius ?? (SquareCorners ? 0 : Math.Round(native * zoom, 1)));

    internal CornerRadius CardRadius(double zoom = 1) => Radius(10, zoom);
    internal CornerRadius ControlRadius(double zoom = 1) => Radius(6, zoom);
    internal CornerRadius SmallRadius(double zoom = 1) => Radius(4, zoom);

    internal CornerRadius QuoteRadius(double zoom = 1)
    {
        double edge = SmallRadius(zoom).TopLeft;
        return new CornerRadius(0, edge, edge, 0);
    }

    /// <summary>
    /// 胶囊圆角按控件实际高度折半（WinUI 的 Border.CornerRadius 不会像 CSS <c>border-radius: 999px</c>
    /// 那样自动截断成半圆，写死大数会把长条拉成极端椭圆）。高度未知时用 22 的缺省值。
    /// </summary>
    internal CornerRadius PillRadius(double height = 22)
    {
        double half = Math.Round(Math.Max(0, height) / 2, 1);
        return new CornerRadius(Math.Min(half, Radius(half).TopLeft));
    }

    /// <summary>
    /// 挂到浮层根画布上：监听 ActualThemeChanged 与宿主圆角扫树（LauncherCornerStyle.Sweep），
    /// 保证 Win11 圆角 ↔ Win10 方角、浅色 ↔ 深色、换主题色都能即时刷新。
    /// </summary>
    internal void Attach(Panel overlayRoot)
    {
        if (_disposed || _hostRoot is not null)
            return;

        _hostRoot = overlayRoot;
        overlayRoot.ActualThemeChanged += OnActualThemeChanged;

        // 隐形圆角哨兵：宿主切换 Win11 圆角 / Win10 方角时 LauncherCornerStyle.Sweep 会改写其 CornerRadius，
        // 从而即使在 RequestedTheme 未变化的情况下也能立刻收到通知。
        _cornerSentinel = new Border
        {
            Width = 0,
            Height = 0,
            Opacity = 0,
            IsHitTestVisible = false,
            CornerRadius = new CornerRadius(8),
        };
        overlayRoot.Children.Add(_cornerSentinel);
        long token = _cornerSentinel.RegisterPropertyChangedCallback(
            Border.CornerRadiusProperty, (_, _) => ScheduleRefresh());
        _callbacks.Add((_cornerSentinel, Border.CornerRadiusProperty, token));

        // Local opt-in only. A host predating widget styles never writes this resource.
        try
        {
            _widgetOptions = new Windows.Foundation.Collections.PropertySet();
            _widgetOptions.MapChanged += WidgetOptionsChanged;
            overlayRoot.Resources[WidgetResourceKey] = _widgetOptions;
        }
        catch (Exception error)
        {
            _context.Log.Warn($"弹幕沿用原生外观（{error.GetType().Name}）");
        }
    }

    private void WidgetOptionsChanged(object sender, object args) => ScheduleRefresh();

    private void RefreshWidgetStyle()
    {
        Widget = null;
        try
        {
            if (_widgetOptions is null) return;
            object? Read(string key) => _widgetOptions.TryGetValue(key, out var value) ? value : null;
            var palette = new HostPalette(SurfaceColor, TextColor, MutedColor, LineColor, AccentStrongColor);
            if (WidgetPaint.Resolve(Read("widgetStyle") as string, IsDark, IsHighContrast,
                    Read("skinActive") as bool?, Read("cornerRadius") as double?, palette) is { } next)
            {
                // Resolve the two shared brushes before any live card adopts the new style.
                _ = next.Frame();
                _ = next.Frame(hover: true);
                Widget = next;
            }
        }
        catch (Exception error)
        {
            _context.Log.Warn($"弹幕样式已还原（{error.GetType().Name}）");
        }
    }

    internal static (Color Background, Color Name, Color Body) HistoryColors(
        DanmakuPalette palette, bool dark, Color surface, Color text)
    {
        var tone = DanmakuColors.ForTheme(palette, dark);
        Color background = Mix(surface, tone.Accent, dark ? .16 : .14);
        // Check against the slightly brighter/darker hover fill as well.
        Color hover = Mix(background, text, .045);
        Color name = ReadableAccent(tone.Accent, hover, text);
        Color body = ReadableAccent(Mix(text, tone.Ink, .58), hover, text);
        return (background, name, body);
    }

    /// <summary>
    /// 按启动器当前主题 + 弹幕语义色生成 WinUI Fluent 卡片配色。
    /// 普通/游客弹幕完全跟随启动器表面与边框；带站点语义色 / AI / 管理公告的弹幕保留彩色辨识度，
    /// 预设色的强调条使用站点原色，字色与底色按深浅主题成对切换。
    /// </summary>
    internal CardAppearance ResolveCard(DanmakuPalette palette, double opacity, bool history)
    {
        // Native-themed member messages retain their chosen ink and paper pair.
        if (Widget is { } widget && (!widget.Native || palette.Name == "default"))
            return widget.Card(palette, AccentStrongColor);
        Color surface = SurfaceColor;
        Color line = LineColor;
        Color text = TextColor;
        Color muted = MutedColor;
        Color hostAccent = AccentColor;
        Color hostAccentStrong = AccentStrongColor;
        bool dark = IsDark;
        bool highContrast = IsHighContrast;

        // 卡片底色不透明度：保留高可读性，避免浅色壁纸或深色视频下文字糊掉。
        byte cardAlpha = highContrast
            ? (byte)255
            : history
                ? (byte)255
                : (byte)Math.Clamp(Math.Round((0.76 + 0.22 * Math.Clamp(opacity, 0, 1)) * 255), 194, 250);

        bool isDefault = string.Equals(palette.Name, "default", StringComparison.Ordinal);
        bool isModeration = string.Equals(palette.Name, "moderation", StringComparison.Ordinal);
        bool isAi = string.Equals(palette.Name, "ai-blue", StringComparison.Ordinal);

        Color baseSurface;
        Color border;
        Color hoverBorder;
        Color? stripe;
        Color nameInk;
        Color bodyInk;
        Color quoteBorder;

        if (highContrast)
        {
            baseSurface = surface;
            border = line;
            hoverBorder = hostAccent;
            stripe = isDefault || history ? null : hostAccent;
            nameInk = text;
            bodyInk = text;
            quoteBorder = hostAccent;
        }
        else if (history)
        {
            baseSurface = surface = MessageSurface;
            stripe = isDefault ? null : palette.Accent;
            border = WithAlpha(text, dark ? (byte)28 : (byte)21);
            hoverBorder = WithAlpha(text, 56);
            bodyInk = nameInk = text;
            if (!isDefault)
            {
                (baseSurface, nameInk, bodyInk) = HistoryColors(palette, dark, surface, text);
                muted = ReadableAccent(muted, Mix(baseSurface, text, .045), text);
            }
            quoteBorder = isDefault ? hostAccentStrong : nameInk;
        }
        else if (isDefault)
        {
            baseSurface = MessageSurface;
            border = WithAlpha(text, dark ? (byte)36 : (byte)28);
            hoverBorder = WithAlpha(text, 88);
            stripe = null;
            nameInk = text;
            bodyInk = text;
            quoteBorder = hostAccentStrong;
        }
        else if (isModeration)
        {
            Color critical = dark ? Color.FromArgb(255, 0xFF, 0x6B, 0x81) : Color.FromArgb(255, 0xC9, 0x26, 0x3F);
            baseSurface = Mix(surface, critical, dark ? 0.14 : 0.08);
            border = Mix(line, critical, dark ? 0.45 : 0.42);
            hoverBorder = critical;
            stripe = critical;
            nameInk = ReadableAccent(critical, baseSurface, text);
            bodyInk = ReadableAccent(critical, baseSurface, text);
            quoteBorder = critical;
        }
        else if (isAi)
        {
            Color aiAccent = dark ? Color.FromArgb(255, 0x5B, 0xA4, 0xFF) : Color.FromArgb(255, 0x1D, 0x6B, 0xD6);
            baseSurface = Mix(surface, aiAccent, dark ? 0.14 : 0.075);
            border = Mix(line, aiAccent, dark ? 0.44 : 0.36);
            hoverBorder = aiAccent;
            stripe = aiAccent;
            nameInk = ReadableAccent(aiAccent, baseSurface, text);
            bodyInk = text;
            quoteBorder = aiAccent;
        }
        else
        {
            // Live messages with an explicit color keep the website's paired ink and surface.
            palette = DanmakuColors.ForTheme(palette, dark);
            cardAlpha = Math.Min(cardAlpha, palette.Surface.A);
            surface = baseSurface = palette.Surface;
            text = bodyInk = palette.Ink;
            muted = Mix(palette.Ink, palette.Surface, 0.15);
            border = palette.Border;
            stripe = quoteBorder = hoverBorder = palette.Accent;
            nameInk = hostAccentStrong = ReadableAccent(palette.Accent, baseSurface, text);
        }

        Color cardBg = history && isDefault && !highContrast ? Colors.Transparent : WithAlpha(baseSurface, cardAlpha);
        Color quoteBg = highContrast
            ? surface
            : WithAlpha(Mix(baseSurface, text, dark ? 0.06 : 0.045), dark ? (byte)210 : (byte)220);
        Color quoteInk = highContrast ? text : Mix(muted, text, 0.28);

        Color likeIdle = highContrast ? text : muted;
        Color likeActive = highContrast
            ? hostAccent
            : dark ? Color.FromArgb(255, 0xFF, 0x72, 0x94) : Color.FromArgb(255, 0xD6, 0x2B, 0x6C);

        Color aiBlue = dark ? Color.FromArgb(255, 0x5B, 0xA4, 0xFF) : Color.FromArgb(255, 0x1D, 0x6B, 0xD6);
        Color thinkingBg = highContrast ? surface : Mix(baseSurface, aiBlue, dark ? 0.22 : 0.10);
        Color thinkingBorder = highContrast ? line : Mix(line, aiBlue, dark ? 0.48 : 0.42);
        Color thinkingInk = highContrast ? text : ReadableAccent(aiBlue, thinkingBg, text);

        Color linkPillBg = highContrast ? surface : Mix(baseSurface, aiBlue, dark ? 0.18 : 0.09);
        Color linkPillBorder = highContrast ? line : Mix(line, aiBlue, dark ? 0.45 : 0.35);
        Color linkPillInk = highContrast ? text : ReadableAccent(aiBlue, linkPillBg, text);

        Color avatarBg = highContrast ? hostAccent : Mix(baseSurface, stripe ?? hostAccent, dark ? 0.32 : 0.22);
        Color avatarInk = highContrast ? AccentLabelColor : ReadableAccent(stripe ?? hostAccent, avatarBg, text);

        return new CardAppearance
        {
            Background = cardBg,
            Border = border,
            HoverBorder = hoverBorder,
            Stripe = stripe,
            NameInk = nameInk,
            GuestNameInk = highContrast ? text : muted,
            BodyInk = bodyInk,
            LinkInk = highContrast ? hostAccent : (isAi ? nameInk : hostAccentStrong),
            QuoteBackground = quoteBg,
            QuoteBorder = quoteBorder,
            QuoteInk = quoteInk,
            LikeIdle = likeIdle,
            LikeActive = likeActive,
            TimeInk = highContrast ? text : muted,
            AvatarBackground = avatarBg,
            AvatarInk = avatarInk,
            ThinkingBackground = thinkingBg,
            ThinkingBorder = thinkingBorder,
            ThinkingInk = thinkingInk,
            AnswerPillBackground = linkPillBg,
            AnswerPillBorder = linkPillBorder,
            AnswerPillInk = linkPillInk,
            IsDark = dark,
            IsHighContrast = highContrast,
        };
    }

    internal (Color Background, Color Border, Color Ink) ResolveGroupTag(Color rawGroupColor)
    {
        if (IsHighContrast)
            return (SurfaceColor, LineColor, TextColor);

        Color surface = SurfaceColor;
        Color adjusted = !IsDark && Luminance(rawGroupColor) > 0.56
            ? Mix(rawGroupColor, Color.FromArgb(255, 0x20, 0x1A, 0x28), 0.36)
            : rawGroupColor;
        Color bg = Mix(surface, adjusted, IsDark ? 0.18 : 0.13);
        Color border = Mix(LineColor, adjusted, IsDark ? 0.44 : 0.40);
        Color ink = ReadableAccent(adjusted, bg, TextColor);
        return (bg, border, ink);
    }

    internal void PaintSwatch(Button button, DanmakuPalette palette, double opacity)
    {
        var preview = ResolveCard(palette, opacity, history: false);
        var sample = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 3 };
        if (preview.Stripe is { } stripe)
            sample.Children.Add(new Border
            {
                Width = 9, Height = 9, CornerRadius = PillRadius(9),
                Background = new SolidColorBrush(stripe),
            });
        sample.Children.Add(new TextBlock
        {
            Text = "A", FontSize = 11, Foreground = new SolidColorBrush(preview.BodyInk),
            VerticalAlignment = VerticalAlignment.Center,
        });
        button.CornerRadius = ControlRadius();
        button.Background = new SolidColorBrush(preview.Background);
        // WinUI otherwise replaces the swatch with the launcher's hover/pressed background.
        button.Resources["ButtonBackgroundPointerOver"] = button.Background;
        button.Resources["ButtonBackgroundPressed"] = button.Background;
        button.Content = sample;
    }

    // Keep the brush instances in use by WinUI's live visual states. A theme can change
    // while a button is pressed or the input is focused. Never mutate system resources.
    private readonly Dictionary<string, SolidColorBrush> _stateBrushes = new(StringComparer.Ordinal);

    internal Brush ControlText => Widget is { } w ? StateBrush("Ink", w.Ink) : TextBrush;
    internal Brush ControlMuted => Widget is { } w ? StateBrush("Muted", w.Muted) : MutedBrush;
    internal Brush ControlAccent => Widget is { } w ? StateBrush("Accent", w.Accent) : AccentStrongBrush;

    private SolidColorBrush StateBrush(string key, Color color)
    {
        if (!_stateBrushes.TryGetValue(key, out var brush))
            _stateBrushes[key] = brush = new SolidColorBrush(color);
        else if (!brush.Color.Equals(color))
            brush.Color = color;
        return brush;
    }

    private void SetState(Control control, string key, Color? next)
    {
        if (next is { } color)
            control.Resources[key] = StateBrush(key, color);
        else if (_stateBrushes.TryGetValue(key, out var ours) &&
            control.Resources.TryGetValue(key, out var current) && ReferenceEquals(current, ours))
            control.Resources.Remove(key);
    }

    internal void ApplyControlStates(Control control)
    {
        var widget = Widget;
        control.FocusVisualPrimaryBrush = widget is null ? FocusBrush : StateBrush("Focus", widget.Accent);
        control.FocusVisualSecondaryBrush = widget is null ? FocusHaloBrush : StateBrush("Halo", widget.Fill);
        if (widget is null && _stateBrushes.Count == 0) return;

        if (control is TextBox input)
        {
            SetState(input, "TextControlBackgroundPointerOver", widget?.Hover);
            SetState(input, "TextControlBackgroundFocused", widget?.Fill);
            SetState(input, "TextControlBackgroundDisabled", widget?.Fill);
            SetState(input, "TextControlBorderBrushPointerOver", widget?.Ink);
            SetState(input, "TextControlBorderBrushFocused", widget?.Accent);
            SetState(input, "TextControlBorderBrushDisabled", widget?.Line);
            SetState(input, "TextControlForegroundPointerOver", widget?.Ink);
            SetState(input, "TextControlForegroundFocused", widget?.Ink);
            SetState(input, "TextControlForegroundDisabled", widget?.Muted);
            SetState(input, "TextControlPlaceholderForegroundPointerOver", widget?.Muted);
            SetState(input, "TextControlPlaceholderForegroundFocused", widget?.Muted);
            SetState(input, "TextControlPlaceholderForegroundDisabled", widget?.Muted);
            if (widget is not null)
                input.SelectionHighlightColor = StateBrush("Selection", WithAlpha(widget.Accent, 96));
            else if (_stateBrushes.TryGetValue("Selection", out var selection) &&
                ReferenceEquals(input.SelectionHighlightColor, selection))
                input.ClearValue(TextBox.SelectionHighlightColorProperty);
            return;
        }

        SetState(control, "ButtonBackgroundPointerOver", widget?.Hover);
        SetState(control, "ButtonBackgroundPressed", widget?.Pressed);
        SetState(control, "ButtonBackgroundDisabled", widget?.Fill);
        SetState(control, "ButtonBorderBrushPointerOver", widget?.Accent);
        SetState(control, "ButtonBorderBrushPressed", widget?.Ink);
        SetState(control, "ButtonBorderBrushDisabled", widget?.Line);
        SetState(control, "ButtonForegroundPointerOver", widget?.Ink);
        SetState(control, "ButtonForegroundPressed", widget?.Ink);
        SetState(control, "ButtonForegroundDisabled", widget?.Muted);
    }

    private Brush ResolveBrush(string key, Color fallback)
    {
        try
        {
            return _context.Brush(key);
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException)
        {
            return new SolidColorBrush(fallback);
        }
    }

    private void WatchBrushColor(Brush brush)
    {
        if (brush is not SolidColorBrush solid)
            return;
        try
        {
            long token = solid.RegisterPropertyChangedCallback(
                SolidColorBrush.ColorProperty, (_, _) => ScheduleRefresh());
            _callbacks.Add((solid, SolidColorBrush.ColorProperty, token));
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException)
        {
            _ = error;
        }
    }

    private void OnActualThemeChanged(FrameworkElement sender, object args) => ScheduleRefresh();

    private void ScheduleRefresh()
    {
        if (_disposed || _refreshQueued)
            return;
        _refreshQueued = true;

        void Dispatch()
        {
            _refreshQueued = false;
            if (_disposed)
                return;
            try
            {
                RefreshWidgetStyle();
                Changed?.Invoke(this, EventArgs.Empty);
            }
            catch (Exception error)
            {
                _context.Log.Error("同步启动器个性化样式失败", error);
            }
        }

        if (_dispatcher is null)
        {
            Dispatch();
            return;
        }

        try
        {
            if (!_dispatcher.TryEnqueue(Dispatch))
                _refreshQueued = false;
        }
        catch (Exception error) when (error is InvalidOperationException or ObjectDisposedException)
        {
            _refreshQueued = false;
            _ = error;
        }
    }

    internal static Color ColorOf(Brush brush, Color fallback) =>
        brush is SolidColorBrush solid ? solid.Color : fallback;

    internal static Color WithAlpha(Color color, byte alpha) =>
        Color.FromArgb(alpha, color.R, color.G, color.B);

    internal static Color Mix(Color from, Color to, double weight)
    {
        double t = Math.Clamp(weight, 0, 1);
        return Color.FromArgb(
            255,
            (byte)Math.Round(from.R + (to.R - from.R) * t),
            (byte)Math.Round(from.G + (to.G - from.G) * t),
            (byte)Math.Round(from.B + (to.B - from.B) * t));
    }

    internal static Color ReadableAccent(Color accent, Color surface, Color text)
    {
        if (Contrast(accent, surface) >= 4.5)
            return accent;
        for (int step = 1; step <= 10; step++)
        {
            Color candidate = Mix(accent, text, step / 10.0);
            if (Contrast(candidate, surface) >= 4.5)
                return candidate;
        }
        return text;
    }

    internal static double Luminance(Color c)
    {
        static double Channel(byte v)
        {
            double s = v / 255.0;
            return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Channel(c.R) + 0.7152 * Channel(c.G) + 0.0722 * Channel(c.B);
    }

    internal static double Contrast(Color first, Color second)
    {
        double l1 = Luminance(first);
        double l2 = Luminance(second);
        double lighter = Math.Max(l1, l2);
        double darker = Math.Min(l1, l2);
        return (lighter + 0.05) / (darker + 0.05);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        Changed = null;

        if (_widgetOptions is not null)
        {
            try
            {
                _widgetOptions.MapChanged -= WidgetOptionsChanged;
                if (_hostRoot?.Resources.ContainsKey(WidgetResourceKey) == true)
                    _hostRoot.Resources.Remove(WidgetResourceKey);
            }
            catch (Exception error) when (error is InvalidOperationException or System.Runtime.InteropServices.COMException)
            {
                // An unloading XamlRoot may already have discarded local resources.
            }
            _widgetOptions = null;
            Widget = null;
        }

        if (_hostRoot is not null)
        {
            try
            {
                _hostRoot.ActualThemeChanged -= OnActualThemeChanged;
            }
            catch (Exception error) when (error is InvalidOperationException or ObjectDisposedException)
            {
                _ = error;
            }
            _hostRoot = null;
        }

        foreach (var (target, property, token) in _callbacks)
        {
            try
            {
                target.UnregisterPropertyChangedCallback(property, token);
            }
            catch (Exception error) when (error is InvalidOperationException or ObjectDisposedException)
            {
                _ = error;
            }
        }
        _callbacks.Clear();
        _stateBrushes.Clear();
        _cornerSentinel = null;
    }

    internal readonly record struct HostPalette(Color Surface, Color Text, Color Muted, Color Line, Color Accent);

    // The skin owns the frame and paper. Message identity, role tags and permitted
    // member colors still come from the existing DanmakuColors resolver.
    internal sealed class WidgetPaint
    {
        private Brush? _frame;
        private Brush? _hoverFrame;
        private readonly bool dark;

        internal static WidgetPaint? Resolve(string? style, bool dark, bool highContrast,
            bool? skinActive = null, double? radius = null, HostPalette? palette = null)
        {
            // Older hosts only announce bevel/flat. Native needs an explicit opt-in
            // to distinguish a color-only skin from the launcher's unmodified UI.
            if (highContrast || skinActive == false || style is not ("native" or "bevel" or "flat" or "glass") ||
                (style == "native" && skinActive != true)) return null;
            return new WidgetPaint(style, dark, radius, palette);
        }

        private WidgetPaint(string style, bool dark, double? radius, HostPalette? palette)
        {
            this.dark = dark;
            Native = style == "native";
            Bevel = style == "bevel";
            Glass = style == "glass";
            CornerRadius = radius is >= 0 and <= 48 ? radius : Native || Glass ? null : 0;
            Color paper = Gray(dark ? (byte)0 : (byte)255);
            Color ink = Gray(dark ? (byte)255 : (byte)0);
            // Match the launcher's card surface. Keep a subdued tint for bevel/flat
            // and the actual surface for native skins. Never tint with a user's chat color.
            Color neutral = Mix(paper, ink, Bevel ? .14 : .035);
            Color target = palette is { } host
                ? Native || Glass ? WithAlpha(host.Surface, 255) : Mix(neutral, host.Surface, Bevel ? .22 : .08)
                : neutral;
            if (!Native && !Glass && palette is { } source)
            {
                for (int step = 0; step <= 10; step++)
                {
                    var candidate = Mix(target, source.Surface, step / 10d);
                    if (Contrast(source.Text, candidate) < 4.5 || Contrast(source.Muted, candidate) < 4.5) continue;
                    target = candidate;
                    break;
                }
            }
            // Validate against the brightest/darkest interaction state, not just rest.
            // A mismatched custom surface must not make pressed text disappear.
            Fill = target;
            for (int step = 1; step <= 10 && Contrast(ink, Mix(Fill, ink, .14)) < 4.5; step++)
                Fill = Mix(target, paper, step / 10d);
            Hover = Mix(Fill, ink, .07);
            Pressed = Mix(Fill, ink, .14);
            Ink = ReadableAccent(WithAlpha(palette?.Text ?? ink, 255), Pressed, ink);
            Muted = ReadableAccent(WithAlpha(palette?.Muted ?? Mix(Ink, Fill, .22), 255), Pressed, Ink);
            Accent = ReadableAccent(WithAlpha(palette?.Accent ?? Ink, 255), Pressed, Ink);
            Line = palette is { } colors && Contrast(colors.Line, Fill) >= 2
                ? WithAlpha(colors.Line, 255) : Mix(Fill, Ink, .52);
        }

        private static Color Gray(byte level) => Color.FromArgb(255, level, level, level);
        internal bool Bevel { get; }
        internal bool Native { get; }
        internal bool Glass { get; }
        internal Color OuterFill => Glass ? WithAlpha(Fill, 239) : Fill;
        internal double? CornerRadius { get; }
        internal Color Fill { get; }
        internal Color Ink { get; }
        internal Color Muted { get; }
        internal Color Line { get; }
        internal Color Accent { get; }
        internal Color Hover { get; }
        internal Color Pressed { get; }
        internal Thickness FrameWidth => Bevel ? new Thickness(1, 1, 2, 2) : new Thickness(1);

        internal Brush Frame(bool hover = false) => hover
            ? _hoverFrame ??= MakeFrame(true) : _frame ??= MakeFrame(false);

        private Brush MakeFrame(bool hover)
        {
            if (Glass && !hover)
                return new LinearGradientBrush
                {
                    StartPoint = new Windows.Foundation.Point(0, 0),
                    EndPoint = new Windows.Foundation.Point(0, 1),
                    GradientStops =
                    {
                        new GradientStop { Offset = 0, Color = WithAlpha(Gray(255), dark ? (byte)138 : (byte)235) },
                        new GradientStop { Offset = 1, Color = WithAlpha(Line, 164) }
                    }
                };
            if (!Bevel) return new SolidColorBrush(hover ? Accent : Line);
            // A hard diagonal stop puts light on the top and left edges only.
            Color highlight = hover ? Accent : Mix(Fill, Gray(255), dark ? .54 : .90);
            Color shadow = Mix(Fill, Gray(0), dark || hover ? .92 : .65);
            return new LinearGradientBrush
            {
                StartPoint = new Windows.Foundation.Point(0, 0),
                EndPoint = new Windows.Foundation.Point(1, 1),
                GradientStops =
                {
                    new GradientStop { Offset = .5, Color = highlight },
                    new GradientStop { Offset = .5, Color = shadow }
                }
            };
        }

        internal CardAppearance Card(DanmakuPalette palette, Color accent)
        {
            Color? stripe = palette.Name == "default" ? null : palette.Accent;
            Color name = stripe is { } tint ? ReadableAccent(tint, Hover, Ink) : Ink;
            Color body = palette.Name switch
            {
                "moderation" => name,
                "default" or "ai-blue" => Ink,
                _ => ReadableAccent(DanmakuColors.ForTheme(palette, dark).Ink, Hover, Ink)
            };
            Color ai = ReadableAccent(DanmakuColors.AiBlue.Accent, Hover, Ink);
            Color link = stripe.HasValue ? name : ReadableAccent(accent, Hover, Ink);
            Color heart = dark ? Color.FromArgb(255, 255, 114, 148) : Color.FromArgb(255, 214, 43, 108);
            return new CardAppearance
            {
                Widget = this, IsDark = dark, IsHighContrast = false,
                Background = Fill, Border = Line, HoverBorder = Ink, Stripe = stripe,
                NameInk = name, GuestNameInk = stripe.HasValue ? name : Muted, BodyInk = body, LinkInk = link,
                QuoteBackground = Hover, QuoteBorder = stripe ?? link, QuoteInk = Muted,
                LikeIdle = Muted, LikeActive = ReadableAccent(heart, Hover, Ink), TimeInk = Muted,
                AvatarBackground = Hover, AvatarInk = name,
                ThinkingBackground = Hover, ThinkingBorder = ai, ThinkingInk = ai,
                AnswerPillBackground = Hover, AnswerPillBorder = ai, AnswerPillInk = ai
            };
        }
    }

    internal readonly record struct CardAppearance
    {
        internal WidgetPaint? Widget { get; init; }
        internal required Color Background { get; init; }
        internal required Color Border { get; init; }
        internal required Color HoverBorder { get; init; }
        internal required Color? Stripe { get; init; }
        internal required Color NameInk { get; init; }
        internal required Color GuestNameInk { get; init; }
        internal required Color BodyInk { get; init; }
        internal required Color LinkInk { get; init; }
        internal required Color QuoteBackground { get; init; }
        internal required Color QuoteBorder { get; init; }
        internal required Color QuoteInk { get; init; }
        internal required Color LikeIdle { get; init; }
        internal required Color LikeActive { get; init; }
        internal required Color TimeInk { get; init; }
        internal required Color AvatarBackground { get; init; }
        internal required Color AvatarInk { get; init; }
        internal required Color ThinkingBackground { get; init; }
        internal required Color ThinkingBorder { get; init; }
        internal required Color ThinkingInk { get; init; }
        internal required Color AnswerPillBackground { get; init; }
        internal required Color AnswerPillBorder { get; init; }
        internal required Color AnswerPillInk { get; init; }
        internal required bool IsDark { get; init; }
        internal required bool IsHighContrast { get; init; }
    }
}

/// <summary>插件自有界面词条（按宿主语言切 zh-CN / zh-Hant / en / ja，不依赖宿主是否已编进旧词表）。</summary>
internal static class DanmakuLocale
{
    private enum Lang { ZhCn, ZhHant, En, Ja }

    private static Lang Detect(string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
            return Lang.ZhCn;
        string lower = code.Trim().ToLowerInvariant();
        if (lower.StartsWith("en", StringComparison.Ordinal))
            return Lang.En;
        if (lower.StartsWith("ja", StringComparison.Ordinal))
            return Lang.Ja;
        if (lower.Contains("hant", StringComparison.Ordinal) ||
            lower.Contains("tw", StringComparison.Ordinal) ||
            lower.Contains("hk", StringComparison.Ordinal) ||
            lower.Contains("mo", StringComparison.Ordinal))
            return Lang.ZhHant;
        return Lang.ZhCn;
    }

    internal static string Pick(string? language, string zhCn, string zhHant, string en, string ja) =>
        Detect(language) switch
        {
            Lang.ZhHant => zhHant,
            Lang.En => en,
            Lang.Ja => ja,
            _ => zhCn,
        };

    /// <summary>语言序号（0 = 简体中文，1 = 繁體中文，2 = English，3 = 日本語），供多语数据表取列。</summary>
    internal static int LanguageIndex(string? language) => Detect(language) switch
    {
        Lang.ZhHant => 1,
        Lang.En => 2,
        Lang.Ja => 3,
        _ => 0,
    };

    internal static string GuestName(string? language) => Pick(language, "游客", "訪客", "Guest", "ゲスト");
    internal static string MemberFallbackName(string? language) => Pick(language, "用户", "用戶", "Member", "ユーザー");
    internal static string AdminFallbackName(string? language) => Pick(language, "管理员", "管理員", "Admin", "管理者");
    internal static string BotName(string? language) => Pick(language, "哦鲸鲸", "哦鯨鯨", "Ohjingjing", "おクジラ");
    internal static string GroupBadge(string? language, int groupTag) => Detect(language) switch
    {
        Lang.En => $"G{groupTag}",
        Lang.Ja => $"{groupTag}群",
        _ => $"{groupTag}群",
    };

    internal static string LikeLabel(string? language) => Pick(language, "点赞", "按讚", "Like", "いいね");
    internal static string QuoteReplyLabel(string? language) => Pick(language, "引用回复", "引用回覆", "Quote reply", "引用返信");
    internal static string QuoteShortLabel(string? language) => Pick(language, "引用", "引用", "Quote", "引用");
    internal static string UnavailableQuote(string? language) =>
        Pick(language, "引用回复（原弹幕不可用）", "引用回覆（原彈幕無法使用）", "Quoted message unavailable", "引用元の弾幕を表示できません");
    internal static string ReplyPrefix(string? language) => Pick(language, "回复", "回覆", "Replying to", "返信先");
    internal static string ClearQuoteLabel(string? language) => Pick(language, "取消引用", "取消引用", "Cancel quote", "引用を解除");
    internal static string ShowFeedTooltip(string? language) => Pick(language, "显示弹幕", "顯示彈幕", "Show danmaku", "弾幕を表示");
    internal static string HideFeedTooltip(string? language) => Pick(language, "隐藏弹幕", "隱藏彈幕", "Hide danmaku", "弾幕を非表示");
    internal static string DockLabel(string? language, bool expanded) => expanded
        ? Pick(language, "收起", "收合", "Hide", "閉じる")
        : Pick(language, "弹幕", "彈幕", "Chat", "弾幕");
    internal static string CollapseDockTooltip(string? language) =>
        Pick(language, "收起输入栏（弹幕保持显示）", "收合輸入列（彈幕保持顯示）", "Collapse input bar (keep danmaku visible)", "入力バーをたたむ（弾幕は表示したまま）");
    internal static string ExpandDockTooltip(string? language) =>
        Pick(language, "展开弹幕输入栏", "展開彈幕輸入列", "Expand danmaku input bar", "弾幕入力バーを開く");
    internal static string FeedHiddenSuffix(string? language) =>
        Pick(language, "（已隐藏）", "（已隱藏）", " (Hidden)", "（非表示）");
    internal static string HistoryTitle(string? language) => Pick(language, "历史弹幕", "歷史彈幕", "Danmaku history", "弾幕履歴");
    internal static string StyleTitle(string? language) => Pick(language, "弹幕样式", "彈幕樣式", "Danmaku style", "弾幕スタイル");
    internal static string SendLabel(string? language) => Pick(language, "发送", "傳送", "Send", "送信");
    internal static string ClosedNotice(string? language) => Pick(language, "实时弹幕已关闭", "即時彈幕已關閉", "Live danmaku is closed", "リアルタイム弾幕は停止中です");
    internal static string ReconnectingNotice(string? language) => Pick(language, "弹幕重连中…", "彈幕重連中…", "Reconnecting danmaku…", "弾幕に再接続中…");
    internal static string WheelPreviewHint(string? language, int backCount) => backCount > 0
        ? Pick(language, $"滚轮预览（-{backCount}）· 点击回实时", $"滾輪預覽（-{backCount}）· 點擊回即時", $"Preview (-{backCount}) · Back to live", $"プレビュー（-{backCount}）· ライブへ")
        : Pick(language, "滚轮预览 · 向下滚回实时", "滾輪預覽 · 向下滾回即時", "Preview · Scroll down for live", "プレビュー · 下スクロールでライブへ");

    // —— 账号弹幕偏好（颜色 + 身份标签）：与「设置 → 账号 → 同步网站弹幕偏好」共用同一份数据 ——

    internal static string PreferenceColorsHeading(string? language) =>
        Pick(language, "弹幕颜色", "彈幕顏色", "Danmaku color", "弾幕カラー");
    internal static string PreferenceBadgesHeading(string? language) =>
        Pick(language, "装备身份标签", "裝備身分標籤", "Equipped titles", "装着中の肩書き");
    internal static string PreferenceTagsHeading(string? language) =>
        Pick(language, "身份标签", "身分標籤", "Titles", "肩書き");
    internal static string PreferenceSaving(string? language) =>
        Pick(language, "正在保存…", "正在儲存…", "Saving…", "保存中…");
    internal static string PreferenceSaved(string? language) =>
        Pick(language, "已同步到账号（设置 → 账号 里也是这个值）", "已同步到帳號（設定 → 帳號 裡也是這個值）",
            "Synced to your account (same value as Settings → Account)", "アカウントに同期しました（設定 → アカウント も同じ値）");
    internal static string PreferenceSaveQueued(string? language) =>
        Pick(language, "当前离线：这一笔已排队，恢复后自动同步", "目前離線：這一筆已排隊，恢復後自動同步",
            "Offline: queued, it will sync automatically when the network is back", "オフライン：送信待ちに入れました。復帰後に自動同期します");
    internal static string PreferenceSaveFailed(string? language) =>
        Pick(language, "保存失败", "儲存失敗", "Save failed", "保存に失敗しました");
    internal static string PreferenceLoading(string? language) =>
        Pick(language, "正在读取账号样式…", "正在讀取帳號樣式…", "Reading your account style…", "アカウントのスタイルを読み込み中…");
    internal static string PreferenceLoadFailed(string? language) =>
        Pick(language, "读取账号样式失败", "讀取帳號樣式失敗", "Could not read your account style", "アカウントのスタイルを読み込めませんでした");
    internal static string PreferenceOfflineUsingLast(string? language) =>
        Pick(language, "当前离线，显示的是上次读到的样式", "目前離線，顯示的是上次讀到的樣式",
            "Offline: showing the style read last time", "オフライン：前回読み込んだスタイルを表示中");
    internal static string PreferenceSignInRequired(string? language) =>
        Pick(language, "尚未登录启动器账号", "尚未登入啟動器帳號", "Sign in to the launcher account first", "ランチャーのアカウントにログインしてください");
    internal static string PreferenceSyncUnknown(string? language) =>
        Pick(language, "与「设置 → 账号」共用的账号弹幕偏好", "與「設定 → 帳號」共用的帳號彈幕偏好",
            "Shared with Settings → Account", "「設定 → アカウント」と共通の外観設定");
    internal static string PreferencesReadOnly(string? language) =>
        Pick(language, "账号令牌不可用，暂时只能看不能改", "帳號權杖不可用，暫時只能看不能改",
            "The account token is unavailable, so this is read-only for now", "アカウントトークンが使えないため、今は閲覧のみです");

    /// <summary>内置身份标签的显示名。</summary>
    internal static string RankTagName(string? language, string key) => key switch
    {
        "owner" => Pick(language, "站长", "站長", "Owner", "管理者"),
        "admin" => Pick(language, "管理", "管理", "Admin", "運営"),
        "moderator" => Pick(language, "纪委", "紀委", "Moderator", "モデレーター"),
        "creator" => Pick(language, "社区创作者", "社群創作者", "Community Creator", "コミュニティクリエイター"),
        "sponsor" => Pick(language, "共创", "共創", "Sponsor", "スポンサー"),
        "star-scout" => Pick(language, "星探", "星探", "Star scout", "スカウト"),
        "vice-city" => Pick(language, "罪都", "罪都", "Vice City", "バイスシティ"),
        _ => key,
    };

    internal static string UseAccountOn(string? language) =>
        Pick(language, "已切换为账号身份发言", "已切換為帳號身分發言", "Now posting as your launcher account", "アカウント名義で投稿します");
    internal static string UseAccountOff(string? language) =>
        Pick(language, "已切换为匿名发言", "已切換為匿名發言", "Now posting anonymously", "匿名で投稿します");

    // —— 输入框上方详细思考框（本轮 / 本步 / 同时处理 N 条）——

    internal static string ActivityTurn(string? language) => Pick(language, "本轮", "本輪", "Turn", "全体");
    internal static string ActivityStep(string? language) => Pick(language, "本步", "本步", "Step", "ステップ");
    internal static string ActivitySpeedTps(string? language, double tps)
    {
        string value = Math.Round(tps).ToString("0", System.Globalization.CultureInfo.InvariantCulture);
        return Pick(language, $"{value} tok/s", $"{value} tok/s", $"{value} tok/s", $"{value} tok/s");
    }
    internal static string ActivitySpeedCps(string? language, double cps)
    {
        string value = Math.Round(cps).ToString("0", System.Globalization.CultureInfo.InvariantCulture);
        return Pick(language, $"{value} 字/秒", $"{value} 字/秒", $"{value} ch/s", $"{value} 字/秒");
    }
    internal static string ActivityPending(string? language, int count) => Pick(language,
        $"同时处理 {count} 条", $"同時處理 {count} 條", $"{count} pending", $"{count} 件を処理中");
    internal static string ActivityOpenHint(string? language) => Pick(language,
        "查看哦鲸鲸的处理详情 · 点击切换本轮 / 本步",
        "檢視哦鯨鯨的處理詳情 · 點擊切換本輪 / 本步",
        "View Ohjingjing activity details · click to switch Turn / Step",
        "哦鲸鲸の処理の詳細 · クリックで全体 / ステップを切り替え");

    // —— @ 艾特补全 ——

    internal static string MentionOnline(string? language) => Pick(language, "在线", "線上", "Online", "オンライン");
    internal static string MentionOffline(string? language) => Pick(language, "离线", "離線", "Offline", "オフライン");
    internal static string MentionLoading(string? language) =>
        Pick(language, "正在加载…", "正在載入…", "Loading…", "読み込み中…");
    internal static string MentionEmpty(string? language) => Pick(language,
        "没有匹配", "沒有符合", "No matching users", "一致するユーザーはいません");
    internal static string MentionUnavailable(string? language) =>
        Pick(language, "暂时无法查找", "暫時無法查找", "Search unavailable", "検索できません");
    internal static string MentionRoleBadge(string? language) =>
        Pick(language, "弹幕纪委", "彈幕紀委", "Chat moderator", "弾幕モデレーター");
    internal static string MentionPendingHint(string? language) =>
        Pick(language, "这一位现在不能 @", "這一位現在不能 @", "This person cannot be mentioned now", "このユーザーは今メンションできません");
    internal static string MentionSelectHint(string? language) =>
        Pick(language, "Enter 选中", "Enter 選取", "Press Enter to select", "Enter で選択");

    // ================================================================ WP3 · 启动器管理员系统
    //
    // 三块：底栏「管」入口 + 管理 Flyout（人工复核 / 禁言管理）+ 统一禁言时长弹窗。
    // 全部按 Pick(简 / 繁 / 英 / 日) 存，不新造第二套机制。

    // —— 底栏入口与 Flyout 骨架 ——

    /// <summary>底栏管理徽章上的那个字（英文一枚 M，中日文「管」）。</summary>
    internal static string ModerationEntryGlyph(string? language) => Pick(language, "管", "管", "M", "管");
    internal static string ModerationEntryTitle(string? language) =>
        Pick(language, "弹幕管理", "彈幕管理", "Danmaku moderation", "弾幕管理");
    internal static string ModerationEntryPending(string? language, int count) => Pick(language,
        $"{count} 条待复核", $"{count} 條待覆核", $"{count} pending", $"{count} 件の審査待ち");
    internal static string ModerationTabReview(string? language) =>
        Pick(language, "人工复核", "人工覆核", "Word review", "ワード審査");
    internal static string ModerationTabMutes(string? language) =>
        Pick(language, "禁言管理", "禁言管理", "Mutes", "ミュート管理");
    internal static string ModerationRefresh(string? language) =>
        Pick(language, "刷新", "重新整理", "Refresh", "更新");
    internal static string ModerationLoading(string? language) =>
        Pick(language, "正在读取…", "正在讀取…", "Loading…", "読み込み中…");
    internal static string ModerationLoadFailed(string? language, string detail) => Pick(language,
        $"读取失败：{detail}", $"讀取失敗：{detail}", $"Could not load: {detail}", $"読み込み失敗：{detail}");
    internal static string ModerationRetry(string? language) =>
        Pick(language, "重试", "重試", "Retry", "再試行");

    // —— 人工复核 Tab ——

    internal static string ModerationFilterPending(string? language) =>
        Pick(language, "待复核", "待覆核", "Pending", "審査待ち");
    internal static string ModerationFilterReleased(string? language) =>
        Pick(language, "已放行", "已放行", "Released", "公開済み");
    internal static string ModerationFilterBanned(string? language) =>
        Pick(language, "已封禁", "已封禁", "Banned", "封禁済み");
    internal static string ModerationEmptyPending(string? language) =>
        Pick(language, "暂无待复核弹幕", "暫無待覆核彈幕", "No pending word reviews", "審査待ちの弾幕はありません");
    internal static string ModerationEmptyDecided(string? language) =>
        Pick(language, "暂无已决断的记录", "暫無已決斷的記錄", "No decided records yet", "決裁済みの記録はありません");
    internal static string ModerationEmptyMutes(string? language) =>
        Pick(language, "当前没有生效中的禁言", "目前沒有生效中的禁言", "No active mutes", "有効なミュートはありません");
    internal static string ModerationStatusPending(string? language) =>
        Pick(language, "待复核", "待覆核", "Pending", "審査待ち");
    internal static string ModerationStatusReleased(string? language) =>
        Pick(language, "已放行", "已放行", "Released", "公開済み");
    internal static string ModerationStatusBanned(string? language) =>
        Pick(language, "已封禁", "已封禁", "Banned", "封禁済み");
    internal static string ModerationRule(string? language, string rule) => Pick(language,
        $"命中规则：{rule}", $"命中規則：{rule}", $"Matched rule: {rule}", $"一致ルール：{rule}");
    internal static string ModerationRelease(string? language) =>
        Pick(language, "放行", "放行", "Release", "公開");
    internal static string ModerationBan(string? language) =>
        Pick(language, "封禁…", "封禁…", "Ban…", "封禁…");
    internal static string ModerationBanAction(string? language) =>
        Pick(language, "管理封禁…", "管理封禁…", "Moderate…", "管理封禁…");
    internal static string ModerationBanHint(string? language) =>
        Pick(language, "先选禁言时长，再确认", "先選禁言時長，再確認", "Pick a mute duration, then confirm", "ミュート期間を選んでから確定します");
    internal static string ModerationBanNoMute(string? language) =>
        Pick(language, "仅封禁（未禁言）", "僅封禁（未禁言）", "Banned (not muted)", "封禁のみ（ミュートなし）");

    // —— 禁言管理 Tab ——

    internal static string ModerationLift(string? language) =>
        Pick(language, "解除禁言", "解除禁言", "Lift mute", "ミュート解除");
    internal static string ModerationLiftConfirm(string? language) =>
        Pick(language, "确认解除这条禁言？", "確認解除這條禁言？", "Lift this mute?", "このミュートを解除しますか？");
    internal static string ModerationLiftYes(string? language) =>
        Pick(language, "解除", "解除", "Lift", "解除");
    internal static string ModerationLiftNo(string? language) =>
        Pick(language, "取消", "取消", "Cancel", "キャンセル");
    internal static string ModerationLifted(string? language) =>
        Pick(language, "已解除禁言", "已解除禁言", "Mute lifted", "ミュートを解除しました");
    internal static string ModerationMuteUntil(string? language, string clock) => Pick(language,
        $"到期 {clock}", $"到期 {clock}", $"Until {clock}", $"期限 {clock}");
    internal static string ModerationPermanent(string? language) =>
        Pick(language, "永久禁言", "永久禁言", "Permanently muted", "永久ミュート");
    internal static string ModerationBeiJingTime(string? language) =>
        Pick(language, "北京时间", "北京時間", "Beijing time", "北京時間");

    // —— 待复核轻浮窗 ——

    internal static string ModerationPeekTitle(string? language) =>
        Pick(language, "新待复核弹幕", "新待覆核彈幕", "New pending review", "審査待ちの新着");
    internal static string ModerationPeekGo(string? language) =>
        Pick(language, "去复核", "去覆核", "Open queue", "審査へ");
    internal static string ModerationPeekClose(string? language) =>
        Pick(language, "关闭提醒", "關閉提醒", "Dismiss", "通知を閉じる");
    internal static string ModerationPollingHint(string? language) => Pick(language,
        "实时推送不可用，已改为定时轮询", "即時推送不可用，已改為定時輪詢",
        "Live push unavailable; polling every 20 s", "リアルタイム配信が使えないため定期取得に切り替えました");

    // —— 统一禁言时长弹窗（右键禁言 / 历史右键 / 人工复核封禁 三处共用）——

    internal static string ModerationDialogMessageTitle(string? language) =>
        Pick(language, "封禁这条弹幕并禁言", "封禁這條彈幕並禁言", "Ban this message and mute the sender", "この弾幕を封禁してミュート");
    internal static string ModerationDialogReviewTitle(string? language) =>
        Pick(language, "封禁待复核弹幕并禁言", "封禁待覆核彈幕並禁言", "Ban this pending message and mute the sender",
            "審査待ちの弾幕を封禁してミュート");
    internal static string ModerationDialogDuration(string? language) =>
        Pick(language, "禁言时长", "禁言時長", "Mute duration", "ミュート期間");
    internal static string ModerationDialogCustom(string? language) =>
        Pick(language, "自定义时长", "自訂時長", "Custom duration", "カスタム期間");
    internal static string ModerationDialogHours(string? language) =>
        Pick(language, "按小时（1–4320）", "按小時（1–4320）", "Hours (1–4320)", "時間（1–4320）");
    internal static string ModerationDialogDays(string? language) =>
        Pick(language, "按天（1–180）", "按天（1–180）", "Days (1–180)", "日（1–180）");
    internal static string ModerationDialogConfirm(string? language) =>
        Pick(language, "确认封禁并禁言", "確認封禁並禁言", "Ban and mute", "封禁とミュートを実行");
    internal static string ModerationDialogSubmitting(string? language) =>
        Pick(language, "提交中…", "提交中…", "Submitting…", "送信中…");
    internal static string ModerationDialogCancel(string? language) =>
        Pick(language, "取消", "取消", "Cancel", "キャンセル");
    internal static string ModerationDialogSender(string? language) =>
        Pick(language, "作者", "作者", "Sender", "投稿者");
    internal static string ModerationDialogBadDuration(string? language) =>
        Pick(language, "请选择有效的禁言时长", "請選擇有效的禁言時長", "Choose a valid mute duration", "有効なミュート期間を選んでください");
    internal static string ModerationDialogCanceled(string? language) =>
        Pick(language, "已取消", "已取消", "Canceled", "キャンセルしました");
    internal static string ModerationDialogRequestFailed(string? language) =>
        Pick(language, "请求失败，请重试", "請求失敗，請重試", "Request failed, please retry",
            "リクエストに失敗しました。再試行してください");
    internal static string ModerationDialogOpenFailed(string? language) =>
        Pick(language, "弹窗打开失败，请重试", "彈窗開啟失敗，請重試", "Could not open the dialog, please retry",
            "ダイアログを開けませんでした。再試行してください");
    internal static string ModerationLoadCanceled(string? language) =>
        Pick(language, "已取消", "已取消", "Canceled", "キャンセルしました");
    internal static string ModerationLoadFailedGeneric(string? language) =>
        Pick(language, "读取失败", "讀取失敗", "Could not load", "読み込みに失敗しました");
    internal static string ModerationDialogDone(string? language, string span) => Pick(language,
        $"已禁言（{span}）", $"已禁言（{span}）", $"Muted ({span})", $"ミュートしました（{span}）");
    internal static string ModerationDialogDonePermanent(string? language) =>
        Pick(language, "已永久禁言", "已永久禁言", "Permanently muted", "永久ミュートしました");
    internal static string ModerationDialogReleased(string? language) =>
        Pick(language, "已放行", "已放行", "Released", "公開しました");
    internal static string ModerationDialogProtected(string? language) => Pick(language,
        "对方是管理身份：弹幕已封禁，发送者不禁言",
        "對方是管理身分：彈幕已封禁，發送者不禁言",
        "The sender is staff: message banned, no mute applied",
        "相手は運営のため、弾幕のみ封禁しました（ミュートなし）");
    internal static string ModerationDialogAlreadyMuted(string? language) => Pick(language,
        "该发送者已在禁言中，沿用现有禁言", "該發送者已在禁言中，沿用現有禁言",
        "That sender is already muted; the existing mute stays", "送信者は既にミュート中です（既存の設定を維持）");
    internal static string ModerationDialogNoSubject(string? language) => Pick(language,
        "拿不到发送对象（访客尚无设备标识）：只封禁了这条弹幕",
        "拿不到發送對象（訪客尚無裝置標識）：只封禁了這條彈幕",
        "No mute target (the guest has no device id yet): only the message was banned",
        "ミュート対象を特定できません（端末識別子なし）：弾幕のみ封禁しました");

    /// <summary>管理接口 402 / 403 的统一说法（服务端原话优先）。</summary>
    internal static string ModerationForbidden(string? language, string detail) =>
        detail.Length > 0
            ? detail
            : Pick(language, "当前账号没有弹幕管理权限", "目前帳號沒有彈幕管理權限",
                "This account has no danmaku moderation rights", "このアカウントには弾幕管理権限がありません");
}

