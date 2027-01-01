using System.Globalization;
using System.Numerics;
using LauncherVI.Plugins;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.UI;

namespace LauncherV.Danmaku;

/// <summary>
/// WinUI 弹幕浮层外壳：账号左侧的固定入口、上拉输入栏与右侧消息流。
///
/// 交互原则：
/// <list type="bullet">
/// <item>输入栏初始收起，点击弹幕层以外的区域时收起并保留草稿；</item>
/// <item>账号旁的评论图标只切换弹幕输入栏，展开后在原位显示收起箭头；</item>
/// <item>输入栏收起时，上方弹幕流<b>保持显示</b>且继续接收实时推送，不中断不重放；</item>
/// <item>全面跟随启动器深浅主题、高对比度、主题色与 Win11 圆角 / Win10 方角。</item>
/// </list>
/// </summary>
internal sealed class DanmakuOverlay : IDisposable
{
    private enum SendLock
    {
        None,
        Muted,
        RateLimited,
        Closed,
    }

    // —— 主页 ControlPanel 几何常数（来自 MainWindow.xaml 与 MainWindow.xaml.cs） ——
    private const double CompactBreakpoint = 600;
    private const double DockMarginRight = 22;
    private const double DockMarginBottom = 22;
    private const double CompactDockMarginRight = 14;
    private const double CompactDockMarginBottom = 14;
    private const double ControlPanelHeight = 46 + 8 + 74; // 128 DIP
    private const double DockGap = 8;
    private const double BandGap = 8;
    private const double EdgePadding = 8;

    /// <summary>在线心跳间隔：与站点 <c>danmaku.js:3320</c> 的 20 秒对齐（服务端在场 TTL 是 45 秒）。</summary>
    private static readonly TimeSpan PresenceInterval = TimeSpan.FromSeconds(20);

    /// <summary>@ 候选查询的最大长度（服务端 <c>_danmaku-presence.js:12</c> 的 <c>MAX_QUERY_LENGTH = 48</c>）。</summary>
    private const int MentionQueryLimit = 48;

    private readonly IOverlayContext _context;
    private readonly DanmakuTheme _theme;

    /// <summary>宿主的身份标签工厂（主界面那枚带金属薄膜动效的），没给就退回自绘。</summary>
    private readonly IRankBadgeService? _rankBadges;
    private readonly DanmakuCanvas _board;
    private readonly DanmakuActions _actions;

    private readonly Canvas _root = new();
    private readonly long _visibilityToken;
    private readonly Canvas _boardWindow = new();
    // Anchor history to the live column, independently of the length of the repository name.
    private readonly Border _feedAnchor = new() { Width = 1, Height = 1, IsHitTestVisible = false };

    private readonly Border _dock = new();
    private readonly StackPanel _dockStack = new() { Orientation = Orientation.Vertical, Spacing = 4 };
    private readonly Border _quoteBar = new() { Visibility = Visibility.Collapsed };
    private readonly TextBlock _quoteLabel = new();
    private readonly Button _clearQuoteButton = new();
    private readonly Grid _dockRow = new() { ColumnSpacing = 3 };

    private readonly Button _historyButton = new();
    private readonly Button _styleButton = new();
    private readonly TextBox _inlineSend = new();
    private readonly Button _sendButton = new();
    private readonly Button _toggleButton = new();
    private readonly StackPanel _toggleContent = new() { Orientation = Orientation.Horizontal, Spacing = 7 };
    private readonly TextBlock _toggleLabel = new() { FontSize = 13, VerticalAlignment = VerticalAlignment.Center };
    private readonly Dictionary<string, SolidColorBrush> _bubbleBrushes = new();
    private AcrylicBrush? _bubbleGlass;

    /// <summary>历史记录保留原版上拉箭头（Segoe MDL2 / Fluent 的 \uE110）。</summary>
    private readonly FontIcon _historyIcon = new() { Glyph = "\uE81C", FontSize = 13 };
    private readonly FontIcon _styleIcon = new() { Glyph = "\uE790", FontSize = 13 };
    private readonly FontIcon _sendIcon = new() { Glyph = "\uE724", FontSize = 13 };
    private readonly FontIcon _toggleIcon = new();

    private string _defaultPlaceholder = string.Empty;
    private string _shownPlaceholder = string.Empty;

    private readonly CancellationTokenSource _lifetime = new();
    private readonly CancellationToken _cancel;
    private readonly DispatcherQueue? _dispatcher;

    private EventHandler<OverlayGeometryChangedEventArgs>? _geometryChangedHandler;
    private EventHandler? _themeChangedHandler;
    private bool _imeComposing;
    private bool _suppressMentionSearch;
    private int _historyLoadGen;
    private int _styleLoadGen;
    private int _styleSaveGen;
    private int _dockAnimGen;

    private DispatcherQueueTimer? _mentionDebounce;
    private int _mentionGeneration;
    private DispatcherQueueTimer? _lockTimer;
    private DispatcherQueueTimer? _presenceTimer;
    private IDisposable? _muteWatch;

    private bool _streamAvailable = true;
    private bool _streamConnected = true;
    private DanmakuMessage? _replyTarget;
    private bool _initialPreloaded;

    private Flyout? _styleFlyout;
    private string? _selectedColor;
    private List<string>? _selectedRankTags;
    private bool _hasSponsorTag;
    private readonly Func<long> _currentUid;
    private readonly Action _refreshNicknameBadges;
    private bool _preferencesLoaded;

    /// <summary>账号弹幕偏好（颜色 + 身份标签）的唯一读写入口，和「设置 → 账号」共用一份数据。</summary>
    private DanmakuPreferenceHub? _preferences;

    /// <summary>样式面板自己注册的重绘回调：偏好一變就把色块 / 勾选改过来，不重建整个弹层。</summary>
    private Action<DanmakuPreferencesResult>? _paintPreferences;
    private Action? _refreshSwatches;

    /// <summary>上一次保存没成功、已经排进待同步队列（界面显示"恢复后自动同步"）。</summary>
    private bool _preferencesQueued;

    /// <summary>同时打开的历史条目右键菜单数量（0 = 没有菜单开着）。</summary>
    private int _historyMenuOpen;

    private SendLock _lock = SendLock.None;
    private DateTimeOffset? _lockUntil;
    private bool _lockPermanent;
    private bool _lockCommunity;
    private string _lockReason = string.Empty;
    private string _flashNotice = string.Empty;
    private DateTimeOffset _flashUntil;
    private Flyout? _noticeFlyout;
    private TextBlock? _noticeText;
    private bool _sending;

    private double _width;
    private double _height;
    private Rect _anchorRect;
    private double _dockWidth;
    private double _dockHeight = 42;
    private readonly IWidgetOverlayLayout? _widget;
    private DanmakuDockLayout _layout;
    private bool _dockExpanded;
    private UIElement? _pressRoot;
    private readonly PointerEventHandler _windowPress;
    private bool _disposed;

    private Flyout? _historyFlyout;
    private readonly SolidColorBrush _historySurface = new();
    private readonly SolidColorBrush _historyEdge = new();
    private ScrollViewer? _historyScroll;
    private StackPanel? _historyList;
    private TextBlock? _historyStatus;
    private Button? _historyRetryButton;
    private bool _historyOpen;
    private bool _historyStartAtBottom;
    private readonly List<DanmakuMessage> _historyCache = [];

    private Popup? _mentionPopup;
    private Border? _mentionShell;
    private ScrollViewer? _mentionScroll;
    private StackPanel? _mentionList;
    private readonly List<Border> _mentionRows = [];
    private List<DanmakuMention> _mentionEntries = [];
    private int _mentionIndex = -1;
    private bool _mentionLoading;

    /// <summary>指针是否正压在艾特弹窗里（拖滚动条 / 点弹窗空白）。</summary>
    private bool _mentionPointerInside;

    /// <summary>刚才那次弹窗内指针交互的截止时刻（TickCount64 毫秒）：期间 LostFocus 不许关弹窗。</summary>
    private long _mentionPointerUntil;

    private readonly List<(long Uid, string Nickname)> _pendingMentions = [];

    // —— 输入框上方详细思考框（站点 danmaku-activity-view.js / danmaku-activity.css）——

    private readonly Border _thinkingDock = new() { Visibility = Visibility.Collapsed };
    private readonly DanmakuWhaleAnimation.WhalePlayer _thinkingWhale = new(24, 19.2);
    private readonly TextBlock _thinkingStage = new();
    private readonly Border _thinkingCountPill = new() { Visibility = Visibility.Collapsed };
    private readonly TextBlock _thinkingCountLabel = new();
    private readonly TextBlock _thinkingLineA = new();
    private readonly TextBlock _thinkingLineB = new();
    private readonly Border _thinkingDivider = new();
    private readonly TextBlock _thinkingClock = new();
    private readonly Dictionary<string, ThinkingSession> _thinking = new(StringComparer.Ordinal);
    private DispatcherQueueTimer? _thinkingClockTimer;
    private string _thinkingShownLine = string.Empty;
    private long _thinkingSlot = -1;
    private long _thinkingClockSecond = -1;
    private bool _thinkingClockStep;
    private bool _thinkingLineOnA = true;

    /// <summary>
    /// 一条正在进行的公开思考：活动载荷、本地首次登记时刻（无 activity 帧的计时基准）、
    /// 最近一帧到达时刻（125 秒兜底基准）、服务端相对本机的时钟偏移、是否来自服务端 activity 载荷，
    /// 以及本条对话专用的 <see cref="DanmakuSpeedGauge"/>（按 dsh-go 迟滞规则驱动鲸尾速率）。
    /// </summary>
    private readonly record struct ThinkingSession(
        DanmakuActivitySnapshot Activity,
        long StartedAt,
        long ReceivedAt,
        long ClockOffsetMs,
        bool HasServerActivity,
        DanmakuSpeedGauge Gauge);

    private TextBlock _thinkingLineCurrent => _thinkingLineOnA ? _thinkingLineA : _thinkingLineB;

    // —— 管理员系统（WP3）：WinUI 3 底栏盾牌入口 · 管理 Flyout（人工复核 / 禁言管理）· 待复核轻浮窗 ——

    /// <summary>底栏管理按钮外框：与历史 / 样式按钮同尺寸（30×32），右上角挂 WinUI InfoBadge 风格待复核角标。</summary>
    private readonly Grid _adminShell = new() { Visibility = Visibility.Collapsed };
    private readonly Button _adminButton = new();
    /// <summary>Segoe MDL2 / Fluent 盾牌轮廓图标（\uEA18 DefenderApp），与 ↑ / 🎨 保持同一套线条粗细与视觉风格。</summary>
    private readonly FontIcon _adminIcon = new() { Glyph = "\uEA18", FontSize = 13 };
    private readonly Border _adminBadge = new() { Visibility = Visibility.Collapsed };
    private readonly TextBlock _adminBadgeLabel = new();
    private int _adminPendingCount;

    private Flyout? _adminFlyout;
    private ScrollViewer? _adminScroll;
    private StackPanel? _adminBody;
    private Button? _adminTabReview;
    private Button? _adminTabMutes;
    private Button? _adminRefreshButton;
    private TextBlock? _adminStatus;
    private Button? _adminRetryButton;
    private bool _adminOpen;

    /// <summary>0 = 人工复核，1 = 禁言管理。</summary>
    private int _adminTab;
    private string _adminFilter = "pending";
    private int _adminGeneration;
    private bool _adminLoading;
    private string _adminError = string.Empty;

    /// <summary>面板底部的操作回执（解禁 / 放行 / 封禁成功）。刷新结束时优先恢复它，别让一次拉取把回执抹掉。</summary>
    private string _adminNote = string.Empty;
    private readonly List<DanmakuWordReview> _adminReviews = [];
    private readonly List<DanmakuMuteRecord> _adminMutes = [];

    /// <summary>已知的待复核队列（SSE 单条 + 轮询快照，去重后就是角标上的数字）。</summary>
    private readonly Dictionary<string, DanmakuWordReview> _pendingReviews = new(StringComparer.Ordinal);

    /// <summary>已经有过一次完整快照：之后才知道哪条是「新到的」（首次快照不弹提示）。</summary>
    private bool _pendingReviewsKnown;

    /// <summary>待复核轻浮窗：只在管理 Flyout 关着、且真有新记录时出现，一层让位在思考框之上。</summary>
    private readonly Border _reviewPeek = new() { Visibility = Visibility.Collapsed };
    private TextBlock? _reviewPeekTitle;
    private TextBlock? _reviewPeekAuthor;
    private TextBlock? _reviewPeekBody;
    private DanmakuWordReview? _reviewPeekRecord;

    private DanmakuModerationStream? _moderationStream;
    private readonly Dictionary<string, DanmakuReceipt> _receipts = new(StringComparer.Ordinal);
    private int _receiptGeneration;
    private bool CanReadReceipts => !_disposed && _actions.IsSignedIn && _actions.CanModerate && _actions.TrustedStream &&
        _actions.StaffRole is "owner" or "admin" or "moderator";
    private DanmakuModerationDialog? _moderationDialog;
    private bool _moderationBusy;

    /// <summary>心跳里每三拍（约 60 秒）对一次 status：权限被撤销时不用等下次打开面板才收手。</summary>
    private int _presenceStatusTick;

    private readonly Dictionary<string, DanmakuChip.ChipVisual> _historyVisuals = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (string Nickname, string Text)> _historyQuotes = new(StringComparer.Ordinal);

    internal DanmakuOverlay(IOverlayContext context, DanmakuTheme theme, DanmakuCanvas board,
        DanmakuActions actions, IRankBadgeService? rankBadges, Func<long> currentUid, Action refreshNicknameBadges)
    {
        _context = context;
        _theme = theme;
        _rankBadges = rankBadges;
        _currentUid = currentUid;
        _refreshNicknameBadges = refreshNicknameBadges;
        _board = board;
        _actions = actions;
        _cancel = _lifetime.Token;
        _dispatcher = DispatcherQueue.GetForCurrentThread();

        _width = Math.Max(0, context.Width);
        _height = Math.Max(0, context.Height);
        _anchorRect = context.AnchorRect;
        _widget = context as IWidgetOverlayLayout;
        // 展开是本次输入的临时状态，旧版 dockExpanded 不再决定下次启动时的布局。
        _windowPress = (_, args) => OnWindowPress(args.OriginalSource as DependencyObject);
        _root.Loaded += (_, _) => WatchOutsidePress(_dockExpanded);
        _visibilityToken = _root.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, OnRootVisibilityChanged);
        _root.Unloaded += (_, _) =>
        {
            WatchOutsidePress(false);
        };
        _adminFilter = ReadAdminFilter();

        _root.Width = _width;
        _root.Height = _height;
        _root.Children.Add(_boardWindow);
        _root.Children.Add(_feedAnchor);
        _boardWindow.Children.Add(_board.Root);

        _theme.Attach(_root);
        _themeChangedHandler = (_, _) =>
        {
            ApplyTheme();
            if (!_disposed) LayoutEverything();
        };
        _theme.Changed += _themeChangedHandler;

        _board.BubbleTapped += OnBubbleTapped;
        _board.QuoteRequested += OnQuoteRequested;
        _actions.AccountChanged += OnAccountChanged;
        _actions.ModerationCapabilityChanged += OnModerationCapabilityChanged;
        _board.ModerationRequested += OnCanvasModerationRequested;
        _board.CanModerate = _actions.CanModerate;
        _board.Receipts = CanReadReceipts ? _receipts : null;

        _preferences = new DanmakuPreferenceHub(_actions, context.Log);
        _preferences.Changed += OnPreferencesChanged;

        BuildDock();
        ElementCompositionPreview.SetIsTranslationEnabled(_dock, true);
        _root.Children.Add(_dock);
        _root.Children.Add(_toggleButton);
        BuildThinkingDock();
        _root.Children.Add(_thinkingDock);
        BuildReviewPeek();
        _root.Children.Add(_reviewPeek);

        _muteWatch = _actions.Mutes.Observe(OnMuteChanged);

        _geometryChangedHandler = (_, args) => OnGeometryChanged(args);
        context.GeometryChanged += _geometryChangedHandler;
        if (_widget is not null) _widget.WidgetLayoutChanged += OnWidgetLayoutChanged;

        ApplyTheme();
        ApplyDockVisualState(_dockExpanded);
        RefreshSendAvailability();
        LayoutEverything();

        context.SetHitTestVisible(true);
        StartPresenceTimer();
        _ = InitialLoadAsync();

        _context.Log.Info($"WinUI 弹幕外壳就位：{_width:0}×{_height:0} · 输入栏 {(_dockExpanded ? "展开" : "收起")} · 弹幕流常显");
    }

    internal FrameworkElement Root => _root;
    internal bool DockExpanded => _dockExpanded;

    // Keyboard navigation can hide the overlay without a pointer press. Flyouts
    // and @ suggestions have their own popup trees outside the page transition.
    private void OnRootVisibilityChanged(DependencyObject sender, DependencyProperty property)
    {
        if (_disposed || _root.Visibility == Visibility.Visible) return;
        HidePanel(_historyFlyout);
        if (_dockExpanded)
            SetDockExpanded(false);
        else
        {
            // A collapse may still have a completion callback waiting to restore focus.
            if (_dock.Visibility == Visibility.Visible)
            {
                CancelDockAnimation();
                ApplyDockVisualState(false);
            }
            // The context menu can open these even with the editor closed.
            HidePanel(_styleFlyout);
            HidePanel(_adminFlyout);
        }
    }

    /// <summary>展开 / 收起输入栏（带 Composition 贝塞尔曲线动效；绝不隐藏、暂停或重放上方弹幕流）。</summary>
    internal void SetDockExpanded(bool expanded, bool playSound = false, bool moveFocus = false)
    {
        if (_disposed || _dockExpanded == expanded || (expanded && _root.Visibility != Visibility.Visible))
            return;

        _dockExpanded = expanded;
        ApplyBubbleTheme(_theme.ControlRadius());
        WatchOutsidePress(expanded);
        if (playSound)
            _context.PlaySound(expanded ? "selected" : "back");

        if (!expanded)
        {
            // 文本、引用和已选 @ 与输入栏一起隐藏，重新展开后可以继续编辑。
            _quoteBar.Visibility = Visibility.Collapsed;
            CloseMentionPopup();
            HideNoticePopup();
            HidePanel(_styleFlyout);
            HidePanel(_adminFlyout);
        }

        bool animate = _root.Visibility == Visibility.Visible && _context.Settings.GetFlag(DanmakuCanvas.EffectsSettingKey, true) &&
            DanmakuWhaleAnimation.SystemAnimationsEnabled && _toggleButton.IsLoaded;
        if (!animate)
        {
            CancelDockAnimation();
            ApplyDockVisualState(expanded);
            RefreshSendAvailability();
            LayoutEverything();
            UpdateThinkingDockVisibility();
            if (moveFocus)
                FocusDockAfterTransition(expanded);
            _context.Log.Info(expanded ? "弹幕输入栏已展开" : "弹幕输入栏已收起（弹幕保持显示）");
            return;
        }

        AnimateDock(expanded, moveFocus);
        UpdateThinkingDockVisibility();
        if (expanded && moveFocus)
            FocusDockAfterTransition(expanded: true);

        _context.Log.Info(expanded ? "弹幕输入栏展开（贝塞尔动效）" : "弹幕输入栏收起（贝塞尔动效，弹幕保持显示）");
    }

    private void WatchOutsidePress(bool watch)
    {
        var root = watch && !_disposed ? _root.XamlRoot?.Content : null;
        if (ReferenceEquals(_pressRoot, root))
            return;
        _pressRoot?.RemoveHandler(UIElement.PointerPressedEvent, _windowPress);
        _pressRoot = root;
        _pressRoot?.AddHandler(UIElement.PointerPressedEvent, _windowPress, handledEventsToo: true);
    }

    private void OnWindowPress(DependencyObject? source)
    {
        // 只观察主窗口内的按下，不吞掉按钮事件或抢回焦点。弹幕层内的操作以及
        // 独立 Popup 树中的候选、历史和菜单都不会触发收起。
        for (var node = source; node is not null; node = VisualTreeHelper.GetParent(node))
        {
            if (ReferenceEquals(node, _root) || ReferenceEquals(node, _mentionShell))
                return;
            if (ReferenceEquals(node, _pressRoot))
            {
                SetDockExpanded(false, playSound: true);
                return;
            }
        }
    }

    private void FocusDockAfterTransition(bool expanded)
    {
        TryPostToUi(() =>
        {
            if (_disposed || _root.Visibility != Visibility.Visible || _dockExpanded != expanded)
                return;
            Control target = expanded
                ? (_inlineSend.IsEnabled ? (Control)_inlineSend : _toggleButton)
                : _toggleButton;
            if (target.Visibility == Visibility.Visible && target.IsEnabled)
                target.Focus(FocusState.Programmatic);
        });
    }

    internal void ApplySettings()
    {
        if (_disposed)
            return;
        SyncReceiptAccess();
        RefreshSendAvailability();
        ApplyTheme();
        LayoutEverything();
        UpdateThinkingDockVisibility();
    }

    // —— Composition 贝塞尔展开 / 收起动效 ——

    private void CancelDockAnimation()
    {
        _dockAnimGen++;
        var visual = ElementCompositionPreview.GetElementVisual(_dock);
        visual.StopAnimation("Opacity");
        visual.StopAnimation("Translation.Y");
        visual.Clip = null;
        visual.Opacity = 1;
        visual.Properties.InsertVector3("Translation", Vector3.Zero);
    }

    // The toggle lives outside the animated surface and keeps its hit target throughout.
    private void AnimateDock(bool expand, bool moveFocus)
    {
        CancelDockAnimation();
        int generation = _dockAnimGen;
        if (expand)
        {
            ApplyDockVisualState(true);
            RefreshSendAvailability();
        }
        LayoutEverything();

        void Finish()
        {
            if (_disposed || generation != _dockAnimGen) return;
            CancelDockAnimation();
            if (expand) return;
            ApplyDockVisualState(false);
            RefreshSendAvailability();
            LayoutEverything();
            if (moveFocus) FocusDockAfterTransition(expanded: false);
        }

        try
        {
            var visual = ElementCompositionPreview.GetElementVisual(_dock);
            var compositor = visual.Compositor;
            var clip = compositor.CreateInsetClip();
            visual.Clip = clip;
            var ease = expand
                ? compositor.CreateCubicBezierEasingFunction(new Vector2(.1f, .9f), new Vector2(.2f, 1))
                : compositor.CreateCubicBezierEasingFunction(new Vector2(.4f, 0), new Vector2(.8f, .2f));
            var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
            batch.Completed += (_, _) => Finish();
            void Animate(CompositionObject target, string property, float closed, float open, bool reverseOnCollapse = true)
            {
                var movement = compositor.CreateScalarKeyFrameAnimation();
                bool reverse = !expand && reverseOnCollapse;
                movement.InsertKeyFrame(0, reverse ? open : closed);
                movement.InsertKeyFrame(1, reverse ? closed : open, ease);
                movement.Duration = TimeSpan.FromMilliseconds(expand ? 220 : 155);
                target.StartAnimation(property, movement);
            }
            Animate(clip, "TopInset", (float)_dockHeight, 0);
            Animate(visual, "Translation.Y", 8, 0);
            Animate(visual, "Opacity", 0, 1);
            Animate(ElementCompositionPreview.GetElementVisual(_toggleContent), "Opacity", .45f, 1, reverseOnCollapse: false);
            batch.End();
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException
            or System.Runtime.InteropServices.COMException)
        {
            Finish();
        }
    }

    // —— 主题同步 ——

    private void ApplyTheme()
    {
        if (_disposed)
            return;

        FontFamily iconFont = _theme.IconFont;
        CornerRadius cardRadius = _theme.CardRadius();
        CornerRadius controlRadius = _theme.ControlRadius();
        CornerRadius smallRadius = _theme.SmallRadius();

        var clear = new SolidColorBrush(Colors.Transparent);
        var widget = _theme.Widget;
        var fill = widget is null ? null : new SolidColorBrush(widget.Fill);
        var frame = widget?.Frame();
        var text = _theme.ControlText;
        var muted = _theme.ControlMuted;
        _dock.Background = widget?.Glass == true ? new SolidColorBrush(widget.OuterFill) :
            fill ?? (_theme.IsHighContrast ? _theme.SurfaceBrush
            : new SolidColorBrush(DanmakuTheme.WithAlpha(_theme.MessageSurface, 241)));
        _dock.BorderBrush = frame ?? (_theme.IsHighContrast ? _theme.LineBrush
            : new SolidColorBrush(DanmakuTheme.WithAlpha(_theme.TextColor, 35)));
        _dock.BorderThickness = widget?.FrameWidth ?? new Thickness(1);
        _dock.Padding = widget?.Bevel == true ? new Thickness(4, 4, 3, 3) : new Thickness(4);
        _dock.CornerRadius = cardRadius;

        ApplyThinkingDockTheme();
        ApplyModerationTheme();
        _refreshSwatches?.Invoke();

        foreach (FontIcon icon in new[] { _historyIcon, _styleIcon, _adminIcon, _sendIcon, _toggleIcon })
            icon.FontFamily = iconFont;

        var dockRadius = controlRadius;
        var actionFill = fill ?? (_theme.IsHighContrast ? _theme.SurfaceBrush : clear);
        var actionLine = frame ?? (_theme.IsHighContrast ? _theme.LineBrush
            : new SolidColorBrush(DanmakuTheme.WithAlpha(_theme.TextColor, 38)));
        var hoverFill = _theme.IsHighContrast ? _theme.SurfaceHoverBrush
            : new SolidColorBrush(DanmakuTheme.WithAlpha(_theme.TextColor, 22));
        var pressedFill = _theme.IsHighContrast ? _theme.SurfacePressedBrush
            : new SolidColorBrush(DanmakuTheme.WithAlpha(_theme.TextColor, 32));
        foreach (Button button in new[] { _historyButton, _styleButton, _adminButton })
        {
            button.Background = actionFill;
            button.BorderBrush = frame ?? (_theme.IsHighContrast ? _theme.LineBrush : clear);
            button.BorderThickness = widget?.FrameWidth ?? new Thickness(_theme.IsHighContrast ? 1 : 0);
            button.CornerRadius = dockRadius;
            button.Foreground = text;
            if (widget is null)
            {
                button.Resources["ButtonBackgroundPointerOver"] = hoverFill;
                button.Resources["ButtonBackgroundPressed"] = pressedFill;
                button.Resources["ButtonForegroundPointerOver"] = text;
                button.Resources["ButtonForegroundPressed"] = text;
            }
            _theme.ApplyControlStates(button);
        }
        ApplyBubbleTheme(dockRadius);

        _inlineSend.CornerRadius = dockRadius;
        _inlineSend.BorderThickness = new Thickness(1);
        _inlineSend.BorderBrush = actionLine;
        _inlineSend.Foreground = text;
        _inlineSend.PlaceholderForeground = muted;
        _inlineSend.Background = fill ?? (_theme.IsHighContrast ? _theme.SurfaceBrush
            : new SolidColorBrush(DanmakuTheme.WithAlpha(_theme.SurfaceColor, 165)));
        _theme.ApplyControlStates(_inlineSend);

        _sendButton.CornerRadius = dockRadius;
        _sendButton.Background = fill ?? _theme.AccentBrush;
        _sendButton.BorderBrush = frame ?? _theme.LaunchBorderBrush;
        _sendButton.BorderThickness = widget?.FrameWidth ?? new Thickness(1);
        _sendButton.Foreground = widget is null ? _theme.AccentLabelBrush : text;
        _sendIcon.Foreground = _sendButton.IsEnabled ? _sendButton.Foreground : muted;
        if (widget is null)
        {
            _sendButton.Resources["ButtonBackgroundPointerOver"] = _theme.LaunchHoverBrush;
            _sendButton.Resources["ButtonBackgroundPressed"] = _theme.LaunchPressedBrush;
            _sendButton.Resources["ButtonBackgroundDisabled"] = hoverFill;
            _sendButton.Resources["ButtonBorderBrushDisabled"] = clear;
            _sendButton.Resources["ButtonBorderBrushPointerOver"] = _theme.LaunchBorderBrush;
            _sendButton.Resources["ButtonBorderBrushPressed"] = _theme.LaunchPressedBrush;
            _sendButton.Resources["ButtonForegroundPointerOver"] = _sendButton.Foreground;
            _sendButton.Resources["ButtonForegroundPressed"] = _sendButton.Foreground;
            _sendButton.Resources["ButtonForegroundDisabled"] = muted;
        }
        _theme.ApplyControlStates(_sendButton);

        _quoteBar.Background = fill ?? _theme.BadgeBrush;
        _quoteBar.BorderBrush = widget is null ? _theme.AccentBrush : _theme.ControlAccent;
        _quoteBar.CornerRadius = _theme.QuoteRadius();
        _quoteLabel.Foreground = widget is null ? _theme.BadgeLabelBrush : text;
        _clearQuoteButton.Foreground = _quoteLabel.Foreground;
        _clearQuoteButton.CornerRadius = smallRadius;
        _theme.ApplyControlStates(_clearQuoteButton);

        ApplyMentionTheme();

        _historySurface.Color = widget?.OuterFill ?? _theme.MessageSurface;
        _historyEdge.Color = widget?.Line ?? (_theme.IsHighContrast ? _theme.LineColor : DanmakuTheme.WithAlpha(_theme.TextColor, 38));
        if (_historyFlyout is not null)
        {
            foreach (DanmakuChip.ChipVisual visual in _historyVisuals.Values)
                visual.ApplyTheme(_theme, 1.0);
        }
        ApplyHistoryTheme();

        _board.ApplyTheme();
    }

    private void ApplyHistoryTheme()
    {
        var widget = _theme.Widget;
        if (_historyStatus is not null) _historyStatus.Foreground = _theme.ControlMuted;
        if (_historyRetryButton is { } retry)
        {
            retry.CornerRadius = _theme.SmallRadius();
            retry.BorderBrush = widget?.Frame() ?? _theme.LineBrush;
            retry.Foreground = _theme.ControlAccent;
            _theme.ApplyControlStates(retry);
        }

        // The flyout owns its presenter and seals its Style on first use. Update this
        // instance without closing the history, losing focus or resetting scroll position.
        if (_historyFlyout?.Content is not FrameworkElement { IsLoaded: true } content) return;
        for (var parent = VisualTreeHelper.GetParent(content); parent != null; parent = VisualTreeHelper.GetParent(parent))
        {
            if (parent is not FlyoutPresenter panel) continue;
            panel.CornerRadius = _theme.ControlRadius();
            panel.BorderBrush = widget?.Frame() ?? _historyEdge;
            panel.BorderThickness = widget?.FrameWidth ?? new Thickness(1);
            const double inset = DanmakuDockLayout.HistoryInset;
            panel.Padding = widget?.Bevel == true ? new Thickness(inset, inset, inset - 1, inset - 1) : new Thickness(inset);
            break;
        }
    }

    private Brush BubbleMaterial(DanmakuTheme.WidgetPaint widget, bool active)
    {
        Color color = active ? widget.Hover : widget.Fill;
        if (widget.Glass)
        {
            try
            {
                // A single acrylic layer for the entry. No compositor resources per message.
                var brush = _bubbleGlass ??= new AcrylicBrush();
                brush.TintColor = color;
                brush.FallbackColor = DanmakuTheme.WithAlpha(color, 255);
                brush.TintOpacity = active ? .86 : .79;
                brush.TintLuminosityOpacity = _theme.IsDark ? .84 : .90;
                return brush;
            }
            catch (Exception error) when (error is InvalidOperationException or ArgumentException or System.Runtime.InteropServices.COMException)
            {
                _bubbleGlass = null;
            }
        }
        return new SolidColorBrush(color);
    }

    private void ApplyBubbleTheme(CornerRadius radius)
    {
        // The same accessible button is used with and without its optional label.
        bool highContrast = _theme.IsHighContrast;
        bool dark = _theme.IsDark;
        var widget = _theme.Widget;
        Color ink = widget?.Ink ?? (highContrast ? _theme.TextColor : dark ? Colors.White : Colors.Black);
        Color paper = widget?.Fill ?? (highContrast ? _theme.SurfaceColor : dark ? Colors.Black : Colors.White);
        bool active = _dockExpanded && !highContrast;
        Color tint = active ? _theme.AccentStrongColor : ink;
        Color glyph = widget is not null ? active ? widget.Accent : widget.Ink : active
            ? DanmakuTheme.ReadableAccent(tint, DanmakuTheme.Mix(_theme.SurfaceColor, tint, .2), _theme.TextColor)
            : _theme.TextColor;
        _toggleIcon.Glyph = _dockExpanded ? "\uE70D" : "\uE90A"; // ChevronDown / Comment
        _toggleLabel.Text = DanmakuLocale.DockLabel(_context.Language, _dockExpanded);
        _toggleButton.CornerRadius = radius;
        _toggleButton.BorderThickness = widget?.FrameWidth ?? new Thickness(1);
        if (widget?.Glass != true) _bubbleGlass = null;
        _toggleButton.Background = widget is not null ? BubbleMaterial(widget, active)
            : highContrast ? _theme.SurfaceBrush
            : new SolidColorBrush(DanmakuTheme.WithAlpha(tint, active ? (byte)40 : (byte)19));
        _toggleButton.BorderBrush = widget?.Frame(active) ?? (highContrast ? _theme.TextBrush
            : new SolidColorBrush(DanmakuTheme.WithAlpha(tint, active ? (byte)60 : (byte)28)));
        _toggleButton.Foreground = active || widget is not null ? new SolidColorBrush(glyph) : _theme.TextBrush;
        _toggleButton.FocusVisualPrimaryBrush = widget is not null ? _theme.ControlAccent :
            highContrast ? _theme.FocusBrush : new SolidColorBrush(ink);
        _toggleButton.FocusVisualSecondaryBrush = highContrast ? _theme.FocusHaloBrush : new SolidColorBrush(paper);

        // Keep the same brush instances when a repository changes under the pointer.
        void StateBrush(string key, Color color)
        {
            // Resource lookup can return a read-only system theme brush. Only mutate our own instances.
            if (_bubbleBrushes.TryGetValue(key, out var brush))
                brush.Color = color;
            else
                _toggleButton.Resources[key] = _bubbleBrushes[key] = new SolidColorBrush(color);
        }
        StateBrush("ButtonBackgroundPointerOver", widget?.Hover ?? (highContrast ? ink
            : DanmakuTheme.WithAlpha(tint, active ? (byte)52 : (byte)32)));
        StateBrush("ButtonBackgroundPressed", widget?.Pressed ?? (highContrast ? paper
            : DanmakuTheme.WithAlpha(tint, active ? (byte)64 : (byte)43)));
        StateBrush("ButtonBorderBrushPointerOver", widget?.Accent ?? (highContrast ? ink : DanmakuTheme.WithAlpha(tint, 48)));
        StateBrush("ButtonBorderBrushPressed", widget?.Ink ?? (highContrast ? ink : DanmakuTheme.WithAlpha(tint, 32)));
        StateBrush("ButtonForegroundPointerOver", highContrast ? paper : glyph);
        StateBrush("ButtonForegroundPressed", glyph);
        string hint = _dockExpanded ? DanmakuLocale.CollapseDockTooltip(_context.Language)
            : DanmakuLocale.ExpandDockTooltip(_context.Language);
        AutomationProperties.SetName(_toggleButton, hint);
        ToolTipService.SetToolTip(_toggleButton, hint);
    }

    // —— 构建 WinUI 紧凑输入栏 ——

    private void BuildDock()
    {
        string lang = _context.Language;

        _dockRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); // 0 历史
        _dockRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); // 1 样式
        _dockRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); // 2 管理（仅管理员）
        _dockRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) }); // 3 输入框
        _dockRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); // 4 发送

        ConfigureSubtleIconButton(_historyButton, _historyIcon, "DanmakuHistoryButton",
            Text("pluginsDanmakuHistory", DanmakuLocale.HistoryTitle(lang)),
            DanmakuLocale.HistoryTitle(lang));
        _historyButton.Click += (_, _) =>
        {
            _context.PlaySound("selected");
            ShowHistory();
        };

        ConfigureSubtleIconButton(_styleButton, _styleIcon, "DanmakuStyleButton",
            Text("pluginsDanmakuStyle", DanmakuLocale.StyleTitle(lang)),
            DanmakuLocale.StyleTitle(lang));
        _styleButton.Click += (_, _) =>
        {
            _context.PlaySound("selected");
            ShowStyleFlyout();
        };

        BuildAdminEntry(lang);

        _defaultPlaceholder = Text("pluginsDanmakuSendPlaceholder", "发一条弹幕（1–60 字）");
        _shownPlaceholder = _defaultPlaceholder;
        _inlineSend.PlaceholderText = _defaultPlaceholder;
        _inlineSend.MinWidth = 64;
        _inlineSend.MinHeight = 32;
        _inlineSend.Height = 32;
        _inlineSend.FontSize = 12.5;
        _inlineSend.Padding = new Thickness(8, 5, 8, 5);
        _inlineSend.BorderThickness = new Thickness(1);
        _inlineSend.Resources["LauncherVI.Mention.Busy"] = (Func<bool>)(() =>
            _mentionDebounce?.IsRunning == true || _mentionLoading || _mentionEntries.Any(m => m.Available));
        _inlineSend.Resources["LauncherVI.Mention.Read"] = (Func<(int, int, string[], bool[])>)(() =>
            (_mentionGeneration, _mentionIndex, _mentionEntries.Select(m => m.Nickname).ToArray(),
                _mentionEntries.Select(m => m.Available).ToArray()));
        _inlineSend.Resources["LauncherVI.Mention.Select"] = (Action<int, int>)((generation, index) =>
        {
            if (_disposed || !_dockExpanded || generation != _mentionGeneration) return;
            if (index == -1) CloseMentionPopup();
            else if ((uint)index < (uint)_mentionEntries.Count && _mentionEntries[index].Available)
                InsertMention(_mentionEntries[index]);
        });
        _inlineSend.SelectionChanged += (_, _) =>
        {
            if (!_suppressMentionSearch && _root.Resources.ContainsKey("LauncherVI.Danmaku.Offscreen"))
                ScheduleMentionSearch();
        };
        _inlineSend.AcceptsReturn = false;
        _inlineSend.VerticalAlignment = VerticalAlignment.Center;
        _inlineSend.HorizontalAlignment = HorizontalAlignment.Stretch;
        AutomationProperties.SetAutomationId(_inlineSend, "DanmakuSendInput");
        AutomationProperties.SetName(_inlineSend, Text("pluginsDanmakuSend", DanmakuLocale.SendLabel(lang)));
        _inlineSend.TextCompositionStarted += (_, _) => _imeComposing = true;
        _inlineSend.TextCompositionEnded += (_, _) => _imeComposing = false;
        _inlineSend.LostFocus += (_, _) =>
        {
            // 鼠标点候选行 / 拖滚动条时 TextBox 会先丢焦点：焦点还在弹窗里、或者刚刚才在弹窗里
            // 按过指针（滚动条拖动期间焦点可能已经回到别处），都不能据此把弹窗收掉。
            // 真点了外面（下一次 LostFocus 或空查询）才关。
            if (_disposed || MentionPopupHasFocus() || MentionPointerActive())
                return;
            CloseMentionPopup();
        };
        _inlineSend.TextChanged += (_, _) =>
        {
            UpdateSendButton();
            if (!_suppressMentionSearch)
            {
                // Deleting a selected token also cancels the broadcast intent. Retyping it is just text.
                string draft = _inlineSend.Text ?? "";
                _pendingMentions.RemoveAll(m => !draft.Contains("@" + m.Nickname, StringComparison.Ordinal));
                ScheduleMentionSearch();
            }
        };
        _inlineSend.KeyDown += async (_, args) =>
        {
            if (_disposed || _imeComposing)
                return;
            try
            {
                bool popupOpen = _mentionPopup is { IsOpen: true };
                switch (args.Key)
                {
                    case Windows.System.VirtualKey.Down when popupOpen:
                        MoveMention(1);
                        _context.PlaySound("select");
                        args.Handled = true;
                        return;
                    case Windows.System.VirtualKey.Up when popupOpen:
                        MoveMention(-1);
                        _context.PlaySound("select");
                        args.Handled = true;
                        return;
                    case Windows.System.VirtualKey.Escape when popupOpen:
                        CloseMentionPopup();
                        _context.PlaySound("back");
                        args.Handled = true;
                        return;
                    case Windows.System.VirtualKey.Escape when _replyTarget is not null:
                        ClearReplyTarget();
                        _context.PlaySound("back");
                        args.Handled = true;
                        return;
                    case Windows.System.VirtualKey.Enter:
                        args.Handled = true;
                        if (popupOpen && _mentionIndex >= 0 && _mentionIndex < _mentionEntries.Count &&
                            _mentionEntries[_mentionIndex].Available)
                        {
                            _context.PlaySound("selected");
                            InsertMention(_mentionEntries[_mentionIndex]);
                            return;
                        }
                        CloseMentionPopup();
                        _context.PlaySound("selected");
                        await SendInlineAsync(refocusInput: true).ConfigureAwait(true);
                        return;
                }
            }
            catch (Exception error)
            {
                _context.Log.Error("输入框按键处理失败", error);
            }
        };

        _sendButton.Content = _sendIcon;
        _sendButton.Width = 34;
        _sendButton.Height = 32;
        _sendButton.MinWidth = 34;
        _sendButton.MinHeight = 32;
        _sendButton.Padding = new Thickness(0);
        _sendButton.BorderThickness = new Thickness(0);
        _sendButton.HorizontalContentAlignment = HorizontalAlignment.Center;
        _sendButton.VerticalContentAlignment = VerticalAlignment.Center;
        _sendButton.UseSystemFocusVisuals = true;
        AutomationProperties.SetAutomationId(_sendButton, "DanmakuSendButton");
        AutomationProperties.SetName(_sendButton, Text("pluginsDanmakuSend", DanmakuLocale.SendLabel(lang)));
        ToolTipService.SetToolTip(_sendButton, Text("pluginsDanmakuSend", DanmakuLocale.SendLabel(lang)));
        _sendButton.Click += async (_, _) =>
        {
            if (_disposed)
                return;
            try
            {
                _context.PlaySound("selected");
                await SendInlineAsync().ConfigureAwait(true);
            }
            catch (Exception error)
            {
                _context.Log.Error("发送按钮处理失败", error);
            }
        };

        _toggleButton.BorderThickness = new Thickness(1);
        _toggleButton.Padding = new Thickness(0);
        _toggleIcon.VerticalAlignment = VerticalAlignment.Center;
        _toggleContent.Children.Add(_toggleIcon);
        _toggleContent.Children.Add(_toggleLabel);
        _toggleButton.Content = _toggleContent;
        _toggleButton.HorizontalContentAlignment = HorizontalAlignment.Center;
        _toggleButton.VerticalContentAlignment = VerticalAlignment.Center;
        _toggleButton.UseSystemFocusVisuals = true;
        _toggleButton.IsTabStop = true;
        AutomationProperties.SetAutomationId(_toggleButton, "DanmakuBubbleButton");
        _toggleButton.Click += (_, _) => SetDockExpanded(!_dockExpanded, playSound: true, moveFocus: true);
        _toggleButton.PreviewKeyDown += OnDockPreviewKeyDown;
        _toggleButton.PointerWheelChanged += OnDockPointerWheelChanged;
        _toggleButton.ContextFlyout = BuildToggleContextMenu();

        Grid.SetColumn(_historyButton, 0);
        Grid.SetColumn(_styleButton, 1);
        Grid.SetColumn(_adminShell, 2);
        Grid.SetColumn(_inlineSend, 3);
        Grid.SetColumn(_sendButton, 4);

        _dockRow.Children.Add(_historyButton);
        _dockRow.Children.Add(_styleButton);
        _dockRow.Children.Add(_adminShell);
        _dockRow.Children.Add(_inlineSend);
        _dockRow.Children.Add(_sendButton);

        var quoteGrid = new Grid { ColumnSpacing = 6 };
        quoteGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        quoteGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _quoteLabel.FontSize = 11.5;
        _quoteLabel.TextTrimming = TextTrimming.CharacterEllipsis;
        _quoteLabel.MaxLines = 1;
        _quoteLabel.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(_quoteLabel, 0);
        quoteGrid.Children.Add(_quoteLabel);

        _clearQuoteButton.Content = "×";
        _clearQuoteButton.FontSize = 12;
        _clearQuoteButton.Padding = new Thickness(5, 0, 5, 0);
        _clearQuoteButton.MinWidth = 20;
        _clearQuoteButton.MinHeight = 20;
        _clearQuoteButton.BorderThickness = new Thickness(0);
        _clearQuoteButton.Background = new SolidColorBrush(Colors.Transparent);
        _clearQuoteButton.VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetAutomationId(_clearQuoteButton, "DanmakuClearQuoteButton");
        AutomationProperties.SetName(_clearQuoteButton, DanmakuLocale.ClearQuoteLabel(lang));
        _clearQuoteButton.Click += (_, _) =>
        {
            _context.PlaySound("back");
            ClearReplyTarget();
        };
        Grid.SetColumn(_clearQuoteButton, 1);
        quoteGrid.Children.Add(_clearQuoteButton);

        _quoteBar.BorderThickness = new Thickness(2.5, 0, 0, 0);
        _quoteBar.Padding = new Thickness(7, 3, 3, 3);
        _quoteBar.Child = quoteGrid;

        _dockStack.Children.Add(_quoteBar);
        _dockRow.MinHeight = 32;
        _dockStack.Children.Add(_dockRow);

        _dock.Child = _dockStack;
        _dock.Padding = new Thickness(4);
        _dock.BorderThickness = new Thickness(1);
        _dock.PreviewKeyDown += OnDockPreviewKeyDown;
        _dock.PointerWheelChanged += OnDockPointerWheelChanged;
        AutomationProperties.SetAutomationId(_dock, "DanmakuDock");

        if (_dispatcher is not null)
        {
            _mentionDebounce = _dispatcher.CreateTimer();
            // 140ms 防抖：与站点 danmaku-mentions.js 的 SEARCH_DELAY 一致（原来 220ms 偏慢）。
            _mentionDebounce.Interval = TimeSpan.FromMilliseconds(140);
            _mentionDebounce.IsRepeating = false;
            _mentionDebounce.Tick += OnMentionDebounceElapsed;

            _lockTimer = _dispatcher.CreateTimer();
            _lockTimer.Interval = TimeSpan.FromSeconds(1);
            _lockTimer.IsRepeating = true;
            _lockTimer.Tick += OnLockTick;

            _presenceTimer = _dispatcher.CreateTimer();
            _presenceTimer.Interval = PresenceInterval;
            _presenceTimer.IsRepeating = true;
            _presenceTimer.Tick += OnPresenceTick;
        }
    }

    // —— 输入框上方详细思考框 ——

    /// <summary>
    /// 对齐站点截图 3 的浮动详细思考栏：
    /// <code>
    /// ┌────────────────────────────────────────────────────┐
    /// │ [🐋 24×19]  思考中  [×2]     │    本轮 0:01        │
    /// │             把容易混淆的事分开                     │
    /// └────────────────────────────────────────────────────┘
    /// </code>
    /// 左鲸尾、中两行（阶段标题 + 4 秒轮播副标题）、竖分隔线、右侧等宽数字计时（点击切换本轮 / 本步）。
    /// </summary>
    private void BuildThinkingDock()
    {
        _thinkingWhale.SetInk(_theme.TextColor);

        var labelRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _thinkingStage.FontSize = 13;
        _thinkingStage.FontWeight = FontWeights.SemiBold;
        _thinkingStage.TextTrimming = TextTrimming.CharacterEllipsis;
        _thinkingStage.MaxLines = 1;
        _thinkingStage.TextWrapping = TextWrapping.NoWrap;
        _thinkingStage.VerticalAlignment = VerticalAlignment.Center;
        _thinkingCountLabel.FontSize = 10.5;
        _thinkingCountLabel.FontWeight = FontWeights.SemiBold;
        _thinkingCountLabel.VerticalAlignment = VerticalAlignment.Center;
        _thinkingCountPill.Padding = new Thickness(5, 1, 5, 1);
        _thinkingCountPill.BorderThickness = new Thickness(1);
        _thinkingCountPill.VerticalAlignment = VerticalAlignment.Center;
        _thinkingCountPill.Child = _thinkingCountLabel;
        labelRow.Children.Add(_thinkingStage);
        labelRow.Children.Add(_thinkingCountPill);

        foreach (TextBlock line in new[] { _thinkingLineA, _thinkingLineB })
        {
            line.FontSize = 11.5;
            line.TextWrapping = TextWrapping.NoWrap;
            line.TextTrimming = TextTrimming.CharacterEllipsis;
            line.MaxLines = 1;
        }
        // 透明度只走 Composition 一条通道（见 SetLineOpacity）：初值 A 透明、B 不透明。
        SetLineOpacity(_thinkingLineA, 0);
        SetLineOpacity(_thinkingLineB, 1);

        var lines = new Grid();
        lines.Children.Add(_thinkingLineA);
        lines.Children.Add(_thinkingLineB);

        var copy = new StackPanel
        {
            Orientation = Orientation.Vertical,
            Spacing = 1,
            VerticalAlignment = VerticalAlignment.Center,
        };
        copy.Children.Add(labelRow);
        copy.Children.Add(lines);

        _thinkingDivider.Width = 1;
        _thinkingDivider.Height = 18;
        _thinkingDivider.Margin = new Thickness(10, 0, 10, 0);
        _thinkingDivider.VerticalAlignment = VerticalAlignment.Center;

        _thinkingClock.FontSize = 11.5;
        _thinkingClock.VerticalAlignment = VerticalAlignment.Center;
        // WinUI 3 的 TextBlock 没有 WPF 的 Typography.NumeralAlignment，等宽字体是这里唯一的等宽数字通道。
        _thinkingClock.FontFamily = new FontFamily("Consolas, Cascadia Mono, Segoe UI Variable Text, Segoe UI");

        var grid = new Grid { ColumnSpacing = 0 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        // 鲸尾与「思考中」之间留 10 像素（与下面竖分隔线左右 10 的内边距同一套节奏），别贴在一起。
        _thinkingWhale.Root.Margin = new Thickness(0, 0, 10, 0);
        Grid.SetColumn(_thinkingWhale.Root, 0);
        Grid.SetColumn(copy, 1);
        Grid.SetColumn(_thinkingDivider, 2);
        Grid.SetColumn(_thinkingClock, 3);
        grid.Children.Add(_thinkingWhale.Root);
        grid.Children.Add(copy);
        grid.Children.Add(_thinkingDivider);
        grid.Children.Add(_thinkingClock);

        _thinkingDock.Child = grid;
        _thinkingDock.BorderThickness = new Thickness(1);
        _thinkingDock.Padding = new Thickness(12, 8, 14, 8);
        _thinkingDock.VerticalAlignment = VerticalAlignment.Stretch;
        AutomationProperties.SetAutomationId(_thinkingDock, "DanmakuThinkingDock");
        ToolTipService.SetToolTip(_thinkingDock, DanmakuLocale.ActivityOpenHint(_context.Language));
        _thinkingDock.PointerPressed += (_, args) =>
        {
            if (_disposed)
                return;
            _thinkingClockStep = !_thinkingClockStep;
            // 本轮 / 本步在首个阶段里秒数相同，不重置这一格就永远不重绘文字。
            _thinkingClockSecond = -1;
            _thinkingClock.Text = string.Empty;
            _context.PlaySound("select");
            args.Handled = true;
            RefreshThinking(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        };

        if (_dispatcher is not null)
        {
            _thinkingClockTimer = _dispatcher.CreateTimer();
            // 250ms 采样 + 按整秒去重，避免 1s 定时器抖动跳秒；只在思考框可见时运行。
            _thinkingClockTimer.Interval = TimeSpan.FromMilliseconds(250);
            _thinkingClockTimer.IsRepeating = true;
            _thinkingClockTimer.Tick += OnThinkingClockTick;
        }
    }

    /// <summary>接入一条思考状态（<see cref="DanmakuPlugin"/> 把 SSE 的 ThinkingChanged 同时投到这里）。</summary>
    internal void SetThinking(DanmakuThinkingState state)
    {
        if (_disposed || state.MessageId.Length == 0)
            return;
        if (_dispatcher is not null && !_dispatcher.HasThreadAccess)
        {
            _dispatcher.TryEnqueue(() => SetThinking(state));
            return;
        }

        long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (state.Pending)
        {
            bool existed = _thinking.TryGetValue(state.MessageId, out ThinkingSession existing);
            long startedAt = existed ? existing.StartedAt : nowMs;
            if (state.Activity is { } serverActivity)
            {
                // 拒绝乱序或倒退的阶段帧（仅当双方均携带有效时间戳时比对，避免缺省时间戳的简化帧被误丢）。
                if (existed && existing.HasServerActivity &&
                    serverActivity.TurnStartedAt > 0 && existing.Activity.TurnStartedAt > 0 &&
                    (serverActivity.TurnStartedAt < existing.Activity.TurnStartedAt ||
                     (serverActivity.TurnStartedAt == existing.Activity.TurnStartedAt &&
                      serverActivity.PhaseStartedAt > 0 && existing.Activity.PhaseStartedAt > 0 &&
                      serverActivity.PhaseStartedAt < existing.Activity.PhaseStartedAt)))
                {
                    return;
                }
                bool newTurn = !existed || !existing.HasServerActivity ||
                               (serverActivity.TurnStartedAt > 0 && existing.Activity.TurnStartedAt > 0 &&
                                serverActivity.TurnStartedAt > existing.Activity.TurnStartedAt);
                DanmakuSpeedGauge gauge = newTurn ? new DanmakuSpeedGauge() : existing.Gauge;
                if (newTurn)
                    startedAt = nowMs;
                long resolvedTurnStartedAt = serverActivity.TurnStartedAt > 0
                    ? serverActivity.TurnStartedAt
                    : (!newTurn && existing.Activity.TurnStartedAt > 0 ? existing.Activity.TurnStartedAt : startedAt);
                long resolvedPhaseStartedAt = serverActivity.PhaseStartedAt > 0
                    ? serverActivity.PhaseStartedAt
                    : (!newTurn &&
                       string.Equals(serverActivity.Phase, existing.Activity.Phase, StringComparison.Ordinal) &&
                       existing.Activity.PhaseStartedAt > 0
                        ? existing.Activity.PhaseStartedAt
                        : nowMs);
                DanmakuActivitySnapshot normalized = serverActivity with
                {
                    TurnStartedAt = resolvedTurnStartedAt,
                    PhaseStartedAt = Math.Max(resolvedTurnStartedAt, resolvedPhaseStartedAt),
                };
                gauge.Update(normalized.Phase, normalized.Tps, normalized.Cps, normalized.RateLimited,
                    normalized.Level, nowMs);
                // 本机时钟慢于服务端时（哪怕慢 3 秒），phaseStartedAt 会落在本机"未来"，
                // 结合流握手拿到的 Date 偏移与帧到达时刻对齐，避免首几秒一直卡在 0:00。
                long clockOffset = serverActivity.TurnStartedAt > 0
                    ? Math.Max(state.ServerClockOffsetMs, normalized.PhaseStartedAt - nowMs)
                    : (existed ? existing.ClockOffsetMs : 0);
                _thinking[state.MessageId] = new ThinkingSession(
                    normalized, startedAt, nowMs, clockOffset, HasServerActivity: true, gauge);
            }
            else
            {
                if (existed && existing.HasServerActivity)
                    return;
                // 兼容不带 activity 的 pending 帧：保留显式 waiting 等阶段，不强行跳成 thinking；
                // 仅在缺失或 idle 时退回 thinking，并保留首次起算时间让计时与轮播正常运转。
                string normalizedPhase = DanmakuActivity.Normalize(state.Phase);
                string fallbackPhase = normalizedPhase != "idle" ? normalizedPhase : "thinking";
                DanmakuSpeedGauge gauge = existed ? existing.Gauge : new DanmakuSpeedGauge();
                gauge.Update(fallbackPhase, tps: null, cps: null, rateLimited: false, serverLevel: null, nowMs);
                long phaseStartedAt = existed && string.Equals(existing.Activity.Phase, fallbackPhase, StringComparison.Ordinal)
                    ? existing.Activity.PhaseStartedAt
                    : nowMs;
                var fallback = new DanmakuActivitySnapshot(
                    fallbackPhase, startedAt, Math.Max(startedAt, phaseStartedAt), RateLimited: false, Cps: null,
                    FirstThinking: fallbackPhase == "thinking", ToolName: string.Empty);
                _thinking[state.MessageId] = new ThinkingSession(
                    fallback, startedAt, nowMs, ClockOffsetMs: 0, HasServerActivity: false, gauge);
            }
        }
        else if (!_thinking.Remove(state.MessageId))
        {
            return;
        }

        RefreshThinking(nowMs);
    }

    /// <summary>AI 回复到达：对应 <c>ReplyTo</c> 的那条思考立刻收起来（从 SSE 线程进来，先切到 UI 线程）。</summary>
    internal void NoteReply(string? replyTo)
    {
        if (_disposed || string.IsNullOrEmpty(replyTo))
            return;
        if (_dispatcher is not null && !_dispatcher.HasThreadAccess)
        {
            _dispatcher.TryEnqueue(() => NoteReply(replyTo));
            return;
        }

        if (!_thinking.Remove(replyTo))
            return;
        RefreshThinking(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }

    /// <summary>某条弹幕被撤回 / 消失：连带清掉它的活跃思考（同样先切到 UI 线程）。</summary>
    internal void ClearThinking(string messageId)
    {
        if (_disposed || messageId.Length == 0)
            return;
        if (_dispatcher is not null && !_dispatcher.HasThreadAccess)
        {
            _dispatcher.TryEnqueue(() => ClearThinking(messageId));
            return;
        }

        if (!_thinking.Remove(messageId))
            return;
        RefreshThinking(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }

    private void OnThinkingClockTick(DispatcherQueueTimer sender, object args)
    {
        if (_disposed || _thinking.Count == 0)
            return;
        RefreshThinking(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }

    /// <summary>按当前活跃思考刷新整条浮动框（标题 / ×N / 副标题 / 计时 / 显隐）。</summary>
    private void RefreshThinking(long nowMs)
    {
        // 125 秒无刷新 / 180 秒总轮次兜底：服务端问题截止时间就在这附近，过期的一律当作结束，避免永久挂着。
        foreach ((string id, ThinkingSession session) in _thinking.ToArray())
        {
            if (nowMs - session.ReceivedAt > 125_000 || nowMs - session.StartedAt > 180_000)
                _thinking.Remove(id);
        }

        if (_thinking.Count == 0)
        {
            HideThinkingDock();
            return;
        }

        string primaryId = string.Empty;
        ThinkingSession primary = default;
        foreach ((string id, ThinkingSession session) in _thinking)
        {
            // 对齐站点 danmaku.js:563：并发时优先展示已进入真实阶段（非 waiting）的那条。
            bool prefer = primaryId.Length == 0
                || (primary.Activity.Phase == "waiting" && session.Activity.Phase != "waiting")
                || ((primary.Activity.Phase == "waiting") == (session.Activity.Phase == "waiting")
                    && (session.Activity.PhaseStartedAt > primary.Activity.PhaseStartedAt
                        || (session.Activity.PhaseStartedAt == primary.Activity.PhaseStartedAt
                            && session.ReceivedAt >= primary.ReceivedAt)));
            if (prefer)
            {
                primaryId = id;
                primary = session;
            }
        }

        long effectiveNowMs = nowMs + primary.ClockOffsetMs;
        int resolvedLevel = primary.Gauge.Update(
            primary.Activity.Phase, primary.Activity.Tps, primary.Activity.Cps,
            primary.Activity.RateLimited, primary.Activity.Level, nowMs);
        DanmakuActivityReading reading = DanmakuActivity.Describe(
            primary.Activity.Phase, primary.Activity.TurnStartedAt, primary.Activity.PhaseStartedAt,
            primary.Activity.RateLimited, primary.Activity.Cps, primary.Activity.FirstThinking,
            primary.Activity.ToolName, primaryId, effectiveNowMs, _context.Language,
            tps: primary.Activity.Tps, serverLevel: primary.Activity.Level, resolvedLevel: resolvedLevel);

        _thinkingWhale.SetSpeed(reading.Level, primary.Activity.Tps, primary.Activity.Cps, primary.Activity.Phase);

        _thinkingStage.Text = reading.Label;
        int count = _thinking.Count;
        _thinkingCountLabel.Text = $"×{count}";
        _thinkingCountPill.Visibility = count > 1 ? Visibility.Visible : Visibility.Collapsed;

        long slot = primary.Activity.PhaseStartedAt > 0 ? reading.PhaseElapsedMs / DanmakuActivity.SlotMs : 0;
        if (slot != _thinkingSlot || _thinkingShownLine != reading.Text)
        {
            _thinkingSlot = slot;
            PaintThinkingLine(reading.Text);
        }

        long shownElapsedMs = _thinkingClockStep ? reading.PhaseElapsedMs : reading.TurnElapsedMs;
        string clockLabel = _thinkingClockStep
            ? DanmakuLocale.ActivityStep(_context.Language)
            : DanmakuLocale.ActivityTurn(_context.Language);
        string clockText = $"{clockLabel} {DanmakuActivity.FormatElapsed(shownElapsedMs)}";
        if (_thinkingClockStep && _dockWidth >= 300)
        {
            if (primary.Activity.Tps is { } tps && tps >= 1)
                clockText = $"{clockText} · {DanmakuLocale.ActivitySpeedTps(_context.Language, tps)}";
            else if (primary.Activity.Cps is { } cps && cps >= 1)
                clockText = $"{clockText} · {DanmakuLocale.ActivitySpeedCps(_context.Language, cps)}";
        }
        long seconds = shownElapsedMs / 1000;
        if (seconds != _thinkingClockSecond || !string.Equals(_thinkingClock.Text, clockText, StringComparison.Ordinal))
        {
            _thinkingClockSecond = seconds;
            _thinkingClock.Text = clockText;
        }

        ShowThinkingDock();
    }

    /// <summary>副标题两行叠化：旧句 160ms 淡出、新句 160ms 淡入（站点同款；关动效时直接换字）。</summary>
    private void PaintThinkingLine(string text)
    {
        _thinkingShownLine = text;
        TextBlock previous = _thinkingLineCurrent;
        TextBlock next = _thinkingLineOnA ? _thinkingLineB : _thinkingLineA;
        if (previous.Text == text)
            return;
        _thinkingLineOnA = !_thinkingLineOnA;
        next.Text = text;

        if (!EffectsOn())
        {
            SetLineOpacity(previous, 0);
            SetLineOpacity(next, 1);
            return;
        }

        if (previous.Text.Length > 0)
            FadeLine(previous, 1, 0);
        else
            SetLineOpacity(previous, 0);
        FadeLine(next, 0, 1);
    }

    /// <summary>
    /// 只设 Composition 的 <c>Visual.Opacity</c>：XAML 的 <c>TextBlock.Opacity</c> 会被动画值盖住，
    /// 两边混用就会出现「关了又亮 / 亮了不动」的失步。取不到 visual 时才退到元素属性。
    /// </summary>
    private static void SetLineOpacity(TextBlock line, double value)
    {
        try
        {
            ElementCompositionPreview.GetElementVisual(line).Opacity = (float)value;
            return;
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException)
        {
            _ = error;
        }
        line.Opacity = value;
    }

    /// <summary>显式给起点与终点关键帧，避免动画从"当前值"起跳造成跳变。</summary>
    private static void FadeLine(TextBlock line, double from, double to)
    {
        try
        {
            Visual visual = ElementCompositionPreview.GetElementVisual(line);
            ScalarKeyFrameAnimation fade = visual.Compositor.CreateScalarKeyFrameAnimation();
            fade.InsertKeyFrame(0f, (float)from);
            fade.InsertKeyFrame(1f, (float)to);
            fade.Duration = TimeSpan.FromMilliseconds(160);
            visual.StartAnimation("Opacity", fade);
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException)
        {
            line.Opacity = to;
        }
    }

    private bool EffectsOn() =>
        _context.Settings.GetFlag(DanmakuCanvas.EffectsSettingKey, true) && _thinkingDock.IsLoaded;

    private bool OverlayPanelOpen() =>
        _historyOpen || _inlinePanel != null || _styleFlyout?.IsOpen == true || _noticeFlyout?.IsOpen == true ||
        _mentionPopup?.IsOpen == true || _adminOpen || _moderationDialog?.IsOpen == true;

    private bool ShouldShowThinkingDock() =>
        _dockExpanded && _thinking.Count > 0 && _inlineSend.Visibility == Visibility.Visible && !OverlayPanelOpen();

    private void ShowThinkingDock()
    {
        bool show = ShouldShowThinkingDock();
        if (!show)
        {
            HideThinkingDock();
            return;
        }

        bool wasVisible = _thinkingDock.Visibility == Visibility.Visible;
        _thinkingDock.Visibility = Visibility.Visible;
        _thinkingWhale.Start();
        StartThinkingClock();
        if (!wasVisible)
            LayoutEverything();
    }

    private void HideThinkingDock()
    {
        bool wasVisible = _thinkingDock.Visibility == Visibility.Visible;
        _thinkingDock.Visibility = Visibility.Collapsed;
        _thinkingWhale.Stop();
        StopThinkingClock();
        ResetThinkingLines();
        _thinkingSlot = -1;
        _thinkingClockSecond = -1;
        if (wasVisible)
            LayoutEverything();
    }

    /// <summary>收起时把两行副标题、叠化状态与计时全部归零，下次显示从干净状态重新淡入。</summary>
    private void ResetThinkingLines()
    {
        _thinkingLineA.Text = string.Empty;
        _thinkingLineB.Text = string.Empty;
        SetLineOpacity(_thinkingLineA, 0);
        SetLineOpacity(_thinkingLineB, 1);
        _thinkingLineOnA = true;
        _thinkingShownLine = string.Empty;
        _thinkingClock.Text = string.Empty;
        _thinkingStage.Text = string.Empty;
        _thinkingCountPill.Visibility = Visibility.Collapsed;
    }

    /// <summary>浮层（历史 / 样式 / 艾特 / 通知 / 管理）开合后调用：思考框让位，关掉后自动恢复。</summary>
    private void UpdateThinkingDockVisibility()
    {
        if (_disposed)
            return;
        if (ShouldShowThinkingDock())
            // 直接走刷新：收起时两行文案与叠化状态都归过零，重新显示要立即画出内容而不是等下一次 tick。
            RefreshThinking(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        else
            HideThinkingDock();
    }

    private void StartThinkingClock()
    {
        if (_thinkingClockTimer is null || _thinkingClockTimer.IsRunning)
            return;
        try
        {
            _thinkingClockTimer.Start();
        }
        catch (Exception error) when (error is InvalidOperationException or ObjectDisposedException)
        {
            _thinkingClockTimer = null;
            _ = error;
        }
    }

    private void StopThinkingClock()
    {
        try
        {
            _thinkingClockTimer?.Stop();
        }
        catch (Exception error) when (error is InvalidOperationException or ObjectDisposedException)
        {
            _ = error;
        }
    }

    private void ApplyThinkingDockTheme()
    {
        DanmakuTheme.CardAppearance appearance = _theme.ResolveCard(DanmakuColors.AiBlue, 1, history: false);
        _thinkingDock.Background = new SolidColorBrush(appearance.Widget?.Fill
            ?? DanmakuTheme.WithAlpha(appearance.ThinkingBackground, 236));
        _thinkingDock.BorderBrush = new SolidColorBrush(appearance.ThinkingBorder);
        _thinkingDock.CornerRadius = _theme.Radius(16);
        _thinkingStage.Foreground = _theme.ControlText;
        _thinkingLineA.Foreground = _theme.ControlMuted;
        _thinkingLineB.Foreground = _theme.ControlMuted;
        _thinkingClock.Foreground = _theme.ControlMuted;
        _thinkingDivider.Background = new SolidColorBrush(_theme.LineColor);
        _thinkingCountPill.Background = new SolidColorBrush(DanmakuTheme.Mix(_theme.SurfaceColor, appearance.ThinkingInk, 0.18));
        _thinkingCountPill.BorderBrush = new SolidColorBrush(appearance.ThinkingBorder);
        _thinkingCountLabel.Foreground = new SolidColorBrush(appearance.ThinkingInk);
        _thinkingWhale.SetInk(appearance.ThinkingInk);
    }

    // ================================================================ 管理员系统（WP3）
    //
    // 三层：
    //   1. 底栏「管」徽章（只有 canModerate 才可见，0 干扰普通玩家）；
    //   2. 管理 Flyout（人工复核 / 禁言管理）；
    //   3. 待复核轻浮窗（新 pending 到达时的单条提醒，管理 Flyout 关着才出）。
    // 权限生命周期只有一个入口：DanmakuActions.ModerationCapabilityChanged。

    /// <summary>底栏管理入口：沿用 WinUI 3 Subtle IconButton（30×32 透明底 + 盾牌线框图标），右上角挂待复核角标。</summary>
    private void BuildAdminEntry(string lang)
    {
        _adminShell.Width = 30;
        _adminShell.Height = 32;
        _adminShell.VerticalAlignment = VerticalAlignment.Center;
        _adminShell.Visibility = Visibility.Collapsed;
        AutomationProperties.SetAutomationId(_adminShell, "DanmakuAdminEntry");
        _adminShell.Resources["LauncherVI.Danmaku.CanModerate"] = (Func<bool>)(() =>
            !_disposed && _actions.CanModerate);

        ConfigureSubtleIconButton(_adminButton, _adminIcon, "DanmakuAdminButton",
            DanmakuLocale.ModerationEntryTitle(lang), DanmakuLocale.ModerationEntryTitle(lang));
        _adminButton.HorizontalAlignment = HorizontalAlignment.Center;
        _adminButton.VerticalAlignment = VerticalAlignment.Center;
        _adminButton.Click += (_, _) =>
        {
            if (_disposed)
                return;
            _context.PlaySound("selected");
            ShowAdminFlyout();
        };

        _adminBadgeLabel.FontSize = 9;
        _adminBadgeLabel.FontWeight = FontWeights.SemiBold;
        _adminBadgeLabel.HorizontalAlignment = HorizontalAlignment.Center;
        _adminBadgeLabel.VerticalAlignment = VerticalAlignment.Center;
        _adminBadge.Child = _adminBadgeLabel;
        _adminBadge.MinWidth = 14;
        _adminBadge.Height = 14;
        _adminBadge.Padding = new Thickness(3, 0, 3, 0);
        _adminBadge.Margin = new Thickness(0, 1, 0, 0);
        _adminBadge.BorderThickness = new Thickness(1.5);
        _adminBadge.HorizontalAlignment = HorizontalAlignment.Right;
        _adminBadge.VerticalAlignment = VerticalAlignment.Top;
        _adminBadge.IsHitTestVisible = false;
        AutomationProperties.SetAutomationId(_adminBadge, "DanmakuAdminBadge");

        _adminShell.Children.Add(_adminButton);
        _adminShell.Children.Add(_adminBadge);
    }

    /// <summary>警示色：深色用站点管理红，浅色压暗（与网页 / 后台一致的观感）。</summary>
    private Color DangerInk() =>
        _theme.IsHighContrast ? _theme.TextColor
            : _theme.IsDark ? DanmakuColors.Moderation.Accent
            : Color.FromArgb(255, 0xC9, 0x26, 0x3F);

    private void ApplyModerationTheme()
    {
        // WinUI 3 原生图标按钮（底色/悬停/圆角由 ApplyTheme 统一配给 Subtle IconButton）：
        // 平时和 ↑ / 🎨 一样用标准正文墨色，有待复核时用主题强调色轻点亮。
        _adminIcon.Foreground = _adminPendingCount > 0 && !_theme.IsHighContrast
            ? _theme.ControlAccent : _theme.ControlText;

        _adminBadge.Background = new SolidColorBrush(DangerInk());
        _adminBadge.BorderBrush = _theme.SurfaceBrush;
        _adminBadge.CornerRadius = _theme.PillRadius(14);
        _adminBadgeLabel.Foreground = new SolidColorBrush(_theme.IsHighContrast ? _theme.AccentLabelColor : Colors.White);

        _reviewPeek.Background = new SolidColorBrush(_theme.Widget?.Fill ?? DanmakuTheme.WithAlpha(
            DanmakuTheme.Mix(_theme.SurfaceColor, DangerInk(), _theme.IsDark ? 0.14 : 0.07), 244));
        _reviewPeek.BorderBrush = new SolidColorBrush(DanmakuTheme.Mix(_theme.LineColor, DangerInk(), 0.45));
        _reviewPeek.CornerRadius = _theme.Radius(14);
        if (_reviewPeekTitle is not null)
            _reviewPeekTitle.Foreground = new SolidColorBrush(DangerInk());
        if (_reviewPeekAuthor is not null)
            _reviewPeekAuthor.Foreground = _theme.ControlMuted;
        if (_reviewPeekBody is not null)
            _reviewPeekBody.Foreground = _theme.ControlText;
    }

    /// <summary>角标：0 就藏起来（不留一个 0 在底栏晃）。</summary>
    private void SetPendingReviewCount(int count)
    {
        int shown = Math.Max(0, count);
        _adminPendingCount = shown;
        string lang = _context.Language;
        _adminBadge.Visibility = shown > 0 ? Visibility.Visible : Visibility.Collapsed;
        _adminBadgeLabel.Text = shown > 9 ? "9+" : shown.ToString(CultureInfo.InvariantCulture);
        _adminIcon.Foreground = shown > 0 && !_theme.IsHighContrast
            ? _theme.ControlAccent : _theme.ControlText;
        AutomationProperties.SetName(_adminBadge, DanmakuLocale.ModerationEntryPending(lang, shown));
        ToolTipService.SetToolTip(_adminButton, shown > 0
            ? $"{DanmakuLocale.ModerationEntryTitle(lang)} · {DanmakuLocale.ModerationEntryPending(lang, shown)}"
            : DanmakuLocale.ModerationEntryTitle(lang));
    }

    /// <summary>待复核轻浮窗：一行作者 + 两行正文 + 放行 / 封禁… / 去复核。</summary>
    private void BuildReviewPeek()
    {
        string lang = _context.Language;
        _reviewPeek.BorderThickness = new Thickness(1);
        _reviewPeek.Padding = new Thickness(10, 7, 8, 7);
        _reviewPeek.Visibility = Visibility.Collapsed;
        AutomationProperties.SetAutomationId(_reviewPeek, "DanmakuModerationPeek");

        var title = new TextBlock
        {
            Text = DanmakuLocale.ModerationPeekTitle(lang),
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(DangerInk()),
            VerticalAlignment = VerticalAlignment.Center,
        };
        _reviewPeekTitle = title;
        _reviewPeekAuthor = new TextBlock
        {
            FontSize = 11,
            Foreground = _theme.MutedBrush,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _reviewPeekBody = new TextBlock
        {
            FontSize = 12,
            Foreground = _theme.TextBrush,
            TextWrapping = TextWrapping.Wrap,
            MaxLines = 2,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };

        var close = new Button
        {
            Content = "×",
            Width = 20,
            Height = 20,
            MinWidth = 20,
            MinHeight = 20,
            Padding = new Thickness(0),
            FontSize = 12,
            BorderThickness = new Thickness(0),
            Background = new SolidColorBrush(Colors.Transparent),
            Foreground = _theme.MutedBrush,
        };
        AutomationProperties.SetAutomationId(close, "DanmakuModerationPeekClose");
        ToolTipService.SetToolTip(close, DanmakuLocale.ModerationPeekClose(lang));
        close.Click += (_, _) =>
        {
            if (_disposed)
                return;
            _context.PlaySound("back");
            HideReviewPeek();
        };

        var head = new Grid { ColumnSpacing = 6 };
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(title, 0);
        Grid.SetColumn(_reviewPeekAuthor, 1);
        Grid.SetColumn(close, 2);
        head.Children.Add(title);
        head.Children.Add(_reviewPeekAuthor);
        head.Children.Add(close);

        var release = MakeModerationButton(DanmakuLocale.ModerationRelease(lang), primary: false, danger: false);
        release.Click += (_, _) =>
        {
            if (_reviewPeekRecord is { } record)
                _ = DecideReviewAsync(record, ban: false, null);
        };
        var ban = MakeModerationButton(DanmakuLocale.ModerationBan(lang), primary: true, danger: true);
        ban.Click += (_, _) =>
        {
            if (_reviewPeekRecord is { } record)
                _ = ModerateReviewAsync(record);
        };
        var go = MakeModerationButton(DanmakuLocale.ModerationPeekGo(lang), primary: false, danger: false);
        go.Click += (_, _) =>
        {
            if (_disposed || !_actions.CanModerate)
                return;
            _context.PlaySound("selected");
            // 「去复核」要直达人工复核的待复核队列，所以三件事一起做：
            // 收起这张轻浮窗（否则它挂在面板后面）、切回 Tab 0、筛选回到 pending —
            // 不然上次停在「禁言管理 / 已封禁」时点进来会进错页。
            HideReviewPeek();
            _adminTab = 0;
            if (!string.Equals(_adminFilter, "pending", StringComparison.Ordinal))
            {
                _adminFilter = "pending";
                SaveAdminFilter(_adminFilter);
            }
            _adminNote = string.Empty;
            ShowAdminFlyout();
        };

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        actions.Children.Add(release);
        actions.Children.Add(ban);
        actions.Children.Add(go);

        var stack = new StackPanel { Spacing = 4 };
        stack.Children.Add(head);
        stack.Children.Add(_reviewPeekBody);
        stack.Children.Add(actions);
        _reviewPeek.Child = stack;
    }

    private Button MakeModerationButton(string text, bool primary, bool danger)
    {
        Color accent = danger ? DangerInk() : _theme.AccentStrongColor;
        var button = new Button
        {
            Content = text,
            FontSize = 11,
            Padding = new Thickness(9, 2, 9, 2),
            MinHeight = 24,
            MinWidth = 0,
            BorderThickness = new Thickness(1),
            Background = primary ? new SolidColorBrush(accent) : new SolidColorBrush(Colors.Transparent),
            Foreground = primary
                ? new SolidColorBrush(_theme.IsHighContrast ? _theme.AccentLabelColor : Colors.White)
                : new SolidColorBrush(accent),
            BorderBrush = new SolidColorBrush(_theme.IsHighContrast
                ? _theme.LineColor
                : DanmakuTheme.Mix(_theme.LineColor, accent, 0.5)),
            CornerRadius = _theme.SmallRadius(),
        };
        button.FocusVisualPrimaryBrush = _theme.FocusBrush;
        button.FocusVisualSecondaryBrush = _theme.FocusHaloBrush;
        return button;
    }

    private TextBlock HintText(string text) => new()
    {
        Text = text,
        FontSize = 11.5,
        Foreground = _theme.MutedBrush,
        TextWrapping = TextWrapping.Wrap,
        Margin = new Thickness(2, 4, 2, 4),
    };

    private static string DisplayAuthor(DanmakuWordReview record, string lang) =>
        record.Author.Length > 0 ? record.Author : DanmakuLocale.GuestName(lang);

    // —— 权限生命周期 ——

    /// <summary>能力一变：底栏入口显隐、画布右键菜单、后台订阅、本地复核缓存，一起换。</summary>
    private void OnModerationCapabilityChanged(object? sender, EventArgs args)
    {
        if (_disposed)
            return;
        bool can = _actions.CanModerate;
        TryPostToUi(() =>
        {
            if (_disposed)
                return;
            _board.CanModerate = can;
            ApplyDockVisualState(_dockExpanded);
            if (!can)
                ClearModerationState();
            else
                SyncReceiptAccess();
            SyncModerationStream();
            LayoutEverything();
        });
    }

    /// <summary>登出 / 降权：管理 UI、后台连接、本地复核缓存同时清空（绝不留下上一个人的队列）。</summary>
    private void ClearModerationState()
    {
        ClearReceipts();
        _moderationStream?.Stop(_actions.IsSignedIn ? "账号没有弹幕管理权限" : "已登出");
        _pendingReviews.Clear();
        _pendingReviewsKnown = false;
        _adminReviews.Clear();
        _adminMutes.Clear();
        _adminError = string.Empty;
        _adminNote = string.Empty;
        _adminGeneration++;
        _adminLoading = false;
        SetPendingReviewCount(0);
        _reviewPeekRecord = null;
        _reviewPeek.Visibility = Visibility.Collapsed;
        _adminOpen = false;
        _adminBody?.Children.Clear();
        if (_moderationDialog?.IsOpen == true) HidePanel(_inlineFlyout);
        try
        {
            HidePanel(_adminFlyout);
        }
        catch (Exception error) when (error is InvalidOperationException or ObjectDisposedException)
        {
            _ = error;
        }
        UpdateThinkingDockVisibility();
        LayoutEverything();
    }

    /// <summary>只有「已登录 + 有管理权限」才跑实时订阅；其它情况立刻停。</summary>
    private void SyncModerationStream()
    {
        if (_disposed)
            return;
        if (!_actions.CanModerate || !_actions.IsSignedIn)
        {
            _moderationStream?.Stop(_actions.IsSignedIn ? "没有管理权限" : "未登录");
            return;
        }
        if (_moderationStream is null)
        {
            _moderationStream = _actions.CreateModerationStream(ModerationQuietNow, TryPostToUi);
            _moderationStream.ReviewArrived += OnModerationReviewArrived;
            _moderationStream.ReceiptsArrived += OnReceiptsArrived;
            _moderationStream.QueuePolled += OnModerationQueuePolled;
            _moderationStream.ModeChanged += OnModerationModeChanged;
        }
        if (!_moderationStream.IsRunning)
            _moderationStream.Start();
    }

    /// <summary>窗口最小化 / 非前台 → 轮询降到 60 秒。</summary>
    private bool ModerationQuietNow()
    {
        try
        {
            IHostWindowState? window = _context.Window;
            return window is null || window.IsMinimized || !window.IsActive;
        }
        catch (Exception error) when (error is InvalidOperationException or ObjectDisposedException)
        {
            _ = error;
            return false;
        }
    }

    private void SyncReceiptAccess()
    {
        if (!CanReadReceipts)
        {
            if (_board.Receipts is not null) ClearReceipts();
            return;
        }
        if (_board.Receipts is not null) return;
        _board.Receipts = _receipts;
        if (_historyOpen) RenderHistoryMessages(_historyCache);
    }

    private void ClearReceipts()
    {
        _receiptGeneration++;
        _receipts.Clear();
        _board.Receipts = null;
        _board.RefreshReceipt(null);
        foreach (var visual in _historyVisuals.Values) visual.UpdateReceipt(null, _context.Language);
    }

    private void OnReceiptsArrived(IReadOnlyList<DanmakuReceipt> items)
    {
        int generation = Volatile.Read(ref _receiptGeneration);
        TryPostToUi(() =>
        {
            if (!CanReadReceipts || generation != _receiptGeneration || _board.Receipts is null)
                return;
            foreach (var item in items)
            {
                if (_receipts.TryGetValue(item.MessageId, out var previous) && !item.Supersedes(previous))
                    continue;
                if (_receipts.Count >= DanmakuActions.MaxHistory * 2 && !_receipts.ContainsKey(item.MessageId))
                    _receipts.Remove(_receipts.Keys.First());
                _receipts[item.MessageId] = item;
                _board.RefreshReceipt(item);
                if (_historyVisuals.TryGetValue(item.MessageId, out var visual))
                    visual.UpdateReceipt(item, _context.Language);
            }
        });
    }

    private async Task RefreshReceiptsAsync(IEnumerable<DanmakuMessage> messages)
    {
        if (!CanReadReceipts || _board.Receipts is null) return;
        string[] ids = messages.Where(message => message.MentionAll).Select(message => message.Id)
            .Where(id => id.Length > 0).Distinct(StringComparer.Ordinal).Take(50).ToArray();
        if (ids.Length == 0) return;
        int generation = _receiptGeneration;
        try
        {
            string payload = await _actions.QueryReceiptsAsync(ids, _cancel).ConfigureAwait(true);
            if (generation == _receiptGeneration && CanReadReceipts)
                OnReceiptsArrived(DanmakuReceipt.Parse(payload));
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            _context.Log.Warn($"无法读取全体弹幕回执（{error.GetType().Name}）");
        }
    }

    private void OnModerationReviewArrived(DanmakuWordReview record)
    {
        if (_disposed || record.Id.Length == 0)
            return;
        TryPostToUi(() =>
        {
            if (_disposed)
                return;
            if (record.IsPending)
            {
                bool isNew = !_pendingReviews.ContainsKey(record.Id);
                _pendingReviews[record.Id] = record;
                // SSE 只推「刚刚发生」的事，所以每一条 pending 都是新的；首次快照那一套去抖只对轮询有意义。
                _pendingReviewsKnown = true;
                SetPendingReviewCount(_pendingReviews.Count);
                if (isNew && !_adminOpen)
                    ShowReviewPeek(record);
                if (_adminOpen && _adminTab == 0)
                    UpsertAdminReview(record);
                return;
            }

            _pendingReviews.Remove(record.Id);
            SetPendingReviewCount(_pendingReviews.Count);
            if (_reviewPeekRecord is { } peek && string.Equals(peek.Id, record.Id, StringComparison.Ordinal))
                HideReviewPeek();
            if (_adminOpen && _adminTab == 0)
                UpsertAdminReview(record);
        });
    }

    private void OnModerationQueuePolled(IReadOnlyList<DanmakuWordReview> records)
    {
        if (_disposed)
            return;
        var incoming = new List<DanmakuWordReview>(records);
        TryPostToUi(() =>
        {
            if (_disposed)
                return;
            var known = new HashSet<string>(_pendingReviews.Keys, StringComparer.Ordinal);
            _ = RefreshReceiptsAsync(_historyCache);
            _pendingReviews.Clear();
            DanmakuWordReview? newest = null;
            foreach (DanmakuWordReview record in incoming)
            {
                if (record.Id.Length == 0)
                    continue;
                _pendingReviews[record.Id] = record;
                if (known.Contains(record.Id))
                    continue;
                DateTimeOffset stamp = record.ReceivedAt ?? DateTimeOffset.MinValue;
                if (newest is null || stamp > (newest.ReceivedAt ?? DateTimeOffset.MinValue))
                    newest = record;
            }
            bool firstSnapshot = !_pendingReviewsKnown;
            _pendingReviewsKnown = true;
            SetPendingReviewCount(_pendingReviews.Count);
            // 首次快照是「现状」而不是「新到」：不弹提醒，免得一登录就糊一脸。
            if (!firstSnapshot && newest is not null && !_adminOpen)
                ShowReviewPeek(newest);
            if (_adminOpen && _adminTab == 0 && string.Equals(_adminFilter, "pending", StringComparison.Ordinal))
                _ = RefreshAdminAsync(force: true);
        });
    }

    private void OnModerationModeChanged(DanmakuModerationStreamMode mode)
    {
        if (_disposed)
            return;
        TryPostToUi(() =>
        {
            if (mode == DanmakuModerationStreamMode.Streaming)
                _ = RefreshReceiptsAsync(_historyCache);
            if (_disposed || !_adminOpen || _adminStatus is null || _adminLoading || _adminError.Length > 0)
                return;
            if (mode == DanmakuModerationStreamMode.Polling)
            {
                _adminStatus.Text = DanmakuLocale.ModerationPollingHint(_context.Language);
                _adminStatus.Foreground = _theme.MutedBrush;
            }
            else if (mode == DanmakuModerationStreamMode.Streaming)
            {
                _adminStatus.Text = string.Empty;
            }
        });
    }

    private void ShowReviewPeek(DanmakuWordReview record)
    {
        if (_disposed || _adminOpen || _reviewPeekAuthor is null || _reviewPeekBody is null)
            return;
        string lang = _context.Language;
        _reviewPeekRecord = record;
        _reviewPeekAuthor.Text = DisplayAuthor(record, lang);
        _reviewPeekBody.Text = record.MessageText.Length > 0
            ? record.MessageText
            : DanmakuLocale.ModerationRule(lang, record.MatchedWord);
        if (_reviewPeek.Visibility != Visibility.Visible)
        {
            _reviewPeek.Visibility = Visibility.Visible;
            LayoutEverything();
        }
    }

    private void HideReviewPeek()
    {
        _reviewPeekRecord = null;
        if (_reviewPeek.Visibility != Visibility.Visible)
            return;
        _reviewPeek.Visibility = Visibility.Collapsed;
        LayoutEverything();
    }

    // —— 管理 Flyout ——

    private void ShowAdminFlyout()
    {
        if (_disposed || !_actions.CanModerate)
            return;
        try
        {
            CloseMentionPopup();
            // 与历史 / 样式 / 通知互斥：WinUI 同一时刻只该有一个浮层开着。
            HidePanel(_historyFlyout);
            HidePanel(_styleFlyout);
            _noticeFlyout?.Hide();
            if (_adminFlyout is null)
                _adminFlyout = BuildAdminFlyout();
            if (_adminScroll is not null)
            {
                _adminScroll.MaxHeight = Math.Clamp(FlyoutSpace - 62, 88, 460);
            }
            if (ShowInline(_adminFlyout, "Admin", AdminClosed))
                AdminOpened();
            else
                _adminFlyout.ShowAt(_dock, new FlyoutShowOptions { Placement = DockFlyoutPlacement });
            // 每次打开都对一次权限：服务端随时可能把这个人降权；顺手清掉「接口未开放」的旧标记。
            _actions.ClearAdminEndpointMarker();
            _ = _actions.RefreshStatusAsync(_cancel);
            // 之前因为「接口没开放 / 连续断线」自己停过的订阅，打开面板时给它一次重新启动的机会。
            SyncModerationStream();
        }
        catch (Exception error)
        {
            _context.Log.Error("打开管理面板失败", error);
        }
    }

    private Flyout BuildAdminFlyout()
    {
        string lang = _context.Language;

        _adminTabReview = new Button
        {
            FontSize = 11.5,
            Padding = new Thickness(9, 3, 9, 3),
            MinHeight = 26,
            MinWidth = 0,
            BorderThickness = new Thickness(1),
            Content = DanmakuLocale.ModerationTabReview(lang),
        };
        _adminTabMutes = new Button
        {
            FontSize = 11.5,
            Padding = new Thickness(9, 3, 9, 3),
            MinHeight = 26,
            MinWidth = 0,
            BorderThickness = new Thickness(1),
            Content = DanmakuLocale.ModerationTabMutes(lang),
        };
        AutomationProperties.SetAutomationId(_adminTabReview, "DanmakuAdminTabReview");
        AutomationProperties.SetAutomationId(_adminTabMutes, "DanmakuAdminTabMutes");
        _adminTabReview.Click += (_, _) => SwitchAdminTab(0);
        _adminTabMutes.Click += (_, _) => SwitchAdminTab(1);

        var tabs = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        tabs.Children.Add(_adminTabReview);
        tabs.Children.Add(_adminTabMutes);

        var refreshIcon = new FontIcon { Glyph = "\uE72C", FontSize = 12 };
        _adminRefreshButton = new Button
        {
            Width = 28,
            Height = 26,
            MinWidth = 28,
            MinHeight = 26,
            Padding = new Thickness(0),
            BorderThickness = new Thickness(1),
            BorderBrush = _theme.LineBrush,
            Background = new SolidColorBrush(Colors.Transparent),
            Content = refreshIcon,
        };
        AutomationProperties.SetAutomationId(_adminRefreshButton, "DanmakuAdminRefresh");
        AutomationProperties.SetName(_adminRefreshButton, DanmakuLocale.ModerationRefresh(lang));
        ToolTipService.SetToolTip(_adminRefreshButton, DanmakuLocale.ModerationRefresh(lang));
        _adminRefreshButton.Click += (_, _) =>
        {
            if (_disposed)
                return;
            _context.PlaySound("selected");
            _adminNote = string.Empty;
            _actions.ClearAdminEndpointMarker();
            _ = RefreshAdminAsync(force: true);
        };

        var header = new Grid { ColumnSpacing = 6 };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(tabs, 0);
        Grid.SetColumn(_adminRefreshButton, 1);
        header.Children.Add(tabs);
        header.Children.Add(_adminRefreshButton);

        _adminStatus = new TextBlock
        {
            FontSize = 11,
            Foreground = _theme.MutedBrush,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetAutomationId(_adminStatus, "DanmakuAdminStatus");

        _adminRetryButton = new Button
        {
            Content = DanmakuLocale.ModerationRetry(lang),
            FontSize = 11,
            Padding = new Thickness(8, 2, 8, 2),
            MinHeight = 24,
            MinWidth = 0,
            BorderThickness = new Thickness(1),
            BorderBrush = _theme.LineBrush,
            Background = new SolidColorBrush(Colors.Transparent),
            Foreground = _theme.AccentStrongBrush,
            CornerRadius = _theme.SmallRadius(),
            Visibility = Visibility.Collapsed,
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetAutomationId(_adminRetryButton, "DanmakuAdminRetry");
        _adminRetryButton.Click += (_, _) =>
        {
            if (_disposed)
                return;
            _context.PlaySound("selected");
            _adminNote = string.Empty;
            _actions.ClearAdminEndpointMarker();
            _ = RefreshAdminAsync(force: true);
        };

        var footer = new Grid { ColumnSpacing = 8 };
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(_adminStatus, 0);
        Grid.SetColumn(_adminRetryButton, 1);
        footer.Children.Add(_adminStatus);
        footer.Children.Add(_adminRetryButton);

        _adminBody = new StackPanel { Spacing = 6 };
        _adminScroll = new ScrollViewer
        {
            Content = _adminBody,
            MaxHeight = 460,
            MinWidth = 330,
            MaxWidth = 378,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollMode = ScrollMode.Enabled,
            HorizontalScrollMode = ScrollMode.Disabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };

        var root = new StackPanel { Spacing = 6 };
        root.Children.Add(header);
        root.Children.Add(_adminScroll);
        root.Children.Add(footer);

        var flyout = new Flyout { Placement = FlyoutPlacementMode.Top, Content = root };
        flyout.Opened += (_, _) => AdminOpened();
        flyout.Closed += (_, _) => AdminClosed();
        RenderAdminHeader();
        return flyout;
    }

    private void AdminOpened()
    {
        _adminOpen = true;
        UpdateThinkingDockVisibility();
        LayoutEverything();
        _ = RefreshAdminAsync(force: true);
    }

    private void AdminClosed()
    {
        _adminOpen = false;
        _adminNote = string.Empty;
        UpdateThinkingDockVisibility();
        LayoutEverything();
    }

    private void SwitchAdminTab(int tab)
    {
        if (_disposed || _adminTab == tab)
            return;
        _adminTab = tab;
        _adminNote = string.Empty;
        _context.PlaySound("select");
        RenderAdminBody();
        _ = RefreshAdminAsync(force: true);
    }

    /// <summary>人工复核上次停在哪一档（设置里的 <c>moderationFilter</c>）。</summary>
    private string ReadAdminFilter()
    {
        string value = _context.Settings.Get(DanmakuSettings.KeyModerationFilter, "pending").Trim();
        return value is "pending" or "released" or "banned" ? value : "pending";
    }

    private void SaveAdminFilter(string filter)
    {
        if (string.Equals(_context.Settings.Get(DanmakuSettings.KeyModerationFilter, "pending"), filter,
                StringComparison.Ordinal))
            return;
        _context.Settings.Set(DanmakuSettings.KeyModerationFilter, filter);
        _context.Settings.Save();
    }

    private void RenderAdminHeader()
    {
        string lang = _context.Language;
        if (_adminTabReview is not null)
        {
            int pending = _pendingReviews.Count;
            _adminTabReview.Content = pending > 0
                ? $"{DanmakuLocale.ModerationTabReview(lang)} ({pending})"
                : DanmakuLocale.ModerationTabReview(lang);
            StyleAdminTab(_adminTabReview, _adminTab == 0);
        }
        if (_adminTabMutes is not null)
        {
            _adminTabMutes.Content = DanmakuLocale.ModerationTabMutes(lang);
            StyleAdminTab(_adminTabMutes, _adminTab == 1);
        }
        if (_adminRefreshButton is not null)
        {
            _adminRefreshButton.CornerRadius = _theme.SmallRadius();
            _adminRefreshButton.Background = new SolidColorBrush(Colors.Transparent);
            _adminRefreshButton.BorderBrush = _theme.LineBrush;
            _adminRefreshButton.IsEnabled = !_adminLoading;
            if (_adminRefreshButton.Content is FontIcon icon)
            {
                icon.FontFamily = _theme.IconFont;
                icon.Foreground = _theme.TextBrush;
            }
        }
    }

    private void StyleAdminTab(Button button, bool selected)
    {
        button.CornerRadius = _theme.SmallRadius();
        button.Background = new SolidColorBrush(selected
            ? DanmakuTheme.Mix(_theme.SurfaceColor, _theme.AccentColor, _theme.IsDark ? 0.30 : 0.18)
            : Colors.Transparent);
        button.BorderBrush = new SolidColorBrush(selected ? _theme.AccentColor : _theme.LineColor);
        button.Foreground = new SolidColorBrush(selected ? _theme.TextColor : _theme.MutedColor);
        button.FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal;
    }

    private void RenderAdminBody()
    {
        if (_disposed || _adminBody is null)
            return;
        RenderAdminHeader();
        _adminBody.Children.Clear();
        if (_adminRetryButton is not null)
            _adminRetryButton.Visibility = _adminError.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (_adminTab == 0)
            RenderReviewTab();
        else
            RenderMuteTab();
    }

    private void RenderReviewTab()
    {
        if (_adminBody is null)
            return;
        string lang = _context.Language;

        var filters = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        (string Filter, string Label)[] options =
        [
            ("pending", DanmakuLocale.ModerationFilterPending(lang)),
            ("released", DanmakuLocale.ModerationFilterReleased(lang)),
            ("banned", DanmakuLocale.ModerationFilterBanned(lang)),
        ];
        foreach ((string filter, string label) in options)
        {
            bool selected = string.Equals(_adminFilter, filter, StringComparison.Ordinal);
            var button = new Button
            {
                Content = label,
                FontSize = 11,
                Padding = new Thickness(8, 2, 8, 2),
                MinHeight = 24,
                MinWidth = 0,
                BorderThickness = new Thickness(1),
                CornerRadius = _theme.SmallRadius(),
                Background = new SolidColorBrush(selected
                    ? DanmakuTheme.Mix(_theme.SurfaceColor, _theme.AccentColor, _theme.IsDark ? 0.30 : 0.18)
                    : Colors.Transparent),
                BorderBrush = new SolidColorBrush(selected ? _theme.AccentColor : _theme.LineColor),
                Foreground = new SolidColorBrush(selected ? _theme.TextColor : _theme.MutedColor),
            };
            AutomationProperties.SetAutomationId(button, $"DanmakuAdminFilter_{filter}");
            string captured = filter;
            button.Click += (_, _) =>
            {
                if (_disposed || string.Equals(_adminFilter, captured, StringComparison.Ordinal))
                    return;
                _adminFilter = captured;
                _adminNote = string.Empty;
                SaveAdminFilter(captured);
                _context.PlaySound("select");
                _ = RefreshAdminAsync(force: true);
            };
            filters.Children.Add(button);
        }
        _adminBody.Children.Add(filters);

        if (_adminLoading && _adminReviews.Count == 0)
        {
            _adminBody.Children.Add(HintText(DanmakuLocale.ModerationLoading(lang)));
            return;
        }
        if (!_adminLoading && _adminReviews.Count == 0)
        {
            _adminBody.Children.Add(HintText(string.Equals(_adminFilter, "pending", StringComparison.Ordinal)
                ? DanmakuLocale.ModerationEmptyPending(lang)
                : DanmakuLocale.ModerationEmptyDecided(lang)));
            return;
        }
        foreach (DanmakuWordReview record in _adminReviews)
            _adminBody.Children.Add(BuildReviewCard(record));
    }

    private void RenderMuteTab()
    {
        if (_adminBody is null)
            return;
        string lang = _context.Language;
        if (_adminLoading && _adminMutes.Count == 0)
        {
            _adminBody.Children.Add(HintText(DanmakuLocale.ModerationLoading(lang)));
            return;
        }
        if (!_adminLoading && _adminMutes.Count == 0)
        {
            _adminBody.Children.Add(HintText(DanmakuLocale.ModerationEmptyMutes(lang)));
            return;
        }
        foreach (DanmakuMuteRecord record in _adminMutes)
            _adminBody.Children.Add(BuildMuteCard(record));
    }

    private FrameworkElement BuildReviewCard(DanmakuWordReview record)
    {
        string lang = _context.Language;
        var stack = new StackPanel { Spacing = 3 };

        var author = new TextBlock
        {
            Text = DisplayAuthor(record, lang),
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = _theme.TextBrush,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var stamp = new TextBlock
        {
            Text = record.ReceivedAt is { } received ? DanmakuModerationClock.Beijing(received) : string.Empty,
            FontSize = 10.5,
            Foreground = _theme.MutedBrush,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var head = new Grid { ColumnSpacing = 6 };
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(author, 0);
        Grid.SetColumn(stamp, 1);
        head.Children.Add(author);
        head.Children.Add(stamp);
        stack.Children.Add(head);

        if (record.MatchedWord.Length > 0)
        {
            stack.Children.Add(new TextBlock
            {
                Text = DanmakuLocale.ModerationRule(lang, record.MatchedWord),
                FontSize = 10.5,
                Foreground = new SolidColorBrush(DanmakuTheme.Mix(_theme.MutedColor, DangerInk(),
                    _theme.IsDark ? 0.55 : 0.45)),
                TextWrapping = TextWrapping.Wrap,
                MaxLines = 2,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
        }

        stack.Children.Add(new TextBlock
        {
            Text = record.MessageText.Length > 0 ? record.MessageText : "…",
            FontSize = 12.5,
            Foreground = _theme.TextBrush,
            TextWrapping = TextWrapping.Wrap,
            MaxLines = 4,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });

        if (record.IsPending)
        {
            var release = MakeModerationButton(DanmakuLocale.ModerationRelease(lang), primary: false, danger: false);
            AutomationProperties.SetAutomationId(release, "DanmakuAdminRelease");
            release.Click += (_, _) =>
            {
                if (_adminOpen && _adminReviews.Contains(record))
                    _ = DecideReviewAsync(record, ban: false, null);
            };
            var ban = MakeModerationButton(DanmakuLocale.ModerationBan(lang), primary: true, danger: true);
            AutomationProperties.SetAutomationId(ban, "DanmakuAdminBan");
            ban.Click += (_, _) =>
            {
                if (_adminOpen && ban.IsLoaded && _adminReviews.Any(current => ReferenceEquals(record, current)))
                    _ = ModerateReviewAsync(record);
            };
            var actions = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(0, 3, 0, 0),
            };
            actions.Children.Add(release);
            actions.Children.Add(ban);
            stack.Children.Add(actions);
        }
        else
        {
            var state = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                Margin = new Thickness(0, 3, 0, 0),
            };
            state.Children.Add(StatusBadge(record));
            if (record.IsBanned)
            {
                state.Children.Add(new TextBlock
                {
                    Text = record.BanWithoutMute
                        ? DanmakuLocale.ModerationBanNoMute(lang)
                        : record.Permanent
                            ? DanmakuLocale.ModerationPermanent(lang)
                            : record.SanctionExpiresAt is { } until
                                ? DanmakuLocale.ModerationMuteUntil(lang, DanmakuModerationClock.Beijing(until))
                                : DanmakuLocale.ModerationBanNoMute(lang),
                    FontSize = 10.5,
                    Foreground = _theme.MutedBrush,
                    VerticalAlignment = VerticalAlignment.Center,
                });
            }
            stack.Children.Add(state);
        }

        return new Border
        {
            Background = new SolidColorBrush(DanmakuTheme.Mix(_theme.SurfaceColor, _theme.TextColor,
                _theme.IsHighContrast ? 0 : (_theme.IsDark ? 0.06 : 0.035))),
            BorderBrush = _theme.LineBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = _theme.ControlRadius(),
            Padding = new Thickness(9, 7, 9, 7),
            Child = stack,
        };
    }

    private Border StatusBadge(DanmakuWordReview record)
    {
        string lang = _context.Language;
        (string text, Color tint) = record.IsReleased
            ? (DanmakuLocale.ModerationStatusReleased(lang),
                _theme.IsDark ? Color.FromArgb(255, 0x8B, 0xE0, 0xA8) : Color.FromArgb(255, 0x1F, 0x7A, 0x45))
            : record.IsBanned
                ? (DanmakuLocale.ModerationStatusBanned(lang), DangerInk())
                : (DanmakuLocale.ModerationStatusPending(lang), _theme.MutedColor);

        var label = new TextBlock
        {
            Text = text,
            FontSize = 10.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(tint),
        };
        return new Border
        {
            Background = new SolidColorBrush(DanmakuTheme.WithAlpha(
                DanmakuTheme.Mix(_theme.SurfaceColor, tint, 0.22), 235)),
            BorderBrush = new SolidColorBrush(DanmakuTheme.Mix(_theme.LineColor, tint, 0.5)),
            BorderThickness = new Thickness(1),
            CornerRadius = _theme.PillRadius(18),
            Padding = new Thickness(7, 1, 7, 1),
            Child = label,
            VerticalAlignment = VerticalAlignment.Center,
        };
    }

    private FrameworkElement BuildMuteCard(DanmakuMuteRecord record)
    {
        string lang = _context.Language;
        var stack = new StackPanel { Spacing = 3 };
        stack.Children.Add(new TextBlock
        {
            Text = record.MessageText.Length > 0 ? record.MessageText : "…",
            FontSize = 12.5,
            Foreground = _theme.TextBrush,
            TextWrapping = TextWrapping.Wrap,
            MaxLines = 3,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });

        string expiry = record.Permanent
            ? DanmakuLocale.ModerationPermanent(lang)
            : record.ExpiresAt is { } until
                ? DanmakuLocale.ModerationMuteUntil(lang, DanmakuModerationClock.Beijing(until))
                : DanmakuLocale.ModerationPermanent(lang);
        var meta = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        meta.Children.Add(new TextBlock
        {
            Text = DanmakuMuteDuration.Label(lang, record.Duration),
            FontSize = 10.5,
            Foreground = _theme.MutedBrush,
        });
        meta.Children.Add(new TextBlock
        {
            Text = expiry,
            FontSize = 10.5,
            Foreground = _theme.MutedBrush,
        });
        stack.Children.Add(meta);

        var lift = MakeModerationButton(DanmakuLocale.ModerationLift(lang), primary: false, danger: true);
        var liftRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 3, 0, 0),
        };
        liftRow.Children.Add(lift);

        // 二次确认（内联）防误触：点一次只是把确认条展开，真正动手要再点一次。
        var confirm = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            HorizontalAlignment = HorizontalAlignment.Right,
            Visibility = Visibility.Collapsed,
            Margin = new Thickness(0, 3, 0, 0),
        };
        confirm.Children.Add(new TextBlock
        {
            Text = DanmakuLocale.ModerationLiftConfirm(lang),
            FontSize = 10.5,
            Foreground = _theme.MutedBrush,
            VerticalAlignment = VerticalAlignment.Center,
        });
        var no = MakeModerationButton(DanmakuLocale.ModerationLiftNo(lang), primary: false, danger: false);
        var yes = MakeModerationButton(DanmakuLocale.ModerationLiftYes(lang), primary: true, danger: true);
        AutomationProperties.SetAutomationId(lift, "DanmakuAdminLift");
        AutomationProperties.SetAutomationId(no, "DanmakuAdminLiftCancel");
        AutomationProperties.SetAutomationId(yes, "DanmakuAdminLiftConfirm");
        confirm.Children.Add(no);
        confirm.Children.Add(yes);

        lift.Click += (_, _) =>
        {
            _context.PlaySound("selected");
            liftRow.Visibility = Visibility.Collapsed;
            confirm.Visibility = Visibility.Visible;
        };
        no.Click += (_, _) =>
        {
            _context.PlaySound("back");
            confirm.Visibility = Visibility.Collapsed;
            liftRow.Visibility = Visibility.Visible;
        };
        yes.Click += (_, _) =>
        {
            if (_adminOpen && confirm.Visibility == Visibility.Visible && yes.IsLoaded &&
                _adminMutes.Any(current => ReferenceEquals(current, record)))
                _ = LiftMuteAsync(record);
        };

        stack.Children.Add(liftRow);
        stack.Children.Add(confirm);

        return new Border
        {
            Background = new SolidColorBrush(DanmakuTheme.Mix(_theme.SurfaceColor, _theme.TextColor,
                _theme.IsHighContrast ? 0 : (_theme.IsDark ? 0.06 : 0.035))),
            BorderBrush = _theme.LineBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = _theme.ControlRadius(),
            Padding = new Thickness(9, 7, 9, 7),
            Child = stack,
        };
    }

    private async Task RefreshAdminAsync(bool force)
    {
        if (_disposed || !_actions.CanModerate || !_adminOpen)
            return;
        if (!force && _adminLoading)
            return;

        int generation = ++_adminGeneration;
        _adminLoading = true;
        _adminError = string.Empty;
        RenderAdminHeader();
        if (_adminStatus is not null)
        {
            _adminStatus.Text = DanmakuLocale.ModerationLoading(_context.Language);
            _adminStatus.Foreground = _theme.MutedBrush;
        }

        try
        {
            if (_adminTab == 0)
            {
                DanmakuWordReviewPage page = await _actions
                    .ListWordReviewsAsync(_adminFilter, 50, null, _cancel).ConfigureAwait(true);
                if (_disposed || generation != _adminGeneration)
                    return;
                if (!page.Ok)
                {
                    _adminError = page.Detail;
                }
                else
                {
                    _adminReviews.Clear();
                    _adminReviews.AddRange(page.Records);
                    if (string.Equals(_adminFilter, "pending", StringComparison.Ordinal))
                    {
                        _pendingReviews.Clear();
                        foreach (DanmakuWordReview record in page.Records)
                            _pendingReviews[record.Id] = record;
                        _pendingReviewsKnown = true;
                        SetPendingReviewCount(_pendingReviews.Count);
                        if (_reviewPeekRecord is { } peek && !_pendingReviews.ContainsKey(peek.Id))
                            HideReviewPeek();
                    }
                }
            }
            else
            {
                DanmakuMutesResult mutes = await _actions.ListMutesAsync(_cancel).ConfigureAwait(true);
                if (_disposed || generation != _adminGeneration)
                    return;
                if (!mutes.Ok)
                {
                    _adminError = mutes.Detail;
                }
                else
                {
                    _adminMutes.Clear();
                    _adminMutes.AddRange(mutes.Mutes);
                }
            }
        }
        catch (Exception error) when (error is InvalidOperationException or OperationCanceledException
                                          or System.Runtime.InteropServices.COMException)
        {
            _adminError = error is OperationCanceledException
                ? DanmakuLocale.ModerationLoadCanceled(_context.Language)
                : DanmakuLocale.ModerationLoadFailedGeneric(_context.Language);
            _ = error;
        }
        finally
        {
            if (!_disposed && generation == _adminGeneration)
            {
                _adminLoading = false;
                if (_adminStatus is not null)
                {
                    if (_adminError.Length > 0)
                    {
                        _adminStatus.Text = DanmakuLocale.ModerationLoadFailed(_context.Language, _adminError);
                        _adminStatus.Foreground = new SolidColorBrush(DangerInk());
                    }
                    else if (_adminNote.Length > 0)
                    {
                        _adminStatus.Text = _adminNote;
                        _adminStatus.Foreground = new SolidColorBrush(_theme.AccentStrongColor);
                    }
                    else
                    {
                        _adminStatus.Text = string.Empty;
                        _adminStatus.Foreground = _theme.MutedBrush;
                    }
                }
                RenderAdminBody();
            }
        }
    }

    private void UpsertAdminReview(DanmakuWordReview record)
    {
        bool matches = string.Equals(_adminFilter, "all", StringComparison.Ordinal) ||
                       string.Equals(_adminFilter, record.Status, StringComparison.Ordinal);
        int index = _adminReviews.FindIndex(item => string.Equals(item.Id, record.Id, StringComparison.Ordinal));
        if (matches)
        {
            if (index >= 0)
                _adminReviews[index] = record;
            else
                _adminReviews.Insert(0, record);
        }
        else if (index >= 0)
        {
            _adminReviews.RemoveAt(index);
        }
        RenderAdminBody();
    }

    // —— 复核决断 / 解禁 ——

    private async Task DecideReviewAsync(DanmakuWordReview record, bool ban, string? duration)
    {
        if (_disposed || !_actions.CanModerate || !record.IsPending || _moderationBusy)
            return;
        _moderationBusy = true;
        string lang = _context.Language;
        try
        {
            DanmakuWordDecisionResult decision = await _actions
                .DecideWordReviewAsync(record.Id, ban ? "ban" : "release", ban ? duration : null, _cancel)
                .ConfigureAwait(true);
            if (_disposed)
                return;
            if (!decision.Ok)
            {
                ModerationNote(decision.Detail);
                return;
            }
            _pendingReviews.Remove(record.Id);
            SetPendingReviewCount(_pendingReviews.Count);
            if (_reviewPeekRecord is { } peek && string.Equals(peek.Id, record.Id, StringComparison.Ordinal))
                HideReviewPeek();
            ModerationNote(ban
                ? decision.Permanent || string.Equals(decision.Duration, "permanent", StringComparison.Ordinal)
                    ? DanmakuLocale.ModerationDialogDonePermanent(lang)
                    : DanmakuLocale.ModerationDialogDone(lang,
                        DanmakuMuteDuration.Label(lang, decision.Duration.Length > 0 ? decision.Duration : duration ?? string.Empty))
                : DanmakuLocale.ModerationDialogReleased(lang));
            if (_adminOpen)
                await RefreshAdminAsync(force: true).ConfigureAwait(true);
        }
        catch (Exception error) when (error is InvalidOperationException or OperationCanceledException
                                          or System.Runtime.InteropServices.COMException)
        {
            _context.Log.Warn($"复核决断失败（{error.GetType().Name}）：{error.Message}");
        }
        finally
        {
            _moderationBusy = false;
            UpdateThinkingDockVisibility();
            LayoutEverything();
        }
    }

    private async Task LiftMuteAsync(DanmakuMuteRecord record)
    {
        if (_disposed || !_actions.CanModerate || _moderationBusy)
            return;
        _moderationBusy = true;
        try
        {
            DanmakuLiftMuteResult result = await _actions.LiftMuteAsync(record.Id, _cancel).ConfigureAwait(true);
            if (_disposed)
                return;
            if (!result.Ok)
            {
                ModerationNote(result.Detail);
                return;
            }
            _adminMutes.RemoveAll(item => string.Equals(item.Id, record.Id, StringComparison.Ordinal));
            ModerationNote(DanmakuLocale.ModerationLifted(_context.Language));
            RenderAdminBody();
        }
        catch (Exception error) when (error is InvalidOperationException or OperationCanceledException
                                          or System.Runtime.InteropServices.COMException)
        {
            _context.Log.Warn($"解除禁言失败（{error.GetType().Name}）：{error.Message}");
        }
        finally
        {
            _moderationBusy = false;
        }
    }

    // —— 统一的禁言时长弹窗（三处共用） ——

    private void OnCanvasModerationRequested(object? sender, DanmakuMessage message) =>
        _ = ModerateMessageAsync(message);

    private async Task ModerateMessageAsync(DanmakuMessage message)
    {
        if (_disposed || !_actions.CanModerate)
            return;
        if (message.Id.Length == 0 || message.Admin || message.IsModeration || message.IsAi)
            return;
        if (_moderationBusy || _moderationDialog?.IsOpen == true)
            return;

        string lang = _context.Language;
        var target = new DanmakuModerationTarget(DanmakuModerationTargetKind.Message, message.Id,
            DanmakuChip.DisplayName(message, lang), message.Text, string.Empty,
            message.Anonymous && !message.Member);
        await RunModerationDialogAsync(target, reopenAdmin: _adminOpen).ConfigureAwait(true);
    }

    private async Task ModerateReviewAsync(DanmakuWordReview record)
    {
        if (_disposed || !_actions.CanModerate || !record.IsPending)
            return;
        if (_moderationBusy || _moderationDialog?.IsOpen == true)
            return;

        string lang = _context.Language;
        var target = new DanmakuModerationTarget(DanmakuModerationTargetKind.WordReview, record.Id,
            DisplayAuthor(record, lang), record.MessageText, record.MatchedWord, record.Author.Length == 0);
        DanmakuModerationOutcome? outcome =
            await RunModerationDialogAsync(target, reopenAdmin: _adminOpen).ConfigureAwait(true);
        if (outcome is not { Ok: true } || _disposed)
            return;

        _pendingReviews.Remove(record.Id);
        SetPendingReviewCount(_pendingReviews.Count);
        if (_reviewPeekRecord is { } peek && string.Equals(peek.Id, record.Id, StringComparison.Ordinal))
            HideReviewPeek();
    }

    private bool ShowModeration(Flyout flyout, Action closed)
    {
        if (!_root.Resources.ContainsKey("LauncherVI.Danmaku.Offscreen")) return false;
        var body = (FrameworkElement)flyout.Content;
        flyout.Content = null;
        flyout.Content = new ScrollViewer { Content = body, MaxHeight = Math.Max(1, _height - 40) };
        return ShowInline(flyout, "Moderation", closed);
    }

    private async Task<DanmakuModerationOutcome?> RunModerationDialogAsync(DanmakuModerationTarget target,
        bool reopenAdmin)
    {
        _moderationBusy = true;
        // 回执先攒着：要不要当场弹轻提示，取决于结束后面板会不会自动重开。
        string note = string.Empty;
        try
        {
            // 同一时刻只留一个 Flyout：先把历史 / 样式 / 管理 / 通知收掉，再开禁言弹窗。
            try
            {
                HidePanel(_historyFlyout);
            }
            catch (Exception error) when (error is InvalidOperationException or ObjectDisposedException)
            {
                _ = error;
            }
            HidePanel(_styleFlyout);
            HidePanel(_adminFlyout);
            _noticeFlyout?.Hide();
            UpdateThinkingDockVisibility();

            _moderationDialog ??= new DanmakuModerationDialog(_theme, _actions, _context.Log,
                () => _context.Language);
            DanmakuModerationOutcome outcome =
                await _moderationDialog.ShowAsync(target, _dock, _cancel, ShowModeration, HidePanel).ConfigureAwait(true);
            if (_disposed)
                return null;

            if (outcome.Ok)
            {
                string lang = _context.Language;
                note = target.Kind == DanmakuModerationTargetKind.WordReview
                    ? outcome.Detail
                    : string.Equals(outcome.Duration, "permanent", StringComparison.Ordinal)
                        ? DanmakuLocale.ModerationDialogDonePermanent(lang)
                        : DanmakuLocale.ModerationDialogDone(lang, DanmakuMuteDuration.Label(lang, outcome.Duration));
            }
            else if (outcome.Detail.Length > 0)
            {
                note = outcome.Detail;
            }

            // 面板马上会重开：这一句必须留在面板底部，别先弹一个会被重开动作秒关的轻提示。
            bool keepInPanel = reopenAdmin && !_disposed && _actions.CanModerate;
            if (!keepInPanel)
                ModerationNote(note);
            return outcome;
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException
                                          or System.Runtime.InteropServices.COMException)
        {
            _context.Log.Error("管理封禁弹窗失败", error);
            return null;
        }
        finally
        {
            _moderationBusy = false;
            UpdateThinkingDockVisibility();
            LayoutEverything();
            if (reopenAdmin && !_disposed && _actions.CanModerate)
            {
                ShowAdminFlyout();
                // ShowAdminFlyout 会顺手 Hide 掉通知轻提示、并触发一次拉取：打开之后再写回执，
                // 拉取结束时会由 RefreshAdminAsync 从 _adminNote 里把它补回底部状态行。
                NoteAdminStatus(note);
            }
        }
    }

    /// <summary>把一句话写进管理面板底部（持久，直到关面板 / 切 Tab / 换筛选）。</summary>
    private void NoteAdminStatus(string note)
    {
        if (note.Length == 0 || _adminStatus is null)
            return;
        _adminNote = note;
        _adminStatus.Text = note;
        _adminStatus.Foreground = new SolidColorBrush(_theme.AccentStrongColor);
    }

    /// <summary>管理面板开着就把结果写在面板底部，否则弹一条轻提示（避免两个 Flyout 打架）。</summary>
    private void ModerationNote(string text)
    {
        if (text.Length == 0)
            return;
        if (_adminOpen && _adminStatus is not null)
        {
            NoteAdminStatus(text);
            return;
        }
        FlashNotice(text);
    }

    private void ConfigureSubtleIconButton(Button button, FontIcon icon, string automationId, string name, string tooltip)
    {
        button.Content = icon;
        button.Width = 30;
        button.Height = 32;
        button.MinWidth = 30;
        button.MinHeight = 32;
        button.Padding = new Thickness(0);
        button.BorderThickness = new Thickness(0);
        button.Background = new SolidColorBrush(Colors.Transparent);
        button.HorizontalContentAlignment = HorizontalAlignment.Center;
        button.VerticalContentAlignment = VerticalAlignment.Center;
        button.UseSystemFocusVisuals = true;
        AutomationProperties.SetAutomationId(button, automationId);
        AutomationProperties.SetName(button, name);
        ToolTipService.SetToolTip(button, tooltip);
    }

    private void OnDockPointerWheelChanged(object sender, PointerRoutedEventArgs args)
    {
        if (_disposed || _historyOpen || _mentionPopup is { IsOpen: true })
            return;
        int delta = args.GetCurrentPoint(_root).Properties.MouseWheelDelta;
        if (_board.HandleWheelDelta(delta))
            args.Handled = true;
    }

    private void OnDockPreviewKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (_disposed || _imeComposing || args.Handled || args.KeyStatus.IsMenuKeyDown)
            return;

        if (args.Key == Windows.System.VirtualKey.Escape)
        {
            if (_mentionPopup is { IsOpen: true })
            {
                CloseMentionPopup();
                _context.PlaySound("back");
                args.Handled = true;
                return;
            }
            if (_replyTarget is not null)
            {
                ClearReplyTarget();
                _context.PlaySound("back");
                args.Handled = true;
                return;
            }
            if (_dockExpanded)
            {
                SetDockExpanded(false, playSound: true, moveFocus: true);
                args.Handled = true;
            }
            return;
        }

        if (!_dockExpanded || _dock.XamlRoot is not { } xamlRoot)
            return;

        Control? focused = FocusManager.GetFocusedElement(xamlRoot) as Control;
        if (focused is null)
            return;

        if (args.Key == Windows.System.VirtualKey.Up)
        {
            if (ReferenceEquals(focused, _historyButton))
            {
                args.Handled = true;
                _context.PlaySound("selected");
                ShowHistory();
                return;
            }
            if (ReferenceEquals(focused, _styleButton))
            {
                args.Handled = true;
                _context.PlaySound("selected");
                ShowStyleFlyout();
                return;
            }
            return;
        }

        if (args.Key is not (Windows.System.VirtualKey.Left or Windows.System.VirtualKey.Right))
            return;

        bool moveRight = args.Key == Windows.System.VirtualKey.Right;
        if (ReferenceEquals(focused, _inlineSend))
        {
            // 输入框内有文字时仅在光标抵达首/尾边界才跳到相邻按钮，不影响正常编辑。
            int length = _inlineSend.Text?.Length ?? 0;
            bool atEdge = moveRight
                ? (_inlineSend.SelectionLength == 0 && _inlineSend.SelectionStart >= length)
                : (_inlineSend.SelectionLength == 0 && _inlineSend.SelectionStart == 0);
            if (!atEdge)
                return;
        }

        List<Control> controls = VisibleDockControls();
        int currentIndex = controls.IndexOf(focused);
        if (currentIndex < 0)
            return;

        int nextIndex = currentIndex + (moveRight ? 1 : -1);
        if (nextIndex < 0 || nextIndex >= controls.Count)
        {
            args.Handled = true;
            return;
        }

        args.Handled = true;
        if (controls[nextIndex].Focus(FocusState.Keyboard))
            _context.PlaySound("select");
    }

    private List<Control> VisibleDockControls()
    {
        // 管理入口是包在 _adminShell 里的：外壳收起时它不算可聚焦项，方向键不能跳进看不见的格子。
        var all = new List<Control>(6) { _historyButton, _styleButton };
        if (_adminShell.Visibility == Visibility.Visible)
            all.Add(_adminButton);
        all.Add(_inlineSend);
        all.Add(_sendButton);
        all.Add(_toggleButton);

        var visible = new List<Control>(all.Count);
        foreach (Control control in all)
        {
            if (control.Visibility == Visibility.Visible && control.IsEnabled)
                visible.Add(control);
        }
        return visible;
    }

    private MenuFlyout BuildToggleContextMenu()
    {
        string lang = _context.Language;
        var menu = new MenuFlyout();
        menu.Opening += (_, _) =>
        {
            menu.Items.Clear();
            var expandItem = new MenuFlyoutItem
            {
                Text = _dockExpanded ? DanmakuLocale.CollapseDockTooltip(lang) : DanmakuLocale.ExpandDockTooltip(lang),
                Icon = new FontIcon { Glyph = _dockExpanded ? "\uE70D" : "\uE70E", FontFamily = _theme.IconFont },
            };
            expandItem.Click += (_, _) => SetDockExpanded(!_dockExpanded, playSound: true, moveFocus: true);
            menu.Items.Add(expandItem);

            menu.Items.Add(new MenuFlyoutSeparator());

            var historyItem = new MenuFlyoutItem
            {
                Text = DanmakuLocale.HistoryTitle(lang),
                Icon = new FontIcon { Glyph = "\uE81C", FontFamily = _theme.IconFont },
            };
            historyItem.Click += (_, _) =>
            {
                _context.PlaySound("selected");
                ShowHistory();
            };
            menu.Items.Add(historyItem);

            var styleItem = new MenuFlyoutItem
            {
                Text = DanmakuLocale.StyleTitle(lang),
                Icon = new FontIcon { Glyph = "\uE790", FontFamily = _theme.IconFont },
            };
            styleItem.Click += (_, _) =>
            {
                _context.PlaySound("selected");
                ShowStyleFlyout();
            };
            menu.Items.Add(styleItem);
        };
        return menu;
    }

    private void ApplyDockVisualState(bool expanded)
    {
        Visibility expandedVis = expanded ? Visibility.Visible : Visibility.Collapsed;
        _dock.Visibility = expandedVis;
        _historyButton.Visibility = expandedVis;
        _styleButton.Visibility = expandedVis;
        _adminShell.Visibility = expanded && (_actions?.CanModerate ?? false) ? Visibility.Visible : Visibility.Collapsed;
        _inlineSend.Visibility = expandedVis;
        _sendButton.Visibility = expandedVis;
        _quoteBar.Visibility = expanded && _replyTarget is not null ? Visibility.Visible : Visibility.Collapsed;
    }

    // —— 发送可用状态与限制倒计时 ——

    private void UpdateSendButton()
    {
        bool enabled = _inlineSend.IsEnabled && !_sending && !string.IsNullOrWhiteSpace(_inlineSend.Text);
        _sendButton.IsEnabled = enabled;
        _sendIcon.Foreground = _theme.Widget is null
            ? (enabled ? _theme.AccentLabelBrush : _theme.MutedBrush)
            : (enabled ? _sendButton.Foreground : _inlineSend.PlaceholderForeground);
    }

    private void RefreshSendAvailability()
    {
        if (_disposed)
            return;

        ExpireLockIfDue();

        bool sendEnabled = _actions?.SendEnabled ?? false;
        string notice = NoticeText(sendEnabled);
        bool locked = _lock != SendLock.None;
        bool canType = sendEnabled && !locked;

        // 发送中改用 IsReadOnly 而非禁用 TextBox：WinUI 3 禁用正在持焦的 TextBox 会把键盘焦点弹到别处。
        _inlineSend.IsEnabled = canType;
        _inlineSend.IsReadOnly = _sending;
        UpdateSendButton();

        string placeholder = notice.Length > 0
            ? notice
            : !_streamConnected
                ? DanmakuLocale.ReconnectingNotice(_context.Language)
                : _defaultPlaceholder;
        if (_shownPlaceholder != placeholder)
        {
            _shownPlaceholder = placeholder;
            _inlineSend.PlaceholderText = placeholder;
        }

        string hint = notice.Length > 0
            ? notice
            : !_streamConnected
                ? DanmakuLocale.ReconnectingNotice(_context.Language)
                : Text("pluginsDanmakuSend", DanmakuLocale.SendLabel(_context.Language));
        AutomationProperties.SetHelpText(_sendButton, hint);
        AutomationProperties.SetHelpText(_inlineSend, hint);
        ToolTipService.SetToolTip(_inlineSend, notice.Length > 0 ? notice : (!_streamConnected ? hint : null));
    }

    private string NoticeText(bool sendEnabled)
    {
        if (!sendEnabled)
            return Text("pluginsDanmakuSendOff", "发送已关闭。请在「设置 → 小组件 → 弹幕外观与过滤」中打开「允许发送弹幕」。");

        switch (_lock)
        {
            case SendLock.Muted:
                if (_lockPermanent)
                    return Text("pluginsDanmakuMuteForever", "已被永久禁言，不能发送弹幕");
                return _lockUntil is { } until
                    ? Format(_lockCommunity
                            ? Text("pluginsDanmakuCommunityMuteUntil", "社区禁言至 {0}")
                            : Text("pluginsDanmakuMuteUntil", "已被禁言，至 {0}"),
                        Clock(until))
                    : NonEmpty(_lockReason, Text("pluginsDanmakuMute", "已被禁言，暂时不能发送弹幕"));
            case SendLock.RateLimited:
                return NonEmpty(_lockReason, Text("pluginsDanmakuSendRateLimited", "发送太频繁，稍后再试"))
                       + CountdownSuffix();
            case SendLock.Closed:
                return Text("pluginsDanmakuClosed", DanmakuLocale.ClosedNotice(_context.Language));
            default:
                return string.Empty;
        }
    }

    private string CountdownSuffix()
    {
        if (_lockUntil is not { } resume)
            return string.Empty;
        int seconds = Math.Max(0, (int)Math.Ceiling((resume - DateTimeOffset.Now).TotalSeconds));
        return seconds > 0
            ? Format(Text("pluginsDanmakuRetrySuffix", "（{0} 秒）"), seconds)
            : string.Empty;
    }

    private void ExpireLockIfDue()
    {
        DateTimeOffset now = DateTimeOffset.Now;

        if (_lock != SendLock.None && _lockUntil is { } until && now >= until)
        {
            _context.Log.Info($"发送限制已到期（{_lock}）：输入框恢复");
            _lock = _streamAvailable ? SendLock.None : SendLock.Closed;
            _lockUntil = null;
            _lockPermanent = false;
            _lockCommunity = false;
            _lockReason = string.Empty;
            if (_streamAvailable)
            {
                _flashNotice = Text("pluginsDanmakuSendRestored", "限制已解除，可以发送了");
                _flashUntil = now.AddSeconds(5);
                ShowNoticePopup(_flashNotice);
            }
        }

        if (_flashNotice.Length > 0 && now >= _flashUntil)
        {
            _flashNotice = string.Empty;
            HideNoticePopup();
        }

        EnsureLockTimer();
    }

    private void SetLock(SendLock kind, DateTimeOffset? until, bool permanent, bool community, string reason)
    {
        if (_disposed)
            return;

        if (kind != SendLock.Muted && until is null)
        {
            FlashNotice(reason);
            return;
        }

        _lock = kind;
        _lockPermanent = permanent && kind == SendLock.Muted;
        _lockUntil = _lockPermanent ? null : until;
        _lockCommunity = community && kind == SendLock.Muted;
        _lockReason = Clean(reason);
        _flashNotice = string.Empty;
        HideNoticePopup();

        RefreshSendAvailability();
    }

    private void ClearLock(string note)
    {
        _lock = _streamAvailable ? SendLock.None : SendLock.Closed;
        _lockUntil = null;
        _lockPermanent = false;
        _lockCommunity = false;
        _lockReason = string.Empty;
        if (note.Length > 0 && _streamAvailable)
        {
            _flashNotice = note;
            _flashUntil = DateTimeOffset.Now.AddSeconds(5);
            ShowNoticePopup(note);
        }
        RefreshSendAvailability();
    }

    private bool TryPostToUi(Action action)
    {
        if (_disposed)
            return false;
        if (_dispatcher is null || _dispatcher.HasThreadAccess)
        {
            action();
            return true;
        }
        try
        {
            return _dispatcher.TryEnqueue(() =>
            {
                if (!_disposed)
                    action();
            });
        }
        catch (Exception error) when (error is InvalidOperationException or ObjectDisposedException)
        {
            _ = error;
            return false;
        }
    }

    internal void ApplyStreamConnection(bool connected)
    {
        if (_disposed)
            return;
        if (_dispatcher is not null && !_dispatcher.HasThreadAccess)
        {
            TryPostToUi(() => ApplyStreamConnection(connected));
            return;
        }

        if (_streamConnected == connected)
            return;
        bool reconnected = !_streamConnected && connected;
        _streamConnected = connected;
        RefreshSendAvailability();

        if (reconnected)
        {
            // 流刚重连回来：给断线前挂着的思考留 5 秒对账宽限（服务端重连会重放仍在跑的 pending；
            // 若断线期间已结束且漏掉 done 帧，5 秒后自动收起，不会卡满两分钟）。
            if (_thinking.Count > 0)
            {
                long graceReceivedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 120_000;
                foreach ((string id, ThinkingSession session) in _thinking.ToArray())
                    _thinking[id] = session with { ReceivedAt = Math.Min(session.ReceivedAt, graceReceivedAt) };
            }
            // 立刻重新对账禁言 / 身份 / 复核状态（若令牌已失效会触发宿主静默续期或同步退登）。
            if (_actions.IsSignedIn)
                _ = _actions.RefreshStatusAsync(_cancel);
            SyncModerationStream();
        }
    }

    internal void ApplyAvailability(bool active)
    {
        if (_disposed)
            return;
        if (_dispatcher is not null && !_dispatcher.HasThreadAccess)
        {
            TryPostToUi(() => ApplyAvailability(active));
            return;
        }

        _streamAvailable = active;
        if (!active)
        {
            if (_thinking.Count > 0)
            {
                _thinking.Clear();
                HideThinkingDock();
            }
            if (_lock != SendLock.Muted)
            {
                _lock = SendLock.Closed;
                _lockUntil = null;
                _lockPermanent = false;
                _lockCommunity = false;
                _lockReason = string.Empty;
            }
            RefreshSendAvailability();
            return;
        }

        if (_lock == SendLock.Closed)
            ClearLock(string.Empty);
    }

    private void ApplyMute(DanmakuMuteState state)
    {
        if (_disposed)
            return;
        if (state.Muted)
        {
            SetLock(SendLock.Muted, state.ExpiresAt, state.Permanent, state.Community, string.Empty);
            return;
        }
        if (_lock == SendLock.Muted)
            ClearLock(Text("pluginsDanmakuSendRestored", "限制已解除，可以发送了"));
    }

    private void OnMuteChanged(DanmakuMuteState state)
    {
        if (_disposed)
            return;
        TryPostToUi(() => ApplyMute(state));
    }

    private void ApplySendResult(DanmakuSendResult result)
    {
        switch (result.Outcome)
        {
            case DanmakuSendOutcome.Sent:
            case DanmakuSendOutcome.PendingReview:
                _flashNotice = string.Empty;
                HideNoticePopup();
                if (_lock == SendLock.RateLimited)
                    ClearLock(string.Empty);
                return;
            case DanmakuSendOutcome.Muted:
                SetLock(SendLock.Muted, result.BlockedUntil, result.BlockedPermanent, result.BlockedCommunity, result.Detail);
                return;
            case DanmakuSendOutcome.GuestBotUsed:
                FlashNotice(result.Detail);
                return;
            case DanmakuSendOutcome.RateLimited:
                SetLock(SendLock.RateLimited, RetryAt(result), permanent: false, community: false, result.Detail);
                return;
            default:
                FlashNotice(result.Detail);
                return;
        }
    }

    private static DateTimeOffset? RetryAt(DanmakuSendResult result)
    {
        int seconds = result.RetryAfterSeconds > 0 ? result.RetryAfterSeconds : result.CooldownSeconds;
        return seconds > 0 ? DateTimeOffset.Now.AddSeconds(seconds) : null;
    }

    private void FlashNotice(string message)
    {
        string text = Clean(message);
        if (text.Length == 0)
            return;

        if (_lock != SendLock.None)
        {
            _lockReason = text;
            RefreshSendAvailability();
            return;
        }

        _flashNotice = text;
        _flashUntil = DateTimeOffset.Now.AddSeconds(8);
        ShowNoticePopup(text);
        RefreshSendAvailability();
    }

    private void ShowNoticePopup(string text)
    {
        if (_disposed || !_dockExpanded)
            return;

        try
        {
            if (_noticeFlyout is null || _noticeText is null)
            {
                _noticeText = new TextBlock
                {
                    FontSize = 12,
                    MaxWidth = 280,
                    TextWrapping = TextWrapping.Wrap,
                };
                AutomationProperties.SetAutomationId(_noticeText, "DanmakuSendNotice");
                _noticeFlyout = new Flyout
                {
                    Placement = FlyoutPlacementMode.Top,
                    Content = _noticeText,
                };
            }

            _noticeText.Text = text;
            AutomationProperties.SetName(_noticeText, text);
            _noticeFlyout.ShowAt(_inlineSend, new FlyoutShowOptions
            {
                Placement = FlyoutPlacementMode.Top,
            });
            UpdateThinkingDockVisibility();
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException
                                          or System.Runtime.InteropServices.COMException)
        {
            _ = error;
        }
    }

    private void HideNoticePopup()
    {
        if (_noticeFlyout is null)
            return;
        try
        {
            _noticeFlyout.Hide();
        }
        catch (Exception error) when (error is InvalidOperationException or ObjectDisposedException)
        {
            _ = error;
        }
        UpdateThinkingDockVisibility();
    }

    private void EnsureLockTimer()
    {
        if (_lockTimer is not { } timer)
            return;
        bool wanted = (_lock != SendLock.None && _lockUntil is not null) || _flashNotice.Length > 0;
        if (wanted == timer.IsRunning)
            return;
        try
        {
            if (wanted)
                timer.Start();
            else
                timer.Stop();
        }
        catch (Exception error) when (error is InvalidOperationException or ObjectDisposedException)
        {
            _lockTimer = null;
            _ = error;
        }
    }

    private void OnLockTick(DispatcherQueueTimer sender, object args)
    {
        if (!_disposed)
            RefreshSendAvailability();
    }

    private void OnWidgetLayoutChanged(object? sender, EventArgs args)
    {
        if (_disposed) return;
        CancelDockAnimation();
        ApplyDockVisualState(_dockExpanded);
        LayoutEverything();
    }

    private double FlyoutSpace => _dockExpanded ? _layout.Editor.Top : _layout.Button.Top;
    private const FlyoutPlacementMode DockFlyoutPlacement = FlyoutPlacementMode.TopEdgeAlignedRight;

    private void OnGeometryChanged(OverlayGeometryChangedEventArgs args)
    {
        double width = args.Width;
        double height = args.Height;
        Rect anchor = args.AnchorRect;
        if (_disposed || width <= 0 || height <= 0)
            return;
        bool sizeSame = Math.Abs(width - _width) < 0.5 && Math.Abs(height - _height) < 0.5;
        bool anchorSame = Math.Abs(anchor.X - _anchorRect.X) < 0.5
            && Math.Abs(anchor.Y - _anchorRect.Y) < 0.5
            && Math.Abs(anchor.Width - _anchorRect.Width) < 0.5
            && Math.Abs(anchor.Height - _anchorRect.Height) < 0.5;
        if (sizeSame && anchorSame)
            return;
        CancelDockAnimation();
        ApplyDockVisualState(_dockExpanded);
        _width = width;
        _height = height;
        _anchorRect = anchor;
        LayoutEverything();
    }

    private void LayoutEverything()
    {
        _root.Width = _width;
        _root.Height = _height;
        _boardWindow.Width = _width;
        _boardWindow.Height = _height;

        bool compact = _width > 0 && _width < CompactBreakpoint;
        double marginRight = compact ? CompactDockMarginRight : DockMarginRight;
        double marginBottom = compact ? CompactDockMarginBottom : DockMarginBottom;

        bool hasAnchor = _anchorRect.Width > 0 && _anchorRect.Height > 0;
        double panelRight = hasAnchor
            ? Math.Clamp(_anchorRect.Right, EdgePadding, Math.Max(EdgePadding, _width - EdgePadding))
            : Math.Max(EdgePadding, _width - marginRight);
        double panelTop = hasAnchor
            ? Math.Max(EdgePadding, _anchorRect.Top)
            : Math.Max(EdgePadding, _height - marginBottom - ControlPanelHeight);

        var slot = _widget?.WidgetBounds ?? default;
        if (slot.Width <= 0 || slot.Height <= 0 || slot.Right >= panelRight)
            slot = new Rect(EdgePadding, panelTop, Math.Max(0, panelRight - 150 - EdgePadding), 32);

        bool open = _dock.Visibility == Visibility.Visible;
        double minimum = _adminShell.Visibility == Visibility.Visible ? 260 : 228;
        _dockWidth = DanmakuDockLayout.EditorWidth(slot, panelRight, _width, minimum);
        _dock.Width = _dock.MaxWidth = _dockWidth;
        string placeholder = _dockWidth < 315 && _shownPlaceholder == _defaultPlaceholder
            ? _defaultPlaceholder.Split('（', '(')[0].TrimEnd() : _shownPlaceholder;
        if (_inlineSend.PlaceholderText != placeholder) _inlineSend.PlaceholderText = placeholder;
        if (open)
        {
            _dock.Measure(new Size(_dockWidth, double.PositiveInfinity));
            _dockHeight = Math.Max(42, Math.Ceiling(_dock.DesiredSize.Height));
        }

        Size toggleSize = DanmakuDockLayout.ToggleSize(_width, _height);
        _layout = DanmakuDockLayout.BesideAccount(slot, panelRight, new Size(_dockWidth, _dockHeight), DockGap, toggleSize);
        var button = _layout.Button;
        _toggleButton.Width = _toggleButton.MinWidth = button.Width;
        _toggleButton.Height = _toggleButton.MinHeight = button.Height;
        _toggleIcon.FontSize = 16;
        _toggleLabel.Visibility = button.Width > button.Height ? Visibility.Visible : Visibility.Collapsed;
        if (_toggleLabel.Visibility == Visibility.Visible)
        {
            // Respect Windows text scaling without clipping or widening the hit target.
            _toggleContent.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            if (_toggleContent.DesiredSize.Width > button.Width - 12 || _toggleContent.DesiredSize.Height > button.Height - 4)
                _toggleLabel.Visibility = Visibility.Collapsed;
        }
        Canvas.SetLeft(_toggleButton, _layout.Button.Left);
        Canvas.SetTop(_toggleButton, _layout.Button.Top);
        Canvas.SetLeft(_dock, _layout.Editor.Left);
        Canvas.SetTop(_dock, _layout.Editor.Top);
        Canvas.SetZIndex(_toggleButton, 11);

        // Keep replies and history with the editor, including split layouts.
        double reservedTop = open ? _layout.Editor.Top : _layout.Button.Top;
        bool leftColumn = _layout.UsesLeftColumn(panelRight);
        if (!leftColumn) reservedTop = Math.Min(reservedTop, panelTop);
        void PlaceCard(Border card, double gap)
        {
            if (card.Visibility != Visibility.Visible) return;
            card.Width = card.MaxWidth = _dockWidth;
            card.MaxHeight = Math.Max(0, reservedTop - EdgePadding - gap);
            card.Measure(new Size(_dockWidth, card.MaxHeight));
            reservedTop -= Math.Min(card.MaxHeight, Math.Ceiling(card.DesiredSize.Height)) + gap;
            Canvas.SetLeft(card, _layout.Editor.Left);
            Canvas.SetTop(card, reservedTop);
        }
        PlaceCard(_thinkingDock, _quoteBar.Visibility == Visibility.Visible ? 6 : DockGap);
        PlaceCard(_reviewPeek, DockGap);

        Canvas.SetLeft(_feedAnchor, Math.Max(0, _layout.Editor.Right - 1));
        Canvas.SetTop(_feedAnchor, reservedTop);
        var column = leftColumn ? slot : _widget?.WidgetBoundsAt(1) ?? default;
        Rect band = _layout.FeedBesidePanel(_anchorRect, panelRight, reservedTop, panelTop,
            column.Height > 0 ? column.Top : EdgePadding, EdgePadding, BandGap, _board.IsScrolling);
        _boardWindow.Clip = new RectangleGeometry
        {
            Rect = new Rect(0, band.Top, band.Right < panelRight - .5 ? band.Right : Math.Max(0, _width), band.Height),
        };
        Canvas.SetZIndex(_dock, 10);
        Canvas.SetZIndex(_thinkingDock, 9);
        Canvas.SetZIndex(_reviewPeek, 8);
        Canvas.SetZIndex(_boardWindow, 0);

        _board.UpdateViewport(_width, _height, band, leftColumn);
        if (_historyOpen) SizeHistory();
        LayoutInlinePanel();

        // 思考框 / 窗口尺寸一变就重算落点，而不是直接把正在输入的 @ 弹窗关掉。
        if (_mentionPopup is { IsOpen: true })
            PlaceMentionPopup();
    }

    // —— 点赞 ——

    private async void OnBubbleTapped(object? sender, DanmakuMessage message) => await LikeAsync(message);

    /// <summary>
    /// 给一条弹幕点赞（在屏卡片点一下、或历史条目右键菜单里的「点赞」都走这里）。
    /// 计数以服务端为准；本机"点过没"只用来决定回执文案，不参与是否允许再点。
    /// </summary>
    private async Task LikeAsync(DanmakuMessage message)
    {
        if (_disposed || _actions is null)
            return;

        try
        {
            DanmakuLikeResult result = await _actions.LikeAsync(message.Id, _cancel).ConfigureAwait(true);
            if (_disposed || !result.Ok)
                return;

            _board.ApplyLike(message.Id, result.Count);

            if (_historyVisuals.TryGetValue(message.Id, out DanmakuChip.ChipVisual? visual) && visual.HasLikePanel)
            {
                int next = result.Count > 0 ? result.Count : visual.Likes + 1;
                visual.UpdateLike(next, liked: true);
            }
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException
                                          or System.Runtime.InteropServices.COMException)
        {
            _context.Log.Info($"点赞失败：{error.GetType().Name} {error.Message}");
        }
    }

    // —— 历史弹幕浮层 ——

    private void ShowHistory(bool reload = true)
    {
        if (_disposed || _root.Visibility != Visibility.Visible)
            return;
        try
        {
            CloseMentionPopup();
            HidePanel(_adminFlyout);   // 与右侧栏「管理」互斥：同一时刻只开一个
            if (_historyFlyout is null)
                _historyFlyout = BuildHistoryFlyout();
            if (_historyScroll is not null)
            {
                SizeHistory();
                // 上一次右键菜单若被异常打断，这里兜底把滚动恢复回来。
                _historyScroll.IsHitTestVisible = true;
            }
            _historyStartAtBottom = reload;
            OpenHistoryFlyout(_historyFlyout);
            if (reload)
                LoadHistoryAsync(opening: true);
        }
        catch (Exception error)
        {
            _context.Log.Error("打开历史面板失败", error);
        }
    }

    private Flyout? _inlineFlyout;
    private Border? _inlinePanel;
    private Action? _inlineClosed;

    private void HistoryOpened()
    {
        ApplyHistoryTheme();
        SetHistoryVisible(true);
        if (_historyStartAtBottom && _inlinePanel != null && _historyScroll?.IsLoaded != true)
            return;
        if (_historyStartAtBottom) RestoreHistoryPosition(null);
        _historyStartAtBottom = false;
    }

    private void HidePanel(Flyout? flyout)
    {
        if (flyout is null) return;
        if (!ReferenceEquals(flyout, _inlineFlyout) || _inlinePanel is not { } panel)
        {
            flyout.Hide();
            return;
        }
        panel.SizeChanged -= OnInlinePanelSizeChanged;
        _root.Children.Remove(panel);
        var content = panel.Child;
        panel.Child = null;
        flyout.Content = content;
        _root.Resources.Remove("LauncherVI.Danmaku.Dismiss");
        _inlinePanel = null;
        _inlineFlyout = null;
        var closed = _inlineClosed;
        _inlineClosed = null;
        closed?.Invoke();
    }

    private bool ShowInline(Flyout flyout, string kind, Action closed)
    {
        if (!_root.Resources.ContainsKey("LauncherVI.Danmaku.Offscreen")) return false;
        HidePanel(_inlineFlyout);
        var content = (FrameworkElement)flyout.Content;
        flyout.Content = null;
        var panel = new Border
        {
            Background = _historySurface, BorderBrush = _historyEdge,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(flyout == _historyFlyout ? DanmakuDockLayout.HistoryInset : 8),
            CornerRadius = _theme.ControlRadius(), Child = content,
        };
        AutomationProperties.SetAutomationId(panel, "DanmakuPanel" + kind);
        Canvas.SetZIndex(panel, 10000);
        _inlinePanel = panel;
        _inlineFlyout = flyout;
        _inlineClosed = closed;
        _root.Resources["LauncherVI.Danmaku.Dismiss"] = (Action)(() => HidePanel(_inlineFlyout));
        panel.SizeChanged += OnInlinePanelSizeChanged;
        _root.Children.Add(panel);
        LayoutInlinePanel();
        return true;
    }

    // The offscreen worker captures the canvas, so it cannot rely on native Flyout placement.
    // Keep the same right edge and let late replies grow the panel upwards from the dock.
    private void LayoutInlinePanel()
    {
        if (_inlinePanel is not { } panel) return;
        panel.MaxWidth = Math.Max(1, _width - 2 * EdgePadding);
        panel.MaxHeight = Math.Max(1, Canvas.GetTop(_feedAnchor) - DockGap - EdgePadding);
        panel.Measure(new Size(panel.MaxWidth, panel.MaxHeight));
        PositionInlinePanel(panel, panel.DesiredSize);
    }

    private void OnInlinePanelSizeChanged(object sender, SizeChangedEventArgs args)
    {
        if (_inlinePanel is { } panel && ReferenceEquals(sender, panel))
            PositionInlinePanel(panel, args.NewSize);
    }

    private void PositionInlinePanel(Border panel, Size size)
    {
        Canvas.SetLeft(panel, Math.Max(EdgePadding, _layout.Editor.Right - size.Width));
        Canvas.SetTop(panel, Math.Max(EdgePadding, Canvas.GetTop(_feedAnchor) - DockGap - size.Height));
    }

    private void OpenHistoryFlyout(Flyout flyout)
    {
        if (ShowInline(flyout, "History", () => SetHistoryVisible(false)))
            HistoryOpened();
        else
            flyout.ShowAt(_feedAnchor, new FlyoutShowOptions { Placement = FlyoutPlacementMode.TopEdgeAlignedRight });
    }

    /// <summary>
    /// 历史条目的右键菜单可能被系统轻失焦连带关掉父级浮层（子菜单抢焦点）：动作做完把面板原样放回来。
    /// 不重读网络 —— 缓存里的历史就在手边，重读只会让列表闪一下。
    /// </summary>
    private void RestoreHistoryPanel()
    {
        if (_disposed || _root.Visibility != Visibility.Visible || _historyFlyout is null)
            return;
        try
        {
            OpenHistoryFlyout(_historyFlyout);
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException
                                          or System.Runtime.InteropServices.COMException)
        {
            _context.Log.Warn($"恢复历史面板失败（{error.GetType().Name}）：{error.Message}");
        }
    }

    /// <summary>
    /// 历史面板每一条的右键菜单（<c>MenuFlyout</c> + <c>ContextFlyout</c>，与在屏卡片同一套写法）。
    ///
    /// <para><b>能力集合与在屏卡片保持一致</b>：点赞、引用回复。站点没有"撤回 / 删除自己的弹幕"接口
    /// （<c>/api/danmaku</c> 只有 nonce / 发送 / 点赞 / 历史 / 最近 / 复核），所以这里不造一个假菜单项。</para>
    ///
    /// <para><b>做不到的就禁用，不藏</b>：系统消息不能点赞（<c>DanmakuChip.ChipVisual.Likeable</c> 为假）、
    /// 关掉"允许发送"后不能引用 —— 菜单项显示为灰，玩家知道这里本来能点。</para>
    ///
    /// <para><b>不叠音效</b>：一次右键在 <c>Opened</c> 里发一次 <c>selected</c>，菜单项点击不再补音，
    /// 同一次交互只响一声。</para>
    /// </summary>
    private MenuFlyout BuildHistoryItemContextMenu(DanmakuMessage message, DanmakuChip.ChipVisual visual)
    {
        string lang = _context.Language;
        var menu = new MenuFlyout();
        bool liked = false;

        menu.Opened += (_, _) =>
        {
            _historyMenuOpen++;
            // 菜单开着时历史面板不吃滚动 / 点击：右键一下不该把列表滚走，也不该穿透到下一条。
            if (_historyScroll is not null)
                _historyScroll.IsHitTestVisible = false;
            _context.PlaySound("selected");
        };
        menu.Closed += (_, _) =>
        {
            if (_historyMenuOpen > 0)
                _historyMenuOpen--;
            if (_historyMenuOpen == 0 && _historyScroll is not null)
                _historyScroll.IsHitTestVisible = true;
            if (!liked)
                return;
            // 子菜单抢焦点常常把父级 Flyout 一起轻失焦关掉，而那次关闭可能晚于本回调：
            // 延后一拍再判断，"点完赞历史面板还在"才是玩家预期的结果（引用是故意收起的，不放）。
            TryPostToUi(() =>
            {
                if (!_disposed && !_historyOpen)
                    RestoreHistoryPanel();
            });
        };

        var likeItem = new MenuFlyoutItem
        {
            Text = DanmakuLocale.LikeLabel(lang),
            Icon = new FontIcon { Glyph = "\uEB51", FontFamily = _theme.IconFont },
            IsEnabled = visual.Likeable,
        };
        AutomationProperties.SetAutomationId(likeItem, "DanmakuHistoryItemLike");
        AutomationProperties.SetName(likeItem, DanmakuLocale.LikeLabel(lang));
        likeItem.Click += async (_, _) =>
        {
            liked = true;
            await LikeAsync(message).ConfigureAwait(true);
        };

        var quoteItem = new MenuFlyoutItem
        {
            Text = DanmakuLocale.QuoteReplyLabel(lang),
            Icon = new FontIcon { Glyph = "\uE97A", FontFamily = _theme.IconFont },
            IsEnabled = CanQuoteFromHistory(message),
        };
        AutomationProperties.SetAutomationId(quoteItem, "DanmakuHistoryItemQuote");
        AutomationProperties.SetName(quoteItem, DanmakuLocale.QuoteReplyLabel(lang));
        quoteItem.Click += (_, _) => OnQuoteFromHistory(message);

        menu.Items.Add(likeItem);
        menu.Items.Add(quoteItem);

        // 管理入口：只有拿到管理权限、且这条不是系统 / AI / 管理公告、带编号时才有这一行。
        if ((_actions?.CanModerate ?? false) && !message.Admin && !message.IsModeration && !message.IsAi &&
            message.Id.Length > 0)
        {
            menu.Items.Add(new MenuFlyoutSeparator());
            var banItem = new MenuFlyoutItem
            {
                Text = DanmakuLocale.ModerationBanAction(lang),
                Icon = new FontIcon { Glyph = "\uE72E", FontFamily = _theme.IconFont },
            };
            AutomationProperties.SetAutomationId(banItem, "DanmakuHistoryItemModerate");
            AutomationProperties.SetName(banItem, DanmakuLocale.ModerationBanAction(lang));
            ToolTipService.SetToolTip(banItem, DanmakuLocale.ModerationBanHint(lang));
            DanmakuMessage captured = message;
            banItem.Click += (_, _) => _ = ModerateMessageAsync(captured);
            menu.Items.Add(banItem);
        }

        return menu;
    }

    /// <summary>引用回复能不能点：发送关掉了、系统消息、没有编号 —— 这三种都只能禁用。</summary>
    private bool CanQuoteFromHistory(DanmakuMessage message) =>
        _actions?.SendEnabled == true && !message.IsModeration && message.Id.Length > 0;

    private void SizeHistory()
    {
        if (_historyScroll is null) return;
        Size size = DanmakuDockLayout.HistorySize(_dockWidth, _height, Canvas.GetTop(_feedAnchor));
        _historyScroll.Width = size.Width;
        _historyScroll.MaxHeight = size.Height;
    }

    private void SetHistoryVisible(bool visible)
    {
        _historyOpen = visible;
        _boardWindow.IsHitTestVisible = !visible;
        _boardWindow.OpacityTransition = DanmakuWhaleAnimation.MotionEnabled && DanmakuWhaleAnimation.SystemAnimationsEnabled
            ? new ScalarTransition { Duration = TimeSpan.FromMilliseconds(145) } : null;
        _boardWindow.Opacity = visible ? 0 : 1;
        UpdateThinkingDockVisibility();
    }

    private Flyout BuildHistoryFlyout()
    {
        var list = new StackPanel();
        var status = new TextBlock
        {
            FontSize = 11.5,
            Foreground = _theme.MutedBrush,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var retryButton = new Button
        {
            Content = DanmakuLocale.Pick(_context.Language, "重试", "重試", "Retry", "再試行"),
            FontSize = 11.5,
            Padding = new Thickness(8, 2, 8, 2),
            MinHeight = 24,
            BorderThickness = new Thickness(1),
            BorderBrush = _theme.LineBrush,
            Background = new SolidColorBrush(Colors.Transparent),
            Foreground = _theme.AccentStrongBrush,
            CornerRadius = _theme.SmallRadius(),
            Visibility = Visibility.Collapsed,
            VerticalAlignment = VerticalAlignment.Center,
        };
        retryButton.Click += (_, _) =>
        {
            _context.PlaySound("selected");
            LoadHistoryAsync();
        };

        var header = new Grid { ColumnSpacing = 8, Margin = new Thickness(6, 2, 6, 0) };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(status, 0);
        Grid.SetColumn(retryButton, 1);
        header.Children.Add(status);
        header.Children.Add(retryButton);

        var scroll = new ScrollViewer
        {
            Content = list,
            Padding = new Thickness(0, 0, 8, 0),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollMode = ScrollMode.Enabled,
            HorizontalScrollMode = ScrollMode.Disabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };
        scroll.Loaded += (_, _) =>
        {
            if (_inlinePanel != null && _historyOpen && _historyStartAtBottom)
            {
                _historyStartAtBottom = false;
                RestoreHistoryPosition(null);
            }
        };
        AutomationProperties.SetAutomationId(scroll, "DanmakuHistoryList");
        AutomationProperties.SetName(scroll, DanmakuLocale.HistoryTitle(_context.Language));
        var flyout = new Flyout
        {
            Placement = FlyoutPlacementMode.Top,
            FlyoutPresenterStyle = new Style(typeof(FlyoutPresenter))
            {
                Setters =
                {
                    new Setter { Property = Control.PaddingProperty, Value = new Thickness(DanmakuDockLayout.HistoryInset) },
                    new Setter { Property = Control.BorderThicknessProperty, Value = new Thickness(1) },
                    new Setter { Property = FrameworkElement.MaxWidthProperty, Value = DanmakuDockLayout.MaxEditorWidth },
                    new Setter { Property = Control.BackgroundProperty, Value = _historySurface },
                    new Setter { Property = Control.BorderBrushProperty, Value = _historyEdge },
                    new Setter { Property = Control.CornerRadiusProperty, Value = _theme.ControlRadius() },
                    new Setter { Property = FrameworkElement.MinWidthProperty, Value = 0d },
                }
            },
            Content = new StackPanel { Spacing = 4, Children = { header, scroll } },
        };
        flyout.Opened += (_, _) => HistoryOpened();
        flyout.Closed += (_, _) => SetHistoryVisible(false);

        _historyList = list;
        _historyScroll = scroll;
        _historyStatus = status;
        _historyRetryButton = retryButton;
        status.Text = Text("pluginsDanmakuLoading", "正在读取历史弹幕…");
        return flyout;
    }

    private void MergeHistoryCache(IReadOnlyList<DanmakuMessage> incomingNewestFirst, bool replaceAll)
    {
        if (replaceAll)
        {
            _historyCache.Clear();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (DanmakuMessage msg in incomingNewestFirst)
            {
                if (msg.Id.Length > 0 && !seen.Add(msg.Id))
                    continue;
                _historyCache.Add(msg);
                if (_historyCache.Count >= DanmakuActions.MaxHistory)
                    break;
            }
            _board.SyncArchive(_historyCache);
            return;
        }

        for (int index = incomingNewestFirst.Count - 1; index >= 0; index--)
            PrependHistoryCache(incomingNewestFirst[index]);
        _board.SyncArchive(_historyCache);
    }

    private void PrependHistoryCache(DanmakuMessage message)
    {
        if (message.Id.Length > 0)
        {
            for (int i = 0; i < _historyCache.Count; i++)
            {
                if (string.Equals(_historyCache[i].Id, message.Id, StringComparison.Ordinal))
                {
                    _historyCache[i] = message;
                    return;
                }
            }
        }
        _historyCache.Insert(0, message);
        while (_historyCache.Count > DanmakuActions.MaxHistory)
            _historyCache.RemoveAt(_historyCache.Count - 1);
    }

    private DanmakuChip.ChipVisual CreateHistoryRow(DanmakuMessage message, DanmakuChip.ChipStyle style, bool continuation)
    {
        string quote = message.ReplyTo.Length == 0 ? string.Empty :
            _historyQuotes.TryGetValue(message.ReplyTo, out var origin)
                ? $"{origin.Nickname}：{origin.Text}" : DanmakuLocale.UnavailableQuote(_context.Language);
        var visual = DanmakuChip.BuildHistoryItem(message, DanmakuColors.Resolve(message), style, quote,
            CanQuoteFromHistory(message) ? OnQuoteFromHistory : null, continuation);
        var item = visual.Root;
        item.ContextFlyout = BuildHistoryItemContextMenu(message, visual);
        if (_root.Resources.ContainsKey("LauncherVI.Danmaku.Offscreen"))
            item.Resources["LauncherVI.Danmaku.HistoryAction"] = (Action<string>)(kind =>
            {
                if (_disposed || !_historyOpen || !_historyVisuals.TryGetValue(message.Id, out var current) ||
                    !ReferenceEquals(current, visual)) return;
                if (kind == "quote" && CanQuoteFromHistory(message)) OnQuoteFromHistory(message);
                else if (kind == "like" && visual.Likeable) _ = LikeAsync(message);
                else if (kind == "moderate") _ = ModerateMessageAsync(message);
            });
        if (visual.Likeable)
        {
            item.Tapped += (_, args) =>
            {
                args.Handled = true;
                OnBubbleTapped(this, message);
            };
        }
        return visual;
    }

    // Keep the same message under the reader even when the oldest row expires or gains a header.
    private (string Id, double Inset)? CaptureHistoryPosition()
    {
        if (_historyScroll is not { IsLoaded: true } scroll ||
            DanmakuHistoryRow.AtBottom(scroll.ScrollableHeight, scroll.VerticalOffset))
            return null;
        double offset = scroll.VerticalOffset;
        foreach (var pair in _historyVisuals)
        {
            var row = pair.Value.Root;
            if (row.ActualOffset.Y + row.ActualHeight > offset && row.ActualOffset.Y < offset + scroll.ViewportHeight)
                return (pair.Key, offset - row.ActualOffset.Y);
        }
        return (string.Empty, offset);
    }

    private void RestoreHistoryPosition((string Id, double Inset)? anchor)
    {
        if (_historyScroll is not { IsLoaded: true } scroll) return;
        scroll.UpdateLayout();
        double target = scroll.ScrollableHeight;
        if (anchor is { } saved)
            target = _historyVisuals.TryGetValue(saved.Id, out var row)
                ? row.Root.ActualOffset.Y + saved.Inset : Math.Max(0, saved.Inset);
        scroll.ChangeView(null, Math.Clamp(target, 0, scroll.ScrollableHeight), null, disableAnimation: true);
    }

    private void RenderHistoryMessages(IReadOnlyList<DanmakuMessage> messages, bool incremental = false, bool opening = false)
    {
        if (_historyList is null)
            return;

        var anchor = opening ? null : CaptureHistoryPosition();
        var children = _historyList.Children;
        _historyQuotes.Clear();
        foreach (var message in messages)
            _historyQuotes[message.Id] = (DanmakuChip.DisplayName(message, _context.Language), message.Text);
        foreach (string id in _historyVisuals.Keys.Where(id => !_historyQuotes.ContainsKey(id)).ToArray())
        {
            children.Remove(_historyVisuals[id].Root);
            _historyVisuals.Remove(id);
        }

        DanmakuChip.ChipStyle style = HistoryStyle();
        if (!incremental) _ = RefreshReceiptsAsync(messages);
        int index = 0;
        DanmakuChip.ChipVisual? previous = null;
        foreach (var (message, continuation) in DanmakuHistoryRow.FromCache(messages))
        {
            _historyVisuals.TryGetValue(message.Id, out var visual);
            if (!incremental || visual is null || visual.ContinuesHistory != continuation ||
                (visual.HasQuote && !_historyQuotes.ContainsKey(message.ReplyTo) &&
                    visual.QuoteText != DanmakuLocale.UnavailableQuote(_context.Language)))
            {
                var next = CreateHistoryRow(message, style, continuation);
                if (visual is not null)
                {
                    children.Remove(visual.Root);
                    if (visual.IsLiked) next.UpdateLike(Math.Max(next.Likes, visual.Likes), liked: true);
                }
                visual = _historyVisuals[message.Id] = next;
            }
            if (index >= children.Count || children[index] != visual.Root)
            {
                if (visual.Root.Parent is not null) children.Remove(visual.Root);
                children.Insert(index, visual.Root);
            }
            previous?.SetHistoryCorners(_theme, continuation);
            previous = visual;
            index++;
        }
        previous?.SetHistoryCorners(_theme, false);
        RestoreHistoryPosition(anchor);
    }

    internal void ApplyLikeFromStream(string messageId, int count)
    {
        if (_disposed || messageId.Length == 0 || count <= 0)
            return;
        TryPostToUi(() =>
        {
            for (int i = 0; i < _historyCache.Count; i++)
            {
                if (string.Equals(_historyCache[i].Id, messageId, StringComparison.Ordinal) && count > _historyCache[i].Likes)
                {
                    _historyCache[i] = _historyCache[i] with { Likes = count };
                    break;
                }
            }
            if (_historyVisuals.TryGetValue(messageId, out DanmakuChip.ChipVisual? visual) &&
                visual.HasLikePanel && count > visual.Likes)
            {
                visual.UpdateLike(count, liked: visual.IsLiked);
            }
        });
    }

    internal void RemoveMessage(string messageId)
    {
        if (_disposed || messageId.Length == 0)
            return;
        TryPostToUi(() =>
        {
            if (_replyTarget is not null && string.Equals(_replyTarget.Id, messageId, StringComparison.Ordinal))
                ClearReplyTarget();

            _historyCache.RemoveAll(m => string.Equals(m.Id, messageId, StringComparison.Ordinal));
            _receipts.Remove(messageId);
            if (_historyVisuals.ContainsKey(messageId))
                RefreshHistoryRows();
        });
    }

    internal void OnLiveMessage(DanmakuMessage message)
    {
        if (_disposed || message.Id.Length == 0)
            return;
        TryPostToUi(() =>
        {
            PrependHistoryCache(message);
            if (message.MentionAll && !_receipts.ContainsKey(message.Id))
                _ = RefreshReceiptsAsync([message]);
            if (!_historyOpen || _historyList is null || _historyVisuals.ContainsKey(message.Id))
                return;

            RefreshHistoryRows();
        });
    }

    private void RefreshHistoryRows()
    {
        RenderHistoryMessages(_historyCache, incremental: true);
        if (_historyStatus is not null && _historyRetryButton?.Visibility != Visibility.Visible)
            _historyStatus.Text = _historyCache.Count == 0
                ? Text("pluginsDanmakuHistoryEmpty", "还没有历史弹幕。")
                : $"{DanmakuLocale.HistoryTitle(_context.Language)}  ·  {_historyCache.Count}";
    }

    private static bool IsTransientHistoryFailure(string detail) =>
        detail.Contains("503", StringComparison.Ordinal) ||
        detail.Contains("502", StringComparison.Ordinal) ||
        detail.Contains("504", StringComparison.Ordinal) ||
        detail.Contains("500", StringComparison.Ordinal) ||
        detail.Contains("超时", StringComparison.Ordinal) ||
        detail.Contains("连接", StringComparison.Ordinal);

    private async void LoadHistoryAsync(bool opening = false)
    {
        if (_disposed || _actions is null)
            return;
        int gen = ++_historyLoadGen;
        var beforeFetch = _historyCache.Select(m => m.Id).ToHashSet(StringComparer.Ordinal);

        if (_historyRetryButton is not null)
            _historyRetryButton.Visibility = Visibility.Collapsed;

        // 若本地已有缓存的历史/实时记录，立即先渲染出来避免空白闪烁，再后台刷新。
        if (opening)
            RenderHistoryMessages(_historyCache, opening: true);

        if (_historyStatus is not null)
            _historyStatus.Text = Text("pluginsDanmakuLoading", "正在读取历史弹幕…");

        try
        {
            DanmakuHistoryResult result = new(false, [], false, string.Empty);
            int[] retryDelaysMs = [600, 1500];
            for (int attempt = 0; attempt <= retryDelaysMs.Length; attempt++)
            {
                result = await _actions.GetHistoryAsync(DanmakuActions.MaxHistory, _cancel).ConfigureAwait(true);
                if (_disposed || gen != _historyLoadGen || !_historyOpen)
                    return;
                if (result.Ok || attempt == retryDelaysMs.Length || !IsTransientHistoryFailure(result.Detail))
                    break;

                if (_historyStatus is not null)
                    _historyStatus.Text = DanmakuLocale.Pick(_context.Language,
                        "弹幕历史繁忙，正在自动重试…", "彈幕歷史忙碌，正在自動重試…",
                        "History busy, retrying…", "履歴を再取得しています…");
                await Task.Delay(retryDelaysMs[attempt], _cancel).ConfigureAwait(true);
                if (_disposed || gen != _historyLoadGen || !_historyOpen)
                    return;
            }

            if (_historyList is null || _historyStatus is null)
                return;

            if (result.Ok)
            {
                var combined = DanmakuHistoryRow.WithArrivals(_historyCache, beforeFetch, result.Messages, result.Partial).ToArray();
                MergeHistoryCache(combined, replaceAll: true);
                RenderHistoryMessages(_historyCache);
                _historyStatus.Text = _historyCache.Count == 0
                    ? Text("pluginsDanmakuHistoryEmpty", "还没有历史弹幕。")
                    : $"{DanmakuLocale.HistoryTitle(_context.Language)}  ·  {_historyCache.Count}";
                return;
            }

            // /history 返回 503 时自动回退到 /recent，并保留本地已缓存的历史与实时消息。
            DanmakuHistoryResult recent = await _actions.GetRecentAsync(DanmakuActions.MaxHistory, _cancel).ConfigureAwait(true);
            if (_disposed || gen != _historyLoadGen || !_historyOpen || _historyList is null || _historyStatus is null)
                return;

            if (recent.Ok && recent.Messages.Count > 0)
                MergeHistoryCache(DanmakuHistoryRow.WithArrivals(_historyCache, beforeFetch, recent.Messages, partial: true).ToArray(),
                    replaceAll: true);

            if (_historyCache.Count > 0)
            {
                RenderHistoryMessages(_historyCache);
                _historyStatus.Text = DanmakuLocale.Pick(_context.Language,
                    $"归档历史暂时繁忙，已显示最近 {_historyCache.Count} 条缓存/实时弹幕",
                    $"歸檔歷史暫時忙碌，已顯示最近 {_historyCache.Count} 條快取/即時彈幕",
                    $"Archive busy; showing {_historyCache.Count} recent/cached messages",
                    $"アーカイブ混雑中：直近/キャッシュ {_historyCache.Count} 件を表示中");
            }
            else
            {
                _historyStatus.Text = result.Detail;
            }

            if (_historyRetryButton is not null)
                _historyRetryButton.Visibility = Visibility.Visible;
        }
        catch (OperationCanceledException)
        {
            // 关闭浮层或释放期间取消。
        }
        catch (Exception error)
        {
            _context.Log.Error("加载历史弹幕失败", error);
        }
    }

    private DanmakuChip.ChipStyle HistoryStyle()
    {
        double fontSize = 14 * Math.Clamp(_context.Settings.GetNumber("fontScale", 100) / 100.0, 0.5, 2.0);
        return new DanmakuChip.ChipStyle
        {
            Theme = _theme,
            FontSize = fontSize,
            Opacity = 1.0,
            ShowAvatars = _context.Settings.GetFlag(DanmakuCanvas.AvatarSettingKey, true),
            ShowBadges = _context.Settings.GetFlag(DanmakuCanvas.BadgeSettingKey, true),
            Badges = _rankBadges,
            ShowLikes = _context.Settings.GetFlag(DanmakuCanvas.LikesSettingKey, true),
            Receipts = CanReadReceipts ? _board.Receipts : null,
            Origin = Origin(),
            Language = _context.Language,
            HeadFontOverride = Math.Round(0.80 * fontSize, 1),
            HistoryWidth = Math.Max(1, _dockWidth - DanmakuDockLayout.HistoryFrame - 8),
            Note = note => _context.Log.Info(note),
        };
    }

    private string Origin()
    {
        string url = _context.Settings.Get("streamUrl", DanmakuSettings.DefaultStreamUrl).Trim();
        return Uri.TryCreate(url, UriKind.Absolute, out Uri? parsed)
            ? parsed.GetLeftPart(UriPartial.Authority) + "/"
            : string.Empty;
    }

    // —— 首次挂载一次性预载 ——

    private async Task InitialLoadAsync()
    {
        if (_disposed || _actions is null)
            return;

        try
        {
            if (!_initialPreloaded)
            {
                _initialPreloaded = true;
                DanmakuHistoryResult recent = await _actions.GetRecentAsync(12, _cancel).ConfigureAwait(true);
                if (!_disposed && recent.Ok && recent.Messages.Count > 0)
                {
                    MergeHistoryCache(recent.Messages, replaceAll: false);
                    _board.SeedInitial(recent.Messages, maxItems: 4);
                }
                else if (!_disposed)
                {
                    DanmakuHistoryResult history = await _actions.GetHistoryAsync(12, _cancel).ConfigureAwait(true);
                    if (!_disposed && history.Ok && history.Messages.Count > 0)
                    {
                        MergeHistoryCache(history.Messages, replaceAll: false);
                        _board.SeedInitial(history.Messages, maxItems: 3);
                    }
                }
            }

            if (_disposed || !_actions.IsSignedIn)
                return;

            // 一条请求同时回答两件事：「我还能不能发言」与「我有没有管理权限」。
            // 走 CreateAuthorizedClient（Bearer），匿名客户端认不出人，永远拿不到 canModerate。
            DanmakuMuteState? mute = await _actions.RefreshStatusAsync(_cancel).ConfigureAwait(true);
            if (!_disposed && mute is not null && _actions.AccountChannelActive)
                ApplyMute(mute);

            if (_disposed || !_actions.AccountChannelActive)
                return;

            _ = await _actions.SendPresenceAsync(_cancel).ConfigureAwait(true);

            if (!_disposed && !_preferencesLoaded && _preferences is { } preferences)
            {
                // 缓存还新鲜就一个请求都不发；过期才真的去问站点，读到的值由 Changed 广播回界面。
                DanmakuPreferencesResult prefs = await preferences.GetAsync(force: false, _cancel).ConfigureAwait(true);
                if (!_disposed && prefs.Ok)
                    ApplyPreferences(prefs, needRepaint: false);
                else if (!_disposed && preferences.Snapshot is { } cached)
                    ApplyPreferences(cached, needRepaint: false);
            }
        }
        catch (Exception error) when (error is InvalidOperationException or OperationCanceledException
                                          or System.Runtime.InteropServices.COMException)
        {
            _ = error;
        }
    }

    private void StartPresenceTimer()
    {
        if (_presenceTimer is null || _presenceTimer.IsRunning)
            return;
        try
        {
            _presenceTimer.Start();
        }
        catch (Exception error) when (error is InvalidOperationException or ObjectDisposedException)
        {
            _presenceTimer = null;
            _ = error;
        }
    }

    private async void OnPresenceTick(DispatcherQueueTimer sender, object args)
    {
        if (_disposed || _actions is null || _actions.Network.Session.IsCancellationRequested)
            return;

        // 每三拍（约 60 秒）对一次 status：站长把权限收回时，不用等玩家下次打开管理面板才发现。
        // 未登录时这条网关自己就关着（RefreshStatusAsync 直接返回），不发请求。
        try
        {
            if (_actions.IsSignedIn && ++_presenceStatusTick % 3 == 0)
                _ = await _actions.RefreshStatusAsync(_cancel).ConfigureAwait(true);
        }
        catch (Exception error) when (error is InvalidOperationException or OperationCanceledException)
        {
            _ = error;
        }

        if (_disposed || !_actions.AccountChannelActive)
            return;
        try
        {
            _ = await _actions.SendPresenceAsync(_cancel).ConfigureAwait(true);

            // 心跳顺带把账号外观拉齐：离线时排队的那一笔先补发，再强制重读一次偏好。
            // 启动器设置页改过颜色 / 标签的话，最多隔一个心跳（20 秒）这里就生效。
            if (_preferences is { } preferences)
            {
                await preferences.FlushPendingAsync(_cancel).ConfigureAwait(true);
                await preferences.GetAsync(force: true, _cancel).ConfigureAwait(true);
            }
        }
        catch (Exception error) when (error is InvalidOperationException or OperationCanceledException)
        {
            _ = error;
        }
    }

    private void OnAccountChanged(object? sender, EventArgs args)
    {
        if (_disposed)
            return;
        TryPostToUi(() =>
        {
            _pendingMentions.Clear();
            CloseMentionPopup();
            HidePanel(_styleFlyout);
            _paintPreferences = null;
            _refreshSwatches = null;
            _styleLoadGen++;
            _styleSaveGen++;
            // 上一个人的配色不能跟着下一个人的名义发出去：缓存、排队的那一笔一起作废。
            _preferences?.Invalidate("账号切换（登录 / 退出 / 换人）");
            _preferencesQueued = false;
            _preferencesLoaded = false;
            _selectedColor = null;
            _selectedRankTags = null;
            _hasSponsorTag = false;
            // 管理权限是账号属性：先整块收掉（UI + 后台连接 + 本地复核缓存），再重新问一次 status。
            ClearModerationState();
            SyncModerationStream();
            if (_lock is SendLock.Muted or SendLock.RateLimited)
                ClearLock(string.Empty);
            if (_actions.AccountChannelActive || _actions.IsSignedIn)
                _ = InitialLoadAsync();
        });
    }

    // —— 账号弹幕偏好：一份数据，两个入口 ——

    /// <summary>
    /// 偏好变了（本地保存成功 / 心跳读到服务端新值 / 首读）：把"这次发送要用的"几个字段换掉，
    /// 样式面板若开着就顺手重画，玩家不用关掉再开一边。
    /// </summary>
    private void OnPreferencesChanged(object? sender, DanmakuPreferenceChangedEventArgs args)
    {
        if (_disposed)
            return;
        TryPostToUi(() =>
        {
            if (_disposed)
                return;
            if (args.Origin == DanmakuPreferenceChangeOrigin.Local)
                _preferencesQueued = false;
            ApplyPreferences(args.Preferences, needRepaint: _paintPreferences is not null);
        });
    }

    private void ApplyPreferences(DanmakuPreferencesResult preferences, bool needRepaint)
    {
        _selectedColor = preferences.SelectedColor;
        _selectedRankTags = preferences.SelectedRankTags?.ToList();
        _hasSponsorTag = preferences.RankTags.Contains("sponsor", StringComparer.Ordinal);
        _preferencesLoaded = true;

        if (!needRepaint || _paintPreferences is not { } paint)
            return;
        try
        {
            paint(preferences);
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException
                                          or System.Runtime.InteropServices.COMException)
        {
            _context.Log.Warn($"重画账号样式面板失败（{error.GetType().Name}）：{error.Message}");
        }
    }

    // —— 引用回复 ——

    private void OnQuoteRequested(object? sender, DanmakuMessage message) => SetReplyTarget(message);

    private void OnQuoteFromHistory(DanmakuMessage message)
    {
        HidePanel(_historyFlyout);
        SetReplyTarget(message);
    }

    private void SetReplyTarget(DanmakuMessage message)
    {
        if (_disposed || _root.Visibility != Visibility.Visible || message.IsModeration || string.IsNullOrEmpty(message.Id))
            return;

        _replyTarget = message;
        string author = DanmakuChip.DisplayName(message, _context.Language);
        string excerpt = message.Text.Length <= 24 ? message.Text : message.Text[..24] + "…";
        _quoteLabel.Text = $"{DanmakuLocale.ReplyPrefix(_context.Language)} {author}：{excerpt}";
        if (!_dockExpanded)
            SetDockExpanded(true);
        else
        {
            _quoteBar.Visibility = Visibility.Visible;
            LayoutEverything();
        }

        try
        {
            _inlineSend.Focus(FocusState.Programmatic);
        }
        catch (Exception error) when (error is InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            _ = error;
        }
    }

    private void ClearReplyTarget(bool relayout = true)
    {
        if (_replyTarget is null && _quoteBar.Visibility == Visibility.Collapsed)
            return;
        _replyTarget = null;
        _quoteLabel.Text = string.Empty;
        _quoteBar.Visibility = Visibility.Collapsed;
        if (relayout && !_disposed)
            LayoutEverything();
    }

    // —— 弹幕样式弹层 ——

    private void ShowStyleFlyout()
    {
        if (_disposed || _actions is null)
            return;

        try
        {
            CloseMentionPopup();
            HidePanel(_adminFlyout);   // 与右侧栏「管理」互斥
            var rootPanel = new StackPanel { Spacing = 10, MinWidth = 240, MaxWidth = 300 };
            var statusText = new TextBlock
            {
                FontSize = 11.5,
                Foreground = _theme.MutedBrush,
                TextWrapping = TextWrapping.Wrap,
                Visibility = Visibility.Collapsed,
            };

            if (_actions.IsSignedIn)
            {
                rootPanel.Children.Add(new TextBlock
                {
                    Text = $"{DanmakuLocale.StyleTitle(_context.Language)} · {_actions.AccountDisplayName}",
                    FontSize = 13,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = _theme.TextBrush,
                });
                // 说明"这不是插件自己存的一份"：和设置页改的是同一份账号偏好。
                rootPanel.Children.Add(new TextBlock
                {
                    Text = DanmakuLocale.PreferenceSyncUnknown(_context.Language),
                    FontSize = 11,
                    Foreground = _theme.MutedBrush,
                    TextWrapping = TextWrapping.Wrap,
                });

                var dynamicHost = new StackPanel { Spacing = 8 };
                dynamicHost.Children.Add(new TextBlock
                {
                    Text = DanmakuLocale.PreferenceLoading(_context.Language),
                    FontSize = 12,
                    Foreground = _theme.MutedBrush,
                });
                rootPanel.Children.Add(dynamicHost);
                rootPanel.Children.Add(BuildGroupTagPicker());

                var useAccountBox = new CheckBox
                {
                    Content = Text("pluginsDanmakuUseAccount", "使用启动器账号身份发言"),
                    IsChecked = _actions.UseAccount,
                    FontSize = 12,
                };
                AutomationProperties.SetAutomationId(useAccountBox, "DanmakuUseAccount");
                useAccountBox.Checked += (_, _) => SaveUseAccountFlag(true, statusText);
                useAccountBox.Unchecked += (_, _) => SaveUseAccountFlag(false, statusText);
                rootPanel.Children.Add(useAccountBox);
                rootPanel.Children.Add(statusText);

                // 打开面板前先把离线时排队的那一笔补发出去，免得面板显示的还是服务器上的旧值。
                if (_preferences is { } hub && hub.HasPendingWrite)
                    _ = FlushPendingPreferencesAsync();
                _ = PopulateSignedInStyleAsync(dynamicHost, statusText);
            }
            else
            {
                rootPanel.Children.Add(new TextBlock
                {
                    Text = DanmakuLocale.StyleTitle(_context.Language),
                    FontSize = 13,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = _theme.TextBrush,
                });
                rootPanel.Children.Add(new TextBlock
                {
                    Text = Text("pluginsDanmakuStyleSignInHint", "登录启动器账号后可自定义弹幕颜色与徽章"),
                    FontSize = 12,
                    Foreground = _theme.MutedBrush,
                    TextWrapping = TextWrapping.Wrap,
                });
                rootPanel.Children.Add(BuildGroupTagPicker());
            }

            // 先把旧弹层摘下来再建新的：旧弹层收尾时不能顺手清掉新面板刚注册的重绘回调。
            Flyout? previous = _styleFlyout;
            _styleFlyout = null;
            HidePanel(previous);

            var flyout = new Flyout
            {
                Placement = FlyoutPlacementMode.Top,
                Content = new ScrollViewer
                {
                    Content = rootPanel, MaxHeight = Math.Clamp(FlyoutSpace - 48, 84, 520),
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                    HorizontalScrollMode = ScrollMode.Disabled,
                },
            };
            // 面板关掉就把重绘回调摘掉：控件马上就没爹了，别让后台读到的变化往死控件上写。
            void StyleClosed()
            {
                if (!ReferenceEquals(_styleFlyout, flyout))
                    return;
                _styleFlyout = null;
                _paintPreferences = null;
                _refreshSwatches = null;
                UpdateThinkingDockVisibility();
            }
            flyout.Closed += (_, _) => StyleClosed();
            _styleFlyout = flyout;
            if (!ShowInline(flyout, "Style", StyleClosed))
                _styleFlyout.ShowAt(_dockExpanded ? (FrameworkElement)_dock : _toggleButton, new FlyoutShowOptions { Placement = DockFlyoutPlacement });
            UpdateThinkingDockVisibility();
        }
        catch (Exception error)
        {
            _context.Log.Error("打开弹幕样式面板失败", error);
        }
    }

    /// <summary>把离线时排队的那一笔补发出去（成功会广播 Changed，面板自己跟着重画）。</summary>
    private async Task FlushPendingPreferencesAsync()
    {
        DanmakuPreferenceHub? hub = _preferences;
        if (hub is null || _disposed)
            return;
        try
        {
            await hub.FlushPendingAsync(_cancel).ConfigureAwait(true);
        }
        catch (Exception error) when (error is InvalidOperationException or OperationCanceledException)
        {
            _ = error;
        }
    }

    private void SaveUseAccountFlag(bool enabled, TextBlock statusText)
    {
        _context.Settings.SetFlag(DanmakuActions.UseAccountSettingKey, enabled);
        _context.Settings.Save();
        _actions.OnSettingsChanged();
        statusText.Text = enabled
            ? DanmakuLocale.UseAccountOn(_context.Language)
            : DanmakuLocale.UseAccountOff(_context.Language);
        statusText.Visibility = Visibility.Visible;
    }

    private FrameworkElement BuildGroupTagPicker()
    {
        var panel = new StackPanel { Spacing = 4 };
        panel.Children.Add(new TextBlock
        {
            Text = Text("pluginsDanmakuGroupTag", "群标签"),
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Foreground = _theme.TextBrush,
        });

        int current = (int)Math.Clamp(_context.Settings.GetNumber(DanmakuSettings.KeyGroupTag, 0), 0, 8);
        var combo = new LauncherVI.LauncherComboBox
        {
            MinWidth = 140,
            FontSize = 12,
            CornerRadius = _theme.ControlRadius(),
        };
        AutomationProperties.SetAutomationId(combo, "DanmakuGroupTagCombo");
        AutomationProperties.SetName(combo, Text("pluginsDanmakuGroupTag", "群标签"));
        combo.Items.Add(new ComboBoxItem { Content = "无", Tag = 0 });
        for (int g = 1; g <= 8; g++)
            combo.Items.Add(new ComboBoxItem { Content = $"{g}群", Tag = g });
        combo.SelectedIndex = current;
        combo.SelectionChanged += (_, _) =>
        {
            int selected = Math.Clamp(combo.SelectedIndex, 0, 8);
            _context.Settings.SetNumber(DanmakuSettings.KeyGroupTag, selected);
            _context.Settings.Save();
        };
        panel.Children.Add(combo);
        return panel;
    }

    private async Task PopulateSignedInStyleAsync(StackPanel host, TextBlock statusText)
    {
        int loadGen = ++_styleLoadGen;
        DanmakuPreferenceHub? hub = _preferences;
        if (hub is null)
            return;

        // 面板每次打开都强制读一次：启动器「设置 → 账号 → 同步网站弹幕偏好」可能刚改过颜色或标签。
        DanmakuPreferencesResult prefs = await hub.GetAsync(force: true, _cancel).ConfigureAwait(true);
        if (_disposed || loadGen != _styleLoadGen)
            return;

        // 读失败但缓存里还有上一次读到的值：照常画出来，并在最上面说明这是离线快照。
        bool offline = !prefs.Ok;
        if (offline && hub.Snapshot is { } cached)
            prefs = cached;
        if (offline && !prefs.Ok)
        {
            host.Children.Clear();
            host.Children.Add(new TextBlock
            {
                Text = NonEmpty(prefs.Detail, DanmakuLocale.PreferenceLoadFailed(_context.Language)),
                FontSize = 12,
                Foreground = _theme.MutedBrush,
                TextWrapping = TextWrapping.Wrap,
            });
            return;
        }

        ApplyPreferences(prefs, needRepaint: false);
        // 占位行（"正在读取账号样式…"）在这里连同上一次的内容一起换掉。
        host.Children.Clear();

        IReadOnlyList<string> colors = prefs.Colors.Count > 0
            ? prefs.Colors.Where(DanmakuColors.IsPreset).Distinct(StringComparer.Ordinal).ToArray()
            : ["default", "mint", "sky", "rose", "lemon"];

        bool showTagPicker = prefs.RankTags.Count > 0;
        var automaticTags = prefs.RankTags.Contains("owner", StringComparer.Ordinal)
            ? prefs.RankTags.Where(id => id != "creator").ToArray() : prefs.RankTags;
        string noticeText = offline
            ? DanmakuLocale.PreferenceOfflineUsingLast(_context.Language)
            : _preferencesQueued
                ? DanmakuLocale.PreferenceSaveQueued(_context.Language)
                : string.Empty;
        var notice = new TextBlock
        {
            FontSize = 11.5,
            Foreground = _theme.MutedBrush,
            TextWrapping = TextWrapping.Wrap,
            Visibility = noticeText.Length == 0 ? Visibility.Collapsed : Visibility.Visible,
            Text = noticeText,
        };
        host.Children.Add(notice);

        var colorHeading = new TextBlock
        {
            Text = DanmakuLocale.PreferenceColorsHeading(_context.Language),
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Foreground = _theme.TextBrush,
            TextWrapping = TextWrapping.Wrap,
        };
        host.Children.Add(colorHeading);
        string ColorLabel(string id) => Text(id switch
        {
            "default" => "styleDefault", "mint" => "styleMint", "sky" => "styleSky", "rose" => "styleRose",
            "lemon" => "styleLemon", "star-scout" => "styleStarScout", "owner-red" => "styleRed",
            "admin-teal" => "styleAdminBlue", "moderator-teal" => "styleModeratorViolet", "hatsune-green" => "styleMiku",
            "gold" => "styleGold", "orange" => "styleOrange", "kotori-red" => "styleKotoriRed",
            "vice-city-pink" => "styleViceCityPink", "tianyi-blue" => "styleTianyiBlue", _ => "styleUnavailable",
        }, id);
        void Describe(string? id) => colorHeading.Text = DanmakuLocale.PreferenceColorsHeading(_context.Language)
            + (id is null ? "" : " · " + ColorLabel(id));

        var swatchButtons = new List<(string Name, Button Button)>();
        var tagChecks = new List<(string Key, CheckBox Box)>();
        bool revertingChecks = false;
        long uid = _currentUid();
        bool follow = SponsorBadgePreference.Read(_context.Settings, uid);
        CheckBox? sponsorBox = null;
        string? previewColor = SponsorBadgePreference.Color(follow, _selectedColor);

        object BadgeContent(string tag) =>
            (object?)_rankBadges?.Create(tag, tag == "sponsor" ? previewColor : null, 12)
            ?? DanmakuLocale.RankTagName(_context.Language, tag);

        void PaintSwatches(string? activeColor)
        {
            string? color = SponsorBadgePreference.Color(follow, activeColor);
            if (color != previewColor)
            {
                previewColor = color;
                if (sponsorBox != null) sponsorBox.Content = BadgeContent("sponsor");
            }
            Describe(activeColor);
            foreach (var pair in swatchButtons)
            {
                bool active = string.Equals(pair.Name, activeColor, StringComparison.Ordinal);
                pair.Button.BorderThickness = new Thickness(active ? 2 : 1);
                pair.Button.BorderBrush = active
                    ? _theme.AccentBrush
                    : _theme.LineBrush;
            }
        }

        // 服务器那边（启动器设置页）改了装备标签时，这里跟着勾/取消，玩家不用关掉面板重开。
        void PaintTags(IReadOnlyList<string>? activeTags)
        {
            if (tagChecks.Count == 0)
                return;
            var active = new HashSet<string>(activeTags ?? automaticTags, StringComparer.Ordinal);
            revertingChecks = true;
            try
            {
                foreach (var pair in tagChecks)
                    pair.Box.IsChecked = active.Contains(pair.Key);
            }
            finally
            {
                revertingChecks = false;
            }
        }

        _paintPreferences = next =>
        {
            PaintSwatches(next.SelectedColor);
            PaintTags(next.SelectedRankTags);
            if (next.Ok && notice.Visibility == Visibility.Visible && !offline)
                notice.Visibility = Visibility.Collapsed;
        };

        var swatchRows = new StackPanel { Orientation = Orientation.Vertical, Spacing = 4 };
        const int perRow = 5;
        for (int start = 0; start < colors.Count; start += perRow)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
            int end = Math.Min(colors.Count, start + perRow);
            for (int i = start; i < end; i++)
            {
                string colorName = colors[i];
                var btn = new Button
                {
                    Padding = new Thickness(4),
                    MinWidth = 34,
                    MinHeight = 28,
                };
                var label = ColorLabel(colorName);
                ToolTipService.SetToolTip(btn, label);
                AutomationProperties.SetName(btn, label);
                btn.GotFocus += (_, _) => Describe(colorName);
                btn.LostFocus += (_, _) => Describe(_selectedColor);
                btn.PointerEntered += (_, _) => Describe(colorName);
                btn.PointerExited += (_, _) => Describe(_selectedColor);
                AutomationProperties.SetAutomationId(btn, $"DanmakuColor_{colorName}");
                string captured = colorName;
                btn.Click += async (_, _) =>
                {
                    if (_disposed)
                        return;
                    string? prevColor = _selectedColor;
                    _selectedColor = captured;
                    PaintSwatches(_selectedColor);
                    try
                    {
                        DanmakuPreferencesSaveResult saved = await SaveSelectionAsync(statusText).ConfigureAwait(true);
                        // 排队（离线 / 5xx）代表这一笔还会补发，别把玩家刚点的颜色弹回去；
                        // 只有服务器真的拒绝（400 / 401 / 403）才回滚。
                        if (!saved.Ok && !saved.Queued && !_disposed &&
                            string.Equals(_selectedColor, captured, StringComparison.Ordinal))
                        {
                            _selectedColor = prevColor;
                            PaintSwatches(_selectedColor);
                        }
                    }
                    catch (Exception error)
                    {
                        _context.Log.Error("保存弹幕颜色失败", error);
                    }
                };
                swatchButtons.Add((colorName, btn));
                row.Children.Add(btn);
            }
            swatchRows.Children.Add(row);
        }
        host.Children.Add(swatchRows);
        _refreshSwatches = () =>
        {
            foreach (var pair in swatchButtons)
                _theme.PaintSwatch(pair.Button, DanmakuColors.For(pair.Name), _board.CardOpacity);
            PaintSwatches(_selectedColor);
        };
        _refreshSwatches();

        if (showTagPicker)
        {
            host.Children.Add(new TextBlock
            {
                Text = DanmakuLocale.PreferenceBadgesHeading(_context.Language),
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Foreground = _theme.TextBrush,
            });

            var activeSet = new HashSet<string>(_selectedRankTags ?? automaticTags, StringComparer.Ordinal);
            var tagRow = new StackPanel { Orientation = Orientation.Vertical, Spacing = 2 };

            foreach (string tag in prefs.RankTags)
            {
                if (!DanmakuMessage.IsRankTagId(tag)) continue;
                var box = new CheckBox
                {
                    Content = BadgeContent(tag),
                    IsChecked = activeSet.Contains(tag),
                    FontSize = 12,
                    MinHeight = 24,
                };
                AutomationProperties.SetAutomationId(box, $"DanmakuBadge_{tag}");
                if (tag == "sponsor") sponsorBox = box;
                tagChecks.Add((tag, box));
                tagRow.Children.Add(box);
            }

            async void OnTagToggle()
            {
                if (_disposed || revertingChecks)
                    return;
                List<string>? prevTags = _selectedRankTags?.ToList();
                var nextTags = tagChecks.Where(x => x.Box.IsChecked == true).Select(x => x.Key).ToList();
                _selectedRankTags = nextTags;
                try
                {
                    DanmakuPreferencesSaveResult saved = await SaveSelectionAsync(statusText).ConfigureAwait(true);
                    if (!saved.Ok && !saved.Queued && !_disposed)
                    {
                        _selectedRankTags = prevTags;
                        var rollbackSet = new HashSet<string>(prevTags ?? automaticTags, StringComparer.Ordinal);
                        revertingChecks = true;
                        try
                        {
                            foreach (var pair in tagChecks)
                                pair.Box.IsChecked = rollbackSet.Contains(pair.Key);
                        }
                        finally
                        {
                            revertingChecks = false;
                        }
                    }
                }
                catch (Exception error)
                {
                    _context.Log.Error("保存装备徽章失败", error);
                }
            }

            foreach (var pair in tagChecks)
            {
                pair.Box.Checked += (_, _) => OnTagToggle();
                pair.Box.Unchecked += (_, _) => OnTagToggle();
            }
            host.Children.Add(tagRow);

            if (prefs.RankTags.Contains("sponsor", StringComparer.Ordinal))
            {
                var followBox = new CheckBox
                {
                    Content = Text("pluginsDanmakuSponsorFollow", "共创徽章跟随弹幕色"),
                    IsChecked = follow,
                    IsEnabled = uid > 0,
                    FontSize = 12,
                    MinHeight = 24,
                };
                AutomationProperties.SetAutomationId(followBox, "DanmakuSponsorFollowCheck");
                void SetFollow(bool enabled)
                {
                    if (_disposed || uid != _currentUid() || loadGen != _styleLoadGen || enabled == follow) return;
                    follow = enabled;
                    SponsorBadgePreference.Save(_context.Settings, uid, follow);
                    PaintSwatches(_selectedColor);
                    _refreshNicknameBadges();
                }
                followBox.Checked += (_, _) => SetFollow(true);
                followBox.Unchecked += (_, _) => SetFollow(false);
                host.Children.Add(followBox);
            }
        }
    }

    /// <summary>
    /// 把面板上当前选择提交到账号（写穿：服务器 + 缓存一起换）。
    /// 成功 / 排队 / 被拒绝三种结果各说一句话，绝不只回一句"失败"。
    /// </summary>
    private async Task<DanmakuPreferencesSaveResult> SaveSelectionAsync(TextBlock statusText)
    {
        int saveGen = ++_styleSaveGen;
        statusText.Text = DanmakuLocale.PreferenceSaving(_context.Language);
        statusText.Visibility = Visibility.Visible;

        DanmakuPreferenceHub? hub = _preferences;
        if (hub is null)
            return new DanmakuPreferencesSaveResult(false, DanmakuLocale.PreferenceLoadFailed(_context.Language));

        DanmakuPreferencesSaveResult saved = await hub
            .SaveAsync(_selectedColor ?? "default", _selectedRankTags, _cancel)
            .ConfigureAwait(true);
        if (_disposed || saveGen != _styleSaveGen)
            return saved;

        _preferencesQueued = saved.Queued;
        statusText.Text = saved.Ok
            ? DanmakuLocale.PreferenceSaved(_context.Language)
            : saved.Queued
                ? DanmakuLocale.PreferenceSaveQueued(_context.Language)
                : NonEmpty(saved.Detail, DanmakuLocale.PreferenceSaveFailed(_context.Language));
        statusText.Visibility = Visibility.Visible;
        return saved;
    }

    // —— 发送弹幕 ——

    private async Task SendInlineAsync(bool refocusInput = false)
    {
        if (_actions is null || !_actions.SendEnabled || _sending || _lock != SendLock.None)
            return;
        string text = _inlineSend.Text.Trim();
        if (text.Length == 0)
            return;
        bool restoreFocus = refocusInput || _inlineSend.FocusState != FocusState.Unfocused;

        _sending = true;
        try
        {
            RefreshSendAvailability();
            // 发送前先让账号外观保鲜：启动器设置页可能刚换过颜色 / 标签，或上一次保存还排在队列里。
            // 失败也不挡发送 —— 沿用上一次读到的值，绝不因为读偏好失败就不让玩家说话。
            if (_preferences is { } preferences && _actions.IsSignedIn)
            {
                try
                {
                    await preferences.RefreshBeforeSendAsync(_cancel).ConfigureAwait(true);
                }
                catch (Exception error) when (error is InvalidOperationException or OperationCanceledException)
                {
                    _ = error;
                }
                if (_disposed)
                    return;
            }

            if (text != _inlineSend.Text.Trim()) return;
            _pendingMentions.RemoveAll(m =>
                !text.Contains("@" + m.Nickname, StringComparison.Ordinal) &&
                !text.Contains("＠" + m.Nickname, StringComparison.Ordinal));
            long[]? mentionUids = _pendingMentions.Count > 0
                ? _pendingMentions.Where(m => m.Uid >= 0).Select(m => m.Uid).Distinct().ToArray()
                : null;
            string? replyTo = _replyTarget?.Id;
            int groupTag = (int)Math.Clamp(_context.Settings.GetNumber(DanmakuSettings.KeyGroupTag, 0), 0, 8);
            bool sendSponsorFollow = _actions.UseLauncherDanmakuChannel &&
                SponsorBadgePreference.ShouldSend(SponsorBadgePreference.Read(_context.Settings, _currentUid()),
                    _hasSponsorTag, _selectedRankTags);

            var result = await _actions.SendAsync(
                text,
                mentions: mentionUids,
                mentionAll: _pendingMentions.Any(m => m.Uid == -2) && _actions.StaffRole is ("owner" or "admin" or "moderator"),
                replyTo: replyTo,
                color: _selectedColor,
                rankTags: _selectedRankTags,
                groupTag: groupTag,
                sponsorTagFollowColor: sendSponsorFollow,
                cancel: _cancel).ConfigureAwait(true);
            if (_disposed)
                return;

            _context.Log.Info($"发送结果：{result.Outcome}" +
                (result.Detail.Length > 0 ? $"（{result.Detail}）" : string.Empty));
            ApplySendResult(result);

            if (result.Outcome is DanmakuSendOutcome.Sent)
            {
                _inlineSend.Text = string.Empty;
                _pendingMentions.Clear();
                ClearReplyTarget();
                if (result.Message is { } posted)
                {
                    _board.Submit(posted);
                    OnLiveMessage(posted);
                }
            }
            else if (result.Outcome is DanmakuSendOutcome.PendingReview)
            {
                _inlineSend.Text = string.Empty;
                _pendingMentions.Clear();
                ClearReplyTarget();
                if (result.ReviewToken.Length > 0)
                {
                    FlashNotice(Text("pluginsDanmakuLinkReviewPending", "正文含链接，正在审核…"));
                    _ = PollLinkReviewAsync(result.ReviewToken, result.UsedLauncherChannel);
                }
            }
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException
                                          or System.Runtime.InteropServices.COMException)
        {
            _context.Log.Error("发送失败", error);
        }
        finally
        {
            _sending = false;
            RefreshSendAvailability();
            if (restoreFocus && !_disposed && _dockExpanded && _inlineSend.Visibility == Visibility.Visible &&
                _inlineSend.IsEnabled && !OverlayPanelOpen())
            {
                _dispatcher?.TryEnqueue(() =>
                {
                    if (_disposed || !_dockExpanded || !_inlineSend.IsEnabled || OverlayPanelOpen())
                        return;
                    try
                    {
                        _inlineSend.Focus(FocusState.Programmatic);
                    }
                    catch (Exception error) when (error is InvalidOperationException or System.Runtime.InteropServices.COMException)
                    {
                        _ = error;
                    }
                });
            }
        }
    }

    private async Task PollLinkReviewAsync(string token, bool usedLauncherChannel)
    {
        const int maxAttempts = 20;
        int delayMs = 1500;
        for (int attempt = 0; attempt < maxAttempts; attempt++)
        {
            try
            {
                await Task.Delay(delayMs, _cancel).ConfigureAwait(true);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            if (_disposed || _actions is null)
                return;

            DanmakuReviewResult review;
            try
            {
                review = await _actions.GetReviewAsync(token, usedLauncherChannel, _cancel).ConfigureAwait(true);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            if (_disposed)
                return;

            if (review.IsApproved)
            {
                if (review.Message is { } approved)
                {
                    _board.Submit(approved);
                    OnLiveMessage(approved);
                }
                FlashNotice(Text("pluginsDanmakuLinkReviewApproved", "链接审核通过，弹幕已发布"));
                return;
            }
            if (review.IsRejected || review.Code is "token_invalid" or "review_not_found")
            {
                FlashNotice(NonEmpty(review.Detail, Text("pluginsDanmakuLinkReviewRejected", "链接审核未通过，弹幕未发布")));
                return;
            }
            delayMs = review.RetryAfterSeconds > 0 ? Math.Clamp(review.RetryAfterSeconds * 1000, 1500, 10_000) : 1500;
        }

        if (!_disposed)
            FlashNotice(Text("pluginsDanmakuLinkReviewTimeout", "审核耗时较长，结果将随后同步"));
    }

    // —— @ 提及补全 ——

    private void ScheduleMentionSearch()
    {
        if (!_dockExpanded || _dispatcher is null || _mentionDebounce is null)
            return;
        string current = _inlineSend.Text ?? string.Empty;
        int caret = Math.Clamp(_inlineSend.SelectionStart, 0, current.Length);
        if (MentionAnchor(current, caret) < 0)
        {
            CloseMentionPopup();
            return;
        }
        if (_root.Resources.ContainsKey("LauncherVI.Danmaku.Offscreen"))
        {
            _mentionEntries.Clear();
            _mentionIndex = -1;
        }
        _mentionGeneration++;
        _mentionDebounce.Stop();
        _mentionDebounce.Start();
    }

    /// <summary>
    /// 找到当前正在输入的 <c>@</c> 起点；规则与站点 <c>danmaku-mentions.js:20</c> 的
    /// <c>BEFORE_MENTION</c> 一致：<c>@</c> 在行首，或前一个字符是空白 / 括号 / 中英标点 / 汉字 / 假名时才触发。
    /// 前一个字符是 ASCII 字母、数字、下划线、点号（<c>abc@</c>、<c>foo@bar</c>）时<b>不</b>触发。
    /// </summary>
    private static int MentionAnchor(string text, int caret)
    {
        int pos = Math.Clamp(caret, 0, text.Length) - 1;
        while (pos >= 0)
        {
            char c = text[pos];
            if (c is '@' or '＠')
                return BeforeMention(text, pos) ? pos : -1;
            if (c is ' ' or '　' or '\t' or '\r' or '\n')
                return -1;
            pos--;
        }
        return -1;
    }

    private static bool BeforeMention(string text, int at)
    {
        if (at <= 0)
            return true;
        char previous = text[at - 1];
        if (char.IsWhiteSpace(previous))
            return true;
        if (previous is '(' or '[' or '{' or '（' or '【' or '《' or '「' or '『'
            or '，' or '。' or '！' or '？' or '、' or '；' or '：' or ',' or ';' or '!' or '?' or ':')
            return true;
        // 汉字（基本区 / 扩展 A）与平假名 / 片假名都算「词边界」。
        return previous is >= '\u4E00' and <= '\u9FFF'
            or >= '\u3400' and <= '\u4DBF'
            or >= '\u3040' and <= '\u30FF';
    }

    private static int QueryLength(string tail)
    {
        int end = 0;
        while (end < tail.Length && tail[end] is not (' ' or '　'))
            end++;
        return end;
    }

    private async void OnMentionDebounceElapsed(DispatcherQueueTimer sender, object args)
    {
        if (_disposed || !_dockExpanded || _actions is null)
            return;
        // Finishing an entrance animation must not invalidate an in-flight search.
        int generation = _mentionGeneration;
        try
        {
            string text = _inlineSend.Text ?? string.Empty;
            int caret = Math.Clamp(_inlineSend.SelectionStart, 0, text.Length);
            int anchor = MentionAnchor(text, caret);
            if (anchor < 0)
                return;

            string query = text.Substring(anchor + 1, caret - (anchor + 1));
            if (query.Length > MentionQueryLimit)
                return;

            // 拉取期间先给轻提示，别让用户先看到闪一下的「没有匹配」。
            ShowMentionLoading();

            DanmakuMentionsResult result = await _actions.SearchMentionsAsync(query, _cancel).ConfigureAwait(true);
            if (_disposed || !_dockExpanded || generation != _mentionGeneration || result.Outcome is DanmakuMentionsOutcome.Superseded)
                return;
            string current = _inlineSend.Text ?? string.Empty;
            if (MentionAnchor(current, Math.Clamp(_inlineSend.SelectionStart, 0, current.Length)) < 0)
            {
                // 输入已经离开这个 @（打了空格 / 删掉了）：关掉弹窗，别留一条「正在加载…」在那儿。
                CloseMentionPopup();
                return;
            }
            switch (result.Outcome)
            {
                case DanmakuMentionsOutcome.Ok:
                    var entries = result.Entries.ToList();
                    string everyone = DanmakuLocale.Pick(_context.Language, "全体成员", "全體成員", "everyone", "全員");
                    if (_actions.UseLauncherDanmakuChannel && _actions.StaffRole is ("owner" or "admin" or "moderator")
                        && new[] { everyone, "全体成员", "全體成員", "everyone", "全員" }
                            .Any(label => label.StartsWith(query, StringComparison.OrdinalIgnoreCase)))
                        entries.Add(new DanmakuMention(-2, everyone, "everyone", true, ""));
                    ShowMentionPopup(entries);
                    return;
                case DanmakuMentionsOutcome.Offline:
                case DanmakuMentionsOutcome.Unavailable:
                    ShowMentionUnavailable(NonEmpty(result.Detail, DanmakuLocale.MentionUnavailable(_context.Language)));
                    return;
            }
        }
        catch (Exception error)
        {
            _context.Log.Error("@ 补全查询失败", error);
            // 任何异常都要把「拉取中」收掉，否则弹窗会永久停在加载提示上。
            if (!_disposed && _dockExpanded && generation == _mentionGeneration && _mentionLoading)
                ShowMentionUnavailable(DanmakuLocale.MentionUnavailable(_context.Language));
        }
    }

    /// <summary>新焦点是否还落在艾特弹窗里（是就别关）。用 FocusManager 查真实焦点，不靠事件顺序猜。</summary>
    private bool MentionPopupHasFocus()
    {
        if (_mentionPopup?.IsOpen != true || _mentionShell is null)
            return false;
        // 兜底：候选行是 Border、滚动条不参与 Tab，真实焦点常常已经回到别处 —— 指针还压着弹窗就算「在弹窗内」。
        if (_mentionPointerInside)
            return true;
        if (_root.XamlRoot is null)
            return false;
        try
        {
            object? focused = FocusManager.GetFocusedElement(_root.XamlRoot);
            if (focused is not DependencyObject node)
                return false;
            for (DependencyObject? walk = node; walk is not null; walk = VisualTreeHelper.GetParent(walk))
            {
                if (ReferenceEquals(walk, _mentionShell))
                    return true;
            }
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException)
        {
            _ = error;
        }
        return false;
    }

    private void ShowMentionPopup(IReadOnlyList<DanmakuMention> entries)
    {
        // 请求已经回来了：先收掉「拉取中」状态，再决定是空态还是列表。
        // 顺序反了会让 0 匹配被 ShowMentionEmpty 的 loading 守卫挡掉，永久停在「正在加载…」。
        _mentionLoading = false;
        if (entries.Count == 0)
        {
            ShowMentionEmpty();
            return;
        }

        EnsureMentionPopup();
        // 在线在前、离线在后（服务端本来就按在线排序，这里再稳一次）；分组标题不可被上下键选中。
        _mentionEntries = [.. entries.OrderByDescending(entry => entry.Online).ThenBy(entry =>
            entry.IsBot ? 0 : entry.RoleBadge switch
            {
                "owner" => 1, "admin" => 2, "moderator" => 3, _ => entry.Type == "everyone" ? 4 : 5
            })];
        _mentionRows.Clear();
        ClearMentionChildren();

        bool? lastOnline = null;
        for (int index = 0; index < _mentionEntries.Count; index++)
        {
            DanmakuMention entry = _mentionEntries[index];
            if (lastOnline != entry.Online)
            {
                _mentionList!.Children.Add(BuildMentionGroupHeading(entry.Online));
                lastOnline = entry.Online;
            }
            Border row = BuildMentionRow(index);
            _mentionRows.Add(row);
            _mentionList!.Children.Add(row);
        }

        _mentionLoading = false;
        _mentionIndex = -1;
        for (int index = 0; index < _mentionEntries.Count; index++)
        {
            if (!_mentionEntries[index].Available)
                continue;
            _mentionIndex = index;
            break;
        }
        PaintMentionSelection();
        PlaceMentionPopup();
    }

    /// <summary>拉取中的轻提示（不是「没有匹配」）。</summary>
    private void ShowMentionLoading()
    {
        ShowMentionNotice(DanmakuLocale.MentionLoading(_context.Language), loading: true);
    }

    private void ShowMentionEmpty()
    {
        // 只有请求真的回来且确实 0 条才说「没有匹配」；在途时界面显示的是加载提示。
        if (_mentionLoading)
            return;
        ShowMentionNotice(DanmakuLocale.MentionEmpty(_context.Language), loading: false);
    }

    private void ShowMentionUnavailable(string detail)
    {
        ShowMentionNotice(NonEmpty(detail, DanmakuLocale.MentionUnavailable(_context.Language)), loading: false);
    }

    private void ShowMentionNotice(string message, bool loading)
    {
        EnsureMentionPopup();
        _mentionLoading = loading;
        _mentionEntries = [];
        _mentionRows.Clear();
        _mentionIndex = -1;
        ClearMentionChildren();
        _mentionList!.Children.Add(new TextBlock
        {
            Text = message,
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Foreground = _theme.MutedBrush,
            Margin = new Thickness(8, 5, 8, 5),
        });
        PlaceMentionPopup();
    }

    private void ClearMentionChildren()
    {
        _mentionList?.Children.Clear();
    }

    private void EnsureMentionPopup()
    {
        if (_mentionPopup is not null)
            return;
        _mentionList = new StackPanel { Spacing = 2, MinWidth = 200 };
        _mentionScroll = new ScrollViewer
        {
            MaxHeight = 260,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollMode = ScrollMode.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            HorizontalScrollMode = ScrollMode.Disabled,
            IsTabStop = false,
            Content = _mentionList,
        };
        _mentionShell = new Border
        {
            BorderThickness = new Thickness(1),
            Padding = new Thickness(4),
            MinWidth = 220,
            MaxWidth = 280,
            Child = _mentionScroll,
        };
        ApplyMentionTheme();
        _mentionPopup = new Popup
        {
            IsLightDismissEnabled = false,
            ShouldConstrainToRootBounds = true,
            Child = _mentionShell,
        };
        AutomationProperties.SetAutomationId(_mentionPopup, "DanmakuMentionPopup");
        AutomationProperties.SetName(_mentionShell, "@ 候选");

        // 弹窗内的一次指针交互（点候选、点空白、拖滚动条）先把「正在交互」标记上，
        // 把焦点还给输入框，这样 TextBox.LostFocus 不会抢在 PointerPressed 之前把弹窗关掉。
        // 用 AddHandler(handledEventsToo) 抓：滚动条滑块自己会把 PointerPressed 标成 Handled。
        _mentionShell.PointerEntered += (_, _) => _mentionPointerInside = true;
        _mentionShell.PointerExited += (_, _) => _mentionPointerInside = false;
        _mentionShell.AddHandler(UIElement.PointerPressedEvent,
            new PointerEventHandler((_, _) => MarkMentionPointer()), handledEventsToo: true);
        _mentionShell.AddHandler(UIElement.PointerReleasedEvent,
            new PointerEventHandler((_, _) => MarkMentionPointer()), handledEventsToo: true);
        _mentionScroll.ViewChanging += (_, _) => MarkMentionPointer();
    }

    /// <summary>标记一次弹窗内的指针交互（400ms 内视为「刚交互过」），并顺手把焦点还给输入框。</summary>
    private void MarkMentionPointer()
    {
        _mentionPointerInside = true;
        _mentionPointerUntil = Environment.TickCount64 + 400;
        TryPostToUi(() =>
        {
            if (_disposed || _mentionPopup?.IsOpen != true || !_inlineSend.IsEnabled)
                return;
            _inlineSend.Focus(FocusState.Programmatic);
        });
    }

    /// <summary>刚刚（400ms 内）在弹窗里按过 / 拖过，或者指针还压在上面。</summary>
    private bool MentionPointerActive() =>
        _mentionPointerInside || Environment.TickCount64 < _mentionPointerUntil;

    /// <summary>「在线」/「离线」分组小标题（11.5px SemiBold、静音色，只做视觉分段，不参与键盘选择）。</summary>
    private TextBlock BuildMentionGroupHeading(bool online) => new()
    {
        Text = online
            ? DanmakuLocale.MentionOnline(_context.Language)
            : DanmakuLocale.MentionOffline(_context.Language),
        FontSize = 11.5,
        FontWeight = FontWeights.SemiBold,
        Foreground = _theme.MutedBrush,
        Margin = new Thickness(7, 4, 7, 3),
        IsHitTestVisible = false,
    };

    private Border BuildMentionRow(int index)
    {
        DanmakuMention entry = _mentionEntries[index];
        Windows.UI.Color ink = entry.IsBot
            ? DanmakuTheme.ReadableAccent(DanmakuColors.AiBlue.Accent, _theme.SurfaceColor, _theme.TextColor)
            : _theme.TextColor;

        var avatar = new Grid
        {
            Width = 24,
            Height = 24,
            CornerRadius = _theme.PillRadius(24),
            Background = new SolidColorBrush(entry.IsBot
                ? DanmakuColors.AiBlue.Accent
                : _theme.BadgeColor),
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new TextBlock
                {
                    Text = DanmakuChip.InitialOf(entry.Nickname),
                    FontSize = 11,
                    FontWeight = FontWeights.Bold,
                    Foreground = new SolidColorBrush(entry.IsBot ? Colors.White : _theme.BadgeLabelColor),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                },
            },
        };
        if (DanmakuChip.ResolveAvatarSource(Origin(), entry.IsBot, entry.Avatar) is { } avatarSource)
        {
            var img = new Image { Stretch = Stretch.UniformToFill, Visibility = Visibility.Collapsed };
            img.ImageOpened += (_, _) => img.Visibility = Visibility.Visible;
            img.ImageFailed += (_, _) => img.Visibility = Visibility.Collapsed;
            img.Source = avatarSource;
            if (avatarSource is Microsoft.UI.Xaml.Media.Imaging.BitmapImage { PixelWidth: > 0 })
                img.Visibility = Visibility.Visible;
            avatar.Children.Add(img);
        }

        var name = new TextBlock
        {
            Text = entry.Nickname,
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(entry.Available ? ink : DanmakuTheme.WithAlpha(ink, 150)),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1,
        };

        var content = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 7,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { avatar, name },
        };

        if (entry.IsBot)
            content.Children.Add(_rankBadges?.Create("ai", null, 9.5) ?? BuildMentionRoleBadge());
        else if (entry.RoleBadge is ("owner" or "admin" or "moderator") &&
                 _rankBadges?.Create(entry.RoleBadge, null, 10.5) is { } badge)
        {
            name.MaxWidth = 130;
            content.Children.Add(badge);
        }
        if (!entry.Available && entry.UnavailableReason.Length > 0)
        {
            string reason = entry.IsBot && entry.UnavailableReason == "chat_closed"
                ? DanmakuLocale.ClosedNotice(_context.Language)
                : entry.UnavailableReason;
            content.Children.Add(new TextBlock
            {
                Text = reason,
                FontSize = 10.5,
                Foreground = _theme.MutedBrush,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxLines = 1,
            });
        }

        var row = new Border
        {
            CornerRadius = _theme.ControlRadius(),
            Padding = new Thickness(7, 4, 9, 4),
            Background = new SolidColorBrush(Colors.Transparent),
            BorderBrush = _theme.AccentBrush,
            BorderThickness = new Thickness(0),
            Opacity = entry.Online ? 1.0 : 0.62,
            Child = content,
        };
        AutomationProperties.SetName(row, entry.Nickname);
        AutomationProperties.SetHelpText(row, entry.Available
            ? DanmakuLocale.MentionSelectHint(_context.Language)
            : DanmakuLocale.MentionPendingHint(_context.Language));

        DanmakuMention captured = entry;
        // PointerPressed 先于 TextBox.LostFocus 拿到事件：用 Tapped 会被「先关弹窗」吞掉。
        row.PointerPressed += (_, args) =>
        {
            args.Handled = true;
            if (!captured.Available)
                return;
            _context.PlaySound("selected");
            InsertMention(captured);
            _inlineSend.Focus(FocusState.Programmatic);
        };
        return row;
    }

    /// <summary>哦鲸鲸的「弹幕纪委」紧凑蓝底徽章。</summary>
    private Border BuildMentionRoleBadge()
    {
        Windows.UI.Color ink = DanmakuTheme.ReadableAccent(DanmakuColors.AiBlue.Accent, _theme.SurfaceColor, _theme.TextColor);
        return new Border
        {
            Background = new SolidColorBrush(DanmakuTheme.Mix(_theme.SurfaceColor, ink, _theme.IsDark ? 0.24 : 0.14)),
            BorderBrush = new SolidColorBrush(DanmakuTheme.Mix(_theme.LineColor, ink, 0.42)),
            BorderThickness = new Thickness(1),
            CornerRadius = _theme.SmallRadius(),
            Padding = new Thickness(4, 0.5, 4, 1),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = DanmakuLocale.MentionRoleBadge(_context.Language),
                FontSize = 9.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(ink),
            },
        };
    }

    private void MoveMention(int delta)
    {
        if (_mentionEntries.Count == 0)
            return;

        int start = _mentionIndex;
        for (int step = 0; step < _mentionEntries.Count; step++)
        {
            int next = ((_mentionIndex < 0 ? (delta > 0 ? -1 : 0) : _mentionIndex) + delta * (step + 1) + _mentionEntries.Count)
                       % _mentionEntries.Count;
            if (!_mentionEntries[next].Available)
                continue;
            _mentionIndex = next;
            PaintMentionSelection();
            if (next < _mentionRows.Count)
                _mentionRows[next].StartBringIntoView();
            return;
        }
        _mentionIndex = start;
    }

    private void ApplyMentionTheme()
    {
        if (_mentionShell is null) return;
        var widget = _theme.Widget;
        _mentionShell.Background = widget is null ? _theme.SurfaceBrush : new SolidColorBrush(widget.OuterFill);
        _mentionShell.BorderBrush = widget?.Frame() ?? _theme.LineBrush;
        _mentionShell.CornerRadius = _theme.CardRadius();
        PaintMentionSelection();
    }

    private void PaintMentionSelection()
    {
        for (int index = 0; index < _mentionRows.Count; index++)
        {
            bool selected = index == _mentionIndex;
            Border row = _mentionRows[index];
            row.Background = !selected ? new SolidColorBrush(Colors.Transparent)
                : _theme.Widget is { } widget ? new SolidColorBrush(widget.Hover) : _theme.BadgeBrush;
            row.BorderBrush = _theme.Widget is null ? _theme.AccentBrush : _theme.ControlAccent;
            row.BorderThickness = new Thickness(selected ? 1 : 0);
            row.CornerRadius = _theme.ControlRadius();
            bool online = index < _mentionEntries.Count && _mentionEntries[index].Online;
            // 离线行平时 0.62 降权，选中时恢复清晰可读。
            row.Opacity = online || selected ? 1.0 : 0.62;
        }
    }

    private void PlaceMentionPopup()
    {
        if (_root.Resources.ContainsKey("LauncherVI.Danmaku.Offscreen")) return;
        if (_mentionPopup is null)
            return;
        FrameworkElement content = _mentionScroll ?? (FrameworkElement)_mentionList!;
        double available = _width > 0 ? Math.Max(1, _width - 2 * EdgePadding) : 280;
        if (_mentionShell is not null)
        {
            _mentionShell.MinWidth = Math.Min(220, available);
            _mentionShell.MaxWidth = Math.Min(300, available);
        }
        if (_mentionScroll is not null) _mentionScroll.MaxHeight = Math.Clamp(FlyoutSpace - 24, 24, 260);

        try
        {
            content.Measure(new Size(available, double.PositiveInfinity));
            double width = Math.Clamp(Math.Ceiling(content.DesiredSize.Width) + 10, Math.Min(220, available), available);
            double height = Math.Max(24, Math.Ceiling(content.DesiredSize.Height) + 10);
            _mentionShell!.MaxWidth = width;
            _mentionPopup.XamlRoot = _root.XamlRoot;
            Point inWindow = _root.TransformToVisual(null).TransformPoint(new Point(0, 0));
            double x = _inlineSend.TransformToVisual(_root).TransformPoint(new Point(0, 0)).X;
            double y = _layout.Editor.Top - height - 6;
            _mentionPopup.HorizontalOffset = inWindow.X + Math.Clamp(x, EdgePadding, Math.Max(EdgePadding, _width - width - EdgePadding));
            _mentionPopup.VerticalOffset = inWindow.Y + Math.Clamp(y, EdgePadding, Math.Max(EdgePadding, _height - height - EdgePadding));
            _mentionPopup.IsOpen = true;
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException)
        {
            _ = error;
        }
    }

    private void CloseMentionPopup()
    {
        _mentionDebounce?.Stop();
        _mentionGeneration++;
        _mentionIndex = -1;
        _mentionLoading = false;
        _mentionPointerInside = false;
        _mentionPointerUntil = 0;
        _mentionEntries.Clear();
        _mentionRows.Clear();
        if (_mentionPopup is { IsOpen: true } popup)
            popup.IsOpen = false;
        UpdateThinkingDockVisibility();
    }

    private void InsertMention(DanmakuMention mention)
    {
        string text = _inlineSend.Text ?? string.Empty;
        int caret = Math.Clamp(_inlineSend.SelectionStart, 0, text.Length);
        int anchor = MentionAnchor(text, caret);
        if (anchor < 0)
        {
            CloseMentionPopup();
            return;
        }

        int cut = anchor + 1 + QueryLength(text[(anchor + 1)..]);
        string rest = cut <= text.Length ? text[cut..] : string.Empty;
        string inserted = "@" + mention.Nickname + " ";
        _suppressMentionSearch = true;
        try
        {
            _inlineSend.Text = text[..anchor] + inserted + rest;
            _inlineSend.SelectionStart = anchor + inserted.Length;
        }
        finally
        {
            _suppressMentionSearch = false;
        }

        if (!_pendingMentions.Any(m => m.Uid == mention.Uid))
            _pendingMentions.Add((mention.Uid, mention.Nickname));
        CloseMentionPopup();
    }

    // —— 工具 ——

    private static string Clock(DateTimeOffset moment)
    {
        DateTimeOffset local = moment.ToLocalTime();
        string pattern = local.Year == DateTimeOffset.Now.Year ? "MM-dd HH:mm" : "yyyy-MM-dd HH:mm";
        return local.ToString(pattern, CultureInfo.InvariantCulture);
    }

    private static string Format(string template, object value)
    {
        try
        {
            return string.Format(CultureInfo.InvariantCulture, template, value);
        }
        catch (FormatException)
        {
            return value.ToString() ?? string.Empty;
        }
    }

    private static string Clean(string message)
    {
        string text = (message ?? string.Empty).Trim();
        return text.Length <= 120 ? text : text[..119] + "…";
    }

    private static string NonEmpty(string first, string fallback) =>
        string.IsNullOrWhiteSpace(first) ? fallback : first;

    private string Text(string key, string fallback)
    {
        string value = _context.Text(key);
        return string.IsNullOrWhiteSpace(value) || string.Equals(value, key, StringComparison.Ordinal)
            ? fallback
            : value;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _root.UnregisterPropertyChangedCallback(UIElement.VisibilityProperty, _visibilityToken);
        if (_widget is not null) _widget.WidgetLayoutChanged -= OnWidgetLayoutChanged;
        WatchOutsidePress(false);
        CancelDockAnimation();

        _ = DanmakuCancellation.StopAsync(_lifetime);

        if (_themeChangedHandler is not null)
        {
            _theme.Changed -= _themeChangedHandler;
            _themeChangedHandler = null;
        }

        if (_mentionDebounce is not null)
        {
            try
            {
                _mentionDebounce.Stop();
                _mentionDebounce.Tick -= OnMentionDebounceElapsed;
            }
            catch (Exception error) when (error is InvalidOperationException or ObjectDisposedException) { _ = error; }
            _mentionDebounce = null;
        }

        if (_lockTimer is not null)
        {
            try
            {
                _lockTimer.Stop();
                _lockTimer.Tick -= OnLockTick;
            }
            catch (Exception error) when (error is InvalidOperationException or ObjectDisposedException) { _ = error; }
            _lockTimer = null;
        }

        if (_presenceTimer is not null)
        {
            try
            {
                _presenceTimer.Stop();
                _presenceTimer.Tick -= OnPresenceTick;
            }
            catch (Exception error) when (error is InvalidOperationException or ObjectDisposedException) { _ = error; }
            _presenceTimer = null;
        }

        if (_thinkingClockTimer is not null)
        {
            try
            {
                _thinkingClockTimer.Stop();
                _thinkingClockTimer.Tick -= OnThinkingClockTick;
            }
            catch (Exception error) when (error is InvalidOperationException or ObjectDisposedException) { _ = error; }
            _thinkingClockTimer = null;
        }
        _thinking.Clear();
        _thinkingWhale.Stop();

        IDisposable? muteWatch = _muteWatch;
        _muteWatch = null;
        if (muteWatch is not null)
        {
            try { muteWatch.Dispose(); }
            catch (Exception error) when (error is InvalidOperationException or ObjectDisposedException) { _ = error; }
        }

        if (_geometryChangedHandler is not null)
        {
            try { _context.GeometryChanged -= _geometryChangedHandler; }
            catch (Exception error) when (error is InvalidOperationException or ObjectDisposedException) { _ = error; }
            _geometryChangedHandler = null;
        }

        HidePanel(_historyFlyout);
        _historyFlyout = null;
        _historyList = null;
        _historyScroll = null;
        _historyStatus = null;
        _historyRetryButton = null;
        _historyOpen = false;
        _historyCache.Clear();
        ClearReceipts();
        HidePanel(_styleFlyout);
        _styleFlyout = null;
        HideNoticePopup();
        _noticeFlyout = null;
        _noticeText = null;
        CloseMentionPopup();

        // —— 管理员系统：停订阅、收浮层、清缓存 ——
        DanmakuModerationStream? stream = _moderationStream;
        _moderationStream = null;
        if (stream is not null)
        {
            try
            {
                stream.ReviewArrived -= OnModerationReviewArrived;
                stream.ReceiptsArrived -= OnReceiptsArrived;
                stream.QueuePolled -= OnModerationQueuePolled;
                stream.ModeChanged -= OnModerationModeChanged;
                stream.Dispose();
            }
            catch (Exception error) when (error is ObjectDisposedException or InvalidOperationException)
            {
                _ = error;
            }
        }
        try
        {
            HidePanel(_adminFlyout);
        }
        catch (Exception error) when (error is InvalidOperationException or ObjectDisposedException)
        {
            _ = error;
        }
        _adminFlyout = null;
        _adminBody = null;
        _adminScroll = null;
        _adminStatus = null;
        _adminRetryButton = null;
        _adminTabReview = null;
        _adminTabMutes = null;
        _adminRefreshButton = null;
        _adminOpen = false;
        _adminLoading = false;
        _adminReviews.Clear();
        _adminMutes.Clear();
        _pendingReviews.Clear();
        _pendingReviewsKnown = false;
        _reviewPeekRecord = null;
        _moderationDialog = null;
        _board.CanModerate = false;

        try
        {
            _board.BubbleTapped -= OnBubbleTapped;
            _board.QuoteRequested -= OnQuoteRequested;
            _board.ModerationRequested -= OnCanvasModerationRequested;
            _actions.AccountChanged -= OnAccountChanged;
            _actions.ModerationCapabilityChanged -= OnModerationCapabilityChanged;
            if (_preferences is { } preferences)
                preferences.Changed -= OnPreferencesChanged;
            _preferences = null;
        }
        catch (Exception error) when (error is InvalidOperationException) { _ = error; }

        _paintPreferences = null;
        _refreshSwatches = null;
        _historyMenuOpen = 0;
        if (_historyScroll is not null)
            _historyScroll.IsHitTestVisible = true;

        _historyVisuals.Clear();
        _historyQuotes.Clear();

        _context.SetHitTestVisible(false);
        _boardWindow.Children.Clear();
        HidePanel(_inlineFlyout);
        _root.Children.Clear();
    }
}
