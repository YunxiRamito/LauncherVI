using System.Globalization;
using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using LauncherVI.Plugins;
using Windows.Foundation;
using Windows.UI;

namespace LauncherV.Danmaku;

/// <summary>
/// 一条弹幕的 WinUI Fluent 卡片结构：
/// 左侧可选 3px 语义强调条 + 右侧单列多行网格（头行 → 引用行 → 正文 → AI 链接行 → 思考中）。
///
/// 视觉完全跟随启动器的个性化样式（深色 / 浅色 / 高对比度、主题色、Win11 圆角 / Win10 方角），
/// 并支持在屏卡片原地换肤（<see cref="ChipVisual.ApplyTheme"/>），切换外观时无需清屏或重建元素。
/// </summary>
internal static class DanmakuChip
{
    /// <summary>默认字号（100% = 14px，与启动器 WinUI 卡片体系字阶协调）。</summary>
    private const double BaseFontSize = 14;

    /// <summary>基准 1rem 像素值。</summary>
    private const double RemBase = 15;

    /// <summary>站点「哦鲸鲸思考中…」兜底文案。</summary>
    internal const string ThinkingText = "哦鲸鲸思考中…";

    /// <summary>AI 头像在站点上的固定路径。</summary>
    private const string AiAvatarPath = "/assets/ohjingjing-avatar.webp";

    /// <summary>群号标签 1–8 的基础色。</summary>
    private static readonly Color[] GroupTagColors =
    [
        Color.FromArgb(255, 0xC0, 0x92, 0xF5), // 1群
        Color.FromArgb(255, 0x6E, 0x9F, 0xF5), // 2群
        Color.FromArgb(255, 0x81, 0xF5, 0xCC), // 3群
        Color.FromArgb(255, 0xF5, 0xBE, 0x6D), // 4群
        Color.FromArgb(255, 0xF5, 0x70, 0x72), // 5群
        Color.FromArgb(255, 0xF5, 0x85, 0xB9), // 6群
        Color.FromArgb(255, 0xA4, 0xBA, 0xF5), // 7群
        Color.FromArgb(255, 0xF5, 0x89, 0x66), // 8群
    ];

    /// <summary>
    /// 内置金属身份徽章，宿主无法提供时使用。
    /// </summary>
    private static readonly BadgeSpec[] Badges =
    [
        new("owner", "站长",
            Color.FromArgb(255, 0xFF, 0xF7, 0xF3), Color.FromArgb(255, 0xD9, 0x89, 0x85),
            [
                (0.00, 0x4C101E), (0.12, 0x77182E), (0.24, 0x9E263F), (0.30, 0xAB4B48), (0.38, 0x8E1B32),
                (0.50, 0x651424), (0.62, 0xA22640), (0.70, 0xA94C48), (0.84, 0x78172B), (1.00, 0x9A2943),
            ]),
        new("admin", "管理",
            Color.FromArgb(255, 0x10, 0x24, 0x3A), Color.FromArgb(255, 0xD4, 0xE6, 0xF2),
            [
                (0.00, 0x6F98BD), (0.12, 0x86B1D8), (0.24, 0xC7DEEF), (0.30, 0xEAF5FB), (0.38, 0xA9CBE5),
                (0.50, 0x7398BC), (0.62, 0x9FC5E2), (0.70, 0xD9EBF6), (0.84, 0x6B91B8), (1.00, 0xA6C8E2),
            ]),
        new("moderator", "纪委",
            Color.FromArgb(255, 0x2A, 0x1B, 0x38), Color.FromArgb(255, 0xE5, 0xD6, 0xEF),
            [
                (0.00, 0x9B82AE), (0.12, 0xB39CC3), (0.24, 0xD6C5E1), (0.30, 0xF4EEF8), (0.38, 0xB8A0CA),
                (0.50, 0xA28AB5), (0.62, 0xDECEE8), (0.70, 0xF0E8F5), (0.84, 0x9A80AF), (1.00, 0xC8B5D7),
            ]),
        new("creator", "社区创作者",
            Color.FromArgb(255, 0x07, 0x34, 0x4D), Color.FromArgb(255, 0xBD, 0xEE, 0xFF),
            [(0, 0x249BDE), (0.2, 0x66CCFF), (0.4, 0xB6ECFF), (0.6, 0xE6FAFF), (0.8, 0x66CCFF), (1, 0x39A9EA)]),
        new("sponsor", "共创",
            Color.FromArgb(255, 0x2B, 0x1A, 0x00), Color.FromArgb(255, 0xF7, 0xE3, 0xA1),
            [
                (0.00, 0xB9852D), (0.12, 0xC9942C), (0.24, 0xF6DD8A), (0.30, 0xFFF4C4), (0.38, 0xD9A93B),
                (0.50, 0xBB8831), (0.62, 0xF3D47A), (0.70, 0xFFE9A6), (0.84, 0xB07D12), (1.00, 0xE8BD55),
            ]),
        new("star-scout", "星探",
            Color.FromArgb(255, 0xFF, 0xF0, 0xFF), Color.FromArgb(255, 0xE9, 0xA6, 0xFF),
            [
                (0.00, 0x3F145F), (0.12, 0x63228B), (0.24, 0xB65BE0), (0.30, 0xF0B6FF), (0.38, 0x7E30AD),
                (0.50, 0x4B176D), (0.62, 0xCF73EE), (0.70, 0xF6C9FF), (0.84, 0x5C1D83), (1.00, 0xA948CA),
            ]),
        new("vice-city", "罪都",
            Color.FromArgb(255, 0x74, 0x33, 0x4B), Color.FromArgb(255, 0xF3, 0xD1, 0x7F),
            [
                (0.00, 0xDC7699), (0.23, 0xF4A1C0), (0.39, 0xFFE7A0), (0.46, 0xFFF4D1), (0.58, 0xE994B1),
                (0.76, 0xF6C86F), (1.00, 0xDA7899),
            ]),
        new("ai", "AI 纪委",
            Color.FromArgb(255, 0xFF, 0xF1, 0xC7), Color.FromArgb(255, 0xD9, 0xAD, 0x65),
            [
                (0.00, 0x131F59), (0.14, 0x243D9B), (0.26, 0x3955BF), (0.33, 0x5E472A), (0.40, 0x2D468E),
                (0.52, 0x192E76), (0.65, 0x364FBA), (0.72, 0x694F32), (0.81, 0x243D9B), (1.00, 0x182A70),
            ]),
    ];

    private const long AvatarFailureCooldownMs = 60_000;
    private static BitmapImage? _aiAvatar;
    private static string _aiAvatarOrigin = string.Empty;
    private static long _aiAvatarRetryAfter;

    private const int MemberAvatarCacheLimit = 128;
    private static readonly Dictionary<string, BitmapImage> MemberAvatarCache = new(StringComparer.Ordinal);
    private static readonly Queue<string> MemberAvatarOrder = new();
    private static readonly Dictionary<string, long> FailedMemberAvatars = new(StringComparer.Ordinal);

    internal readonly record struct ChipStyle
    {
        internal required DanmakuTheme Theme { get; init; }
        internal required double FontSize { get; init; }
        internal required double Opacity { get; init; }
        internal bool ShowAvatars { get; init; }
        internal bool ShowBadges { get; init; }
        /// <summary>宿主的身份标签工厂：给了就用主界面那枚（带动效），没给才退回自绘。</summary>
        internal IRankBadgeService? Badges { get; init; }
        internal bool ShowLikes { get; init; }
        internal IReadOnlyDictionary<string, DanmakuReceipt>? Receipts { get; init; }
        internal string Origin { get; init; }
        internal string Language { get; init; }
        internal Action<string>? Note { get; init; }
        internal double HeadFontOverride { get; init; }
        internal double HistoryWidth { get; init; }

        internal bool SquareCorners => Theme.SquareCorners;
        internal double Zoom => FontSize / BaseFontSize;
        internal double Rem => RemBase * Zoom;
        internal double RowGap => Math.Round(4 * Zoom, 1);
        internal double PadX => Math.Round(11 * Zoom, 1);
        internal double PadY => Math.Round(8 * Zoom, 1);
        internal double CardPadX => Math.Round(6 * Zoom, 1);
        internal double CardPadY => Math.Round(3 * Zoom, 1);
        internal double CardFont => Math.Round(0.92 * FontSize, 1);
        internal double HeadFont => HeadFontOverride > 0 ? HeadFontOverride : Math.Round(0.82 * FontSize, 1);
        internal double TimeFont => Math.Round(0.72 * FontSize, 1);
        internal double HeadGap => Math.Round(5 * Zoom, 1);
        internal double Avatar => Math.Round(18 * Zoom, 1);
        internal double AvatarFont => Math.Round(10 * Zoom, 1);
        internal double LikeFont => Math.Round(10.5 * Zoom, 1);
        internal double HeartFont => Math.Round(11.5 * Zoom, 1);
        internal double QuoteFont => Math.Round(11 * Zoom, 1);
        internal double QuoteRule => Math.Max(2, Math.Round(2.5 * Zoom, 1));
    }

    private sealed record BadgeSpec(string Key, string Label, Color Ink, Color Border,
        IReadOnlyList<(double Offset, uint Rgb)> Stops);

    internal readonly record struct AnswerPillHandle(
        Button Button,
        TextBlock Label,
        TextBlock Glyph,
        bool IsPage);

    /// <summary>
    /// 已构建的弹幕卡片句柄：支持原地更新点赞数、思考中徽章、悬停边框与启动器个性化样式。
    /// </summary>
    internal sealed class ChipVisual
    {
        private readonly Border _card;
        private readonly Thickness _nativePadding;
        private readonly Border? _stripe;
        private readonly Grid? _avatarFrame;
        private readonly TextBlock? _avatarInitial;
        private readonly TextBlock? _nameText;
        private readonly FrameworkElement _body;
        private readonly List<Hyperlink> _bodyLinks;
        private readonly Border? _quoteBorder;
        private readonly TextBlock? _quoteText;
        private readonly TextBlock? _timeText;
        private readonly Button? _quoteButton;
        private readonly TextBlock? _likeCount;
        private readonly TextBlock? _likeHeart;
        private readonly FrameworkElement? _likePanel;
        private readonly ThinkingBadge? _thinking;
        private readonly (Border Pill, TextBlock Label, Color RawColor)? _groupBadge;
        private readonly List<AnswerPillHandle> _answerPills;
        private readonly DanmakuMessage _message;
        private readonly DanmakuPalette _palette;
        private readonly double _zoom;
        private readonly bool _isHistory;

        private DanmakuTheme.CardAppearance _appearance;
        private bool _pointerOver;
        internal TextBlock? ReceiptLine { get; init; }
        internal bool ContinuesHistory { get; init; }
        private bool _hasFollowUp;

        internal void SetHistoryCorners(DanmakuTheme theme, bool hasFollowUp, bool refresh = false)
        {
            if (!refresh && _hasFollowUp == hasFollowUp) return;
            _hasFollowUp = hasFollowUp;
            double radius = theme.SmallRadius(_zoom).TopLeft;
            double top = ContinuesHistory ? 0 : radius;
            double bottom = hasFollowUp ? 0 : radius;
            _card.CornerRadius = new CornerRadius(top, top, bottom, bottom);
        }

        internal ChipVisual(
            Border card,
            Border? stripe,
            Grid? avatarFrame,
            TextBlock? avatarInitial,
            TextBlock? nameText,
            FrameworkElement body,
            List<Hyperlink> bodyLinks,
            Border? quoteBorder,
            TextBlock? quoteText,
            TextBlock? timeText,
            Button? quoteButton,
            TextBlock? likeCount,
            TextBlock? likeHeart,
            FrameworkElement? likePanel,
            ThinkingBadge? thinking,
            (Border Pill, TextBlock Label, Color RawColor)? groupBadge,
            List<AnswerPillHandle> answerPills,
            DanmakuMessage message,
            DanmakuPalette palette,
            DanmakuTheme.CardAppearance appearance,
            double zoom,
            bool isHistory,
            bool hasHead,
            bool likeable,
            int initialLikes,
            string avatar,
            string badges,
            string quote)
        {
            _card = card;
            _stripe = stripe;
            _avatarFrame = avatarFrame;
            _avatarInitial = avatarInitial;
            _nameText = nameText;
            _body = body;
            _bodyLinks = bodyLinks;
            _quoteBorder = quoteBorder;
            _quoteText = quoteText;
            _timeText = timeText;
            _quoteButton = quoteButton;
            _likeCount = likeCount;
            _likeHeart = likeHeart;
            _likePanel = likePanel;
            _thinking = thinking;
            _groupBadge = groupBadge;
            _answerPills = answerPills;
            _message = message;
            _palette = palette;
            _appearance = appearance;
            _zoom = zoom;
            _isHistory = isHistory;
            _nativePadding = card.Padding;
            if (appearance.Widget is not null) ApplyFrame();

            Root = card;
            HasHead = hasHead;
            Likeable = likeable;
            HasQuote = quote.Length > 0;
            AvatarKind = avatar;
            BadgeText = badges;
            QuoteText = quote;
            HasLikePanel = likeCount is not null;
            Likes = Math.Max(0, initialLikes);

            if (likeable)
            {
                card.PointerEntered += (_, _) => SetHovered(true);
                card.PointerExited += (_, _) => SetHovered(false);
            }

            if (likeCount is not null)
                UpdateLike(Likes, liked: false);
        }

        internal FrameworkElement Root { get; }
        internal int Likes { get; private set; }
        internal bool HasLikePanel { get; }
        internal bool IsLiked { get; private set; }
        internal bool Likeable { get; }
        internal bool HasHead { get; }
        internal bool HasQuote { get; }
        internal bool HasThinking => _thinking is not null;
        internal ThinkingBadge? Thinking => _thinking;
        internal string AvatarKind { get; }
        internal string BadgeText { get; }
        internal string QuoteText { get; }

        private Brush FrameBrush()
        {
            if (_appearance.Widget is { } widget)
            {
                if (_isHistory && _appearance.Stripe is { } stripe) return new SolidColorBrush(stripe);
                return widget.Frame(_pointerOver);
            }
            return new SolidColorBrush(_pointerOver ? _appearance.HoverBorder : _appearance.Border);
        }

        private void ApplyFrame()
        {
            _card.BorderBrush = FrameBrush();
            int native = _isHistory ? 0 : 1;
            if (_appearance.Widget is not { } widget)
            {
                _card.BorderThickness = new Thickness(native);
                _card.Padding = _nativePadding;
                return;
            }

            // Keep moving messages on the same baseline and in the same lane when
            // changing themes. The frame takes its extra pixel from the padding.
            Thickness edge = _isHistory && _appearance.Stripe.HasValue
                ? new Thickness(3, 0, 0, 0) : widget.FrameWidth;
            _card.BorderThickness = edge;
            _card.Padding = new Thickness(
                Math.Max(0, _nativePadding.Left + native - edge.Left),
                Math.Max(0, _nativePadding.Top + native - edge.Top),
                Math.Max(0, _nativePadding.Right + native - edge.Right),
                Math.Max(0, _nativePadding.Bottom + native - edge.Bottom));
        }

        private void SetHovered(bool hovered)
        {
            if (_pointerOver == hovered)
                return;
            _pointerOver = hovered;
            _card.BorderBrush = FrameBrush();
            if (_isHistory)
                _card.Background = HistoryBackground(_appearance, hovered);
        }

        /// <summary>原地刷新卡片配色与圆角，响应启动器深浅主题 / 主题色 / 圆角方角切换。</summary>
        internal void ApplyTheme(DanmakuTheme theme, double opacity)
        {
            DanmakuTheme.CardAppearance next = theme.ResolveCard(_palette, opacity, _isHistory);
            _appearance = next;
            bool square = theme.SquareCorners;

            _card.Background = _isHistory ? HistoryBackground(next, _pointerOver) : new SolidColorBrush(next.Background);
            ApplyFrame();
            if (_isHistory)
                SetHistoryCorners(theme, _hasFollowUp, refresh: true);
            else
                _card.CornerRadius = theme.CardRadius(_zoom);

            if (_stripe is not null)
            {
                if (next.Stripe is { } stripeColor)
                {
                    _stripe.Background = new SolidColorBrush(stripeColor);
                    _stripe.Visibility = Visibility.Visible;
                }
                else
                {
                    _stripe.Visibility = Visibility.Collapsed;
                }
                _stripe.CornerRadius = square ? new CornerRadius(0) : new CornerRadius(1.5);
            }

            if (_avatarFrame is not null)
            {
                _avatarFrame.Background = new SolidColorBrush(next.AvatarBackground);
                _avatarFrame.CornerRadius = square ? new CornerRadius(0) : new CornerRadius(Math.Round(9 * _zoom, 1));
            }
            if (_avatarInitial is not null)
                _avatarInitial.Foreground = new SolidColorBrush(next.AvatarInk);

            if (_nameText is not null)
                _nameText.Foreground = new SolidColorBrush(_message.IsGuest ? next.GuestNameInk : next.NameInk);

            var bodyBrush = new SolidColorBrush(next.BodyInk);
            if (_body is TextBlock plain)
                plain.Foreground = bodyBrush;
            else if (_body is RichTextBlock rich)
                rich.Foreground = bodyBrush;

            if (_bodyLinks.Count > 0)
            {
                var linkBrush = new SolidColorBrush(next.LinkInk);
                foreach (Hyperlink link in _bodyLinks)
                    link.Foreground = linkBrush;
            }

            if (_quoteBorder is not null)
            {
                _quoteBorder.Background = new SolidColorBrush(next.QuoteBackground);
                _quoteBorder.BorderBrush = new SolidColorBrush(next.QuoteBorder);
                _quoteBorder.CornerRadius = square
                    ? new CornerRadius(0)
                    : new CornerRadius(0, Math.Round(4 * _zoom, 1), Math.Round(4 * _zoom, 1), 0);
            }
            if (_quoteText is not null)
                _quoteText.Foreground = new SolidColorBrush(next.QuoteInk);

            if (_timeText is not null)
                _timeText.Foreground = new SolidColorBrush(next.TimeInk);
            if (ReceiptLine is not null)
                ReceiptLine.Foreground = new SolidColorBrush(next.TimeInk);

            if (_quoteButton is not null)
            {
                _quoteButton.BorderBrush = new SolidColorBrush(next.Border);
                _quoteButton.Foreground = new SolidColorBrush(next.TimeInk);
                _quoteButton.CornerRadius = theme.SmallRadius(_zoom);
            }

            if (_groupBadge is { } group)
            {
                (Color bg, Color border, Color ink) = theme.ResolveGroupTag(group.RawColor);
                group.Pill.Background = new SolidColorBrush(bg);
                group.Pill.BorderBrush = new SolidColorBrush(border);
                group.Pill.CornerRadius = theme.SmallRadius(_zoom);
                group.Label.Foreground = new SolidColorBrush(ink);
            }

            foreach (AnswerPillHandle handle in _answerPills)
                StyleAnswerButton(handle.Button, handle.Label, handle.Glyph, handle.IsPage, theme, next, _zoom);

            _thinking?.ApplyTheme(next, square);
            if (_likeCount is not null)
                PaintLikes();
        }

        internal void UpdateReceipt(DanmakuReceipt? snapshot, string lang)
        {
            if (ReceiptLine is not { } line) return;
            if (snapshot is null)
            {
                line.Text = string.Empty;
                if (line.Parent is Viewbox box) box.Visibility = Visibility.Collapsed;
                return;
            }
            var (_, received, deferred) = snapshot.Value;
            string text = DanmakuLocale.Pick(lang,
                $"{received} 人已收到   ·   {deferred} 人已延后",
                $"{received} 人已收到   ·   {deferred} 人已延後",
                $"{received} received   ·   {deferred} deferred",
                $"{received} 人に配信済み   ·   {deferred} 人は保留中");
            if (line.Text == text) return;
            line.Text = text;
            if (!line.IsLoaded || !DanmakuWhaleAnimation.MotionEnabled || !DanmakuWhaleAnimation.SystemAnimationsEnabled)
                return;
            var visual = ElementCompositionPreview.GetElementVisual(line);
            var fade = visual.Compositor.CreateScalarKeyFrameAnimation();
            fade.InsertKeyFrame(0f, 0.48f);
            fade.InsertKeyFrame(1f, 1f, visual.Compositor.CreateCubicBezierEasingFunction(
                new Vector2(0.16f, 1f), new Vector2(0.3f, 1f)));
            fade.Duration = TimeSpan.FromMilliseconds(170);
            visual.StartAnimation("Opacity", fade);
        }

        internal void UpdateLike(int count, bool liked)
        {
            Likes = count;
            if (liked)
                IsLiked = true;
            if (_likeCount is null || _likePanel is null)
                return;
            PaintLikes();
        }

        private void PaintLikes()
        {
            if (_likeCount is null || _likePanel is null)
                return;
            bool highlight = IsLiked;
            _likeCount.Text = Likes > 99 ? "99+" : Math.Max(0, Likes).ToString(CultureInfo.InvariantCulture);
            _likePanel.Opacity = highlight || Likes > 0 ? 1.0 : 0.68;
            var brush = new SolidColorBrush(highlight ? _appearance.LikeActive : _appearance.LikeIdle);
            _likeCount.Foreground = brush;
            if (_likeHeart is not null)
                _likeHeart.Foreground = brush;
        }

        internal void SetThinking(bool pending, string text, int level = 1, double? tps = null, double? cps = null,
            string? phase = null)
        {
            if (_thinking is null)
                return;
            if (pending)
                _thinking.Show(text, level, tps, cps, phase);
            else
                _thinking.Hide();
        }

        internal void RepaintThinking(string text, int level = 1, double? tps = null, double? cps = null,
            string? phase = null) =>
            _thinking?.Show(text, level, tps, cps, phase);

        internal string Describe()
        {
            string head = HasHead ? "有" : "无（显式匿名 / 管理公告）";
            string likes = !HasLikePanel ? "无" : $"♥{Likes}";
            return string.Format(CultureInfo.InvariantCulture,
                "头行={0} 头像={1} 徽章={2} 点赞={3} 引用={4} 思考中={5}",
                head,
                HasHead ? AvatarKind : "无",
                BadgeText.Length > 0 ? BadgeText : "无",
                likes,
                HasQuote ? $"有「{Shorten(QuoteText)}」" : "无",
                HasThinking ? "有位置（默认收起）" : "无");
        }

        private static string Shorten(string text)
        {
            if (text.Length <= 16)
                return text;
            int end = char.IsHighSurrogate(text[15]) ? 15 : 16;
            return string.Concat(text.AsSpan(0, end), "…");
        }
    }

    /// <summary>构建一条 WinUI 实时弹幕卡片。</summary>
    internal static ChipVisual Build(DanmakuMessage message, DanmakuPalette palette, ChipStyle style,
        double maxWidth, bool wrap, string quoteText)
    {
        return Compose(message, palette, style, maxWidth, wrap, quoteText,
            history: false, timeText: string.Empty, onQuote: null);
    }

    private static Brush HistoryBackground(DanmakuTheme.CardAppearance appearance, bool hover)
    {
        Color background = appearance.Background;
        if (appearance.Widget is { } widget)
            return new SolidColorBrush(hover ? widget.Hover : background);
        if (appearance.Stripe is null)
            return new SolidColorBrush(hover && background.A == 0
                ? DanmakuTheme.WithAlpha(appearance.BodyInk, 16) : background);

        // Fade the existing theme-adjusted tint into the flyout's reading surface.
        return new LinearGradientBrush
        {
            StartPoint = new Point(0, .5),
            EndPoint = new Point(1, .5),
            GradientStops =
            {
                new GradientStop { Offset = 0, Color = hover ? DanmakuTheme.Mix(background, appearance.BodyInk, .045) : background },
                new GradientStop { Offset = 1, Color = DanmakuTheme.WithAlpha(background, hover ? (byte)85 : (byte)0) },
            },
        };
    }

    /// <summary>历史记录使用扁平行，保留实时弹幕的链接、回执和上下文操作。</summary>
    internal static ChipVisual BuildHistoryItem(DanmakuMessage message, DanmakuPalette palette, ChipStyle style,
        string quoteText, Action<DanmakuMessage>? onQuote = null, bool continuation = false)
    {
        return Compose(message, palette, style, style.HistoryWidth > 0 ? style.HistoryWidth : double.PositiveInfinity, wrap: true, quoteText,
            history: true, timeText: FormatTime(message.CreatedAt, continuation), onQuote: onQuote, continuation: continuation);
    }

    internal static string InitialOf(string text)
    {
        if (text.Length == 0)
            return "游";
        return char.IsHighSurrogate(text[0]) && text.Length > 1 ? text[..2] : text[..1];
    }

    /// <summary>
    /// 发件人显示名：普通游客固定显示本地化的「游客」（与官网 danmaku-renderer.js:128 对齐），
    /// 若服务端提供昵称则优先显示昵称。
    /// </summary>
    internal static string DisplayName(DanmakuMessage message, string? language = null)
    {
        if (message.Nickname.Length > 0)
            return message.Nickname;
        if (message.IsAi)
            return DanmakuLocale.BotName(language);
        if (message.Member)
            return DanmakuLocale.MemberFallbackName(language);
        if (message.Admin || message.Staff.Length > 0)
            return DanmakuLocale.AdminFallbackName(language);
        return DanmakuLocale.GuestName(language);
    }

    /// <summary>
    /// 只有显式匿名镜像（<c>anonymous:true</c>）或管理公告才不画发件人身份；
    /// 普通游客不再被误判为匿名，头行正常显示「游客」。
    /// </summary>
    private static bool IsAnonymous(DanmakuMessage message) =>
        message.Anonymous || message.IsModeration;

    private static ChipVisual Compose(
        DanmakuMessage message,
        DanmakuPalette palette,
        ChipStyle style,
        double maxWidth,
        bool wrap,
        string quoteText,
        bool history,
        string timeText,
        Action<DanmakuMessage>? onQuote, bool continuation = false)
    {
        DanmakuTheme theme = style.Theme;
        DanmakuTheme.CardAppearance appearance = theme.ResolveCard(palette, style.Opacity, history);
        bool likeable = !message.IsModeration;
        bool anonymous = IsAnonymous(message);

        var rows = new Grid { RowSpacing = history ? 1 : style.RowGap };
        int row = 0;

        var answerPills = new List<AnswerPillHandle>();
        var bodyLinks = new List<Hyperlink>();

        // —— 头行（普通游客也显示「游客」与右侧点赞数）——
        HeadParts headParts = BuildHead(message, palette, style, appearance, maxWidth, anonymous || continuation, history,
            timeText, onQuote);
        // At large text scales leave enough room to read a follow-up without wrapping every few characters.
        bool inlineActions = continuation && maxWidth >= 210 * style.Zoom;
        if (headParts.HasContent && !inlineActions)
        {
            rows.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetRow(headParts.Root, row++);
            rows.Children.Add(headParts.Root);
        }

        // —— 引用行（实时卡片在正文前）——
        Border? quoteBorder = null;
        TextBlock? quoteTextBlock = null;
        if (quoteText.Length > 0 && !history)
        {
            (quoteBorder, quoteTextBlock) = BuildQuote(quoteText, style, appearance);
            rows.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetRow(quoteBorder, row++);
            rows.Children.Add(quoteBorder);
        }

        // —— 正文 ——
        FrameworkElement body = BuildBody(message, style, appearance, wrap, history, bodyLinks);
        if (history && !anonymous && style.ShowAvatars && (message.Member || message.IsAi))
            body.Margin = new Thickness(style.Avatar + style.HeadGap, 0, 0, 0);
        FrameworkElement bodyRow = body;
        if (inlineActions)
        {
            // A follow-up keeps its own reply, like and timestamp beside the body.
            var line = new Grid { ColumnSpacing = style.HeadGap };
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(headParts.Root, 1);
            headParts.Root.VerticalAlignment = VerticalAlignment.Top;
            line.Children.Add(body);
            line.Children.Add(headParts.Root);
            bodyRow = line;
        }
        rows.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid.SetRow(bodyRow, row++);
        rows.Children.Add(bodyRow);

        TextBlock? receiptLine = null;
        if (message.MentionAll && style.Receipts is not null)
        {
            // Reserve one line before measuring live flights. Counts change in place without shifting lanes.
            receiptLine = new TextBlock
            {
                FontSize = Math.Max(10, style.QuoteFont),
                Foreground = new SolidColorBrush(appearance.TimeInk),
                Text = "—   ·   —",
                MinWidth = 180 * style.Zoom,
            };
            AutomationProperties.SetAutomationId(receiptLine, "DanmakuReceiptCounts");
            var box = new Viewbox
            {
                Child = receiptLine,
                StretchDirection = StretchDirection.DownOnly,
                HorizontalAlignment = HorizontalAlignment.Left,
                Height = Math.Ceiling(receiptLine.FontSize * 1.5),
                IsHitTestVisible = false,
            };
            rows.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetRow(box, row++);
            rows.Children.Add(box);
        }

        // —— AI 回答链接行 ——
        if (message.IsAi && (message.Page.Length > 0 || message.Citations.Count > 0) &&
            BuildAnswerLinksRow(message, style, appearance, answerPills) is { } answerLinks)
        {
            rows.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetRow(answerLinks, row++);
            rows.Children.Add(answerLinks);
        }

        // —— 引用行（历史列表在正文后）——
        if (quoteText.Length > 0 && history)
        {
            (quoteBorder, quoteTextBlock) = BuildQuote(quoteText, style, appearance);
            rows.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetRow(quoteBorder, row++);
            rows.Children.Add(quoteBorder);
        }

        // —— 哦鲸鲸思考中 ——
        ThinkingBadge? thinking = null;
        if (!history && !message.IsModeration)
        {
            thinking = new ThinkingBadge(style, appearance);
            rows.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetRow(thinking.Root, row);
            rows.Children.Add(thinking.Root);
        }

        // —— WinUI 卡片外框 + 可选左侧 3px 语义色强调条 ——
        Border? stripe = null;
        FrameworkElement innerContent;
        if (!history && appearance.Stripe is { } stripeColor)
        {
            stripe = new Border
            {
                Width = 3,
                Background = new SolidColorBrush(stripeColor),
                CornerRadius = style.SquareCorners ? new CornerRadius(0) : new CornerRadius(1.5),
                Margin = new Thickness(0, 1, Math.Round(8 * style.Zoom, 1), 1),
                VerticalAlignment = VerticalAlignment.Stretch,
            };
            var shellGrid = new Grid();
            shellGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            shellGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            Grid.SetColumn(stripe, 0);
            Grid.SetColumn(rows, 1);
            shellGrid.Children.Add(stripe);
            shellGrid.Children.Add(rows);
            innerContent = shellGrid;
        }
        else
        {
            innerContent = rows;
        }

        double padX = history ? style.CardPadX : style.PadX;
        double padY = history ? style.CardPadY : style.PadY;
        var card = new Border
        {
            Background = history ? HistoryBackground(appearance, false) : new SolidColorBrush(appearance.Background),
            BorderBrush = new SolidColorBrush(appearance.Border),
            BorderThickness = history ? new Thickness(0) : new Thickness(1),
            Margin = new Thickness(0, history && !continuation ? 2 : 0, 0, 0),
            CornerRadius = history ? new CornerRadius(0) : theme.CardRadius(style.Zoom),
            Padding = new Thickness(padX, padY, padX, padY),
            IsHitTestVisible = likeable,
            Child = innerContent,
        };
        if (!history)
            card.MinWidth = Math.Round(108 * style.Zoom, 1);
        else if (DanmakuWhaleAnimation.MotionEnabled && DanmakuWhaleAnimation.SystemAnimationsEnabled)
            card.BackgroundTransition = new BrushTransition { Duration = TimeSpan.FromMilliseconds(110) };
        // Already visible history rows must reflow with their ScrollViewer on resize.
        if (!history && double.IsFinite(maxWidth))
            card.MaxWidth = maxWidth;
        AutomationProperties.SetName(card, $"{DisplayName(message, style.Language)}: {message.Text}");

        var visual = new ChipVisual(
            card,
            stripe,
            headParts.AvatarFrame,
            headParts.AvatarInitial,
            headParts.NameText,
            body,
            bodyLinks,
            quoteBorder,
            quoteTextBlock,
            headParts.TimeText,
            headParts.QuoteButton,
            headParts.LikeCount,
            headParts.LikeHeart,
            headParts.LikePanel,
            thinking,
            headParts.GroupBadge,
            answerPills,
            message,
            palette,
            appearance,
            style.Zoom,
            history,
            hasHead: !anonymous && !continuation,
            likeable,
            message.Likes,
            headParts.AvatarKind,
            headParts.BadgeText,
            quoteText) { ReceiptLine = receiptLine, ContinuesHistory = continuation };
        if (history) visual.SetHistoryCorners(theme, false, refresh: true);
        if (receiptLine is not null && style.Receipts!.TryGetValue(message.Id, out var receipt))
            visual.UpdateReceipt(receipt, style.Language);
        return visual;
    }

    private readonly record struct HeadParts(
        FrameworkElement Root,
        bool HasContent,
        Grid? AvatarFrame,
        TextBlock? AvatarInitial,
        TextBlock? NameText,
        TextBlock? TimeText,
        Button? QuoteButton,
        TextBlock? LikeCount,
        TextBlock? LikeHeart,
        FrameworkElement? LikePanel,
        (Border Pill, TextBlock Label, Color RawColor)? GroupBadge,
        string AvatarKind,
        string BadgeText);

    private static HeadParts BuildHead(
        DanmakuMessage message,
        DanmakuPalette palette,
        ChipStyle style,
        DanmakuTheme.CardAppearance appearance,
        double maxWidth,
        bool anonymous,
        bool history,
        string timeText,
        Action<DanmakuMessage>? onQuote)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 10 });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var content = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = style.HeadGap,
            VerticalAlignment = VerticalAlignment.Center,
        };

        string avatarKind = "无";
        string badgeText = string.Empty;
        double fixedWidth = 0;
        int items = 0;
        Grid? avatarFrame = null;
        TextBlock? avatarInitial = null;
        TextBlock? name = null;
        (Border Pill, TextBlock Label, Color RawColor)? groupBadge = null;

        if (!anonymous)
        {
            string display = DisplayName(message, style.Language);

            if (style.ShowAvatars && (message.Member || message.IsAi))
            {
                (avatarFrame, avatarInitial, avatarKind) = BuildAvatar(message, display, style, appearance);
                content.Children.Add(avatarFrame);
                fixedWidth += style.Avatar;
                items++;
            }

            name = new TextBlock
            {
                Text = display,
                FontSize = style.HeadFont,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(message.IsGuest ? appearance.GuestNameInk : appearance.NameInk),
                TextWrapping = TextWrapping.NoWrap,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
            };
            content.Children.Add(name);
            items++;

            if (style.ShowBadges)
            {
                var specs = ResolveBadges(message).ToArray();
                double available = maxWidth - (history ? 222 : 142) * style.Zoom;
                int shownBadges = 0;
                double used = 0;
                foreach (BadgeSpec spec in specs)
                {
                    if (shownBadges >= (history ? 1 : 2)) break;
                    bool followColor = spec.Key == "sponsor" && message.SponsorTagFollowColor;
                    // 「共创徽章跟随弹幕色」选上时，把这条弹幕自己的色 id 也交给宿主：
                    // 宿主那 13 套金属随色方案就在 LauncherRankBadgeStyles 里，不给颜色就只能是默认金。
                    string? sponsorColorId = SponsorBadgePreference.Color(followColor, message.Color);
                    if (BuildBadge(spec, style, palette, followColor, sponsorColorId) is not { } badge) continue;
                    badge.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                    used += badge.DesiredSize.Width + style.HeadGap;
                    if (used > available) break;
                    fixedWidth += badge.DesiredSize.Width;
                    items++;
                    content.Children.Add(badge);
                    shownBadges++;
                    badgeText = badgeText.Length == 0 ? spec.Label : badgeText + "+" + spec.Label;
                }
                if (specs.Length > shownBadges)
                {
                    var more = new TextBlock
                    {
                        Text = $"+{specs.Length - shownBadges}", FontSize = style.HeadFont,
                        Foreground = style.Theme.MutedBrush, VerticalAlignment = VerticalAlignment.Center,
                    };
                    more.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                    fixedWidth += more.DesiredSize.Width;
                    items++;
                    content.Children.Add(more);
                    ToolTipService.SetToolTip(more, string.Join(" · ", specs.Select(spec => spec.Label)));
                }
            }
        }

        if (!anonymous && style.ShowBadges && message.GroupTag is >= 1 and <= 8 && !message.IsAi && !message.IsModeration)
        {
            Color rawColor = GroupTagColors[Math.Clamp(message.GroupTag - 1, 0, GroupTagColors.Length - 1)];
            (Border groupPill, TextBlock groupLabel) = BuildGroupTagBadge(message.GroupTag, rawColor, style);
            groupPill.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            fixedWidth += groupPill.DesiredSize.Width;
            items++;
            content.Children.Add(groupPill);
            groupBadge = (groupPill, groupLabel, rawColor);
            string tagLabel = $"{message.GroupTag}群";
            badgeText = badgeText.Length == 0 ? tagLabel : badgeText + "+" + tagLabel;
        }

        Grid.SetColumn(content, 0);
        grid.Children.Add(content);

        TextBlock? count = null;
        TextBlock? heart = null;
        FrameworkElement? panel = null;
        if (style.ShowLikes && !message.IsModeration)
        {
            (panel, count, heart) = BuildLike(style, appearance);
            panel.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        }

        Button? quoteBtn = null;
        if (history && onQuote is not null && !message.IsModeration)
        {
            var trailing = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = Math.Round(6 * style.Zoom, 1),
                VerticalAlignment = VerticalAlignment.Center,
            };
            quoteBtn = new Button
            {
                Content = new FontIcon { Glyph = "\uE97A", FontFamily = style.Theme.IconFont, FontSize = 12 },
                Padding = new Thickness(4, 2, 4, 2),
                Height = 22,
                Width = 26,
                MinWidth = 0,
                MinHeight = 0,
                BorderThickness = new Thickness(0),
                Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                Foreground = new SolidColorBrush(appearance.TimeInk),
                CornerRadius = style.Theme.SmallRadius(style.Zoom),
                VerticalAlignment = VerticalAlignment.Center,
            };
            string actionLabel = DanmakuLocale.QuoteReplyLabel(style.Language);
            AutomationProperties.SetName(quoteBtn, actionLabel);
            ToolTipService.SetToolTip(quoteBtn, actionLabel);
            DanmakuMessage captured = message;
            quoteBtn.Tapped += (_, args) => args.Handled = true;
            quoteBtn.Click += (_, _) => onQuote(captured);
            trailing.Children.Add(quoteBtn);
            if (panel is not null)
                trailing.Children.Add(panel);
            Grid.SetColumn(trailing, 2);
            grid.Children.Add(trailing);
        }
        else if (panel is not null)
        {
            Grid.SetColumn(panel, 2);
            grid.Children.Add(panel);
        }

        TextBlock? timeBlock = null;
        if (history && timeText.Length > 0)
        {
            timeBlock = new TextBlock
            {
                Text = timeText,
                FontSize = style.TimeFont,
                Foreground = new SolidColorBrush(appearance.TimeInk),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(style.HeadGap, 0, style.HeadGap, 0),
                HorizontalAlignment = HorizontalAlignment.Left,
            };
            Grid.SetColumn(timeBlock, 1);
            timeBlock.TextTrimming = TextTrimming.CharacterEllipsis;
            grid.Children.Add(timeBlock);
        }

        if (name is not null && double.IsFinite(maxWidth))
        {
            double stripeBudget = !history && appearance.Stripe.HasValue ? 11 * style.Zoom : 0;
            double gaps = Math.Max(0, items - 1) * style.HeadGap + style.HeadGap;
            double budget = maxWidth - style.PadX * 2 - stripeBudget - fixedWidth - gaps;
            if (panel is not null)
                budget -= panel.DesiredSize.Width;
            if (history)
            {
                timeBlock?.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                budget -= Math.Min(86, timeBlock?.DesiredSize.Width ?? 0) + (quoteBtn is null ? 0 : 32) + style.HeadGap;
                ToolTipService.SetToolTip(name, name.Text);
            }
            name.MaxWidth = Math.Max(28, budget);
        }

        bool hasContent = items > 0 || panel is not null || timeBlock is not null || quoteBtn is not null;
        return new HeadParts(grid, hasContent, avatarFrame, avatarInitial, name, timeBlock, quoteBtn,
            count, heart, panel, groupBadge, avatarKind, badgeText);
    }

    private static FrameworkElement BuildBody(
        DanmakuMessage message,
        ChipStyle style,
        DanmakuTheme.CardAppearance appearance,
        bool wrap,
        bool history,
        List<Hyperlink> bodyLinks)
    {
        double fontSize = history ? style.CardFont : style.FontSize;
        var inkBrush = new SolidColorBrush(appearance.BodyInk);

        if (message.Links.Count == 0)
        {
            return new TextBlock
            {
                Text = message.Text,
                FontSize = fontSize,
                FontWeight = message.IsModeration ? FontWeights.SemiBold : FontWeights.Normal,
                TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap,
                Foreground = inkBrush,
                IsTextSelectionEnabled = false,
            };
        }

        var linkBrush = new SolidColorBrush(appearance.LinkInk);
        var paragraph = new Paragraph();
        bool linkJustClicked = false;
        int offset = 0;
        foreach (DanmakuLink link in message.Links)
        {
            if (link.Start > offset)
                paragraph.Inlines.Add(new Run { Text = message.Text[offset..link.Start] });

            var hyperlink = new Hyperlink
            {
                UnderlineStyle = UnderlineStyle.Single,
                Foreground = linkBrush,
            };
            hyperlink.Inlines.Add(new Run { Text = message.Text[link.Start..link.End] });
            string capturedUrl = link.Url;
            hyperlink.Click += (_, _) =>
            {
                linkJustClicked = true;
                LaunchUriSafe(capturedUrl, style.Note);
            };
            bodyLinks.Add(hyperlink);
            paragraph.Inlines.Add(hyperlink);
            offset = link.End;
        }
        if (offset < message.Text.Length)
            paragraph.Inlines.Add(new Run { Text = message.Text[offset..] });

        var rich = new RichTextBlock
        {
            FontSize = fontSize,
            FontWeight = message.IsModeration ? FontWeights.SemiBold : FontWeights.Normal,
            TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap,
            Foreground = inkBrush,
            IsTextSelectionEnabled = false,
        };
        rich.Blocks.Add(paragraph);
        rich.Tapped += (_, args) =>
        {
            if (!linkJustClicked)
                return;
            linkJustClicked = false;
            args.Handled = true;
        };
        return rich;
    }

    private static FrameworkElement? BuildAnswerLinksRow(
        DanmakuMessage message,
        ChipStyle style,
        DanmakuTheme.CardAppearance appearance,
        List<AnswerPillHandle> answerPills)
    {
        var items = new List<(string Label, string Url, bool IsPage)>(6);
        var seenUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (message.Page.Length > 0 &&
            DanmakuAnswerLinks.TryResolvePage(message.Page, style.Origin, style.Language,
                out string pageLabel, out string pageUrl) &&
            seenUrls.Add(pageUrl))
        {
            items.Add((pageLabel, pageUrl, IsPage: true));
        }

        foreach (DanmakuCitation citation in message.Citations)
        {
            if (citation.PageKey.Length > 0)
            {
                if (DanmakuAnswerLinks.TryResolvePage(citation.PageKey, style.Origin, style.Language,
                        out string citeLabel, out string citeUrl) &&
                    seenUrls.Add(citeUrl))
                {
                    items.Add((citeLabel, citeUrl, IsPage: true));
                }
            }
            else if (citation.Url.Length > 0 && seenUrls.Add(citation.Url))
            {
                items.Add((citation.Label, citation.Url, IsPage: false));
            }
        }

        if (items.Count == 0)
            return null;

        var container = new StackPanel
        {
            Orientation = Orientation.Vertical,
            Spacing = Math.Round(4 * style.Zoom, 1),
            Margin = new Thickness(0, Math.Round(3 * style.Zoom, 1), 0, 0),
        };

        double font = Math.Round(11 * style.Zoom, 1);
        double glyphFont = Math.Round(10 * style.Zoom, 1);
        double maxLabelWidth = Math.Round(144 * style.Zoom, 1);
        double rowBudget = Math.Round(316 * style.Zoom, 1);
        double spacing = Math.Round(5 * style.Zoom, 1);

        int cursor = 0;
        while (cursor < items.Count)
        {
            var rowPanel = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = spacing,
            };

            double usedWidth = 0;
            int countInRow = 0;
            while (cursor < items.Count && countInRow < 3)
            {
                (string label, string url, bool isPage) = items[cursor];
                double estimatedWidth = EstimateAnswerButtonWidth(label, font, maxLabelWidth, style.Zoom);
                double nextWidth = usedWidth + (countInRow > 0 ? spacing : 0) + estimatedWidth;
                if (countInRow > 0 && nextWidth > rowBudget)
                    break;

                var labelBlock = new TextBlock
                {
                    Text = label,
                    FontSize = font,
                    FontWeight = isPage ? FontWeights.SemiBold : FontWeights.Medium,
                    TextWrapping = TextWrapping.NoWrap,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    MaxWidth = maxLabelWidth,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                var glyphBlock = new TextBlock
                {
                    Text = "↗",
                    FontSize = glyphFont,
                    FontWeight = FontWeights.SemiBold,
                    Opacity = 0.85,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                var content = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = Math.Round(4 * style.Zoom, 1),
                    VerticalAlignment = VerticalAlignment.Center,
                    Children = { labelBlock, glyphBlock },
                };
                var button = new Button
                {
                    Content = content,
                    Padding = new Thickness(Math.Round(8 * style.Zoom, 1), Math.Round(3 * style.Zoom, 1),
                        Math.Round(7 * style.Zoom, 1), Math.Round(3 * style.Zoom, 1)),
                    MinWidth = 0,
                    MinHeight = 0,
                    BorderThickness = new Thickness(1),
                    VerticalAlignment = VerticalAlignment.Center,
                    IsTabStop = true,
                };
                StyleAnswerButton(button, labelBlock, glyphBlock, isPage, style.Theme, appearance, style.Zoom);
                ToolTipService.SetToolTip(button, url);
                AutomationProperties.SetName(button, label);
                AutomationProperties.SetHelpText(button, url);

                string capturedUrl = url;
                button.Tapped += (_, args) => args.Handled = true;
                button.Click += (_, _) => LaunchUriSafe(capturedUrl, style.Note);

                answerPills.Add(new AnswerPillHandle(button, labelBlock, glyphBlock, isPage));
                rowPanel.Children.Add(button);

                usedWidth = nextWidth;
                countInRow++;
                cursor++;
            }
            container.Children.Add(rowPanel);
        }

        return container;
    }

    private static double EstimateAnswerButtonWidth(string label, double fontSize, double maxLabelWidth, double zoom)
    {
        double textWidth = 0;
        foreach (char c in label)
            textWidth += c > 0x7F ? fontSize * 1.02 : fontSize * 0.62;
        double clampedText = Math.Min(textWidth, maxLabelWidth);
        return clampedText + Math.Round(30 * zoom, 1);
    }

    private static void StyleAnswerButton(
        Button button,
        TextBlock label,
        TextBlock glyph,
        bool isPage,
        DanmakuTheme theme,
        DanmakuTheme.CardAppearance appearance,
        double zoom)
    {
        Color bg = isPage || appearance.IsHighContrast
            ? appearance.AnswerPillBackground
            : DanmakuTheme.Mix(appearance.Background, appearance.AnswerPillBackground, 0.58);
        Color border = isPage || appearance.IsHighContrast
            ? appearance.AnswerPillBorder
            : DanmakuTheme.Mix(appearance.Border, appearance.AnswerPillBorder, 0.65);
        Color ink = appearance.AnswerPillInk;

        Color hoverBg = appearance.IsHighContrast
            ? theme.AccentColor
            : DanmakuTheme.Mix(bg, ink, appearance.IsDark ? 0.16 : 0.12);
        Color pressedBg = appearance.IsHighContrast
            ? theme.AccentColor
            : DanmakuTheme.Mix(bg, ink, appearance.IsDark ? 0.26 : 0.20);
        Color hoverBorder = appearance.IsHighContrast
            ? theme.AccentColor
            : DanmakuTheme.Mix(border, ink, 0.45);
        Color pressedBorder = appearance.IsHighContrast
            ? theme.AccentColor
            : ink;
        Color hoverInk = appearance.IsHighContrast ? theme.AccentLabelColor : ink;

        button.Background = new SolidColorBrush(bg);
        button.BorderBrush = new SolidColorBrush(border);
        button.Foreground = new SolidColorBrush(ink);
        button.CornerRadius = theme.SmallRadius(zoom);
        button.FocusVisualPrimaryBrush = theme.FocusBrush;
        button.FocusVisualSecondaryBrush = theme.FocusHaloBrush;

        button.Resources["ButtonBackgroundPointerOver"] = new SolidColorBrush(hoverBg);
        button.Resources["ButtonBackgroundPressed"] = new SolidColorBrush(pressedBg);
        button.Resources["ButtonBorderBrushPointerOver"] = new SolidColorBrush(hoverBorder);
        button.Resources["ButtonBorderBrushPressed"] = new SolidColorBrush(pressedBorder);
        button.Resources["ButtonForegroundPointerOver"] = new SolidColorBrush(hoverInk);
        button.Resources["ButtonForegroundPressed"] = new SolidColorBrush(hoverInk);

        var inkBrush = new SolidColorBrush(ink);
        label.Foreground = inkBrush;
        glyph.Foreground = inkBrush;
    }

    private static void LaunchUriSafe(string url, Action<string>? note)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            return;

        _ = LaunchAsync(uri, note);

        static async Task LaunchAsync(Uri target, Action<string>? log)
        {
            try
            {
                await Windows.System.Launcher.LaunchUriAsync(target);
            }
            catch (Exception error) when (error is InvalidOperationException or ArgumentException
                                              or System.Runtime.InteropServices.COMException)
            {
                log?.Invoke($"打开链接失败：{error.GetType().Name}");
            }
        }
    }

    private static (Grid Frame, TextBlock Initial, string Kind) BuildAvatar(
        DanmakuMessage message, string display, ChipStyle style, DanmakuTheme.CardAppearance appearance)
    {
        var initial = new TextBlock
        {
            Text = InitialOf(display),
            FontSize = style.AvatarFont,
            FontWeight = FontWeights.Bold,
            Foreground = new SolidColorBrush(appearance.AvatarInk),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var grid = new Grid
        {
            Width = style.Avatar,
            Height = style.Avatar,
            Background = new SolidColorBrush(appearance.AvatarBackground),
            CornerRadius = style.SquareCorners ? new CornerRadius(0) : new CornerRadius(style.Avatar / 2),
            VerticalAlignment = VerticalAlignment.Center,
        };
        grid.Children.Add(initial);

        ImageSource? source = ResolveAvatarSource(style.Origin, message.IsAi,
            message.Member ? message.Avatar : string.Empty, style.Note);
        if (source is null)
            return (grid, initial, $"首字「{InitialOf(display)}」");

        var image = new Image
        {
            Stretch = Stretch.UniformToFill,
            Visibility = Visibility.Collapsed,
        };
        image.ImageOpened += (_, _) => image.Visibility = Visibility.Visible;
        image.ImageFailed += (_, _) => image.Visibility = Visibility.Collapsed;
        image.Source = source;
        if (source is BitmapImage { PixelWidth: > 0 })
            image.Visibility = Visibility.Visible;
        grid.Children.Add(image);
        return (grid, initial, message.IsAi ? "AI 图（首字兜底）" : "成员图（首字兜底）");
    }

    internal static ImageSource? ResolveAvatarSource(string origin, bool isAi, string avatarHash,
        Action<string>? note = null)
    {
        if (isAi)
            return AiAvatarSource(origin, note);
        if (avatarHash.Length != 32 || !DanmakuMessage.IsLowerHex(avatarHash, 32))
            return null;
        return MemberAvatarSource(origin, avatarHash, note);
    }

    private static bool TryParseSafeHttpOrigin(string originText, out Uri? origin)
    {
        origin = null;
        if (originText.Length == 0 || !Uri.TryCreate(originText, UriKind.Absolute, out Uri? parsed))
            return false;
        if (parsed.Scheme != Uri.UriSchemeHttps && parsed.Scheme != Uri.UriSchemeHttp)
            return false;
        if (!string.IsNullOrEmpty(parsed.UserInfo))
            return false;
        origin = parsed;
        return true;
    }

    private static ImageSource? AiAvatarSource(string originText, Action<string>? note)
    {
        if (!TryParseSafeHttpOrigin(originText, out Uri? origin) || origin is null)
            return null;
        string normalizedOrigin = origin.GetLeftPart(UriPartial.Authority);
        if (!string.Equals(_aiAvatarOrigin, normalizedOrigin, StringComparison.OrdinalIgnoreCase))
        {
            _aiAvatar = null;
            _aiAvatarOrigin = normalizedOrigin;
            _aiAvatarRetryAfter = 0;
        }
        if (Environment.TickCount64 < _aiAvatarRetryAfter)
            return null;
        if (_aiAvatar is not null)
            return _aiAvatar;

        try
        {
            var bitmap = new BitmapImage
            {
                UriSource = new Uri(origin, AiAvatarPath),
                DecodePixelWidth = 36,
            };
            string capturedOrigin = normalizedOrigin;
            bitmap.ImageFailed += (_, _) =>
            {
                if (string.Equals(_aiAvatarOrigin, capturedOrigin, StringComparison.OrdinalIgnoreCase))
                {
                    _aiAvatar = null;
                    _aiAvatarRetryAfter = Environment.TickCount64 + AvatarFailureCooldownMs;
                }
            };
            _aiAvatar = bitmap;
            return bitmap;
        }
        catch (Exception error) when (error is UriFormatException or ArgumentException)
        {
            _aiAvatarRetryAfter = Environment.TickCount64 + AvatarFailureCooldownMs;
            note?.Invoke($"AI 头像：地址不成立（{error.GetType().Name}），保留首字兜底");
            return null;
        }
    }

    private static ImageSource? MemberAvatarSource(string originText, string avatarHash, Action<string>? note)
    {
        if (!TryParseSafeHttpOrigin(originText, out Uri? origin) || origin is null)
            return null;
        string key = $"{origin.GetLeftPart(UriPartial.Authority)}|{avatarHash}";
        if (FailedMemberAvatars.TryGetValue(key, out long retryAfter))
        {
            if (Environment.TickCount64 < retryAfter)
                return null;
            FailedMemberAvatars.Remove(key);
        }
        if (MemberAvatarCache.TryGetValue(key, out BitmapImage? cached))
            return cached;

        try
        {
            var bitmap = new BitmapImage
            {
                UriSource = new Uri(origin, $"/api/danmaku/avatar/{avatarHash}.png"),
                DecodePixelWidth = 36,
            };
            string capturedKey = key;
            bitmap.ImageFailed += (_, _) =>
            {
                if (FailedMemberAvatars.Count >= MemberAvatarCacheLimit * 2)
                    FailedMemberAvatars.Clear();
                FailedMemberAvatars[capturedKey] = Environment.TickCount64 + AvatarFailureCooldownMs;
                MemberAvatarCache.Remove(capturedKey);
            };
            if (MemberAvatarCache.Count >= MemberAvatarCacheLimit && MemberAvatarOrder.Count > 0)
            {
                while (MemberAvatarOrder.Count > 0 && MemberAvatarCache.Count >= MemberAvatarCacheLimit)
                    MemberAvatarCache.Remove(MemberAvatarOrder.Dequeue());
            }
            MemberAvatarCache[key] = bitmap;
            MemberAvatarOrder.Enqueue(key);
            return bitmap;
        }
        catch (Exception error) when (error is UriFormatException or ArgumentException)
        {
            note?.Invoke($"成员头像：地址不成立（{error.GetType().Name}），保留首字兜底");
            return null;
        }
    }

    private static IEnumerable<BadgeSpec> ResolveBadges(DanmakuMessage message)
    {
        if (message.IsAi)
        {
            yield return Find("ai")!;
            yield break;
        }

        foreach (string key in message.VisibleRankTags)
        {
            if (DanmakuMessage.IsRankTagId(key))
                yield return Find(key) ?? new BadgeSpec(key, key, default, default, []);
        }
    }

    private static BadgeSpec? Find(string key)
    {
        foreach (BadgeSpec spec in Badges)
        {
            if (string.Equals(spec.Key, key, StringComparison.Ordinal))
                return spec;
        }
        return null;
    }

    private static FrameworkElement? BuildBadge(BadgeSpec spec, ChipStyle style, DanmakuPalette palette, bool followColor,
        string? sponsorColorId)
    {
        // 标签字号比昵称小一档，内边距和行高由宿主按字号调整。
        double badgeFont = Math.Round(0.84 * style.HeadFont, 1);
        // 宿主有真的那枚就借来用：同一套金属薄膜动效、同一个圆角与高对比度策略，
        // 自绘的那份是静帧，弹幕里的标签会「不动」，所以只在宿主没给时才退回自绘。
        if (style.Badges?.Create(spec.Key, sponsorColorId, badgeFont) is { } hostBadge)
        {
            hostBadge.VerticalAlignment = VerticalAlignment.Center;
            return hostBadge;
        }

        if (spec.Stops.Count == 0) return null; // A future tag must have a validated host definition.
        double font = badgeFont;
        Brush background;
        Color borderColor;
        Color inkColor;

        if (followColor)
        {
            background = new SolidColorBrush(Color.FromArgb(245, palette.Surface.R, palette.Surface.G, palette.Surface.B));
            borderColor = palette.Border;
            inkColor = palette.Ink;
        }
        else
        {
            var brush = new LinearGradientBrush
            {
                StartPoint = new Point(0, 0),
                EndPoint = new Point(1, 0.2),
            };
            foreach ((double offset, uint rgb) in spec.Stops)
            {
                brush.GradientStops.Add(new GradientStop
                {
                    Offset = offset,
                    Color = Color.FromArgb(255, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb),
                });
            }
            background = brush;
            borderColor = spec.Border;
            inkColor = spec.Ink;
        }

        return new Border
        {
            Background = background,
            BorderBrush = new SolidColorBrush(borderColor),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(3), // 与宿主身份徽章一致，换肤时保持不变。
            Padding = new Thickness(Math.Round(4 * style.Zoom, 1), Math.Round(1 * style.Zoom, 1),
                Math.Round(4 * style.Zoom, 1), Math.Round(1 * style.Zoom, 1)),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = spec.Label,
                FontSize = font,
                FontWeight = FontWeights.Bold,
                Foreground = new SolidColorBrush(inkColor),
                TextWrapping = TextWrapping.NoWrap,
            },
        };
    }

    private static (Border Pill, TextBlock Label) BuildGroupTagBadge(int groupTag, Color rawColor, ChipStyle style)
    {
        (Color bg, Color border, Color ink) = style.Theme.ResolveGroupTag(rawColor);
        double font = Math.Round(0.84 * style.HeadFont, 1);
        var label = new TextBlock
        {
            Text = DanmakuLocale.GroupBadge(style.Language, groupTag),
            FontSize = font,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(ink),
            TextWrapping = TextWrapping.NoWrap,
        };
        var pill = new Border
        {
            Background = new SolidColorBrush(bg),
            BorderBrush = new SolidColorBrush(border),
            BorderThickness = new Thickness(1),
            CornerRadius = style.Theme.SmallRadius(style.Zoom),
            Padding = new Thickness(Math.Round(4.5 * style.Zoom, 1), Math.Round(1 * style.Zoom, 1),
                Math.Round(4.5 * style.Zoom, 1), Math.Round(1 * style.Zoom, 1)),
            VerticalAlignment = VerticalAlignment.Center,
            Child = label,
        };
        return (pill, label);
    }

    private static (FrameworkElement Panel, TextBlock Count, TextBlock Heart) BuildLike(
        ChipStyle style, DanmakuTheme.CardAppearance appearance)
    {
        var idleBrush = new SolidColorBrush(appearance.LikeIdle);
        var heart = new TextBlock
        {
            Text = "♥",
            FontSize = style.HeartFont,
            FontFamily = new FontFamily("Segoe UI Symbol, Segoe UI"),
            Foreground = idleBrush,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var count = new TextBlock
        {
            Text = "0",
            FontSize = style.LikeFont,
            MinWidth = style.LikeFont * 1.4,
            Foreground = idleBrush,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var panel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = Math.Round(2.5 * style.Zoom, 1),
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right,
            Opacity = 0.68,
        };
        panel.Children.Add(heart);
        panel.Children.Add(count);
        return (panel, count, heart);
    }

    private static (Border Box, TextBlock Label) BuildQuote(
        string text, ChipStyle style, DanmakuTheme.CardAppearance appearance)
    {
        var label = new TextBlock
        {
            Text = text,
            FontSize = style.QuoteFont,
            FontWeight = FontWeights.Normal,
            Foreground = new SolidColorBrush(appearance.QuoteInk),
            TextWrapping = TextWrapping.NoWrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        var box = new Border
        {
            Background = new SolidColorBrush(appearance.QuoteBackground),
            BorderBrush = new SolidColorBrush(appearance.QuoteBorder),
            BorderThickness = new Thickness(style.QuoteRule, 0, 0, 0),
            CornerRadius = style.SquareCorners
                ? new CornerRadius(0)
                : new CornerRadius(0, Math.Round(4 * style.Zoom, 1), Math.Round(4 * style.Zoom, 1), 0),
            Padding = new Thickness(Math.Round(7 * style.Zoom, 1), Math.Round(3 * style.Zoom, 1),
                Math.Round(6 * style.Zoom, 1), Math.Round(3 * style.Zoom, 1)),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Child = label,
        };
        return (box, label);
    }

    /// <summary>
    /// 气泡内的「思考中」状态药丸：紧凑短阶段名 + 鲸尾动效，支持深浅主题与圆角/方角同步。
    /// 圆角按实际高度折半（不是写死的大数），WinUI 不会把长条拉成极端椭圆。
    /// </summary>
    internal sealed class ThinkingBadge
    {
        private const double FadeMs = 180;

        private readonly Border _row;
        private readonly TextBlock _label;
        private readonly DanmakuWhaleAnimation.WhalePlayer _whale;
        private readonly DanmakuTheme _theme;
        private readonly double _zoom;
        private string _phase = "thinking";
        private long _collapseAt;

        internal ThinkingBadge(ChipStyle style, DanmakuTheme.CardAppearance appearance)
        {
            double zoom = style.Zoom;
            _theme = style.Theme;
            _zoom = zoom;
            _whale = new DanmakuWhaleAnimation.WhalePlayer(
                Math.Round(18 * zoom, 1), Math.Round(14.4 * zoom, 1));
            _whale.SetInk(appearance.ThinkingInk);
            _label = new TextBlock
            {
                Text = DanmakuActivity.PhaseLabel("thinking", style.Language),
                FontSize = Math.Round(10.5 * zoom, 1),
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(appearance.ThinkingInk),
                TextWrapping = TextWrapping.NoWrap,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
            };
            _row = new Border
            {
                Background = new SolidColorBrush(appearance.ThinkingBackground),
                BorderBrush = new SolidColorBrush(appearance.ThinkingBorder),
                BorderThickness = new Thickness(1),
                CornerRadius = style.Theme.PillRadius(20 * zoom),
                Padding = new Thickness(Math.Round(6 * zoom, 1), Math.Round(2 * zoom, 1),
                    Math.Round(8 * zoom, 1), Math.Round(2 * zoom, 1)),
                HorizontalAlignment = HorizontalAlignment.Left,
                Visibility = Visibility.Collapsed,
                Child = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = Math.Round(4 * zoom, 1),
                    VerticalAlignment = VerticalAlignment.Center,
                    Children = { _whale.Root, _label },
                },
            };
            // 高度由字号决定（10.5z / 行高 / 上下 2z 内边距），量到实际值后折半才是真胶囊。
            _row.SizeChanged += (_, _) => UpdateCornerRadius();
            _row.Loaded += (_, _) =>
            {
                UpdateCornerRadius();
                if (_row.Visibility == Visibility.Visible)
                    _whale.Start();
            };
        }

        internal FrameworkElement Root => _row;
        internal bool CanCollapse => _collapseAt > 0 && Environment.TickCount64 >= _collapseAt;
        internal string Text => _label.Text;

        internal void ApplyTheme(DanmakuTheme.CardAppearance appearance, bool squareCorners)
        {
            _ = squareCorners; // 方角/圆角由 PillRadius 现读 DanmakuTheme.SquareCorners，这里不必再存一份。
            _row.Background = new SolidColorBrush(appearance.ThinkingBackground);
            _row.BorderBrush = new SolidColorBrush(appearance.ThinkingBorder);
            _label.Foreground = new SolidColorBrush(appearance.ThinkingInk);
            _whale.SetInk(appearance.ThinkingInk);
            UpdateCornerRadius();
        }

        private void UpdateCornerRadius()
        {
            // 高度 = 字号 10.5z + 行高 + 上下 2z 内边距 + 1px 边框，量到实际值后折半才是真胶囊。
            double height = _row.ActualHeight > 0 ? _row.ActualHeight : 20 * _zoom;
            CornerRadius radius = _theme.PillRadius(height);
            if (Math.Abs(_row.CornerRadius.TopLeft - radius.TopLeft) > 0.05)
                _row.CornerRadius = radius;
        }

        internal void Show(string text, int level = 1, double? tps = null, double? cps = null, string? phase = null)
        {
            if (text.Length > 0 && !string.Equals(_label.Text, text, StringComparison.Ordinal))
                _label.Text = text;
            if (!string.IsNullOrWhiteSpace(phase))
                _phase = DanmakuActivity.Normalize(phase);

            bool wasFadingOut = _collapseAt > 0;
            _collapseAt = 0;
            _whale.SetSpeed(level, tps, cps, _phase);

            if (_row.Visibility == Visibility.Visible)
            {
                if (wasFadingOut)
                    RestoreVisibleOpacity();
                _whale.Start();
                return;
            }

            _row.Visibility = Visibility.Visible;
            if (DanmakuWhaleAnimation.MotionEnabled && DanmakuWhaleAnimation.SystemAnimationsEnabled)
                Animate(incoming: true);
            else
                RestoreVisibleOpacity();
            _whale.Start();
        }

        private void RestoreVisibleOpacity()
        {
            _row.Opacity = 1;
            try
            {
                Visual visual = ElementCompositionPreview.GetElementVisual(_row);
                visual.StopAnimation("Opacity");
                visual.Opacity = 1f;
            }
            catch (Exception error) when (error is InvalidOperationException or ArgumentException)
            {
                _ = error;
            }
        }

        internal void Hide()
        {
            _whale.Stop();
            if (_row.Visibility != Visibility.Visible)
                return;
            Animate(incoming: false);
            _collapseAt = Environment.TickCount64 + (long)FadeMs + 20;
        }

        internal void Collapse()
        {
            _whale.Stop();
            _collapseAt = 0;
            _row.Visibility = Visibility.Collapsed;
            _row.Opacity = 1;
            try
            {
                ElementCompositionPreview.SetIsTranslationEnabled(_row, true);
                Visual visual = ElementCompositionPreview.GetElementVisual(_row);
                visual.StopAnimation("Opacity");
                visual.StopAnimation("Translation");
                visual.Properties.InsertVector3("Translation", Vector3.Zero);
            }
            catch (Exception error) when (error is InvalidOperationException or ArgumentException)
            {
                _ = error;
            }
        }

        private void Animate(bool incoming)
        {
            try
            {
                ElementCompositionPreview.SetIsTranslationEnabled(_row, true);
                Visual visual = ElementCompositionPreview.GetElementVisual(_row);
                Compositor compositor = visual.Compositor;

                var fade = compositor.CreateScalarKeyFrameAnimation();
                fade.InsertKeyFrame(0f, incoming ? 0f : 1f);
                fade.InsertKeyFrame(1f, incoming ? 1f : 0f);
                fade.Duration = TimeSpan.FromMilliseconds(FadeMs);
                visual.StartAnimation("Opacity", fade);

                if (incoming)
                {
                    var slide = compositor.CreateVector3KeyFrameAnimation();
                    slide.InsertKeyFrame(0f, new Vector3(0f, 3f, 0f));
                    slide.InsertKeyFrame(1f, Vector3.Zero);
                    slide.Duration = TimeSpan.FromMilliseconds(FadeMs);
                    visual.StartAnimation("Translation", slide);
                }
            }
            catch (Exception error) when (error is InvalidOperationException or ArgumentException)
            {
                _row.Opacity = incoming ? 1 : 0;
            }
        }

        private void StartWhale()
        {
            _whale.Start();
        }

        private void StopWhale()
        {
            _whale.Stop();
        }
    }

    private static string FormatTime(string createdAt, bool compact)
    {
        if (!DateTimeOffset.TryParse(createdAt, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind,
                out DateTimeOffset when))
            return string.Empty;
        return when.ToOffset(TimeSpan.FromHours(8)).ToString(compact ? "HH:mm" : "MM-dd HH:mm", CultureInfo.InvariantCulture);
    }
}
