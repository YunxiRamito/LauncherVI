using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using LauncherVI.Plugins;
using Microsoft.UI.Composition;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace LauncherV.Danmaku;

/// <summary>
/// 原生 WinUI 弹幕渲染层：
/// <list type="bullet">
/// <item><c>feed</c>（默认，兼容旧值 <c>up</c>）：WinUI 右侧单列纵向消息流，对齐主页右下角控制面板宽度，
///       新消息从底部平滑推入、旧消息顺次上移并按停留时长柔和淡出，结构上彻底避免重叠与无限重放，
///       悬停卡片时暂停淡出计时方便点赞与引用；</item>
/// <item><c>scroll</c>：横向滚动（保留给偏好传统弹幕的玩家，严格按轨道空闲时间排布，不重叠）；</item>
/// <item><c>still</c>：单条静显（减少动态，一次只显示一条 WinUI 卡片）。</item>
/// </list>
/// </summary>
internal sealed class DanmakuCanvas : IDisposable
{
    private const double FeedSpacing = 6;
    private const double FadeOutMs = 1200;
    private const double StillVisibleMs = 8000;
    private const double SparkMs = 730;
    private const double LikeGraceMs = 1200;
    private const double ThinkingTimeoutSeconds = 125;
    private const double ThinkingTurnCapSeconds = 180;

    private const double HorizontalGap = 36;
    private const double LaneGap = 8;
    private const double TopPadding = 10;

    private const int MaxOnScreenScrolling = 36;
    private const int PendingLimit = 8;
    private const int SeenLimit = 240;
    private const int DisplayedDedupLimit = 512;
    private const int ArchiveLimit = 120;
    private const double PreviewIdleSeconds = 10.0;

    private static readonly TimeSpan SweepInterval = TimeSpan.FromMilliseconds(250);

    internal const string MotionSettingKey = "motion";
    internal const string EffectsSettingKey = "effects";
    internal const string AvatarSettingKey = "showAvatars";
    internal const string BadgeSettingKey = "showBadges";
    internal const string LikesSettingKey = "showLikes";

    private readonly IOverlayContext _context;
    private readonly DanmakuSettings _settings;
    internal double CardOpacity => _settings.Opacity;
    private readonly DanmakuTheme _theme;

    /// <summary>宿主的身份标签工厂（主界面那枚带金属薄膜动效的），没给就退回自绘。</summary>
    private readonly IRankBadgeService? _rankBadges;
    private readonly DispatcherQueue? _dispatcher;
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    /// <summary>画布根（无 Background，空白处点击完全穿透到启动器主页）。</summary>
    private readonly Canvas _root = new();

    /// <summary>横向滚动模式专用层。</summary>
    private readonly Canvas _scrollLayer = new();

    /// <summary>WinUI 纵向消息流容器（跟随输入框的内侧边缘）。</summary>
    private readonly Grid _feedHost = new();
    private readonly StackPanel _feedStack = new()
    {
        Orientation = Orientation.Vertical,
        Spacing = FeedSpacing,
        VerticalAlignment = VerticalAlignment.Bottom,
        HorizontalAlignment = HorizontalAlignment.Right,
    };

    /// <summary>外侧滚轮预览时的轻量状态胶囊（仅预览时显示，点击或滚回底部即退出预览）。</summary>
    private readonly Button _previewPill = new()
    {
        Visibility = Visibility.Collapsed,
        HorizontalAlignment = HorizontalAlignment.Right,
        VerticalAlignment = VerticalAlignment.Bottom,
        Padding = new Thickness(8, 2, 8, 2),
        MinHeight = 22,
        MinWidth = 0,
        FontSize = 11,
        BorderThickness = new Thickness(1),
        Margin = new Thickness(0, 0, 0, 2),
    };

    /// <summary>点赞飘心层（压在卡片之上，不拦截鼠标）。</summary>
    private readonly Canvas _sparks = new() { IsHitTestVisible = false };

    private readonly List<FeedEntry> _feedItems = [];
    private readonly List<DanmakuMessage> _archive = [];
    private readonly HashSet<string> _archiveIds = new(StringComparer.Ordinal);
    private readonly List<ScrollFlight> _riding = [];
    private readonly List<(FrameworkElement Element, double RemoveAt)> _sparkList = [];

    private readonly Dictionary<string, (string Nickname, string Text)> _seen = new(StringComparer.Ordinal);
    private readonly Queue<string> _seenOrder = new();
    private readonly HashSet<string> _displayedIds = new(StringComparer.Ordinal);
    private readonly Queue<string> _displayedOrder = new();

    private readonly Dictionary<string, ThinkingEntry> _thinking = new(StringComparer.Ordinal);
    private readonly List<DanmakuChip.ThinkingBadge> _thinkingBadges = [];
    private double _thinkingPaintAt;

    private sealed record ThinkingEntry(
        string Phase,
        string Text,
        int Level,
        double? Tps,
        double? Cps,
        DanmakuSpeedGauge Gauge,
        double StartedAt,
        double UpdatedAt,
        long TurnStartedAt = 0,
        long PhaseStartedAt = 0,
        bool HasServerActivity = false);

    private readonly List<double> _laneFreeAt = [];
    private readonly List<DanmakuMessage> _pending = [];
    private readonly Queue<DanmakuMessage> _seedQueue = new();

    private DispatcherQueueTimer? _sweep;
    private TypedEventHandler<DispatcherQueueTimer, object>? _sweepTick;
    private DispatcherQueueTimer? _seedTimer;
    private TypedEventHandler<DispatcherQueueTimer, object>? _seedTick;

    private double _width;
    private double _height;
    private Rect _band;
    private double _lastSweepAt;

    private bool _paused;
    private bool _disposed;
    private int _hoveredFeedCount;
    private bool _contextMenuOpen;
    private bool _previewActive;
    private int _previewOffset;
    private double _previewUntil;

    private int _rendered;
    private int _dropped;
    private int _peakOnScreen;

    private MotionMode _motion = MotionMode.Feed;
    internal bool IsScrolling => _motion == MotionMode.Scroll;
    private bool _effects = true;
    private bool _showAvatars = true;
    private bool _showBadges = true;
    private bool _showLikes = true;

    private enum MotionMode
    {
        Feed,
        Scroll,
        Still,
    }

    private sealed class FeedEntry
    {
        internal required FrameworkElement Element { get; init; }
        internal required DanmakuMessage Message { get; init; }
        internal required DanmakuChip.ChipVisual Visual { get; init; }
        internal double Height { get; set; }
        internal double ExpiresAt { get; set; }
        internal bool Exiting { get; set; }
        internal double RemoveAt { get; set; }
        internal bool IsHovered { get; set; }
    }

    private sealed record ScrollFlight(
        FrameworkElement Element,
        DanmakuMessage Message,
        DanmakuChip.ChipVisual Visual,
        double Left,
        double Top,
        double OffsetX,
        double Dx,
        double StartAt,
        double Duration,
        double Width,
        double Height)
    {
        internal double FinishAt => StartAt + Duration;

        internal double ProgressAt(double now) =>
            Duration <= 0 ? 1 : Math.Clamp((now - StartAt) / Duration, 0, 1);

        internal Rect RectAt(double now)
        {
            double progress = ProgressAt(now);
            return new Rect(Left + OffsetX + Dx * progress, Top, Width, Height);
        }
    }

    internal DanmakuCanvas(IOverlayContext context, DanmakuSettings settings, DanmakuTheme theme,
        IRankBadgeService? rankBadges = null)
    {
        _context = context;
        _rankBadges = rankBadges;
        _settings = settings;
        _theme = theme;
        _dispatcher = DispatcherQueue.GetForCurrentThread();

        _width = Math.Max(0, context.Width);
        _height = Math.Max(0, context.Height);
        _band = new Rect(0, 0, _width, _height);
        _root.Width = _width;
        _root.Height = _height;

        _feedHost.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        _feedHost.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid.SetRow(_feedStack, 0);
        Grid.SetRow(_previewPill, 1);
        _feedHost.Children.Add(_feedStack);
        _feedHost.Children.Add(_previewPill);
        _feedHost.PointerWheelChanged += OnFeedPointerWheelChanged;
        _previewPill.Click += (_, _) =>
        {
            if (_previewActive)
            {
                _context.PlaySound("back");
                ExitPreview(restoreLiveDwell: true);
            }
        };
        StylePreviewPill();

        _root.Children.Add(_scrollLayer);
        _root.Children.Add(_feedHost);
        _root.Children.Add(_sparks);
        Canvas.SetZIndex(_scrollLayer, 0);
        Canvas.SetZIndex(_feedHost, 1);
        Canvas.SetZIndex(_sparks, 100);

        ReadMotionSettings();
        SyncLayerVisibility();
        LayoutFeedHost();
        RebuildLanes();

        if (_dispatcher is not null)
        {
            _sweepTick = (_, _) => Sweep();
            _sweep = _dispatcher.CreateTimer();
            _sweep.Interval = SweepInterval;
            _sweep.IsRepeating = true;
            _sweep.Tick += _sweepTick;
            _sweep.Start();
        }

        _context.Log.Info($"WinUI 弹幕层就绪：{DescribeMotion()} · 动效 {(_effects ? "开" : "关")} · " +
                          $"头像 {(_showAvatars ? "开" : "关")} · 徽章 {(_showBadges ? "开" : "关")} · 点赞 {(_showLikes ? "开" : "关")}");
    }

    internal FrameworkElement Root => _root;

    internal event EventHandler<DanmakuMessage>? BubbleTapped;
    internal event EventHandler<DanmakuMessage>? QuoteRequested;

    /// <summary>
    /// 玩家在在屏卡片上选了「管理封禁…」。外壳接住它再去开统一的禁言时长弹窗
    /// （画布不认识网络，也不该认识）。
    /// </summary>
    internal event EventHandler<DanmakuMessage>? ModerationRequested;

    /// <summary>
    /// 当前账号有没有弹幕管理权限。为假时右键菜单里<b>不出现</b>「管理封禁…」——
    /// 普通玩家完全看不到这个入口。由浮层在能力变化时写入。
    /// </summary>
    internal bool CanModerate { get; set; }

    internal IReadOnlyDictionary<string, DanmakuReceipt>? Receipts { get; set; }

    internal void RefreshReceipt(DanmakuReceipt? receipt)
    {
        if (_disposed) return;
        foreach (var entry in _feedItems)
            if (entry.Message.MentionAll && (receipt is null || entry.Message.Id == receipt.Value.MessageId))
                entry.Visual.UpdateReceipt(receipt, _context.Language);
        foreach (var entry in _riding)
            if (entry.Message.MentionAll && (receipt is null || entry.Message.Id == receipt.Value.MessageId))
                entry.Visual.UpdateReceipt(receipt, _context.Language);
    }

    /// <summary>同步滚动轨道或账号上方的卡片列，展开输入栏时保留现有卡片。</summary>
    internal void UpdateViewport(double width, double height, Rect band)
    {
        if (_disposed)
            return;

        double prevBandHeight = _band.Height;
        _width = Math.Max(0, width);
        _height = Math.Max(0, height);
        _band = band;

        _root.Width = _width;
        _root.Height = _height;
        LayoutFeedHost();

        if (_motion == MotionMode.Scroll && Math.Abs(prevBandHeight - _band.Height) > 12)
            RebuildLanes();

        // 尺寸刚就位时把暂存的开场实时弹幕与初始种子补上。
        if (_width > 0 && _height > 0 && _band.Height >= 48)
        {
            if (_pending.Count > 0)
            {
                DanmakuMessage[] queued = _pending.ToArray();
                _pending.Clear();
                foreach (DanmakuMessage message in queued)
                    TryAdd(message, isLive: true);
            }
            if (_seedQueue.Count > 0 && !_paused)
                PumpSeedQueue();
        }
    }

    /// <summary>原地同步启动器深浅主题、主题色与圆角/方角到全部在屏卡片，不清屏不重放。</summary>
    internal void ApplyTheme()
    {
        if (_disposed)
            return;

        foreach (FeedEntry entry in _feedItems)
            entry.Visual.ApplyTheme(_theme, _settings.Opacity);
        foreach (ScrollFlight flight in _riding)
            flight.Visual.ApplyTheme(_theme, _settings.Opacity);
        StylePreviewPill();
    }

    /// <summary>后台或 UI 线程投递一条实时弹幕（严格按 ID 去重，防止重连或本地回显重复显示）。</summary>
    internal void Submit(DanmakuMessage message)
    {
        if (_disposed)
            return;

        void Execute()
        {
            if (_disposed)
                return;
            try
            {
                NoteSeen(message);
                RecordArchive(message);
                if (message.IsAiReply && message.ReplyTo.Length > 0 && _thinking.ContainsKey(message.ReplyTo))
                {
                    _context.Log.Info($"思考中：{message.ReplyTo} 收到回复 → 结束");
                    SetThinking(message.ReplyTo, false);
                }

                if (message.Id.Length > 0 && !TryMarkDisplayed(message.Id))
                    return;

                if (_previewActive && _motion == MotionMode.Feed)
                {
                    // 预览历史时来了新弹幕：保持当前阅读位置不跳动，只累加回溯计数。
                    _previewOffset = Math.Min(Math.Max(0, _archive.Count - 1), _previewOffset + 1);
                    UpdatePreviewPillText();
                    return;
                }

                TryAdd(message, isLive: true);
            }
            catch (Exception error)
            {
                _context.Log.Error("弹幕绘制失败", error);
            }
        }

        if (_dispatcher is null || _dispatcher.HasThreadAccess)
        {
            Execute();
            return;
        }

        if (!_dispatcher.TryEnqueue(Execute))
            Interlocked.Increment(ref _dropped);
    }

    /// <summary>
    /// 仅在启动 / 首次加载时静默填充少量最近消息（不做循环轮播，已展示的 ID 永不重复回放）。
    /// </summary>
    internal void SeedInitial(IReadOnlyList<DanmakuMessage> messages, int maxItems = 4)
    {
        if (_disposed || messages.Count == 0)
            return;

        if (_dispatcher is not null && !_dispatcher.HasThreadAccess)
        {
            _dispatcher.TryEnqueue(() => SeedInitial(messages, maxItems));
            return;
        }

        // 先把整批记入 _seen 供引用行解析（messages 新的在前，倒序为旧 → 新）。
        var candidates = new List<DanmakuMessage>();
        for (int index = messages.Count - 1; index >= 0; index--)
        {
            DanmakuMessage msg = messages[index];
            NoteSeen(msg);
            RecordArchive(msg);
            if (msg.Id.Length > 0 && !_displayedIds.Contains(msg.Id))
                candidates.Add(msg);
        }

        if (_paused || candidates.Count == 0)
            return;

        int limit = _motion == MotionMode.Still ? 1 : Math.Clamp(maxItems, 1, 5);
        int start = Math.Max(0, candidates.Count - limit);
        for (int index = start; index < candidates.Count; index++)
        {
            DanmakuMessage msg = candidates[index];
            if (msg.Id.Length == 0 || TryMarkDisplayed(msg.Id))
                _seedQueue.Enqueue(msg);
        }

        if (_seedQueue.Count > 0)
        {
            _context.Log.Info($"初始加载最近弹幕：{_seedQueue.Count} 条（单次展示，不循环重放）");
            PumpSeedQueue();
        }
    }

    /// <summary>同步历史缓存到外侧滚轮预览缓冲区（messages 新的在前），不主动弹出卡片。</summary>
    internal void SyncArchive(IReadOnlyList<DanmakuMessage> messages)
    {
        if (_disposed || messages.Count == 0)
            return;

        if (_dispatcher is not null && !_dispatcher.HasThreadAccess)
        {
            _dispatcher.TryEnqueue(() => SyncArchive(messages));
            return;
        }

        for (int index = messages.Count - 1; index >= 0; index--)
        {
            DanmakuMessage msg = messages[index];
            NoteSeen(msg);
            RecordArchive(msg);
        }
    }

    /// <summary>供输入栏或外侧弹幕区转发鼠标滚轮事件：向上翻阅历史弹幕，向下滚回实时流。</summary>
    internal bool HandleWheelDelta(int delta)
    {
        if (_disposed || _paused || _motion != MotionMode.Feed || delta == 0)
            return false;

        List<DanmakuMessage> eligible = EligibleArchive();
        if (eligible.Count == 0 || _width <= 0 || _height <= 0 || _band.Height < 48)
            return false;

        int maxOffset = Math.Max(0, eligible.Count - 1);
        int step = delta > 0 ? 1 : -1;

        if (!_previewActive)
        {
            if (step < 0)
                return false;

            // 外侧已经空屏时，向上滚一格先亮出最新几条；若当前已有在屏卡片，直接往旧消息退 1 条。
            _previewActive = true;
            _previewOffset = ActiveFeedCount() > 0 ? Math.Min(1, maxOffset) : 0;
        }
        else
        {
            if (step < 0 && _previewOffset <= 0)
            {
                ExitPreview(restoreLiveDwell: true);
                return true;
            }
            _previewOffset = Math.Clamp(_previewOffset + step, 0, maxOffset);
        }

        _previewUntil = _clock.Elapsed.TotalSeconds + PreviewIdleSeconds;
        RenderPreviewWindow(eligible);
        return true;
    }

    private void OnFeedPointerWheelChanged(object sender, PointerRoutedEventArgs args)
    {
        int delta = args.GetCurrentPoint(_feedHost).Properties.MouseWheelDelta;
        if (HandleWheelDelta(delta))
            args.Handled = true;
    }

    private void RecordArchive(DanmakuMessage message)
    {
        if (message.Id.Length > 0 && !_archiveIds.Add(message.Id))
            return;

        _archive.Add(message);
        while (_archive.Count > ArchiveLimit)
        {
            DanmakuMessage removed = _archive[0];
            _archive.RemoveAt(0);
            if (removed.Id.Length > 0)
                _archiveIds.Remove(removed.Id);
        }
    }

    private List<DanmakuMessage> EligibleArchive()
    {
        var list = new List<DanmakuMessage>(_archive.Count);
        foreach (DanmakuMessage message in _archive)
        {
            if (message.IsGuest && !_settings.ShowGuests)
                continue;
            if (_settings.IsBlocked(message.Text) ||
                (_settings.BlockedWords.Count > 0 && _settings.IsBlocked(message.Nickname)))
                continue;
            list.Add(message);
        }
        return list;
    }

    private void RenderPreviewWindow(List<DanmakuMessage> eligible)
    {
        if (eligible.Count == 0)
        {
            ExitPreview(restoreLiveDwell: false);
            return;
        }

        double maxCardWidth = _band.Width;
        double maxTotalHeight = Math.Max(0, _band.Height - 30);
        int autoMax = Math.Clamp((int)Math.Floor(maxTotalHeight / 80.0), 3, 6);
        int maxVisible = _settings.Lanes > 0 ? Math.Clamp(_settings.Lanes, 1, 8) : autoMax;

        int endIndex = Math.Clamp(eligible.Count - 1 - _previewOffset, 0, eligible.Count - 1);
        var builtEntries = new List<FeedEntry>(maxVisible);
        double usedHeight = 0;

        for (int index = endIndex; index >= 0 && builtEntries.Count < maxVisible; index--)
        {
            DanmakuMessage msg = eligible[index];
            DanmakuPalette palette = DanmakuColors.Resolve(msg);
            if (BuildChip(msg, palette, maxCardWidth, wrap: true) is not { } built)
                continue;

            double nextHeight = usedHeight + built.Height + (builtEntries.Count > 0 ? FeedSpacing : 0);
            if (builtEntries.Count > 0 && nextHeight > maxTotalHeight)
                break;

            usedHeight = nextHeight;
            var entry = new FeedEntry
            {
                Element = built.Chip,
                Message = msg,
                Visual = built.Visual,
                Height = built.Height,
                ExpiresAt = double.PositiveInfinity,
            };
            WireCardInteractions(built.Chip, msg, built.Visual, entry);
            builtEntries.Add(entry);
        }

        // 旧 → 新排布，最新一条在底部。
        builtEntries.Reverse();

        foreach (FeedEntry old in _feedItems)
            DetachFeedEntry(old);
        _feedItems.Clear();

        foreach (FeedEntry entry in builtEntries)
        {
            InsertFeedCard(entry.Element);
            _feedItems.Add(entry);
        }

        UpdatePreviewPillText();
        _previewPill.Visibility = Visibility.Visible;
    }

    private void ExitPreview(bool restoreLiveDwell)
    {
        if (!_previewActive)
            return;
        _previewActive = false;
        _previewOffset = 0;
        _previewPill.Visibility = Visibility.Collapsed;

        if (!restoreLiveDwell)
            return;

        double now = _clock.Elapsed.TotalSeconds;
        for (int index = 0; index < _feedItems.Count; index++)
        {
            FeedEntry entry = _feedItems[index];
            if (!entry.Exiting)
                entry.ExpiresAt = now + 4.0 + index * 0.4;
        }
    }

    private void StylePreviewPill()
    {
        var widget = _theme.Widget;
        _previewPill.Background = widget is null ? _theme.SurfaceBrush : new SolidColorBrush(widget.Fill);
        _previewPill.BorderBrush = widget?.Frame() ?? _theme.LineBrush;
        _previewPill.BorderThickness = widget?.FrameWidth ?? new Thickness(1);
        _previewPill.Padding = widget?.Bevel == true ? new Thickness(8, 2, 7, 1) : new Thickness(8, 2, 8, 2);
        _previewPill.Foreground = widget is null ? _theme.MutedBrush : new SolidColorBrush(widget.Ink);
        if (widget is not null)
        {
            _previewPill.Resources["ButtonBackgroundPointerOver"] = new SolidColorBrush(widget.Hover);
            _previewPill.Resources["ButtonBackgroundPressed"] = new SolidColorBrush(widget.Pressed);
        }
        else if (_previewPill.Resources.ContainsKey("ButtonBackgroundPointerOver"))
        {
            _previewPill.Resources.Remove("ButtonBackgroundPointerOver");
            _previewPill.Resources.Remove("ButtonBackgroundPressed");
        }
        _previewPill.CornerRadius = _theme.SmallRadius();
        _previewPill.FocusVisualPrimaryBrush = _theme.FocusBrush;
        _previewPill.FocusVisualSecondaryBrush = _theme.FocusHaloBrush;
        if (_previewActive)
            UpdatePreviewPillText();
    }

    private void UpdatePreviewPillText()
    {
        _previewPill.Content = DanmakuLocale.WheelPreviewHint(_context.Language, _previewOffset);
    }

    /// <summary>最小化或用户显式隐藏弹幕画面时暂停；注意收起输入栏不会调用暂停。</summary>
    internal void SetPaused(bool paused)
    {
        if (_paused == paused)
            return;
        if (_disposed) return;
        _paused = paused;
        if (!paused)
        {
            _lastSweepAt = 0;
            _sweep?.Start();
        }
        else
        {
            _sweep?.Stop();
            StopSeedTimer();
            _seedQueue.Clear();
            ClearBoard();
        }
    }

    internal void ApplySettings()
    {
        if (_disposed)
            return;

        MotionMode previous = _motion;
        ReadMotionSettings();
        SyncLayerVisibility();
        LayoutFeedHost();
        RebuildLanes();
        ClearBoard();

        _context.Log.Info($"已应用新设置：{DescribeMotion()} · 字号 {_settings.FontSize:0.#}px · 动效 {(_effects ? "开" : "关")}");
        if (previous != _motion)
            _context.Log.Info($"排版模式切换：{previous} → {_motion}");
    }

    internal int ApplyLike(string messageId, int serverCount, bool fromStream = false)
    {
        if (_disposed || messageId.Length == 0 || (fromStream && serverCount <= 0))
            return 0;

        if (_dispatcher is not null && !_dispatcher.HasThreadAccess)
        {
            _dispatcher.TryEnqueue(() => ApplyLike(messageId, serverCount, fromStream));
            return 0;
        }

        int applied = 0;
        double now = _clock.Elapsed.TotalSeconds;

        for (int index = _feedItems.Count - 1; index >= 0; index--)
        {
            FeedEntry entry = _feedItems[index];
            if (!entry.Visual.Likeable || !string.Equals(entry.Message.Id, messageId, StringComparison.Ordinal))
                continue;

            int before = Math.Max(0, entry.Visual.Likes);
            int after = serverCount > 0 ? Math.Max(before, serverCount) : (entry.Visual.IsLiked ? before : before + 1);
            bool liked = !fromStream || entry.Visual.IsLiked;

            if ((fromStream && serverCount <= before) || (!fromStream && entry.Visual.IsLiked && serverCount <= before))
            {
                entry.Visual.UpdateLike(after, liked);
                applied++;
                continue;
            }

            entry.Visual.UpdateLike(after, liked);
            if (!entry.Exiting)
                entry.ExpiresAt = Math.Max(entry.ExpiresAt, now + 5.0);
            SpawnHeartsForElement(entry.Element, now);
            applied++;
        }

        for (int index = _riding.Count - 1; index >= 0; index--)
        {
            ScrollFlight flight = _riding[index];
            if (!flight.Visual.Likeable || !string.Equals(flight.Message.Id, messageId, StringComparison.Ordinal))
                continue;

            int before = Math.Max(0, flight.Visual.Likes);
            int after = serverCount > 0 ? Math.Max(before, serverCount) : (flight.Visual.IsLiked ? before : before + 1);
            bool liked = !fromStream || flight.Visual.IsLiked;

            if ((fromStream && serverCount <= before) || (!fromStream && flight.Visual.IsLiked && serverCount <= before))
            {
                flight.Visual.UpdateLike(after, liked);
                applied++;
                continue;
            }

            flight.Visual.UpdateLike(after, liked);
            SpawnHeartsAtRect(flight.RectAt(now), now);
            SlowScrollFlight(flight, index, before, after, now);
            applied++;
        }

        return applied;
    }

    internal void RemoveMessage(string messageId)
    {
        if (_disposed || messageId.Length == 0)
            return;

        if (_dispatcher is not null && !_dispatcher.HasThreadAccess)
        {
            _dispatcher.TryEnqueue(() => RemoveMessage(messageId));
            return;
        }

        _seen.Remove(messageId);
        _thinking.Remove(messageId);

        for (int index = _feedItems.Count - 1; index >= 0; index--)
        {
            if (!string.Equals(_feedItems[index].Message.Id, messageId, StringComparison.Ordinal))
                continue;
            DetachFeedEntry(_feedItems[index]);
            _feedItems.RemoveAt(index);
        }

        for (int index = _riding.Count - 1; index >= 0; index--)
        {
            if (!string.Equals(_riding[index].Message.Id, messageId, StringComparison.Ordinal))
                continue;
            DetachScrollFlight(_riding[index]);
            _riding.RemoveAt(index);
        }
    }

    internal void SetThinking(DanmakuThinkingState state)
    {
        if (_disposed || state.MessageId.Length == 0)
            return;

        if (_dispatcher is not null && !_dispatcher.HasThreadAccess)
        {
            _dispatcher.TryEnqueue(() => SetThinking(state));
            return;
        }

        if (!state.Pending)
        {
            SetThinking(state.MessageId, pending: false);
            return;
        }

        double now = _clock.Elapsed.TotalSeconds;
        long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        string phase = DanmakuActivity.Normalize(state.Activity?.Phase ?? state.Phase);
        if (phase == "idle")
            phase = "thinking";
        string text = ThinkingTextFor(phase);
        double? tps = state.Activity?.Tps;
        double? cps = state.Activity?.Cps;
        int? serverLevel = state.Activity?.Level;
        bool rateLimited = state.Activity?.RateLimited ?? false;

        bool existed = _thinking.TryGetValue(state.MessageId, out ThinkingEntry? existing);
        long turnStartedAt = state.Activity?.TurnStartedAt ?? 0;
        long phaseStartedAt = state.Activity?.PhaseStartedAt ?? 0;
        bool hasServerActivity = state.Activity is not null;
        if (existed && existing!.HasServerActivity)
        {
            if (!hasServerActivity)
                return;
            if (turnStartedAt > 0 && existing.TurnStartedAt > 0 &&
                (turnStartedAt < existing.TurnStartedAt ||
                 (turnStartedAt == existing.TurnStartedAt &&
                  phaseStartedAt > 0 && existing.PhaseStartedAt > 0 &&
                  phaseStartedAt < existing.PhaseStartedAt)))
            {
                return;
            }
        }
        long effectiveTurnStartedAt = turnStartedAt > 0 ? turnStartedAt : (existed ? existing!.TurnStartedAt : 0);
        long effectivePhaseStartedAt = phaseStartedAt > 0 ? phaseStartedAt : (existed ? existing!.PhaseStartedAt : 0);
        bool newTurn = !existed || (hasServerActivity && (!existing!.HasServerActivity ||
            (effectiveTurnStartedAt > 0 && existing.TurnStartedAt > 0 && effectiveTurnStartedAt > existing.TurnStartedAt)));
        DanmakuSpeedGauge gauge = newTurn ? new DanmakuSpeedGauge() : existing!.Gauge;
        double startedAt = newTurn ? now : existing!.StartedAt;
        int level = gauge.Update(phase, tps, cps, rateLimited, serverLevel, nowMs);

        _thinking[state.MessageId] = new ThinkingEntry(
            phase, text, level, tps, cps, gauge, startedAt, now,
            effectiveTurnStartedAt, effectivePhaseStartedAt, hasServerActivity);
        ApplyThinkingToChips(state.MessageId, pending: true, text, level, tps, cps, phase, now);
    }

    internal void SetThinking(string messageId, bool pending, string? phase = null)
    {
        if (_disposed || messageId.Length == 0)
            return;

        if (_dispatcher is not null && !_dispatcher.HasThreadAccess)
        {
            _dispatcher.TryEnqueue(() => SetThinking(messageId, pending, phase));
            return;
        }

        double now = _clock.Elapsed.TotalSeconds;
        string resolvedPhase = DanmakuActivity.Normalize(phase);
        if (resolvedPhase == "idle")
            resolvedPhase = "thinking";
        string text = ThinkingTextFor(resolvedPhase);
        int level = DanmakuActivity.ResolveLevel(resolvedPhase, tps: null, cps: null, rateLimited: false);
        if (pending)
        {
            bool existed = _thinking.TryGetValue(messageId, out ThinkingEntry? existing);
            DanmakuSpeedGauge gauge = existed ? existing!.Gauge : new DanmakuSpeedGauge();
            double startedAt = existed ? existing!.StartedAt : now;
            _thinking[messageId] = new ThinkingEntry(resolvedPhase, text, level, null, null, gauge, startedAt, now);
        }
        else
        {
            _thinking.Remove(messageId);
        }

        ApplyThinkingToChips(messageId, pending, text, level, tps: null, cps: null, resolvedPhase, now);
    }

    /// <summary>实时弹幕区关闭等场景下清掉所有卡在卡片上的思考中徽章。</summary>
    internal void ClearAllThinking()
    {
        if (_disposed)
            return;
        if (_dispatcher is not null && !_dispatcher.HasThreadAccess)
        {
            _dispatcher.TryEnqueue(ClearAllThinking);
            return;
        }
        foreach (string id in _thinking.Keys.ToArray())
            SetThinking(id, pending: false);
    }

    private void ApplyThinkingToChips(
        string messageId, bool pending, string text, int level, double? tps, double? cps, string phase, double now)
    {
        foreach (FeedEntry entry in _feedItems)
        {
            if (!string.Equals(entry.Message.Id, messageId, StringComparison.Ordinal))
                continue;
            entry.Visual.SetThinking(pending, text, level, tps, cps, phase);
            if (pending)
            {
                entry.ExpiresAt = Math.Max(entry.ExpiresAt, now + 10.0);
                if (entry.Visual.Thinking is { } badge)
                    RememberBadge(badge);
            }
        }

        foreach (ScrollFlight flight in _riding)
        {
            if (!string.Equals(flight.Message.Id, messageId, StringComparison.Ordinal))
                continue;
            flight.Visual.SetThinking(pending, text, level, tps, cps, phase);
            if (pending && flight.Visual.Thinking is { } badge)
                RememberBadge(badge);
        }
    }

    // —— 排版与落屏 ——

    private void ReadMotionSettings()
    {
        string motion = _context.Settings.Get(MotionSettingKey, "feed").Trim().ToLowerInvariant();
        _motion = motion switch
        {
            "scroll" or "horizontal" or "roll" => MotionMode.Scroll,
            "still" or "static" or "calm" => MotionMode.Still,
            _ => MotionMode.Feed, // "feed" 与旧配置 "up" 统一使用 WinUI 纵向卡片流
        };
        _effects = _context.Settings.GetFlag(EffectsSettingKey, true);
        // 关掉动效时鲸尾停在第一帧（不跑 50ms 定时器），气泡内徽章与输入框上方思考框共用这一开关。
        DanmakuWhaleAnimation.MotionEnabled = _effects;
        _showAvatars = _context.Settings.GetFlag(AvatarSettingKey, true);
        _showBadges = _context.Settings.GetFlag(BadgeSettingKey, true);
        _showLikes = _context.Settings.GetFlag(LikesSettingKey, true);
    }

    private void SyncLayerVisibility()
    {
        bool scroll = _motion == MotionMode.Scroll;
        _scrollLayer.Visibility = scroll ? Visibility.Visible : Visibility.Collapsed;
        _feedHost.Visibility = scroll ? Visibility.Collapsed : Visibility.Visible;
    }

    private void InsertFeedCard(FrameworkElement card)
    {
        card.HorizontalAlignment = HorizontalAlignment.Right;
        _feedStack.Children.Add(card);
    }

    private void LayoutFeedHost()
    {
        double hostWidth = _band.Width;
        double hostHeight = Math.Max(0, _band.Height);
        double hostLeft = _band.Left;
        double hostTop = Math.Max(0, _band.Y);

        Canvas.SetLeft(_feedHost, hostLeft);
        Canvas.SetTop(_feedHost, hostTop);
        _feedHost.Width = hostWidth;
        _feedHost.Height = hostHeight;
        _feedHost.Clip = new RectangleGeometry
        {
            Rect = new Rect(0, 0, hostWidth, hostHeight),
        };
        _feedStack.MaxWidth = hostWidth;
        _feedStack.HorizontalAlignment = _previewPill.HorizontalAlignment = HorizontalAlignment.Right;
        _feedStack.VerticalAlignment = VerticalAlignment.Bottom;

        // Moving the composer can shorten the column while messages are on screen.
        // Hide whole older rows and bring them back if the gap opens up again.
        double remaining = hostHeight - (_previewActive ? 30 : 0);
        for (int i = _feedItems.Count - 1; i >= 0; i--)
        {
            FeedEntry entry = _feedItems[i];
            entry.Element.MaxWidth = hostWidth;
            remaining -= entry.Height;
            entry.Element.Visibility = remaining >= 0 || i == _feedItems.Count - 1
                ? Visibility.Visible : Visibility.Collapsed;
            remaining -= FeedSpacing;
        }
    }

    private string DescribeMotion() => _motion switch
    {
        MotionMode.Scroll => "水平滚动（WinUI 卡片）",
        MotionMode.Still => "单条静显（WinUI 卡片）",
        _ => "WinUI 纵向卡片流（底进顶淡、悬停暂停、零重叠）",
    };

    private bool TryAdd(DanmakuMessage message, bool isLive)
    {
        if (_disposed || _paused)
            return false;

        if (_width <= 0 || _height <= 0 || _band.Height < 48)
        {
            if (isLive && _pending.Count < PendingLimit)
                _pending.Add(message);
            return false;
        }

        if (message.IsGuest && !_settings.ShowGuests)
            return false;
        if (_settings.IsBlocked(message.Text) ||
            (_settings.BlockedWords.Count > 0 && _settings.IsBlocked(message.Nickname)))
            return false;

        double now = _clock.Elapsed.TotalSeconds;
        DanmakuPalette palette = DanmakuColors.Resolve(message);

        bool placed = _motion switch
        {
            MotionMode.Scroll => PlaceScrolling(message, palette, now),
            MotionMode.Still => PlaceFeed(message, palette, now, maxOverride: 1),
            _ => PlaceFeed(message, palette, now, maxOverride: 0),
        };

        if (!placed)
        {
            if (isLive)
                Interlocked.Increment(ref _dropped);
            return false;
        }

        _rendered++;
        int onScreen = _motion == MotionMode.Scroll ? _riding.Count : _feedItems.Count;
        if (onScreen > _peakOnScreen)
            _peakOnScreen = onScreen;

        if (_rendered <= 8 || _rendered % 15 == 0)
        {
            _context.Log.Info($"渲染第 {_rendered} 条弹幕 · 在屏 {onScreen} 条 · {DanmakuChip.DisplayName(message, _context.Language)}：「{Clip(message.Text)}」");
        }
        return true;
    }

    // —— WinUI 纵向消息流（单列卡片栈，彻底杜绝重叠）——

    private bool PlaceFeed(DanmakuMessage message, DanmakuPalette palette, double now, int maxOverride)
    {
        double maxCardWidth = _band.Width;
        if (BuildChip(message, palette, maxCardWidth, wrap: true) is not { } built)
            return false;

        // 限制同屏数量与总高度，确保顶部不越界且不遮挡主舞台。
        int autoMax = Math.Clamp((int)Math.Floor(_band.Height / 84.0), 3, 6);
        int maxVisible = maxOverride > 0
            ? maxOverride
            : (_settings.Lanes > 0 ? Math.Clamp(_settings.Lanes, 1, 10) : autoMax);

        // 先移除已经处于退场态且会挤爆高度的顶部元素。
        TrimFeedForIncoming(built.Height, maxVisible, now);

        double baseDwell = maxOverride == 1
            ? StillVisibleMs / 1000.0
            : Math.Clamp(12.0 * (220.0 / Math.Max(60.0, _settings.Speed)), 5.0, 26.0);
        if (message.IsAi)
            baseDwell += 5.0;
        else if (message.IsModeration)
            baseDwell += 4.0;

        var entry = new FeedEntry
        {
            Element = built.Chip,
            Message = message,
            Visual = built.Visual,
            Height = built.Height,
            ExpiresAt = now + baseDwell,
        };

        WireCardInteractions(built.Chip, message, built.Visual, entry);

        // 先为已有卡片准备上移位移，再把新卡片落进 StackPanel 底部，实现丝滑的 Composition 推入。
        double shiftDelta = built.Height + FeedSpacing;
        if (_effects)
        {
            foreach (FeedEntry existing in _feedItems)
            {
                if (!existing.Exiting)
                    AnimateFeedShift(existing.Element, shiftDelta);
            }
        }

        InsertFeedCard(built.Chip);
        _feedItems.Add(entry);
        AnimateFeedEntrance(built.Chip);
        return true;
    }

    private void TrimFeedForIncoming(double incomingHeight, int maxVisible, double now)
    {
        double maxTotalHeight = Math.Max(incomingHeight, _band.Height - 4);

        // 如果顶部有已开始退场的旧卡片，先清掉腾位。
        for (int index = 0; index < _feedItems.Count;)
        {
            if (_feedItems[index].Exiting && ComputeFeedHeight(incomingHeight) > maxTotalHeight)
            {
                DetachFeedEntry(_feedItems[index]);
                _feedItems.RemoveAt(index);
                continue;
            }
            index++;
        }

        // 超出条数上限或高度上限时，淘汰最顶部（最旧）的活动卡片。
        while (ActiveFeedCount() >= maxVisible || (ActiveFeedCount() > 0 && ComputeFeedHeight(incomingHeight) > maxTotalHeight))
        {
            FeedEntry? oldest = null;
            foreach (FeedEntry candidate in _feedItems)
            {
                if (!candidate.Exiting)
                {
                    oldest = candidate;
                    break;
                }
            }
            if (oldest is null)
                break;

            // 若立刻就需要高度空间（或静止单条模式），直接摘除；否则柔和快速淡出。
            if (maxVisible == 1 || ComputeFeedHeight(incomingHeight) > maxTotalHeight)
            {
                DetachFeedEntry(oldest);
                _feedItems.Remove(oldest);
            }
            else
            {
                BeginFeedExit(oldest, now, 0.16);
                break;
            }
        }
    }

    private int ActiveFeedCount()
    {
        int count = 0;
        foreach (FeedEntry entry in _feedItems)
        {
            if (!entry.Exiting)
                count++;
        }
        return count;
    }

    private double ComputeFeedHeight(double incomingHeight)
    {
        double total = incomingHeight;
        foreach (FeedEntry entry in _feedItems)
            total += entry.Height + FeedSpacing;
        return total;
    }

    private void BeginFeedExit(FeedEntry entry, double now, double durationSeconds)
    {
        if (entry.Exiting)
            return;
        entry.Exiting = true;
        entry.RemoveAt = now + durationSeconds + 0.02;

        try
        {
            ElementCompositionPreview.SetIsTranslationEnabled(entry.Element, true);
            Visual visual = ElementCompositionPreview.GetElementVisual(entry.Element);
            Compositor compositor = visual.Compositor;

            ScalarKeyFrameAnimation fade = compositor.CreateScalarKeyFrameAnimation();
            fade.InsertKeyFrame(0f, 1f);
            fade.InsertKeyFrame(1f, 0f);
            fade.Duration = TimeSpan.FromSeconds(durationSeconds);
            visual.StartAnimation("Opacity", fade);

            if (_effects)
            {
                ScalarKeyFrameAnimation slide = compositor.CreateScalarKeyFrameAnimation();
                CubicBezierEasingFunction ease = compositor.CreateCubicBezierEasingFunction(
                    new Vector2(0.4f, 0.0f), new Vector2(1.0f, 1.0f));
                slide.InsertKeyFrame(0f, 0f);
                slide.InsertKeyFrame(1f, -8f, ease);
                slide.Duration = TimeSpan.FromSeconds(durationSeconds);
                visual.StartAnimation("Translation.Y", slide);
            }
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException)
        {
            entry.Element.Opacity = 0;
        }
    }

    private void AnimateFeedEntrance(FrameworkElement element)
    {
        try
        {
            ElementCompositionPreview.SetIsTranslationEnabled(element, true);
            Visual visual = ElementCompositionPreview.GetElementVisual(element);
            Compositor compositor = visual.Compositor;

            double durationMs = _effects ? 200 : 100;
            ScalarKeyFrameAnimation fade = compositor.CreateScalarKeyFrameAnimation();
            fade.InsertKeyFrame(0f, 0f);
            fade.InsertKeyFrame(1f, 1f);
            fade.Duration = TimeSpan.FromMilliseconds(durationMs);
            visual.StartAnimation("Opacity", fade);

            if (_effects)
            {
                CubicBezierEasingFunction fluentDecel = compositor.CreateCubicBezierEasingFunction(
                    new Vector2(0.10f, 0.90f), new Vector2(0.20f, 1.0f));
                float offset = 14f;
                visual.Properties.InsertVector3("Translation", new Vector3(0f, offset, 0f));
                ScalarKeyFrameAnimation slide = compositor.CreateScalarKeyFrameAnimation();
                slide.InsertKeyFrame(0f, offset);
                slide.InsertKeyFrame(1f, 0f, fluentDecel);
                slide.Duration = TimeSpan.FromMilliseconds(220);
                visual.StartAnimation("Translation.Y", slide);
            }
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException)
        {
            _ = error;
        }
    }

    private static void AnimateFeedShift(FrameworkElement element, double deltaY)
    {
        if (Math.Abs(deltaY) < 1)
            return;
        try
        {
            ElementCompositionPreview.SetIsTranslationEnabled(element, true);
            Visual visual = ElementCompositionPreview.GetElementVisual(element);
            Compositor compositor = visual.Compositor;
            CubicBezierEasingFunction fluentDecel = compositor.CreateCubicBezierEasingFunction(
                new Vector2(0.10f, 0.90f), new Vector2(0.20f, 1.0f));

            ScalarKeyFrameAnimation shift = compositor.CreateScalarKeyFrameAnimation();
            shift.InsertKeyFrame(0f, (float)deltaY);
            shift.InsertKeyFrame(1f, 0f, fluentDecel);
            shift.Duration = TimeSpan.FromMilliseconds(220);
            visual.StartAnimation("Translation.Y", shift);
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException)
        {
            _ = error;
        }
    }

    // —— 水平滚动（备选模式，严格无重叠轨道）——

    private void RebuildLanes()
    {
        _laneFreeAt.Clear();
        if (_width <= 0 || _height <= 0)
            return;

        double usableHeight = Math.Max(0, _band.Height - TopPadding * 2);
        double laneHeight = LaneHeight();
        int capacity = Math.Max(1, (int)(usableHeight / laneHeight));
        int lanes = _settings.Lanes > 0 ? Math.Min(_settings.Lanes, capacity) : Math.Min(capacity, 8);
        for (int index = 0; index < lanes; index++)
            _laneFreeAt.Add(0);
    }

    private double LaneHeight() => Math.Max(34, _settings.FontSize * 2.7 + LaneGap);

    private bool PlaceScrolling(DanmakuMessage message, DanmakuPalette palette, double now)
    {
        if (_laneFreeAt.Count == 0 || _riding.Count >= MaxOnScreenScrolling)
            return false;

        // 严格只挑当前已经空闲的轨道（freeAt <= now），杜绝同轨重叠。
        int lane = -1;
        double bestFreeAt = double.MaxValue;
        for (int index = 0; index < _laneFreeAt.Count; index++)
        {
            if (_laneFreeAt[index] <= now && _laneFreeAt[index] < bestFreeAt)
            {
                bestFreeAt = _laneFreeAt[index];
                lane = index;
            }
        }
        if (lane < 0)
            return false;

        if (BuildChip(message, palette, Math.Min(420, Math.Max(220, _band.Width * 0.45)), wrap: false) is not { } built)
            return false;

        double speed = Math.Max(60, _settings.Speed);
        double span = _band.Width + built.Width;
        double duration = span / speed;
        double top = _band.Y + TopPadding + lane * LaneHeight();
        if (top + built.Height > _band.Bottom)
            return false;

        Canvas.SetLeft(built.Chip, _band.X);
        Canvas.SetTop(built.Chip, top);
        Canvas.SetZIndex(built.Chip, 1);
        WireCardInteractions(built.Chip, message, built.Visual, feedEntry: null);

        ElementCompositionPreview.SetIsTranslationEnabled(built.Chip, true);
        Visual visual = ElementCompositionPreview.GetElementVisual(built.Chip);
        visual.Properties.InsertVector3("Translation", new Vector3((float)_band.Width, 0f, 0f));
        AnimateLinear(visual, "Translation.X", _band.Width, -built.Width, duration);
        AnimateScrollOpacity(visual, duration);

        _scrollLayer.Children.Add(built.Chip);
        _riding.Add(new ScrollFlight(built.Chip, message, built.Visual, _band.X, top, _band.Width,
            -span, now, duration, built.Width, built.Height));

        _laneFreeAt[lane] = now + (built.Width + HorizontalGap) / speed;
        return true;
    }

    private void SlowScrollFlight(ScrollFlight flight, int index, int before, int after, double now)
    {
        double remaining = flight.FinishAt - now;
        if (remaining <= 0.05)
            return;

        double progress = flight.ProgressAt(now);
        double scale = ReactionSpeed(before) / ReactionSpeed(Math.Max(1, after));
        scale = Math.Max(scale, (LikeGraceMs + FadeOutMs) / 1000.0 / remaining);
        double duration = remaining * scale;

        ElementCompositionPreview.SetIsTranslationEnabled(flight.Element, true);
        Visual visual = ElementCompositionPreview.GetElementVisual(flight.Element);
        visual.StopAnimation("Translation.X");
        visual.StopAnimation("Opacity");

        double currentX = flight.OffsetX + flight.Dx * progress;
        double restX = flight.Dx * (1 - progress);
        visual.Properties.InsertVector3("Translation", new Vector3((float)currentX, 0f, 0f));
        AnimateLinear(visual, "Translation.X", currentX, currentX + restX, duration);
        AnimateScrollOpacity(visual, duration);

        Canvas.SetZIndex(flight.Element, 0);
        _riding[index] = new ScrollFlight(flight.Element, flight.Message, flight.Visual, flight.Left, flight.Top,
            currentX, restX, now, duration, flight.Width, flight.Height);
    }

    private static double ReactionSpeed(double count) => 0.30 + 0.70 / (1 + 0.5 * count);

    // —— 卡片构建与交互 ——

    private (FrameworkElement Chip, double Width, double Height, DanmakuChip.ChipVisual Visual)? BuildChip(
        DanmakuMessage message, DanmakuPalette palette, double maxWidth, bool wrap)
    {
        DanmakuChip.ChipVisual visual;
        try
        {
            visual = DanmakuChip.Build(message, palette, StyleFor(), maxWidth, wrap, ResolveQuote(message));
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException)
        {
            _context.Log.Warn($"卡片绘制失败（{error.GetType().Name}）：{Clip(message.Text)}");
            return null;
        }

        var chip = visual.Root;
        chip.MaxWidth = maxWidth;
        chip.HorizontalAlignment = HorizontalAlignment.Right;

        if (_thinking.TryGetValue(message.Id, out ThinkingEntry? thinking))
        {
            visual.SetThinking(true, thinking.Text, thinking.Level, thinking.Tps, thinking.Cps, thinking.Phase);
            if (visual.Thinking is { } badge)
                RememberBadge(badge);
        }

        chip.Measure(new Size(maxWidth, double.PositiveInfinity));
        double width = Math.Ceiling(Math.Min(maxWidth, chip.DesiredSize.Width));
        double height = Math.Ceiling(chip.DesiredSize.Height);
        return width <= 0 || height <= 0 ? null : (chip, width, height, visual);
    }

    private void WireCardInteractions(FrameworkElement element, DanmakuMessage message, DanmakuChip.ChipVisual visual,
        FeedEntry? feedEntry)
    {
        if (feedEntry is not null)
        {
            element.PointerEntered += (_, _) =>
            {
                if (!feedEntry.IsHovered)
                {
                    feedEntry.IsHovered = true;
                    _hoveredFeedCount++;
                }
            };
            element.PointerExited += (_, _) =>
            {
                if (feedEntry.IsHovered)
                {
                    feedEntry.IsHovered = false;
                    _hoveredFeedCount = Math.Max(0, _hoveredFeedCount - 1);
                }
            };
        }

        if (visual.Likeable)
        {
            element.Tag = message;
            element.Tapped += OnChipTapped;
            element.ContextFlyout = BuildChipContextMenu(message);
        }
    }

    private MenuFlyout BuildChipContextMenu(DanmakuMessage message)
    {
        string lang = _context.Language;
        var menu = new MenuFlyout();
        menu.Opened += (_, _) =>
        {
            _contextMenuOpen = true;
            // 打开菜单算一次「按下」，与历史面板条目的右键菜单同一套音效语义（各响一次，不叠）。
            _context.PlaySound("selected");
        };
        menu.Closed += (_, _) => _contextMenuOpen = false;

        var likeItem = new MenuFlyoutItem
        {
            Text = DanmakuLocale.LikeLabel(lang),
            Icon = new FontIcon
            {
                Glyph = "\uEB51",
                FontFamily = _theme.IconFont,
            },
        };
        likeItem.Click += (_, _) => TapBubble(message);

        var quoteItem = new MenuFlyoutItem
        {
            Text = DanmakuLocale.QuoteReplyLabel(lang),
            Icon = new FontIcon
            {
                Glyph = "\uE97A",
                FontFamily = _theme.IconFont,
            },
        };
        quoteItem.Click += (_, _) =>
        {
            try
            {
                QuoteRequested?.Invoke(this, message);
            }
            catch (Exception error)
            {
                _context.Log.Error("引用回复处理失败", error);
            }
        };

        menu.Items.Add(likeItem);
        menu.Items.Add(quoteItem);

        // 管理入口：只有拿到管理权限、且这条不是系统 / AI / 管理公告、带编号时才有。
        // 普通玩家菜单里连这一行都不出现（不是画灰），和网页端一致。
        if (CanModerate && !message.Admin && !message.IsModeration && !message.IsAi && message.Id.Length > 0)
        {
            menu.Items.Add(new MenuFlyoutSeparator());
            var banItem = new MenuFlyoutItem
            {
                Text = DanmakuLocale.ModerationBanAction(lang),
                Icon = new FontIcon
                {
                    Glyph = "\uE72E",
                    FontFamily = _theme.IconFont,
                },
            };
            AutomationProperties.SetAutomationId(banItem, "DanmakuChipModerate");
            AutomationProperties.SetName(banItem, DanmakuLocale.ModerationBanAction(lang));
            ToolTipService.SetToolTip(banItem, DanmakuLocale.ModerationBanHint(lang));
            DanmakuMessage captured = message;
            banItem.Click += (_, _) =>
            {
                try
                {
                    ModerationRequested?.Invoke(this, captured);
                }
                catch (Exception error)
                {
                    _context.Log.Error("打开管理封禁弹窗失败", error);
                }
            };
            menu.Items.Add(banItem);
        }

        return menu;
    }

    private void OnChipTapped(object sender, TappedRoutedEventArgs args)
    {
        args.Handled = true;
        if (_disposed || sender is not FrameworkElement element || element.Tag is not DanmakuMessage message)
            return;
        TapBubble(message);
    }

    private void TapBubble(DanmakuMessage message)
    {
        try
        {
            BubbleTapped?.Invoke(this, message);
        }
        catch (Exception error)
        {
            _context.Log.Error("弹幕点击处理失败", error);
        }
    }

    private DanmakuChip.ChipStyle StyleFor() => new()
    {
        Theme = _theme,
        FontSize = _settings.FontSize,
        Opacity = _settings.Opacity,
        ShowAvatars = _showAvatars,
        ShowBadges = _showBadges,
        Badges = _rankBadges,
        ShowLikes = _showLikes,
        Receipts = Receipts,
        Origin = Origin(),
        Language = _context.Language,
        Note = note => _context.Log.Info(note),
    };

    private string Origin() =>
        Uri.TryCreate(_settings.StreamUrl, UriKind.Absolute, out Uri? parsed) &&
        (parsed.Scheme == Uri.UriSchemeHttps || parsed.Scheme == Uri.UriSchemeHttp) &&
        string.IsNullOrEmpty(parsed.UserInfo)
            ? parsed.GetLeftPart(UriPartial.Authority) + "/"
            : string.Empty;

    private string ResolveQuote(DanmakuMessage message)
    {
        if (message.ReplyTo.Length == 0)
            return string.Empty;
        return _seen.TryGetValue(message.ReplyTo, out (string Nickname, string Text) origin)
            ? $"{origin.Nickname}：{origin.Text}"
            : DanmakuLocale.UnavailableQuote(_context.Language);
    }

    private void NoteSeen(DanmakuMessage message)
    {
        if (message.Id.Length == 0 || _seen.ContainsKey(message.Id))
            return;

        _seen[message.Id] = (DanmakuChip.DisplayName(message, _context.Language), message.Text);
        _seenOrder.Enqueue(message.Id);
        while (_seenOrder.Count > SeenLimit)
            _seen.Remove(_seenOrder.Dequeue());
    }

    private bool TryMarkDisplayed(string messageId)
    {
        if (!_displayedIds.Add(messageId))
            return false;
        _displayedOrder.Enqueue(messageId);
        while (_displayedOrder.Count > DisplayedDedupLimit)
            _displayedIds.Remove(_displayedOrder.Dequeue());
        return true;
    }

    // —— 初始单次填充队列（绝不循环）——

    private void PumpSeedQueue()
    {
        if (_disposed || _paused || _seedQueue.Count == 0)
        {
            StopSeedTimer();
            return;
        }
        if (_width <= 0 || _height <= 0 || _band.Height < 48)
            return;

        DanmakuMessage next = _seedQueue.Dequeue();
        TryAdd(next, isLive: false);

        if (_seedQueue.Count == 0)
        {
            StopSeedTimer();
            return;
        }

        if (_dispatcher is null)
            return;

        if (_seedTimer is null)
        {
            _seedTick = (_, _) => PumpSeedQueue();
            _seedTimer = _dispatcher.CreateTimer();
            _seedTimer.Interval = TimeSpan.FromMilliseconds(160);
            _seedTimer.IsRepeating = true;
            _seedTimer.Tick += _seedTick;
        }
        if (!_seedTimer.IsRunning)
            _seedTimer.Start();
    }

    private void StopSeedTimer()
    {
        if (_seedTimer is null)
            return;
        try
        {
            _seedTimer.Stop();
        }
        catch (Exception error) when (error is InvalidOperationException or ObjectDisposedException)
        {
            _seedTimer = null;
            _seedTick = null;
            _ = error;
        }
    }

    // —— 点赞飘心 ——

    private void SpawnHeartsForElement(FrameworkElement element, double now)
    {
        try
        {
            Point origin = element.TransformToVisual(_root).TransformPoint(new Point(0, 0));
            double width = element.ActualWidth > 0 ? element.ActualWidth : _band.Width;
            double height = element.ActualHeight > 0 ? element.ActualHeight : 48;
            SpawnHeartsAtRect(new Rect(origin.X, origin.Y, width, height), now);
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException)
        {
            _ = error;
        }
    }

    private void SpawnHeartsAtRect(Rect rect, double now)
    {
        if (!_effects)
            return;

        double zoom = _settings.FontSize / 14.0;
        double centreX = rect.X + Math.Max(20, rect.Width - 32);
        double top = rect.Y + 4;
        Windows.UI.Color heartColor = _theme.IsDark
            ? Windows.UI.Color.FromArgb(255, 0xFF, 0x72, 0x94)
            : Windows.UI.Color.FromArgb(255, 0xD6, 0x2B, 0x6C);

        double[] drifts = [-14 * zoom, 1 * zoom, 15 * zoom];
        for (int index = 0; index < drifts.Length; index++)
        {
            var heart = new TextBlock
            {
                Text = "♥",
                FontSize = 13 * zoom,
                FontFamily = new FontFamily("Segoe UI Symbol, Segoe UI"),
                Foreground = new SolidColorBrush(heartColor),
                IsHitTestVisible = false,
            };
            Canvas.SetLeft(heart, centreX + drifts[index] / 3);
            Canvas.SetTop(heart, top);
            Canvas.SetZIndex(heart, 101);
            _sparks.Children.Add(heart);

            ElementCompositionPreview.SetIsTranslationEnabled(heart, true);
            Visual visual = ElementCompositionPreview.GetElementVisual(heart);
            visual.Properties.InsertVector3("Translation", Vector3.Zero);
            visual.CenterPoint = new Vector3((float)(6.5 * zoom), (float)(6.5 * zoom), 0);

            var drift = visual.Compositor.CreateVector3KeyFrameAnimation();
            drift.InsertKeyFrame(0f, Vector3.Zero);
            drift.InsertKeyFrame(0.24f, new Vector3((float)(drifts[index] / 3), (float)(-10 * zoom), 0f));
            drift.InsertKeyFrame(1f, new Vector3((float)drifts[index], (float)(-36 * zoom), 0f));
            drift.Duration = TimeSpan.FromMilliseconds(SparkMs);
            drift.DelayTime = TimeSpan.FromMilliseconds(index * 45);
            visual.StartAnimation("Translation", drift);

            var pop = visual.Compositor.CreateVector3KeyFrameAnimation();
            pop.InsertKeyFrame(0f, new Vector3(0.55f, 0.55f, 1f));
            pop.InsertKeyFrame(0.24f, new Vector3(1f, 1f, 1f));
            pop.InsertKeyFrame(1f, new Vector3(0.72f, 0.72f, 1f));
            pop.Duration = TimeSpan.FromMilliseconds(SparkMs);
            pop.DelayTime = TimeSpan.FromMilliseconds(index * 45);
            visual.StartAnimation("Scale", pop);

            var fade = visual.Compositor.CreateScalarKeyFrameAnimation();
            fade.InsertKeyFrame(0f, 0f);
            fade.InsertKeyFrame(0.24f, 1f);
            fade.InsertKeyFrame(1f, 0f);
            fade.Duration = TimeSpan.FromMilliseconds(SparkMs);
            fade.DelayTime = TimeSpan.FromMilliseconds(index * 45);
            visual.StartAnimation("Opacity", fade);

            _sparkList.Add((heart, now + (SparkMs + index * 45) / 1000.0 + 0.35));
        }
    }

    // —— 思考中与动画工具 ——

    private void RememberBadge(DanmakuChip.ThinkingBadge badge)
    {
        if (!_thinkingBadges.Contains(badge))
            _thinkingBadges.Add(badge);
    }

    /// <summary>
    /// 气泡内徽章只写短阶段名（思考中 / 等待回复 / 输出中 / 调用工具中 / 查看技能 / 等待重试），
    /// 不再拼成「哦鲸鲸…思考中…」这种长句；文案与站点 <c>danmaku-activity.js</c> 的四语标题一致。
    /// </summary>
    private string ThinkingTextFor(string? phase)
    {
        string key = (phase ?? string.Empty).Trim().ToLowerInvariant();
        if (key.Length == 0 || !DanmakuActivity.IsKnownPhase(key) || key == "idle")
            key = "thinking";
        return DanmakuActivity.PhaseLabel(key, _context.Language);
    }

    private void RefreshThinkingChips(double now)
    {
        if (_thinking.Count == 0 || now - _thinkingPaintAt < 1.0)
            return;
        _thinkingPaintAt = now;

        foreach ((string id, ThinkingEntry state) in _thinking.ToArray())
        {
            if (now - state.UpdatedAt > ThinkingTimeoutSeconds || now - state.StartedAt > ThinkingTurnCapSeconds)
            {
                SetThinking(id, false);
                continue;
            }
            foreach (FeedEntry entry in _feedItems)
            {
                if (string.Equals(entry.Message.Id, id, StringComparison.Ordinal))
                    entry.Visual.RepaintThinking(state.Text, state.Level, state.Tps, state.Cps, state.Phase);
            }
            foreach (ScrollFlight flight in _riding)
            {
                if (string.Equals(flight.Message.Id, id, StringComparison.Ordinal))
                    flight.Visual.RepaintThinking(state.Text, state.Level, state.Tps, state.Cps, state.Phase);
            }
        }
    }

    private void SweepThinkingBadges()
    {
        for (int index = _thinkingBadges.Count - 1; index >= 0; index--)
        {
            DanmakuChip.ThinkingBadge badge = _thinkingBadges[index];
            if (!badge.Root.IsLoaded)
            {
                badge.Collapse();
                _thinkingBadges.RemoveAt(index);
                continue;
            }
            if (!badge.CanCollapse)
                continue;
            badge.Collapse();
            _thinkingBadges.RemoveAt(index);
        }
    }

    private static void AnimateLinear(Visual visual, string property, double from, double to, double seconds)
    {
        if (Math.Abs(to - from) < 0.01)
            return;
        ScalarKeyFrameAnimation animation = visual.Compositor.CreateScalarKeyFrameAnimation();
        LinearEasingFunction linear = visual.Compositor.CreateLinearEasingFunction();
        animation.InsertKeyFrame(0f, (float)from);
        animation.InsertKeyFrame(1f, (float)to, linear);
        animation.Duration = TimeSpan.FromSeconds(seconds);
        visual.StartAnimation(property, animation);
    }

    private static void AnimateScrollOpacity(Visual visual, double seconds)
    {
        double totalMs = seconds * 1000;
        ScalarKeyFrameAnimation animation = visual.Compositor.CreateScalarKeyFrameAnimation();
        animation.InsertKeyFrame(0f, 1f);
        float start = (float)Math.Clamp(1 - Math.Min(0.45, FadeOutMs / totalMs), 0.02, 0.98);
        animation.InsertKeyFrame(start, 1f);
        animation.InsertKeyFrame(1f, 0f);
        animation.Duration = TimeSpan.FromSeconds(seconds);
        visual.StartAnimation("Opacity", animation);
    }

    // —— 定期回收（只负责按寿命淡出与释放资源，永不重放）——

    private void Sweep()
    {
        if (_disposed)
            return;

        double now = _clock.Elapsed.TotalSeconds;
        double dt = _lastSweepAt > 0 ? Math.Clamp(now - _lastSweepAt, 0, 1.0) : SweepInterval.TotalSeconds;
        _lastSweepAt = now;

        PruneSparks(now);
        RefreshThinkingChips(now);
        SweepThinkingBadges();

        bool hoverHeld = _hoveredFeedCount > 0 || _contextMenuOpen;

        if (_previewActive)
        {
            if (hoverHeld)
                _previewUntil = Math.Max(_previewUntil, now + 6.0);
            else if (now >= _previewUntil)
                ExitPreview(restoreLiveDwell: true);
            return;
        }

        for (int index = _feedItems.Count - 1; index >= 0; index--)
        {
            FeedEntry entry = _feedItems[index];
            if (entry.Exiting)
            {
                if (now >= entry.RemoveAt)
                {
                    DetachFeedEntry(entry);
                    _feedItems.RemoveAt(index);
                }
                continue;
            }

            if (hoverHeld)
            {
                entry.ExpiresAt = Math.Max(entry.ExpiresAt + dt, now + 2.5);
                continue;
            }

            if (_thinking.ContainsKey(entry.Message.Id))
            {
                entry.ExpiresAt = Math.Max(entry.ExpiresAt, now + 6.0);
                continue;
            }

            if (now >= entry.ExpiresAt)
                BeginFeedExit(entry, now, 0.24);
        }

        for (int index = _riding.Count - 1; index >= 0; index--)
        {
            if (_riding[index].FinishAt > now)
                continue;
            DetachScrollFlight(_riding[index]);
            _riding.RemoveAt(index);
        }
    }

    private void PruneSparks(double now)
    {
        for (int index = _sparkList.Count - 1; index >= 0; index--)
        {
            if (_sparkList[index].RemoveAt > now)
                continue;
            try
            {
                Visual visual = ElementCompositionPreview.GetElementVisual(_sparkList[index].Element);
                visual.StopAnimation("Translation");
                visual.StopAnimation("Scale");
                visual.StopAnimation("Opacity");
                _sparks.Children.Remove(_sparkList[index].Element);
            }
            catch (Exception error) when (error is InvalidOperationException or ArgumentException)
            {
                _ = error;
            }
            _sparkList.RemoveAt(index);
        }
    }

    private void DetachFeedEntry(FeedEntry entry)
    {
        if (entry.IsHovered)
        {
            entry.IsHovered = false;
            _hoveredFeedCount = Math.Max(0, _hoveredFeedCount - 1);
        }

        try
        {
            entry.Element.Tapped -= OnChipTapped;
            entry.Element.ContextFlyout = null;
            if (entry.Visual.Thinking is { } badge)
            {
                badge.Collapse();
                _thinkingBadges.Remove(badge);
            }
            Visual visual = ElementCompositionPreview.GetElementVisual(entry.Element);
            visual.StopAnimation("Translation.Y");
            visual.StopAnimation("Opacity");
            _feedStack.Children.Remove(entry.Element);
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException)
        {
            _ = error;
        }
    }

    private void DetachScrollFlight(ScrollFlight flight)
    {
        try
        {
            flight.Element.Tapped -= OnChipTapped;
            flight.Element.ContextFlyout = null;
            if (flight.Visual.Thinking is { } badge)
            {
                badge.Collapse();
                _thinkingBadges.Remove(badge);
            }
            Visual visual = ElementCompositionPreview.GetElementVisual(flight.Element);
            visual.StopAnimation("Translation.X");
            visual.StopAnimation("Opacity");
            _scrollLayer.Children.Remove(flight.Element);
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException)
        {
            _ = error;
        }
    }

    private void ClearBoard()
    {
        StopSeedTimer();
        _seedQueue.Clear();
        _previewActive = false;
        _previewOffset = 0;
        _previewPill.Visibility = Visibility.Collapsed;
        foreach (FeedEntry entry in _feedItems)
            DetachFeedEntry(entry);
        _feedItems.Clear();
        _hoveredFeedCount = 0;

        foreach (ScrollFlight flight in _riding)
            DetachScrollFlight(flight);
        _riding.Clear();

        _sparkList.Clear();
        _sparks.Children.Clear();
        _thinkingBadges.Clear();
        for (int index = 0; index < _laneFreeAt.Count; index++)
            _laneFreeAt[index] = 0;
    }

    private static string Clip(string text)
    {
        if (text.Length <= 14)
            return text;
        int end = char.IsHighSurrogate(text[13]) ? 13 : 14;
        return string.Concat(text.AsSpan(0, end), "…");
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        if (_sweep is not null)
        {
            try
            {
                _sweep.Stop();
                if (_sweepTick is not null)
                    _sweep.Tick -= _sweepTick;
            }
            catch (Exception error) when (error is InvalidOperationException or ObjectDisposedException)
            {
                _ = error;
            }
            _sweep = null;
            _sweepTick = null;
        }

        if (_seedTimer is not null)
        {
            try
            {
                _seedTimer.Stop();
                if (_seedTick is not null)
                    _seedTimer.Tick -= _seedTick;
            }
            catch (Exception error) when (error is InvalidOperationException or ObjectDisposedException)
            {
                _ = error;
            }
            _seedTimer = null;
            _seedTick = null;
        }

        ClearBoard();
        _feedStack.Children.Clear();
        _scrollLayer.Children.Clear();
        _root.Children.Clear();
        ModerationRequested = null;
        CanModerate = false;
        _context.Log.Info($"WinUI 弹幕层已关闭（本次渲染 {_rendered} 条，丢 {_dropped} 条，峰值在屏 {_peakOnScreen} 条）");
    }
}
