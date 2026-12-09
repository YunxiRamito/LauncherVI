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

    internal bool SquareCorners =>
        Application.Current.Resources.TryGetValue("ControlCornerRadius", out object? value) &&
        value is CornerRadius radius && radius.TopLeft <= 0;

    internal FontFamily IconFont => SquareCorners ? LegacyIconFont : FluentIconFont;

    internal CornerRadius CardRadius(double zoom = 1) =>
        SquareCorners ? new CornerRadius(0) : new CornerRadius(Math.Round(10 * zoom, 1));

    internal CornerRadius ControlRadius(double zoom = 1) =>
        SquareCorners ? new CornerRadius(0) : new CornerRadius(Math.Round(6 * zoom, 1));

    internal CornerRadius SmallRadius(double zoom = 1) =>
        SquareCorners ? new CornerRadius(0) : new CornerRadius(Math.Round(4 * zoom, 1));

    internal CornerRadius PillRadius() =>
        SquareCorners ? new CornerRadius(0) : new CornerRadius(999);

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
    }

    /// <summary>
    /// 按启动器当前主题 + 弹幕语义色生成 WinUI Fluent 卡片配色。
    /// 普通/游客弹幕完全跟随启动器表面与边框；带站点语义色 / AI / 管理公告的弹幕保留彩色辨识度，
    /// 通过左侧 3px 强调条与低饱和度 tint 融入深浅主题，并保证文字对比度 ≥ 4.5:1。
    /// </summary>
    internal CardAppearance ResolveCard(DanmakuPalette palette, double opacity, bool history)
    {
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
            stripe = isDefault ? null : hostAccent;
            nameInk = text;
            bodyInk = text;
            quoteBorder = hostAccent;
        }
        else if (isDefault)
        {
            baseSurface = history ? Mix(surface, text, dark ? 0.04 : 0.025) : surface;
            border = line;
            hoverBorder = SurfaceHoverBorderColor;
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
            Color accent = palette.Accent;
            // 浅色主题下过亮的高明度语义色（如柠檬黄/薄荷绿）先朝文字方向压暗少许，让色条和边框更耐看。
            Color visibleAccent = !dark && Luminance(accent) > 0.62
                ? Mix(accent, Color.FromArgb(255, 0x24, 0x1E, 0x2B), 0.28)
                : accent;
            baseSurface = Mix(surface, visibleAccent, dark ? 0.11 : 0.085);
            border = Mix(line, visibleAccent, dark ? 0.38 : 0.36);
            hoverBorder = Mix(line, visibleAccent, dark ? 0.65 : 0.62);
            stripe = visibleAccent;
            nameInk = ReadableAccent(visibleAccent, baseSurface, text);
            bodyInk = text;
            quoteBorder = visibleAccent;
        }

        Color cardBg = WithAlpha(baseSurface, cardAlpha);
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
        _cornerSentinel = null;
    }

    internal readonly record struct CardAppearance
    {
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

    /// <summary>身份标签的显示名（站点 <c>rankTags</c> 的六个键）。</summary>
    internal static string RankTagName(string? language, string key) => key switch
    {
        "owner" => Pick(language, "站长", "站長", "Owner", "管理者"),
        "admin" => Pick(language, "管理", "管理", "Admin", "運営"),
        "moderator" => Pick(language, "纪委", "紀委", "Moderator", "モデレーター"),
        "sponsor" => Pick(language, "共创", "共創", "Sponsor", "スポンサー"),
        "star-scout" => Pick(language, "星探", "星探", "Star scout", "スカウト"),
        "vice-city" => Pick(language, "罪都", "罪都", "Vice City", "バイスシティ"),
        _ => key,
    };

    internal static string UseAccountOn(string? language) =>
        Pick(language, "已切换为账号身份发言", "已切換為帳號身分發言", "Now posting as your launcher account", "アカウント名義で投稿します");
    internal static string UseAccountOff(string? language) =>
        Pick(language, "已切换为匿名发言", "已切換為匿名發言", "Now posting anonymously", "匿名で投稿します");
}
