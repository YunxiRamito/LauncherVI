using System.Globalization;
using LauncherVI.Engine;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.UI;
using VirtualKey = Windows.System.VirtualKey;

namespace LauncherVI;

/// <summary>
/// 启动按钮右侧的画面参数浮层：从右侧滑出，直接改 <see cref="LaunchParamsSettings"/>。
/// 与设置页「画面参数」是同一份数据，只是把最常调的几项（分辨率 / DLSS / 帧生成倍率 / FPS 上限）
/// 放到主页一键可达，避免为了调一个帧生成档位开三层设置。
/// </summary>
public sealed partial class LaunchParamsFlyoutPane : UserControl
{
    private RepositoryAccess _repos = null!;
    private GameSettingControls _gameControls = null!;
    private readonly GameSettingsSession.Subscription _gameSubscription = new();
    private WindowSettings _access = null!;
    internal void AttachServices(RepositoryAccess repos, WindowSettings access)
    {
        _repos = repos;
        _access = access;
        _gameControls = new(access);
        if (IsLoaded) _gameSubscription.Bind(access.Game, SessionChanged);
    }

    private const double MinPaneWidth = 340;
    private const double DefaultClassicWidth = 420;
    private const double DefaultProfileWidth = 468;
    private double ClosedOffset => PaneSurface.Width + PaneSurface.Margin.Right;

    // 选项集统一来自 LauncherOptionSets：与 Normalize 白名单、adapters.json 契约同源。
    private static readonly (string Key, string Value)[] Resolutions = LauncherOptionSets.Resolutions;
    private static readonly (string Key, string Value)[] DlssModes = LauncherOptionSets.DlssModes;
    private static readonly (string Key, string Value)[] FgTypes = LauncherOptionSets.FgTypes;
    private static readonly (string Key, string Value)[] RayTracingModes = LauncherOptionSets.RayTracingModes;
    private static readonly (string Key, string Value)[] TextureQualityModes = LauncherOptionSets.TextureQualityModes;
    private static readonly (string Key, string Value)[] VSyncModes = LauncherOptionSets.VSyncModes;

    /// <summary>
    /// 帧生成倍率。0 = 关闭，2/3/4 = 多帧生成。
    /// 50 系（Blackwell）原生支持 2 倍以上多帧生成；其它卡可以选，但会给出兼容性提示。
    /// </summary>
    private static readonly (string Key, int Value)[] FramegenModes = LauncherOptionSets.FramegenMultipliers;

    private Storyboard? _activeStoryboard;
    private bool _isOpen;
    private bool _isClosing;
    private bool _reduceMotion;
    private bool _loading = true;
    private AppearanceMotionEffects _motionEffects = AppearanceMotionEffects.Full;
    private bool _highContrast;
    private SolidColorBrush? _backdropSpeedTint;
    private SolidColorBrush? _paneSpeedTint;
    private int _animationGeneration;
    private LauncherText? _text;
    private bool _labelsPending = true;
    private bool _selectorsPending = true;
    private Control? _returnFocus;
    private string? _openFullPage;
    private bool? _openWorkshop;
    internal event Action<bool>? WorkshopRequested;

    private readonly Control[] _focusStops;
    private readonly LauncherOverlayBlur _overlayBlur;

    public LaunchParamsFlyoutPane()
    {
        InitializeComponent();
        Loaded += (_, _) => _gameSubscription.Bind(_access?.Game, SessionChanged);
        Unloaded += (_, _) => _gameSubscription.Clear();
        if (FlyoutMotion)
        {
            LauncherButtonMotion.AttachFade(FlyoutPinNote);
            LauncherButtonMotion.AttachFade(FlyoutPins);
            LauncherButtonMotion.AttachFade(QuickActions);
            LauncherButtonMotion.AttachFade(FlyoutWorkshop);
            LauncherButtonMotion.AttachFade(FlyoutShare);
        }
        _overlayBlur = new LauncherOverlayBlur(HomeBlur, Backdrop, "LaunchParams");
        HomeBlur.Unloaded += (_, _) => _overlayBlur.Release();
        RegisterPropertyChangedCallback(VisibilityProperty, (_, _) =>
        {
            if (Visibility == Visibility.Collapsed)
                _overlayBlur.Release();
            else
                ApplySurfaceEffects();
        });
        SizeChanged += (_, _) => UpdateAdaptivePaneWidth();
        UpdateAdaptivePaneWidth();
        PaneTranslation.X = ClosedOffset;
        _focusStops = [CloseButton, GraphicsTierSlider, GraphicsTierApplyButton, OverrideGameSettingsToggle, PerRepoToggle, ResSelector, DlssSelector, RayTracingSelector,
            TextureQualitySelector, VSyncSelector, FgTypeSelector, FramegenSelector, FpsSlider,
            SeriesSToggle, ApplyButton];
        foreach (Control stop in _focusStops)
            stop.GotFocus += FocusStop_GotFocus;
        FlyoutCategory.DropDownOpened += (_, _) => LauncherCornerStyle.Sweep(FlyoutCategory);
        FlyoutModifiedOnly.SizeChanged += (_, _) => ArrangeFlyoutToolbar(FlyoutProfileNav.ActualWidth);
    }

    internal event EventHandler? Dismissed;
    internal event Action<string>? FullSettingsRequested;
    /// <summary>参数被改动并落盘后触发，外壳据此刷新主页的启动参数摘要。</summary>
    internal event EventHandler? ParamsChanged;

    /// <summary>
    /// 面板请求一声界面音效（当前只有 "back"）。播放器与音效档位只在外壳
    /// （MainWindow.PlayThemeSound）里有一份，这里只说「用户做了返回手势」。
    /// </summary>
    internal event EventHandler<string>? SoundRequested;

    internal bool IsOpen => _isOpen;

    private string Text(string key) => _text?.Get(key) ?? key;

    internal void ApplyLocalization(LauncherText text)
    {
        _text = text;
        _labelsPending = _selectorsPending = true;
        Refresh();
    }

    private void ApplyLabels()
    {
        PaneHeading.Text = Text("paramsFlyoutHeading");
        OverrideGameSettingsLabel.Text = Text("launchParamsOverrideTitle");
        OverrideGameSettingsHint.Text = Text("launchParamsOverrideHint");
        PerRepoLabel.Text = Text("launchParamsPerRepoTitle");
        PerRepoHint.Text = Text("launchParamsPerRepoHint");
        ResLabel.Text = Text("launchParamsResolution");
        DlssLabel.Text = Text("launchParamsDlss");
        RayTracingLabel.Text = Text("launchParamsRayTracing");
        TextureQualityLabel.Text = Text("launchParamsTextureQuality");
        VSyncLabel.Text = Text("launchParamsVSync");
        FgTypeLabel.Text = Text("launchParamsFramegen");
        FramegenLabel.Text = Text("launchParamsFramegenMultiplier");
        FpsLabel.Text = Text("launchParamsFpsLimit");
        SeriesSLabel.Text = Text("launchParamsSeriesSTitle");
        SeriesSHint.Text = Text("launchParamsSeriesSHint");
        ApplyHint.Text = Text("paramsFlyoutApplyHint");
        ApplyButton.Content = Text("paramsFlyoutApply");
        FlyoutFullText.Text = Text("paramsFlyoutFull");
        AutomationProperties.SetName(FlyoutFullButton, FlyoutFullText.Text);
        ToolTipService.SetToolTip(FlyoutFullButton, FlyoutFullText.Text);
        string workshop = Text("workshopSection") + " · " + Text("workshopPresetTab");
        AutomationProperties.SetName(FlyoutWorkshop, workshop);
        ToolTipService.SetToolTip(FlyoutWorkshop, workshop);
        AutomationProperties.SetName(FlyoutShare, Text("workshopPresetShare"));
        ToolTipService.SetToolTip(FlyoutShare, Text("workshopPresetShare"));
        AutomationProperties.SetName(FlyoutCategory, Text("paramsFlyoutCategory"));
        AutomationProperties.SetName(OverrideGameSettingsToggle, Text("launchParamsOverrideTitle"));
        AutomationProperties.SetName(PerRepoToggle, Text("launchParamsPerRepoTitle"));
        AutomationProperties.SetName(CloseButton, Text("close"));
        AutomationProperties.SetName(ApplyButton, Text("paramsFlyoutApply"));
        ApplyGraphicsTierLabels();
    }

    internal void ApplyPalette(Brush surface, Brush line, Brush title, Brush text, Brush muted,
        Brush accent, Brush accentSoft, Brush accentText, Brush backdrop, bool isDark, bool highContrast,
        Brush? accentStrong = null, Brush? onAccentSoft = null)
    {
        // 必须原地改 Color，不能替换 Resources 里的条目：
        // XAML 里的 {StaticResource} 在加载时就把 brush 对象抓走了，
        // 换字典条目只会让它们继续指向最初那个透明 brush，界面就成了「没有文字」。
        SetBrushColor("FpSurfaceBrush", surface);
        SetBrushColor("FpLineBrush", line);
        SetBrushColor("FpTitleBrush", title);
        SetBrushColor("FpTextBrush", text);
        SetBrushColor("FpMutedBrush", muted);
        SetBrushColor("FpAccentBrush", accent);
        SetBrushColor("FpAccentStrongBrush", accentStrong ?? accent);
        SetBrushColor("FpAccentSoftBrush", accentSoft);
        SetBrushColor("FpOnAccentSoftBrush", onAccentSoft ?? text);

        // 滑块 / 开关跟随设置页的强调色。设置页用的是 palette.Accent 派生的
        // DetailAccent 三态 + DetailOnAccent 圆点，这里取同一来源，两处组件颜色才对得上。
        Color accentColor = (accent as SolidColorBrush)?.Color ?? Colors.Transparent;
        Color elevated = (surface as SolidColorBrush)?.Color ?? Colors.Transparent;
        SetBrushColor("FpListBrush", new SolidColorBrush(highContrast ? elevated :
            LauncherControlFill.Rest(isDark)));
        Color backdropColor = (backdrop as SolidColorBrush)?.Color ?? elevated;
        SetBrushColor("FpControlAccent", accent);
        SetBrushColor("FpControlAccentHover", new SolidColorBrush(LauncherPalette.Mix(accentColor, elevated, 0.10)));
        SetBrushColor("FpControlAccentPressed", new SolidColorBrush(LauncherPalette.Mix(accentColor, elevated, 0.20)));
        SetBrushColor("FpControlOnAccent", accentText);

        Color backdropTint = highContrast
            ? backdropColor
            : isDark
                ? backdropColor
                : LauncherPalette.Mix(elevated, backdropColor, 0.30);
        BackdropAcrylic.TintColor = backdropTint;
        BackdropAcrylic.TintOpacity = highContrast ? 1 : isDark ? 0.48 : 0.50;
        BackdropAcrylic.TintLuminosityOpacity = highContrast ? 1 : isDark ? 0.62 : 0.82;
        BackdropAcrylic.FallbackColor = highContrast
            ? backdropColor
            : LauncherPalette.WithAlpha(LauncherPalette.Mix(backdropTint, elevated, 0.18), isDark ? (byte)214 : (byte)222);
        // 遮罩层固定实色：防止 alpha 补间时合成层重建导致闪
        Backdrop.Background = new SolidColorBrush(backdropColor);

        PaneAcrylic.TintColor = elevated;
        PaneAcrylic.TintOpacity = highContrast ? 1 : isDark ? 0.88 : 0.88;
        PaneAcrylic.TintLuminosityOpacity = highContrast ? 1 : isDark ? 0.90 : 0.95;
        PaneAcrylic.FallbackColor = elevated;
        PaneSurface.Background = highContrast ? (Brush)Resources["FpSurfaceBrush"] : PaneAcrylic;
        PaneSurface.BorderBrush = (Brush)Resources["FpLineBrush"];
        PaneHeading.Foreground = (Brush)Resources["FpTitleBrush"];
        CloseButton.Foreground = (Brush)Resources["FpMutedBrush"];
        CloseButton.FocusVisualPrimaryBrush = (Brush)Resources["FpAccentBrush"];
        CloseButton.FocusVisualSecondaryBrush = (Brush)Resources["FpAccentSoftBrush"];
        FpsValue.Foreground = (Brush)Resources["FpTextBrush"];
        DlssHint.Foreground = (Brush)Resources["FpMutedBrush"];
        FgTypeHint.Foreground = (Brush)Resources["FpMutedBrush"];
        FramegenHint.Foreground = (Brush)Resources["FpMutedBrush"];
        ApplyHint.Foreground = (Brush)Resources["FpMutedBrush"];

        // 「完成」按钮：原来是 accentSoft 底 + title 前景，两者在深浅两个主题下都接近同色
        // （暗色是 #4D283F 底 + #1B1620 字，约 1.6:1），文字几乎读不到。改为实心强调色底
        // + 调色板算好的 AccentText 前景，与主页启动按钮同一套配色。
        Color accentTextColor = (accentText as SolidColorBrush)?.Color ?? Colors.White;
        // 悬停/按下的混色幅度：主页 LaunchButton 用的是 6% / 12%（对深色强调色几乎看不出），
        // 这里取 22% / 38%，保证在强调色底上有明确的亮度变化，同时不改变色相。
        Color hoverColor = LauncherPalette.Mix(accentColor, accentTextColor, 0.22);
        Color pressedColor = LauncherPalette.Mix(accentColor, accentTextColor, 0.38);
        ApplyButton.Background = (Brush)Resources["FpAccentBrush"];
        ApplyButton.Foreground = accentText;
        ApplyButton.FocusVisualPrimaryBrush = (Brush)Resources["FpAccentSoftBrush"];
        ApplyButton.FocusVisualSecondaryBrush = (Brush)Resources["FpTitleBrush"];

        // 悬停/按下底色交给自定义模板里的 FpApplyHoverBrush / FpApplyPressedBrush，
        // 由这里的原地改色写入。之所以不用 <Button.Resources> 覆盖 ButtonBackgroundPointerOver：
        // 默认模板的 VisualState 用的是 {ThemeResource ...}，ThemeResource 只查主题字典、
        // 不查控件自己的 Resources，写在控件里完全不生效（主页启动按钮就是这种无效写法）。
        SetBrushColor("FpApplyHoverBrush", new SolidColorBrush(hoverColor));
        SetBrushColor("FpApplyPressedBrush", new SolidColorBrush(pressedColor));

        _highContrast = highContrast;
        ApplySurfaceEffects();
        RefreshPortProfilePalette();
        if (_tierGpu is not null && GraphicsTierCard.Visibility == Visibility.Visible)
            UpdateGraphicsTierPreview((int)Math.Round(GraphicsTierSlider.Value));
    }

    /// <summary>
    /// 「启动器动态效果」的极速档：遮罩和参数面板改用等效半透明实色，不再留下任何
    /// in-app 毛玻璃。高对比度路径本来就强制实色，档位只决定非高对比度时的笔刷。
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
        // 唯一进 alpha 动画的是这层压在合成表面上的遮罩，所以它必须始终是实色 tint；
        // 面板自己的 AcrylicBrush 只在「完整/极速」之间换引用，永远不参与 opacity 动画。
        // 高对比度同样要落成实色（不透明），否则毛玻璃会重新进入 opacity 动画的路径。
        _backdropSpeedTint ??= new SolidColorBrush();
        _backdropSpeedTint.Opacity = _usesShellBackground ? 0 : 1;
        var backdropTint = _highContrast
            ? LauncherPalette.OpaqueSpeedTint(BackdropAcrylic)
            : LauncherPalette.SpeedTint(BackdropAcrylic);
        if (_backdropSpeedTint.Color != backdropTint)
            _backdropSpeedTint.Color = backdropTint;
        // 遮罩层固定实色：防止 alpha 补间时合成层重建导致闪；面板层根据动效决定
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

        if (_highContrast)
            return;

        // 面板层根据动效设置保留亚克力
        if (_motionEffects == AppearanceMotionEffects.Full)
        {
            if (!ReferenceEquals(PaneSurface.Background, PaneAcrylic))
                PaneSurface.Background = PaneAcrylic;
            return;
        }

        _paneSpeedTint ??= new SolidColorBrush();
        var paneTint = LauncherPalette.SpeedTint(PaneAcrylic);
        if (_paneSpeedTint.Color != paneTint)
            _paneSpeedTint.Color = paneTint;
        if (!ReferenceEquals(PaneSurface.Background, _paneSpeedTint))
            PaneSurface.Background = _paneSpeedTint;
    }

    /// <summary>把资源里的 SolidColorBrush 改成目标颜色（保持对象标识不变）。</summary>
    private void SetBrushColor(string key, Brush source)
    {
        if (Resources[key] is SolidColorBrush brush && source is SolidColorBrush incoming)
            brush.Color = incoming.Color;
    }

    internal void SetReduceMotion(bool reduceMotion) => _reduceMotion = reduceMotion;

    internal void Open(Control? returnFocus, bool reduceMotion, string? pageId = null)
    {
        _openFullPage = null;
        _openWorkshop = null;
        _returnFocus = returnFocus;
        _reduceMotion = reduceMotion;
        if (_isOpen && !_isClosing)
        {
            Refresh(pageId);
            return;
        }

        _isClosing = false;
        _isOpen = true;
        _animationGeneration++;
        Refresh(pageId);
        Visibility = Visibility.Visible;
        RestoreBackdropBrush();
        ApplySurfaceEffects();
        OverlayRoot.Opacity = 1;
        Backdrop.Opacity = 0;
        PaneTranslation.X = ClosedOffset;
        Animate(opening: true, _animationGeneration);
        DeferFocus(_activeFlyoutProfile is not null && FlyoutCategory.Items.Count > 0 ? FlyoutCategory : CloseButton);
    }

    /// <summary>
    /// 用户发起的返回：Esc、关闭按钮、点背板。关闭中（<see cref="_isClosing"/>）直接退出，
    /// 连按 Esc 只响一声。<c>ApplyButton</c> 不走这里 —— 那是确认，不是返回。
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
        _flyoutEditor?.CancelCapture();
        if (_activeFlyoutProfile is not null && IsLoaded && XamlRoot is { } root &&
            FocusManager.GetFocusedElement(root) is TextBox)
            CloseButton.Focus(FocusState.Programmatic);
        _isClosing = true;
        _loading = true;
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

        var duration = TimeSpan.FromMilliseconds(opening ? 260 : 190);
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
            // A catalog refresh may have adjusted the selection during the entrance animation.
            if (!MatchesFlyoutSelection())
                Refresh();
            PaneTranslation.X = 0;
            OverlayRoot.Opacity = 1;
            Backdrop.Opacity = 1;
            return;
        }

        // 收尾：实色遮罩归零。不摘画刷：AcrylicBrush 摘掉再挂回来，重开瞬间要重新生成合成层，正是那一下闪的来处。
        // 参数面板的 AcrylicBrush 只是被折叠，全程没有参加过 alpha 动画。
        PaneTranslation.X = ClosedOffset;
        Backdrop.Opacity = 0;
        OverlayRoot.Opacity = 1;
        LogBackdropState("返回主界面收尾（折叠）", opening: false, generation);
        _isOpen = false;
        _isClosing = false;
        _activeStoryboard = null;
        Visibility = Visibility.Collapsed;
        var page = _openFullPage;
        var workshop = _openWorkshop;
        _openFullPage = null;
        _openWorkshop = null;
        Dismissed?.Invoke(this, EventArgs.Empty);
        if (workshop is bool publish && WorkshopRequested is { } openWorkshop)
            openWorkshop(publish);
        else if (page is not null && FullSettingsRequested is { } openFull)
            openFull(page);
        else
            _returnFocus?.Focus(FocusState.Programmatic);
    }

    /// <summary>
    /// 返回主界面时背景闪不闪，取决于「谁在做 alpha 动画」。这行日志留下证据：
    /// 遮罩是不是实色、当前不透明度、参数面板的毛玻璃层有没有被动画碰过。
    /// </summary>
    private void LogBackdropState(string stage, bool opening, int generation) =>
        LauncherLog.Write("backdrop",
            $"params {stage}: opening={opening} gen={generation} " +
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

    private void FillSelectors()
    {
        _loading = true;
        try
        {
            ResSelector.Items.Clear();
            foreach (var (key, value) in Resolutions)
                ResSelector.Items.Add(new ComboBoxItem { Content = Text(key), Tag = value });
            DlssSelector.Items.Clear();
            foreach (var (key, value) in DlssModes)
                DlssSelector.Items.Add(new ComboBoxItem { Content = Text(key), Tag = value });
            RayTracingSelector.Items.Clear();
            foreach (var (key, value) in RayTracingModes)
                RayTracingSelector.Items.Add(new ComboBoxItem { Content = Text(key), Tag = value });
            TextureQualitySelector.Items.Clear();
            foreach (var (key, value) in TextureQualityModes)
                TextureQualitySelector.Items.Add(new ComboBoxItem { Content = Text(key), Tag = value });
            VSyncSelector.Items.Clear();
            foreach (var (key, value) in VSyncModes)
                VSyncSelector.Items.Add(new ComboBoxItem { Content = Text(key), Tag = value });
            FgTypeSelector.Items.Clear();
            foreach (var (key, value) in FgTypes)
                FgTypeSelector.Items.Add(new ComboBoxItem { Content = Text(key), Tag = value });
            FramegenSelector.Items.Clear();
            foreach (var (key, value) in FramegenModes)
                FramegenSelector.Items.Add(new ComboBoxItem { Content = Text(key), Tag = value });
        }
        finally
        {
            _loading = false;
        }
    }

    private LaunchParameterTarget _parameterTarget;

    /// <summary>从运行时设置回填控件；调用方保证在 UI 线程。</summary>
    internal void Refresh(string? pageId = null)
    {
        // Open always refreshes from the current repository. Hidden panels need no INI or cloud reads.
        if (!_isOpen || _isClosing)
            return;
        if (_labelsPending)
        {
            ApplyLabels();
            _labelsPending = false;
        }
        var settings = _access.Current;
        _parameterTarget = LaunchParameterTarget.Selected(settings);
        string repo = settings.Ui.SelectedRepo;
        if (RefreshPortProfileMode(repo, pageId))
        {
            _loading = false;
            RefreshGraphicsTierCard();
            UpdateAdaptivePaneWidth();
            return;
        }
        if (_selectorsPending)
        {
            FillSelectors();
            _selectorsPending = false;
        }
        UpdateAdaptivePaneWidth();
        PaneHeading.Text = Text("paramsFlyoutHeading");
        ApplyHint.Text = Text("paramsFlyoutApplyHint");
        var p = settings.EffectiveParamsFor(repo);
        _loading = true;
        try
        {
            OverrideGameSettingsToggle.IsOn = p.OverrideGameSettings;
            PerRepoToggle.IsEnabled = LauncherSettings.SupportsRepoParamsOverride(repo);
            PerRepoToggle.IsOn = settings.HasRepoParamsOverride(repo);
            ApplyPresetControlsEnabled(p.OverrideGameSettings);
            SelectByValue(ResSelector, p.Res);
            SelectByValue(DlssSelector, p.Dlss);
            SelectByValue(RayTracingSelector, p.RayTracing);
            SelectByValue(TextureQualitySelector, p.TextureQuality);
            SelectByValue(VSyncSelector, p.VSync);
            SelectByValue(FgTypeSelector, p.FgType);
            FramegenSelector.SelectedIndex = Math.Max(0, Array.FindIndex(FramegenModes, m => m.Value == p.Framegen));
            FpsSlider.Value = Math.Clamp(p.Fps, 30, 1000);
            FpsValue.Text = p.Fps >= 1000 ? Text("launchParamsFpsUnlimited") : p.Fps.ToString(CultureInfo.CurrentCulture);
            SeriesSToggle.IsOn = p.SeriesS;
        }
        finally
        {
            _loading = false;
        }
        UpdateAdvisoryHints();
        RefreshGraphicsTierCard();
    }

    private static void SelectByValue(ComboBox combo, string value)
    {
        for (int i = 0; i < combo.Items.Count; i++)
        {
            if (combo.Items[i] is ComboBoxItem item && string.Equals(item.Tag as string, value, StringComparison.Ordinal))
            {
                combo.SelectedIndex = i;
                return;
            }
        }
        combo.SelectedIndex = 0;
    }

    private void UpdateAdvisoryHints()
    {
        string? dlss = (DlssSelector.SelectedItem as ComboBoxItem)?.Tag as string;
        string? dlssKey = LauncherGpuInventory.DlssAdvisoryKey(dlss);
        bool dlssEnabled = !string.IsNullOrEmpty(dlss) && !string.Equals(dlss, "off", StringComparison.OrdinalIgnoreCase);
        string dlssText = LauncherLaunch.CombineAdvisoryWithExtraReadiness(_access.Current, _repos.Current, dlssKey, "dlss", dlssEnabled, Text);
        DlssHint.Text = dlssText;
        DlssHint.Visibility = dlssText.Length == 0 ? Visibility.Collapsed : Visibility.Visible;

        string? fgType = (FgTypeSelector.SelectedItem as ComboBoxItem)?.Tag as string;
        string? fgKey = LauncherGpuInventory.FgTypeAdvisoryKey(fgType);
        string? fgExtraId = LauncherLaunch.ExtraIdForFramegenType(fgType);
        string fgText = LauncherLaunch.CombineAdvisoryWithExtraReadiness(_access.Current, _repos.Current, fgKey, fgExtraId ?? string.Empty, fgExtraId is not null, Text);
        FgTypeHint.Text = fgText;
        FgTypeHint.Visibility = fgText.Length == 0 ? Visibility.Collapsed : Visibility.Visible;

        UpdateFramegenHint();
    }

    /// <summary>
    /// 50 系（Blackwell）原生支持 2 倍以上多帧生成，其它卡选择多倍率时会提示可能不生效。
    /// 检测不到显卡时按「未知」处理，不阻塞用户选择。
    /// </summary>
    private void UpdateFramegenHint()
    {
        int multiplier = GetFramegenMultiplier();
        if (multiplier <= 0)
        {
            string? fgType = (FgTypeSelector.SelectedItem as ComboBoxItem)?.Tag as string;
            bool explicitBackend = !string.IsNullOrEmpty(fgType)
                && !string.Equals(fgType, "auto", StringComparison.OrdinalIgnoreCase);
            FramegenHint.Text = Text(explicitBackend
                ? "launchParamsFgMultiplierNeededHint"
                : "launchParamsFgMultiplierOffHint");
            return;
        }

        bool supportsMulti = LauncherGpuVendors.HasBlackwell;
        FramegenHint.Text = supportsMulti
            ? string.Format(CultureInfo.CurrentCulture, Text("launchParamsFgMultiplierOkFormat"), multiplier)
            : string.Format(CultureInfo.CurrentCulture, Text("launchParamsFgMultiplierLimitedFormat"), multiplier);
    }

    private int GetFramegenMultiplier() =>
        FramegenSelector.SelectedItem is ComboBoxItem item && item.Tag is int value ? value : 0;

    private void ApplyPresetControlsEnabled(bool enabled)
    {
        ResSelector.IsEnabled = enabled;
        DlssSelector.IsEnabled = enabled;
        RayTracingSelector.IsEnabled = enabled;
        TextureQualitySelector.IsEnabled = enabled;
        VSyncSelector.IsEnabled = enabled;
        FgTypeSelector.IsEnabled = enabled;
        FramegenSelector.IsEnabled = enabled;
        FpsSlider.IsEnabled = enabled;
        SeriesSToggle.IsEnabled = enabled;
    }

    private void OverrideGameSettings_Toggled(object sender, RoutedEventArgs args)
    {
        if (_loading)
            return;
        SoundRequested?.Invoke(this, "toggle");
        ApplyPresetControlsEnabled(OverrideGameSettingsToggle.IsOn);
        bool enabled = OverrideGameSettingsToggle.IsOn;
        CommitIfReady(p => p.OverrideGameSettings = enabled);
    }

    private void PerRepo_Toggled(object sender, RoutedEventArgs args)
    {
        if (!CanEditClassicParams())
            return;
        SoundRequested?.Invoke(this, "toggle");
        bool saved = _access.Profiles.SetOverride(_parameterTarget.Repo, PerRepoToggle.IsOn);
        Refresh();
        ReportParameterSave(saved);
    }

    private void Res_Changed(object sender, SelectionChangedEventArgs args) =>
        CommitSelection(ResSelector, (p, value) => p.Res = value);
    private void Dlss_Changed(object sender, SelectionChangedEventArgs args)
    {
        if (_loading)
            return;
        UpdateAdvisoryHints();
        CommitSelection(DlssSelector, (p, value) => p.Dlss = value);
    }
    private void RayTracing_Changed(object sender, SelectionChangedEventArgs args) =>
        CommitSelection(RayTracingSelector, (p, value) => p.RayTracing = value);
    private void TextureQuality_Changed(object sender, SelectionChangedEventArgs args) =>
        CommitSelection(TextureQualitySelector, (p, value) => p.TextureQuality = value);
    private void VSync_Changed(object sender, SelectionChangedEventArgs args) =>
        CommitSelection(VSyncSelector, (p, value) => p.VSync = value);
    private void FgType_Changed(object sender, SelectionChangedEventArgs args)
    {
        if (_loading)
            return;
        UpdateAdvisoryHints();
        CommitSelection(FgTypeSelector, (p, value) => p.FgType = value);
    }

    private void Framegen_Changed(object sender, SelectionChangedEventArgs args)
    {
        if (_loading)
            return;
        UpdateFramegenHint();
        int multiplier = GetFramegenMultiplier();
        CommitIfReady(p =>
        {
            p.Framegen = multiplier;
            p.FramegenReady = multiplier > 0;
        });
    }

    private void Fps_ValueChanged(object sender, RangeBaseValueChangedEventArgs args)
    {
        if (_loading)
            return;
        int fps = (int)Math.Round(args.NewValue / 10) * 10;
        FpsValue.Text = fps >= 1000 ? Text("launchParamsFpsUnlimited") : fps.ToString(CultureInfo.CurrentCulture);
        CommitIfReady(p => p.Fps = fps);
    }

    private void SeriesS_Toggled(object sender, RoutedEventArgs args)
    {
        if (_loading) return;
        bool enabled = SeriesSToggle.IsOn;
        CommitIfReady(p => p.SeriesS = enabled);
    }

    private void CommitSelection(ComboBox selector, Action<LaunchParamsSettings, string> edit)
    {
        if (!_loading && selector.SelectedItem is ComboBoxItem { Tag: string value })
            CommitIfReady(p => edit(p, value));
    }

    private bool CanEditClassicParams()
    {
        if (_loading || _activeFlyoutProfile is not null)
            return false;
        if (MatchesFlyoutSelection())
            return true;
        Refresh();
        return false;
    }

    private void CommitIfReady(Action<LaunchParamsSettings> edit)
    {
        if (!CanEditClassicParams()) return;
        bool saved = _access.Profiles.EditParameters(_parameterTarget, p => { edit(p); return true; });
        if (!saved) Refresh();
        else RefreshGraphicsTierCard();
        ReportParameterSave(saved);
    }

    private void ReportParameterSave(bool saved)
    {
        ApplyHint.Text = saved ? Text("paramsFlyoutApplyHint")
            : string.Format(CultureInfo.CurrentCulture, Text("portProfileSaveFailedFormat"), "settings.json");
        if (saved) ParamsChanged?.Invoke(this, EventArgs.Empty);
    }

    private void ConfirmFlyout()
    {
        if (ApplyButton.IsEnabled)
            Dismiss();
    }

    private void ApplyButton_Click(object sender, RoutedEventArgs args) => ConfirmFlyout();

    private void FlyoutWorkshop_Click(object sender, RoutedEventArgs args)
    {
        if (!_isOpen || _isClosing || _activeFlyoutProfile is null || !ApplyButton.IsEnabled) return;
        _openWorkshop = ReferenceEquals(sender, FlyoutShare);
        SoundRequested?.Invoke(this, "selected");
        Dismiss();
    }

    private void FlyoutFull_Click(object sender, RoutedEventArgs args)
    {
        if (!_isOpen || _isClosing || _activeFlyoutProfile is null || !ApplyButton.IsEnabled)
            return;
        _openFullPage = _activeFlyoutPageId;
        SoundRequested?.Invoke(this, "selected");
        Dismiss();
    }

    private void ApplyButton_KeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key is VirtualKey.Enter or VirtualKey.GamepadA or VirtualKey.Space)
        {
            args.Handled = true;
            ConfirmFlyout();
        }
    }

    private void CloseButton_Click(object sender, RoutedEventArgs args) => RequestBack();

    private void CloseButton_KeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key is VirtualKey.Enter or VirtualKey.GamepadA or VirtualKey.Space)
        {
            args.Handled = true;
            RequestBack();
        }
    }

    private void Backdrop_Tapped(object sender, TappedRoutedEventArgs args) => RequestBack();

    private void Pane_PreviewKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (_isClosing || args.Handled || _flyoutEditor?.TryHandleCaptureKeyDown(args) == true)
            return;
        if (FlyoutCategory.IsDropDownOpen || _flyoutBindings.Any(e =>
                e.InputControl is ComboBox { IsDropDownOpen: true } || e.Aspect is { IsDropDownOpen: true }))
            return;
        if (args.Key is VirtualKey.Escape or VirtualKey.GamepadB or VirtualKey.GoBack)
        {
            args.Handled = true;
            RequestBack();
            return;
        }

        if (args.Key == VirtualKey.Tab)
        {
            args.Handled = true;
            bool backwards = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift)
                .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
            MoveFocusStop(backwards ? -1 : 1);
        }
    }

    private void MoveFocusStop(int delta)
    {
        Control[] stops = _activeFlyoutProfile is not null ? BuildProfileFocusStops() : _focusStops;
        // NumberBox gives focus to an inner TextBox. Continue from its owning row.
        DependencyObject? focused = XamlRoot is { } root ? FocusManager.GetFocusedElement(root) as DependencyObject : null;
        int index = -1;
        while (focused is not null && !ReferenceEquals(focused, this))
        {
            if (focused is Control control && (index = Array.IndexOf(stops, control)) >= 0) break;
            focused = VisualTreeHelper.GetParent(focused);
        }
        int start = index < 0 ? (delta > 0 ? -1 : stops.Length) : index;
        for (int step = 0; step < stops.Length; step++)
        {
            index = (start + delta * (step + 1) + stops.Length * 2) % stops.Length;
            Control candidate = stops[index];
            if (GraphicsTierCard.Visibility != Visibility.Visible &&
                (candidate == GraphicsTierSlider || candidate == GraphicsTierApplyButton)) continue;
            if (candidate.Visibility == Visibility.Visible && candidate.IsEnabled && candidate.IsTabStop)
            {
                DeferFocus(candidate);
                return;
            }
        }
    }

    private void FocusStop_GotFocus(object sender, RoutedEventArgs args)
    {
        if (sender is Control control && !_reduceMotion)
            control.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = true });
    }

    private void UpdateAdaptivePaneWidth()
    {
        double hostWidth = ActualWidth;
        bool isProfile = _activeFlyoutProfile is not null;
        double target;
        if (hostWidth <= 0)
        {
            target = isProfile ? DefaultProfileWidth : DefaultClassicWidth;
        }
        else
        {
            var margin = PaneSurface.Margin;
            double available = Math.Max(0, hostWidth - margin.Left - margin.Right);
            double maxAllowed = Math.Min(available, Math.Max(MinPaneWidth, hostWidth - 56));
            double preferred = isProfile
                ? Math.Clamp(hostWidth * 0.46, 420, DefaultProfileWidth)
                : Math.Clamp(hostWidth * 0.35, 390, 460);
            target = Math.Min(preferred, maxAllowed);
        }

        if (PaneSurface.Width == Math.Floor(target))
            return;
        PaneSurface.Width = Math.Floor(target);
        if (!_isOpen && !_isClosing)
            PaneTranslation.X = ClosedOffset;
    }

    private void DeferFocus(Control? control, FocusState state = FocusState.Programmatic, int attempts = 2)
    {
        if (control is null)
            return;

        if (!DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                if (Visibility != Visibility.Visible || _isClosing || !control.IsEnabled)
                    return;
                if (control.Focus(state) || attempts <= 1)
                    return;
                DeferFocus(control, state, attempts - 1);
            }))
        {
            control.Focus(state);
        }
    }
}
