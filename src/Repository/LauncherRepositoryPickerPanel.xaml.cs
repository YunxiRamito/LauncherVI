using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;

namespace LauncherVI;

/// <summary>
/// 首页的仓库面板。两层结构：仓库页 → 构建日期页。
/// <para>
/// 键盘是主交互，所以列表用平台的 <see cref="ListView"/>：↑↓ / Home / End / PageUp / PageDown
/// 由它自己处理，Enter / Space 触发 ItemClick，这里只补 → 进入、← / Backspace / Esc 返回。
/// 面板根节点用 handledEventsToo 收键，ListView 吃掉方向键之后这里仍然能看到。
/// </para>
/// </summary>
public sealed partial class LauncherRepositoryPickerPanel : UserControl
{
    private enum Level
    {
        Repositories,
        Versions,
    }

    private readonly List<RepositoryRecord> _repositories = [];
    private IReadOnlyList<RepositoryRecord> _previews = [];
    private readonly List<LauncherRepositoryPickerItem> _items = [];
    private readonly HashSet<string> _brands = new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlySet<string> _recommended = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    /// <summary>这次「有更新、还没点开」的仓库（按目录里的 repo 标识）；点开即移出。</summary>
    private readonly HashSet<string> _unreadRepos = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>记录当前层级下已展开简介/更新日志的条目 key，后台图标刷新 Rebuild 时不收起用户刚看的内容。</summary>
    private readonly HashSet<string> _expandedSummaryKeys = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _expandedNotesKeys = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConditionalWeakTable<DependencyObject, Storyboard> _expandStoryboards = new();
    private readonly ConditionalWeakTable<DependencyObject, Storyboard> _chevronStoryboards = new();
    private LauncherText _text = null!;
    private Level _level = Level.Repositories;
    private string _versionRepo = string.Empty;
    private bool _fetching;
    private Exception? _refreshFailure;
    private bool _cachedListing;
    private bool _installedOnly;
    private bool HasListing => _repositories.Count > 0 || _previews.Count > 0;

    /// <summary>刷新开始前焦点是否停在刷新按钮上：禁用会把它挤走，刷新完再还回去。</summary>
    private bool _refreshHadFocus;
    private bool _rebuilding;
    private bool _closing;
    private bool _committed;
    /// <summary>当前版本是用户从列表里明确点选的；后台目录刷新不能替用户把它清空。</summary>
    private bool _explicitVersion;
    private bool _searchOpen;
    private bool _suppressBrandChange;
    private int _generation;
    private Storyboard? _sheetStoryboard;
    private Storyboard? _sheetHeightStoryboard;
    private Storyboard? _levelStoryboard;
    private Storyboard? _searchStoryboard;
    private Brush _seatBrush = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
    private Brush _mutedBrush = new SolidColorBrush(Microsoft.UI.Colors.Gray);
    /// <summary>行内状态标签与 New 标记的画刷；真实颜色由外壳的调色板经 ApplyPalette 写进来。</summary>
    private Brush _deployableBrush = new SolidColorBrush(Microsoft.UI.Colors.Gray);
    private Brush _installedBrush = new SolidColorBrush(Microsoft.UI.Colors.Gray);
    private Brush _retiredBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(0xFF, 0x8A, 0x53, 0x00));
    private Brush _newBadgeBrush = new SolidColorBrush(Microsoft.UI.Colors.Gray);
    private Brush _cardBrush = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
    private Brush _hoverCardBrush = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
    private Brush _selectedCardBrush = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
    private Brush _cardBorderBrush = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
    private Brush _selectedCardBorderBrush = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
    private AppearanceMotionEffects _motionEffects = AppearanceMotionEffects.Full;
    private bool _highContrast;
    private bool _isDark = true;
    private Windows.UI.Color _elevatedColor = Windows.UI.Color.FromArgb(0xFF, 0x21, 0x1B, 0x27);
    private bool _heightSyncQueued;
    private bool _animateQueuedHeight;
    private int _heightSyncGeneration;
    private bool _isGroupedView;
    private readonly LauncherOverlayBlur? _overlayBlur;
    private readonly bool _useManualPicker;

    private const double MinPreferredSheetWidth = 420;
    private double _anchorWidth = MinPreferredSheetWidth;
    private double _anchorRightMargin = 22;
    private double _anchorBottomGap;
    private double? _anchorTop;

    /// <summary>切换层级时的横向位移，用来表达"前进 / 后退"。</summary>
    private const double LevelSlideDistance = 18;

    /// <summary>搜索框展开时从按钮一侧滑进来的距离。</summary>
    private const double SearchExpandFrom = 12;

    /// <summary>搜索图标的两个字形：放大镜 / 收起。</summary>
    private const string SearchGlyphCode = "\uE721";
    private const string CollapseGlyphCode = "\uE711";

    internal event EventHandler<string>? SoundRequested;
    internal event EventHandler<string>? RepositoryChosen;
    internal event EventHandler? Dismissed;
    internal event EventHandler? CustomRepositoryRequested;
    internal event Action<string, string>? RetiredVersionUninstallRequested;
    internal event EventHandler? LauncherUpdateRequested;

    internal void ClearSelection()
    {
        (SelectedRepo, SelectedVersion) = (string.Empty, string.Empty);
        _explicitVersion = false;
    }

    /// <summary>目录刷新之后发现记住的版本已经不存在，选择被清掉了 —— 外壳要跟着重算按钮。</summary>
    internal event EventHandler? SelectionAdjusted;
    internal event EventHandler? LaunchRequirementsChanged;
    internal event Action<string, string>? RepositoryIconReady;
    internal event Action? CatalogChanged;
    internal event Action? BeforeShow;
    internal event Action<Control, bool>? VersionRowChanged;
    internal event Action? PreviewInvalidated;
    internal string CatalogStatus => _text.Get(_fetching ? "repositoryApiLoading"
        : _refreshFailure is not null ? "repositoryPickerRetry" : "repositoryPickerEmpty");

    // Both entry points use the same catalog and installed snapshot. Do not load
    // icons, hit the network or rescan the file system while browsing the shelf.
    internal IEnumerable<RepositoryRecord> VisibleProjects() => _repositories
        .Where(MatchesBrand)
        .OrderByDescending(repo => IsRecommended(repo.Repo))
        .ThenByDescending(repo => repo.Versions.Any(version => IsDeployed(repo.Repo, version.Name)))
        .ThenByDescending(LatestBuildDate)
        .ThenBy(repo => repo.Repo, StringComparer.OrdinalIgnoreCase);

    internal bool IsRecommended(string repo) => _recommended.Contains(repo);

    internal bool IsDeployed(string repo, string version) => _installedSnapshot?.Invoke(repo, version) == true;

    internal IEnumerable<RepositoryVersion> VisibleBuilds(string repo)
    {
        var project = _repositories.FirstOrDefault(item => Same(item.Repo, repo));
        if (project is null) return [];
        return RepositoryBuildMatcher.FilterVersionsByVendors(project.Versions,
                LauncherRepositoryFilterStore.SelectedBrands, version => IsDeployed(repo, version.Name))
            .OrderBy(version => version, LauncherVersionOrder.NewestFirst)
            .ThenByDescending(version => IsDeployed(repo, version.Name));
    }

    private bool CanSelect(string repo, RepositoryVersion version) => version.IsLauncherCompatible &&
        (IsDeployed(repo, version.Name) ||
            (!_cachedListing && !version.Retired && version.Builds.Any(build => build.Asset.IsUsable)));

    internal bool SelectFromShelf(string repo, string? name)
    {
        if (_useManualPicker || _closing || !_repositories.Any(r => Same(repo, r.Repo) && MatchesBrand(r)))
            return false;
        var builds = VisibleBuilds(repo).Where(build => CanSelect(repo, build));
        var choice = name is not null ? builds.FirstOrDefault(build => Same(build.Name, name))
            : builds.FirstOrDefault(build => IsDeployed(repo, build.Name)) ?? builds.FirstOrDefault();
        if (choice is null) return false;
        ChooseBuild(repo, choice.Name, dismiss: false);
        return true;
    }

    private void ChooseBuild(string repo, string version, bool dismiss)
    {
        SelectedRepo = repo;
        SelectedVersion = version;
        _explicitVersion = true;
        if (dismiss) Dismiss();
        RepositoryChosen?.Invoke(this, repo);
    }


    internal string SelectedRepo { get; private set; } = string.Empty;
    internal string SelectedVersion { get; private set; } = string.Empty;

    /// <summary>
    /// 安装 / 启动完成后把当前选择对齐到真正装上的版本：
    /// 否则旧设置里那个已经不存在的版本名会让按钮一直停在「切换版本」。
    /// </summary>
    internal void AdoptSelection(string repo, string version)
    {
        if (repo.Length > 0)
            SelectedRepo = repo;
        SelectedVersion = version;
        _explicitVersion = false;
    }

    /// <summary>打开这个面板的按钮；关闭时把焦点还给它。</summary>
    internal Control? OwnerFocusTarget { get; set; }

    /// <summary>
    /// 由外壳写入的系统"减少动画"设置。为 true 时所有过渡直接落到终态。
    /// </summary>
    internal bool ReduceMotion { get; set; }

    /// <summary>跟随启动器的窗口风格（Windows 11 = 圆角，其他 = 直角）。</summary>
    internal bool RoundedCorners { get; private set; } = true;

    private Action<RepositoryCatalog?>? _publishCatalog;
    private CancellationToken _windowStop;
    private bool Stopping => _windowStop.IsCancellationRequested;

    internal static LauncherRepositoryPickerPanel CreateForShell(bool healthProbe, Action<RepositoryCatalog?> publishCatalog,
        RepositoryIcons icons, CancellationToken windowStop)
    {
        LauncherRepositoryPickerPanel panel;
        try
        {
            panel = new LauncherRepositoryPickerPanel();
        }
        catch (Exception error) when (!healthProbe && error is Microsoft.UI.Xaml.Markup.XamlParseException
            or System.Runtime.InteropServices.COMException or InvalidOperationException or ArgumentException
            or IOException)
        {
            // Preserve the updater's failure path during observation. A broken update
            // must not be promoted because the manual picker happens to work.
            string? install = Updates.UpdateWatchdog.TryGetCurrentInstallDirectory();
            if (install is not null &&
                Updates.UpdateWatchdog.TryReadPendingUpdateForVersion(install, LauncherBuildInfo.Version) is not null)
                throw;
            LauncherLog.Warn("repository", $"仓库面板加载失败，改用手动选择：{error.GetType().Name} (0x{error.HResult:X8})");
            // Never attach a half-initialized control. Its generated XAML loader cannot be retried.
            panel = new LauncherRepositoryPickerPanel(useManualPicker: true);
        }
        panel._publishCatalog = publishCatalog;
        panel._icons = icons;
        panel._windowStop = windowStop;
        return panel;
    }

    // Window teardown must not return focus or notify Dismissed like a normal back action.
    internal void Shutdown()
    {
        if (_useManualPicker) return;
        _closing = true;
        ++_generation;
        ++_heightSyncGeneration;
        _overlayBlur?.Release();
        RefreshRing.IsActive = false;
        StopSheetHeightAnimation();
        _sheetStoryboard?.Stop();
        _levelStoryboard?.Stop();
        _searchStoryboard?.Stop();
        foreach (var entry in _expandStoryboards) entry.Value.Stop();
        foreach (var entry in _chevronStoryboards) entry.Value.Stop();
        _expandStoryboards.Clear();
        _chevronStoryboards.Clear();
    }

    private void QueueAfterLayout(Action work)
    {
        if (Stopping) return;
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (!Stopping) work();
        });
    }

    public LauncherRepositoryPickerPanel() : this(useManualPicker: false) { }

    private LauncherRepositoryPickerPanel(bool useManualPicker)
    {
        _useManualPicker = useManualPicker;
        if (useManualPicker)
        {
            Visibility = Visibility.Collapsed;
            IsTabStop = false;
            return;
        }
        InitializeComponent();
        if (Sheet is null || HomeBlur is null || Scrim is null || SearchBox is null || List is null
            || SearchToggle is null || BrandCombo is null || RefreshButton is null || CustomRepositoryButton is null)
            throw new InvalidOperationException("Incomplete repository picker XAML.");
        _overlayBlur = new LauncherOverlayBlur(HomeBlur, Scrim, "Repository");
        HomeBlur.Unloaded += (_, _) => _overlayBlur.Release();
        RegisterPropertyChangedCallback(VisibilityProperty, (_, _) =>
        {
            if (Visibility == Visibility.Collapsed)
                _overlayBlur.Release();
            else
                ApplySurfaceEffects();
        });
        // 面板贴在窗口右下方，MaxHeight 写死 468 时，小窗口会把整张表撑破：
        // 列表下半截既看不见也滚不到（用户实测"只能显示四个半"）。
        // 这里按当前窗口高度算一次上限，剩下的交给列表行 * 内部滚动。
        SizeChanged += (_, _) => FitSheetToWindow();
        SearchBox.TextChanged += SearchBox_TextChanged;
        SearchBox.KeyDown += SearchBox_KeyDown;
        AddHandler(KeyDownEvent, new KeyEventHandler(Panel_KeyDown), true);
        LoadSavedBrands();
        ApplyCornerStyle(true);
    }

    private CornerRadius SheetCorner => RoundedCorners ? new CornerRadius(11) : new CornerRadius(0);
    private CornerRadius FieldCorner => RoundedCorners ? new CornerRadius(6) : new CornerRadius(0);
    /// <summary>行容器的设计圆角；实际落值统一走 <see cref="LauncherCornerStyle"/>。</summary>
    private const double RowDesignCornerRadius = 8;
    private CornerRadius ChipCorner => RoundedCorners ? new CornerRadius(5) : new CornerRadius(0);
    private CornerRadius FrameCorner => RoundedCorners ? new CornerRadius(7) : new CornerRadius(0);
    private CornerRadius CardCorner => RoundedCorners ? new CornerRadius(8) : new CornerRadius(0);
    private CornerRadius DotCorner => RoundedCorners ? new CornerRadius(4) : new CornerRadius(0);

    // ---------------------------------------------------------------- 外壳契约

    internal void ApplyLocalization(LauncherText text)
    {
        _text = text;
        if (_useManualPicker) return;
        SearchBox.PlaceholderText = _text.Get("repositoryPickerSearch");
        AutomationProperties.SetName(SearchBox, SearchBox.PlaceholderText);
        AutomationProperties.SetName(SearchToggle, SearchBox.PlaceholderText);
        AutomationProperties.SetName(BrandCombo, _text.Get("repositoryPickerFilterGpu"));
        string refresh = _text.Get("repositoryPickerRefresh");
        AutomationProperties.SetName(RefreshButton, refresh);
        ToolTipService.SetToolTip(RefreshButton, refresh);
        BuildBrandCombo();
        ApplyLevelChrome();
        Rebuild();
    }

    internal void ApplyPalette(Brush surface, Brush line, Brush text, Brush muted, Brush accent, Brush accentSoft,
        Brush? backdrop = null, bool isDark = true, bool highContrast = false,
        Brush? deployableStatus = null, Brush? installedStatus = null, Brush? newBadge = null)
    {
        if (_useManualPicker) return;
        Tint("PanelSurfaceBrush", surface);
        Tint("PanelLineBrush", line);
        Tint("PanelTextBrush", text);
        Tint("PanelMutedBrush", muted);
        Tint("PanelAccentBrush", accent);
        Tint("PanelAccentSoftBrush", accentSoft);
        _seatBrush = surface;
        _mutedBrush = muted;
        // 状态标签的三套语义色（可部署 / 已部署 / New）都由外壳按当前调色板算好传进来，
        // 面板不自己挑色，换主题色时不会漏掉某一行。
        _deployableBrush = highContrast ? text : deployableStatus ?? muted;
        _installedBrush = highContrast ? text : installedStatus ?? muted;
        if (newBadge is not null)
            _newBadgeBrush = newBadge;
        _highContrast = highContrast;

        // 已下架提示与本地磁盘图标使用柔和暖琥珀（非绿色），深浅与高对比模式均满足可读对比度。
        _retiredBrush = highContrast
            ? text
            : new SolidColorBrush(isDark
                ? Windows.UI.Color.FromArgb(0xFF, 0xE5, 0xB5, 0x5A)
                : Windows.UI.Color.FromArgb(0xFF, 0x8A, 0x53, 0x00));

        // A quiet list at rest. Only interaction and selection need a fill.
        var clear = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        _cardBrush = highContrast ? surface : clear;
        _hoverCardBrush = highContrast ? surface : TintOf(accent, isDark ? (byte)26 : (byte)20) ?? accentSoft;
        _selectedCardBrush = highContrast ? surface : TintOf(accent, isDark ? (byte)44 : (byte)33) ?? accentSoft;
        _cardBorderBrush = highContrast ? line : clear;
        _selectedCardBorderBrush = highContrast ? accent : TintOf(accent, 96) ?? accentSoft;
        Brush dividerBrush = highContrast
            ? line
            : new SolidColorBrush(isDark
                ? Windows.UI.Color.FromArgb(0x16, 0xFF, 0xFF, 0xFF)
                : Windows.UI.Color.FromArgb(0x14, 0x00, 0x00, 0x00));
        Brush focusBrush = highContrast
            ? text
            : new SolidColorBrush(isDark
                ? Windows.UI.Color.FromArgb(0x42, 0xFF, 0xFF, 0xFF)
                : Windows.UI.Color.FromArgb(0x36, 0x00, 0x00, 0x00));
        Tint("PanelCardBrush", _cardBrush);
        Tint("PanelCardBorderBrush", _cardBorderBrush);
        Tint("PanelDividerBrush", dividerBrush);
        Tint("PanelFocusBrush", focusBrush);
        Tint("PanelControlBrush", highContrast ? surface : new SolidColorBrush(LauncherControlFill.Rest(isDark)));
        Tint("PanelControlStrokeBrush", highContrast ? line : new SolidColorBrush(LauncherControlFill.Stroke(isDark)));
        Tint("PanelControlHoverBrush", new SolidColorBrush(LauncherControlFill.Hover(isDark)));
        Tint("PanelControlPressedBrush", new SolidColorBrush(LauncherControlFill.Pressed(isDark)));

        Windows.UI.Color elevatedColor = (surface as SolidColorBrush)?.Color ?? Microsoft.UI.Colors.Transparent;
        _elevatedColor = elevatedColor;
        _isDark = isDark;
        Windows.UI.Color backdropBase = (backdrop as SolidColorBrush)?.Color ?? elevatedColor;
        Windows.UI.Color backdropTint = highContrast
            ? backdropBase
            : isDark
                ? backdropBase
                : LauncherPalette.Mix(elevatedColor, backdropBase, 0.30);

        // 只有遮罩做透明度动画，不让它在每一帧重新采样主页。
        byte scrimAlpha = highContrast ? (byte)204 : (byte)Math.Round((isDark ? 0.44 : 0.48) * 255);
        ScrimTint.Color = LauncherPalette.WithAlpha(backdropTint, scrimAlpha);

        // XAML 里的 {StaticResource} 只在加载时解析一次，所以默认画刷就地改色（Tint），
        // 这里再把手写过画刷的元素直接赋值一遍，暗色主题才不会剩下加载时的默认色。
        ApplySurfaceEffects();
        Sheet.BorderBrush = line;
        SearchBox.Foreground = text;
        BrandCombo.Foreground = text;

        // Keep native focus strokes, dropdown surfaces and transitions. Only the closed
        // controls need lighter state fills. High contrast uses WinUI's own state brushes.
        void State(Control control, string key, string brush)
        {
            if (!highContrast) control.Resources[key] = Resources[brush];
            else if (control.Resources.ContainsKey(key)) control.Resources.Remove(key);
        }
        foreach (var button in new[] { SearchToggle, RefreshButton, CustomRepositoryButton })
        {
            State(button, "ButtonBackgroundPointerOver", "PanelControlHoverBrush");
            State(button, "ButtonBackgroundPressed", "PanelControlPressedBrush");
        }
        State(BrandCombo, "ComboBoxBackgroundPointerOver", "PanelControlHoverBrush");
        State(BrandCombo, "ComboBoxBackgroundPressed", "PanelControlPressedBrush");
        State(SearchBox, "TextControlBackgroundPointerOver", "PanelControlHoverBrush");
        State(SearchBox, "TextControlBackgroundFocused", "PanelControlPressedBrush");

        // Hidden rows will be rebuilt by Show. Avoid a disk scan for a theme change.
        if (Visibility != Visibility.Visible) return;
        // 状态色走系统语义刷，重建一次让绑定取到新画刷。
        string? previous = (List.SelectedItem as LauncherRepositoryPickerItem)?.Key;
        Rebuild();
        RestoreSelection(previous);
    }

    internal void SetMotionEffects(AppearanceMotionEffects effects)
    {
        if (_useManualPicker) return;
        _motionEffects = effects;
        ApplySurfaceEffects();
    }

    private bool _usesShellBackground;
    internal void SetShellBackgroundEnabled(bool enabled)
    {
        if (_usesShellBackground == enabled || _useManualPicker) return;
        _usesShellBackground = enabled;
        ApplySurfaceEffects();
    }

    private Brush? _readingSurface;
    internal void SetReadingSurface(Brush? surface)
    {
        _readingSurface = surface;
        if (!_useManualPicker) ApplySurfaceEffects();
    }

    private void ApplySurfaceEffects()
    {
        if (Stopping) return;
        // Sheet 位于 <Viewbox>（ScaledViewport）内且随开合做缩放/位移动画；
        // 使用原地改色的半透明实色而非 in-app AcrylicBrush，彻底避免 DirectComposition
        // 合成层在关闭或模态弹窗切换时在底部按钮上残留暗色矩形块。
        ScrimTint.Opacity = _usesShellBackground ? 0 : 1;
        bool integrated = _readingSurface is not null && !_highContrast && _motionEffects == AppearanceMotionEffects.Full;
        Sheet.BorderThickness = new Thickness(integrated ? 0 : 1);
        if (integrated)
        {
            _overlayBlur?.Release();
            Sheet.Background = _readingSurface;
            return;
        }
        byte alpha = !_highContrast && _motionEffects == AppearanceMotionEffects.Full
            ? (_isDark ? (byte)242 : (byte)246)
            : (byte)255;
        var targetColor = LauncherPalette.WithAlpha(_elevatedColor, alpha);
        if (SheetSurfaceBrush.Color != targetColor)
            SheetSurfaceBrush.Color = targetColor;
        if (!ReferenceEquals(Sheet.Background, SheetSurfaceBrush))
            Sheet.Background = SheetSurfaceBrush;

        _overlayBlur?.Update(!_usesShellBackground && _motionEffects == AppearanceMotionEffects.Full && !_highContrast && Visibility == Visibility.Visible,
            _elevatedColor);
    }

    /// <summary>跟随启动器的圆角 / 直角设置：面板、搜索框、下拉、行与状态标签一起换。</summary>
    internal void ApplyCornerStyle(bool rounded)
    {
        if (_useManualPicker) return;
        RoundedCorners = rounded;
        Sheet.CornerRadius = SheetCorner;
        SearchBox.CornerRadius = FieldCorner;
        SearchToggle.CornerRadius = FieldCorner;
        BrandCombo.CornerRadius = FieldCorner;
        RefreshButton.CornerRadius = FieldCorner;
        CustomRepositoryButton.CornerRadius = FieldCorner;
        List.Resources["ListViewItemCornerRadius"] = CardCorner;
        List.Resources["ControlCornerRadius"] = CardCorner;

        string? previous = (List.SelectedItem as LauncherRepositoryPickerItem)?.Key;
        Rebuild();
        RestoreSelection(previous);
    }

    /// <summary>
    /// 把面板指向某个仓库（可选某个构建日期）并刷新数据。外壳启动时调用一次，
    /// <see cref="Show"/> 也会走这里。
    /// </summary>
    internal void Load(string? preferredRepo, string? preferredVersion = null)
    {
        if (Stopping) return;
        if (preferredRepo is { Length: > 0 })
            SelectedRepo = preferredRepo;
        if (preferredVersion is not null)
        {
            if (!Same(preferredVersion, SelectedVersion))
                _explicitVersion = false;
            SelectedVersion = preferredVersion;
        }

        if (_useManualPicker) return;
        _pendingFocus = null;
        ResetSearchState();
        _level = Level.Repositories;
        _versionRepo = string.Empty;
        _expandedSummaryKeys.Clear();
        _expandedNotesKeys.Clear();
        _committed = false;
        ApplyLevelChrome();
        string? previous = (List.SelectedItem as LauncherRepositoryPickerItem)?.Key;
        Rebuild();
        if (previous is not null)
            RestoreSelection(previous);
        _ = FetchRepositoriesAsync();
    }

    internal void Show(string? preferredRepo)
    {
        if (Stopping) return;
        if (_useManualPicker)
        {
            CustomRepositoryRequested?.Invoke(this, EventArgs.Empty);
            return;
        }
        // 已经打开时只重载数据，不重放整套打开动画，否则连点按钮会闪。
        bool alreadyOpen = Visibility == Visibility.Visible && !_closing;
        _closing = false;
        if (!alreadyOpen)
            _generation++;
        if (Visibility == Visibility.Collapsed) BeforeShow?.Invoke();
        Load(preferredRepo, SelectedVersion);
        FitSheetToWindow();
        if (!alreadyOpen)
        {
            if (Visibility == Visibility.Collapsed)
                ApplySheetState(open: false);
            Sheet.Visibility = Visibility.Visible;
            Visibility = Visibility.Visible;
            AnimateSheet(opening: true, _generation);
        }

        // 刚撕掉 Collapsed 的元素还没参与布局，立刻 Focus 会被丢掉（焦点会留在外壳按钮上）。
        // 打开后焦点直接落在第一个仓库上：键盘用户按回车就能选，不用先 Tab 过搜索按钮；
        // 列表为空时才退回搜索按钮，保证焦点不落空（否则方向键/回车全打在外壳上）。
        if (_items.Count > 0)
            FocusList();
        else
            DeferFocus(SearchToggle, FocusState.Programmatic);

        // 打开后报一次滚动状态：报告「滚不动」时先看这一行。
        QueueAfterLayout(() => LogListScrollState("面板打开"));
    }

    /// <summary>
    /// 用户发起的关闭：仓库页的 Esc / 返回按钮 / 点遮罩，以及外壳在焦点漏出面板时兜的 Esc。
    /// 先出声再收面板。已经在关闭中就整段退出 —— Dismiss() 自己虽然也拒绝重复关闭，
    /// 但音效必须在它前面挡一下，否则连按 Esc 第二下仍会先响一声。
    /// </summary>
    internal void RequestBack()
    {
        if (Visibility != Visibility.Visible || _closing)
            return;
        SoundRequested?.Invoke(this, "back");
        Dismiss();
    }

    /// <summary>
    /// 从顶栏「N 个仓库可更新」直达：打开面板，进入这个仓库的版本页，并把选中项和焦点落在新版本上。
    /// 目录还没加载完时把目标记下，等目录拉回来再落定。
    /// </summary>
    internal void ShowVersion(string repo, string version)
    {
        if (_useManualPicker)
        {
            Show(repo);
            return;
        }
        // 从更新提示直达版本页只改变浏览位置，确认版本后才更换启动目标。
        Show(SelectedRepo);
        _pendingFocus = (repo, version);
        ApplyPendingFocus();
    }

    private (string Repo, string Version)? _pendingFocus;

    private void ApplyPendingFocus()
    {
        if (_pendingFocus is not { } pending)
            return;
        if (Visibility != Visibility.Visible || _closing)
        {
            _pendingFocus = null;
            return;
        }
        var target = _repositories.FirstOrDefault(item => Same(item.Repo, pending.Repo))
            ?? (!pending.Repo.Contains('/')
                ? _repositories.FirstOrDefault(item =>
                    item.Repo.EndsWith("/" + pending.Repo, StringComparison.OrdinalIgnoreCase))
                : null);
        // 刷新失败时缓存也可能没有目标。保留请求供重试，避免先跳到旧版本。
        if ((_fetching || _refreshFailure is not null) && (target is null || (pending.Version.Length > 0 &&
            !target.Versions.Any(version => Same(version.Name, pending.Version)))))
            return;
        _pendingFocus = null;
        if (target is null)
            return;
        if (_level != Level.Versions || !Same(_versionRepo, target.Repo))
        {
            _level = Level.Repositories;
            EnterVersions(target.Repo);
        }

        var requested = _items.FirstOrDefault(item => Same(item.Version, pending.Version));
        if (requested is null)
            return;
        if (!requested.RequiresLauncherUpdate)
            List.SelectedItem = requested;
        var selection = List.SelectedItem;
        QueueAfterLayout(() =>
        {
            if (!_closing && Visibility == Visibility.Visible && _items.Contains(requested) &&
                ReferenceEquals(selection, List.SelectedItem))
                List.ScrollIntoView(requested, ScrollIntoViewAlignment.Leading);
        });
        FocusList();
    }

    internal void Dismiss(bool immediate = false)
    {
        if (Stopping || Visibility != Visibility.Visible || (_closing && !immediate))
            return;

        // 关闭前先把焦点交回外壳按钮：等面板折叠时列表项已经被销毁，
        // XAML 会把焦点甩给窗口里第一个能聚焦的控件（实测是"运行日志"），
        // 之后回车就打不开面板了。
        object? focused = XamlRoot is { } root ? FocusManager.GetFocusedElement(root) : null;
        if (IsFocusWithin(focused))
            OwnerFocusTarget?.Focus(FocusState.Programmatic);

        _pendingFocus = null;
        _closing = true;
        StopSheetHeightAnimation();
        int generation = ++_generation;
        if (immediate)
        {
            _sheetStoryboard?.Stop();
            _sheetStoryboard = null;
            CompleteSheetAnimation(opening: false, generation);
            return;
        }
        AnimateSheet(opening: false, generation);
    }

    internal static ImageSource? LoadIcon(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;
        try
        {
            if (!File.Exists(path))
                return null;
            var image = new BitmapImage { DecodePixelWidth = 64 };
            image.UriSource = new Uri(Path.GetFullPath(path));
            return image;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
                                          or NotSupportedException or UriFormatException)
        {
            return null;
        }
    }

    // ---------------------------------------------------------------- 数据

    /// <summary>
    /// 拉一次仓库目录。启动时由 <see cref="Load"/> 调用，也可以由底部的刷新按钮再来一次
    /// （走的是同一条路径，不另写请求）。
    /// <para>
    /// 失败时<b>保留下次列表</b>并返回一句人话：把清单清空再报错，用户看到的是"仓库全没了"，
    /// 比原来的列表更容易被当成数据丢失。
    /// </para>
    /// </summary>
    private async Task FetchRepositoriesAsync()
    {
        if (Stopping || _fetching)
            return;
        _fetching = true;
        if (!HasListing) CatalogChanged?.Invoke();
        SetRefreshBusy(true);
        if (!HasListing && _text is not null)
        {
            EmptyText.Text = _text.Get("repositoryApiLoading");
            SummaryText.Text = string.Empty;
            ToolTipService.SetToolTip(SummaryText, null);
        }
        var downloader = new RepositoryDownloader(LauncherHttpAccess.Client);
        try
        {
            var catalog = await downloader.FetchCatalogAsync(_windowStop, allowOffline: false).ConfigureAwait(true);
            if (Stopping) return;
            _refreshFailure = null;
            _cachedListing = _installedOnly = false;
            _publishCatalog?.Invoke(catalog);
            _repositories.Clear();
            _repositories.AddRange(catalog.Repositories);
            _previews = catalog.Previews;
            ReconcileUnreadRepositories();
            LaunchRequirementsChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException
                                          or OperationCanceledException or UnauthorizedAccessException)
        {
            if (Stopping) return;
            _refreshFailure = error;
            LauncherLog.Write("repository", $"仓库面板读取失败：{error.Message}");
            // Keep an existing list intact. A disk listing is display-only and never enters LauncherRuntime.
            if (!HasListing)
            {
                var listing = await Task.Run(downloader.LoadListing);
                if (Stopping) return;
                var offline = LauncherRepositoryContractCache.LoadOffline(listing);
                _cachedListing = listing is not null;
                _installedOnly = !_cachedListing && offline is not null;
                if (offline is not null)
                {
                    _repositories.AddRange(offline.Repositories);
                    _previews = offline.Previews;
                    if (_installedOnly)
                    {
                        _publishCatalog?.Invoke(offline);
                        LaunchRequirementsChanged?.Invoke(this, EventArgs.Empty);
                    }
                }
            }
        }
        finally
        {
            _fetching = false;
            if (!Stopping) SetRefreshBusy(false);
        }

        if (_refreshFailure is not null)
        {
            if (!HasListing || _cachedListing || _installedOnly)
                Rebuild();
            else
                UpdateFooter();
            ApplyPendingFocus();
            return;
        }

        // 图标不在本地就异步补下来，回来后再重画一次（缺图标只是观感，失败不拦）。
        _ = PrefetchIconsAsync();
        // 记住的版本可能已经随目录更新消失（例如被重新构建后改名）；留着一个不存在的版本，
        // 启动按钮就会永远显示「切换版本」。
        if (SelectedVersion.Length > 0)
        {
            var owner = _repositories.FirstOrDefault(repo => Same(repo.Repo, SelectedRepo));
            if (owner is null || owner.Versions.All(version => !Same(version.Name, SelectedVersion)))
            {
                // 明确点选的版本即使刚好被目录裁掉也保留目标：启动时会按明确目标校验并
                // 报错，而不是悄悄回退到另一个版本。只有过期的记忆选择才自动清空。
                if (!_explicitVersion)
                {
                    SelectedVersion = string.Empty;
                    SelectionAdjusted?.Invoke(this, EventArgs.Empty);
                }
            }
        }

        string? previous = (List.SelectedItem as LauncherRepositoryPickerItem)?.Key;
        Rebuild();
        RestoreSelection(previous);
        ApplyPendingFocus();
    }

    /// <summary>把异常翻成一句人话：能认出来的（断网、超时、返回不是目录）说清楚，认不出的带上原文。</summary>
    private string DescribeFetchFailure(Exception error)
    {
        const string empty = "";
        string reason = error switch
        {
            HttpRequestException http when http.StatusCode is { } status =>
                string.Format(CultureInfo.CurrentCulture, _text?.Get("repositoryPickerRefreshFailedHttp") ?? empty,
                    (int)status),
            TaskCanceledException or OperationCanceledException => _text?.Get("repositoryPickerRefreshFailedTimeout")
                                                                   ?? empty,
            InvalidDataException => _text?.Get("repositoryPickerRefreshFailedFormat") ?? empty,
            _ when error.GetBaseException() is System.Net.Sockets.SocketException
                { SocketErrorCode: System.Net.Sockets.SocketError.ConnectionReset or System.Net.Sockets.SocketError.ConnectionAborted }
                => _text?.Get("repositoryPickerRefreshFailedReset") ?? empty,
            HttpRequestException { HttpRequestError: HttpRequestError.NameResolutionError }
                => _text?.Get("repositoryPickerRefreshFailedDns") ?? empty,
            HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError }
                => _text?.Get("repositoryPickerRefreshFailedTls") ?? empty,
            HttpRequestException { HttpRequestError: HttpRequestError.ProxyTunnelError }
                => _text?.Get("repositoryPickerRefreshFailedProxy") ?? empty,
            HttpRequestException => _text?.Get("repositoryPickerRefreshFailedNetwork") ?? empty,
            _ => error.Message,
        };
        if (reason.Length == 0)
            reason = error.Message;
        string key = !HasListing ? "repositoryPickerFirstLoadFailed"
            : _cachedListing ? "repositoryPickerCachedListing"
            : _installedOnly ? "repositoryPickerInstalledOnly"
            : "repositoryPickerRefreshFailed";
        return string.Format(CultureInfo.CurrentCulture, _text?.Get(key) ?? "{0}", reason);
    }

    /// <summary>失败提示写在左下角那行说明里（红字，可读性由调色板保证），下一次成功刷新自动复原。</summary>
    private void ShowRefreshFailure(string message)
    {
        if (message.Length == 0)
            return;
        SummaryText.Foreground = _newBadgeBrush;
        SummaryText.Text = message;
        ToolTipService.SetToolTip(SummaryText, message);
        LogListScrollState("刷新失败");
    }

    /// <summary>
    /// 刷新中的可见反馈：按钮禁用、图标换成进度环，读屏名字也换掉。
    /// 面板没打开时（启动时的那一次）同样成立 —— 打开时状态就是对的，不会闪一下可用。
    /// <para>
    /// 禁用会把键盘焦点从这个按钮上挤掉（XAML 不让焦点停在不可用控件上），所以刷新结束后
    /// 如果焦点确实跑出了面板，就把它还回来；用户中途自己去点了列表则不抢。
    /// </para>
    /// </summary>
    private void SetRefreshBusy(bool busy)
    {
        if (busy)
            _refreshHadFocus = RefreshButton.FocusState != FocusState.Unfocused;
        RefreshButton.IsEnabled = !busy;
        RefreshRing.IsActive = busy;
        RefreshRing.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        RefreshGlyph.Visibility = busy ? Visibility.Collapsed : Visibility.Visible;
        if (!busy && _refreshHadFocus)
        {
            _refreshHadFocus = false;
            object? focused = XamlRoot is { } root ? FocusManager.GetFocusedElement(root) : null;
            if (Visibility == Visibility.Visible && !_closing && !IsFocusWithin(focused))
                DeferFocus(RefreshButton, FocusState.Keyboard);
        }
        if (_text is null)
            return;
        string name = _text.Get(busy ? "repositoryPickerRefreshing" : "repositoryPickerRefresh");
        AutomationProperties.SetName(RefreshButton, name);
        ToolTipService.SetToolTip(RefreshButton, name);
    }

    /// <summary>
    /// 按快照点亮 New：当前指纹与「上次看到」不一样才算有更新；目录里第一次出现的仓库
    /// 没有可比的过去，只记基线、不打标记（否则首次启动满屏都是 New）。
    /// </summary>
    private void ReconcileUnreadRepositories()
    {
        _unreadRepos.Clear();
        var baseline = new List<(string Repo, string Fingerprint)>();
        foreach (var repository in _repositories)
        {
            string fingerprint = LauncherRepositorySeenStore.Fingerprint(repository);
            if (LauncherRepositorySeenStore.TryGet(repository.Repo, out string seen))
            {
                if (!string.Equals(seen, fingerprint, StringComparison.Ordinal))
                    _unreadRepos.Add(repository.Repo);
                continue;
            }
            baseline.Add((repository.Repo, fingerprint));
        }

        if (baseline.Count > 0)
        {
            LauncherRepositorySeenStore.Remember(baseline);
            LauncherLog.Write("repository", $"仓库未读基线：新记录 {baseline.Count} 个仓库");
        }
        if (_unreadRepos.Count > 0)
            LauncherLog.Write("repository", $"仓库有更新未读：{string.Join("、", _unreadRepos)}");
    }

    /// <summary>点开某个仓库（进版本页）= 已读：指纹当场写回快照，标记随即消失。</summary>
    private void MarkRepositoryRead(string repo)
    {
        if (repo.Length == 0 || !_unreadRepos.Contains(repo))
            return;
        var record = _repositories.FirstOrDefault(item => Same(item.Repo, repo));
        if (record is not null)
            LauncherRepositorySeenStore.Remember(repo, LauncherRepositorySeenStore.Fingerprint(record));
        if (_unreadRepos.Remove(repo))
            LauncherLog.Write("repository", $"仓库已读：{repo}");
    }

    private Func<string, string, bool>? _installedSnapshot;

    internal void RefreshInstalledVersions()
    {
        Rebuild();
        FocusList();
    }

    private void Rebuild(bool switchingLevel = false)
    {
        if (_text is null)
            return;

        // 返回一级列表时焦点留在刚浏览的仓库，已确认的仓库和版本保持不变。
        string? previous = switchingLevel && _level == Level.Repositories
            ? _versionRepo : (List.SelectedItem as LauncherRepositoryPickerItem)?.Key;
        var nextItems = new List<LauncherRepositoryPickerItem>();
        // 切层只改变视图，沿用上次刷新时的部署快照，避免在点击处理里探测磁盘。
        if (!switchingLevel || _installedSnapshot is null)
        {
            _installedSnapshot = LauncherInstalledBuilds.CaptureInstalledVersions();
            LauncherRepositoryContractCache.PruneUninstalledVersions(_repositories, _installedSnapshot);
            if (_level == Level.Versions && _repositories.All(repo => !Same(repo.Repo, _versionRepo)))
            {
                _level = Level.Repositories;
                _versionRepo = string.Empty;
                ResetSearchState();
                ApplyLevelChrome();
            }
        }
        // Resolve once per catalog/filter snapshot for both lists, even on the version page.
        // Searching can hide a recommendation but must never promote a different repository.
        _recommended = RepositoryRecommendations.Select(_repositories.Where(MatchesBrand), _brands);
        PreviewInvalidated?.Invoke();
        var isInstalled = _installedSnapshot;
        RepositoryRecord? activeVersionRepo = null;
        if (_level == Level.Versions)
        {
            activeVersionRepo = _repositories.FirstOrDefault(repo => Same(repo.Repo, _versionRepo));
            // 版本列表跟随右上角那个牌子：选了 NVIDIA 就只剩 NVIDIA 构建（通用构建仍算可选），
            // 已部署的版本永远保留。本机实测适配器只用在装机前的最后一道闸。
            foreach (var version in VisibleBuilds(_versionRepo))
                nextItems.Add(CreateVersionItem(version, isInstalled(_versionRepo, version.Name)));
            // Count only GPU filtering, before the separate keyword search below.
            _hiddenVersionCount = Math.Max(0, (activeVersionRepo?.Versions.Count ?? 0) - nextItems.Count);
        }
        else
        {
            _hiddenVersionCount = 0;
            // 置顶推荐后保留原有的部署状态和构建时间排序。
            foreach (var repository in VisibleProjects())
                nextItems.Add(CreateRepositoryItem(repository, isInstalled));
            // 预告不声称支持任何显卡，始终置于一级列表末尾，参与下方的文本搜索。
            foreach (var preview in _previews)
                nextItems.Add(CreateRepositoryItem(preview, isInstalled, previewOnly: true));
        }

        string query = _searchOpen ? SearchBox.Text.Trim() : string.Empty;
        if (query.Length > 0)
            nextItems.RemoveAll(item => !MatchesSearch(item, query));

        bool wantGrouped = _level == Level.Repositories && nextItems.Any(item => item.Installed);
        bool unchanged = _isGroupedView == wantGrouped
                         && List.ItemsSource is not null
                         && ItemsEquivalent(_items, nextItems);
        if (!unchanged)
        {
            _items.Clear();
            _items.AddRange(nextItems);
            _isGroupedView = wantGrouped;
            _rebuilding = true;
            if (wantGrouped)
            {
                var groups = BuildRepositoryGroups(_items);
                GroupedItemsSource.Source = groups;
                List.ItemsSource = GroupedItemsSource.View;
            }
            else
            {
                GroupedItemsSource.Source = null;
                List.ItemsSource = _items.ToList();
            }
            _rebuilding = false;
        }

        EmptyText.Text = !HasListing && _fetching ? _text.Get("repositoryApiLoading")
            : !HasListing && _refreshFailure is not null ? _text.Get("repositoryPickerRetry")
            : _level == Level.Versions && query.Length == 0 && (activeVersionRepo?.Versions.Count ?? 0) > 0
            ? _text.Get("repositoryNoCompatibleVersions")
            : _text.Get("repositoryPickerEmpty");
        EmptyText.Visibility = _items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        if (_items.Count == 0)
            List.SelectedIndex = -1;
        else if (!TryRestore(previous))
            SelectDefault();

        SyncSelectedItemState();
        UpdateFooter();
        // 切层已有合成线程位移和淡入，避免再逐帧改变虚拟列表的视口高度。
        ScheduleSheetHeightSync(animate: !switchingLevel && Visibility == Visibility.Visible && !_closing);
        if (!switchingLevel) CatalogChanged?.Invoke();
    }

    private List<LauncherRepositoryPickerGroup> BuildRepositoryGroups(IReadOnlyList<LauncherRepositoryPickerItem> items)
    {
        // The flattened groups must keep the same order as _items for keyboard navigation.
        var groups = new List<LauncherRepositoryPickerGroup>(3);
        foreach (var section in items.GroupBy(item => item.IsRecommended ? "repositoryRecommended"
                     : item.Installed ? "repositoryGroupInstalled" : "repositoryGroupAvailable"))
        {
            bool installed = section.Key == "repositoryGroupInstalled";
            var group = new LauncherRepositoryPickerGroup
            {
                Title = GroupTitleOf(_text.Get(section.Key)),
                CountText = section.Count().ToString(CultureInfo.CurrentCulture),
                TitleBrush = installed ? _installedBrush : _mutedBrush,
                CountBrush = _mutedBrush,
                DotBrush = _installedBrush,
                DotVisibility = installed ? Visibility.Visible : Visibility.Collapsed,
                TopDividerVisibility = groups.Count > 0 ? Visibility.Visible : Visibility.Collapsed,
            };
            group.AddRange(section);
            groups.Add(group);
        }
        return groups;
    }

    private static string GroupTitleOf(string template)
    {
        int placeholder = template.IndexOf("{0}", StringComparison.Ordinal);
        string label = placeholder >= 0 ? template[..placeholder] : template;
        return label.Trim().TrimEnd('·', '•', ':', '：', '-', '—', '(', '（').Trim();
    }

    private static bool ItemsEquivalent(IReadOnlyList<LauncherRepositoryPickerItem> left,
        IReadOnlyList<LauncherRepositoryPickerItem> right)
    {
        if (left.Count != right.Count)
            return false;

        for (int i = 0; i < left.Count; i++)
        {
            var a = left[i];
            var b = right[i];
            if (!string.Equals(a.Key, b.Key, StringComparison.Ordinal) ||
                a.IsVersionItem != b.IsVersionItem ||
                a.PreviewOnly != b.PreviewOnly ||
                a.RecommendationText != b.RecommendationText ||
                a.LauncherRequirement != b.LauncherRequirement ||
                a.LauncherUpdateText != b.LauncherUpdateText ||
                a.Retired != b.Retired ||
                !string.Equals(a.Title, b.Title, StringComparison.Ordinal) ||
                !string.Equals(a.Summary, b.Summary, StringComparison.Ordinal) ||
                !string.Equals(a.ExpandText, b.ExpandText, StringComparison.Ordinal) ||
                !string.Equals(a.CollapseText, b.CollapseText, StringComparison.Ordinal) ||
                !string.Equals(a.NotesExpandText, b.NotesExpandText, StringComparison.Ordinal) ||
                !string.Equals(a.NotesCollapseText, b.NotesCollapseText, StringComparison.Ordinal) ||
                !string.Equals(a.UninstallText, b.UninstallText, StringComparison.Ordinal) ||
                !string.Equals(a.NotesText, b.NotesText, StringComparison.Ordinal) ||
                !string.Equals(a.InstalledVersionLabel, b.InstalledVersionLabel, StringComparison.Ordinal) ||
                !string.Equals(a.InlineVersionText, b.InlineVersionText, StringComparison.Ordinal) ||
                !string.Equals(a.StatusLabel, b.StatusLabel, StringComparison.Ordinal) ||
                !string.Equals(a.Status, b.Status, StringComparison.Ordinal) ||
                !string.Equals(a.StatusGlyph, b.StatusGlyph, StringComparison.Ordinal) ||
                !string.Equals(a.Brands, b.Brands, StringComparison.Ordinal) ||
                !string.Equals(a.IconPath, b.IconPath, StringComparison.OrdinalIgnoreCase) ||
                a.Installed != b.Installed ||
                a.Deployable != b.Deployable ||
                a.IsNew != b.IsNew ||
                !SameBrushColor(a.StatusBrush, b.StatusBrush) ||
                !SameBrushColor(a.StatusBackground, b.StatusBackground) ||
                !SameBrushColor(a.StatusBorderBrush, b.StatusBorderBrush) ||
                !SameBrushColor(a.VersionTagBrush, b.VersionTagBrush) ||
                !SameBrushColor(a.NewBadgeBrush, b.NewBadgeBrush) ||
                !SameBrushColor(a.NormalCardBrush, b.NormalCardBrush) ||
                !SameBrushColor(a.SelectedCardBrush, b.SelectedCardBrush) ||
                !SameBrushColor(a.NormalCardBorderBrush, b.NormalCardBorderBrush) ||
                !SameBrushColor(a.SelectedCardBorderBrush, b.SelectedCardBorderBrush) ||
                a.ChipCornerRadius != b.ChipCornerRadius ||
                a.IconCornerRadius != b.IconCornerRadius ||
                a.CardCornerRadius != b.CardCornerRadius ||
                a.DotCornerRadius != b.DotCornerRadius)
                return false;
        }
        return true;
    }

    private static bool SameBrushColor(Brush? left, Brush? right)
    {
        if (ReferenceEquals(left, right))
            return true;
        if (left is SolidColorBrush a && right is SolidColorBrush b)
            return a.Color == b.Color;
        return false;
    }

    /// <summary>优先恢复当前仓库/当前版本，其次匹配已部署版本，否则选首个非预告条目。</summary>
    private void SelectDefault()
    {
        if (_level == Level.Versions)
        {
            LauncherRepositoryPickerItem? match = null;
            if (Same(_versionRepo, SelectedRepo) && SelectedVersion.Length > 0)
                match = _items.FirstOrDefault(item => !item.RequiresLauncherUpdate && Same(item.Version, SelectedVersion));
            match ??= _items.FirstOrDefault(item => !item.RequiresLauncherUpdate && item.Installed);
            match ??= _items.FirstOrDefault(item => !item.RequiresLauncherUpdate);
            List.SelectedItem = match;
            if (match is not null)
            {
                QueueAfterLayout(() =>
                {
                    if (!_closing && Visibility == Visibility.Visible && ReferenceEquals(List.SelectedItem, match) &&
                        _items.Contains(match))
                        List.ScrollIntoView(match, ScrollIntoViewAlignment.Default);
                });
            }
            return;
        }
        List.SelectedItem = _items.FirstOrDefault(item => !item.PreviewOnly && item.Repo.Length > 0 && Same(item.Repo, SelectedRepo))
            ?? _items.FirstOrDefault(item => !item.PreviewOnly);
    }

    private void RestoreSelection(string? key) => TryRestore(key);

    private bool TryRestore(string? key)
    {
        if (key is null || _items.Count == 0)
            return false;
        int index = _items.FindIndex(item => !item.PreviewOnly && !item.RequiresLauncherUpdate && Same(item.Key, key));
        if (index < 0)
            return false;
        List.SelectedItem = _items[index];
        return true;
    }

    private bool _selectionWarningShown;
    private int _hiddenVersionCount;

    private string PickerText(string key, string fallback)
    {
        if (_text is null)
            return fallback;
        string value = _text.Get(key);
        return string.IsNullOrWhiteSpace(value) || string.Equals(value, key, StringComparison.Ordinal)
            ? fallback
            : value;
    }

    private void ShowSelectionWarning(string message)
    {
        if (string.IsNullOrWhiteSpace(message))
            return;
        _selectionWarningShown = true;
        SummaryText.Foreground = _newBadgeBrush;
        SummaryText.Text = message;
        ToolTipService.SetToolTip(SummaryText, message);
    }

    private void UpdateFooter()
    {
        if (_text is null)
            return;

        _selectionWarningShown = false;
        // 换层、切换语言和筛选不能抹掉离线提示。只有在线刷新成功才解除。
        if (_refreshFailure is not null)
        {
            ShowRefreshFailure(DescribeFetchFailure(_refreshFailure));
            return;
        }
        ToolTipService.SetToolTip(SummaryText, null);
        if (!ReferenceEquals(SummaryText.Foreground, _mutedBrush))
            SummaryText.Foreground = _mutedBrush;

        if (_level == Level.Versions)
        {
            string versionSummary = string.Format(CultureInfo.CurrentCulture,
                _text.Get("repositoryPickerVersionCount"), _items.Count);
            string brandCategory = string.Join(" · ",
                LauncherRepositoryBrands.Order.Where(_brands.Contains).Select(LauncherRepositoryBrands.LabelOf));
            if (brandCategory.Length > 0)
            {
                versionSummary = _hiddenVersionCount > 0
                    ? string.Format(CultureInfo.CurrentCulture,
                        PickerText("repositoryPickerVersionFilteredHidden", "{0} · {1}（已隐藏 {2} 个其他显卡构建）"),
                        brandCategory, versionSummary, _hiddenVersionCount)
                    : $"{brandCategory} · {versionSummary}";
            }
            SummaryText.Text = versionSummary;
            ToolTipService.SetToolTip(SummaryText, versionSummary);
            return;
        }

        // 合计跟着当前的显卡分类走：选了 NVIDIA 就只数 NVIDIA 那几行，
        // 免得列表 3 行、合计写「档案 4 个」对不上。
        if (_repositories.Count == 0 && _previews.Count == 0)
        {
            SummaryText.Text = _fetching ? string.Empty : _text.Get("repositoryApiEmpty");
            return;
        }

        int total = _items.Count;
        int deployable = _items.Count(item => item.Deployable);
        int installed = _items.Count(item => item.Installed);
        string summary = string.Format(CultureInfo.CurrentCulture, _text.Get("repositoryPickerSummary"),
            total, deployable, installed);
        string category = string.Join(" · ",
            LauncherRepositoryBrands.Order.Where(_brands.Contains).Select(LauncherRepositoryBrands.LabelOf));
        SummaryText.Text = category.Length == 0 ? summary : $"{category} · {summary}";
    }

    private LauncherRepositoryPickerItem CreateRepositoryItem(RepositoryRecord repository,
        Func<string, string, bool> isInstalled, bool previewOnly = false)
    {
        // 状态标签上的版本号与点开后那个版本列表同一来源：RepositoryVersion.DisplayName
        // （目录里的自定义版本号 label，没写才回落到内部标识 name）。
        var installedVersion = repository.Versions
            .FirstOrDefault(version => isInstalled(repository.Repo, version.Name));
        bool installed = installedVersion is not null;
        bool retired = HasLiveDirectory && installedVersion?.Retired == true;
        bool deployable = !_cachedListing && HasDeployableBuild(repository);
        bool updateRequired = !previewOnly && repository.Versions.Count > 0 &&
            repository.Versions.All(version => !version.IsLauncherCompatible);
        string status = updateRequired ? _text.Get("repositoryNeedsLauncherUpdate")
            : previewOnly ? _text.Get("repositoryRowPreview") : installed
            ? string.Format(CultureInfo.CurrentCulture,
                _text.Get(retired ? "repositoryRowRetired" : "repositoryRowInstalled"),
                installedVersion!.DisplayName)
            : deployable
                ? _text.Get("repositoryRowAvailableNoStars")
                : _text.Get("repositoryRowUnavailable");

        string installedVersionLabel = !installed
            ? string.Empty
            : retired
                ? $"{installedVersion!.DisplayName} · {_text.Get("repositoryRowRetiredTag")}"
                : installedVersion!.DisplayName;

        Brush versionBrush = previewOnly || updateRequired ? _mutedBrush : retired ? _retiredBrush : _installedBrush;
        string iconPath = LauncherIcons.Resolve(repository.Repo, repository.Icon);
        bool isNew = !previewOnly && _unreadRepos.Contains(repository.Repo);
        bool recommended = !previewOnly && IsRecommended(repository.Repo);
        var item = new LauncherRepositoryPickerItem
        {
            Key = repository.Repo,
            IsVersionItem = false,
            PreviewOnly = previewOnly,
            Retired = retired,
            Repo = repository.Repo,
            Title = repository.Title(_text.Language),
            RecommendationText = recommended ? _text.Get("repositoryRecommended") : string.Empty,
            RecommendationFactory = recommended ? () => CreateRecommendationBadge() : null,
            ExpandText = _text.Get("repositoryPickerExpandDesc"),
            CollapseText = _text.Get("repositoryPickerCollapseDesc"),
            Summary = repository.Description(_text.Language),
            InstalledVersionLabel = installedVersionLabel,
            InlineVersionText = previewOnly || updateRequired ? status : installedVersionLabel,
            VersionTagBrush = versionBrush,
            NormalCardBrush = _cardBrush,
            HoverCardBrush = _hoverCardBrush,
            SelectedCardBrush = _selectedCardBrush,
            NormalCardBorderBrush = _cardBorderBrush,
            SelectedCardBorderBrush = _selectedCardBorderBrush,
            Status = status,
            Brands = string.Join(" · ", LauncherRepositoryBrands.FromTags(BrandTagsOf(repository))
                .Select(LauncherRepositoryBrands.LabelOf)),
            Icon = LoadIcon(iconPath),
            IconPath = iconPath,
            Installed = installed,
            Deployable = deployable,
            IsNew = isNew,
            NewBadgeText = _text.Get("repositoryNewBadge"),
            NewBadgeBrush = _newBadgeBrush,
            NewBadgeBackground = TintOf(_newBadgeBrush, LauncherPalette.StatusTintAlpha),
            ChipCornerRadius = ChipCorner,
            IconCornerRadius = FrameCorner,
            CardCornerRadius = CardCorner,
            DotCornerRadius = DotCorner,
            OnToggleChanged = HandleItemToggle,
        };
        if (_expandedSummaryKeys.Contains(item.Key))
            item.SetSummaryExpandedSilent(true);
        return item;
    }

    // Keep the star next to short names. Measure the localized label once so the
    // narrow shelf can collapse it without hiding the repository name or checkmark.
    internal Grid WithRecommendation(TextBlock title)
    {
        var host = new Grid();
        var line = new Grid { ColumnSpacing = 6, HorizontalAlignment = HorizontalAlignment.Left };
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var full = CreateRecommendationBadge();
        full.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
        double threshold = Math.Ceiling(full.DesiredSize.Width) + line.ColumnSpacing + 50;
        var slot = new Border { Child = full };
        Grid.SetColumn(slot, 1);
        line.Children.Add(title);
        line.Children.Add(slot);
        host.Children.Add(line);
        Border? compact = null;
        host.SizeChanged += (_, args) =>
        {
            var next = args.NewSize.Width < threshold ? (compact ??= CreateRecommendationBadge(true)) : full;
            if (slot.Child != next) slot.Child = next;
        };
        return host;
    }

    // Both the shelf and picker render the same status. An implicit hide would leave
    // the old star floating over a recycled row, so exit follows the host transition.
    internal Border CreateRecommendationBadge(bool compact = false)
    {
        string label = _text.Get("repositoryRecommended");
        var ink = (Brush)Resources[_highContrast ? "PanelTextBrush" : "RecommendationInk"];
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        content.Children.Add(new FontIcon
        {
            FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
            Glyph = "\uE735", FontSize = 12, Foreground = ink, VerticalAlignment = VerticalAlignment.Center,
        });
        if (!compact)
            content.Children.Add(new TextBlock
            {
                Text = label, FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = ink, VerticalAlignment = VerticalAlignment.Center,
            });
        var badge = new Border
        {
            Name = "RecommendationBadge", Child = content,
            Padding = compact ? new Thickness(3, 2, 3, 2) : new Thickness(6, 2, 9, 2),
            VerticalAlignment = VerticalAlignment.Center,
            CornerRadius = RoundedCorners ? new CornerRadius(5, 12, 12, 5) : new CornerRadius(0),
            Background = (Brush)Resources[_highContrast ? "PanelSurfaceBrush" : "RecommendationFill"],
            BorderBrush = ink, BorderThickness = new Thickness(_highContrast ? 1 : 0),
        };
        AutomationProperties.SetName(badge, label);
        if (compact) ToolTipService.SetToolTip(badge, label);
        if (!ReduceMotion && !_highContrast && _motionEffects == AppearanceMotionEffects.Full)
            LauncherButtonMotion.AttachFade(badge, 167);
        return badge;
    }

    private (Brush Ink, Brush Background) BadgeColors(Brush brush)
    {
        // 先合成不透明底色，避免选中行和壁纸的颜色透进徽标。
        if (!_highContrast && brush is SolidColorBrush ink && _seatBrush is SolidColorBrush surface &&
            Resources["PanelTextBrush"] is SolidColorBrush text)
        {
            var fill = LauncherPalette.Mix(surface.Color, ink.Color, LauncherPalette.StatusTintAlpha / 255d);
            return (new SolidColorBrush(LauncherPalette.ReadableAccent(ink.Color, fill, text.Color)),
                new SolidColorBrush(fill));
        }
        return (brush, _seatBrush);
    }

    private LauncherRepositoryPickerItem CreateVersionItem(RepositoryVersion version, bool installed)
    {
        bool deployable = version.IsLauncherCompatible && HasLiveDirectory && !version.Retired && version.Builds.Any(build => build.Asset.IsUsable);
        string requirement = version.IsLauncherCompatible ? string.Empty : version.LauncherRequirementLabel(_text.Language);
        var (glyph, labelKey, tone) = VersionBadge(version, installed, deployable);
        string label = _text.Get(labelKey);
        string status = labelKey switch
        {
            "repositoryBadgeUpdate" => requirement,
            "repositoryRowRetiredTag" => string.Format(CultureInfo.CurrentCulture, _text.Get("repositoryRowRetired"), version.DisplayName),
            "repositoryBadgeOffline" => string.Format(CultureInfo.CurrentCulture, _text.Get("repositoryPickerCachedListing"), label),
            "repositoryBadgeUnavailable" when version.Retired => _text.Get("repositoryPickerRetiredUnavailable"),
            _ => label,
        };
        var (brush, background) = BadgeColors(tone);
        IReadOnlyList<string> notes = version.NotesFor(_text.Language);
        string notesText = notes.Count == 0
            ? string.Empty
            : string.Join("\n", notes.Select(line => $"• {line}"));

        var item = new LauncherRepositoryPickerItem
        {
            Key = $"{_versionRepo}|{version.Name}",
            IsVersionItem = true,
            LauncherRequirement = requirement,
            LauncherUpdateText = _text.Get("repositoryOpenLauncherUpdates"),
            Retired = version.Retired,
            Repo = _versionRepo,
            Version = version.Name,
            Title = DescribeVersion(_text, version.DisplayName, version.BuiltAt),
            Summary = FormatVersionMeta(version, _text.Language),
            UninstallText = _text.Get("workshopUninstall"),
            NormalCardBrush = _cardBrush,
            HoverCardBrush = _hoverCardBrush,
            SelectedCardBrush = _selectedCardBrush,
            NormalCardBorderBrush = _cardBorderBrush,
            SelectedCardBorderBrush = _selectedCardBorderBrush,
            Notes = notes,
            NotesText = notesText,
            NotesExpandText = _text.Get("repositoryPickerChangelog"),
            NotesCollapseText = _text.Get("repositoryPickerHideChangelog"),
            Status = status,
            StatusLabel = label,
            StatusBrush = brush,
            StatusBackground = background,
            StatusBorderBrush = _highContrast ? brush : TintOf(brush, 64) ?? brush,
            StatusGlyph = glyph,
            Installed = installed,
            Deployable = deployable,
            ChipCornerRadius = ChipCorner,
            IconCornerRadius = FrameCorner,
            CardCornerRadius = CardCorner,
            DotCornerRadius = DotCorner,
            OnToggleChanged = HandleItemToggle,
        };
        if (_expandedNotesKeys.Contains(item.Key))
            item.SetNotesExpandedSilent(true);
        return item;
    }

    private void HandleItemToggle(LauncherRepositoryPickerItem item, bool expanded)
    {
        var set = item.IsVersionItem ? _expandedNotesKeys : _expandedSummaryKeys;
        if (expanded)
            set.Add(item.Key);
        else
            set.Remove(item.Key);
        SoundRequested?.Invoke(this, "toggle");
    }

    private void SummaryToggle_Click(object sender, RoutedEventArgs args)
    {
        if (sender is not Button button || button.DataContext is not LauncherRepositoryPickerItem item)
            return;

        ToggleSummary(item, FindAncestor<ListViewItem>(button));
    }

    private void ToggleSummary(LauncherRepositoryPickerItem item, ListViewItem? container)
    {
        _pendingFocus = null;
        var host = container is null ? null : FindDescendantByName<Grid>(container, "SummaryHost");
        var summaryText = host is null ? null : FindDescendantByName<TextBlock>(host, "SummaryText");
        var chevron = container is null ? null : FindDescendantByName<FontIcon>(container, "SummaryChevron");

        bool willExpand = !item.SummaryExpanded;
        AnimateChevron(chevron, willExpand ? 180 : 0);

        if (ReduceMotion || host is null || summaryText is null)
        {
            item.ToggleSummary(deferCollapseLines: false);
            if (host is not null)
                host.Height = double.NaN;
            ScheduleSheetHeightSync(animate: !ReduceMotion);
            return;
        }

        StopAttachedStoryboard(_expandStoryboards, host);
        double startHeight = host.ActualHeight > 0 ? host.ActualHeight : 16;
        double availableWidth = host.ActualWidth > 0 ? host.ActualWidth : 280;

        if (willExpand)
        {
            item.ToggleSummary(deferCollapseLines: false);
            host.Height = double.NaN;
            summaryText.MaxLines = 0;
            summaryText.TextTrimming = TextTrimming.None;
            summaryText.Measure(new Windows.Foundation.Size(availableWidth, double.PositiveInfinity));
            double targetHeight = Math.Max(startHeight, Math.Ceiling(summaryText.DesiredSize.Height));
            if (targetHeight - startHeight < 2)
            {
                ScheduleSheetHeightSync(animate: true);
                return;
            }

            host.Height = startHeight;
            var storyboard = BuildHeightAnimation(host, startHeight, targetHeight, durationMs: 240);
            storyboard.Completed += (_, _) =>
            {
                if (!ReferenceEquals(GetAttachedStoryboard(_expandStoryboards, host), storyboard))
                    return;
                StopAttachedStoryboard(_expandStoryboards, host);
                host.Height = double.NaN;
                ScheduleSheetHeightSync(animate: false);
            };
            SetAttachedStoryboard(_expandStoryboards, host, storyboard);
            storyboard.Begin();
            ScheduleSheetHeightSync(animate: true, pendingDelta: targetHeight - startHeight);
        }
        else
        {
            item.ToggleSummary(deferCollapseLines: true);
            const double collapsedHeight = 16;
            if (startHeight - collapsedHeight < 2)
            {
                item.CommitSummaryLines();
                host.Height = double.NaN;
                ScheduleSheetHeightSync(animate: true);
                return;
            }

            host.Height = startHeight;
            var storyboard = BuildHeightAnimation(host, startHeight, collapsedHeight, durationMs: 200);
            storyboard.Completed += (_, _) =>
            {
                if (!ReferenceEquals(GetAttachedStoryboard(_expandStoryboards, host), storyboard))
                    return;
                StopAttachedStoryboard(_expandStoryboards, host);
                item.CommitSummaryLines();
                host.Height = double.NaN;
                ScheduleSheetHeightSync(animate: false);
            };
            SetAttachedStoryboard(_expandStoryboards, host, storyboard);
            storyboard.Begin();
            ScheduleSheetHeightSync(animate: true, pendingDelta: collapsedHeight - startHeight);
        }
    }

    private void LauncherUpdate_Click(object sender, RoutedEventArgs args)
    {
        if (_closing || _level != Level.Versions ||
            sender is not Button { DataContext: LauncherRepositoryPickerItem { RequiresLauncherUpdate: true } item } ||
            !_items.Contains(item))
            return;
        SoundRequested?.Invoke(this, "selected");
        Dismiss(immediate: true);
        LauncherUpdateRequested?.Invoke(this, EventArgs.Empty);
    }

    private void UninstallVersion_Click(object sender, RoutedEventArgs args)
    {
        if (_closing || _level != Level.Versions ||
            sender is not Button { DataContext: LauncherRepositoryPickerItem { CanUninstall: true } item } ||
            !_items.Contains(item))
            return;

        SoundRequested?.Invoke(this, "selected");
        RetiredVersionUninstallRequested?.Invoke(item.Repo, item.Version);
    }

    private void NotesToggle_Click(object sender, RoutedEventArgs args)
    {
        if (sender is not Button button || button.DataContext is not LauncherRepositoryPickerItem item || item.Notes.Count == 0)
            return;

        ToggleNotes(item, FindAncestor<ListViewItem>(button));
    }

    private void ToggleNotes(LauncherRepositoryPickerItem item, ListViewItem? container)
    {
        if (item.Notes.Count == 0)
            return;

        var host = container is null ? null : FindDescendantByName<Border>(container, "NotesHost");
        var chevron = container is null ? null : FindDescendantByName<FontIcon>(container, "NotesChevron");

        item.ToggleNotes();
        bool expanded = item.NotesExpanded;
        AnimateChevron(chevron, expanded ? 180 : 0);

        if (host is null)
        {
            ScheduleSheetHeightSync(animate: !ReduceMotion);
            return;
        }

        StopAttachedStoryboard(_expandStoryboards, host);
        var translate = host.RenderTransform as TranslateTransform;

        if (ReduceMotion)
        {
            host.Height = double.NaN;
            host.Opacity = 1;
            if (translate is not null)
                translate.Y = 0;
            host.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
            ScheduleSheetHeightSync(animate: false);
            return;
        }

        if (expanded)
        {
            double availableWidth = (host.Parent as FrameworkElement)?.ActualWidth is > 0 and double pw
                ? pw - 23
                : 330;
            host.Visibility = Visibility.Visible;
            host.Height = double.NaN;
            host.Opacity = 0;
            if (translate is not null)
                translate.Y = -4;
            host.Measure(new Windows.Foundation.Size(Math.Max(120, availableWidth), double.PositiveInfinity));
            double targetHeight = Math.Ceiling(host.DesiredSize.Height);
            if (targetHeight <= 2)
            {
                host.Opacity = 1;
                if (translate is not null)
                    translate.Y = 0;
                ScheduleSheetHeightSync(animate: true);
                return;
            }

            host.Height = 0;
            var storyboard = BuildHeightAnimation(host, 0, targetHeight, durationMs: 240);
            AddSplineAnimation(storyboard, host, "Opacity", 0, 1, durationMs: 190);
            if (translate is not null)
                AddSplineAnimation(storyboard, translate, "Y", -4, 0, durationMs: 220);

            storyboard.Completed += (_, _) =>
            {
                if (!ReferenceEquals(GetAttachedStoryboard(_expandStoryboards, host), storyboard))
                    return;
                StopAttachedStoryboard(_expandStoryboards, host);
                host.Height = double.NaN;
                host.Opacity = 1;
                if (translate is not null)
                    translate.Y = 0;
                ScheduleSheetHeightSync(animate: false);
            };
            SetAttachedStoryboard(_expandStoryboards, host, storyboard);
            storyboard.Begin();
            ScheduleSheetHeightSync(animate: true, pendingDelta: targetHeight + host.Margin.Top);
        }
        else
        {
            double startHeight = host.ActualHeight;
            if (host.Visibility != Visibility.Visible || startHeight <= 2)
            {
                host.Visibility = Visibility.Collapsed;
                host.Height = double.NaN;
                host.Opacity = 1;
                if (translate is not null)
                    translate.Y = 0;
                ScheduleSheetHeightSync(animate: true);
                return;
            }

            host.Height = startHeight;
            var storyboard = BuildHeightAnimation(host, startHeight, 0, durationMs: 200);
            AddSplineAnimation(storyboard, host, "Opacity", host.Opacity, 0, durationMs: 140);
            if (translate is not null)
                AddSplineAnimation(storyboard, translate, "Y", translate.Y, -4, durationMs: 190);

            storyboard.Completed += (_, _) =>
            {
                if (!ReferenceEquals(GetAttachedStoryboard(_expandStoryboards, host), storyboard))
                    return;
                StopAttachedStoryboard(_expandStoryboards, host);
                host.Visibility = Visibility.Collapsed;
                host.Height = double.NaN;
                host.Opacity = 1;
                if (translate is not null)
                    translate.Y = 0;
                ScheduleSheetHeightSync(animate: false);
            };
            SetAttachedStoryboard(_expandStoryboards, host, storyboard);
            storyboard.Begin();
            ScheduleSheetHeightSync(animate: true, pendingDelta: -(startHeight + host.Margin.Top));
        }
    }

    private void AnimateChevron(FontIcon? chevron, double targetAngle)
    {
        if (chevron?.RenderTransform is not RotateTransform rotate)
            return;

        StopAttachedStoryboard(_chevronStoryboards, chevron);
        if (ReduceMotion || Math.Abs(rotate.Angle - targetAngle) < 0.5)
        {
            rotate.Angle = targetAngle;
            return;
        }

        double fromAngle = rotate.Angle;
        var storyboard = new Storyboard();
        AddSplineAnimation(storyboard, rotate, "Angle", fromAngle, targetAngle, durationMs: 210);
        storyboard.Completed += (_, _) =>
        {
            if (!ReferenceEquals(GetAttachedStoryboard(_chevronStoryboards, chevron), storyboard))
                return;
            StopAttachedStoryboard(_chevronStoryboards, chevron);
            rotate.Angle = targetAngle;
        };
        SetAttachedStoryboard(_chevronStoryboards, chevron, storyboard);
        storyboard.Begin();
    }

    private static Storyboard BuildHeightAnimation(FrameworkElement target, double from, double to, int durationMs)
    {
        var storyboard = new Storyboard();
        var anim = new DoubleAnimationUsingKeyFrames { EnableDependentAnimation = true };
        anim.KeyFrames.Add(new DiscreteDoubleKeyFrame { KeyTime = TimeSpan.Zero, Value = from });
        anim.KeyFrames.Add(new SplineDoubleKeyFrame
        {
            KeyTime = TimeSpan.FromMilliseconds(durationMs),
            Value = to,
            KeySpline = CreateFluentSpline(),
        });
        Storyboard.SetTarget(anim, target);
        Storyboard.SetTargetProperty(anim, "Height");
        storyboard.Children.Add(anim);
        return storyboard;
    }

    private static void AddSplineAnimation(Storyboard storyboard, DependencyObject target, string property,
        double from, double to, int durationMs)
    {
        var anim = new DoubleAnimationUsingKeyFrames();
        anim.KeyFrames.Add(new DiscreteDoubleKeyFrame { KeyTime = TimeSpan.Zero, Value = from });
        anim.KeyFrames.Add(new SplineDoubleKeyFrame
        {
            KeyTime = TimeSpan.FromMilliseconds(durationMs),
            Value = to,
            KeySpline = CreateFluentSpline(),
        });
        Storyboard.SetTarget(anim, target);
        Storyboard.SetTargetProperty(anim, property);
        storyboard.Children.Add(anim);
    }

    private static Storyboard? GetAttachedStoryboard(ConditionalWeakTable<DependencyObject, Storyboard> table,
        DependencyObject target) => table.TryGetValue(target, out var sb) ? sb : null;

    private static void SetAttachedStoryboard(ConditionalWeakTable<DependencyObject, Storyboard> table,
        DependencyObject target, Storyboard storyboard) => table.AddOrUpdate(target, storyboard);

    private static void StopAttachedStoryboard(ConditionalWeakTable<DependencyObject, Storyboard> table,
        DependencyObject target)
    {
        if (table.TryGetValue(target, out var existing))
        {
            existing.Stop();
            table.Remove(target);
        }
    }

    private static T? FindAncestor<T>(DependencyObject node) where T : DependencyObject
    {
        DependencyObject? current = VisualTreeHelper.GetParent(node);
        while (current is not null)
        {
            if (current is T match)
                return match;
            current = VisualTreeHelper.GetParent(current);
        }
        return null;
    }

    private static T? FindDescendantByName<T>(DependencyObject root, string name) where T : FrameworkElement
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int index = 0; index < count; index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            if (child is T match && string.Equals(match.Name, name, StringComparison.Ordinal))
                return match;
            if (FindDescendantByName<T>(child, name) is { } nested)
                return nested;
        }
        return null;
    }

    // 离线目录也会把快照标记为 Retired，不能据此推断服务器已下架。
    private bool HasLiveDirectory => !_cachedListing && !_installedOnly;

    private (string Glyph, string LabelKey, Brush Brush) VersionBadge(RepositoryVersion version, bool installed, bool deployable)
    {
        if (!version.IsLauncherCompatible) return ("\uE72E", "repositoryBadgeUpdate", _mutedBrush);
        if (installed && version.Retired && HasLiveDirectory) return ("\uE7B8", "repositoryRowRetiredTag", _retiredBrush);
        if (installed) return ("\uEDA2", "repositoryBadgeInstalled", _installedBrush);
        if (!HasLiveDirectory) return ("\uE946", "repositoryBadgeOffline", _mutedBrush);
        if (deployable) return ("\uE753", "repositoryBadgeDownload", _deployableBrush);
        return ("\uE711", "repositoryBadgeUnavailable", _mutedBrush);
    }

    /// <summary>
    /// 二级页版本号下方的精简副信息：优先把 <c>builtAt</c> 格式化为本地时间 <c>yyyy-MM-dd HH:mm</c>，
    /// 去掉冗余的“发布时间:”前缀；若同版本存在多显卡构建标签则以 <c>·</c> 附在后面。
    /// </summary>
    private static string FormatVersionMeta(RepositoryVersion version, string locale)
    {
        string timeText = string.Empty;
        if (!string.IsNullOrWhiteSpace(version.BuiltAt)
            && DateTimeOffset.TryParse(version.BuiltAt, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal, out var stamp))
        {
            timeText = stamp.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        }

        var extraLabels = new List<string>();
        foreach (var build in version.Builds)
        {
            string label = build.Label(locale).Trim();
            if (label.Length == 0)
                continue;
            // 仓库目录里大量单构建的 label 是 "发布时间: 2026.12.12 18:09" 这类纯时间戳，
            // 已有 builtAt 时直接跳过，避免重复；缺少 builtAt 时去掉前缀当作时间。
            if (label.StartsWith("发布时间", StringComparison.OrdinalIgnoreCase)
                || label.StartsWith("發佈時間", StringComparison.OrdinalIgnoreCase)
                || label.StartsWith("Published", StringComparison.OrdinalIgnoreCase)
                || label.StartsWith("公開日時", StringComparison.OrdinalIgnoreCase))
            {
                if (timeText.Length == 0)
                {
                    int colon = label.IndexOfAny([':', '：']);
                    timeText = colon >= 0 ? label[(colon + 1)..].Trim() : label;
                }
                continue;
            }
            if (!extraLabels.Contains(label, StringComparer.OrdinalIgnoreCase))
                extraLabels.Add(label);
        }

        if (timeText.Length == 0)
            timeText = version.BuiltAt;

        if (extraLabels.Count == 0)
            return timeText;
        string joined = string.Join(" · ", extraLabels);
        return timeText.Length > 0 ? $"{timeText} · {joined}" : joined;
    }

    private void Card_PointerEntered(object sender, PointerRoutedEventArgs args)
    {
        if (sender is FrameworkElement { DataContext: LauncherRepositoryPickerItem item })
            item.IsHovered = true;
    }

    private void Card_PointerExited(object sender, PointerRoutedEventArgs args)
    {
        if (sender is FrameworkElement { DataContext: LauncherRepositoryPickerItem item })
            item.IsHovered = false;
    }

    private void NotesBox_PointerPressed(object sender, PointerRoutedEventArgs args)
    {
        // 点击已展开的更新日志正文时拦住冒泡，避免 ListViewItem 误把点击当成"选定此版本并关面板"。
        args.Handled = true;
    }

    private bool _iconPrefetching;

    private RepositoryIcons? _icons;

    /// <summary>把当前仓库列表的图标补到本地缓存；拿不到就保持字形兜底，不抛给界面。</summary>
    private async Task PrefetchIconsAsync()
    {
        if (Stopping || _iconPrefetching || (_repositories.Count == 0 && _previews.Count == 0))
            return;
        _iconPrefetching = true;
        bool loaded = false;
        try
        {
            foreach (var repository in _previews.Concat(_repositories).OrderByDescending(r => Same(r.Repo, SelectedRepo)).ToList())
            {
                string path = LauncherIcons.Resolve(repository.Repo, repository.Icon);
                try
                {
                    if (path.Length == 0)
                    {
                        if (_icons is null) continue;
                        path = await _icons.LoadAsync(repository.Repo, repository.Icon, _windowStop);
                        if (Stopping) return;
                        loaded |= path.Length > 0;
                    }
                    if (path.Length > 0 && Same(repository.Repo, SelectedRepo))
                        RepositoryIconReady?.Invoke(repository.Repo, path);
                }
                catch (Exception error) when (error is IOException or HttpRequestException or InvalidDataException
                                                  or OperationCanceledException or UnauthorizedAccessException)
                {
                    if (Stopping) return;
                    LauncherLog.Write("repository", $"仓库图标下载失败（{repository.Repo}）：{error.Message}");
                }
            }
        }
        finally
        {
            _iconPrefetching = false;
        }
        if (loaded && _text is not null)
            Rebuild();
    }
    // 双标签：一个仓库可能同时适配 N 卡和 A 卡，按 Categories 全列出来。
    private static IEnumerable<string> BrandTagsOf(RepositoryRecord repository) =>
        repository.Categories.Select(category => category switch
        {
            "Nvidia" => LauncherRepositoryBrands.Nvidia,
            "AMD" => LauncherRepositoryBrands.Amd,
            "Intel" => LauncherRepositoryBrands.Intel,
            _ => null,
        }).OfType<string>();

    private static bool HasDeployableBuild(RepositoryRecord repository) =>
        repository.Versions.Any(version => version.IsLauncherCompatible && !version.Retired && version.Builds.Any(build => build.Asset.IsUsable));

    /// <summary>排序键：版本名 <c>20261203_1</c> 拆成 (日期, 序号)，拆不出来就退回构建时间。</summary>
    private static (DateTime Date, int Ordinal) VersionOrder(RepositoryVersion version) =>
        LauncherVersionNames.TryParse(version.Name, out var stamp)
            ? (stamp.Date, stamp.Ordinal)
            : (LauncherVersionNames.ParseTime(version.BuiltAt), 0);

    /// <summary>仓库最近一次构建的时间，用于"按更新时间排序"。</summary>
    private static DateTime LatestBuildDate(RepositoryRecord repository) =>
        repository.Versions.Count == 0
            ? DateTime.MinValue
            : repository.Versions.Max(version => LauncherVersionNames.DateOf(version.Name, version.BuiltAt));

    /// <summary>
    /// 版本名的展示写法：<c>20261203_1</c> → <c>2026-12-03 第1次构建</c>。
    /// 不符合规律的名字原样显示，至少不会把用户挡在信息之外。
    /// </summary>
    internal static string DescribeVersion(LauncherText? text, string version, string builtAt)
    {
        if (LauncherVersionNames.TryParse(version, out var stamp) && text is not null)
        {
            return string.Format(CultureInfo.CurrentCulture, text.Get("repositoryBuildStamp"),
                stamp.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), stamp.Ordinal);
        }
        if (version.Length > 0)
            return version;
        return builtAt;
    }

    /// <summary>品牌筛选：选中的品牌之外的仓库不显示，没打标的仓库按通用条目处理、始终显示。</summary>
    private bool MatchesBrand(RepositoryRecord repository)
    {
        if (_brands.Count == 0)
            return true;
        var tags = BrandTagsOf(repository).ToList();
        return tags.Count == 0 || tags.Any(_brands.Contains);
    }

    private static bool MatchesSearch(LauncherRepositoryPickerItem item, string query) =>
        item.Title.Contains(query, StringComparison.OrdinalIgnoreCase) ||
        item.Repo.Contains(query, StringComparison.OrdinalIgnoreCase) ||
        item.Version.Contains(query, StringComparison.OrdinalIgnoreCase) ||
        item.Summary.Contains(query, StringComparison.OrdinalIgnoreCase) ||
        (item.PreviewOnly && item.Status.Contains(query, StringComparison.OrdinalIgnoreCase)) ||
        item.NotesText.Contains(query, StringComparison.OrdinalIgnoreCase);

    private static bool Same(string left, string right) =>
        string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    // ---------------------------------------------------------------- 层级

    private void PreviewScroll(object? sender, ScrollViewerViewChangingEventArgs args) => PreviewInvalidated?.Invoke();

    private void EnterVersions(string repo)
    {
        var target = _repositories.FirstOrDefault(item => Same(item.Repo, repo));
        if (target is null)
            return;
        _pendingFocus = null;
        _versionRepo = target.Repo;
        // 点开这个仓库 = 已读：快照写回，回到仓库页时 New 就不再亮。写在换层之前，
        // 换层那次 Rebuild 拿到的已经是消掉标记的列表。
        MarkRepositoryRead(target.Repo);
        SwitchLevel(Level.Versions, forward: true);
    }

    private void ExitVersions()
    {
        if (_level != Level.Versions)
            return;
        SwitchLevel(Level.Repositories, forward: false);
    }

    /// <summary>
    /// 切层：先换数据再播进场动画。这样动画期间键盘已经作用在新列表上，
    /// 不会出现"动画没播完按键没反应"的空窗。
    /// </summary>
    private void SwitchLevel(Level level, bool forward)
    {
        if (_level == level)
            return;

        // 仓库简介的搜索词不适用于版本列表，反之亦然。
        ResetSearchState();
        _level = level;
        if (FindScroller(List) is { } scroller)
        {
            scroller.ViewChanging -= PreviewScroll;
            scroller.ViewChanging += PreviewScroll;
        }
        _expandedNotesKeys.Clear();
        ApplyLevelChrome();
        Rebuild(switchingLevel: true);
        FocusList();
        AnimateLevel(forward);
        // 换层：进版本列表是「按下」（selected），退回来是「返回」（back）。
        // select 留给同层移动选中项（品牌筛选那种），别在换层时混着发两声。
        SoundRequested?.Invoke(this, forward ? "selected" : "back");
    }

    /// <summary>面包屑只在构建日期页出现。</summary>
    private void ApplyLevelChrome()
    {
        bool versions = _level == Level.Versions;
        BackButton.Visibility = versions ? Visibility.Visible : Visibility.Collapsed;
        CustomRepositoryButton.Visibility = versions ? Visibility.Collapsed : Visibility.Visible;
        CustomRepositoryButton.Content = _text?.Get("customRepository") ?? string.Empty;

        string back = _text?.Get("repositoryPickerBack") ?? string.Empty;
        if (versions)
        {
            var repository = _repositories.FirstOrDefault(repo => Same(repo.Repo, _versionRepo));
            string title = repository?.Title(_text?.Language ?? "zh-CN") ?? _versionRepo;
            BackLabel.Text = $"{back} · {title}";
            AutomationProperties.SetName(BackButton, $"{back} · {title}");
            return;
        }

        BackLabel.Text = string.Empty;
        AutomationProperties.SetName(BackButton, back);
    }

    private static KeySpline CreateFluentSpline() => new()
    {
        ControlPoint1 = new Windows.Foundation.Point(0.1, 0.9),
        ControlPoint2 = new Windows.Foundation.Point(0.2, 1.0),
    };

    private void AnimateLevel(bool forward)
    {
        _levelStoryboard?.Stop();
        _levelStoryboard = null;

        if (ReduceMotion)
        {
            LevelHost.Opacity = 1;
            LevelMotion.X = 0;
            return;
        }

        double fromX = forward ? LevelSlideDistance : -LevelSlideDistance;
        LevelHost.Opacity = 0;
        LevelMotion.X = fromX;

        var duration = TimeSpan.FromMilliseconds(260);
        var storyboard = new Storyboard();

        var fade = new DoubleAnimationUsingKeyFrames();
        fade.KeyFrames.Add(new DiscreteDoubleKeyFrame { KeyTime = TimeSpan.Zero, Value = 0 });
        fade.KeyFrames.Add(new SplineDoubleKeyFrame
        {
            KeyTime = TimeSpan.FromMilliseconds(210),
            Value = 1,
            KeySpline = CreateFluentSpline(),
        });
        Storyboard.SetTarget(fade, LevelHost);
        Storyboard.SetTargetProperty(fade, "Opacity");
        storyboard.Children.Add(fade);

        var slide = new DoubleAnimationUsingKeyFrames();
        slide.KeyFrames.Add(new DiscreteDoubleKeyFrame { KeyTime = TimeSpan.Zero, Value = fromX });
        slide.KeyFrames.Add(new SplineDoubleKeyFrame
        {
            KeyTime = duration,
            Value = 0,
            KeySpline = CreateFluentSpline(),
        });
        Storyboard.SetTarget(slide, LevelMotion);
        Storyboard.SetTargetProperty(slide, "X");
        storyboard.Children.Add(slide);

        storyboard.Completed += (_, _) =>
        {
            if (Stopping) return;
            LevelHost.Opacity = 1;
            LevelMotion.X = 0;
        };
        _levelStoryboard = storyboard;
        storyboard.Begin();
    }

    // ---------------------------------------------------------------- 搜索

    private void SearchToggle_Click(object sender, RoutedEventArgs args)
    {
        if (_searchOpen)
            CollapseSearch();
        else
            OpenSearch();
    }

    /// <summary>点搜索图标：搜索框在原位向左展开，盖住分类下拉，并立刻接管焦点。</summary>
    private void OpenSearch()
    {
        if (_searchOpen)
            return;
        _pendingFocus = null;
        _searchOpen = true;
        SearchGlyph.Glyph = CollapseGlyphCode;
        BrandCombo.Visibility = Visibility.Collapsed;
        SearchBox.Visibility = Visibility.Visible;
        AnimateSearch(opening: true);
        DeferFocus(SearchBox, FocusState.Programmatic);
        SoundRequested?.Invoke(this, "select");
    }

    /// <summary>Esc / Enter / 再点图标：收回搜索框，清掉查询恢复完整列表。</summary>
    private void CollapseSearch()
    {
        if (!_searchOpen)
            return;

        ResetSearchState();
        AnimateSearch(opening: false);
        Rebuild();
        DeferFocus(SearchToggle, FocusState.Keyboard);
        SoundRequested?.Invoke(this, "back");
    }

    // 换层时由调用方负责重建列表、移交焦点和播放音效。
    private void ResetSearchState()
    {
        if (!_searchOpen)
            return;

        _searchOpen = false;
        _searchStoryboard?.Stop();
        _searchStoryboard = null;
        SearchBox.Text = string.Empty;
        SearchGlyph.Glyph = SearchGlyphCode;
        SearchBox.Visibility = Visibility.Collapsed;
        BrandCombo.Visibility = Visibility.Visible;
    }

    private void AnimateSearch(bool opening)
    {
        _searchStoryboard?.Stop();
        _searchStoryboard = null;

        if (ReduceMotion)
        {
            SearchBox.Opacity = 1;
            SearchMotion.X = 0;
            return;
        }

        var duration = TimeSpan.FromMilliseconds(opening ? 180 : 140);
        var easing = new CubicEase { EasingMode = EasingMode.EaseOut };
        var storyboard = new Storyboard { FillBehavior = FillBehavior.Stop };

        var fade = new DoubleAnimation
        {
            From = 0,
            To = 1,
            Duration = duration,
            EasingFunction = easing,
        };
        // 收起时搜索框已折叠，淡入重新可见的显卡筛选框。
        Storyboard.SetTarget(fade, opening ? SearchBox : BrandCombo);
        Storyboard.SetTargetProperty(fade, "Opacity");
        storyboard.Children.Add(fade);

        if (opening)
        {
            var slide = new DoubleAnimation
            {
                From = SearchExpandFrom,
                To = 0,
                Duration = duration,
                EasingFunction = easing,
            };
            Storyboard.SetTarget(slide, SearchMotion);
            Storyboard.SetTargetProperty(slide, "X");
            storyboard.Children.Add(slide);
        }
        _searchStoryboard = storyboard;
        storyboard.Begin();
    }

    private void SearchBox_KeyDown(object sender, KeyRoutedEventArgs args)
    {
        switch (args.Key)
        {
            case Windows.System.VirtualKey.Down:
                args.Handled = true;
                FocusList();
                return;
            case Windows.System.VirtualKey.Enter:
                args.Handled = true;
                if (CurrentItem() is { } item)
                {
                    Activate(item);
                }
                else if (_items.Count > 0)
                {
                    // 只有预告命中时保留搜索结果，回车只展开简介。
                    Activate(_items[0]);
                }
                else
                {
                    // 无匹配时保留关键字供用户修改，避免误敲回车瞬间清空搜索词。
                    SoundRequested?.Invoke(this, "back");
                    ShowSelectionWarning(PickerText("repositoryPickerNoMatch", "未找到匹配条目，可修改关键词或按 Esc 清除"));
                }
                return;
        }
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs args)
    {
        if (!_searchOpen || _rebuilding || _text is null)
            return;
        string? previous = (List.SelectedItem as LauncherRepositoryPickerItem)?.Key;
        Rebuild();
        RestoreSelection(previous);
    }

    // ---------------------------------------------------------------- 键盘

    private void Panel_KeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (_closing)
            return;

        object? focused = FocusManager.GetFocusedElement(XamlRoot);
        bool inSearchBox = ReferenceEquals(focused, SearchBox);
        bool onListRow = focused is ListViewItem;
        bool inList = onListRow || IsDescendantOf(focused, List);
        // 底栏的两个按钮（刷新 / 自定义仓库）：面板是一层独立焦点域，方向键不能把他们带出去。
        bool inFooter = ReferenceEquals(focused, RefreshButton) || ReferenceEquals(focused, CustomRepositoryButton);

        switch (args.Key)
        {
            // 列表第一次处理 ↑↓ 的是 ListView 自己；这里把事件吃掉，是为了到边界之后
            // 焦点不要顺着空间导航跑出面板（跑到外壳按钮上，键盘链路就断了）。
            case Windows.System.VirtualKey.Up:
            case Windows.System.VirtualKey.Down:
                if (inList)
                    _pendingFocus = null;
                if (inList && args.Key == Windows.System.VirtualKey.Down && args.KeyStatus.IsMenuKeyDown)
                {
                    args.Handled = true;
                    ToggleCurrentItemDetails();
                    return;
                }
                if (inList)
                    args.Handled = true;
                else if (inFooter)
                {
                    // 底栏下面没有别的东西：↑ 回到列表，↓ 就地吃掉，免得焦点顺着空间导航飘出面板。
                    args.Handled = true;
                    if (args.Key == Windows.System.VirtualKey.Up)
                        FocusList();
                }
                return;
            case Windows.System.VirtualKey.I:
                if (!inSearchBox && inList)
                {
                    args.Handled = true;
                    ToggleCurrentItemDetails();
                }
                return;
            // 列表一屏放不下十来个仓库，却没有翻页键：PageUp/PageDown/Home/End 以前完全没接，
            // 一百多个仓库只能一格一格按方向键挪。这里按"一屏"移动选中项并滚到可见。
            case Windows.System.VirtualKey.PageUp:
            case Windows.System.VirtualKey.PageDown:
            case Windows.System.VirtualKey.Home:
            case Windows.System.VirtualKey.End:
                if (inList)
                {
                    _pendingFocus = null;
                    args.Handled = true;
                    MoveSelectionByKey(args.Key);
                }
                return;
            case Windows.System.VirtualKey.Escape:
                args.Handled = true;
                GoBack();
                return;
            case Windows.System.VirtualKey.Back:
                // 退格在文本框里是删字，不拦。
                if (inSearchBox)
                    return;
                args.Handled = true;
                GoBack();
                return;
            case Windows.System.VirtualKey.Left:
                if (inSearchBox)
                    return;
                if (inFooter)
                {
                    // 底栏是最左/最右的两格：横向不再换格，吃掉按键别让焦点离开面板。
                    args.Handled = true;
                    return;
                }
                if (_level == Level.Versions)
                {
                    args.Handled = true;
                    GoBack();
                    return;
                }
                // 仓库页的 ← 没有上一层，只吃掉，别让它把焦点带走。
                if (inList)
                    args.Handled = true;
                return;
            case Windows.System.VirtualKey.Right:
                if (inFooter)
                {
                    args.Handled = true;
                    return;
                }
                if (!onListRow || _level != Level.Repositories)
                    return;
                args.Handled = true;
                if (CurrentItem() is { } item)
                    Activate(item);
                return;
        }
    }

    private void ToggleCurrentItemDetails()
    {
        if (CurrentItem() is not { } item)
            return;
        var container = List.ContainerFromItem(item) as ListViewItem;
        if (_level == Level.Repositories && !string.IsNullOrWhiteSpace(item.Summary))
            ToggleSummary(item, container);
        else if (_level == Level.Versions && item.Notes.Count > 0)
            ToggleNotes(item, container);
    }

    /// <summary>焦点是否在面板里（外壳用它判断 Esc 该不该关面板）。</summary>
    internal bool IsFocusWithin(object? focused) => IsDescendantOf(focused, this);

    private static bool IsDescendantOf(object? focused, DependencyObject ancestor)
    {
        if (focused is not DependencyObject node)
            return false;
        while (node is not null)
        {
            if (ReferenceEquals(node, ancestor))
                return true;
            node = VisualTreeHelper.GetParent(node);
        }
        return false;
    }

    /// <summary>← / Esc / 面包屑：构建日期页回到仓库页，仓库页直接关面板。</summary>
    internal void GoBack()
    {
        if (_searchOpen)
        {
            CollapseSearch();
            return;
        }
        if (_level == Level.Versions)
        {
            // 退出日期页：SwitchLevel 已经发过 "back"，这里不再补一声。
            ExitVersions();
            return;
        }
        RequestBack();
    }

    private void List_SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        // A disabled ListViewItem would also disable its update and uninstall buttons.
        // Keep those controls reachable, but never move the selection marker to a blocked build.
        if (!_rebuilding && List.SelectedItem is LauncherRepositoryPickerItem { RequiresLauncherUpdate: true })
        {
            List.SelectedItem = args.RemovedItems.OfType<LauncherRepositoryPickerItem>()
                .FirstOrDefault(previous => !previous.RequiresLauncherUpdate && _items.Contains(previous));
            return;
        }
        SyncSelectedItemState();
        if (_selectionWarningShown && _refreshFailure is null)
            UpdateFooter();
    }

    private void SyncSelectedItemState()
    {
        var selected = List.SelectedItem as LauncherRepositoryPickerItem;
        foreach (var item in _items)
            item.IsSelected = ReferenceEquals(item, selected);
    }

    /// <summary>Enter / Space / 单击都走这里：仓库页往下钻，构建日期页提交选择。</summary>
    private void List_ItemClick(object sender, ItemClickEventArgs args)
    {
        if (args.ClickedItem is LauncherRepositoryPickerItem item)
            Activate(item);
    }

    private void Activate(LauncherRepositoryPickerItem item)
    {
        if (item.PreviewOnly)
        {
            if (_level == Level.Repositories && item.Summary.Length > 0)
                ToggleSummary(item, List.ContainerFromItem(item) as ListViewItem);
            return;
        }
        if (_level == Level.Repositories)
        {
            EnterVersions(item.Repo);
            return;
        }

        if (item.RequiresLauncherUpdate)
        {
            ShowSelectionWarning(item.LauncherRequirement);
            return;
        }
        if (_cachedListing && !item.Installed)
        {
            UpdateFooter();
            return;
        }
        if (!item.Installed && !item.Deployable)
        {
            SoundRequested?.Invoke(this, "back");
            ShowSelectionWarning(item.Retired
                ? PickerText("repositoryPickerRetiredUnavailable", "该版本已下架且本地未安装，无法选择")
                : PickerText("repositoryPickerUnavailable", "该版本暂无可用下载包，无法选择"));
            return;
        }
        if (_committed)
            return;
        _committed = true;
        ChooseBuild(item.Repo, item.Version, dismiss: true);
    }

    private void BackButton_Click(object sender, RoutedEventArgs args) => GoBack();

    private void CustomRepositoryButton_Click(object sender, RoutedEventArgs args)
    {
        if (_closing)
            return;
        Dismiss(immediate: true);
        CustomRepositoryRequested?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// 重新拉取仓库目录。按钮在仓库页底部（「自定义仓库」左边），刷新中自己禁用并换成进度环。
    /// 音效只发 <see cref="SoundRequested"/>（selected = 按下），由主窗口统一播。
    /// </summary>
    private async void RefreshButton_Click(object sender, RoutedEventArgs args)
    {
        if (_fetching || _closing)
            return;
        SoundRequested?.Invoke(this, "selected");
        await FetchRepositoriesAsync();
    }

    private LauncherRepositoryPickerItem? CurrentItem()
    {
        if (List.SelectedItem is LauncherRepositoryPickerItem selected)
            return selected;
        return _items.FirstOrDefault(item => !item.PreviewOnly && !item.RequiresLauncherUpdate);
    }

    private void FocusList()
    {
        if (_items.Count == 0)
            return;
        if (List.SelectedItem is not LauncherRepositoryPickerItem)
            List.SelectedItem = _items.FirstOrDefault(item => !item.PreviewOnly && !item.RequiresLauncherUpdate);
        DeferFocus(List, FocusState.Programmatic);
    }

    /// <summary>
    /// PageUp / PageDown / Home / End：按「一屏能放几行」移动选中项，并把它滚进可见区。
    /// 之前这几个键完全没人接，一百多个仓库只能一格一格按方向键。
    /// </summary>
    private void MoveSelectionByKey(Windows.System.VirtualKey key)
    {
        if (_items.Count == 0)
            return;

        int current = List.SelectedItem is LauncherRepositoryPickerItem selected
            ? Math.Max(0, _items.IndexOf(selected))
            : 0;
        int page = Math.Clamp(VisibleRowCount(), 3, 30);
        int target = key switch
        {
            Windows.System.VirtualKey.Home => 0,
            Windows.System.VirtualKey.End => _items.Count - 1,
            Windows.System.VirtualKey.PageUp => current - page,
            _ => current + page,
        };
        target = Math.Clamp(target, 0, _items.Count - 1);
        if (target == current && key is Windows.System.VirtualKey.PageUp or Windows.System.VirtualKey.PageDown)
            return;

        var targetItem = _items[target];
        List.SelectedItem = targetItem;
        List.ScrollIntoView(targetItem, ScrollIntoViewAlignment.Leading);
        DeferFocus(List, FocusState.Keyboard);
    }

    internal void SetDockAnchor(double width, double rightMargin, double bottomGap = 0, double? top = null)
    {
        if (_useManualPicker) return;
        if (width > 0)
            _anchorWidth = width;
        if (rightMargin >= 0)
            _anchorRightMargin = rightMargin;
        _anchorBottomGap = bottomGap;
        _anchorTop = top;
        FitSheetToWindow();
    }

    internal (Brush? Accent, Brush? Soft, Brush? Muted) ShareSheetAppearance(Border peer, Grid scrim)
    {
        if (_useManualPicker) return default;
        scrim.Background = ScrimTint;
        void Bind(DependencyProperty property, string path) => peer.SetBinding(property,
            new Microsoft.UI.Xaml.Data.Binding { Source = Sheet, Path = new PropertyPath(path) });
        Bind(Border.BackgroundProperty, nameof(Border.Background));
        Bind(Border.BorderBrushProperty, nameof(Border.BorderBrush));
        Bind(Border.BorderThicknessProperty, nameof(Border.BorderThickness));
        Bind(Border.CornerRadiusProperty, nameof(Border.CornerRadius));
        return ((Brush)Resources["PanelAccentBrush"], (Brush)Resources["PanelAccentSoftBrush"], (Brush)Resources["PanelMutedBrush"]);
    }

    private void FitSheetToWindow()
    {
        if (Stopping) return;
        double targetWidth = Math.Max(_anchorWidth, MinPreferredSheetWidth);
        double right = _anchorRightMargin - (targetWidth - _anchorWidth);
        new LauncherPickerDock(right, _anchorBottomGap, _anchorTop).Arrange(this, Sheet, targetWidth);
        if (Visibility == Visibility.Visible && !_closing)
            ScheduleSheetHeightSync(animate: false);
    }

    /// <summary>
    /// 按当前列表内容量异步测量浮窗理想高度，并用 Fluent 2 贝塞尔曲线平滑缩放。
    /// 合并同一帧内多次 Rebuild/展开请求，避免抖动。
    /// </summary>
    private void ScheduleSheetHeightSync(bool animate, double pendingDelta = 0)
    {
        if (Visibility != Visibility.Visible || _closing)
            return;
        if (Math.Abs(pendingDelta) >= 1)
        {
            ++_heightSyncGeneration;
            double targetNow = MeasureDesiredSheetHeight(pendingDelta);
            AnimateSheetHeight(targetNow, animate);
            return;
        }
        _animateQueuedHeight = animate;
        if (_heightSyncQueued)
            return;
        int generation = ++_heightSyncGeneration;
        _heightSyncQueued = true;
        QueueAfterLayout(() =>
        {
            _heightSyncQueued = false;
            if (Visibility != Visibility.Visible || _closing)
                return;
            if (generation != _heightSyncGeneration)
            {
                ScheduleSheetHeightSync(_animateQueuedHeight);
                return;
            }
            double targetHeight = MeasureDesiredSheetHeight(0);
            AnimateSheetHeight(targetHeight, _animateQueuedHeight);
        });
    }

    private double MeasureDesiredSheetHeight(double pendingDelta)
    {
        if (Math.Abs(pendingDelta) < 1)
        {
            try
            {
                SheetContentGrid.UpdateLayout();
            }
            catch (Exception error) when (error is InvalidOperationException or ArgumentException)
            {
            }
        }

        double maxHeight = Sheet.MaxHeight > 180 ? Sheet.MaxHeight : 520;
        double chromeHeight = 2 + 16; // Sheet 上下边框 2px + SheetContentGrid 上下内边距 16px
        if (BackButton.Visibility == Visibility.Visible)
            chromeHeight += BackButton.ActualHeight > 0 ? BackButton.ActualHeight + 5 : 27;
        chromeHeight += FilterBar.ActualHeight > 0 ? FilterBar.ActualHeight + 6 : 36;
        chromeHeight += FooterBar.ActualHeight > 0 ? FooterBar.ActualHeight + 5 : 40;

        double contentHeight;
        if (_items.Count == 0)
        {
            contentHeight = Math.Max(84, EmptyText.ActualHeight + 44);
        }
        else
        {
            var scroller = FindScroller(List);
            // ScrollViewer.ExtentHeight 在内容少于视口时会被拉伸成 ViewportHeight，导致短列表无法收缩；
            // 仅在真正有溢出（ScrollableHeight > 1）时用 ExtentHeight，否则直接汇总已实例化子项的真实总高度。
            if (scroller is not null && scroller.ScrollableHeight > 1 && scroller.ExtentHeight > 4)
            {
                contentHeight = scroller.ExtentHeight + 6;
            }
            else if (MeasureRealizedItemsHeight() is > 4 and double realized)
            {
                contentHeight = realized + List.Padding.Top + List.Padding.Bottom + 4;
            }
            else
            {
                contentHeight = _level == Level.Versions
                    ? _items.Count * 62 + 8
                    : _items.Count * 66 + (_isGroupedView ? 48 : 8);
            }
            contentHeight = Math.Max(48, contentHeight + pendingDelta);
        }

        return Math.Clamp(Math.Ceiling(chromeHeight + contentHeight), 156, maxHeight);
    }

    private double MeasureRealizedItemsHeight()
    {
        if (List.ItemsPanelRoot is not Panel panel || panel.Children.Count == 0)
            return 0;

        double total = 0;
        foreach (UIElement child in panel.Children)
        {
            if (child is not FrameworkElement element || element.Visibility != Visibility.Visible)
                continue;
            double itemHeight = element.ActualHeight > 0 ? element.ActualHeight : element.DesiredSize.Height;
            total += itemHeight + element.Margin.Top + element.Margin.Bottom;
        }
        return total;
    }

    private void AnimateSheetHeight(double targetHeight, bool animate)
    {
        double currentHeight = Sheet.ActualHeight > 0
            ? Sheet.ActualHeight
            : double.IsNaN(Sheet.Height) ? targetHeight : Sheet.Height;

        StopSheetHeightAnimation();
        Sheet.Height = currentHeight;

        if (!animate || ReduceMotion || Visibility != Visibility.Visible || _closing
            || currentHeight <= 0 || Math.Abs(currentHeight - targetHeight) < 2)
        {
            Sheet.Height = targetHeight;
            return;
        }

        int generation = _heightSyncGeneration;
        var storyboard = new Storyboard();
        var anim = new DoubleAnimationUsingKeyFrames
        {
            EnableDependentAnimation = true,
        };
        anim.KeyFrames.Add(new DiscreteDoubleKeyFrame { KeyTime = TimeSpan.Zero, Value = currentHeight });
        anim.KeyFrames.Add(new SplineDoubleKeyFrame
        {
            KeyTime = TimeSpan.FromMilliseconds(260),
            Value = targetHeight,
            KeySpline = CreateFluentSpline(),
        });
        Storyboard.SetTarget(anim, Sheet);
        Storyboard.SetTargetProperty(anim, "Height");
        storyboard.Children.Add(anim);

        storyboard.Completed += (_, _) =>
        {
            if (Stopping || generation != _heightSyncGeneration)
                return;
            StopSheetHeightAnimation();
            Sheet.Height = targetHeight;
        };
        _sheetHeightStoryboard = storyboard;
        storyboard.Begin();
    }

    private void StopSheetHeightAnimation()
    {
        _sheetHeightStoryboard?.Stop();
        _sheetHeightStoryboard = null;
    }

    /// <summary>
    /// 把列表的滚动状态写一行日志：条目数、可视高度、可滚动高度、滚动模式。
    /// 「滚不动」这种报告，光看界面判断不了是没内容可滚、还是模式被禁用、还是事件没进来。
    /// </summary>
    private void LogListScrollState(string reason)
    {
        try
        {
            var scroller = FindScroller(List);
            Engine.LauncherLog.Write("repository",
                $"列表滚动（{reason}）：条目={_items.Count} 列表高={List.ActualHeight:0} " +
                $"视口={scroller?.ViewportHeight:0} 可滚={scroller?.ScrollableHeight:0} " +
                $"模式={scroller?.VerticalScrollMode} 偏移={scroller?.VerticalOffset:0}");
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException)
        {
        }
    }

    private static ScrollViewer? FindScroller(DependencyObject root)
    {
        if (root is ScrollViewer direct)
            return direct;
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            if (FindScroller(VisualTreeHelper.GetChild(root, i)) is { } found)
                return found;
        }
        return null;
    }

    /// <summary>一屏能放几行：拿实际可视高度除以一行的高度，算不出来就按 8 行。</summary>
    private int VisibleRowCount()
    {
        try
        {
            double viewport = List.ActualHeight > 0 ? List.ActualHeight : 322;
            if (_items.Count > 0 && List.ContainerFromItem(_items[0]) is FrameworkElement first && first.ActualHeight > 1)
                return (int)Math.Floor(viewport / first.ActualHeight);
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException)
        {
            // 容器还没生成，用默认值。
        }
        return 8;
    }

    /// <summary>
    /// 面板刚显示或刚换层时，目标控件往往还没进入这一轮布局，立刻 Focus 会被丢掉
    /// （焦点于是掉回外壳，键盘链路就断了）。排到布局之后再接管，失败重试一次。
    /// </summary>
    private void DeferFocus(Control? target, FocusState state, int attempts = 2)
    {
        if (target is null)
            return;
        int generation = _generation;
        QueueAfterLayout(() =>
        {
            if (generation != _generation || Visibility != Visibility.Visible || _closing)
                return;
            if (!target.Focus(state) && attempts > 1)
                DeferFocus(target, state, attempts - 1);
        });
    }

    // ---------------------------------------------------------------- 行渲染

    private void List_ContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        bool version = !args.InRecycleQueue && args.Item is LauncherRepositoryPickerItem { IsVersionItem: true };
        VersionRowChanged?.Invoke(args.ItemContainer, version);
        if (args.InRecycleQueue)
            return;

        // 列表容器和它里面的 ListViewItemPresenter 都是 ListView 动态生成的，主树遍历抓不到，
        // 必须两边同时按设计值登记圆角，选中底纹与焦点框才会跟着变成 8px 圆角（Win10 直角档归零）。
        ApplyRowContainerStyle(args.ItemContainer);
        if (args.Item is LauncherRepositoryPickerItem item)
        {
            AutomationProperties.SetAutomationId(args.ItemContainer, item.AutomationId);
            AutomationProperties.SetName(args.ItemContainer, item.AutomationName);
            SyncRecycledExpandVisuals(args.ItemContainer, item);
        }
    }

    /// <summary>
    /// 列表容器复用时清理上一条残留的展开动画高度/透明度/箭头角度，确保新绑定的条目状态干净。
    /// </summary>
    private void SyncRecycledExpandVisuals(SelectorItem container, LauncherRepositoryPickerItem item)
    {
        if (FindDescendantByName<Grid>(container, "SummaryHost") is { } summaryHost)
        {
            StopAttachedStoryboard(_expandStoryboards, summaryHost);
            summaryHost.Height = double.NaN;
        }
        if (FindDescendantByName<FontIcon>(container, "SummaryChevron") is { } summaryChevron)
        {
            StopAttachedStoryboard(_chevronStoryboards, summaryChevron);
            if (summaryChevron.RenderTransform is RotateTransform r)
                r.Angle = item.SummaryChevronAngle;
        }
        if (FindDescendantByName<Border>(container, "NotesHost") is { } notesHost)
        {
            StopAttachedStoryboard(_expandStoryboards, notesHost);
            notesHost.Height = double.NaN;
            notesHost.Opacity = 1;
            if (notesHost.RenderTransform is TranslateTransform t)
                t.Y = 0;
            notesHost.Visibility = item.NotesExpandedVisibility;
        }
        if (FindDescendantByName<FontIcon>(container, "NotesChevron") is { } notesChevron)
        {
            StopAttachedStoryboard(_chevronStoryboards, notesChevron);
            if (notesChevron.RenderTransform is RotateTransform r)
                r.Angle = item.NotesChevronAngle;
        }
    }

    private void ApplyRowContainerStyle(SelectorItem container)
    {
        var design = new CornerRadius(RowDesignCornerRadius);
        LauncherCornerStyle.Apply(container, Control.CornerRadiusProperty, design);
        if (!ApplyPresenterStyle(container, design))
        {
            RoutedEventHandler? onLoaded = null;
            onLoaded = (s, _) =>
            {
                if (s is SelectorItem loaded)
                {
                    loaded.Loaded -= onLoaded;
                    ApplyPresenterStyle(loaded, design);
                }
            };
            container.Loaded += onLoaded;
        }
    }

    private bool ApplyPresenterStyle(SelectorItem container, CornerRadius design)
    {
        int count = VisualTreeHelper.GetChildrenCount(container);
        bool found = false;
        for (int index = 0; index < count; index++)
        {
            if (VisualTreeHelper.GetChild(container, index) is ListViewItemPresenter presenter)
            {
                LauncherCornerStyle.Apply(presenter, ContentPresenter.CornerRadiusProperty, design);
                // 沿用原生长条，复用 Tint 就地更新的主题画刷，列表复用时也保持同步。
                var accent = (Brush)Resources["PanelAccentBrush"];
                presenter.SelectionIndicatorBrush = accent;
                presenter.SelectionIndicatorPointerOverBrush = accent;
                presenter.SelectionIndicatorPressedBrush = accent;
                found = true;
            }
        }
        return found;
    }

    // ---------------------------------------------------------------- 显卡分类

    private void BuildBrandCombo()
    {
        if (_text is null)
            return;

        _suppressBrandChange = true;
        BrandCombo.Items.Clear();
        BrandCombo.Items.Add(new ComboBoxItem { Content = _text.Get("repositoryBrandAll"), Tag = string.Empty });
        foreach (string brand in LauncherRepositoryBrands.Order)
            BrandCombo.Items.Add(new ComboBoxItem { Content = LauncherRepositoryBrands.LabelOf(brand), Tag = brand });
        BrandCombo.SelectedIndex = IndexOfBrand(_brands.Count == 1 ? _brands.First() : string.Empty);
        AutomationProperties.SetName(BrandCombo, _text.Get("repositoryPickerFilterGpu"));
        _suppressBrandChange = false;
    }

    private int IndexOfBrand(string brand)
    {
        for (int index = 0; index < BrandCombo.Items.Count; index++)
        {
            string tag = (BrandCombo.Items[index] as ComboBoxItem)?.Tag as string ?? string.Empty;
            if (Same(tag, brand))
                return index;
        }
        return 0;
    }

    /// <summary>首次启动按本机显卡品牌勾选；之后一律用用户保存过的选择。</summary>
    private void LoadSavedBrands()
    {
        _brands.Clear();
        try
        {
            foreach (string brand in LauncherRepositoryFilterStore.SelectedBrands)
                _brands.Add(brand);
        }
        catch (Exception error)
        {
            LauncherLog.Write("repository", $"读取仓库品牌筛选失败：{error.GetType().Name} — {error.Message}");
        }
    }

    private void BrandCombo_SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (_suppressBrandChange || _text is null)
            return;

        _pendingFocus = null;
        string brand = (BrandCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? string.Empty;
        _brands.Clear();
        if (brand.Length > 0)
            _brands.Add(brand);

        LauncherRepositoryFilterStore.SaveUserBrands(_brands);
        string? previous = (List.SelectedItem as LauncherRepositoryPickerItem)?.Key;
        Rebuild();
        RestoreSelection(previous);
        SoundRequested?.Invoke(this, "select");
    }

    // ---------------------------------------------------------------- 主题

    /// <summary>把资源字典里的默认画刷就地改色，让模板里的 StaticResource 引用继续有效。</summary>
    private void Tint(string key, Brush source)
    {
        if (Resources.TryGetValue(key, out object? existing) && existing is SolidColorBrush target
            && source is SolidColorBrush solid)
        {
            target.Color = solid.Color;
            return;
        }
        Resources[key] = source;
    }

    /// <summary>把某个语义色按给定不透明度铺成淡底（标签底 / New 标记底）。</summary>
    private static Brush? TintOf(Brush source, byte alpha) => source is SolidColorBrush solid
        ? new SolidColorBrush(Windows.UI.Color.FromArgb(alpha, solid.Color.R, solid.Color.G, solid.Color.B))
        : null;

    private void Scrim_Tapped(object sender, TappedRoutedEventArgs args)
    {
        args.Handled = true;
        // 点遮罩 = 退出面板，和 Esc 同一个手势，同样出声。
        RequestBack();
    }

    // ---------------------------------------------------------------- 打开 / 关闭动画

    private void AnimateSheet(bool opening, int generation)
    {
        // Stop 会还原基础值，反向播放前先保留当前帧。
        double opacity = Scrim.Opacity;
        double sheetOpacity = Sheet.Opacity;
        double offset = SheetMotion.Y;
        double scale = SheetScale.ScaleY;
        _sheetStoryboard?.Stop();
        _sheetStoryboard = null;
        Scrim.Opacity = opacity;
        Sheet.Opacity = sheetOpacity;
        SheetMotion.Y = offset;
        SheetScale.ScaleX = SheetScale.ScaleY = scale;
        LogBackdropState(opening ? "打开动画开始" : "返回主界面动画开始", opening, generation);

        if (ReduceMotion)
        {
            ApplySheetState(opening);
            CompleteSheetAnimation(opening, generation);
            return;
        }

        var storyboard = LauncherButtonMotion.SheetTransition(Sheet, SheetScale, SheetMotion, opening, Scrim);
        storyboard.Completed += (_, _) => CompleteSheetAnimation(opening, generation);
        _sheetStoryboard = storyboard;
        storyboard.Begin();
    }

    private void ApplySheetState(bool open) => LauncherButtonMotion.SetSheetState(Sheet, SheetScale, SheetMotion, open, Scrim);

    private void CompleteSheetAnimation(bool opening, int generation)
    {
        if (Stopping || generation != _generation)
            return;

        _sheetStoryboard?.Stop();
        _sheetStoryboard = null;
        ApplySheetState(opening);
        if (opening)
            return;

        StopSheetHeightAnimation();
        Sheet.Height = double.NaN;
        Sheet.Visibility = Visibility.Collapsed;
        Visibility = Visibility.Collapsed;
        LogBackdropState("返回主界面收尾（折叠）", opening: false, generation);
        _closing = false;
        Dismissed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// 返回主界面时背景闪不闪，取决于「谁在做 alpha 动画」。这行日志留下证据：
    /// 遮罩是不是实色、当前不透明度、面板底板的毛玻璃有没有被动画碰过。
    /// </summary>
    private void LogBackdropState(string stage, bool opening, int generation) =>
        LauncherLog.Write("backdrop",
            $"repository {stage}: opening={opening} gen={generation} panelVisibility={Visibility} " +
            $"scrimOpacity={Scrim.Opacity:0.###} scrimBrush={LauncherPaneDiagnostics.DescribeBrush(Scrim.Background)} " +
            $"sheetBrush={LauncherPaneDiagnostics.DescribeBrush(Sheet.Background)} sheetOpacity={Sheet.Opacity:0.###}");
}
