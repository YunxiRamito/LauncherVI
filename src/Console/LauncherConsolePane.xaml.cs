using System.IO;
using System.Text;
using LauncherVI.Engine;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.ApplicationModel.DataTransfer;
using Windows.UI;
using Color = Windows.UI.Color;
using VirtualKey = Windows.System.VirtualKey;

namespace LauncherVI;

/// <summary>
/// 运行日志的二级界面（与设置面板同级的应用内覆盖页），由标题栏「更多」中的运行日志打开。
/// <para>
/// 这一页只读两个会话：上一次启动（<c>launcherlog_old.txt</c> 的最后一段）和这一次启动
/// （<c>launcher.log</c>），各自只取尾部若干行。以前是把整份 launcher.log 读进控件，
/// 文件长到几 MB 之后点开就是几秒的卡死，所以现在：读盘在后台线程、字节数和行数都有上限、
/// 打开时先显示「正在载入…」再填内容。
/// </para>
/// 关闭只影响视图，永远不会停止它正在观察的任务。
/// </summary>
public sealed partial class LauncherConsolePane : UserControl
{
    private double ClosedOffset => PaneSurface.Width + PaneSurface.Margin.Right;

    /// <summary>
    /// 每个会话最多显示的行数：两个会话合起来 800 行，够看清一次启动的来龙去脉，
    /// 又不至于把 UI 树撑到掉帧。
    /// </summary>
    private const int MaxLinesPerSession = 400;

    /// <summary>
    /// 每个会话最多读的字节数。400 行中文日志大约 40–70 KB，256 KB 是给超长行留的余量；
    /// 这条上限也挡住了「一行几十 KB」的端口输出。
    /// </summary>
    private const int MaxBytesPerSession = 256 * 1024;

    /// <summary>实时追加时每次最多读的字节数：一次预编译可能瞬间刷上千行，读多了解析就卡 UI。</summary>
    private const int MaxBytesPerPump = 64 * 1024;

    /// <summary>正文里已渲染的「本次会话」行。超过上限就从最老的开始丢。</summary>
    private readonly List<string> _currentLines = [];
    private TextBlock? _selectedLine;
    private bool _followTail = true;
    private bool _scrollQueued;
    private double _lastOffset;
    /// <summary>「上次会话」的行。它是历史，不会增长，只在重读时整体替换。</summary>
    private readonly List<string> _previousLines = [];

    /// <summary>打开面板的时刻（Stopwatch 时间戳）。载入完成后写一行耗时进日志，
    /// 验收「点开多久有内容」靠它，而不是靠外部 UIA 轮询的进程启动开销。</summary>
    private long _openTimestamp;

    private DispatcherQueueTimer? _pumpTimer;
    private Storyboard? _activeStoryboard;
    private bool _isOpen;
    private bool _isClosing;
    private bool _loaded;
    private long _currentOffset;
    private int _loadToken;
    private DateTime _previousAt;
    private DateTime _currentAt;
    private bool _previousTruncated;
    private bool _currentTruncated;
    private HintState _hint = HintState.None;
    private bool _reduceMotion;
    private AppearanceMotionEffects _motionEffects = AppearanceMotionEffects.Full;
    private bool _highContrast;
    private SolidColorBrush? _backdropSpeedTint;
    private SolidColorBrush? _paneSpeedTint;
    private int _animationGeneration;
    private Func<string, string> _text = key => key;
    private CancellationTokenSource? _sharing;
    private string _shareStatus = "consoleShareHint";
    private string? _exportedFile;

    private Brush _logTextBrush = new SolidColorBrush(Colors.White);
    private Color _levelInfo;
    private Color _levelWarn;
    private Color _levelError;
    private Color _levelDebug;

    private Control? _returnFocus;
    private readonly LauncherOverlayBlur _overlayBlur;

    /// <summary>正文中央那条提示现在在说什么 —— 换语言 / 换主题时按它重取文案。</summary>
    private enum HintState
    {
        None,
        Loading,
        Empty,
        Cleared,
    }

    internal event EventHandler? AskAiRequested;

    private void AskAiConsoleButton_Click(object sender, RoutedEventArgs e) =>
        AskAiRequested?.Invoke(this, EventArgs.Empty);

    private LauncherJobManager _jobManager = null!;
    private Func<string> _gameDirectory = null!;

    internal void AttachServices(LauncherJobManager jobs, Func<string> gameDirectory)
    {
        _jobManager = jobs;
        _gameDirectory = gameDirectory;
    }

    public LauncherConsolePane()
    {
        InitializeComponent();
        Unloaded += (_, _) => ResetShare();
        _overlayBlur = new LauncherOverlayBlur(HomeBlur, Backdrop, "Console");
        HomeBlur.Unloaded += (_, _) => _overlayBlur.Release();
        RegisterPropertyChangedCallback(VisibilityProperty, (_, _) =>
        {
            if (Visibility == Visibility.Collapsed)
                _overlayBlur.Release();
            else
                ApplySurfaceEffects();
        });
        LevelPicker.DropDownOpened += (_, _) =>
        {
            // 下拉列表在独立的 Popup 中，模板不绑定 ComboBox.CornerRadius。
            if (VisualTreeHelper.GetChildrenCount(LevelPicker) > 0 &&
                VisualTreeHelper.GetChild(LevelPicker, 0) is FrameworkElement root &&
                root.FindName("PopupBorder") is Border border)
                border.CornerRadius = LevelPicker.CornerRadius;
        };
        LevelPicker.SelectedIndex = 0;
        LevelPicker.SelectionChanged += (_, _) =>
        {
            if (_loaded) RebuildBlocks();
        };
        OutputScroller.ViewChanged += (_, _) => TrackReadingPosition();
        OutputScroller.SizeChanged += (_, _) => QueueFollow();
        OutputPanel.SizeChanged += (_, _) => QueueFollow();
        PaneTranslation.X = ClosedOffset;
        SizeChanged += (_, args) =>
        {
            var margin = PaneSurface.Margin;
            PaneSurface.Width = Math.Clamp(args.NewSize.Width - margin.Left - margin.Right, 0, 660);
            if (!_isOpen) PaneTranslation.X = ClosedOffset;
        };
        Loaded += (_, _) =>
        {
            if (_isOpen)
                StartPump();
        };
        Unloaded += (_, _) => StopPump();
    }

    internal event EventHandler? Dismissed;

    /// <summary>
    /// 面板请求一声界面音效（当前只有 "back"）。播放器、音效档位和包查找都只在外壳
    /// （MainWindow.PlayThemeSound）里有一份，这里只报告「用户做了这个手势」，
    /// 免得每个面板自己造一套播放逻辑。
    /// </summary>
    internal event EventHandler<string>? SoundRequested;

    internal bool IsOpen => _isOpen;

    private string Text(string key) => _text(key);

    /// <summary>应用文案与调色板。外壳在初始化与主题切换时调用。</summary>
    internal void ApplyLocalization(LauncherText text)
    {
        _text = text.Get;
        PaneHeading.Text = Text("consoleHeading");
        AskAiConsoleButton.SetLabel(Text("aiAskWhale"), Text("aiAskLogHint"));
        PaneSubtitle.Text = Text("consoleSubtitle");
        ClearButton.Content = Text("consoleClear");
        CopyButton.Content = Text("consoleCopy");
        ExportButton.Content = Text("consoleExport");
        CancelAllButton.Content = Text("moreCancelAll");
        LevelLabel.Text = Text("consoleLevel");
        LevelAll.Content = Text("consoleLevelAll");
        LevelWarning.Content = Text("consoleLevelWarning");
        LevelError.Content = Text("consoleLevelError");
        AutomationProperties.SetLabeledBy(LevelPicker, LevelLabel);
        AutomationProperties.SetName(OutputScroller, PaneHeading.Text);
        AutomationProperties.SetName(ClearButton, Text("consoleClear"));
        AutomationProperties.SetName(CopyButton, Text("consoleCopy"));
        AutomationProperties.SetName(ExportButton, Text("consoleExport"));
        AutomationProperties.SetName(CancelAllButton, Text("moreCancelAll"));
        // 文案换了以后分段头和提示都要重取：已渲染的日志行本身不用重画。
        UpdateShareStatus();
        UpdateSectionHeaders();
        ApplyHint();
    }

    internal void ApplyPalette(Brush surface, Brush line, Brush title, Brush text, Brush muted,
        Brush accent, Brush accentSoft, Brush logSurface, Brush logText,
        Brush? backdrop = null, bool isDark = true, bool highContrast = false)
    {
        // 必须原地改 Color，不能替换 Resources 里的条目：
        // XAML 里的 {StaticResource} 在加载时就把 brush 对象抓走了，
        // 换字典条目只会让它们继续指向最初那个透明 brush，日志正文就看不见了。
        SetBrushColor("ConsoleSurfaceBrush", surface);
        SetBrushColor("ConsoleLineBrush", line);
        SetBrushColor("ConsoleTitleBrush", title);
        SetBrushColor("ConsoleTextBrush", text);
        SetBrushColor("ConsoleMutedBrush", muted);
        SetBrushColor("ConsoleAccentBrush", accent);
        SetBrushColor("ConsoleAccentSoftBrush", accentSoft);
        SetBrushColor("ConsoleLogBrush", highContrast ? logSurface : new SolidColorBrush(isDark
            ? LauncherPalette.WithAlpha(Colors.Black, 38) : LauncherPalette.WithAlpha(Colors.White, 100)));
        SetBrushColor("ConsoleLogTextBrush", logText);
        var surfaceBrush = (Brush)Resources["ConsoleSurfaceBrush"];
        var lineBrush = (Brush)Resources["ConsoleLineBrush"];
        var titleBrush = (Brush)Resources["ConsoleTitleBrush"];
        var textBrush = (Brush)Resources["ConsoleTextBrush"];
        var mutedBrush = (Brush)Resources["ConsoleMutedBrush"];
        var accentBrush = (Brush)Resources["ConsoleAccentBrush"];
        var accentSoftBrush = (Brush)Resources["ConsoleAccentSoftBrush"];
        _logTextBrush = (Brush)Resources["ConsoleLogTextBrush"];

        var logColor = ((SolidColorBrush)_logTextBrush).Color;
        // 级别色从正文色派生，保证任何主题下都能在深色面板上读清。
        _levelInfo = logColor;
        _levelWarn = Color.FromArgb(255, 255, 199, 107);
        _levelError = Color.FromArgb(255, 255, 143, 143);
        _levelDebug = LauncherPalette.Mix(logColor, ((SolidColorBrush)logSurface).Color, 0.35);

        AskAiConsoleButton.ApplyPalette(LauncherDialogTheme.FromBrushes(surface, line, title, text, muted,
            accent, LauncherCornerStyle.RoundedFor(this)), highContrast);
        PaneSurface.BorderBrush = lineBrush;
        Color elevatedColor = ((SolidColorBrush)surfaceBrush).Color;
        Color backdropBase = (backdrop as SolidColorBrush)?.Color ?? elevatedColor;
        Color backdropTint = highContrast
            ? backdropBase
            : isDark
                ? backdropBase
                : LauncherPalette.Mix(elevatedColor, backdropBase, 0.30);
        PaneAcrylic.TintColor = elevatedColor;
        PaneAcrylic.TintOpacity = highContrast ? 1 : isDark ? 0.88 : 0.88;
        PaneAcrylic.TintLuminosityOpacity = highContrast ? 1 : isDark ? 0.90 : 0.95;
        PaneAcrylic.FallbackColor = elevatedColor;
        BackdropAcrylic.TintColor = backdropTint;
        BackdropAcrylic.TintOpacity = highContrast ? 1 : isDark ? 0.48 : 0.50;
        BackdropAcrylic.TintLuminosityOpacity = highContrast ? 1 : isDark ? 0.62 : 0.82;
        BackdropAcrylic.FallbackColor = highContrast
            ? backdropBase
            : LauncherPalette.WithAlpha(LauncherPalette.Mix(backdropTint, elevatedColor, 0.18), isDark ? (byte)214 : (byte)222);
        _highContrast = highContrast;
        ApplySurfaceEffects();
        PaneHeading.Foreground = titleBrush;
        PaneSubtitle.Foreground = mutedBrush;
        HintText.Foreground = mutedBrush;
        PreviousHeader.Foreground = mutedBrush;
        CurrentHeader.Foreground = mutedBrush;
        LevelLabel.Foreground = mutedBrush;
        Brush command = highContrast ? accentSoftBrush : new SolidColorBrush(LauncherControlFill.Rest(isDark));
        Brush stroke = highContrast ? lineBrush : new SolidColorBrush(LauncherControlFill.Stroke(isDark));
        foreach (var button in new Control[] { LevelPicker, CopyButton, ClearButton, CancelAllButton, ExportButton })
        {
            button.Background = command;
            button.BorderBrush = stroke;
            button.Foreground = textBrush;
            button.FocusVisualPrimaryBrush = accentBrush;
            button.FocusVisualSecondaryBrush = accentSoftBrush;
        }
        // 原地换色，保留正在复制的选区和滚动锚点。
        foreach (var body in new[] { PreviousBody, CurrentBody })
            foreach (TextBlock block in body.Children)
                block.Foreground = new SolidColorBrush(LevelColor(block.Text));
    }

    /// <summary>把资源里的 SolidColorBrush 改成目标颜色（保持对象标识不变）。</summary>
    private void SetBrushColor(string key, Brush source)
    {
        if (Resources[key] is SolidColorBrush brush && source is SolidColorBrush incoming)
            brush.Color = incoming.Color;
    }

    internal void SetReduceMotion(bool reduceMotion)
    {
        _reduceMotion = reduceMotion;
        AskAiConsoleButton.SetMotion(_isOpen && !_isClosing && !reduceMotion);
    }

    /// <summary>
    /// 「启动器动态效果」的极速档：把遮罩和日志面板的 AcrylicBrush 换成等效的半透明实色。
    /// 换的是 Background 本身而不是只调 TintOpacity —— 极速档要求这些面上不再有毛玻璃参与合成。
    /// </summary>
    internal void SetMotionEffects(AppearanceMotionEffects effects)
    {
        _motionEffects = effects;
        ApplySurfaceEffects();
    }

    private bool _usesShellBackground;
    internal void SetShellBackgroundEnabled(bool enabled)
    {
        if (_usesShellBackground == enabled) return;
        _usesShellBackground = enabled;
        ApplySurfaceEffects();
    }

    private Brush? _readingSurface;
    internal void SetReadingSurface(Brush? surface)
    {
        _readingSurface = surface;
        ApplySurfaceEffects();
    }

    private void ApplySurfaceEffects()
    {
        // 固定实色遮罩叠在共享高斯模糊之上，透明度动画只作用于遮罩。
        // 极速档 / 高对比度释放模糊层，保留现有实色降级。
        _backdropSpeedTint ??= new SolidColorBrush();
        _backdropSpeedTint.Opacity = _usesShellBackground ? 0 : 1;
        var backdropTint = _highContrast
            ? LauncherPalette.OpaqueSpeedTint(BackdropAcrylic)
            : LauncherPalette.SpeedTint(BackdropAcrylic);
        if (_backdropSpeedTint.Color != backdropTint)
            _backdropSpeedTint.Color = backdropTint;
        // 遮罩层固定实色：防止 alpha 补间时合成层重建导致闪
        Brush backdropWanted = _backdropSpeedTint;
        if (!ReferenceEquals(Backdrop.Background, backdropWanted))
            Backdrop.Background = backdropWanted;

        bool integrated = _readingSurface is not null && !_highContrast && _motionEffects == AppearanceMotionEffects.Full;
        if (integrated)
        {
            _overlayBlur.Release();
            PaneSurface.Background = _readingSurface;
            return;
        }
        _overlayBlur.Update(!_usesShellBackground && _motionEffects == AppearanceMotionEffects.Full && !_highContrast && Visibility == Visibility.Visible,
            BackdropAcrylic.TintColor);

        // 面板层根据动效设置保留亚克力
        if (!_highContrast && _motionEffects == AppearanceMotionEffects.Full)
        {
            if (!ReferenceEquals(PaneSurface.Background, PaneAcrylic))
                PaneSurface.Background = PaneAcrylic;
            return;
        }

        _paneSpeedTint ??= new SolidColorBrush();
        var paneTint = LauncherPalette.OpaqueSpeedTint(PaneAcrylic);
        if (_paneSpeedTint.Color != paneTint)
            _paneSpeedTint.Color = paneTint;
        if (!ReferenceEquals(PaneSurface.Background, _paneSpeedTint))
            PaneSurface.Background = _paneSpeedTint;
    }

    /// <summary>打开日志页；若已打开则只把视图带到前台，不重放动画。</summary>
    internal void Open(Control? returnFocus, bool reduceMotion)
    {
        _returnFocus = returnFocus;
        _reduceMotion = reduceMotion;
        AskAiConsoleButton.SetMotion(!reduceMotion);
        if (_isOpen && !_isClosing)
            return;

        _isClosing = false;
        _isOpen = true;
        ResetReadingPosition();
        _openTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
        _animationGeneration++;
        Visibility = Visibility.Visible;
        RestoreBackdropBrush();
        ApplySurfaceEffects();
        OverlayRoot.Opacity = 1;
        Backdrop.Opacity = 0;
        PaneTranslation.X = ClosedOffset;
        StartPump();
        BeginLoad();
        Animate(opening: true, _animationGeneration);
        if (!OutputScroller.Focus(FocusState.Programmatic))
            LevelPicker.Focus(FocusState.Programmatic);
    }

    /// <summary>
    /// 键盘、手柄和点空白处收起共用同一条退出路径。
    /// 关闭中（<see cref="_isClosing"/>）直接退出 —— 连按 Esc 时音效只响一次，
    /// 不会跟着每次按键叠上一层。
    /// </summary>
    private void RequestBack()
    {
        if (!_isOpen || _isClosing)
            return;
        SoundRequested?.Invoke(this, "back");
        Dismiss();
    }

    internal void Dismiss()
    {
        if (!_isOpen || _isClosing)
            return;
        _isClosing = true;
        AskAiConsoleButton.SetMotion(false);
        _sharing?.Cancel();
        Animate(opening: false, ++_animationGeneration);
    }

    private void Animate(bool opening, int generation)
    {
        _activeStoryboard?.Stop();
        _activeStoryboard = null;
        LogBackdropState(opening ? "打开动画开始" : "返回主界面动画开始", opening, generation);
        if (_reduceMotion)
        {
            OverlayRoot.Opacity = 1;
            Backdrop.Opacity = opening ? 1 : 0;
            PaneTranslation.X = opening ? 0 : ClosedOffset;
            CompleteAnimation(opening, generation);
            return;
        }

        var duration = TimeSpan.FromMilliseconds(opening ? 300 : 220);
        var easing = new CubicEase { EasingMode = opening ? EasingMode.EaseOut : EasingMode.EaseIn };
        var storyboard = new Storyboard();

        var slide = new DoubleAnimation
        {
            From = PaneTranslation.X,
            To = opening ? 0 : ClosedOffset,
            Duration = duration,
            EasingFunction = easing,
        };
        Storyboard.SetTarget(slide, PaneTranslation);
        Storyboard.SetTargetProperty(slide, "X");
        storyboard.Children.Add(slide);

        var fade = new DoubleAnimation
        {
            From = Backdrop.Opacity,
            To = opening ? 1 : 0,
            Duration = duration,
            EasingFunction = easing,
        };
        Storyboard.SetTarget(fade, Backdrop);
        Storyboard.SetTargetProperty(fade, "Opacity");
        storyboard.Children.Add(fade);

        storyboard.Completed += (_, _) => CompleteAnimation(opening, generation);
        _activeStoryboard = storyboard;
        storyboard.Begin();
    }

    private void CompleteAnimation(bool opening, int generation)
    {
        if (generation != _animationGeneration)
            return;

        if (opening)
        {
            PaneTranslation.X = 0;
            OverlayRoot.Opacity = 1;
            Backdrop.Opacity = 1;
            return;
        }

        // 收尾：实色遮罩归零。不摘画刷：AcrylicBrush 摘掉再挂回来，重开瞬间要重新生成合成层，正是那一下闪的来处。
        // 日志面板的 AcrylicBrush 只是被折叠，全程没有参加过 alpha 动画。
        PaneTranslation.X = ClosedOffset;
        Backdrop.Opacity = 0;
        OverlayRoot.Opacity = 1;
        LogBackdropState("返回主界面收尾（折叠）", opening: false, generation);
        _isOpen = false;
        _isClosing = false;
        _activeStoryboard = null;
        Visibility = Visibility.Collapsed;
        // 关闭只是停止观察：计时器要退掉，并释放已渲染的日志行控件，避免后台长期占用内存。
        StopPump();
        ReleaseRenderedContent();
        Dismissed?.Invoke(this, EventArgs.Empty);
        _returnFocus?.Focus(FocusState.Programmatic);
    }

    private void ReleaseRenderedContent()
    {
        PreviousBody.Children.Clear();
        CurrentBody.Children.Clear();
        _selectedLine = null;
        _currentLines.Clear();
        _previousLines.Clear();
        _loaded = false;
    }

    /// <summary>
    /// 返回主界面时背景闪不闪，取决于「谁在做 alpha 动画」。这行日志留下证据：
    /// 遮罩是不是实色、当前不透明度、日志面板的毛玻璃层有没有被动画碰过。
    /// </summary>
    private void LogBackdropState(string stage, bool opening, int generation) =>
        LauncherLog.Write("backdrop",
            $"console {stage}: opening={opening} gen={generation} " +
            $"overlayOpacity={OverlayRoot.Opacity:0.###} scrimOpacity={Backdrop.Opacity:0.###} " +
            $"scrimBrush={LauncherPaneDiagnostics.DescribeBrush(Backdrop.Background)} " +
            $"paneBrush={LauncherPaneDiagnostics.DescribeBrush(PaneSurface.Background)} " +
            $"paneOpacity={PaneSurface.Opacity:0.###}");

    /// <summary>收尾时摘掉了实色遮罩的画刷，重新打开要装回去（颜色由等效实色算好，不重算）。</summary>
    private void RestoreBackdropBrush()
    {
        if (Backdrop.Background is null)
            ApplySurfaceEffects();
    }

    private void StartPump()
    {
        _pumpTimer ??= CreatePumpTimer();
        if (_isOpen && !_pumpTimer.IsRunning)
            _pumpTimer.Start();
    }

    private DispatcherQueueTimer CreatePumpTimer()
    {
        // 700ms 是一个折中：够「近实时」，又不会因为每帧读文件把 UI 线程拖住。
        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(700);
        timer.Tick += (_, _) => Pump();
        return timer;
    }

    private void StopPump() => _pumpTimer?.Stop();

    // ── 读取 ────────────────────────────────────────────────────────────────

    /// <summary>
    /// 开始异步载入。先立刻把「正在载入…」摆出来，再把读盘扔到后台线程 ——
    /// 面板从不可见变可见的这一刻必须在几十毫秒内完成，不能等 IO。
    /// </summary>
    private void BeginLoad()
    {
        _loadToken++;
        _loaded = false;
        _hint = HintState.Loading;
        ResetShare();
        ApplyHint();
        _ = LoadAsync(_loadToken);
    }

    private async Task LoadAsync(int token)
    {
        LauncherLogSessions? sessions = null;
        long offset = 0;
        try
        {
            int lines = MaxLinesPerSession;
            int bytes = MaxBytesPerSession;
            (sessions, offset) = await Task.Run(() =>
            {
                var result = LauncherLog.ReadSessions(lines, bytes);
                return (result, FileLength(LauncherPaths.LogFile));
            });
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            sessions = null;
        }

        if (DispatcherQueue.HasThreadAccess)
            ApplySessions(sessions, token, offset);
        else
            DispatcherQueue.TryEnqueue(() => ApplySessions(sessions, token, offset));
    }

    private void ApplySessions(LauncherLogSessions? sessions, int token, long offset)
    {
        if (token != _loadToken || !_isOpen || _isClosing)
            return;

        _loaded = true;
        _currentOffset = offset;
        if (sessions is null)
        {
            _previousLines.Clear();
            _currentLines.Clear();
            RebuildBlocks();
            return;
        }

        _previousAt = sessions.Previous.At;
        _previousTruncated = sessions.Previous.Truncated;
        _currentAt = sessions.Current.At;
        _currentTruncated = sessions.Current.Truncated;
        _previousLines.Clear();
        _previousLines.AddRange(sessions.Previous.Lines);
        _currentLines.Clear();
        _currentLines.AddRange(sessions.Current.Lines);

        RebuildBlocks();
        UpdateCancelState();

        // 「点开到有内容」的耗时写回日志本身：没有截图能力时，这是性能的唯一硬证据。
        double elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(_openTimestamp).TotalMilliseconds;
        LauncherLog.Write("console",
            $"日志面板载入完成：上次 {_previousLines.Count} 行 / 本次 {_currentLines.Count} 行" +
            $"（每会话上限 {MaxLinesPerSession} 行 · {MaxBytesPerSession / 1024} KB），耗时 {elapsed:0.0} ms");
    }

    private static long FileLength(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? info.Length : 0;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    // ── 渲染 ────────────────────────────────────────────────────────────────

    private void RebuildBlocks()
    {
        _selectedLine = null;
        PreviousBody.Children.Clear();
        CurrentBody.Children.Clear();
        foreach (string line in _previousLines)
            if (Shows(LevelOf(line))) PreviousBody.Children.Add(NewLine(line));
        foreach (string line in _currentLines)
            if (Shows(LevelOf(line))) CurrentBody.Children.Add(NewLine(line));
        RefreshOutput();
    }

    private bool Shows(LauncherLogLevel level) => LevelPicker.SelectedIndex switch
    {
        1 => level is LauncherLogLevel.Warn or LauncherLogLevel.Error,
        2 => level == LauncherLogLevel.Error,
        _ => true,
    };

    private void RefreshOutput()
    {
        UpdateShareButtons();
        UpdateSectionHeaders();
        _hint = PreviousBody.Children.Count == 0 && CurrentBody.Children.Count == 0
            ? HintState.Empty : HintState.None;
        ApplyHint();
        QueueFollow();
    }

    /// <summary>一行的级别：新格式读行里的标记，旧行照旧按文本判据兜底。</summary>
    private static LauncherLogLevel LevelOf(string line)
    {
        if (LauncherLog.TryParseLevel(line, out LauncherLogLevel level))
            return level;
        if (line.Contains("[crash:", StringComparison.Ordinal) ||
            line.Contains("] 失败", StringComparison.Ordinal) ||
            line.Contains("失败：", StringComparison.Ordinal))
            return LauncherLogLevel.Error;
        if (line.Contains("[warn", StringComparison.OrdinalIgnoreCase))
            return LauncherLogLevel.Warn;
        return LauncherLogLevel.Info;
    }

    private TextBlock NewLine(string text)
    {
        var block = new TextBlock
        {
            FontFamily = new FontFamily("Cascadia Mono, Consolas, JetBrains Mono, Courier New"),
            FontSize = 12.5,
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true,
            CanBeScrollAnchor = true,
        };
        block.SelectionChanged += LineSelectionChanged;
        ApplyLine(block, text);
        return block;
    }

    private void LineSelectionChanged(object sender, RoutedEventArgs args)
    {
        if (sender is not TextBlock line) return;
        if (!string.IsNullOrEmpty(line.SelectedText))
            _selectedLine = line;
        else if (ReferenceEquals(_selectedLine, line))
        {
            _selectedLine = null;
            QueueFollow();
        }
    }

    private void ApplyLine(TextBlock block, string text)
    {
        block.Text = text;
        block.Foreground = new SolidColorBrush(LevelColor(text));
        // 要求用户动手的那类行（目前只有「导出日志」后的提示）单独放大加粗，
        // 混在一屏 [INFO ] 里也能一眼看到。
        string notice = Text("consoleExportLog");
        bool highlighted = notice.Length > 0 && text.Contains(notice, StringComparison.Ordinal);
        block.FontSize = highlighted ? 14.5 : 12.5;
        block.FontWeight = highlighted
            ? Microsoft.UI.Text.FontWeights.SemiBold
            : Microsoft.UI.Text.FontWeights.Normal;
        block.Margin = highlighted ? new Thickness(0, 6, 0, 6) : new Thickness(0);
    }

    /// <summary>
    /// 行首颜色的唯一依据。
    /// <para>
    /// 新格式是 <c>yyyy-MM-dd HH:mm:ss.fff [LEVEL] [area] message</c>，级别从标记里读；
    /// 没有标记的旧行（历史日志、端口输出）继续按文本判据兜底，观感不变。
    /// </para>
    /// </summary>
    private Color LevelColor(string line) => LevelOf(line) switch
    {
        LauncherLogLevel.Error => _levelError,
        LauncherLogLevel.Warn => _levelWarn,
        _ => line.Contains("[debug", StringComparison.OrdinalIgnoreCase) ? _levelDebug : _levelInfo,
    };

    private void UpdateSectionHeaders()
    {
        PreviousHeader.Visibility = PreviousBody.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        CurrentHeader.Visibility = CurrentBody.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        // 复制和导出包含被筛掉的行，隐藏的分段也需要标题。
        if (_previousLines.Count > 0)
            PreviousHeader.Text = SectionTitle(Text("consoleSessionPrevious"), _previousAt, _previousTruncated);
        if (_currentLines.Count > 0)
            CurrentHeader.Text = SectionTitle(Text("consoleSessionCurrent"), _currentAt, _currentTruncated);
    }

    private string SectionTitle(string name, DateTime at, bool truncated)
    {
        string title = $"{name} · {at:yyyy-MM-dd HH:mm}";
        return truncated ? $"{title} · {Text("consoleTruncated")}" : title;
    }

    private void ApplyHint()
    {
        HintText.Text = _hint switch
        {
            HintState.Loading => Text("consoleLoading"),
            HintState.Empty => Text("consoleNoOutput"),
            HintState.Cleared => Text("consoleCleared"),
            _ => string.Empty,
        };
        HintText.Visibility = _hint == HintState.None ? Visibility.Collapsed : Visibility.Visible;
    }

    private void UpdateCancelState()
    {
        // 取消全部：只在真的有多个任务在跑时出现，平时不占地方。
        CancelAllButton.Visibility = _jobManager.Active().Count > 1
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    // ── 实时追加 ────────────────────────────────────────────────────────────

    /// <summary>
    /// 只追本次会话新写的那一段字节。上限 64 KB / 次：端口输出爆发式刷行时，
    /// 这里读进来的每一行都要建一个 TextBlock，读多了这一帧就卡住了。
    /// </summary>
    private void Pump()
    {
        if (!_isOpen || _isClosing || !_loaded)
            return;
        UpdateCancelState();
        // 选区可能正好跨过下一轮裁剪边界。暂不推进文件偏移，取消选择后补读。
        if (_selectedLine is not null) return;

        try
        {
            var info = new FileInfo(LauncherPaths.LogFile);
            if (!info.Exists)
                return;
            if (info.Length < _currentOffset)
            {
                // 文件被滚动或清空过（变短了），已有的行不再对应当前内容：整页重读。
                BeginLoad();
                return;
            }
            if (info.Length == _currentOffset) return;

            int take = (int)Math.Min(info.Length - _currentOffset, MaxBytesPerPump);
            var buffer = new byte[take];
            using (var stream = new FileStream(LauncherPaths.LogFile, FileMode.Open, FileAccess.Read,
                       FileShare.ReadWrite | FileShare.Delete, 64 * 1024, FileOptions.SequentialScan))
            {
                stream.Seek(_currentOffset, SeekOrigin.Begin);
                int read = 0;
                while (read < take)
                {
                    int chunk = stream.Read(buffer, read, take - read);
                    if (chunk <= 0)
                        break;
                    read += chunk;
                }
                take = read;
            }

            string text = Encoding.UTF8.GetString(buffer, 0, take);
            int lastNewline = text.LastIndexOf('\n');
            if (lastNewline < 0)
                return; // 这一行还没写完，下个周期接着读
            string complete = text[..lastNewline];
            _currentOffset += Encoding.UTF8.GetByteCount(text[..(lastNewline + 1)]);

            int oldCount = _currentLines.Count;
            foreach (string raw in complete.Split('\n'))
            {
                string line = raw.TrimEnd('\r');
                if (line.Length > 0) _currentLines.Add(line);
            }
            if (_currentLines.Count == oldCount) return;

            // 缓存按原始行裁剪，控件只移除已渲染且过期的行。
            int excess = Math.Max(0, _currentLines.Count - MaxLinesPerSession);
            if (excess > 0)
            {
                for (int i = 0; i < Math.Min(oldCount, excess); i++)
                    if (Shows(LevelOf(_currentLines[i]))) CurrentBody.Children.RemoveAt(0);
                _currentLines.RemoveRange(0, excess);
                _currentTruncated = true;
            }
            for (int i = Math.Max(0, oldCount - excess); i < _currentLines.Count; i++)
            {
                string line = _currentLines[i];
                if (Shows(LevelOf(line))) CurrentBody.Children.Add(NewLine(line));
            }
            RefreshOutput();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // 文件正被滚动/占用：下个周期再来。
        }
    }

    private void ResetReadingPosition()
    {
        _lastOffset = 0;
        _followTail = true;
        OutputScroller.VerticalAnchorRatio = 1;
    }

    private void TrackReadingPosition()
    {
        if (!_isOpen || _isClosing || !_loaded) return;
        double offset = OutputScroller.VerticalOffset;
        // 追加会增加可滚动高度，但不代表读者主动往上翻了。
        if (OutputScroller.ScrollableHeight - offset <= 1)
            _followTail = true;
        else if (offset < _lastOffset)
            _followTail = false;
        _lastOffset = offset;
        OutputScroller.VerticalAnchorRatio = _followTail ? 1 : 0;
    }

    private bool CanFollow => _isOpen && !_isClosing && _loaded && _followTail && _selectedLine is null;

    private void QueueFollow()
    {
        if (_scrollQueued || !CanFollow) return;
        _scrollQueued = DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            _scrollQueued = false;
            if (!CanFollow) return;
            OutputScroller.UpdateLayout();
            if (CanFollow && OutputScroller.ScrollableHeight - OutputScroller.VerticalOffset > 1)
                OutputScroller.ChangeView(null, OutputScroller.ScrollableHeight, null, true);
        });
    }

    // ── 交互 ────────────────────────────────────────────────────────────────

    private void CancelAllButton_Click(object sender, RoutedEventArgs args)
    {
        _jobManager.CancelAll();
        UpdateCancelState();
    }

    private void ClearButton_Click(object sender, RoutedEventArgs args)
    {
        // 只清视图，不动日志文件本身：清屏是阅读动作，不该毁掉排查证据。
        if (!_loaded)
        {
            _loadToken++;
            _currentOffset = FileLength(LauncherPaths.LogFile);
            _loaded = true;
        }
        _previousLines.Clear();
        _currentLines.Clear();
        _selectedLine = null;
        PreviousBody.Children.Clear();
        CurrentBody.Children.Clear();
        ResetReadingPosition();
        PreviousHeader.Visibility = Visibility.Collapsed;
        CurrentHeader.Visibility = Visibility.Collapsed;
        _hint = HintState.Cleared;
        ResetShare();
        ApplyHint();
    }

    internal void OnShellPointerPressed(object sender, PointerRoutedEventArgs args)
    {
        if (!_isOpen || _isClosing) return;
        var point = args.GetCurrentPoint(PaneSurface);
        if (!point.Properties.IsLeftButtonPressed ||
            point.Position.X >= 0 && point.Position.X < PaneSurface.ActualWidth &&
            point.Position.Y >= 0 && point.Position.Y < PaneSurface.ActualHeight) return;
        args.Handled = true;
        RequestBack();
    }

    private void Backdrop_Tapped(object sender, TappedRoutedEventArgs args) => RequestBack();

    private void Pane_PreviewKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Handled || _isClosing || LevelPicker.IsDropDownOpen ||
            args.Key is not (VirtualKey.Escape or VirtualKey.GamepadB or VirtualKey.GoBack))
            return;
        args.Handled = true;
        RequestBack();
    }

    private bool CanShare => _isOpen && !_isClosing && _loaded && _sharing is null &&
        (_currentLines.Count != 0 || _previousLines.Count != 0);

    private void UpdateShareButtons() => CopyButton.IsEnabled = ExportButton.IsEnabled = CanShare;

    private void UpdateShareStatus()
    {
        ShareStatus.Text = _exportedFile is null ? Text(_shareStatus) : $"{Text(_shareStatus)} {_exportedFile}";
        UpdateShareButtons();
    }

    private void ResetShare()
    {
        _sharing?.Cancel();
        _sharing = null;
        _shareStatus = "consoleShareHint";
        _exportedFile = null;
        UpdateShareStatus();
    }

    private async void CopyButton_Click(object sender, RoutedEventArgs args) => await ShareAsync(export: false);

    private async void ExportButton_Click(object sender, RoutedEventArgs args) => await ShareAsync(export: true);

    /// <summary>两段会话的缓存都参与分享，不受等级筛选影响。旧操作不得覆盖清屏或重开后的状态。</summary>
    private async Task ShareAsync(bool export)
    {
        if (!CanShare) return;
        using var operation = new CancellationTokenSource();
        _sharing = operation;
        _shareStatus = "consoleSharing";
        _exportedFile = null;
        UpdateShareStatus();
        try
        {
            string transcript = BuildTranscript();
            string gameDirectory = _gameDirectory();
            string dataDirectory = LauncherPaths.DataDir;
            string logDirectory = LauncherPaths.LogDir;
            var token = operation.Token;
            var share = await Task.Run(() => new LauncherLogShare(transcript, dataDirectory, gameDirectory), token);
            token.ThrowIfCancellationRequested();
            if (export)
            {
                string path = await Task.Run(() => share.Export(logDirectory, token), token);
                token.ThrowIfCancellationRequested();
                _shareStatus = "consoleExportLog";
                _exportedFile = Path.GetFileName(path);
                LauncherPaths.RevealInExplorer(path);
                LauncherLog.Write("console", $"{Text(_shareStatus)} {_exportedFile}");
            }
            else
            {
                var package = new DataPackage();
                package.SetText(share.Text);
                bool copied = Clipboard.SetContentWithOptions(package, new ClipboardContentOptions
                {
                    IsAllowedInHistory = false,
                    IsRoamable = false,
                });
                _shareStatus = copied ? "consoleCopied" : "consoleShareFailed";
            }
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException
            or InvalidOperationException or ArgumentException or System.Runtime.InteropServices.COMException)
        {
            if (operation.IsCancellationRequested) return;
            _shareStatus = "consoleShareFailed";
            LauncherLog.Warn("console", $"日志分享失败：{error.GetType().Name}");
        }
        finally
        {
            if (ReferenceEquals(_sharing, operation))
            {
                _sharing = null;
                if (!operation.IsCancellationRequested) UpdateShareStatus();
            }
        }
    }

    /// <summary>日志正文（两段会话全文），复制与导出共用。</summary>
    private string BuildTranscript()
    {
        var builder = new StringBuilder();
        if (_previousLines.Count > 0)
        {
            builder.AppendLine(PreviousHeader.Text);
            foreach (string line in _previousLines)
                builder.AppendLine(line);
            builder.AppendLine();
        }
        if (_currentLines.Count > 0)
        {
            builder.AppendLine(CurrentHeader.Text);
            foreach (string line in _currentLines)
                builder.AppendLine(line);
        }

        return builder.ToString();
    }
}
