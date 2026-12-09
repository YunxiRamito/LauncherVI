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

namespace LauncherV.Danmaku;

/// <summary>
/// WinUI 弹幕浮层外壳：右下角与主页 <c>ControlPanel</c>（378 DIP）右缘对齐的紧凑输入栏 + 上方自适应宽度 WinUI 消息流。
///
/// 交互原则：
/// <list type="bullet">
/// <item>输入栏默认展开、允许发送默认开启，并记住用户的展开/收起偏好；</item>
/// <item>输入栏展开/收起带 Composition 贝塞尔曲线动效，右缘固定；</item>
/// <item>输入栏收起为简洁对称的「弹」按钮时，上方弹幕流<b>保持显示</b>且继续接收实时推送，不中断不重放；</item>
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

    internal const string DockExpandedSettingKey = "dockExpanded";

    // —— 主页 ControlPanel 几何常数（来自 MainWindow.xaml 与 MainWindow.xaml.cs） ——
    private const double CompactBreakpoint = 600;
    private const double DockMarginRight = 22;
    private const double DockMarginBottom = 22;
    private const double CompactDockMarginRight = 14;
    private const double CompactDockMarginBottom = 14;
    private const double ControlPanelWidth = 378;
    private const double ControlPanelHeight = 46 + 8 + 74; // 128 DIP
    private const double DockGap = 8;
    private const double BandGap = 8;
    private const double EdgePadding = 8;
    private const double MinimumBand = 96;

    private static readonly TimeSpan PresenceInterval = TimeSpan.FromSeconds(45);

    private readonly IOverlayContext _context;
    private readonly DanmakuTheme _theme;

    /// <summary>宿主的身份标签工厂（主界面那枚带金属薄膜动效的），没给就退回自绘。</summary>
    private readonly IRankBadgeService? _rankBadges;
    private readonly DanmakuCanvas _board;
    private readonly DanmakuActions _actions;

    private readonly Canvas _root = new();
    private readonly Canvas _boardWindow = new();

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

    /// <summary>历史记录保留原版上拉箭头（Segoe MDL2 / Fluent 的 \uE110）。</summary>
    private readonly FontIcon _historyIcon = new() { Glyph = "\uE110", FontSize = 13 };
    private readonly FontIcon _styleIcon = new() { Glyph = "\uE790", FontSize = 13 };
    private readonly FontIcon _sendIcon = new() { Glyph = "\uE724", FontSize = 13 };
    private readonly FontIcon _collapseIcon = new() { Glyph = "\uE76C", FontSize = 12 };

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
    private DispatcherQueueTimer? _lockTimer;
    private DispatcherQueueTimer? _presenceTimer;
    private IDisposable? _muteWatch;

    private bool _streamAvailable = true;
    private DanmakuMessage? _replyTarget;
    private bool _initialPreloaded;

    private Flyout? _styleFlyout;
    private string? _selectedColor;
    private List<string>? _selectedRankTags;
    private bool _hasSponsorTag;
    private bool _sponsorTagFollowColor;
    private bool _preferencesLoaded;

    /// <summary>账号弹幕偏好（颜色 + 身份标签）的唯一读写入口，和「设置 → 账号」共用一份数据。</summary>
    private DanmakuPreferenceHub? _preferences;

    /// <summary>样式面板自己注册的重绘回调：偏好一變就把色块 / 勾选改过来，不重建整个弹层。</summary>
    private Action<DanmakuPreferencesResult>? _paintPreferences;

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
    private double _dockWidth = ControlPanelWidth;
    private double _dockHeight = 42;
    private double _collapsedDockWidth = 42;
    private bool _dockExpanded = true;
    private bool _disposed;

    private Flyout? _historyFlyout;
    private ScrollViewer? _historyScroll;
    private StackPanel? _historyList;
    private TextBlock? _historyStatus;
    private Button? _historyRetryButton;
    private bool _historyOpen;
    private readonly List<DanmakuMessage> _historyCache = [];

    private Popup? _mentionPopup;
    private Border? _mentionShell;
    private StackPanel? _mentionList;
    private readonly List<Border> _mentionRows = [];
    private List<DanmakuMention> _mentionEntries = [];
    private int _mentionIndex = -1;
    private readonly List<(int Uid, string Nickname)> _pendingMentions = [];

    private readonly Dictionary<string, DanmakuChip.ChipVisual> _historyVisuals = new(StringComparer.Ordinal);
    private readonly Dictionary<string, FrameworkElement> _historyRows = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (string Nickname, string Text)> _historyQuotes = new(StringComparer.Ordinal);

    internal DanmakuOverlay(IOverlayContext context, DanmakuTheme theme, DanmakuCanvas board,
        DanmakuActions actions, IRankBadgeService? rankBadges = null)
    {
        _context = context;
        _theme = theme;
        _rankBadges = rankBadges;
        _board = board;
        _actions = actions;
        _cancel = _lifetime.Token;
        _dispatcher = DispatcherQueue.GetForCurrentThread();

        _width = Math.Max(0, context.Width);
        _height = Math.Max(0, context.Height);
        _dockExpanded = context.Settings.GetFlag(DockExpandedSettingKey, true);

        _root.Width = _width;
        _root.Height = _height;
        _root.Children.Add(_boardWindow);
        _boardWindow.Children.Add(_board.Root);

        _theme.Attach(_root);
        _themeChangedHandler = (_, _) => ApplyTheme();
        _theme.Changed += _themeChangedHandler;

        _board.BubbleTapped += OnBubbleTapped;
        _board.QuoteRequested += OnQuoteRequested;
        _actions.AccountChanged += OnAccountChanged;

        _preferences = new DanmakuPreferenceHub(_actions, context.Log);
        _preferences.Changed += OnPreferencesChanged;

        BuildDock();
        _root.Children.Add(_dock);

        _muteWatch = DanmakuMuteHub.Observe(OnMuteChanged);

        _geometryChangedHandler = (_, args) => OnGeometryChanged(args.Width, args.Height);
        context.GeometryChanged += _geometryChangedHandler;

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

    /// <summary>展开 / 收起输入栏（带 Composition 贝塞尔曲线动效；绝不隐藏、暂停或重放上方弹幕流）。</summary>
    internal void SetDockExpanded(bool expanded, bool persist = true, bool playSound = false, bool moveFocus = false)
    {
        if (_disposed || _dockExpanded == expanded)
            return;

        _dockExpanded = expanded;
        if (playSound)
            _context.PlaySound(expanded ? "selected" : "back");
        if (persist)
        {
            _context.Settings.SetFlag(DockExpandedSettingKey, expanded);
            _context.Settings.Save();
        }

        if (!expanded)
        {
            ClearReplyTarget(relayout: false);
            CloseMentionPopup();
            HideNoticePopup();
            _styleFlyout?.Hide();
        }

        bool animate = _context.Settings.GetFlag(DanmakuCanvas.EffectsSettingKey, true) && _dock.IsLoaded;
        if (!animate)
        {
            CancelDockAnimation();
            ApplyDockVisualState(expanded);
            RefreshSendAvailability();
            LayoutEverything();
            if (moveFocus)
                FocusDockAfterTransition(expanded);
            _context.Log.Info(expanded ? "弹幕输入栏已展开" : "弹幕输入栏已收起（弹幕保持显示）");
            return;
        }

        if (expanded)
        {
            AnimateDockExpand();
            if (moveFocus)
                FocusDockAfterTransition(expanded: true);
        }
        else
        {
            AnimateDockCollapse(refocusToggle: moveFocus);
        }

        _context.Log.Info(expanded ? "弹幕输入栏展开（贝塞尔动效）" : "弹幕输入栏收起（贝塞尔动效，弹幕保持显示）");
    }

    private void FocusDockAfterTransition(bool expanded)
    {
        TryPostToUi(() =>
        {
            if (_disposed || _dockExpanded != expanded)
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
        RefreshSendAvailability();
        ApplyTheme();
        LayoutEverything();
    }

    // —— Composition 贝塞尔展开 / 收起动效 ——

    private void CancelDockAnimation()
    {
        _dockAnimGen++;
        try
        {
            Visual dockVisual = ElementCompositionPreview.GetElementVisual(_dock);
            dockVisual.Clip = null;
            dockVisual.StopAnimation("Opacity");
            foreach (FrameworkElement child in DockInnerElements())
                ResetChildVisual(child);
            ResetChildVisual(_toggleButton);
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException)
        {
            _ = error;
        }
    }

    private FrameworkElement[] DockInnerElements() =>
        [_historyButton, _styleButton, _inlineSend, _sendButton];

    private static void ResetChildVisual(FrameworkElement element)
    {
        try
        {
            ElementCompositionPreview.SetIsTranslationEnabled(element, true);
            Visual visual = ElementCompositionPreview.GetElementVisual(element);
            visual.StopAnimation("Translation.X");
            visual.StopAnimation("Opacity");
            visual.Properties.InsertVector3("Translation", Vector3.Zero);
            visual.Opacity = 1f;
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException)
        {
            _ = error;
        }
    }

    private double MeasureCollapsedDockWidth()
    {
        string bubbleText = Text("pluginsDanmakuBubble", "弹");
        var probe = new TextBlock
        {
            Text = bubbleText,
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
        };
        probe.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        // 按钮最小 32×32（单字对称），文字更宽时左右各加 9px 内边距，再加外框 8px 内边距与 2px 边框。
        double buttonWidth = Math.Max(32, Math.Ceiling(probe.DesiredSize.Width) + 18);
        return Math.Max(42, buttonWidth + 10);
    }

    /// <summary>从右下角「弹」按钮向左平滑展开成完整控制条（右缘严格锁定）。</summary>
    private void AnimateDockExpand()
    {
        CancelDockAnimation();
        int gen = _dockAnimGen;

        double startWidth = Math.Max(42, _collapsedDockWidth);
        ApplyDockVisualState(expanded: true);
        RefreshSendAvailability();
        LayoutEverything();

        double endWidth = Math.Max(startWidth + 20, _dockWidth);
        double height = Math.Max(36, _dockHeight);

        try
        {
            Visual dockVisual = ElementCompositionPreview.GetElementVisual(_dock);
            Compositor compositor = dockVisual.Compositor;

            // Fluent 减速贝塞尔：起步迅捷、落位柔和。
            CubicBezierEasingFunction ease = compositor.CreateCubicBezierEasingFunction(
                new Vector2(0.10f, 0.90f), new Vector2(0.20f, 1.00f));
            TimeSpan duration = TimeSpan.FromMilliseconds(240);

            float radius = _theme.SquareCorners ? 0f : 10f;
            CompositionRoundedRectangleGeometry geom = compositor.CreateRoundedRectangleGeometry();
            geom.CornerRadius = new Vector2(radius, radius);
            geom.Size = new Vector2((float)startWidth, (float)height);
            geom.Offset = new Vector2((float)(endWidth - startWidth), 0f);
            dockVisual.Clip = compositor.CreateGeometricClip(geom);

            CompositionScopedBatch batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);

            Vector2KeyFrameAnimation sizeAnim = compositor.CreateVector2KeyFrameAnimation();
            sizeAnim.InsertKeyFrame(0f, new Vector2((float)startWidth, (float)height));
            sizeAnim.InsertKeyFrame(1f, new Vector2((float)endWidth, (float)height), ease);
            sizeAnim.Duration = duration;
            geom.StartAnimation("Size", sizeAnim);

            Vector2KeyFrameAnimation offsetAnim = compositor.CreateVector2KeyFrameAnimation();
            offsetAnim.InsertKeyFrame(0f, new Vector2((float)(endWidth - startWidth), 0f));
            offsetAnim.InsertKeyFrame(1f, Vector2.Zero, ease);
            offsetAnim.Duration = duration;
            geom.StartAnimation("Offset", offsetAnim);

            foreach (FrameworkElement child in DockInnerElements())
            {
                ElementCompositionPreview.SetIsTranslationEnabled(child, true);
                Visual cv = ElementCompositionPreview.GetElementVisual(child);
                cv.Properties.InsertVector3("Translation", new Vector3(18f, 0f, 0f));

                ScalarKeyFrameAnimation slide = compositor.CreateScalarKeyFrameAnimation();
                slide.InsertKeyFrame(0f, 18f);
                slide.InsertKeyFrame(1f, 0f, ease);
                slide.Duration = TimeSpan.FromMilliseconds(220);
                cv.StartAnimation("Translation.X", slide);

                ScalarKeyFrameAnimation fade = compositor.CreateScalarKeyFrameAnimation();
                fade.InsertKeyFrame(0f, 0f);
                fade.InsertKeyFrame(1f, 1f, ease);
                fade.Duration = TimeSpan.FromMilliseconds(180);
                cv.StartAnimation("Opacity", fade);
            }

            batch.End();
            batch.Completed += (_, _) =>
            {
                if (_disposed || gen != _dockAnimGen)
                    return;
                try
                {
                    dockVisual.Clip = null;
                    foreach (FrameworkElement child in DockInnerElements())
                        ResetChildVisual(child);
                }
                catch (Exception error) when (error is InvalidOperationException or ArgumentException)
                {
                    _ = error;
                }
            };
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException)
        {
            CancelDockAnimation();
            _ = error;
        }
    }

    /// <summary>从完整控制条向右平滑收拢成对称「弹」按钮（右缘严格锁定，上方弹幕不动）。</summary>
    private void AnimateDockCollapse(bool refocusToggle = false)
    {
        CancelDockAnimation();
        int gen = _dockAnimGen;

        // 若刚刚清掉引用条，先刷新高度使收起动画沿着单行高度平滑收拢。
        LayoutEverything();

        double startWidth = Math.Max(80, _dockWidth);
        double endWidth = MeasureCollapsedDockWidth();
        _collapsedDockWidth = endWidth;
        double height = Math.Max(36, _dockHeight);

        try
        {
            Visual dockVisual = ElementCompositionPreview.GetElementVisual(_dock);
            Compositor compositor = dockVisual.Compositor;

            // Fluent 标准收拢贝塞尔：流畅收束、不拖泥带水。
            CubicBezierEasingFunction ease = compositor.CreateCubicBezierEasingFunction(
                new Vector2(0.40f, 0.00f), new Vector2(0.20f, 1.00f));
            TimeSpan duration = TimeSpan.FromMilliseconds(200);

            float radius = _theme.SquareCorners ? 0f : 10f;
            CompositionRoundedRectangleGeometry geom = compositor.CreateRoundedRectangleGeometry();
            geom.CornerRadius = new Vector2(radius, radius);
            geom.Size = new Vector2((float)startWidth, (float)height);
            geom.Offset = Vector2.Zero;
            dockVisual.Clip = compositor.CreateGeometricClip(geom);

            CompositionScopedBatch batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);

            Vector2KeyFrameAnimation sizeAnim = compositor.CreateVector2KeyFrameAnimation();
            sizeAnim.InsertKeyFrame(0f, new Vector2((float)startWidth, (float)height));
            sizeAnim.InsertKeyFrame(1f, new Vector2((float)endWidth, (float)height), ease);
            sizeAnim.Duration = duration;
            geom.StartAnimation("Size", sizeAnim);

            Vector2KeyFrameAnimation offsetAnim = compositor.CreateVector2KeyFrameAnimation();
            offsetAnim.InsertKeyFrame(0f, Vector2.Zero);
            offsetAnim.InsertKeyFrame(1f, new Vector2((float)(startWidth - endWidth), 0f), ease);
            offsetAnim.Duration = duration;
            geom.StartAnimation("Offset", offsetAnim);

            foreach (FrameworkElement child in DockInnerElements())
            {
                ElementCompositionPreview.SetIsTranslationEnabled(child, true);
                Visual cv = ElementCompositionPreview.GetElementVisual(child);

                ScalarKeyFrameAnimation slide = compositor.CreateScalarKeyFrameAnimation();
                slide.InsertKeyFrame(0f, 0f);
                slide.InsertKeyFrame(1f, 18f, ease);
                slide.Duration = TimeSpan.FromMilliseconds(160);
                cv.StartAnimation("Translation.X", slide);

                ScalarKeyFrameAnimation fade = compositor.CreateScalarKeyFrameAnimation();
                fade.InsertKeyFrame(0f, 1f);
                fade.InsertKeyFrame(1f, 0f);
                fade.Duration = TimeSpan.FromMilliseconds(130);
                cv.StartAnimation("Opacity", fade);
            }

            batch.End();
            batch.Completed += (_, _) =>
            {
                if (_disposed || gen != _dockAnimGen || _dockExpanded)
                    return;
                try
                {
                    dockVisual.Clip = null;
                    foreach (FrameworkElement child in DockInnerElements())
                        ResetChildVisual(child);
                    ApplyDockVisualState(expanded: false);
                    RefreshSendAvailability();
                    LayoutEverything();
                    if (refocusToggle)
                        FocusDockAfterTransition(expanded: false);

                    // 「弹」字轻柔淡入落位，避免收拢最后一帧突兀闪现。
                    Visual toggleVisual = ElementCompositionPreview.GetElementVisual(_toggleButton);
                    ScalarKeyFrameAnimation fadeIn = toggleVisual.Compositor.CreateScalarKeyFrameAnimation();
                    fadeIn.InsertKeyFrame(0f, 0.35f);
                    fadeIn.InsertKeyFrame(1f, 1f);
                    fadeIn.Duration = TimeSpan.FromMilliseconds(100);
                    toggleVisual.StartAnimation("Opacity", fadeIn);
                }
                catch (Exception error) when (error is InvalidOperationException or ArgumentException)
                {
                    _ = error;
                }
            };
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException)
        {
            CancelDockAnimation();
            ApplyDockVisualState(expanded: false);
            RefreshSendAvailability();
            LayoutEverything();
            if (refocusToggle)
                FocusDockAfterTransition(expanded: false);
            _ = error;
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

        _dock.Background = _theme.SurfaceBrush;
        _dock.BorderBrush = _theme.LineBrush;
        _dock.CornerRadius = cardRadius;

        foreach (FontIcon icon in new[] { _historyIcon, _styleIcon, _sendIcon, _collapseIcon })
            icon.FontFamily = iconFont;

        foreach (Button button in new[] { _historyButton, _styleButton, _toggleButton })
        {
            button.CornerRadius = controlRadius;
            button.Foreground = _theme.TextBrush;
            button.FocusVisualPrimaryBrush = _theme.FocusBrush;
            button.FocusVisualSecondaryBrush = _theme.FocusHaloBrush;
            button.Resources["ButtonBackgroundPointerOver"] = _theme.SurfaceHoverBrush;
            button.Resources["ButtonBackgroundPressed"] = _theme.SurfacePressedBrush;
            button.Resources["ButtonForegroundPointerOver"] = _theme.TextBrush;
            button.Resources["ButtonForegroundPressed"] = _theme.TextBrush;
        }

        _inlineSend.CornerRadius = controlRadius;
        _inlineSend.BorderBrush = _theme.LineBrush;
        _inlineSend.Foreground = _theme.TextBrush;
        _inlineSend.PlaceholderForeground = _theme.MutedBrush;
        _inlineSend.Background = new SolidColorBrush(DanmakuTheme.Mix(
            _theme.SurfaceColor, _theme.TextColor, _theme.IsHighContrast ? 0 : (_theme.IsDark ? 0.05 : 0.025)));
        _inlineSend.FocusVisualPrimaryBrush = _theme.FocusBrush;
        _inlineSend.FocusVisualSecondaryBrush = _theme.FocusHaloBrush;

        _sendButton.CornerRadius = controlRadius;
        _sendButton.Background = _theme.AccentBrush;
        _sendButton.BorderBrush = _theme.LaunchBorderBrush;
        _sendButton.BorderThickness = new Thickness(1);
        _sendButton.Foreground = _theme.AccentLabelBrush;
        _sendIcon.Foreground = _theme.AccentLabelBrush;
        _sendButton.FocusVisualPrimaryBrush = _theme.FocusBrush;
        _sendButton.FocusVisualSecondaryBrush = _theme.FocusHaloBrush;
        _sendButton.Resources["ButtonBackgroundPointerOver"] = _theme.LaunchHoverBrush;
        _sendButton.Resources["ButtonBackgroundPressed"] = _theme.LaunchPressedBrush;
        _sendButton.Resources["ButtonBackgroundDisabled"] = _theme.AccentBrush;
        _sendButton.Resources["ButtonBorderBrushPointerOver"] = _theme.LaunchBorderBrush;
        _sendButton.Resources["ButtonBorderBrushPressed"] = _theme.LaunchPressedBrush;
        _sendButton.Resources["ButtonForegroundPointerOver"] = _theme.AccentLabelBrush;
        _sendButton.Resources["ButtonForegroundPressed"] = _theme.AccentLabelBrush;
        _sendButton.Resources["ButtonForegroundDisabled"] = _theme.AccentLabelBrush;

        _quoteBar.Background = _theme.BadgeBrush;
        _quoteBar.BorderBrush = _theme.AccentBrush;
        _quoteBar.CornerRadius = _theme.SquareCorners ? new CornerRadius(0) : new CornerRadius(0, 4, 4, 0);
        _quoteLabel.Foreground = _theme.BadgeLabelBrush;
        _clearQuoteButton.Foreground = _theme.BadgeLabelBrush;
        _clearQuoteButton.CornerRadius = smallRadius;

        if (_mentionShell is not null)
        {
            _mentionShell.Background = _theme.SurfaceBrush;
            _mentionShell.BorderBrush = _theme.LineBrush;
            _mentionShell.CornerRadius = cardRadius;
            PaintMentionSelection();
        }

        if (_historyOpen)
        {
            foreach (DanmakuChip.ChipVisual visual in _historyVisuals.Values)
                visual.ApplyTheme(_theme, 1.0);
        }
        if (_historyRetryButton is not null)
        {
            _historyRetryButton.CornerRadius = smallRadius;
            _historyRetryButton.BorderBrush = _theme.LineBrush;
            _historyRetryButton.Foreground = _theme.AccentStrongBrush;
        }

        _board.ApplyTheme();
    }

    // —— 构建 WinUI 紧凑输入栏 ——

    private void BuildDock()
    {
        string lang = _context.Language;

        _dockRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); // 0 历史（上拉箭头）
        _dockRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); // 1 样式
        _dockRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) }); // 2 输入框
        _dockRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); // 3 发送
        _dockRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); // 4 收起 / 「弹」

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

        _defaultPlaceholder = Text("pluginsDanmakuSendPlaceholder", "发一条弹幕（1–60 字）");
        _shownPlaceholder = _defaultPlaceholder;
        _inlineSend.PlaceholderText = _defaultPlaceholder;
        _inlineSend.MinWidth = 96;
        _inlineSend.MinHeight = 32;
        _inlineSend.Height = 32;
        _inlineSend.FontSize = 12.5;
        _inlineSend.Padding = new Thickness(8, 5, 8, 5);
        _inlineSend.BorderThickness = new Thickness(1);
        _inlineSend.AcceptsReturn = false;
        _inlineSend.VerticalAlignment = VerticalAlignment.Center;
        _inlineSend.HorizontalAlignment = HorizontalAlignment.Stretch;
        AutomationProperties.SetAutomationId(_inlineSend, "DanmakuSendInput");
        AutomationProperties.SetName(_inlineSend, Text("pluginsDanmakuSend", DanmakuLocale.SendLabel(lang)));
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
                        await SendInlineAsync().ConfigureAwait(true);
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

        _toggleButton.BorderThickness = new Thickness(0);
        _toggleButton.Background = new SolidColorBrush(Colors.Transparent);
        _toggleButton.MinHeight = 32;
        _toggleButton.Height = 32;
        _toggleButton.FontSize = 13;
        _toggleButton.FontWeight = FontWeights.SemiBold;
        _toggleButton.HorizontalContentAlignment = HorizontalAlignment.Center;
        _toggleButton.VerticalContentAlignment = VerticalAlignment.Center;
        _toggleButton.UseSystemFocusVisuals = true;
        AutomationProperties.SetAutomationId(_toggleButton, "DanmakuBubbleButton");
        _toggleButton.Click += (_, _) => SetDockExpanded(!_dockExpanded, persist: true, playSound: true, moveFocus: true);
        _toggleButton.ContextFlyout = BuildToggleContextMenu();

        Grid.SetColumn(_historyButton, 0);
        Grid.SetColumn(_styleButton, 1);
        Grid.SetColumn(_inlineSend, 2);
        Grid.SetColumn(_sendButton, 3);
        Grid.SetColumn(_toggleButton, 4);

        _dockRow.Children.Add(_historyButton);
        _dockRow.Children.Add(_styleButton);
        _dockRow.Children.Add(_inlineSend);
        _dockRow.Children.Add(_sendButton);
        _dockRow.Children.Add(_toggleButton);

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
            _mentionDebounce.Interval = TimeSpan.FromMilliseconds(220);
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
        int delta = args.GetCurrentPoint(_dock).Properties.MouseWheelDelta;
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
                SetDockExpanded(false, persist: true, playSound: true, moveFocus: true);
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
        Control[] all = [_historyButton, _styleButton, _inlineSend, _sendButton, _toggleButton];
        var visible = new List<Control>(all.Length);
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
                Icon = new FontIcon { Glyph = _dockExpanded ? "\uE76C" : "\uE76B", FontFamily = _theme.IconFont },
            };
            expandItem.Click += (_, _) => SetDockExpanded(!_dockExpanded, persist: true, playSound: true, moveFocus: true);
            menu.Items.Add(expandItem);

            menu.Items.Add(new MenuFlyoutSeparator());

            var historyItem = new MenuFlyoutItem
            {
                Text = DanmakuLocale.HistoryTitle(lang),
                Icon = new FontIcon { Glyph = "\uE110", FontFamily = _theme.IconFont },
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
        string lang = _context.Language;
        Visibility expandedVis = expanded ? Visibility.Visible : Visibility.Collapsed;
        // 收起时把 ColumnSpacing 归零，消除隐藏列留下的左侧空白，确保「弹」按钮左右严格等宽居中。
        _dockRow.ColumnSpacing = expanded ? 3 : 0;
        _historyButton.Visibility = expandedVis;
        _styleButton.Visibility = expandedVis;
        _inlineSend.Visibility = expandedVis;
        _sendButton.Visibility = expandedVis;
        _quoteBar.Visibility = expanded && _replyTarget is not null ? Visibility.Visible : Visibility.Collapsed;

        if (expanded)
        {
            _toggleButton.Content = _collapseIcon;
            _toggleButton.Width = 28;
            _toggleButton.MinWidth = 28;
            _toggleButton.Padding = new Thickness(0);
            AutomationProperties.SetName(_toggleButton, Text("pluginsDanmakuCollapse", "收起"));
            ToolTipService.SetToolTip(_toggleButton, DanmakuLocale.CollapseDockTooltip(lang));
        }
        else
        {
            string bubbleText = Text("pluginsDanmakuBubble", "弹");
            _toggleButton.Content = bubbleText;
            _toggleButton.Width = double.NaN;
            _toggleButton.MinWidth = 32;
            _toggleButton.Padding = bubbleText.Length <= 1 ? new Thickness(0) : new Thickness(9, 0, 9, 0);
            AutomationProperties.SetName(_toggleButton, bubbleText);
            ToolTipService.SetToolTip(_toggleButton, DanmakuLocale.ExpandDockTooltip(lang));
        }
    }

    // —— 发送可用状态与限制倒计时 ——

    private void RefreshSendAvailability()
    {
        if (_disposed)
            return;

        ExpireLockIfDue();

        bool sendEnabled = _actions?.SendEnabled ?? false;
        string notice = NoticeText(sendEnabled);
        bool locked = _lock != SendLock.None;
        bool allowed = sendEnabled && !locked && !_sending;

        _inlineSend.IsEnabled = allowed;
        _sendButton.IsEnabled = allowed;
        _sendButton.Opacity = allowed ? 1.0 : 0.48;

        string placeholder = notice.Length > 0 ? notice : _defaultPlaceholder;
        if (_shownPlaceholder != placeholder)
        {
            _shownPlaceholder = placeholder;
            _inlineSend.PlaceholderText = placeholder;
        }

        string hint = notice.Length > 0 ? notice : Text("pluginsDanmakuSend", DanmakuLocale.SendLabel(_context.Language));
        AutomationProperties.SetHelpText(_sendButton, hint);
        AutomationProperties.SetHelpText(_inlineSend, hint);
        ToolTipService.SetToolTip(_inlineSend, notice.Length > 0 ? notice : null);
    }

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
            _noticeFlyout.ShowAt(_inlineSend, new FlyoutShowOptions { Placement = FlyoutPlacementMode.Top });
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

    // —— 几何布局（与右下角 ControlPanel 378 DIP 右缘严丝合缝对齐）——

    private void OnGeometryChanged(double width, double height)
    {
        if (_disposed || width <= 0 || height <= 0)
            return;
        if (Math.Abs(width - _width) < 0.5 && Math.Abs(height - _height) < 0.5)
            return;
        CancelDockAnimation();
        ApplyDockVisualState(_dockExpanded);
        _width = width;
        _height = height;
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

        double panelRight = Math.Max(EdgePadding, _width - marginRight);
        double panelTop = Math.Max(EdgePadding, _height - marginBottom - ControlPanelHeight);
        double alignedWidth = _width > 0
            ? Math.Clamp(ControlPanelWidth, 240, Math.Max(240, _width - marginRight - EdgePadding))
            : ControlPanelWidth;

        bool visualExpanded = _inlineSend.Visibility == Visibility.Visible;
        _dock.Width = visualExpanded ? alignedWidth : double.NaN;
        _dock.MaxWidth = alignedWidth;
        _dock.Measure(new Size(alignedWidth, double.PositiveInfinity));
        _dockWidth = visualExpanded ? alignedWidth : Math.Max(42, Math.Ceiling(_dock.DesiredSize.Width));
        _dockHeight = Math.Max(42, Math.Ceiling(_dock.DesiredSize.Height));
        if (!visualExpanded)
            _collapsedDockWidth = _dockWidth;

        double maxLeft = Math.Max(EdgePadding, _width - _dockWidth - EdgePadding);
        double maxTop = Math.Max(EdgePadding, _height - _dockHeight - EdgePadding);
        double dockLeft = Math.Clamp(panelRight - _dockWidth, EdgePadding, maxLeft);
        double dockTop = Math.Clamp(panelTop - DockGap - _dockHeight, EdgePadding, maxTop);

        Canvas.SetLeft(_dock, dockLeft);
        Canvas.SetTop(_dock, dockTop);

        double bandTop = EdgePadding;
        double bandBottom = dockTop - BandGap;
        double bandHeight = bandBottom - bandTop;
        if (bandHeight < MinimumBand)
        {
            bandTop = 0;
            bandHeight = Math.Max(0, _height);
            bandBottom = bandHeight;
        }

        _boardWindow.Clip = new RectangleGeometry
        {
            Rect = new Rect(0, bandTop, Math.Max(0, _width), Math.Max(0, bandHeight)),
        };
        Canvas.SetZIndex(_dock, 10);
        Canvas.SetZIndex(_boardWindow, 0);

        Rect visibleBand = new(EdgePadding, bandTop, Math.Max(0, panelRight - EdgePadding), Math.Max(0, bandHeight));
        _board.UpdateViewport(_width, _height, visibleBand, alignedWidth);

        if (_mentionPopup is { IsOpen: true })
            CloseMentionPopup();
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
                // 上一次右键菜单若被异常打断，这里兜底把滚动恢复回来。
                _historyScroll.IsHitTestVisible = true;
            }
            _historyFlyout.ShowAt(_dock, new FlyoutShowOptions { Placement = FlyoutPlacementMode.TopEdgeAlignedRight });
            if (reload)
                LoadHistoryAsync();
        }
        catch (Exception error)
        {
            _context.Log.Error("打开历史面板失败", error);
        }
    }

    /// <summary>
    /// 历史条目的右键菜单可能被系统轻失焦连带关掉父级浮层（子菜单抢焦点）：动作做完把面板原样放回来。
    /// 不重读网络 —— 缓存里的历史就在手边，重读只会让列表闪一下。
    /// </summary>
    private void RestoreHistoryPanel()
    {
        if (_disposed || _historyFlyout is null)
            return;
        try
        {
            _historyFlyout.ShowAt(_dock, new FlyoutShowOptions { Placement = FlyoutPlacementMode.TopEdgeAlignedRight });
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
        return menu;
    }

    /// <summary>引用回复能不能点：发送关掉了、系统消息、没有编号 —— 这三种都只能禁用。</summary>
    private bool CanQuoteFromHistory(DanmakuMessage message) =>
        _actions?.SendEnabled == true && !message.IsModeration && message.Id.Length > 0;

    private Flyout BuildHistoryFlyout()
    {
        var list = new StackPanel { Spacing = 6 };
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

        var footer = new Grid { ColumnSpacing = 8 };
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(status, 0);
        Grid.SetColumn(retryButton, 1);
        footer.Children.Add(status);
        footer.Children.Add(retryButton);

        var scroll = new ScrollViewer
        {
            Content = list,
            MaxHeight = 448,
            MinWidth = 320,
            MaxWidth = 378,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollMode = ScrollMode.Enabled,
            HorizontalScrollMode = ScrollMode.Disabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };
        var flyout = new Flyout
        {
            Placement = FlyoutPlacementMode.Top,
            Content = new StackPanel { Spacing = 6, Children = { scroll, footer } },
        };
        flyout.Opened += (_, _) => _historyOpen = true;
        flyout.Closed += (_, _) => _historyOpen = false;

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

    private void RenderHistoryMessages(IReadOnlyList<DanmakuMessage> messages)
    {
        if (_historyList is null)
            return;

        _historyList.Children.Clear();
        _historyVisuals.Clear();
        _historyRows.Clear();
        _historyQuotes.Clear();

        Dictionary<string, (string Nickname, string Text)> quotes = BuildHistoryQuotes(messages);
        foreach (var pair in quotes)
            _historyQuotes[pair.Key] = pair.Value;

        DanmakuChip.ChipStyle style = HistoryStyle();
        foreach (DanmakuMessage message in messages)
        {
            string quote = message.ReplyTo.Length > 0
                ? quotes.TryGetValue(message.ReplyTo, out (string Nickname, string Text) origin)
                    ? $"{origin.Nickname}：{origin.Text}"
                    : DanmakuLocale.UnavailableQuote(_context.Language)
                : string.Empty;

            DanmakuChip.ChipVisual visual = DanmakuChip.BuildHistoryItem(message,
                DanmakuColors.Resolve(message), style, quote, OnQuoteFromHistory);
            FrameworkElement item = visual.Root;
            // 右键菜单每一条都给（做不到的项在菜单里画成灰色），右键 / 长按 / 菜单键都能开。
            item.ContextFlyout = BuildHistoryItemContextMenu(message, visual);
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
            if (_historyRows.Remove(messageId, out FrameworkElement? row) && _historyList is not null)
                _historyList.Children.Remove(row);
            _historyVisuals.Remove(messageId);
            _historyQuotes.Remove(messageId);
        });
    }

    internal void OnLiveMessage(DanmakuMessage message)
    {
        if (_disposed || message.Id.Length == 0)
            return;
        TryPostToUi(() =>
        {
            PrependHistoryCache(message);
            if (!_historyOpen || _historyList is null || _historyVisuals.ContainsKey(message.Id))
                return;

            _historyQuotes[message.Id] = (DanmakuChip.DisplayName(message, _context.Language), message.Text);
            string quote = message.ReplyTo.Length > 0
                ? _historyQuotes.TryGetValue(message.ReplyTo, out (string Nickname, string Text) origin)
                    ? $"{origin.Nickname}：{origin.Text}"
                    : DanmakuLocale.UnavailableQuote(_context.Language)
                : string.Empty;

            DanmakuChip.ChipVisual visual = DanmakuChip.BuildHistoryItem(message,
                DanmakuColors.Resolve(message), HistoryStyle(), quote, OnQuoteFromHistory);
            FrameworkElement item = visual.Root;
            item.ContextFlyout = BuildHistoryItemContextMenu(message, visual);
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
        });
    }

    private static bool IsTransientHistoryFailure(string detail) =>
        detail.Contains("503", StringComparison.Ordinal) ||
        detail.Contains("502", StringComparison.Ordinal) ||
        detail.Contains("504", StringComparison.Ordinal) ||
        detail.Contains("500", StringComparison.Ordinal) ||
        detail.Contains("超时", StringComparison.Ordinal) ||
        detail.Contains("连接", StringComparison.Ordinal);

    private async void LoadHistoryAsync()
    {
        if (_disposed || _actions is null)
            return;
        int gen = ++_historyLoadGen;

        if (_historyRetryButton is not null)
            _historyRetryButton.Visibility = Visibility.Collapsed;

        // 若本地已有缓存的历史/实时记录，立即先渲染出来避免空白闪烁，再后台刷新。
        if (_historyCache.Count > 0 && _historyList is not null && _historyList.Children.Count == 0)
            RenderHistoryMessages(_historyCache);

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
                MergeHistoryCache(result.Messages, replaceAll: !result.Partial);
                RenderHistoryMessages(_historyCache);
                _historyStatus.Text = _historyCache.Count == 0
                    ? Text("pluginsDanmakuHistoryEmpty", "还没有历史弹幕。")
                    : Text("pluginsDanmakuHistoryHint", $"最近 {_historyCache.Count} 条（倒序，最多 {DanmakuActions.MaxHistory} 条）");
                _historyScroll?.ChangeView(null, 0, null, disableAnimation: true);
                return;
            }

            // /history 返回 503 时自动回退到 /recent，并保留本地已缓存的历史与实时消息。
            DanmakuHistoryResult recent = await _actions.GetRecentAsync(DanmakuActions.MaxHistory, _cancel).ConfigureAwait(true);
            if (_disposed || gen != _historyLoadGen || !_historyOpen || _historyList is null || _historyStatus is null)
                return;

            if (recent.Ok && recent.Messages.Count > 0)
                MergeHistoryCache(recent.Messages, replaceAll: false);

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

    private Dictionary<string, (string Nickname, string Text)> BuildHistoryQuotes(IReadOnlyList<DanmakuMessage> messages)
    {
        var map = new Dictionary<string, (string Nickname, string Text)>(StringComparer.Ordinal);
        foreach (DanmakuMessage message in messages)
            map[message.Id] = (DanmakuChip.DisplayName(message, _context.Language), message.Text);
        return map;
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
            Origin = Origin(),
            Language = _context.Language,
            HeadFontOverride = Math.Round(0.80 * fontSize, 1),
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

            if (_disposed || !_actions.AccountChannelActive)
                return;

            DanmakuMuteState? mute = await _actions.GetAccountMuteStatusAsync(_cancel).ConfigureAwait(true);
            if (!_disposed && mute is not null)
                ApplyMute(mute);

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
        if (_disposed || _actions is null || !_actions.AccountChannelActive)
            return;
        try
        {
            _ = await _actions.SendPresenceAsync(_cancel).ConfigureAwait(true);

            // 心跳顺带把账号外观拉齐：离线时排队的那一笔先补发，再强制重读一次偏好。
            // 启动器设置页改过颜色 / 标签的话，最多隔一个心跳（45 秒）这里就生效。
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
            _styleFlyout?.Hide();
            _paintPreferences = null;
            _styleLoadGen++;
            _styleSaveGen++;
            // 上一个人的配色不能跟着下一个人的名义发出去：缓存、排队的那一笔一起作废。
            _preferences?.Invalidate("账号切换（登录 / 退出 / 换人）");
            _preferencesQueued = false;
            _preferencesLoaded = false;
            _selectedColor = null;
            _selectedRankTags = null;
            _hasSponsorTag = false;
            _sponsorTagFollowColor = false;
            if (_lock is SendLock.Muted or SendLock.RateLimited)
                ClearLock(string.Empty);
            if (_actions.AccountChannelActive)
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
        _historyFlyout?.Hide();
        SetReplyTarget(message);
    }

    private void SetReplyTarget(DanmakuMessage message)
    {
        if (_disposed || message.IsModeration || string.IsNullOrEmpty(message.Id))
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
            previous?.Hide();

            var flyout = new Flyout
            {
                Placement = FlyoutPlacementMode.Top,
                Content = rootPanel,
            };
            // 面板关掉就把重绘回调摘掉：控件马上就没爹了，别让后台读到的变化往死控件上写。
            flyout.Closed += (_, _) =>
            {
                if (!ReferenceEquals(_styleFlyout, flyout))
                    return;
                _styleFlyout = null;
                _paintPreferences = null;
            };
            _styleFlyout = flyout;
            _styleFlyout.ShowAt(_dock, new FlyoutShowOptions { Placement = FlyoutPlacementMode.TopEdgeAlignedRight });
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
        var combo = new ComboBox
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
            ? prefs.Colors
            : ["default", "mint", "sky", "rose", "lemon"];

        bool showTagPicker = prefs.RankTags.Count > 0;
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

        host.Children.Add(new TextBlock
        {
            Text = DanmakuLocale.PreferenceColorsHeading(_context.Language),
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Foreground = _theme.TextBrush,
        });

        var swatchButtons = new List<(string Name, Button Button)>();
        var tagChecks = new List<(string Key, CheckBox Box)>();
        bool revertingChecks = false;

        void PaintSwatches(string? activeColor)
        {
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
            var active = new HashSet<string>(activeTags ?? prefs.RankTags, StringComparer.Ordinal);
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
                DanmakuPalette palette = DanmakuColors.For(colorName);
                DanmakuTheme.CardAppearance preview = _theme.ResolveCard(palette, 1.0, history: true);
                var dot = new Border
                {
                    Width = 16,
                    Height = 16,
                    CornerRadius = _theme.SquareCorners ? new CornerRadius(0) : new CornerRadius(8),
                    Background = new SolidColorBrush(preview.Stripe ?? _theme.AccentColor),
                    BorderBrush = new SolidColorBrush(preview.Border),
                    BorderThickness = new Thickness(1),
                };
                var btn = new Button
                {
                    Content = dot,
                    Padding = new Thickness(4),
                    MinWidth = 28,
                    MinHeight = 28,
                    CornerRadius = _theme.ControlRadius(),
                    Background = new SolidColorBrush(preview.Background),
                    BorderThickness = new Thickness(string.Equals(colorName, _selectedColor, StringComparison.Ordinal) ? 2 : 1),
                    BorderBrush = string.Equals(colorName, _selectedColor, StringComparison.Ordinal)
                        ? _theme.AccentBrush
                        : _theme.LineBrush,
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

        if (showTagPicker)
        {
            host.Children.Add(new TextBlock
            {
                Text = DanmakuLocale.PreferenceBadgesHeading(_context.Language),
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Foreground = _theme.TextBrush,
            });

            var activeSet = new HashSet<string>(_selectedRankTags ?? prefs.RankTags, StringComparer.Ordinal);
            var tagRow = new StackPanel { Orientation = Orientation.Vertical, Spacing = 2 };

            foreach (string tag in prefs.RankTags)
            {
                var box = new CheckBox
                {
                    Content = DanmakuLocale.RankTagName(_context.Language, tag),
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
                    DanmakuPreferencesSaveResult saved = await SaveSelectionAsync(statusText).ConfigureAwait(true);
                    if (!saved.Ok && !saved.Queued && !_disposed)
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

    private async Task SendInlineAsync()
    {
        if (_actions is null || !_actions.SendEnabled || _sending || _lock != SendLock.None)
            return;
        string text = _inlineSend.Text.Trim();
        if (text.Length == 0)
            return;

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
        if (_dispatcher is null || _mentionDebounce is null)
            return;
        string current = _inlineSend.Text ?? string.Empty;
        int caret = Math.Clamp(_inlineSend.SelectionStart, 0, current.Length);
        if (MentionAnchor(current, caret) < 0)
        {
            CloseMentionPopup();
            return;
        }
        _mentionDebounce.Stop();
        _mentionDebounce.Start();
    }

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

            DanmakuMentionsResult result = await _actions.SearchMentionsAsync(query, _cancel).ConfigureAwait(true);
            if (_disposed || result.Outcome is DanmakuMentionsOutcome.Superseded)
                return;
            if (result.Outcome is not DanmakuMentionsOutcome.Ok)
            {
                CloseMentionPopup();
                return;
            }
            ShowMentionPopup(result.Entries);
        }
        catch (Exception error)
        {
            _context.Log.Error("@ 补全查询失败", error);
        }
    }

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
            Foreground = _theme.MutedBrush,
            Margin = new Thickness(8, 5, 8, 5),
        });
        PlaceMentionPopup(_mentionList);
    }

    private void EnsureMentionPopup()
    {
        if (_mentionPopup is not null)
            return;
        _mentionList = new StackPanel { Spacing = 2, MinWidth = 180, MaxWidth = 280 };
        _mentionShell = new Border
        {
            Background = _theme.SurfaceBrush,
            BorderBrush = _theme.LineBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = _theme.CardRadius(),
            Padding = new Thickness(4),
            Child = _mentionList,
        };
        _mentionPopup = new Popup
        {
            IsLightDismissEnabled = false,
            ShouldConstrainToRootBounds = true,
            Child = _mentionShell,
        };
        AutomationProperties.SetAutomationId(_mentionPopup, "DanmakuMentionPopup");
        AutomationProperties.SetName(_mentionShell, "@ 候选");
    }

    private Border BuildMentionRow(int index)
    {
        DanmakuMention entry = _mentionEntries[index];
        Windows.UI.Color ink = entry.IsBot
            ? DanmakuTheme.ReadableAccent(DanmakuColors.AiBlue.Accent, _theme.SurfaceColor, _theme.TextColor)
            : _theme.TextColor;

        var avatar = new Grid
        {
            Width = 18,
            Height = 18,
            CornerRadius = _theme.SquareCorners ? new CornerRadius(0) : new CornerRadius(9),
            Background = new SolidColorBrush(entry.IsBot
                ? DanmakuColors.AiBlue.Accent
                : _theme.BadgeColor),
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new TextBlock
                {
                    Text = DanmakuChip.InitialOf(entry.Nickname),
                    FontSize = 10,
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
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(entry.Available ? ink : DanmakuTheme.WithAlpha(ink, 130)),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };

        var row = new Border
        {
            CornerRadius = _theme.ControlRadius(),
            Padding = new Thickness(6, 4, 8, 4),
            Background = new SolidColorBrush(Colors.Transparent),
            BorderBrush = _theme.AccentBrush,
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
            return;
        }
        _mentionIndex = start;
    }

    private void PaintMentionSelection()
    {
        for (int index = 0; index < _mentionRows.Count; index++)
        {
            bool selected = index == _mentionIndex;
            _mentionRows[index].Background = selected ? _theme.BadgeBrush : new SolidColorBrush(Colors.Transparent);
            _mentionRows[index].BorderBrush = _theme.AccentBrush;
            _mentionRows[index].BorderThickness = new Thickness(selected ? 1 : 0);
            _mentionRows[index].CornerRadius = _theme.ControlRadius();
        }
    }

    private void PlaceMentionPopup(FrameworkElement content)
    {
        if (_mentionPopup is null)
            return;

        content.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double height = Math.Max(24, content.DesiredSize.Height + 10);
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
            _ = error;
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
        CancelDockAnimation();

        try { _lifetime.Cancel(); }
        catch (Exception error) when (error is ObjectDisposedException) { _ = error; }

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

        _historyFlyout?.Hide();
        _historyFlyout = null;
        _historyList = null;
        _historyScroll = null;
        _historyStatus = null;
        _historyRetryButton = null;
        _historyOpen = false;
        _historyCache.Clear();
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
            if (_preferences is { } preferences)
                preferences.Changed -= OnPreferencesChanged;
            _preferences = null;
        }
        catch (Exception error) when (error is InvalidOperationException) { _ = error; }

        _paintPreferences = null;
        _historyMenuOpen = 0;
        if (_historyScroll is not null)
            _historyScroll.IsHitTestVisible = true;

        _historyVisuals.Clear();
        _historyRows.Clear();
        _historyQuotes.Clear();

        _context.SetHitTestVisible(false);
        _boardWindow.Children.Clear();
        _root.Children.Clear();
    }
}
