using System.Globalization;
using LauncherVI.Plugins;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace LauncherV.Danmaku;

/// <summary>
/// 浮层外壳：一个「弹」按钮（展开后向左拉成一条控制条）+ 弹幕画布。
///
/// 位置是**固定**的：贴在主页控制面板（仓库选择器那一块）上方、与它右缘对齐，
/// 按窗口尺寸算，不记忆、不可拖动。这些常数全部来自 `MainWindow.xaml` 的设计稿
/// （`ScaledContent` 1280×720 + `BottomDock` 边距 + `ControlPanel` 行高），
/// 换算到浮层坐标只需要按 宽/1280、高/720 两个比例缩一次。
///
/// 跟画布的关系没变：这里只通过 <see cref="DanmakuCanvas.Root"/> 跟它打交道，
/// 用 <see cref="TranslateTransform"/> + <see cref="UIElement.Clip"/> 把出弹原点
/// 挪到控制条旁边，画布一行都不用改。
/// </summary>
internal sealed class DanmakuOverlay : IDisposable
{
    /// <summary>
    /// 输入框被什么挡住。两种都来自站点（各自的行号见各自 setter），到期就自己解开：
    /// <list type="bullet">
    /// <item><see cref="Muted"/>：<c>event: mute</c> 帧，或发送时 403 <c>code:"muted"</c>；</item>
    /// <item><see cref="RateLimited"/>：429 <c>rate_limit</c> / 间隔不够，按 <c>Retry-After</c> 冷却。</item>
    /// </list>
    /// 游客 @ 额度用完（429 <c>guest_bot_daily_limit</c>）**不在这里** —— 站点明说普通弹幕不受影响，
    /// 所以那种情况只在输入框上方弹一句原话，输入框照旧能用。
    /// </summary>
    private enum SendLock
    {
        None,
        Muted,
        RateLimited,
        Closed,
    }

    // —— 设计稿常数（来自 MainWindow.xaml 与 MainWindow.xaml.cs 的真实布局参数） ——

    /// <summary>设计稿参考宽（用于等比缩放控制条控件尺寸）。</summary>
    private const double StageWidth = 1280;

    /// <summary>设计稿参考高（用于等比缩放控制条控件尺寸）。</summary>
    private const double StageHeight = 720;

    /// <summary>窄屏布局断点（<c>MainWindow.xaml.cs:324</c> 的 <c>compactBreakpoint</c>）。</summary>
    private const double CompactBreakpoint = 600;

    /// <summary><c>BottomDock</c> 宽屏时的右边距与下边距（<c>Margin="31,0,22,22"</c>）。</summary>
    private const double DockMarginRight = 22;

    private const double DockMarginBottom = 22;

    /// <summary><c>BottomDock</c> 窄屏时的右边距与下边距（<c>MainWindow.xaml.cs:330</c>）。</summary>
    private const double CompactDockMarginRight = 14;

    private const double CompactDockMarginBottom = 14;

    /// <summary><c>ControlPanel</c> 第一行高度（<c>RowDefinition Height="46"</c>）。</summary>
    private const double ControlPanelRowTop = 46;

    /// <summary><c>ControlPanel</c> 的行间距（<c>RowSpacing="8"</c>）。</summary>
    private const double ControlPanelRowGap = 8;

    /// <summary><c>ControlPanel</c> 第二行高度（<c>RowDefinition Height="74"</c>）。</summary>
    private const double ControlPanelRowBottom = 74;

    /// <summary><c>ControlPanel</c> 总高度（46 + 8 + 74 = 128 DIP）。</summary>
    private const double ControlPanelHeight = ControlPanelRowTop + ControlPanelRowGap + ControlPanelRowBottom;

    /// <summary>控制条与控制面板之间留的空隙，取值跟 <c>ControlPanel</c> 的行间距一致。</summary>
    private const double DockGap = 8;

    /// <summary>安全边缘留白（DIP），防止极小窗口下控制条贴边或裁出视口。</summary>
    private const double EdgePadding = 8;

    /// <summary>展开后多久重新拉取一次最近弹幕（收起超过 30 秒再展开才重拉）。</summary>
    private const long RecentPreloadCooldownMs = 30_000;

    /// <summary>展开态定期上报在线心跳的间隔（45 秒）。</summary>
    private static readonly TimeSpan PresenceInterval = TimeSpan.FromSeconds(45);

    // —— 运行期常数 ——

    /// <summary>控制条与弹幕带之间的空隙。</summary>
    private const double BandGap = 8;

    /// <summary>弹幕带至少留这么高，否则轨道少到没法看。</summary>
    private const double MinimumBand = 90;

    /// <summary>画布顶部内边距（<c>DanmakuCanvas.TopPadding</c>），平移时扣掉它，让第一条轨道贴带子顶边。</summary>
    private const double BoardTopPadding = 10;

    /// <summary>点按区下限（逻辑像素）。设计稿缩下来可能不到 32，这里兜住。</summary>
    private const double MinimumHitArea = 32;

    /// <summary>出弹点最多左移到画布宽度的这个比例；再往左弹幕就没有行进空间了。</summary>
    private const double MinimumSpawnFraction = 0.45;

    private readonly IOverlayContext _context;
    private readonly DanmakuCanvas _board;
    private readonly DanmakuActions _actions;

    private readonly Canvas _root = new();

    /// <summary>
    /// 裁剪窗口（弹幕带）。<b>可命中</b>：里面的芯片自己有底有边，所以「点气泡」由芯片收，
    /// 空白处（Canvas 没有背景）照旧穿透到主页 —— 和站点
    /// 「<c>.danmaku-layer { pointer-events:none }</c> ＋ <c>.danmaku-chip[data-likeable] { pointer-events:auto }</c>」同构。
    /// </summary>
    private readonly Canvas _boardWindow = new();

    /// <summary>控制条整块：上方可选引用条 + 下方控制行（历史 / 样式 / 输入框 / 发送 / 收起），右缘固定。</summary>
    private readonly Border _dock = new();

    private readonly StackPanel _dockStack = new() { Orientation = Orientation.Vertical, Spacing = 4 };
    private readonly Border _quoteBar = new() { Visibility = Visibility.Collapsed };
    private readonly TextBlock _quoteLabel = new();
    private readonly StackPanel _dockRow = new() { Orientation = Orientation.Horizontal, Spacing = 2 };
    private readonly Button _historyButton = new();
    private readonly Button _styleButton = new();
    private readonly Button _toggleButton = new();
    private readonly Button _sendButton = new();

    /// <summary>常驻输入框：发弹幕最要紧的是"能直接打字"，藏进按钮弹层用户根本找不到。</summary>
    private readonly TextBox _inlineSend = new();

    /// <summary>平时那句占位提示；受限时被「为什么不能发」顶替（见 <see cref="RefreshSendAvailability"/>）。</summary>
    private string _defaultPlaceholder = string.Empty;

    private readonly TranslateTransform _boardShift = new();

    private readonly CancellationTokenSource _lifetime = new();
    private readonly CancellationToken _cancel;
    private EventHandler<OverlayGeometryChangedEventArgs>? _geometryChangedHandler;
    private bool _imeComposing;
    private bool _suppressMentionSearch;
    private int _historyLoadGen;
    private int _styleLoadGen;
    private int _styleSaveGen;

    private DispatcherQueueTimer? _mentionDebounce;
    private readonly DispatcherQueue? _dispatcher;

    /// <summary>限制状态 / 一次性说明的到点检查；有计时限制时才跑。</summary>
    private DispatcherQueueTimer? _lockTimer;

    /// <summary>展开态 45 秒在线心跳定时器。</summary>
    private DispatcherQueueTimer? _presenceTimer;

    /// <summary>禁言状态中枢的订阅句柄。<see cref="Dispose"/> 里必须退订。</summary>
    private IDisposable? _muteWatch;

    /// <summary>实时弹幕区当前是否开启（<c>event: availability</c>）。</summary>
    private bool _streamAvailable = true;

    /// <summary>当前准备引用回复的目标弹幕（null = 普通发言）。</summary>
    private DanmakuMessage? _replyTarget;

    private bool _hasExpandedOnce;
    private long _collapsedAt;
    private IReadOnlyList<DanmakuMessage> _lastPreloaded = [];

    /// <summary>样式弹层缓存的账号弹幕外观（发弹幕时随请求一起带出）。</summary>
    private Flyout? _styleFlyout;
    private string? _selectedColor;
    private List<string>? _selectedRankTags;
    private bool _hasSponsorTag;
    private bool _sponsorTagFollowColor;
    private bool _preferencesLoaded;

    /// <summary>输入框现在被什么挡住（<see cref="SendLock.None"/> = 没被挡）。</summary>
    private SendLock _lock = SendLock.None;

    /// <summary>这次限制什么时候解除；null = 站点没说（永久禁言）或压根不是计时限制。</summary>
    private DateTimeOffset? _lockUntil;

    private bool _lockPermanent;
    private bool _lockCommunity;

    /// <summary>站点在这次拒绝里给的原话（<c>error</c>），有就优先当那句说明。</summary>
    private string _lockReason = string.Empty;

    /// <summary>一次性的说明（不是限制）：站点拒绝理由，弹在输入框上方 8 秒。</summary>
    private string _flashNotice = string.Empty;

    private DateTimeOffset _flashUntil;

    /// <summary>输入框上方的说明弹窗（游客 @ 额度用完、422 拒绝之类的一次性理由）。</summary>
    private Flyout? _noticeFlyout;

    private TextBlock? _noticeText;

    /// <summary>上次写进输入框的占位文案：只有变过才动控件。</summary>
    private string _shownPlaceholder = string.Empty;

    /// <summary>正在等一次发送的结果：期间不能再点。</summary>
    private bool _sending;

    private double _width;
    private double _height;
    private double _dockWidth = 120;
    private double _dockHeight = 34;
    private bool _expanded;
    private bool _disposed;

    private Flyout? _historyFlyout;
    private ScrollViewer? _historyScroll;
    private StackPanel? _historyList;
    private TextBlock? _historyStatus;
    private bool _historyOpen;

    /// <summary>@ 候选弹框（不是 Flyout：Flyout 会抢焦点，↑↓/Enter 就到不了输入框）。</summary>
    private Popup? _mentionPopup;

    private StackPanel? _mentionList;
    private readonly List<Border> _mentionRows = [];
    private List<DanmakuMention> _mentionEntries = [];
    private int _mentionIndex = -1;
    private readonly List<(int Uid, string Nickname)> _pendingMentions = [];

    /// <summary>历史面板里每条的芯片与卡片行（用于点赞同步、撤回移除与实时插队）。</summary>
    private readonly Dictionary<string, DanmakuChip.ChipVisual> _historyVisuals = new(StringComparer.Ordinal);
    private readonly Dictionary<string, FrameworkElement> _historyRows = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (string Nickname, string Text)> _historyQuotes = new(StringComparer.Ordinal);

    internal DanmakuOverlay(IOverlayContext context, DanmakuCanvas board, DanmakuActions actions)
    {
        _context = context;
        _board = board;
        _actions = actions;
        _cancel = _lifetime.Token;
        _dispatcher = DispatcherQueue.GetForCurrentThread();

        _width = Math.Max(0, context.Width);
        _height = Math.Max(0, context.Height);

        _root.Width = _width;
        _root.Height = _height;
        // 根节点故意不设 Background：Canvas 没有背景就不参与命中测试，空白处的点击会
        // 落回下面的主界面。浮层容器是整窗大小的，这一条是「不挡主页」的关键。
        _root.Children.Add(_boardWindow);
        _boardWindow.Children.Add(_board.Root);
        _board.Root.RenderTransform = _boardShift;

        // 点气泡 = 画布里的芯片自己收到 Tapped，再回一句「哪条被点了」；这里负责发请求与收尾。
        _board.BubbleTapped += OnBubbleTapped;
        _board.QuoteRequested += OnQuoteRequested;
        _actions.AccountChanged += OnAccountChanged;

        BuildDock();
        _root.Children.Add(_dock);

        // 站点的禁言状态：流收到 event: mute 就投进中枢，这里挂上（挂上时立刻拿一次当前状态，
        // 免得到点才展开、才发现早就被禁言了）。
        _muteWatch = DanmakuMuteHub.Observe(OnMuteChanged);

        _geometryChangedHandler = (_, args) => OnGeometryChanged(args.Width, args.Height);
        context.GeometryChanged += _geometryChangedHandler;
        LayoutEverything();

        SetExpanded(false);
        // 按钮要能点，就得让宿主把整块容器的命中测试打开；打开之后只有控制条和（展开时的）芯片
        // 吃得到鼠标：根节点没有背景、画布也没有背景。
        context.SetHitTestVisible(true);
        _context.Log.Info($"弹幕按钮就位：{_width:0}×{_height:0}，贴在控制面板上方（右缘对齐）");
    }

    internal FrameworkElement Root => _root;

    /// <summary>展开 / 收起状态变了。插件据此决定要不要暂停画布（最小化与收起是同一个开关）。</summary>
    internal event EventHandler? StateChanged;

    /// <summary>当前是展开（看弹幕）还是收起（只剩按钮）。</summary>
    internal bool Expanded => _expanded;

    /// <summary>
    /// 展开 / 收起。收起时只把画布层藏起来，暂停由插件统一算（它还要叠加「最小化」这一条），
    /// 所以这里只管可见性与按钮样式 —— 两份 <c>SetPaused</c> 会互相打架。
    /// </summary>
    internal void SetExpanded(bool expanded)
    {
        if (_disposed)
            return;

        _expanded = expanded;
        _toggleButton.Content = expanded
            ? Text("pluginsDanmakuCollapse", "收起")
            : Text("pluginsDanmakuBubble", "弹");
        // UIA 的 Name 跟着状态走，否则展开后读屏/自动化还念「弹」。
        AutomationProperties.SetName(_toggleButton, (string)_toggleButton.Content);

        _historyButton.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        _styleButton.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        _inlineSend.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        _sendButton.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        if (!expanded)
        {
            _collapsedAt = Environment.TickCount64;
            StopPresenceTimer();
            ClearReplyTarget(relayout: false);
            CloseMentionPopup();
            // 收起时输入框藏起来了，说明弹窗没有锚点，留着也是一块浮在空中的字。
            HideNoticePopup();
            _styleFlyout?.Hide();
        }
        else
        {
            bool shouldPreload = !_hasExpandedOnce ||
                (_collapsedAt > 0 && Environment.TickCount64 - _collapsedAt >= RecentPreloadCooldownMs);
            _hasExpandedOnce = true;
            if (shouldPreload)
                _ = PreloadOnExpandAsync();
            else if (_lastPreloaded.Count > 0)
                _board.ReplayRecent(_lastPreloaded);
            StartPresenceTimer();
        }

        _boardWindow.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        // 收起时画布层整块藏起来（Visibility=Collapsed 不参与命中测试），所以「非展开态点不到」这一条
        // 由这里保证；展开后只有芯片自己接点击，空白处照旧穿透 —— 不再有整块透明的命中层。

        RefreshSendAvailability();
        LayoutEverything();
        _context.Log.Info(expanded ? "弹幕展开（向左拉长，右缘固定）" : "弹幕收起（按钮保留，流不断）");

        try
        {
            StateChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception error)
        {
            // 订阅方（插件）自己抛错不该影响按钮状态。
            _context.Log.Error("展开状态通知失败", error);
        }
    }

    internal void Toggle() => SetExpanded(!_expanded);

    /// <summary>设置变了（菜单里开了 allowSend）：重排一次，让输入框与发送按钮的可用状态跟上。</summary>
    internal void ApplySettings()
    {
        if (_disposed)
            return;
        RefreshSendAvailability();
        LayoutEverything();
    }

    // —— 构建 ——

    private void BuildDock()
    {
        // 顺序就是屏幕上的顺序：左 → 右 = 历史 / 样式 / 输入框 / 发送 / 收起。
        StyleDockButton(_historyButton, null);
        _historyButton.Content = new FontIcon
        {
            // ↑：Segoe MDL2 / Fluent 里都是"上箭头"。字体栈照 agent.md 写全，
            // 运行时外壳会按窗口风格覆盖成 Fluent 或纯 MDL2。
            Glyph = "\uE110",
            FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
        };
        AutomationProperties.SetAutomationId(_historyButton, "DanmakuHistoryButton");
        // 图标按钮没有文字，Name 必须给，自动化与读屏都靠它。
        AutomationProperties.SetName(_historyButton, Text("pluginsDanmakuHistory", "历史"));
        ToolTipService.SetToolTip(_historyButton, Text("pluginsDanmakuHistory", "历史弹幕"));
        _historyButton.Click += (_, _) => ShowHistory();
        _historyButton.Visibility = Visibility.Collapsed;

        StyleDockButton(_styleButton, null);
        _styleButton.Content = new FontIcon
        {
            Glyph = "\uE790",
            FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
        };
        AutomationProperties.SetAutomationId(_styleButton, "DanmakuStyleButton");
        AutomationProperties.SetName(_styleButton, Text("pluginsDanmakuStyle", "弹幕样式"));
        ToolTipService.SetToolTip(_styleButton, Text("pluginsDanmakuStyle", "弹幕样式"));
        _styleButton.Click += (_, _) => ShowStyleFlyout();
        _styleButton.Visibility = Visibility.Collapsed;

        _defaultPlaceholder = Text("pluginsDanmakuSendPlaceholder", "发一条弹幕（1–60 字）");
        _shownPlaceholder = _defaultPlaceholder;
        _inlineSend.PlaceholderText = _defaultPlaceholder;
        _inlineSend.MinWidth = 150;
        _inlineSend.Width = 190;
        _inlineSend.MinHeight = 28;
        _inlineSend.FontSize = 12;
        _inlineSend.AcceptsReturn = false;
        _inlineSend.Visibility = Visibility.Collapsed;
        AutomationProperties.SetAutomationId(_inlineSend, "DanmakuSendInput");
        AutomationProperties.SetName(_inlineSend, Text("pluginsDanmakuSend", "发送弹幕"));
        _inlineSend.TextCompositionStarted += (_, _) => _imeComposing = true;
        _inlineSend.TextCompositionEnded += (_, _) => _imeComposing = false;
        _inlineSend.LostFocus += (_, _) => CloseMentionPopup();
        _inlineSend.TextChanged += (_, _) =>
        {
            if (!_suppressMentionSearch)
                ScheduleMentionSearch();
        };
        _inlineSend.KeyDown += async (_, args) =>
        {
            if (_disposed || _imeComposing)
                return;
            try
            {
                // 候选框开着时：↑↓ 换选中、Enter 选中、Esc 只关弹框（站点 assets/danmaku-mentions.js:36）。
                bool popupOpen = _mentionPopup is { IsOpen: true };
                switch (args.Key)
                {
                    case Windows.System.VirtualKey.Down when popupOpen:
                        MoveMention(1);
                        args.Handled = true;
                        return;
                    case Windows.System.VirtualKey.Up when popupOpen:
                        MoveMention(-1);
                        args.Handled = true;
                        return;
                    case Windows.System.VirtualKey.Escape when popupOpen:
                        CloseMentionPopup();
                        args.Handled = true;
                        return;
                    case Windows.System.VirtualKey.Escape when _replyTarget is not null:
                        ClearReplyTarget();
                        args.Handled = true;
                        return;
                    case Windows.System.VirtualKey.Enter:
                        args.Handled = true;
                        if (popupOpen && _mentionIndex >= 0 && _mentionIndex < _mentionEntries.Count &&
                            _mentionEntries[_mentionIndex].Available)
                        {
                            InsertMention(_mentionEntries[_mentionIndex]);
                            return;
                        }
                        CloseMentionPopup();
                        await SendInlineAsync().ConfigureAwait(true);
                        return;
                }
            }
            catch (Exception error)
            {
                _context.Log.Error("输入框按键处理失败", error);
            }
        };

        StyleDockButton(_sendButton, Text("pluginsDanmakuSend", "发送"));
        AutomationProperties.SetAutomationId(_sendButton, "DanmakuSendButton");
        _sendButton.Click += async (_, _) =>
        {
            if (_disposed)
                return;
            try
            {
                await SendInlineAsync().ConfigureAwait(true);
            }
            catch (Exception error)
            {
                _context.Log.Error("发送按钮处理失败", error);
            }
        };
        _sendButton.Visibility = Visibility.Collapsed;

        StyleDockButton(_toggleButton, Text("pluginsDanmakuBubble", "弹"));
        AutomationProperties.SetAutomationId(_toggleButton, "DanmakuBubbleButton");
        AutomationProperties.SetName(_toggleButton, Text("pluginsDanmakuBubble", "弹"));
        _toggleButton.Click += (_, _) => Toggle();

        _dockRow.Children.Add(_historyButton);
        _dockRow.Children.Add(_styleButton);
        _dockRow.Children.Add(_inlineSend);
        _dockRow.Children.Add(_sendButton);
        _dockRow.Children.Add(_toggleButton);

        // 引用回复预览条（有 _replyTarget 时展开在控制行正上方，点击 × 或按 Esc 取消）。
        var quoteGrid = new Grid { ColumnSpacing = 6 };
        quoteGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        quoteGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _quoteLabel.FontSize = 11;
        _quoteLabel.Foreground = _context.Brush("MutedBrush");
        _quoteLabel.TextTrimming = TextTrimming.CharacterEllipsis;
        _quoteLabel.MaxLines = 1;
        _quoteLabel.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(_quoteLabel, 0);
        quoteGrid.Children.Add(_quoteLabel);

        var clearQuoteButton = new Button
        {
            Content = "×",
            FontSize = 12,
            Padding = new Thickness(5, 0, 5, 0),
            MinWidth = 20,
            MinHeight = 20,
            BorderThickness = new Thickness(0),
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            Foreground = _context.Brush("MutedBrush"),
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetAutomationId(clearQuoteButton, "DanmakuClearQuoteButton");
        AutomationProperties.SetName(clearQuoteButton, Text("pluginsDanmakuClearQuote", "取消引用"));
        clearQuoteButton.Click += (_, _) => ClearReplyTarget();
        Grid.SetColumn(clearQuoteButton, 1);
        quoteGrid.Children.Add(clearQuoteButton);

        _quoteBar.BorderBrush = _context.Brush("AccentBrush");
        _quoteBar.BorderThickness = new Thickness(2, 0, 0, 0);
        _quoteBar.Padding = new Thickness(6, 2, 2, 2);
        _quoteBar.Margin = new Thickness(4, 2, 4, 0);
        _quoteBar.MaxWidth = 360;
        _quoteBar.Child = quoteGrid;

        _dockStack.Children.Add(_quoteBar);
        _dockStack.Children.Add(_dockRow);

        _dock.Child = _dockStack;
        _dock.Padding = new Thickness(3);
        _dock.BorderThickness = new Thickness(1);
        _dock.Background = _context.Brush("SurfaceBrush");
        _dock.BorderBrush = _context.Brush("LineBrush");
        AutomationProperties.SetAutomationId(_dock, "DanmakuDock");

        if (_dispatcher is not null)
        {
            _mentionDebounce = _dispatcher.CreateTimer();
            _mentionDebounce.Interval = TimeSpan.FromMilliseconds(220);
            _mentionDebounce.IsRepeating = false;
            _mentionDebounce.Tick += OnMentionDebounceElapsed;

            // 限制的倒计时 / 到点解锁。只在有计时限制时跑（见 EnsureLockTimer）。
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

    /// <summary>这一步只做"透明底 + 跟随调色板"；图标/文字由调用方给。</summary>
    private void StyleDockButton(Button button, string? label)
    {
        if (label is not null)
            button.Content = label;
        button.Padding = new Thickness(8, 3, 8, 3);
        button.MinHeight = 28;
        button.BorderThickness = new Thickness(0);
        button.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        button.Foreground = _context.Brush("TextBrush");
        button.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
        button.UseSystemFocusVisuals = true;
    }

    /// <summary>
    /// 输入框能不能点、框里那句提示写什么 —— **只有这里算**。
    ///
    /// <para>三个来源合成一个结果：设置里的 <c>allowSend</c>、站点给的三类限制（<see cref="SendLock"/>）、
    /// 正在发送。限制到期、收到解禁帧、设置改了都会回到这里，所以不会出现「禁言解了但输入框还灰着」。</para>
    ///
    /// <para>那句说明写在<b>输入框内</b>（<see cref="TextBox.PlaceholderText"/>），不另起一行 ——
    /// 控制条高度不变，也就不会牵动锚点与弹幕带。框里已经有正文时占位文案看不见，
    /// 所以同一个句子同时写进 <c>HelpText</c>（读屏 / 自动化 / 悬停提示都能拿到）。</para>
    /// </summary>
    private void RefreshSendAvailability()
    {
        if (_disposed)
            return;

        ExpireLockIfDue();

        bool sendEnabled = _actions?.SendEnabled ?? false;
        string notice = NoticeText(sendEnabled);
        bool locked = _lock != SendLock.None;
        bool allowed = sendEnabled && !locked && !_sending;

        // 输入框与发送按钮一起灰掉，但不藏起来：用户看得见入口、也知道为什么点不动。
        _inlineSend.IsEnabled = allowed;
        _sendButton.IsEnabled = allowed;

        // 被限制时把「为什么」顶到占位文案上；没限制就退回平时那句（1–60 字）。
        string placeholder = notice.Length > 0 ? notice : _defaultPlaceholder;
        if (_shownPlaceholder != placeholder)
        {
            _shownPlaceholder = placeholder;
            _inlineSend.PlaceholderText = placeholder;
        }

        // 读屏与自动化靠 HelpText 念原因（禁用态的 TextBox 不一定读得到占位符）。
        string hint = notice.Length > 0 ? notice : Text("pluginsDanmakuSend", "发送");
        AutomationProperties.SetHelpText(_sendButton, hint);
        AutomationProperties.SetHelpText(_inlineSend, hint);
        ToolTipService.SetToolTip(_inlineSend, notice.Length > 0 ? notice : null);
    }

    /// <summary>
    /// 那「一句话」。顺序是：设置关着 → 两类限制 → 已挂着的说明。
    /// 限制类里**服务端原话优先**（站点 <c>error</c>），没有原话才用本地模板。
    /// </summary>
    private string NoticeText(bool sendEnabled)
    {
        if (!sendEnabled)
            return Text("pluginsDanmakuSendOff", "发送已关闭：在 设置 → 插件 → ⋯ → 允许发送 里打开");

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
                return Text("pluginsDanmakuClosed", "实时弹幕已关闭");
            default:
                // 一次性说明走输入框上方的弹窗，不占占位文案（否则框里有字时会被遮住，没字又重复一遍）。
                return string.Empty;
        }
    }

    /// <summary>限流冷却还剩几秒：挂在那句话后面，每秒刷新一次。</summary>
    private string CountdownSuffix()
    {
        if (_lockUntil is not { } resume)
            return string.Empty;
        int seconds = Math.Max(0, (int)Math.Ceiling((resume - DateTimeOffset.Now).TotalSeconds));
        return seconds > 0
            ? Format(Text("pluginsDanmakuRetrySuffix", "（{0} 秒）"), seconds)
            : string.Empty;
    }

    /// <summary>到点了就自己解锁；一次性说明到点自己撤。定时器只在还需要它的时候跑。</summary>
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

    /// <summary>
    /// 上锁（只有禁言与限流冷却会走到这里，两者都有「到什么时候」的概念）。
    /// <see cref="SendLock.Muted"/> 允许没有到期时间（永久封禁）；限流没给时间就退化成一句一次性说明。
    /// </summary>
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

        _context.Log.Info($"发送被限制：{kind} · {(_lockPermanent ? "无到期时间" : _lockUntil is { } deadline ? Clock(deadline) : "站点没给时间")}" +
                          (_lockReason.Length > 0 ? $" · 站点说明「{_lockReason}」" : string.Empty));
        RefreshSendAvailability();
    }

    /// <summary>解锁（可选：顺带在输入框上方说一句「已解除」，5 秒后自己收）。</summary>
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

    /// <summary>安全投递到 UI 线程：拦截窗口关闭期间的 InvalidOperationException / ObjectDisposedException。</summary>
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

    /// <summary>实时弹幕区开关变化（<c>event: availability</c>）。支持后台线程调用。</summary>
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

    /// <summary>
    /// 站点说「你现在被禁言 / 现在解禁了」。禁言帧总是覆盖当前限制（禁言优先于限流冷却），
    /// 解禁帧只清「禁言」这一类 —— 别把正在跑的限流冷却一起放掉。
    /// </summary>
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
        {
            _context.Log.Info("站点解禁：输入框恢复");
            ClearLock(Text("pluginsDanmakuSendRestored", "限制已解除，可以发送了"));
        }
    }

    /// <summary>读流线程回调：切到 UI 线程再动界面。</summary>
    private void OnMuteChanged(DanmakuMuteState state)
    {
        if (_disposed)
            return;
        if (_dispatcher is null || _dispatcher.HasThreadAccess)
        {
            ApplyMute(state);
            return;
        }

        try
        {
            _dispatcher.TryEnqueue(() => ApplyMute(state));
        }
        catch (Exception error) when (error is InvalidOperationException or ObjectDisposedException)
        {
            // 调度器跟着窗口走了：界面已经不在了。
            _ = error;
        }
    }

    /// <summary>
    /// 把一次发送的结果并到同一套状态里 —— 站点也是这么做的：403 <c>muted</c> 直接喂给禁言状态机，
    /// 429 的 <c>Retry-After</c> 直接喂给冷却倒计时，其余拒绝把 <c>error</c> 原话贴到状态行
    /// （<c>assets/danmaku.js:3871-3904、3327-3362</c>）。
    /// </summary>
    private void ApplySendResult(DanmakuSendResult result)
    {
        switch (result.Outcome)
        {
            case DanmakuSendOutcome.Sent:
            case DanmakuSendOutcome.PendingReview:
                // 成功了就把上一次的说明撤掉，别让用户以为还在受限。
                _flashNotice = string.Empty;
                HideNoticePopup();
                if (_lock == SendLock.RateLimited)
                    ClearLock(string.Empty);
                return;
            case DanmakuSendOutcome.Muted:
                SetLock(SendLock.Muted, result.BlockedUntil, result.BlockedPermanent, result.BlockedCommunity, result.Detail);
                return;
            case DanmakuSendOutcome.GuestBotUsed:
                // 游客的 @ 额度用完：站点明说「普通弹幕不受影响」（assets/danmaku.js:3716），
                // 所以输入框不禁用，只在它上面弹一句站点的原话。
                FlashNotice(result.Detail);
                return;
            case DanmakuSendOutcome.RateLimited:
                SetLock(SendLock.RateLimited, RetryAt(result), permanent: false, community: false, result.Detail);
                return;
            default:
                // 422 屏蔽词、403 来源、409 nonce… 只弹一句原话，不锁输入框。
                FlashNotice(result.Detail);
                return;
        }
    }

    /// <summary>429 的 <c>Retry-After</c> 秒数（没有就用 <c>X-Danmaku-Cooldown</c>）换成绝对时间。</summary>
    private static DateTimeOffset? RetryAt(DanmakuSendResult result)
    {
        int seconds = result.RetryAfterSeconds > 0 ? result.RetryAfterSeconds : result.CooldownSeconds;
        return seconds > 0 ? DateTimeOffset.Now.AddSeconds(seconds) : null;
    }

    /// <summary>
    /// 一次性说明：**不锁输入框**，在输入框上方弹一句站点原话（8 秒后自己收）。
    /// 已经因为禁言 / 冷却锁着的时候并进输入框里那条占位文案，不再弹窗。
    /// </summary>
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

    /// <summary>
    /// 输入框上方的说明弹窗（<see cref="Flyout"/> 挂在输入框上，往<b>上</b>开）。
    /// 收起状态没有输入框可锚，直接不弹。
    /// </summary>
    private void ShowNoticePopup(string text)
    {
        if (_disposed || !_expanded)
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
            _noticeFlyout.ShowAt(_inlineSend, new FlyoutShowOptions { Placement = FlyoutPlacementMode.Top });
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException
                                          or System.Runtime.InteropServices.COMException)
        {
            // 弹窗弹不出来只是少一句话，不能影响输入框本身的可用性。
            _context.Log.Info($"说明弹窗没能弹出：{error.GetType().Name}");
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

    /// <summary>每秒一次：刷新倒计时、到点解锁、撤掉过期的一句说明。</summary>
    private void OnLockTick(DispatcherQueueTimer sender, object args)
    {
        if (_disposed)
            return;
        RefreshSendAvailability();
    }

    /// <summary>站点的时间戳按本机时区显示（站点网页用的是北京时间）。</summary>
    private static string Clock(DateTimeOffset moment)
    {
        DateTimeOffset local = moment.ToLocalTime();
        string pattern = local.Year == DateTimeOffset.Now.Year ? "MM-dd HH:mm" : "yyyy-MM-dd HH:mm";
        return local.ToString(pattern, CultureInfo.InvariantCulture);
    }

    /// <summary>模板里一个 <c>{0}</c>；模板坏了就退回只显示值，绝不抛。</summary>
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

    /// <summary>站点原话可能带空白；空的就当没有。</summary>
    private static string Clean(string message)
    {
        string text = (message ?? string.Empty).Trim();
        return text.Length <= 120 ? text : text[..119] + "…";
    }

    private static string NonEmpty(string first, string fallback) =>
        string.IsNullOrWhiteSpace(first) ? fallback : first;

    // —— 几何 ——

    private void OnGeometryChanged(double width, double height)
    {
        if (_disposed || width <= 0 || height <= 0)
            return;
        if (Math.Abs(width - _width) < 0.5 && Math.Abs(height - _height) < 0.5)
            return;
        _width = width;
        _height = height;
        LayoutEverything();
    }

    /// <summary>尺寸 / 字号 / 位置 / 锚点一次算完，任何变化都从这里过。</summary>
    private void LayoutEverything()
    {
        _root.Width = _width;
        _root.Height = _height;
        _boardWindow.Width = _width;
        _boardWindow.Height = _height;

        // 控件字号与高度按等比缩放并限制在清晰可读的区间，避免高分屏过小或大窗过大。
        double scale = _width > 0 && _height > 0
            ? Math.Clamp(Math.Min(_width / StageWidth, _height / StageHeight), 0.80, 1.12)
            : 1.0;

        double fontSize = Math.Round(13.5 * scale, 1);
        double glyphSize = Math.Round(13.5 * scale, 1);
        double paddingX = Math.Round(9 * scale, 1);
        double paddingY = Math.Round(4 * scale, 1);
        double minSide = Math.Max(MinimumHitArea, Math.Round(34 * scale, 1));

        foreach (var button in new[] { _historyButton, _styleButton, _sendButton, _toggleButton })
        {
            button.FontSize = fontSize;
            button.Padding = new Thickness(paddingX, paddingY, paddingX, paddingY);
            button.MinHeight = minSide;
        }
        if (_historyButton.Content is FontIcon historyGlyph)
            historyGlyph.FontSize = glyphSize;
        if (_styleButton.Content is FontIcon styleGlyph)
            styleGlyph.FontSize = glyphSize;

        _inlineSend.FontSize = Math.Max(11, Math.Round(12.5 * scale, 1));
        _inlineSend.MinHeight = Math.Max(26, minSide - 4);
        _inlineSend.Width = _width > 0 ? Math.Round(Math.Clamp(_width * 0.22, 140, 230), 1) : 190;

        // 量一遍才知道控制条多大；右上角定位和锚点都要这个尺寸。
        _dock.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        _dockWidth = Math.Max(MinimumHitArea, _dock.DesiredSize.Width);
        _dockHeight = Math.Max(MinimumHitArea, _dock.DesiredSize.Height);
        _dock.CornerRadius = CornerRadiusFor(_dockHeight);

        PlaceDock();
        ApplyAnchor();
        if (_mentionPopup is { IsOpen: true })
            CloseMentionPopup();
        LogAnchor();
    }

    /// <summary>
    /// 圆角跟窗口风格走：外壳在 Win10 档把 <c>ControlCornerRadius</c> 写成 0，这里就必须直角。
    /// 判据和宿主 LauncherCornerStyle / 画布里的 ChipCornerRadius 一致（插件拿不到那个 internal 类型）。
    /// 圆角档给的是"圆角矩形"（6 左右），不是胶囊 —— 用户要的是控制条那种方一点的样子。
    /// </summary>
    private static CornerRadius CornerRadiusFor(double height)
    {
        if (Application.Current.Resources.TryGetValue("ControlCornerRadius", out object? value) &&
            value is CornerRadius radius && radius.TopLeft <= 0)
            return new CornerRadius(0);
        return new CornerRadius(Math.Min(6, Math.Max(0, height / 2)));
    }

    /// <summary>
    /// 固定位置：对齐 <c>MainWindow.xaml</c> 里 <c>BottomDock</c> 的 <c>ControlPanel</c> 顶边与右缘
    /// （<c>PluginOverlayHost</c> 与 <c>ContentViewport</c> 同处 <c>Grid.Row="1"</c>，已扣除标题栏高度；
    /// <c>ControlPanel</c> 在 100% 缩放下为固定 128 DIP 高 + 22 DIP 边距，窄屏 &lt;600 DIP 时为 14 DIP 边距），
    /// 并安全夹在视口边界内；展开时向左变长，右缘不动。
    /// </summary>
    private void PlaceDock()
    {
        bool compact = _width > 0 && _width < CompactBreakpoint;
        double marginRight = compact ? CompactDockMarginRight : DockMarginRight;
        double marginBottom = compact ? CompactDockMarginBottom : DockMarginBottom;

        double panelRight = _width - marginRight;
        double panelTop = _height - marginBottom - ControlPanelHeight;

        double maxLeft = Math.Max(EdgePadding, _width - _dockWidth - EdgePadding);
        double maxTop = Math.Max(EdgePadding, _height - _dockHeight - EdgePadding);

        double left = Math.Clamp(panelRight - _dockWidth, EdgePadding, maxLeft);
        double top = Math.Clamp(panelTop - DockGap - _dockHeight, EdgePadding, maxTop);

        Canvas.SetLeft(_dock, left);
        Canvas.SetTop(_dock, top);
    }

    /// <summary>
    /// 把画布平移到控制条旁边，并裁出控制条上方那条空带。
    ///
    /// 出弹点：画布自己的出弹列在 x = 画布宽度，平移 <c>tx</c> 之后落在
    /// <c>宽度 + tx</c>。取 tx = 控制条中心 − 宽度，弹幕就从按钮上方那一带长出来；
    /// 控制条靠右时最多把出弹点留在 45% 处，否则弹幕一出生就飞出屏幕。
    /// </summary>
    private void ApplyAnchor()
    {
        double left = Canvas.GetLeft(_dock);
        double top = Canvas.GetTop(_dock);
        if (double.IsNaN(left)) left = 0;
        if (double.IsNaN(top)) top = 0;

        double spawnX = Math.Max(left + _dockWidth, _width * MinimumSpawnFraction);
        double shiftX = spawnX - _width;

        // 控制条固定在控制面板上方，弹幕带永远是"控制条以上的整块区域"。
        double bandTop = 0;
        double bandHeight = top - BandGap;
        if (bandHeight < MinimumBand)
        {
            // 窗口被压得太矮：退回整块区域，宁可压过控制条一次，也不要一条轨道都没有。
            bandTop = 0;
            bandHeight = _height;
        }

        _boardShift.X = shiftX;
        _boardShift.Y = bandTop - BoardTopPadding;
        _boardWindow.Clip = new RectangleGeometry
        {
            Rect = new Rect(0, bandTop, Math.Max(0, _width), Math.Max(0, bandHeight)),
        };

        // 控制条永远压在弹幕上面，不会被飞过去的气泡盖住。
        Canvas.SetZIndex(_dock, 10);
        Canvas.SetZIndex(_boardWindow, 0);
    }

    private void LogAnchor()
    {
        double left = Canvas.GetLeft(_dock);
        double top = Canvas.GetTop(_dock);
        if (double.IsNaN(left)) left = 0;
        if (double.IsNaN(top)) top = 0;

        double spawnX = Math.Max(left + _dockWidth, _width * MinimumSpawnFraction);
        _context.Log.Info(string.Format(CultureInfo.InvariantCulture,
            "锚点：控制条 ({0:0},{1:0} 宽 {2:0}×高 {3:0}) · 出弹 x={4:0} · 弹幕带 0–{5:0}（画布 {6:0}×{7:0}）",
            left, top, _dockWidth, _dockHeight, spawnX, Math.Max(0, top - BandGap), _width, _height));
    }

    /// <summary>
    /// 画布报告「这条芯片被点了」：发 <c>POST /api/danmaku/like</c>，成功就让画布把计数与反馈补上
    /// （数字 +1、变粉、气泡减速、3 颗心上浮）—— 这就是站点 <c>likeMessage()</c> 那条链路
    /// （<c>assets/danmaku.js:1449-1470</c>）。
    /// </summary>
    private async void OnBubbleTapped(object? sender, DanmakuMessage message)
    {
        if (_disposed || _actions is null)
            return;

        try
        {
            DanmakuLikeResult result = await _actions.LikeAsync(message.Id, _cancel).ConfigureAwait(true);
            if (_disposed)
                return;
            _context.Log.Info($"点赞结果：{result.Outcome}" +
                              (result.Count > 0 ? $"（服务端计数 {result.Count}）" : string.Empty) +
                              (result.Detail.Length > 0 ? $" · {result.Detail}" : string.Empty));

            if (!result.Ok)
                return;

            // 画布自己算「在屏哪一条」并改 UI；计数以服务端为准，拿不到就用本地 +1。
            int applied = _board.ApplyLike(message.Id, result.Count);
            _context.Log.Info($"点赞落地：{message.Id} · 在屏补了 {applied} 条" +
                              $"（计数 {(result.Count > 0 ? result.Count.ToString(CultureInfo.InvariantCulture) : "本地 +1")}、" +
                              "已变粉、3 颗心上浮、气泡减速）");

            // 这条如果同时挂在历史面板里，那边也一起改。
            if (_historyVisuals.TryGetValue(message.Id, out DanmakuChip.ChipVisual? visual) && visual.HasLikePanel)
            {
                int next = result.Count > 0 ? result.Count : visual.Likes + 1;
                visual.UpdateLike(next, liked: true);
                _context.Log.Info($"点赞落地：历史面板同步 {message.Id} → ♥{next}");
            }
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException
                                          or System.Runtime.InteropServices.COMException)
        {
            _context.Log.Info($"点赞失败：{error.GetType().Name} {error.Message}");
        }
    }

    // —— 历史 ——

    private void ShowHistory()
    {
        if (_disposed)
            return;
        try
        {
            CloseMentionPopup();
            if (_historyFlyout is null)
                _historyFlyout = BuildHistoryFlyout();
            if (_historyScroll is not null)
            {
                double dockTop = Canvas.GetTop(_dock);
                double available = double.IsNaN(dockTop) || dockTop <= 0 ? _height * 0.55 : dockTop - 24;
                _historyScroll.MaxHeight = Math.Clamp(available - 36, 160, 448);
            }
            _historyFlyout.ShowAt(_dock, new FlyoutShowOptions { Placement = FlyoutPlacementMode.TopEdgeAlignedLeft });
            LoadHistoryAsync();
        }
        catch (Exception error)
        {
            _context.Log.Error("打开历史面板失败", error);
        }
    }

    /// <summary>
    /// 浮层（不是整屏抽屉），挂在历史按钮正上方（站点 <c>assets/danmaku.css:215-247</c>）：
    /// 列表高 <c>min(28rem, 可用高度)</c>、圆角 14、一次 50 条、倒序、无分页无筛选无搜索。
    /// </summary>
    private Flyout BuildHistoryFlyout()
    {
        var list = new StackPanel { Spacing = 7 };
        var status = new TextBlock
        {
            FontSize = 11,
            Foreground = _context.Brush("MutedBrush"),
            TextWrapping = TextWrapping.Wrap,
        };
        var scroll = new ScrollViewer
        {
            Content = list,
            // 站点 28rem = 448px，圆角 14、内边距 .75rem；这里只借高度上限与滚动。
            MaxHeight = 448,
            MinWidth = 320,
            MaxWidth = 400,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollMode = ScrollMode.Enabled,
            HorizontalScrollMode = ScrollMode.Disabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };
        var flyout = new Flyout
        {
            Placement = FlyoutPlacementMode.Top,
            Content = new StackPanel { Spacing = 6, Children = { scroll, status } },
        };
        flyout.Opened += (_, _) => _historyOpen = true;
        flyout.Closed += (_, _) => _historyOpen = false;

        _historyList = list;
        _historyScroll = scroll;
        _historyStatus = status;
        status.Text = Text("pluginsDanmakuLoading", "正在读取历史弹幕…");
        return flyout;
    }

    /// <summary>流推送的点赞计数同步到打开的历史面板。支持后台线程调用。</summary>
    internal void ApplyLikeFromStream(string messageId, int count)
    {
        if (_disposed || messageId.Length == 0 || count <= 0)
            return;
        if (_dispatcher is not null && !_dispatcher.HasThreadAccess)
        {
            TryPostToUi(() => ApplyLikeFromStream(messageId, count));
            return;
        }

        if (_historyVisuals.TryGetValue(messageId, out DanmakuChip.ChipVisual? visual) &&
            visual.HasLikePanel && count > visual.Likes)
        {
            visual.UpdateLike(count, liked: visual.IsLiked);
        }
    }

    /// <summary>流推送的撤回事件同步从历史面板和引用状态移除。支持后台线程调用。</summary>
    internal void RemoveMessage(string messageId)
    {
        if (_disposed || messageId.Length == 0)
            return;
        if (_dispatcher is not null && !_dispatcher.HasThreadAccess)
        {
            TryPostToUi(() => RemoveMessage(messageId));
            return;
        }

        if (_replyTarget is not null && string.Equals(_replyTarget.Id, messageId, StringComparison.Ordinal))
            ClearReplyTarget();

        if (_historyRows.Remove(messageId, out FrameworkElement? row) && _historyList is not null)
            _historyList.Children.Remove(row);
        _historyVisuals.Remove(messageId);
        _historyQuotes.Remove(messageId);
    }

    /// <summary>历史面板打开期间收到新实时弹幕时同步插到顶部。支持后台线程调用。</summary>
    internal void OnLiveMessage(DanmakuMessage message)
    {
        if (_disposed || message.Id.Length == 0)
            return;
        if (_dispatcher is not null && !_dispatcher.HasThreadAccess)
        {
            TryPostToUi(() => OnLiveMessage(message));
            return;
        }

        if (!_historyOpen || _historyList is null || _historyVisuals.ContainsKey(message.Id))
            return;

        _historyQuotes[message.Id] = (DanmakuChip.DisplayName(message), message.Text);
        string quote = message.ReplyTo.Length > 0
            ? _historyQuotes.TryGetValue(message.ReplyTo, out (string Nickname, string Text) origin)
                ? $"{origin.Nickname}：{origin.Text}"
                : "引用回复（原弹幕不可用）"
            : string.Empty;

        DanmakuChip.ChipVisual visual = DanmakuChip.BuildHistoryItem(message,
            DanmakuColors.Resolve(message), HistoryStyle(), quote, OnQuoteFromHistory);
        FrameworkElement item = visual.Root;
        if (visual.Likeable)
        {
            DanmakuMessage captured = message;
            item.Tapped += (_, args) =>
            {
                args.Handled = true;
                OnBubbleTapped(this, captured);
            };
        }

        _historyList.Children.Insert(0, item);
        _historyVisuals[message.Id] = visual;
        _historyRows[message.Id] = item;

        while (_historyList.Children.Count > DanmakuActions.MaxHistory)
        {
            int last = _historyList.Children.Count - 1;
            if (_historyList.Children[last] is FrameworkElement tail)
            {
                _historyList.Children.RemoveAt(last);
                string? removedKey = null;
                foreach (var pair in _historyRows)
                {
                    if (ReferenceEquals(pair.Value, tail))
                    {
                        removedKey = pair.Key;
                        break;
                    }
                }
                if (removedKey is not null)
                {
                    _historyRows.Remove(removedKey);
                    _historyVisuals.Remove(removedKey);
                    _historyQuotes.Remove(removedKey);
                }
            }
            else
            {
                _historyList.Children.RemoveAt(last);
            }
        }
    }

    private async void LoadHistoryAsync()
    {
        if (_disposed || _actions is null)
            return;
        int gen = ++_historyLoadGen;
        if (_historyStatus is not null)
            _historyStatus.Text = Text("pluginsDanmakuLoading", "正在读取历史弹幕…");

        try
        {
            // 站点硬上限就是 50，没有分页、没有「加载更多」（assets/danmaku.js:59、587-591）。
            DanmakuHistoryResult result = await _actions.GetHistoryAsync(DanmakuActions.MaxHistory, _cancel)
                .ConfigureAwait(true);
            if (_disposed || gen != _historyLoadGen || !_historyOpen || _historyList is null || _historyStatus is null)
                return;

            _historyList.Children.Clear();
            _historyVisuals.Clear();
            _historyRows.Clear();
            _historyQuotes.Clear();
            if (!result.Ok)
            {
                _historyStatus.Text = result.Detail;
                return;
            }

            // GetHistoryAsync 给的就是「新的在前」（站点 2086-2088 的倒序），这里不再排一遍。
            IReadOnlyList<DanmakuMessage> messages = result.Messages;
            _historyStatus.Text = messages.Count == 0
                ? Text("pluginsDanmakuHistoryEmpty", "还没有历史弹幕。")
                : Text("pluginsDanmakuHistoryHint",
                    $"最近 {messages.Count} 条（倒序，一次最多 {DanmakuActions.MaxHistory} 条，无分页）");

            Dictionary<string, (string Nickname, string Text)> quotes = BuildHistoryQuotes(messages);
            foreach (var pair in quotes)
                _historyQuotes[pair.Key] = pair.Value;

            DanmakuChip.ChipStyle style = HistoryStyle();
            foreach (DanmakuMessage message in messages)
            {
                string quote = message.ReplyTo.Length > 0
                    ? quotes.TryGetValue(message.ReplyTo, out (string Nickname, string Text) origin)
                        ? $"{origin.Nickname}：{origin.Text}"
                        : "引用回复（原弹幕不可用）"
                    : string.Empty;

                DanmakuChip.ChipVisual visual = DanmakuChip.BuildHistoryItem(message,
                    DanmakuColors.Resolve(message), style, quote, OnQuoteFromHistory);
                FrameworkElement item = visual.Root;
                if (visual.Likeable)
                {
                    DanmakuMessage captured = message;
                    item.Tapped += (_, args) =>
                    {
                        args.Handled = true;
                        OnBubbleTapped(this, captured);
                    };
                }
                _historyList.Children.Add(item);
                _historyVisuals[message.Id] = visual;
                _historyRows[message.Id] = item;
            }

            _context.Log.Info($"历史面板：{messages.Count} 条（倒序、带头行 / 徽章 / 点赞数 / 引用行）" +
                              (result.Partial ? " · partial=true" : string.Empty));
            LogHistoryShape(messages);
            // 最新的在最上面：每次打开都回顶（站点 mergeDrawerMessages 也按锚点纠正滚动位置）。
            _historyScroll?.ChangeView(null, 0, null, disableAnimation: true);
        }
        catch (Exception error)
        {
            _context.Log.Error("加载历史弹幕失败", error);
        }
    }

    /// <summary>把这一页历史里每条「有哪几段」汇成一行日志：真数据，能直接对账。</summary>
    private void LogHistoryShape(IReadOnlyList<DanmakuMessage> messages)
    {
        int heads = 0;
        int badges = 0;
        int likes = 0;
        int quotes = 0;
        int ai = 0;
        int anon = 0;
        foreach (DanmakuChip.ChipVisual visual in _historyVisuals.Values)
        {
            if (visual.HasHead)
                heads++;
            if (visual.BadgeText.Length > 0)
                badges++;
            if (visual.HasLikePanel)
                likes++;
            if (visual.HasQuote)
                quotes++;
        }
        foreach (DanmakuMessage message in messages)
        {
            if (message.IsAi)
                ai++;
            if (message.Nickname.Length == 0 && !message.Member && !message.Admin &&
                message.Staff.Length == 0 && !message.Sponsor && !message.IsAi && !message.IsModeration)
                anon++;
        }
        _context.Log.Info($"历史面板分段：{messages.Count} 条 · 带头行 {heads} · 带徽章 {badges} · " +
                          $"带点赞数 {likes} · 带引用行 {quotes} · AI 条目 {ai} · 匿名条目 {anon}");
    }


    /// <summary>历史面板里 50 条的 id → 「谁说了什么」，用来拼引用行。</summary>
    private static Dictionary<string, (string Nickname, string Text)> BuildHistoryQuotes(
        IReadOnlyList<DanmakuMessage> messages)
    {
        var map = new Dictionary<string, (string Nickname, string Text)>(StringComparer.Ordinal);
        foreach (DanmakuMessage message in messages)
            map[message.Id] = (DanmakuChip.DisplayName(message), message.Text);
        return map;
    }

    /// <summary>历史条目用的度量：字号跟设置走，头行按站点历史列表的 <c>.7rem</c>。</summary>
    private DanmakuChip.ChipStyle HistoryStyle()
    {
        double fontSize = 15 * Math.Clamp(_context.Settings.GetNumber("fontScale", 100) / 100.0, 0.5, 2.0);
        return new DanmakuChip.ChipStyle
        {
            FontSize = fontSize,
            Surface = Microsoft.UI.Colors.Transparent,
            Border = Microsoft.UI.Colors.Transparent,
            ShowAvatars = _context.Settings.GetFlag(DanmakuCanvas.AvatarSettingKey, true),
            ShowBadges = _context.Settings.GetFlag(DanmakuCanvas.BadgeSettingKey, true),
            ShowLikes = _context.Settings.GetFlag(DanmakuCanvas.LikesSettingKey, true),
            SquareCorners = CornerRadiusFor(1).TopLeft <= 0,
            Origin = Origin(),
            Language = _context.Language,
            HeadFontOverride = 0.7 * 16 * (fontSize / 15),
            Note = note => _context.Log.Info(note),
        };
    }

    /// <summary>站点来源（<c>https://host/</c>），历史条目里的 AI 头像要用。</summary>
    private string Origin()
    {
        string url = _context.Settings.Get("streamUrl", DanmakuSettings.DefaultStreamUrl).Trim();
        return Uri.TryCreate(url, UriKind.Absolute, out Uri? parsed)
            ? parsed.GetLeftPart(UriPartial.Authority) + "/"
            : string.Empty;
    }

    // —— 展开预载 / 心跳 / 账号样式 / 引用回复 ——

    private async Task PreloadOnExpandAsync()
    {
        if (_disposed || _actions is null)
            return;

        try
        {
            DanmakuHistoryResult recent = await _actions.GetRecentAsync(20, _cancel).ConfigureAwait(true);
            var replay = new List<DanmakuMessage>();
            var seenIds = new HashSet<string>(StringComparer.Ordinal);
            if (recent.Ok && recent.Messages.Count > 0)
            {
                foreach (DanmakuMessage msg in recent.Messages)
                {
                    if (msg.Id.Length == 0 || seenIds.Add(msg.Id))
                        replay.Add(msg);
                }
            }

            // 最近 5 分钟无人发言时 recent 会是 0 条：回退到历史接口补齐最近 12 条，
            // 保证点开「弹」按钮时右侧总能飘出气泡弹幕，而不是面对一片空白。
            if (replay.Count < 6)
            {
                DanmakuHistoryResult history = await _actions.GetHistoryAsync(12, _cancel).ConfigureAwait(true);
                if (history.Ok && history.Messages.Count > 0)
                {
                    foreach (DanmakuMessage msg in history.Messages)
                    {
                        if (msg.Id.Length == 0 || seenIds.Add(msg.Id))
                            replay.Add(msg);
                        if (replay.Count >= 12)
                            break;
                    }
                }
            }

            if (!_disposed && replay.Count > 0)
            {
                _lastPreloaded = replay;
                if (_expanded)
                    _board.ReplayRecent(replay);
            }

            if (_disposed || !_actions.AccountChannelActive)
                return;

            DanmakuMuteState? mute = await _actions.GetAccountMuteStatusAsync(_cancel).ConfigureAwait(true);
            if (!_disposed && mute is not null)
                ApplyMute(mute);

            _ = await _actions.SendPresenceAsync(_cancel).ConfigureAwait(true);

            if (!_disposed && !_preferencesLoaded)
            {
                DanmakuPreferencesResult prefs = await _actions.GetPreferencesAsync(_cancel).ConfigureAwait(true);
                if (!_disposed && prefs.Ok)
                {
                    _selectedColor = prefs.SelectedColor;
                    _selectedRankTags = prefs.SelectedRankTags?.ToList();
                    _hasSponsorTag = prefs.RankTags.Contains("sponsor", StringComparer.Ordinal);
                    _preferencesLoaded = true;
                }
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

    private void StopPresenceTimer()
    {
        if (_presenceTimer is null || !_presenceTimer.IsRunning)
            return;
        try
        {
            _presenceTimer.Stop();
        }
        catch (Exception error) when (error is InvalidOperationException or ObjectDisposedException)
        {
            _presenceTimer = null;
            _ = error;
        }
    }

    private async void OnPresenceTick(DispatcherQueueTimer sender, object args)
    {
        if (_disposed || !_expanded || _actions is null || !_actions.AccountChannelActive)
            return;
        try
        {
            _ = await _actions.SendPresenceAsync(_cancel).ConfigureAwait(true);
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
        if (_dispatcher is not null && !_dispatcher.HasThreadAccess)
        {
            TryPostToUi(() => OnAccountChanged(sender, args));
            return;
        }

        _styleFlyout?.Hide();
        _styleLoadGen++;
        _styleSaveGen++;
        _preferencesLoaded = false;
        _selectedColor = null;
        _selectedRankTags = null;
        _hasSponsorTag = false;
        _sponsorTagFollowColor = false;
        if (_lock is SendLock.Muted or SendLock.RateLimited)
            ClearLock(string.Empty);
        if (_expanded && _actions.AccountChannelActive)
            _ = PreloadOnExpandAsync();
    }

    private void OnQuoteRequested(object? sender, DanmakuMessage message) => SetReplyTarget(message);

    private void OnQuoteFromHistory(DanmakuMessage message)
    {
        _historyFlyout?.Hide();
        SetReplyTarget(message);
    }

    private void SetReplyTarget(DanmakuMessage message)
    {
        if (_disposed || message.IsModeration || string.IsNullOrEmpty(message.Id))
            return;

        _replyTarget = message;
        string author = DanmakuChip.DisplayName(message);
        string excerpt = message.Text.Length <= 24 ? message.Text : message.Text[..24] + "…";
        _quoteLabel.Text = $"回复 {author}：{excerpt}";
        _quoteBar.Visibility = Visibility.Visible;
        if (!_expanded)
            SetExpanded(true);
        else
            LayoutEverything();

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

    private void ShowStyleFlyout()
    {
        if (_disposed || _actions is null)
            return;

        try
        {
            CloseMentionPopup();
            var rootPanel = new StackPanel { Spacing = 10, MinWidth = 240, MaxWidth = 300 };
            var statusText = new TextBlock
            {
                FontSize = 11,
                Foreground = _context.Brush("MutedBrush"),
                TextWrapping = TextWrapping.Wrap,
                Visibility = Visibility.Collapsed,
            };

            if (_actions.IsSignedIn)
            {
                rootPanel.Children.Add(new TextBlock
                {
                    Text = $"弹幕样式 · {_actions.AccountDisplayName}",
                    FontSize = 13,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    Foreground = _context.Brush("TextBrush"),
                });

                var dynamicHost = new StackPanel { Spacing = 8 };
                dynamicHost.Children.Add(new TextBlock
                {
                    Text = "正在读取账号样式…",
                    FontSize = 12,
                    Foreground = _context.Brush("MutedBrush"),
                });
                rootPanel.Children.Add(dynamicHost);

                rootPanel.Children.Add(BuildGroupTagPicker());

                var useAccountBox = new CheckBox
                {
                    Content = Text("pluginsDanmakuUseAccount", "使用启动器账号身份发言"),
                    IsChecked = _actions.UseAccount,
                    FontSize = 12,
                };
                useAccountBox.Checked += (_, _) => SaveUseAccountFlag(true, statusText);
                useAccountBox.Unchecked += (_, _) => SaveUseAccountFlag(false, statusText);
                rootPanel.Children.Add(useAccountBox);
                rootPanel.Children.Add(statusText);

                _ = PopulateSignedInStyleAsync(dynamicHost, statusText);
            }
            else
            {
                rootPanel.Children.Add(new TextBlock
                {
                    Text = Text("pluginsDanmakuStyle", "弹幕样式"),
                    FontSize = 13,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    Foreground = _context.Brush("TextBrush"),
                });
                rootPanel.Children.Add(new TextBlock
                {
                    Text = Text("pluginsDanmakuStyleSignInHint", "登录启动器账号后可自定义弹幕颜色与徽章"),
                    FontSize = 12,
                    Foreground = _context.Brush("MutedBrush"),
                    TextWrapping = TextWrapping.Wrap,
                });
                rootPanel.Children.Add(BuildGroupTagPicker());
            }

            _styleFlyout?.Hide();
            _styleFlyout = new Flyout
            {
                Placement = FlyoutPlacementMode.Top,
                Content = rootPanel,
            };
            _styleFlyout.ShowAt(_dock, new FlyoutShowOptions { Placement = FlyoutPlacementMode.TopEdgeAlignedLeft });
        }
        catch (Exception error)
        {
            _context.Log.Error("打开弹幕样式面板失败", error);
        }
    }

    private void SaveUseAccountFlag(bool enabled, TextBlock statusText)
    {
        _context.Settings.SetFlag(DanmakuActions.UseAccountSettingKey, enabled);
        _context.Settings.Save();
        _actions.OnSettingsChanged();
        statusText.Text = enabled ? "已切换为账号身份发言" : "已切换为匿名发言";
        statusText.Visibility = Visibility.Visible;
    }

    private FrameworkElement BuildGroupTagPicker()
    {
        var panel = new StackPanel { Spacing = 4 };
        panel.Children.Add(new TextBlock
        {
            Text = Text("pluginsDanmakuGroupTag", "群标签"),
            FontSize = 12,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = _context.Brush("TextBrush"),
        });

        int current = (int)Math.Clamp(_context.Settings.GetNumber(DanmakuSettings.KeyGroupTag, 0), 0, 8);
        var combo = new ComboBox
        {
            MinWidth = 140,
            FontSize = 12,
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
        DanmakuPreferencesResult prefs = await _actions.GetPreferencesAsync(_cancel).ConfigureAwait(true);
        if (_disposed || loadGen != _styleLoadGen)
            return;

        host.Children.Clear();
        if (!prefs.Ok)
        {
            host.Children.Add(new TextBlock
            {
                Text = NonEmpty(prefs.Detail, "读取账号样式失败"),
                FontSize = 12,
                Foreground = _context.Brush("MutedBrush"),
                TextWrapping = TextWrapping.Wrap,
            });
            return;
        }

        _preferencesLoaded = true;
        _selectedColor = prefs.SelectedColor;
        _selectedRankTags = prefs.SelectedRankTags?.ToList();
        _hasSponsorTag = prefs.RankTags.Contains("sponsor", StringComparer.Ordinal);

        IReadOnlyList<string> colors = prefs.Colors.Count > 0
            ? prefs.Colors
            : ["default", "mint", "sky", "rose", "lemon"];

        host.Children.Add(new TextBlock
        {
            Text = Text("pluginsDanmakuColor", "气泡颜色"),
            FontSize = 12,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = _context.Brush("TextBrush"),
        });

        var swatchButtons = new List<(string Name, Button Button)>();
        void PaintSwatches(string? activeColor)
        {
            foreach (var pair in swatchButtons)
            {
                bool active = string.Equals(pair.Name, activeColor, StringComparison.Ordinal);
                pair.Button.BorderThickness = new Thickness(active ? 2 : 1);
                pair.Button.BorderBrush = active
                    ? _context.Brush("AccentBrush")
                    : new SolidColorBrush(DanmakuColors.For(pair.Name).Border);
            }
        }

        var swatchRows = new StackPanel { Orientation = Orientation.Vertical, Spacing = 4 };
        const int perRow = 5;
        for (int start = 0; start < colors.Count; start += perRow)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
            int end = Math.Min(colors.Count, start + perRow);
            for (int i = start; i < end; i++)
            {
                string colorName = colors[i];
                DanmakuPalette palette = DanmakuColors.For(colorName);
                var dot = new Border
                {
                    Width = 18,
                    Height = 18,
                    CornerRadius = new CornerRadius(9),
                    Background = new SolidColorBrush(palette.Accent),
                    BorderBrush = new SolidColorBrush(palette.Border),
                    BorderThickness = new Thickness(1),
                };
                var btn = new Button
                {
                    Content = dot,
                    Padding = new Thickness(3),
                    MinWidth = 28,
                    MinHeight = 28,
                    Background = new SolidColorBrush(palette.Surface),
                    BorderThickness = new Thickness(string.Equals(colorName, _selectedColor, StringComparison.Ordinal) ? 2 : 1),
                    BorderBrush = string.Equals(colorName, _selectedColor, StringComparison.Ordinal)
                        ? _context.Brush("AccentBrush")
                        : new SolidColorBrush(palette.Border),
                };
                ToolTipService.SetToolTip(btn, colorName);
                AutomationProperties.SetName(btn, colorName);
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
                        bool ok = await SavePreferencesWithStatusAsync(statusText).ConfigureAwait(true);
                        if (!ok && !_disposed && string.Equals(_selectedColor, captured, StringComparison.Ordinal))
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

        if (prefs.RankTags.Count > 0)
        {
            host.Children.Add(new TextBlock
            {
                Text = Text("pluginsDanmakuBadges", "装备徽章"),
                FontSize = 12,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = _context.Brush("TextBrush"),
            });

            var activeSet = new HashSet<string>(
                _selectedRankTags ?? prefs.RankTags,
                StringComparer.Ordinal);
            var tagChecks = new List<(string Key, CheckBox Box)>();
            var tagRow = new StackPanel { Orientation = Orientation.Vertical, Spacing = 2 };
            bool revertingChecks = false;

            foreach (string tag in prefs.RankTags)
            {
                var box = new CheckBox
                {
                    Content = RankTagDisplayName(tag),
                    IsChecked = activeSet.Contains(tag),
                    FontSize = 12,
                    MinHeight = 24,
                };
                AutomationProperties.SetAutomationId(box, $"DanmakuBadge_{tag}");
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
                    bool ok = await SavePreferencesWithStatusAsync(statusText).ConfigureAwait(true);
                    if (!ok && !_disposed)
                    {
                        _selectedRankTags = prevTags;
                        var rollbackSet = new HashSet<string>(prevTags ?? prefs.RankTags, StringComparer.Ordinal);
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
                    IsChecked = _sponsorTagFollowColor,
                    FontSize = 12,
                    MinHeight = 24,
                };
                AutomationProperties.SetAutomationId(followBox, "DanmakuSponsorFollowCheck");
                followBox.Checked += (_, _) => _sponsorTagFollowColor = true;
                followBox.Unchecked += (_, _) => _sponsorTagFollowColor = false;
                host.Children.Add(followBox);
            }
        }
    }

    private async Task<bool> SavePreferencesWithStatusAsync(TextBlock statusText)
    {
        int saveGen = ++_styleSaveGen;
        statusText.Text = "正在保存…";
        statusText.Visibility = Visibility.Visible;
        DanmakuPreferencesSaveResult saved = await _actions
            .SavePreferencesAsync(_selectedColor ?? "default", _selectedRankTags, _cancel)
            .ConfigureAwait(true);
        if (_disposed || saveGen != _styleSaveGen)
            return saved.Ok;
        statusText.Text = saved.Ok ? "已保存到账号" : NonEmpty(saved.Detail, "保存失败");
        statusText.Visibility = Visibility.Visible;
        return saved.Ok;
    }

    private static string RankTagDisplayName(string key) => key switch
    {
        "owner" => "站长",
        "admin" => "管理",
        "moderator" => "纪委",
        "sponsor" => "共创",
        "star-scout" => "星探",
        "vice-city" => "罪都",
        _ => key,
    };

    // —— 发送（输入框常驻，回车或「发送」按钮都走这里） ——

    private async Task SendInlineAsync()
    {
        if (_actions is null || !_actions.SendEnabled || _sending || _lock != SendLock.None)
            return;
        string text = _inlineSend.Text.Trim();
        if (text.Length == 0)
            return;

        // 发之前按当前正文清理已被删掉的 @ 提及，避免把用户删掉的人还发给服务端。
        _pendingMentions.RemoveAll(m =>
            !text.Contains("@" + m.Nickname, StringComparison.Ordinal) &&
            !text.Contains("＠" + m.Nickname, StringComparison.Ordinal));
        int[]? mentionUids = _pendingMentions.Count > 0
            ? _pendingMentions.Select(m => m.Uid).Distinct().ToArray()
            : null;
        string? replyTo = _replyTarget?.Id;
        int groupTag = (int)Math.Clamp(_context.Settings.GetNumber(DanmakuSettings.KeyGroupTag, 0), 0, 8);

        bool sendSponsorFollow = _sponsorTagFollowColor && _hasSponsorTag &&
            (_selectedRankTags is null || _selectedRankTags.Contains("sponsor", StringComparer.Ordinal));

        _sending = true;
        RefreshSendAvailability();
        try
        {
            var result = await _actions.SendAsync(
                text,
                mentions: mentionUids,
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
            // 失败也要落到界面上：服务端那句话就是输入框下面那一行，不是只写日志。
            ApplySendResult(result);
            if (result.Outcome is DanmakuSendOutcome.Sent)
            {
                _inlineSend.Text = string.Empty;
                _pendingMentions.Clear();
                ClearReplyTarget();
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
        }
    }

    /// <summary>202 含链接审核后台轮询：按 RetryAfter 或 1.5 秒查一次，最多 30 秒，终态或无效 token 立刻退出。</summary>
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
                review = await _actions
                    .GetReviewAsync(token, usedLauncherChannel, _cancel)
                    .ConfigureAwait(true);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            if (_disposed)
                return;

            if (review.IsApproved)
            {
                _context.Log.Info("链接审核通过，弹幕已发布");
                FlashNotice(Text("pluginsDanmakuLinkReviewApproved", "链接审核通过，弹幕已发布"));
                return;
            }
            if (review.IsRejected || review.Code is "token_invalid" or "review_not_found")
            {
                string reason = NonEmpty(review.Detail, Text("pluginsDanmakuLinkReviewRejected", "链接审核未通过，弹幕未发布"));
                _context.Log.Info($"链接审核未通过：{reason}");
                FlashNotice(reason);
                return;
            }
            delayMs = review.RetryAfterSeconds > 0 ? Math.Clamp(review.RetryAfterSeconds * 1000, 1500, 10_000) : 1500;
        }

        if (!_disposed)
            FlashNotice(Text("pluginsDanmakuLinkReviewTimeout", "审核耗时较长，结果将随后同步"));
    }

    /// <summary>
    /// 输入框里打 <c>@</c> / <c>＠</c>：220ms 去抖后问动作层要候选（按当前光标位置向前定位 <c>@</c>）。
    /// 候选为空 / 请求失败就当没发生，绝不卡住输入。
    /// </summary>
    private void ScheduleMentionSearch()
    {
        if (_dispatcher is null || _mentionDebounce is null)
            return;
        string current = _inlineSend.Text ?? string.Empty;
        int caret = Math.Clamp(_inlineSend.SelectionStart, 0, current.Length);
        int anchor = MentionAnchor(current, caret);
        if (anchor < 0)
        {
            CloseMentionPopup();
            return;
        }

        _mentionDebounce.Stop();
        _mentionDebounce.Start();
    }

    /// <summary>从光标位置 <paramref name="caret"/> 向前找最近的 <c>@</c> 或全角 <c>＠</c>；中间遇到空白说明不在补全中。</summary>
    private static int MentionAnchor(string text, int caret)
    {
        int pos = Math.Clamp(caret, 0, text.Length) - 1;
        while (pos >= 0)
        {
            char c = text[pos];
            if (c is '@' or '＠')
                return pos;
            if (c is ' ' or '　' or '\t' or '\r' or '\n')
                return -1;
            pos--;
        }
        return -1;
    }

    /// <summary>查询词到空白为止（半角 / 全角空格都算）。</summary>
    private static int QueryLength(string tail)
    {
        int end = 0;
        while (end < tail.Length && tail[end] is not (' ' or '　'))
            end++;
        return end;
    }

    private async void OnMentionDebounceElapsed(DispatcherQueueTimer sender, object args)
    {
        if (_disposed || _actions is null)
            return;
        try
        {
            string text = _inlineSend.Text ?? string.Empty;
            int caret = Math.Clamp(_inlineSend.SelectionStart, 0, text.Length);
            int anchor = MentionAnchor(text, caret);
            if (anchor < 0)
                return;

            string query = text.Substring(anchor + 1, caret - (anchor + 1));
            if (query.Length > 24)
                return;

            DanmakuMentionsResult result = await _actions.SearchMentionsAsync(query, _cancel)
                .ConfigureAwait(true);
            if (_disposed || result.Outcome is DanmakuMentionsOutcome.Superseded)
                return;
            if (result.Outcome is not DanmakuMentionsOutcome.Ok)
            {
                _context.Log.Info($"@ 补全：候选取不到（{result.Outcome}），不弹框");
                CloseMentionPopup();
                return;
            }

            _context.Log.Info($"@ 补全：「{query}」→ {result.Entries.Count} 个候选" +
                              (result.Entries.Count == 0 ? "（弹一行「没有匹配」）" : string.Empty));
            ShowMentionPopup(result.Entries);
        }
        catch (Exception error)
        {
            _context.Log.Error("@ 补全查询失败", error);
        }
    }

    /// <summary>
    /// 候选弹框：<c>role="listbox"</c> 那种列表，每行「头像 + 昵称」（<c>assets/danmaku-mentions.js:151、352-374</c>）。
    /// 这里用 <see cref="Popup"/> 而不是 <see cref="Flyout"/>：Flyout 会把键盘焦点挪走，
    /// ↑↓ 与 Enter 就落不到输入框上了。
    /// </summary>
    private void ShowMentionPopup(IReadOnlyList<DanmakuMention> entries)
    {
        if (entries.Count == 0)
        {
            ShowMentionEmpty();
            return;
        }

        EnsureMentionPopup();
        _mentionEntries = entries.ToList();
        _mentionRows.Clear();
        _mentionList!.Children.Clear();
        for (int index = 0; index < _mentionEntries.Count; index++)
        {
            Border row = BuildMentionRow(index);
            _mentionRows.Add(row);
            _mentionList.Children.Add(row);
        }

        _mentionIndex = -1;
        for (int index = 0; index < _mentionEntries.Count; index++)
        {
            if (!_mentionEntries[index].Available)
                continue;
            _mentionIndex = index;
            break;
        }
        PaintMentionSelection();
        PlaceMentionPopup(_mentionList);
    }

    private void ShowMentionEmpty()
    {
        EnsureMentionPopup();
        _mentionEntries = [];
        _mentionRows.Clear();
        _mentionIndex = -1;
        _mentionList!.Children.Clear();
        _mentionList.Children.Add(new TextBlock
        {
            Text = Text("pluginsDanmakuMentionEmpty", "没有匹配"),
            FontSize = 12,
            Foreground = _context.Brush("MutedBrush"),
            Margin = new Thickness(6, 4, 6, 4),
        });
        PlaceMentionPopup(_mentionList);
    }

    private void EnsureMentionPopup()
    {
        if (_mentionPopup is not null)
            return;
        _mentionList = new StackPanel { Spacing = 1, MinWidth = 180, MaxWidth = 280 };
        var shell = new Border
        {
            Background = _context.Brush("SurfaceBrush"),
            BorderBrush = _context.Brush("LineBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = CornerRadiusFor(220),
            Padding = new Thickness(2),
            Child = _mentionList,
        };
        _mentionPopup = new Popup
        {
            // 不吃焦点：键盘始终留在输入框里。
            IsLightDismissEnabled = false,
            ShouldConstrainToRootBounds = true,
            Child = shell,
        };
        AutomationProperties.SetAutomationId(_mentionPopup, "DanmakuMentionPopup");
        AutomationProperties.SetName(shell, "@ 候选");
    }

    /// <summary>一行候选：头像（没有图就用昵称首字圆底）+ 昵称；机器人用 AI 那套蓝。</summary>
    private Border BuildMentionRow(int index)
    {
        DanmakuMention entry = _mentionEntries[index];
        Brush textBrush = _context.Brush("TextBrush");
        Windows.UI.Color fallbackInk = textBrush is SolidColorBrush solidText
            ? solidText.Color
            : Windows.UI.Color.FromArgb(255, 0xD8, 0xD0, 0xE7);
        (Windows.UI.Color ink, Windows.UI.Color border) = entry.IsBot
            ? (DanmakuColors.AiBlue.Accent, DanmakuColors.AiBlue.Border)
            : (fallbackInk, _context.Brush("LineBrush") is SolidColorBrush line
                ? line.Color
                : Windows.UI.Color.FromArgb(255, 0x5A, 0x41, 0x58));

        var avatar = new Grid
        {
            Width = 18,
            Height = 18,
            CornerRadius = new CornerRadius(9),
            Background = new SolidColorBrush(entry.IsBot
                ? Windows.UI.Color.FromArgb(255, 0x0D, 0x2B, 0x58)
                : Windows.UI.Color.FromArgb(255, 0x5A, 0x41, 0x58)),
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new TextBlock
                {
                    Text = DanmakuChip.InitialOf(entry.Nickname),
                    FontSize = 10,
                    FontWeight = Microsoft.UI.Text.FontWeights.Bold,
                    Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0xFF, 0xF1, 0xE3)),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                },
            },
        };
        if (DanmakuChip.ResolveAvatarSource(Origin(), entry.IsBot, entry.Avatar) is { } avatarSource)
        {
            var img = new Image
            {
                Stretch = Stretch.UniformToFill,
                Visibility = Visibility.Collapsed,
            };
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
            FontSize = 12,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = new SolidColorBrush(entry.Available ? ink : Windows.UI.Color.FromArgb(140, ink.R, ink.G, ink.B)),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };

        var row = new Border
        {
            CornerRadius = CornerRadiusFor(24),
            Padding = new Thickness(5, 3, 8, 3),
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            BorderBrush = new SolidColorBrush(border),
            BorderThickness = new Thickness(0),
            Child = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                VerticalAlignment = VerticalAlignment.Center,
                Children = { avatar, name },
            },
        };
        AutomationProperties.SetName(row, entry.Nickname);
        AutomationProperties.SetHelpText(row, entry.Available ? "Enter 选中" : "这一位现在不能 @");

        DanmakuMention captured = entry;
        row.Tapped += (_, args) =>
        {
            args.Handled = true;
            if (captured.Available)
                InsertMention(captured);
        };
        return row;
    }

    /// <summary>↑↓ 换选中项；不动焦点，只换底色。</summary>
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
            _context.Log.Info($"@ 补全：选中第 {_mentionIndex + 1} 个候选「{_mentionEntries[_mentionIndex].Nickname}」");
            return;
        }
        _mentionIndex = start;
    }

    private void PaintMentionSelection()
    {
        for (int index = 0; index < _mentionRows.Count; index++)
        {
            bool selected = index == _mentionIndex;
            _mentionRows[index].Background = new SolidColorBrush(selected
                ? Windows.UI.Color.FromArgb(60, 0x66, 0x9C, 0xFF)
                : Microsoft.UI.Colors.Transparent);
            _mentionRows[index].BorderThickness = new Thickness(selected ? 1 : 0);
        }
    }

    /// <summary>贴着输入框的实际位置算（输入框会被钉进控制条里挪来挪去，不能写死）。</summary>
    private void PlaceMentionPopup(FrameworkElement content)
    {
        if (_mentionPopup is null)
            return;

        content.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double height = Math.Max(24, content.DesiredSize.Height + 8);
        try
        {
            _mentionPopup.XamlRoot = _root.XamlRoot;
            Point inWindow = _inlineSend.TransformToVisual(null).TransformPoint(new Point(0, 0));
            _mentionPopup.HorizontalOffset = Math.Max(0, inWindow.X);
            _mentionPopup.VerticalOffset = Math.Max(0, inWindow.Y - height - 6);
            _mentionPopup.IsOpen = true;
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException)
        {
            // 还没挂进可视树：这次就不弹了。
            _context.Log.Info($"@ 补全：弹框定位失败（{error.GetType().Name}），本次不弹");
        }
    }

    private void CloseMentionPopup()
    {
        _mentionIndex = -1;
        _mentionEntries.Clear();
        _mentionRows.Clear();
        if (_mentionPopup is { IsOpen: true } popup)
            popup.IsOpen = false;
    }

    /// <summary>
    /// 选中候选：把 <c>@昵称 </c>（带尾部空格）插进输入框，uid 记进待发列表 ——
    /// 站点是同一条规则（<c>assets/danmaku-mentions.js:453-461、586-592</c>），重复 @ 同一个人只记一次。
    /// </summary>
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
        _context.Log.Info($"@ 补全：插入 @{mention.Nickname}（uid {mention.Uid}）· 待发 uid {_pendingMentions.Count} 个");
        CloseMentionPopup();
    }

    /// <summary>
    /// 宿主文案；拿不到（词表里没有这个键）就用中文兜底，别让按钮上出现一个键名。
    /// </summary>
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

        try
        {
            _lifetime.Cancel();
        }
        catch (Exception error) when (error is ObjectDisposedException)
        {
            _ = error;
        }

        if (_mentionDebounce is not null)
        {
            try
            {
                _mentionDebounce.Stop();
                _mentionDebounce.Tick -= OnMentionDebounceElapsed;
            }
            catch (Exception error) when (error is InvalidOperationException or ObjectDisposedException)
            {
                // 调度器已经跟着窗口走了。
            }
            _mentionDebounce = null;
        }

        if (_lockTimer is not null)
        {
            try
            {
                _lockTimer.Stop();
                _lockTimer.Tick -= OnLockTick;
            }
            catch (Exception error) when (error is InvalidOperationException or ObjectDisposedException)
            {
                // 同上。
            }
            _lockTimer = null;
        }

        if (_presenceTimer is not null)
        {
            try
            {
                _presenceTimer.Stop();
                _presenceTimer.Tick -= OnPresenceTick;
            }
            catch (Exception error) when (error is InvalidOperationException or ObjectDisposedException)
            {
                _ = error;
            }
            _presenceTimer = null;
        }

        // 退订禁言中枢：插件重载后旧浮层不能再被幽灵调用。
        IDisposable? muteWatch = _muteWatch;
        _muteWatch = null;
        if (muteWatch is not null)
        {
            try
            {
                muteWatch.Dispose();
            }
            catch (Exception error) when (error is InvalidOperationException or ObjectDisposedException)
            {
                _ = error;
            }
        }

        if (_geometryChangedHandler is not null)
        {
            try
            {
                _context.GeometryChanged -= _geometryChangedHandler;
            }
            catch (Exception error) when (error is InvalidOperationException or ObjectDisposedException)
            {
                _ = error;
            }
            _geometryChangedHandler = null;
        }

        _historyFlyout?.Hide();
        _historyFlyout = null;
        _historyList = null;
        _historyScroll = null;
        _historyStatus = null;
        _historyOpen = false;
        _styleFlyout?.Hide();
        _styleFlyout = null;
        HideNoticePopup();
        _noticeFlyout = null;
        _noticeText = null;
        CloseMentionPopup();

        try
        {
            _board.BubbleTapped -= OnBubbleTapped;
            _board.QuoteRequested -= OnQuoteRequested;
            _actions.AccountChanged -= OnAccountChanged;
        }
        catch (Exception error) when (error is InvalidOperationException)
        {
            _ = error;
        }
        _historyVisuals.Clear();
        _historyRows.Clear();
        _historyQuotes.Clear();

        // 交还命中测试：宿主停用插件后，这块整窗容器不能再吃鼠标。
        _context.SetHitTestVisible(false);
        _board.Root.RenderTransform = null;
        _boardWindow.Children.Clear();
        _root.Children.Clear();
        // 已在开头 Cancel()；保留 CTS 由 GC 回收，避免在途回调读取缓存 token 时触发 ObjectDisposedException。
    }
}
