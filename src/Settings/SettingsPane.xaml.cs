using System.Linq;
using LauncherVI.Engine;
using LauncherVI.Updates;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.System;
using Windows.UI;

namespace LauncherVI;

public sealed partial class SettingsPane : UserControl
{
    private Engine.LauncherUpdateCoordinator _transfers = null!;
    private WindowSettings _access = null!;
    internal void AttachServices(Engine.LauncherUpdateCoordinator transfers, WindowSettings access)
    {
        _transfers = transfers;
        _access = access;
    }
    private Engine.LauncherPresets _presetService = null!;
    internal void BindPanes(WindowSettings settings, GameDirectoryAccess paths, RepositoryAccess repositories,
        Engine.LauncherPortOperation ports, Engine.LauncherUpdateCoordinator updates, Engine.LauncherJobManager jobs,
        Ai.AiProtocolClient.RenewSession renew, OperationReports reports, WorkshopReceivers receivers,
        Func<string, Action<Dictionary<string, string>>, bool> editExtras, Action<LauncherRepositoryPane>? bindCloudSaves = null)
    {
        AiIntegrationControl.Renew = renew;
        _presetService = new(settings.Read, repositories.Read, ports, settings.TryCommit);
        ConnectionSettingsControl.AttachServices(settings);
        _bindSaves = pane =>
        {
            pane.AttachServices(settings, repositories, jobs, updates, ports, reports);
            bindCloudSaves?.Invoke(pane);
        };
        GameDirectoryControl.AttachServices(ports, paths, settings);
        LaunchParamsControl.AttachServices(paths, repositories, settings);
        ModsControl.AttachServices(updates, ports, settings);
        PluginsControl.AttachServices(jobs, ports, settings.Game);
        WorkshopControl.AttachServices(ports, updates, repositories, settings);
        BindWorkshopNotifications(receivers);
        PrecompileControl.AttachServices(jobs, ports, updates, paths, repositories, settings, reports);
        _bindManage = pane => pane.AttachServices(ports, updates, repositories, settings, jobs, new LaunchExtraChoices(editExtras));
        AttachServices(updates, settings);
    }

    /// <summary>转交插件宿主给「插件」页与「小组件」页。</summary>
    internal void AttachPluginHost(LauncherPluginHost host)
    {
        if (_pluginHost is { } previous) previous.NotificationCatalog.Changed -= RefreshNotifications;
        _pluginHost = host;
        if (IsLoaded)
        {
            host.NotificationCatalog.Changed += RefreshNotifications;
            RefreshNotifications();
        }
        PluginsControl.AttachHost(host);
        WorkshopControl.AttachPluginHost(host);
        ModsControl.CompanionWorkshop = WorkshopControl;
        ModsControl.PluginHost = host;
        RebuildPluginWidgetsList();
    }

    /// <summary>各设置子页的音效请求，由主窗口统一播。</summary>
    internal event EventHandler<string>? PluginsSoundRequested
    {
        add
        {
            PluginsControl.SoundRequested += value;
            WorkshopControl.SoundRequested += value;
            ModsControl.SoundRequested += value;
            LaunchParamsControl.SoundRequested += value;
            NotificationSoundRequested += value;
        }
        remove
        {
            PluginsControl.SoundRequested -= value;
            WorkshopControl.SoundRequested -= value;
            ModsControl.SoundRequested -= value;
            LaunchParamsControl.SoundRequested -= value;
            NotificationSoundRequested -= value;
        }
    }

    private bool _highContrast;
    private bool _canEditAccountPreferences;
    private bool _accountLoadDeferred;
    private bool _accountPreferencesReady;
    private bool _accountPreferenceBusy;
    private bool _accountPreferenceLoadPending;
    // 玩家在这张卡上选过、但还没按「保存」：后台刷新此时不能把控件写回服务器上的旧值。
    private bool _accountPreferenceDirty;
    private readonly LauncherFocusFrost _focusFrost = new();
    private readonly Button[] _categories;
    private readonly (Button Button, FontIcon Icon, TextBlock Label, Border Marker)[] _libraryLinks;
    private readonly Control[] _appearanceFields;
    private readonly Border[] _appearanceCards;
    private readonly Control[] _generalAppearanceFields;
    private readonly Border[] _generalAppearanceCards;
    private Control? _returnFocus;
    private Func<string, string> _text = static key => key;
    private LauncherText? _launcherText;
    private bool _reduceMotion;
    private bool SuppressSettingsMotion => _reduceMotion || _highContrast || _appearance.MotionEffects == AppearanceMotionEffects.Speed;
    internal void SetPageMotionSuppressed(bool suppressed)
    {
        _reduceMotion = suppressed;
        if (SuppressSettingsMotion)
        {
            FinishPageTransition();
            StopDialAnimations();
        }
        if (DialOpen) UpdateDialFeather();
        _savesPane?.SetMotionSuppressed(SuppressSettingsMotion);
    }
    private bool _isOpen;
    private bool _isClosing;
    private int _pageTransitionGeneration;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _tabRefreshTimer;
    private Action? _pendingTabRefresh;
    private readonly PageFrameCapture _settingsCapture = new();
    private (double Width, double Height, bool NavigationOnly)? _lastResponsiveLayout;
    private (double Width, double Height)? _lastDetailResponsiveLayout;
    private bool _updatingResponsiveLayout;
    private bool _appearanceReady;
    private bool _trayCloseSyncing;
    private int _animationGeneration;
    private TaskCompletionSource<bool>? _pendingDismissal;
    // 最近一次应用静态文案时使用的词表。文案只在首次打开或词表变化（语言切换）时重设，
    // 后续 Open() 跳过这几百次属性赋值。用委托相等比较而不是引用比较：MainWindow 传进来的
    // 是 `_text.Get` 方法组，每次转换都会新建委托实例，但 Equals 比较的是目标对象 + 方法。
    private Func<string, string>? _categoryTextSource;
    // 已经执行过内容填充的打开代次，避免延后队列与动画完成回调重复填充。
    private int _openContentGeneration = -1;
    private int _selectedIndex = -1;
    private int _lastCategoryIndex;
    private Storyboard? _activeStoryboard;
    private Storyboard? _pageStoryboard;
    private Storyboard? _scaleFieldStoryboard;
    private Storyboard? _aboutStoryboard;
    private Storyboard? _accountStoryboard;
    private Storyboard? _emptyStoryboard;
    private Storyboard? _appearanceStoryboard;
    private bool _scaleFieldShown;
    private string? _nickname;
    private string? _username;
    private string? _uid;
    private ImageSource? _avatar;
    private string? _statusKey;
    private string? _statusTextOverride;
    // 已经排版好的「已登录，有效期至 …」，由主窗口按令牌到期时刻算好传进来。
    private string? _expiresText;
    private bool _pending;
    private bool _authorizationPageReady;
    // 上一次落过的圆角档位：只在真的切换时记一行日志，换主题不该刷屏。
    private bool? _roundedSettingsApplied;
    private LauncherAppearanceSettings _appearance = LauncherAppearanceSettings.Defaults;
    private LauncherAccountPreferencesResponse? _accountPreferences;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _sliderRepeatTimer;

    public ImageSource? AccountAvatarSource => _avatar;
    public string AccountNickname => _nickname ?? string.Empty;
    public string AccountInitials => string.IsNullOrWhiteSpace(_nickname) ? string.Empty : _nickname.Trim()[..1];

    // 两页只在各自首次使用时挂载，切换页面后保留选择、进度和取消逻辑。
    // 游戏运行检查由外壳提供，卸载仓库时无须先创建存档页。
    private Func<bool>? _portInUse;
    private Action<LauncherRepositoryPane> _bindSaves = null!;
    private Action<RepositoryManagePane> _bindManage = null!;
    private LauncherRepositoryPane? _savesPane;
    internal void RefreshCloudSaveAccess() => _savesPane?.RefreshCloudSaveAccess();
    private RepositoryManagePane? _repositoryManagePane;

    private LauncherRepositoryPane EnsureSavesPane()
    {
        if (_savesPane is { } existing) return existing;
        var pane = new LauncherRepositoryPane
        {
            Name = "RepositorySettingsControl",
            Visibility = Visibility.Collapsed,
            PortInUse = _portInUse
        };
        _bindSaves(pane);
        pane.ShareSaveRequested += (root, directory) =>
        {
            OpenWorkshopCategoryFiltered("save");
            WorkshopControl.ShareLocalSave(root, directory);
        };
        ApplySavesPalette(pane);
        ApplySavesLocalization(pane);
        SavesHost.Children.Add(pane);
        return _savesPane = pane;
    }

    private RepositoryManagePane EnsureRepositoryManagePane()
    {
        if (_repositoryManagePane is { } existing) return existing;
        var pane = new RepositoryManagePane
        {
            Name = "RepositoryManageControl",
            Visibility = Visibility.Collapsed,
            PortInUse = _portInUse
        };
        pane.RepositoryStateChanged += (_, _) => _repositoryStateChanged.Publish(EventArgs.Empty);
        pane.RepositoryPickerRequested += (_, _) => RepositoryPickerRequested?.Invoke(this, EventArgs.Empty);
        pane.GameDirectorySettingsRequested += (_, _) => SelectGameDirectoryCategory();
        _bindManage(pane);
        pane.LauncherUpdateRequested += (_, _) => SelectUpdatesCategory();
        pane.BackRequested += (_, _) => BackNavigationRequested?.Invoke(this, EventArgs.Empty);
        pane.ForwardRequested += (_, _) => EnterLevelSoundRequested?.Invoke(this, EventArgs.Empty);
        ApplyRepositoryPalette(pane);
        if (_launcherText is not null) pane.ApplyLocalization(_launcherText);
        // 从仓库选择器直接卸载时设置页仍处于折叠状态，确认窗也需要同一 XamlRoot。
        RepositoryManageHost.Children.Add(pane);
        return _repositoryManagePane = pane;
    }

    internal void BindPortInUse(Func<bool> inUse)
    {
        _portInUse = inUse;
        if (_savesPane is { } saves) saves.PortInUse = inUse;
        if (_repositoryManagePane is { } pane) pane.PortInUse = inUse;
    }

    internal void BindStorageGuard(Func<bool> busy) => GameDirectoryControl.StorageInUse = busy;

    internal void BindShaderCleanup(Func<Task<string>> cleanup)
    {
        GameDirectoryControl.ClearShadersAsync = PrecompileControl.ClearShadersAsync = cleanup;
    }

    internal void SetShaderCleanupBusy(bool busy)
    {
        GameDirectoryControl.SetCleanupBusy(busy);
        PrecompileControl.SetCleanupBusy(busy);
    }

    internal void RefreshCrashDumps() => GameDirectoryControl.RefreshCrashDumps();

    public SettingsPane()
    {
        InitializeComponent();
        _closeAccentEditor = LauncherAccentPicker.Attach(WallpaperAccentButton, WallpaperAccentSampleButton,
            WallpaperAccentEditor, CurrentWallpaperAccent, color => SetWallpaperAccent(AccentHex(color)),
            key => _text(key), () => _personalizationTheme.Rounded);
        LauncherSearchTheme.Apply(NavSearchBox, (Brush)Resources["AccentStrongBrush"],
            (Brush)Resources["LineBrush"], highContrast: false, (Brush)Resources["AccentBrush"]);
        HomeBlur.Unloaded += (_, _) => ReleaseHomeBlur();
        RegisterPropertyChangedCallback(VisibilityProperty, (_, _) =>
        {
            if (Visibility == Visibility.Collapsed)
            {
                ReleaseHomeBlur();
                if (NavSearchBox is not null && NavSearchBox.Text.Length > 0)
                    NavSearchBox.Text = string.Empty;
            }
        });
        GameDirectoryControl.UninstallStorageVersion = entry => EnsureRepositoryManagePane().RemoveAnalyzedVersionAsync(entry);
        PrecompileControl.ManageStorageRequested += (_, _) => SelectGameDirectoryCategory();
        ConnectionSettingsControl.OpenUpdateSourcesRequested += (_, _) =>
        {
            SelectUpdatesCategory();
            UpdateControl.ExpandOptions();
        };
        // 「更新」面板只发出意图，真正的检查 / 安装仍由外壳执行；事件名与外壳订阅保持不变。
        UpdateControl.CheckRequested += (_, _) => UpdateCheckRequested?.Invoke(this, EventArgs.Empty);
        UpdateControl.InstallRequested += (_, _) => UpdateInstallRequested?.Invoke(this, EventArgs.Empty);
        UpdateControl.SourcePreferenceChanged += (_, pref) =>
        {
            UpdateSourcePreferenceChanged?.Invoke(this, pref);
            ConnectionSettingsControl.RefreshUpdateSourceSummary();
        };
        UpdateControl.UpdateModeChanged += (_, mode) =>
        {
            UpdateModeChanged?.Invoke(this, mode);
            ConnectionSettingsControl.RefreshUpdateSourceSummary();
        };
        InitializeUpdateCenter();
        PluginsControl.BrowsePluginsRequested += () => OpenWorkshopCategoryFiltered("plugin");
        WorkshopControl.ThemeSetActiveRequested += ThemeStoreSetActiveRequested;
        WorkshopControl.ThemeRemoveRequested += RequestThemeRemoval;
        WorkshopControl.BrowseThemesRequested += () => OpenWorkshopCategoryFiltered("theme");
        WorkshopControl.ImportThemeRequested += () => ThemePackInstallRequested?.Invoke(this, EventArgs.Empty);
        WorkshopControl.OpenPluginsRequested += (_, _) => SelectPluginsCategory();
        WorkshopControl.OpenRepositoryPickerRequested += repo => WorkshopRepositoryPickerRequested?.Invoke(repo);
        LaunchParamsControl.IsPageActive = () => IsOpenAndActive && LaunchParamsControl.Visibility == Visibility.Visible;
        WorkshopControl.PresetApplied += (_, _) => LaunchParamsControl.Refresh();
        LaunchParamsControl.SharePresetRequested += async (_, _) =>
        {
            if (!IsOpenAndActive || LaunchParamsControl.Visibility != Visibility.Visible) return;
            OpenWorkshopCategoryFiltered("preset");
            await WorkshopControl.OpenPresetPublishAsync();
        };
        WorkshopControl.CanShowSummary = () => IsOpenAndActive &&
            (WorkshopControl.Visibility == Visibility.Visible || ModsControl.Visibility == Visibility.Visible);
        WorkshopControl.CardMotionAllowed = () => !SuppressSettingsMotion;
        ModsControl.CanShowSync = () => IsOpenAndActive && ModsControl.Visibility == Visibility.Visible;
        ModsControl.StartTransfer = WorkshopControl.StartTransfer;
        ModsControl.RefreshUpdatesAsync = WorkshopControl.RefreshUpdatesAsync;
        Func<bool> CaptureModsPage()
        {
            int page = _pageTransitionGeneration, scope = ModsControl.ScopeGeneration;
            return () => IsOpenAndActive && ModsControl.Visibility == Visibility.Visible &&
                page == _pageTransitionGeneration && scope == ModsControl.ScopeGeneration;
        }
        ModsControl.CheckSelectedAsync = selected => WorkshopControl.ShowModUpdatesAsync(ModsControl.XamlRoot,
            selection: selected, pageActive: CaptureModsPage(), reportActivation: ModsControl.ShowPackStatus);
        ModsControl.CheckUpdateAsync = mod => WorkshopControl.ShowModUpdatesAsync(ModsControl.XamlRoot,
            mod, pageActive: CaptureModsPage(), reportActivation: ModsControl.ShowPackStatus);
        ModsControl.ManagePackAsync = (mod, action) =>
            WorkshopControl.ManageInstalledPackAsync(mod, action, CaptureModsPage(), ModsControl.ShowPackStatus);
        WorkshopControl.TryOpenInstalledConfigAsync = ModsControl.TryOpenInstalledConfigAsync;
        ModsControl.InstalledConfigStatus = WorkshopControl.ShowInstalledConfigStatus;
        ModsControl.OpenWorkshopRequested += (_, _) => OpenWorkshopCategoryFiltered("mod");
        ModsControl.OpenCompanionAsync = id => FocusWorkshopItemAsync("plugin", id);
        ModsControl.OpenRepositoryPickerRequested += repo => WorkshopRepositoryPickerRequested?.Invoke(repo);
        AiIntegrationControl.AccountLoginRequested += (_, _) => SelectAccountCategory();
        // Keep stable identifiers for protocols and deep links. Keyboard order
        // follows the visible navigation groups, not this compatibility table.
        _categories = [GeneralButton, NotificationsButton, AccountButton, PersonalizationButton, WidgetsButton, ConnectionButton,
            GameDirectoryButton, LaunchParamsButton, SavesButton, RepositoryButton, PrecompileButton, UpdatesButton,
            WorkshopButton, ModsButton, PluginsButton, AiIntegrationButton, AboutButton, ThemeManagementButton];
        _libraryLinks = [
            (WorkshopButton, WorkshopIcon, WorkshopText, WorkshopMarker),
            (ModsButton, ModsIcon, ModsText, ModsMarker),
            (PluginsButton, PluginsIcon, PluginsText, PluginsMarker),
            (ThemeManagementButton, ThemeManagementIcon, ThemeManagementText, ThemeManagementMarker)
        ];
        InitializeOverview();
        DialHost.AddHandler(UIElement.RightTappedEvent, new RightTappedEventHandler(Dial_RightTapped), true);
        DialHost.LostFocus += (_, _) => ScheduleDialHide();
        Unloaded += (_, _) => HideDial(immediate: true);
        LauncherButtonMotion.AttachFade(SettingResults);
        LauncherButtonMotion.AttachFade(ResultsHeading);
        LauncherButtonMotion.AttachFade(DetailOptions);
        LauncherButtonMotion.AttachFade(OverviewOptions);
        LauncherButtonMotion.AttachFade(NavSearchEmptyText);
        foreach (var link in _libraryLinks)
            _focusFrost.Attach(link.Button);
        Loaded += (_, _) =>
        {
            if (_pluginHost is not { } host) return;
            host.NotificationCatalog.Changed -= RefreshNotifications;
            host.NotificationCatalog.Changed += RefreshNotifications;
            RefreshNotifications();
        };
        Unloaded += (_, _) =>
        {
            if (_pluginHost is { } host) host.NotificationCatalog.Changed -= RefreshNotifications;
            StopSliderRepeatSound();
            _activeStoryboard?.Stop();
            _activeStoryboard = null;
            CancelPageTransition();
            ReleaseHomeBlur();
            CancelPendingDismissal();
        };
        PluginsControl.FocusButtonCreated += button => _focusFrost.Attach(button);
        PluginsControl.FocusButtonRemoved += button => _focusFrost.Detach(button);
        WorkshopControl.FocusButtonCreated += button => _focusFrost.Attach(button);
        WorkshopControl.FocusButtonRemoved += button => _focusFrost.Detach(button);
        _focusFrost.Attach(LaunchParamsControl.SharePresetButton);
        foreach (var button in WorkshopControl.PresetButtons) _focusFrost.Attach(button);
        foreach (var control in WorkshopControl.SaveButtons) _focusFrost.Attach(control);
        ModsControl.FocusButtonCreated += button => _focusFrost.Attach(button);
        ModsControl.FocusButtonRemoved += button => _focusFrost.Detach(button);
        _focusFrost.Attach(PluginsControl.BrowsePluginsControl);
        _focusFrost.Attach(WorkshopControl.ClearFilterControl);
        _focusFrost.Attach(PluginsControl.InstallButtonControl);
        _focusFrost.Attach(PluginsControl.OpenFolderButtonControl);
        _focusFrost.Attach(BackButton);
        DetailPane.GotFocus += PreferenceField_GotFocus;
        _focusFrost.Attach(DetailSearchButton);
        _focusFrost.Attach(DetailOptions);
        _focusFrost.Attach(OverviewOptions);
        _focusFrost.Attach(AccountActionButton);
        _focusFrost.Attach(OpenAuthorizationButton, isPrimaryAccent: true);
        _focusFrost.Attach(AccountPreferencesSaveButton);
        _focusFrost.Attach(StarScoutAdviceButton);
        _focusFrost.Attach(PortCheckNowButton);
        _focusFrost.Attach(PortUpdateAllButton);
        _focusFrost.Attach(AboutLinkWebsiteButton);
        _focusFrost.Attach(AboutLinkGitHubButton);
        _focusFrost.Attach(AboutLinkGtaHubButton);
        _focusFrost.Attach(AboutLinkChangelogButton);
        _focusFrost.Attach(AboutCopyInfoButton);
        _focusFrost.Attach(WidgetsResetLayoutButton);
        _focusFrost.Attach(WidgetDanmakuSettingsButton);
        _focusFrost.Attach(ThemePackPreviewIntroButton);
        _focusFrost.Attach(ThemePackPreviewLoadingButton);
        _focusFrost.Attach(ThemePackInstallButton);
        _focusFrost.Attach(ThemePackRemoveButton);
        _focusFrost.Attach(ThemePackOpenWorkshopButton);
        _focusFrost.Attach(ThemeLayoutButton);
        LauncherButtonMotion.AttachFade(ThemeLockHint);
        LauncherButtonMotion.AttachFade(WindowStyleLockHint);
        LauncherButtonMotion.AttachFade(LauncherThemeOptions);
        LauncherButtonMotion.AttachFade(MediaPreviewActions);
        LauncherButtonMotion.AttachFade(ThemeStatusBarScaleSection);
        foreach (var button in new[] { WallpaperClearButton,
                     WallpaperImportButton, WallpaperScanButton, WallpaperFilterAllButton, WallpaperFilterSceneButton,
                     WallpaperFilterVideoButton, WallpaperFilterWebButton, WallpaperFilterImageButton })
            _focusFrost.Attach(button);
        // Match tab order on the page and inside its two dialogs.
        _appearanceFields = [BackgroundSummaryButton, ThemeComboBox, WindowStyleComboBox, AnimationSummaryButton, ThemeKeySoundComboBox,
            BackgroundSources, CompactBackgroundSources, ActiveThemePackComboBox, ThemePackInstallButton, ThemePackRemoveButton,
            ThemePackOpenWorkshopButton, ThemeLayoutButton, WallpaperImportButton, WallpaperScanButton, WallpaperClearButton,
            WallpaperDimSlider, WallpaperAccentResetButton, WallpaperAccentButton, WallpaperAccentSampleButton,
            WallpaperFitComboBox, WallpaperFpsComboBox, IntroMotionComboBox, LoadingMotionComboBox,
            PageMotionComboBox, DialogMotionComboBox, ControlMotionComboBox, ThemeStatusBarScaleSlider,
            ThemePackPreviewIntroButton, ThemePackPreviewLoadingButton, MotionEffectsComboBox];
        _appearanceCards = [ThemeCard, WindowStyleCard, ThemeKeySoundCard];
        // 通用页的控件与卡片顺序与 GeneralSettingsContent 一致：
        // 语言 → 窗口比例 → 记住窗口位置 → 界面缩放 → 托盘行为 → 游戏结束后 → 内存清理 → 日志模式 → 一键启动。
        _generalAppearanceFields = [LanguageSelector,
            WindowRatioComboBox, RememberWindowBoundsToggle, UiScaleModeComboBox, UiScaleNumberBox,
            TrayCloseComboBox, GameExitComboBox, MemoryCleanupComboBox, LogModeToggle, OneClickLaunchToggle];
        _generalAppearanceCards = [LanguageCard, WindowRatioCard, RememberWindowBoundsCard, ScaleCard,
            TrayBehaviorCard, GameExitCard, MemoryCleanupCard, LogModeCard, OneClickLaunchCard];
        InitializePanelControls();
        _sliderRepeatTimer = DispatcherQueue.CreateTimer();
        _sliderRepeatTimer.Interval = TimeSpan.FromMilliseconds(50);
        _sliderRepeatTimer.Tick += (_, _) =>
        {
            if (_isOpen && !_isClosing && _selectedIndex == Array.IndexOf(_categories, PersonalizationButton) &&
                XamlRoot is { } root && ReferenceEquals(FindAppearanceField(FocusManager.GetFocusedElement(root)), ThemeStatusBarScaleSlider))
                SliderProgressSoundRequested?.Invoke(this, EventArgs.Empty);
            else
                StopSliderRepeatSound();
        };
        ThemeStatusBarScaleSlider.LostFocus += (_, _) => StopSliderRepeatSound();
        UiScaleNumberBox.Minimum = LauncherAppearanceSettings.MinimumUiScale;
        UiScaleNumberBox.Maximum = LauncherAppearanceSettings.MaximumUiScale;
        AboutPeopleHost.SizeChanged += AboutPeopleHost_SizeChanged;
        AboutPeopleHost.Loaded += (_, _) => RefreshAboutAvatars();
        AboutPeopleHost.Unloaded += (_, _) => CancelAboutAvatars();
        AboutVersionValue.Text = LauncherBuildInfo.DisplayVersion;
        UpdateAboutStaticMetadata();
    }

    public event EventHandler? Dismissed;
    private readonly ModuleEvent<EventArgs> _opened = new();
    private readonly ModuleEvent<EventArgs> _dismissed = new();
    internal IModuleNotifications<EventArgs> Opened => _opened;
    internal IModuleNotifications<EventArgs> ClosedNotifications => _dismissed;
    internal event EventHandler? Closing;
    internal event EventHandler? BackNavigationRequested;
    /// <summary>
    /// 进入二级页（一级分类列表 → 某一页、仓库列表 → 版本列表）。它对应音效里的
    /// 「按下」（selected），不是同层移动选中项用的 select —— 换层和换选中项是两种手势。
    /// </summary>
    internal event EventHandler? EnterLevelSoundRequested;
    internal event EventHandler? SliderProgressSoundRequested;
    public event EventHandler? AccountActionRequested;
    public event EventHandler? AccountPreferencesLoadRequested;
    internal event EventHandler<LauncherAccountPreferenceSelection>? AccountPreferencesSaveRequested;
    internal event EventHandler<bool>? StarScoutConsentChanged;
    internal event EventHandler? StarScoutAdviceRequested;
    public event EventHandler? AuthorizationPageRequested;
    public event EventHandler? UpdateCheckRequested;
    public event EventHandler? UpdateInstallRequested;
    internal event EventHandler<(bool AutoProbe, string PreferredSource)>? UpdateSourcePreferenceChanged;
    internal event EventHandler<string>? UpdateModeChanged;
    private readonly ModuleEvent<LauncherAppearanceSettings> _appearanceChanged = new();
    internal IModuleNotifications<LauncherAppearanceSettings> AppearanceChanged => _appearanceChanged;

    /// <summary>「仓库」页卸载 / 切换版本之后：首页按钮与仓库选择要跟着重算。</summary>
    private readonly ModuleEvent<EventArgs> _repositoryStateChanged = new();
    internal IModuleNotifications<EventArgs> RepositoryStateChanged => _repositoryStateChanged;

    internal Task RequestRetiredVersionUninstallAsync(string repo, string version, Action<string> report)
    {
        FlushPendingAppearance();
        return EnsureRepositoryManagePane().RequestRetiredVersionUninstallAsync(repo, version, report);
    }

    /// <summary>「仓库」页空状态里的「前往选择仓库」：外壳收起本面板并打开首页仓库面板。</summary>
    internal event EventHandler? RepositoryPickerRequested;
    internal IModuleNotifications<WorkshopPane.Transfer?> WorkshopTransferChanged => WorkshopControl.TransferChanged;
    public bool IsOpen => _isOpen;

    /// <summary>
    /// 账号弹幕偏好卡上有没有"玩家选过但还没保存"的改动。外部（插件 / 心跳）刷新拿到新值时要问它：
    /// 玩家手上的选择优先，不能被一次背景刷新悄悄覆盖。
    /// </summary>
    internal bool AccountPreferencesDirty => _accountPreferenceDirty;

    /// <summary>账号弹幕偏好卡此刻是真的显示着（面板开着 + 已登录 + 已读到过一份）。</summary>
    internal bool AccountPreferencesVisible =>
        _isOpen && _nickname is not null && _accountPreferencesReady &&
        AccountPreferencesCard.Visibility == Visibility.Visible;

    private LauncherDanmakuStyle? _accountDanmakuStyle;
    private bool _updatingStarScoutToggle;
    private (LauncherAppearanceSettings Settings, LauncherPalette Palette, LauncherText Text, bool HighContrast, bool SignedIn, LauncherDanmakuStyle? Style)? _pendingAppearance;
    private bool _appearanceFlushQueued;

    internal void SetStarScoutConsent(bool accepted)
    {
        if (StarScoutTelemetryToggle is null)
            return;
        _updatingStarScoutToggle = true;
        try
        {
            StarScoutTelemetryToggle.IsOn = accepted;
        }
        finally
        {
            _updatingStarScoutToggle = false;
        }
    }

    private int _scoutDeviceCount = -1;

    internal void SetStarScoutCount(int count)
    {
        _scoutDeviceCount = count;
        if (StarScoutCountText is null)
            return;
        if (count >= 0)
        {
            StarScoutCountText.Text = string.Format(_text("scoutDevices"), count);
            StarScoutCountText.Visibility = Visibility.Visible;
        }
        else
        {
            StarScoutCountText.Text = string.Empty;
            StarScoutCountText.Visibility = Visibility.Collapsed;
        }
    }

    private void StarScoutAdviceButton_Click(object sender, RoutedEventArgs args)
    {
        EnterLevelSoundRequested?.Invoke(this, EventArgs.Empty);
        StarScoutAdviceRequested?.Invoke(this, EventArgs.Empty);
    }

    private void StarScoutTelemetryToggle_Toggled(object sender, RoutedEventArgs args)
    {
        if (_updatingStarScoutToggle)
            return;
        StarScoutConsentChanged?.Invoke(this, StarScoutTelemetryToggle.IsOn);
    }

    internal void SetAccountDanmakuStyle(LauncherDanmakuStyle? style)
    {
        _accountDanmakuStyle = style;
        UpdateAccountDanmakuStyle();
    }

    private readonly SolidColorBrush _backdropSpeedTint = new();
    private readonly SolidColorBrush _detailSpeedTint = new();
    private readonly SolidColorBrush _navigationSpeedTint = new();
    private bool _backdropIsDark = true;

    private void UpdateBackdropGlassTint()
    {
        if (_usesShellBackground)
        {
            // Keep the tap target, but don't tint the content row independently of the title bar.
            Backdrop.Background = (Brush)Resources["TransparentBrush"];
            return;
        }
        bool fullEffects = !_highContrast && _appearance.MotionEffects == AppearanceMotionEffects.Full;
        BackdropAcrylic.TintOpacity = _highContrast
            ? 1
            : _hasWebWallpaper
                ? (_backdropIsDark ? 0.34 : 0.38)
                : fullEffects
                    ? (_backdropIsDark ? 0.18 : 0.22)
                    : (_backdropIsDark ? 0.40 : 0.44);
        ApplyPaneTint(Backdrop, BackdropAcrylic, _backdropSpeedTint, full: false, opaque: _highContrast);
    }

    private bool _usesShellBackground;
    internal void SetShellBackgroundEnabled(bool enabled)
    {
        if (_usesShellBackground == enabled) return;
        _usesShellBackground = enabled;
        SyncDrawerArtwork();
        ApplyMotionEffects(_appearance.MotionEffects, _highContrast);
    }

    private SunsetTheme? _pageTheme;
    internal void SetPageArtwork(SunsetTheme? theme)
    {
        if (_pageTheme == theme) return;
        _pageTheme = theme;
        SyncDrawerArtwork();
    }

    private void SyncDrawerArtwork()
    {
        // Deep links and the main tabs enter the same drawer. Use the actual
        // section, including Workshop's Mod and Plugin detail views.
        var theme = _isOpen && _usesShellBackground ? _pageTheme : null;
        var section = SectionOf(_selectedIndex);
        HeadlandLight.Background = section == ShellPage.Settings ? theme?.Lantern : null;
        DrawerArtwork.Background = theme is null ? null : section switch
        {
            ShellPage.Workshop => theme.Shipyard,
            ShellPage.Launch => theme.Chart,
            _ => theme.Beacon
        };
        FitDrawerArtwork();
    }

    private const double CompactNavigationWidth = 824;

    private void WorkshopTabs_SizeChanged(object sender, SizeChangedEventArgs args)
    {
        if (_isOpen && InWorkshop) FitDrawerArtwork();
    }

    private void FitDrawerArtwork()
    {
        if (DrawerArtwork.Background is null) return;
        if (InWorkshop)
        {
            // The lit quay occupies the centre-right part of the plate.
            // Keep its left edge beyond the tabs. Mod and Plugin controls
            // span the next row, so the picture must end above that row.
            bool discover = _categories[_selectedIndex] == WorkshopButton;
            if (ActualWidth >= CompactNavigationWidth)
            {
                // Reserve the measured end of the last localized tab, plus
                // breathing room. The ship starts halfway across the plate.
                double clear = 556;
                if (LauncherGroup.Orientation == Orientation.Horizontal && ThemeManagementButton.IsLoaded)
                {
                    double end = ThemeManagementButton.TransformToVisual(PaneChrome)
                        .TransformPoint(new Windows.Foundation.Point(ThemeManagementButton.ActualWidth, 0)).X;
                    clear = Math.Max(clear, end + 20);
                }
                if (ActualWidth - clear >= 114)
                {
                    double inset = Math.Max(0, 2 * clear - ActualWidth);
                    double top = Math.Max(0, 24 - (ActualWidth - inset) * .05);
                    DrawerArtwork.Margin = new Thickness(inset, top, 0, 0);
                    DrawerArtwork.MaxWidth = discover ? 1152 : 728;
                    DrawerArtwork.Opacity = 1;
                    return;
                }
            }

            // When the tabs fill the row, fit the harbour in the space between
            // the count and Select All. Compact navigation has no top row.
            double width = Math.Clamp(ActualWidth - 210, 0, 380);
            double offset = ActualWidth >= CompactNavigationWidth ? 64 : 0;
            DrawerArtwork.Margin = new Thickness(0, offset + 5, width * .24, 0);
            DrawerArtwork.MaxWidth = width;
            DrawerArtwork.Opacity = discover ? .76 : 0;
            return;
        }
        DrawerArtwork.Margin = default;
        DrawerArtwork.MaxWidth = double.PositiveInfinity;
        DrawerArtwork.Opacity = _selectedIndex < 0
            ? Math.Clamp(Math.Min(ActualWidth / 1080, ActualHeight / 608), .40, 1)
            : .35;
    }

    private void ApplyMotionEffects(AppearanceMotionEffects effects, bool highContrast)
    {
        bool useAcrylic = !_usesShellBackground && !highContrast && effects == AppearanceMotionEffects.Full;
        if (!useAcrylic)
            ReleaseHomeBlur();
        else if (_isOpen && !_isClosing)
            EnsureHomeBlur();
        UpdateBackdropGlassTint();
        PaneSurface.BorderThickness = _usesShellBackground ? new Thickness(0) : new Thickness(0, 0, 1, 0);
        if (_usesShellBackground)
        {
            NavigationSurface.Background = DetailPane.Background = (Brush)Resources["TransparentBrush"];
            return;
        }
        ApplyPaneTint(DetailPane, DetailPaneAcrylic, _detailSpeedTint, full: useAcrylic, opaque: true);
        ApplyPaneTint(NavigationSurface, PaneAcrylic, _navigationSpeedTint, full: useAcrylic, opaque: true);
    }

    private static void ApplyPaneTint(Grid surface, AcrylicBrush acrylic, SolidColorBrush tint, bool full, bool opaque)
    {
        if (full)
        {
            if (!ReferenceEquals(surface.Background, acrylic))
                surface.Background = acrylic;
            return;
        }

        tint.Color = opaque ? LauncherPalette.OpaqueSpeedTint(acrylic) : LauncherPalette.SpeedTint(acrylic);
        if (!ReferenceEquals(surface.Background, tint))
            surface.Background = tint;
    }

    private static void ApplyPaneTint(Border surface, AcrylicBrush acrylic, SolidColorBrush tint, bool full, bool opaque)
    {
        if (full)
        {
            if (!ReferenceEquals(surface.Background, acrylic))
                surface.Background = acrylic;
            return;
        }

        tint.Color = opaque ? LauncherPalette.OpaqueSpeedTint(acrylic) : LauncherPalette.SpeedTint(acrylic);
        if (!ReferenceEquals(surface.Background, tint))
            surface.Background = tint;
    }

    internal void ApplyAppearance(LauncherAppearanceSettings settings, LauncherPalette palette, LauncherText text,
        bool highContrast, bool signedIn, LauncherDanmakuStyle? style)
    {
        _pendingProjectPalette = null;
        // Refresh only the open dialog while the wallpaper and its accent settle.
        if (BackgroundDialogOpen && _highContrast == highContrast && _backdropIsDark == palette.IsDark &&
            _launcherText?.Language == text.Language && _appearance.WindowStyle == settings.WindowStyle)
        {
            _appearance = settings;
            _pendingAppearance = (settings, palette, text, highContrast, signedIn, style);
            SetPaletteResources(palette, highContrast);
            _personalizationTheme = LauncherDialogTheme.FromPalette(palette, LauncherCornerStyle.RoundedFor(this));
            UpdateWallpaperControls();
            if (_lastThemeSelection != (settings.ActiveThemePackId, settings.HasWallpaper))
                UpdateThemePackControls();
            UpdateRealizedWallpaperTiles();
            return;
        }
        _appearance = settings;
        ApplyMotionEffects(settings.MotionEffects, highContrast);
        _highContrast = highContrast;
        _text = text.Get;
        _launcherText = text;
        _accountDanmakuStyle = style;

        // 面板未打开时把子页的本地化与调色板重建延后到首帧之后或首次 Open，避免阻塞主窗口首屏渲染。
        if (!_isOpen && Visibility == Visibility.Collapsed)
        {
            _pendingAppearance = (settings, palette, text, highContrast, signedIn, style);
            if (!_appearanceFlushQueued)
            {
                _appearanceFlushQueued = true;
                DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, FlushPendingAppearance);
            }
            return;
        }

        _pendingAppearance = null;
        ApplyAppearanceCore(settings, palette, text, highContrast, signedIn, style);
    }

    private void FlushPendingAppearance()
    {
        _appearanceFlushQueued = false;
        if (_pendingAppearance is not { } pending)
            return;
        _pendingAppearance = null;
        var palette = _pendingProjectPalette ?? pending.Palette;
        _pendingProjectPalette = null;
        ApplyAppearanceCore(pending.Settings, palette, pending.Text,
            pending.HighContrast, pending.SignedIn, pending.Style);
    }

    private void ApplyAppearanceCore(LauncherAppearanceSettings settings, LauncherPalette palette, LauncherText text,
        bool highContrast, bool signedIn, LauncherDanmakuStyle? style)
    {
        _appearance = settings;
        _highContrast = highContrast;
        _text = text.Get;
        _launcherText = text;
        StarScoutAdviceText.Text = text.Get("scoutAdvice");
        AutomationProperties.SetName(StarScoutAdviceButton, StarScoutAdviceText.Text);
        StarScoutTelemetryTitle.Text = text.Get("scoutTitle");
        StarScoutTelemetrySubtitle.Text = text.Get("scoutSettings");
        AutomationProperties.SetName(StarScoutTelemetryToggle, StarScoutTelemetryTitle.Text);
        SetStarScoutCount(_scoutDeviceCount);
        ConnectionSettingsControl.ApplyLocalization(text);
        GameDirectoryControl.ApplyLocalization(text);
        LaunchParamsControl.ApplyLocalization(text);
        PrecompileControl.ApplyLocalization(text);
        ModsControl.ApplyLocalization(text);
        UpdateControl.ApplyLocalization(text);
        WorkshopControl.ApplyLocalization(text);
        PluginsControl.ApplyLocalization(text);
        AiIntegrationControl.ApplyLocalization(text);
        ApplyPortUpdateLocalization();
        ApplyPagePalette(palette, highContrast);
        ApplyRoundedSettings();
        _repositoryManagePane?.ApplyCornerStyle(LauncherCornerStyle.RoundedFor(this));
        // 设置面板三层：完整档保留毛玻璃（按深浅主题调校 TintOpacity / Luminosity / FallbackColor，
        // 避免浅色主题下对透明窗口模糊出浑浊深灰），极速档按同一批参数折算等效压暗实色。
        Color backdropTint = highContrast
            ? palette.Background
            : palette.IsDark
                ? palette.Background
                : LauncherPalette.Mix(palette.Surface, palette.Background, 0.30);
        Color paneTint = highContrast
            ? palette.Surface
            : LauncherPalette.Mix(palette.Surface, palette.Background, palette.IsDark ? 0.14 : 0.10);
        Color detailTint = highContrast
            ? palette.Background
            : LauncherPalette.Mix(palette.Background, palette.Surface, palette.IsDark ? 0.30 : 0.72);
        _backdropIsDark = palette.IsDark;
        BackdropAcrylic.TintColor = backdropTint;
        _backdropBlurBase = backdropTint;
        _homeBlur?.SetBaseColor(_backdropBlurBase);
        BackdropAcrylic.TintLuminosityOpacity = highContrast ? 1 : palette.IsDark ? 0.34 : 0.52;
        BackdropAcrylic.FallbackColor = highContrast
            ? palette.Background
            : WithAlpha(LauncherPalette.Mix(backdropTint, palette.Surface, 0.18), palette.IsDark ? (byte)140 : (byte)168);
        PaneAcrylic.TintColor = paneTint;
        PaneAcrylic.TintOpacity = highContrast ? 1 : palette.IsDark ? 0.84 : 0.82;
        PaneAcrylic.TintLuminosityOpacity = highContrast ? 1 : palette.IsDark ? 0.88 : 0.94;
        PaneAcrylic.FallbackColor = paneTint;
        DetailPaneAcrylic.TintColor = detailTint;
        DetailPaneAcrylic.TintOpacity = highContrast ? 1 : palette.IsDark ? 0.88 : 0.88;
        DetailPaneAcrylic.TintLuminosityOpacity = highContrast ? 1 : palette.IsDark ? 0.92 : 0.96;
        DetailPaneAcrylic.FallbackColor = detailTint;
        ApplyMotionEffects(settings.MotionEffects, highContrast);
        PaneSurface.BorderBrush = (Brush)Resources["LineBrush"];
        DetailPane.BorderBrush = (Brush)Resources["LineBrush"];
        _focusFrost.SetMotionEffects(settings.MotionEffects);
        // 语言 / 调色板变化时文案必须重设，这里显式标记为已应用。
        SetCategoryText();
        UpdateAppearanceLabels();
        UpdateAppearanceControls();
        InvalidateSettingIndex();
        _accountDanmakuStyle = style;
        UpdateAccountDanmakuStyle();
    }

    internal void SetAppearanceSaveFailed(bool failed)
    {
        AppearanceSaveStatus.Text = _text("appearanceSaveUnavailable");
        _saveStatusStoryboard?.Stop();
        _saveStatusStoryboard = null;
        if (_reduceMotion)
        {
            AppearanceSaveStatus.Opacity = failed ? 1 : 0;
            AppearanceSaveStatus.Visibility = failed ? Visibility.Visible : Visibility.Collapsed;
            return;
        }
        if (failed)
            AppearanceSaveStatus.Visibility = Visibility.Visible;
        var animation = new DoubleAnimation { To = failed ? 1 : 0, Duration = TimeSpan.FromMilliseconds(failed ? 220 : 140), EasingFunction = new CubicEase { EasingMode = failed ? EasingMode.EaseOut : EasingMode.EaseIn } };
        Storyboard.SetTarget(animation, AppearanceSaveStatus);
        Storyboard.SetTargetProperty(animation, "Opacity");
        var storyboard = new Storyboard();
        storyboard.Children.Add(animation);
        storyboard.Completed += (_, _) =>
        {
            if (!ReferenceEquals(_saveStatusStoryboard, storyboard))
                return;
            _saveStatusStoryboard = null;
            if (!failed)
                AppearanceSaveStatus.Visibility = Visibility.Collapsed;
            storyboard.Stop();
        };
        _saveStatusStoryboard = storyboard;
        storyboard.Begin();
    }

    private Storyboard? _saveStatusStoryboard;

    internal void SetAccountDetails(string? nickname, string? username, string? uid, ImageSource? avatar, bool pending, bool canEditPreferences, string? statusKey, string? expiresText = null, string? statusTextOverride = null)
    {
        _nickname = Clean(nickname); _username = Clean(username); _uid = Clean(uid); _avatar = avatar;
        // Only the active account supplies a UID. The browser handles its own session.
        WorkshopControl.SetPresetAccount(_uid);
        WorkshopControl.SetSaveAccount(_uid);
        _pending = pending; _statusKey = Clean(statusKey); _statusTextOverride = Clean(statusTextOverride); _expiresText = Clean(expiresText);
        _canEditAccountPreferences = canEditPreferences && _nickname is not null;
        if (_nickname is null)
        {
            _accountPreferences = null;
            _accountPreferencesReady = _accountPreferenceLoadPending = _accountPreferenceBusy = _accountPreferenceDirty = false;
            AccountPreferencesCard.Visibility = AccountBundlesSection.Visibility = Visibility.Collapsed;
            AccountBundleItems.ItemsSource = null;
            AccountTitleListView.ItemsSource = null;
            UpdateAccountDanmakuStyle();
        }
        _accountLoadDeferred = _canEditAccountPreferences && !_accountPreferencesReady && !_accountPreferenceLoadPending;
        RefreshAccountAvailability();
    }

    internal void RefreshAccountAvailability()
    {
        RefreshAccountContent();
        // Only resume a deferred first load. A route change must not overwrite local edits.
        if (!_accountLoadDeferred || !_canEditAccountPreferences || _accountPreferencesReady ||
            _accountPreferenceLoadPending || LauncherOnlineStatus.AccountsDisabled ||
            AccountPreferencesLoadRequested is not { } load)
            return;
        _accountLoadDeferred = false;
        _accountPreferenceLoadPending = true;
        load(this, EventArgs.Empty);
    }

    internal void SetWornRankBadges(LauncherRankBadgeData[] badges)
    {
        AccountRankBadges.ItemsSource = badges;
        AccountRankBadges.Visibility = badges.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        RankValue.Visibility = badges.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    internal void RefreshRankStyles()
    {
        if (_accountPreferencesReady && !_accountPreferenceDirty && !_accountPreferenceBusy && _accountPreferences is { } prefs)
            SetAccountPreferences(prefs, AccountPreferencesStatus.Text);
    }

    internal void SetAccountPreferences(LauncherAccountPreferencesResponse? result, string? status = null)
    {
        // An earlier request can complete after local sign-out or a route change.
        if (_nickname is null) return;
        if (result is null && LauncherOnlineStatus.AccountsDisabled)
        {
            _accountPreferenceLoadPending = false;
            _accountLoadDeferred = _canEditAccountPreferences && !_accountPreferencesReady;
            SetAccountPreferencesSaving(false);
            return;
        }
        if (result is not null)
        {
            _accountPreferences = result;
            var bundles = (result.Bundles ?? Array.Empty<string>()).Select(id => new LauncherPreferenceOption(id, _text(LauncherPreferenceLabels.Bundle(id)!))).ToArray();
            AccountBundleItems.ItemsSource = bundles;
            AccountBundlesLabel.Text = _text("accountBundlesHeading");
            AccountBundlesEmptyText.Text = _text("accountBundlesEmpty");
            AccountBundleItems.Visibility = bundles.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            AccountBundlesEmptyText.Visibility = bundles.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            AccountBundlesSection.Visibility = result.Bundles is null ? Visibility.Collapsed : Visibility.Visible;
            AutomationProperties.SetName(AccountBundleItems, AccountBundlesLabel.Text);
            _accountPreferencesReady = false;
            AccountColorComboBox.ItemsSource = result.Colors.Select(id => new LauncherPreferenceOption(id, _text(LauncherPreferenceLabels.Color(id)))).ToArray();
            AccountTitleModeComboBox.ItemsSource = new[]
            {
                new LauncherPreferenceOption("auto", _text("accountPreferenceAuto")),
                new LauncherPreferenceOption("none", _text("accountPreferenceNone")),
                new LauncherPreferenceOption("custom", _text("accountPreferenceCustom")),
            };
            bool follow = long.TryParse(_uid, out long uid) && Plugins.SponsorBadgePreference.Read(
                _pluginHost?.SettingsFor(PluginStartupPolicy.DanmakuId), uid);
            var titleOptions = LauncherRankBadgeData.Create(result.RankTags, _text,
                Plugins.SponsorBadgePreference.Color(follow, result.Preferences.Color),
                _highContrast, _reduceMotion, _launcherText?.Language);
            AccountTitleListView.ItemsSource = titleOptions;
            AccountColorComboBox.SelectedValue = result.Preferences.Color;
            string mode = result.Preferences.RankTags is null ? "auto" : result.Preferences.RankTags.Length == 0 ? "none" : "custom";
            AccountTitleModeComboBox.SelectedValue = mode;
            AccountTitleListView.SelectedItems.Clear();
            if (result.Preferences.RankTags is { Length: > 0 } selectedRanks)
                foreach (var option in titleOptions.Where(option => selectedRanks.Contains(option.Id, StringComparer.Ordinal)))
                    AccountTitleListView.SelectedItems.Add(option);
            AccountTitleListView.Visibility = mode == "custom" ? Visibility.Visible : Visibility.Collapsed;
            AutomationProperties.SetName(AccountColorComboBox, AccountColorLabel.Text);
            AutomationProperties.SetName(AccountTitleModeComboBox, AccountTitleLabel.Text);
            _accountPreferencesReady = true;
            // 控件刚被服务器上的值整份重写：此刻没有"未保存的改动"。
            _accountPreferenceDirty = false;
            UpdateAccountDanmakuStyle();
            AccountPreferencesCard.Visibility = Visibility.Visible;
        }
        else
        {
            _accountPreferences = null;
            AccountBundleItems.ItemsSource = Array.Empty<LauncherPreferenceOption>();
            AccountBundlesSection.Visibility = Visibility.Collapsed;
        }
        AccountPreferencesStatus.Text = status ?? string.Empty;
        _accountPreferenceLoadPending = false;
        if (result is null && status is not null) AccountPreferencesCard.Visibility = Visibility.Visible;
        _accountPreferenceBusy = false;
        _accountLoadDeferred = false;
        UpdateAccountPreferenceControls();
    }

    internal void SetAccountPreferencesSaving(bool saving, string? status = null)
    {
        _accountPreferenceBusy = saving;
        UpdateAccountPreferenceControls();
        AccountPreferencesStatus.Text = status ?? string.Empty;
    }

    private bool CanEditOnlinePreferences => _canEditAccountPreferences && _accountPreferencesReady &&
        !_accountPreferenceBusy && !LauncherOnlineStatus.AccountsDisabled;

    private void UpdateAccountPreferenceControls()
    {
        bool enabled = CanEditOnlinePreferences;
        AccountColorComboBox.IsEnabled = AccountTitleModeComboBox.IsEnabled = AccountPreferencesSaveButton.IsEnabled = enabled;
        AccountTitleListView.IsEnabled = enabled && AccountTitleModeComboBox.SelectedValue as string == "custom";
    }

    private void AccountPreference_SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (CanEditOnlinePreferences)
            _accountPreferenceDirty = true;
    }

    private void AccountTitleMode_SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        string? mode = AccountTitleModeComboBox.SelectedValue as string;
        bool custom = mode == "custom";
        AccountTitleListView.IsEnabled = custom && CanEditOnlinePreferences;
        AccountTitleListView.Visibility = custom ? Visibility.Visible : Visibility.Collapsed;
        if (CanEditOnlinePreferences)
            _accountPreferenceDirty = true;
    }

    private void AccountTitleListView_SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (CanEditOnlinePreferences && AccountTitleModeComboBox.SelectedValue as string == "custom")
            _accountPreferenceDirty = true;
    }

    private void AccountPreferencesSaveButton_Click(object sender, RoutedEventArgs args)
    {
        if (!CanEditOnlinePreferences || AccountColorComboBox.SelectedValue is not string color ||
            AccountTitleModeComboBox.SelectedValue is not string mode) return;
        string[]? tags = mode switch
        {
            "auto" => null,
            "none" => Array.Empty<string>(),
            "custom" => AccountTitleListView.SelectedItems.OfType<LauncherRankBadgeData>()
                .Select(option => option.Id).Distinct(StringComparer.Ordinal).ToArray(),
            _ => null,
        };
        AccountPreferencesSaveRequested?.Invoke(this, new LauncherAccountPreferenceSelection(color, tags));
    }

    internal void SetAuthorizationPageReady(bool ready)
    {
        _authorizationPageReady = ready;
        RefreshAccountContent();
    }

    private bool IsSettingsDetail => _selectedIndex >= 0 && !InLibrary;
    internal Control SectionFocusTarget => IsSettingsDetail ? BackButton
        : _selectedIndex >= 0 ? _categories[_selectedIndex]
        : BackButton.Visibility == Visibility.Visible ? BackButton : _categories[_lastCategoryIndex];

    internal event Action? ShellBackRequested;
    private bool _openedFromShell;

    public void Open(Control returnFocus, bool reduceMotion, Func<string, string> text, string? initialCategory = null,
        bool shellTransition = false)
    {
        ArgumentNullException.ThrowIfNull(returnFocus); ArgumentNullException.ThrowIfNull(text);
        CancelPendingDismissal();
        if (_openedFromShell != shellTransition)
        {
            _openedFromShell = shellTransition;
            _lastResponsiveLayout = null;
        }
        FlushPendingAppearance();
        if (_pendingProjectPalette is { } current)
        {
            _pendingProjectPalette = null;
            ApplyPagePalette(current, _highContrast);
        }
        CancelPageTransition();
        _personalizationDialog?.Hide();
        var wasVisible = _isOpen;
        _animationGeneration++; _returnFocus = returnFocus; _reduceMotion = reduceMotion; _text = text;
        _isClosing = false;
        _isOpen = true;
        ClearPreferenceNavigation();
        if (shellTransition && string.IsNullOrWhiteSpace(initialCategory))
            NavSearchBox.Text = string.Empty;
        if (string.IsNullOrWhiteSpace(initialCategory))
        {
            _selectedIndex = -1;
        }
        else
        {
            _selectedIndex = Array.FindIndex(_categories,
                button => string.Equals(button.Tag as string, initialCategory, StringComparison.Ordinal));
            if (_selectedIndex < 0)
                _selectedIndex = -1;
            else
                _lastCategoryIndex = _selectedIndex;
        }
        // ── 第一段：准备选中页并切换可见性，让面板立刻开始滑入。
        // 内容填充（分类页 Refresh、列表重建、响应式布局）放到第二段，否则用户
        // 点开设置后要等整棵内容填完才看到面板，表现为「点了没反应，1~2 秒后突然出现」。
        SyncNavigationSection();
        AutomationProperties.SetName(BackButton, _text(_selectedIndex < 0 ? "close" : "back"));
        // 词表没变就不重设这几十处静态文案（纯内存但量大，是打开延迟的一部分）。
        if (!Equals(_categoryTextSource, text))
            SetCategoryText();
        CategoryHeading.Text = _selectedIndex >= 0 ? NavigationLabel(_selectedIndex) : string.Empty;
        var detailVisibility = _selectedIndex >= 0 ? Visibility.Visible : Visibility.Collapsed;
        DetailHost.Visibility = detailVisibility;
        DetailPane.Visibility = detailVisibility;
        // 先只切可见性，让正确的分类页立刻出现（内容在第二段填充）。
        UpdateCategoryVisibility();
        // 响应式布局只做尺寸计算与属性赋值（无 IO、无集合重建），留在第一段
        // 保证滑入距离用的是真实面板宽度。
        UpdateResponsiveLayout();
        if (!wasVisible)
        {
            Visibility = Visibility.Visible;
            RestoreBackdropBrush();
            OverlayRoot.Opacity = 1;
            Backdrop.Opacity = 0;
            PaneTranslation.X = 0;
            DrawerTranslation.X = -(PaneWidth + (DetailPane.Visibility == Visibility.Visible ? DetailWidth : 0));
        }
        int generation = _animationGeneration;
        // 直达某个分类时先把内容建好再滑入：否则面板滑到一半还是空白，
        // 等动画结束才填内容，看起来就像掉帧。无分类的导航页内容很轻，仍走延后填充。
        if (_selectedIndex >= 0)
            ApplyOpenContent(generation, suppressChildEntrance: shellTransition);
        else
            OverviewPrepared?.Invoke();
        Animate(true, generation, shellTransition);
        _opened.Publish(EventArgs.Empty);
        // 用 _animationGeneration 做代次校验，快速开关时旧回调不会写坏新状态。
        if (_selectedIndex < 0)
        {
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Normal,
                () => ApplyOpenContent(generation));
        }
    }

    /// <summary>
    /// 打开设置面板的第二段：填充分类内容、选中态与响应式布局。
    /// 同一代次只执行一次，重复调用（延后队列 + 动画完成回调）是安全的。
    /// </summary>
    private void ApplyOpenContent(int generation, bool suppressChildEntrance = false)
    {
        if (generation != _animationGeneration || !_isOpen || _isClosing)
            return;
        if (_openContentGeneration == generation)
            return;
        _openContentGeneration = generation;
        UpdateCategoryContent(suppressChildEntrance);
        UpdateSelectionVisuals();
        UpdateResponsiveLayout();
    }

    /// <summary>
    /// 收起面板并等收尾动画结束。仓库页的「前往选择仓库」要用它：首页仓库面板在设置页下面，
    /// 不先关掉这一层，面板就会被挡住。
    /// </summary>
    internal async Task<bool> DismissAsync(bool shellTransition = false)
    {
        if (!_isOpen)
            return true;

        // A newer navigation owns the close even if it reuses the same animation.
        CancelPendingDismissal();
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingDismissal = completion;
        int generation = _isClosing ? _animationGeneration : _animationGeneration + 1;
        if (shellTransition && _isClosing)
            CompleteAnimation(false, generation, _pageTransitionGeneration);
        else
            RequestDismiss(shellTransition);
        return await completion.Task && generation == _animationGeneration && !_isOpen && IsLoaded;
    }

    internal void CancelPendingDismissal()
    {
        var completion = _pendingDismissal;
        _pendingDismissal = null;
        completion?.TrySetResult(false);
    }

    private void ApplySavesLocalization(LauncherRepositoryPane pane)
    {
        if (_launcherText is not null) pane.ApplyLanguage(_launcherText.Language);
        pane.ApplyLocalization(_text);
    }

    private void SetCategoryText()
    {
        if (_launcherText is not null)
            ConnectionSettingsControl.ApplyLocalization(_launcherText);
        if (_savesPane is { } saves) ApplySavesLocalization(saves);
        if (_launcherText is not null)
            _repositoryManagePane?.ApplyLocalization(_launcherText);
        SyncNavigationSection();
        for (int i = 0; i < _categories.Length; i++)
            AutomationProperties.SetName(_categories[i], NavigationLabel(i));
        foreach (var link in _libraryLinks)
        {
            link.Label.Text = AutomationProperties.GetName(link.Button);
            ToolTipService.SetToolTip(link.Button, _navigationLayout?.Compact == true ? link.Label.Text : null);
        }
        LocalizeOverview();
        AutomationProperties.SetName(BackButton, _text(_selectedIndex < 0 ? "close" : "back"));
        if (_selectedIndex >= 0)
            CategoryHeading.Text = NavigationLabel(_selectedIndex);
        UsernameLabel.Text = _text("accountUsername"); UidLabel.Text = _text("accountUid"); RankLabel.Text = _text("accountRank");
        AccountDanmakuStyleLabel.Text = _text("accountDanmakuStyle");
        OpenAuthorizationText.Text = _text("accountOpenPage");
        AuthorizationPageHint.Text = _text("accountOpenHint");
        AutomationProperties.SetName(OpenAuthorizationButton, OpenAuthorizationText.Text);
        ApplyAboutLocalization();
        // 通用页的语言下拉框：标签、说明、候选与选中项都跟着词表重设（换语言时也走这里）。
        UpdateLanguageControls();
        // 小组件页文案与动态插件小组件列表跟着词表重设。
        ApplyWidgetsLocalization();
        TrayCloseLabel.Text = _text("settingsTrayCloseLabel");
        TrayCloseOptionAsk.Content = _text("settingsTrayCloseAsk");
        TrayCloseOptionTray.Content = _text("settingsTrayCloseTray");
        TrayCloseOptionExit.Content = _text("settingsTrayCloseExit");
        AutomationProperties.SetName(TrayCloseComboBox, _text("settingsTrayCloseLabel"));
        UpdateNavSearchLocalization();
        LocalizePreferenceMenu();
        ApplyNavSearchFilter();
        RefreshAccountContent();
        _categoryTextSource = _text;
    }

    /// <summary>
    /// 账号主题色只在账号页展示：个性化页已把「启动器强调色」与「账号主题色」合并成一个主题色入口，
    /// 账号偏好本身仍由账号页的弹幕颜色控件读写，这里的样式面板只负责如实显示官网给的样式与颜色。
    /// </summary>
    private void UpdateAccountDanmakuStyle()
    {
        if (AccountDanmakuStyleSwatch is null)
            return;

        AccountDanmakuStyleLimited.Text = _text("styleLimited");
        AccountDanmakuStyleLimited.Visibility = _accountDanmakuStyle?.Limited == true ? Visibility.Visible : Visibility.Collapsed;
        AccountDanmakuStyleSwatch.Fill = _accountDanmakuStyle is { } style && LauncherPalette.TryParseColor(style.DisplayAccent, out var color)
            ? Brush(color) : (Brush)Resources["CardBrush"];
        AccountDanmakuStyleSwatch.Visibility = _accountDanmakuStyle is null ? Visibility.Collapsed : Visibility.Visible;
        AccountDanmakuStyleValue.Text = _accountDanmakuStyle switch
        {
            null => _text(_nickname is null ? "styleSignIn" : "styleUnavailable"),
            { LabelKey: { } labelKey } => _text(labelKey),
            _ => _text("styleUnavailable"),
        };
    }

    private void UpdateAppearanceLabels()
    {
        ThemeLabel.Text = _text("appearanceTheme");
        WindowStyleLabel.Text = _text("appearanceWindowStyle");
        MotionEffectsLabel.Text = _text("appearanceMotionEffects");
        MotionEffectsDescription.Text = _text("appearanceMotionEffectsDescription");
        ScaleLabel.Text = _text("appearanceScale");
        WindowRatioLabel.Text = _text("appearanceWindowRatio");
        WindowRatioFreeItem.Content = WidgetText("appearanceWindowRatioFree", "自由");
        RememberWindowBoundsLabel.Text = WidgetText("settingsRememberWindowBounds", "记住上次窗口大小与位置");
        RememberWindowBoundsDescription.Text = WidgetText("settingsRememberWindowBoundsDescription", "下次启动时恢复上次关闭前的窗口尺寸与屏幕位置");
        AutomationProperties.SetLabeledBy(ThemeComboBox, ThemeLabel);
        AutomationProperties.SetLabeledBy(WindowStyleComboBox, WindowStyleLabel);
        AutomationProperties.SetLabeledBy(MotionEffectsComboBox, MotionEffectsLabel);
        AutomationProperties.SetLabeledBy(UiScaleModeComboBox, ScaleLabel);
        AutomationProperties.SetName(UiScaleNumberBox, _text("appearanceScalePercent"));
        AutomationProperties.SetLabeledBy(WindowRatioComboBox, WindowRatioLabel);
        AutomationProperties.SetName(RememberWindowBoundsToggle, RememberWindowBoundsLabel.Text);
        GameExitLabel.Text = _text("settingsGameExitLabel");
        GameExitDescription.Text = _text("settingsGameExitDescription");
        GameExitSaveError.Message = _text("settingsGameExitSaveFailed");
        SetItemText(GameExitComboBox, ["settingsGameExitShow", "settingsGameExitQuit"]);
        AutomationProperties.SetLabeledBy(GameExitComboBox, GameExitLabel);
        AutomationProperties.SetHelpText(GameExitComboBox, GameExitDescription.Text);
        MemoryCleanupLabel.Text = _text("memoryCleanupLabel");
        MemoryCleanupDescription.Text = _text("memoryCleanupDescription");
        MemoryCleanupSaveError.Message = _text("memoryCleanupSaveFailed");
        SetItemText(MemoryCleanupComboBox, Enum.GetValues<MemoryCleanupMode>().Select(MemoryCleanupKey).ToArray());
        AutomationProperties.SetLabeledBy(MemoryCleanupComboBox, MemoryCleanupLabel);
        AutomationProperties.SetHelpText(MemoryCleanupComboBox, MemoryCleanupDescription.Text);
        LogModeLabel.Text = _text("consoleLogMode");
        LogModeDescription.Text = _text("consoleLogModeHint");
        AutomationProperties.SetName(LogModeToggle, LogModeLabel.Text);
        AutomationProperties.SetHelpText(LogModeToggle, LogModeDescription.Text);
        SetItemText(ThemeComboBox, ["appearanceLight", "appearanceDark", "appearanceSystem"]);
        ApplyPersonalizationDescription();
        SetItemText(WindowStyleComboBox, ["appearanceWindowStyle", "appearanceWindowStyle"], ["Windows 10", "Windows 11"]);
        SetItemText(MotionEffectsComboBox, ["appearanceMotionFull", "appearanceMotionSpeed"]);
        SetItemText(UiScaleModeComboBox, ["appearanceSystem", "appearanceAdaptive", "appearanceCustom"]);
        ApplyWallpaperLabels();
        ApplyThemePackLabels();
    }

    /// <summary>
    /// 页面说明只呈现官网文案（skinPersonalizationHint）。词条还没落地时整行隐藏，
    /// 免得把键名或本地自撰的描述当成偏好设置项显示出来。
    /// </summary>
    private void ApplyPersonalizationDescription()
    {
        if (PersonalizationDescription is null)
            return;

        string text = _text("skinPersonalizationHint");
        bool available = !string.IsNullOrEmpty(text) && !string.Equals(text, "skinPersonalizationHint", StringComparison.Ordinal);
        PersonalizationDescription.Text = available ? text : string.Empty;
        PersonalizationDescription.Visibility = available ? Visibility.Visible : Visibility.Collapsed;
    }

    private static void SyncComboBoxOptions<T>(ComboBox comboBox, IReadOnlyList<T> options, string selectedValue)
    {
        if (comboBox.ItemsSource is not IReadOnlyList<T> existing || !existing.SequenceEqual(options))
            comboBox.ItemsSource = options;
        if (!Equals(comboBox.SelectedValue, selectedValue))
            comboBox.SelectedValue = selectedValue;
    }

    private void GameExitComboBox_SelectionChanged(object sender, SelectionChangedEventArgs args) =>
        SaveGeneralChoice(GameExitComboBox, GameExitSaveError, launch => launch.ExitAfterGame ? 1 : 0,
            (launch, index) => launch.ExitAfterGame = index == 1);

    private static string MemoryCleanupKey(MemoryCleanupMode mode) => mode switch
    {
        MemoryCleanupMode.Off => "memoryCleanupOff",
        MemoryCleanupMode.Always => "memoryCleanupAlways",
        _ => "memoryCleanupLow"
    };

    private void MemoryCleanupComboBox_SelectionChanged(object sender, SelectionChangedEventArgs args) =>
        SaveGeneralChoice(MemoryCleanupComboBox, MemoryCleanupSaveError, launch => (int)launch.MemoryCleanup,
            (launch, index) => launch.MemoryCleanup = (MemoryCleanupMode)index);

    private void SaveGeneralChoice(ComboBox combo, InfoBar error, Func<LaunchSettings, int> read,
        Action<LaunchSettings, int> write)
    {
        if (!_appearanceReady) return;
        int index = combo.SelectedIndex;
        if (index < 0 || index >= combo.Items.Count || index == read(_access.Current.Launch)) return;
        bool saved = _access.Edit(settings => write(settings.Launch, index));
        if (!saved) combo.SelectedIndex = read(_access.Current.Launch);
        error.IsOpen = !saved;
    }

    private void LogModeToggle_Toggled(object sender, RoutedEventArgs args) =>
        SaveGeneralToggle(LogModeToggle, s => s.Ui.LogMode, (s, v) => s.Ui.LogMode = v);

    private void SaveGeneralToggle(ToggleSwitch toggle, Func<LauncherSettings, bool> read, Action<LauncherSettings, bool> write)
    {
        if (!_appearanceReady || toggle.IsOn == read(_access.Current))
            return;
        bool enabled = toggle.IsOn;
        if (!_access.Edit(s => write(s, enabled)))
        {
            toggle.IsOn = read(_access.Current);
            SetAppearanceSaveFailed(true);
            return;
        }
        NotificationSoundRequested?.Invoke(this, "toggle");
    }

    private void OneClickLaunchToggle_Toggled(object sender, RoutedEventArgs args) =>
        SaveGeneralToggle(OneClickLaunchToggle, s => s.Launch.OneClickLaunch, (s, v) => s.Launch.OneClickLaunch = v);

    private void RememberWindowBoundsToggle_Toggled(object sender, RoutedEventArgs args)
    {
        if (_appearanceReady)
            Commit(_appearance with { RememberWindowBounds = RememberWindowBoundsToggle.IsOn });
    }

    /// <summary>托盘关闭行为：和关闭确认框里的「记住我的选择」共用 tray-preferences.json 的 closeAction。</summary>
    private void TrayCloseSelection_Changed(object sender, SelectionChangedEventArgs args)
    {
        if (_trayCloseSyncing || !_appearanceReady)
            return;

        LauncherTrayPreferences.SaveCloseAction(TrayCloseComboBox.SelectedIndex switch
        {
            1 => LauncherCloseAction.Tray,
            2 => LauncherCloseAction.Exit,
            _ => LauncherCloseAction.Ask,
        });
    }

    /// <summary>打开设置页时把落盘的偏好灌回下拉，灌的过程不触发写回。</summary>
    private void SyncTrayCloseToggle()
    {
        _trayCloseSyncing = true;
        try
        {
            TrayCloseComboBox.SelectedIndex = LauncherTrayPreferences.CloseAction() switch
            {
                LauncherCloseAction.Tray => 1,
                LauncherCloseAction.Exit => 2,
                _ => 0,
            };
        }
        finally
        {
            _trayCloseSyncing = false;
        }
    }
    private void SetItemText(ComboBox comboBox, string[] keys, string[]? fallback = null)
    {
        for (var i = 0; i < comboBox.Items.Count && i < keys.Length; i++)
            if (comboBox.Items[i] is ComboBoxItem item) item.Content = fallback is not null && i < fallback.Length ? fallback[i] : _text(keys[i]);
    }

    private void SyncGeneralLaunchControls()
    {
        var settings = _access.Current;
        GameExitComboBox.SelectedIndex = settings.Launch.ExitAfterGame ? 1 : 0;
        GameExitSaveError.IsOpen = false;
        MemoryCleanupComboBox.SelectedIndex = (int)settings.Launch.MemoryCleanup;
        MemoryCleanupSaveError.IsOpen = false;
        LogModeToggle.IsOn = settings.Ui.LogMode;
        OneClickLaunchToggle.IsOn = settings.Launch.OneClickLaunch;
    }

    private void UpdateAppearanceControls()
    {
        _appearanceReady = false;
        MotionEffectsComboBox.SelectedIndex = _appearance.MotionEffects == AppearanceMotionEffects.Speed ? 1 : 0;
        WindowRatioComboBox.SelectedIndex = _appearance.WindowRatio switch
        {
            AppearanceAspectRatio.Ratio16x10 => 1,
            AppearanceAspectRatio.Free => 2,
            _ => 0,
        };
        RememberWindowBoundsToggle.IsOn = _appearance.RememberWindowBounds;
        SyncGeneralLaunchControls();
        SyncTrayCloseToggle();
        UiScaleModeComboBox.SelectedIndex = _appearance.ScaleMode switch
        {
            AppearanceScaleMode.Adaptive => 1,
            AppearanceScaleMode.Custom => 2,
            _ => 0
        };
        if (_appearance.UiScale is int scale && UiScaleNumberBox.Value != scale)
            UiScaleNumberBox.Value = scale;
        SetScaleFieldVisibility(_appearance.ScaleMode == AppearanceScaleMode.Custom);
        _appearanceReady = true;
        UpdateWallpaperControls();
        UpdateThemePackControls();
    }

    // A switch on the launcher updates the open controls immediately. Keep only
    // the final palette for the next visit to the workshop or settings.
    internal void SetProjectHeadings(FontFamily family, int spacing, Windows.UI.Text.FontWeight weight, Brush? foreground)
    {
        PaneHeading.Foreground = CategoryHeading.Foreground = foreground ?? (Brush)Resources["TitleBrush"];
        PaneHeading.FontFamily = CategoryHeading.FontFamily = family;
        PaneHeading.CharacterSpacing = CategoryHeading.CharacterSpacing = spacing;
        PaneHeading.FontWeight = CategoryHeading.FontWeight = weight;
    }

    private LauncherPalette? _pendingProjectPalette;
    internal void QueueProjectPalette(LauncherPalette palette)
    {
        if (_isOpen && !_isClosing) ApplyPagePalette(palette, _highContrast);
        else _pendingProjectPalette = palette;
    }

    private void ApplyPagePalette(LauncherPalette palette, bool highContrast)
    {
        SetPaletteResources(palette, highContrast);
        _focusFrost.UpdateTheme(palette, highContrast, _reduceMotion);
        ApplyConnectionPalette();
        ApplyPortUpdatePalette((Brush)Resources["SurfaceBrush"], (Brush)Resources["LineBrush"],
            (Brush)Resources["TextBrush"], (Brush)Resources["MutedBrush"],
            (Brush)Resources["AccentSoftBrush"], (Brush)Resources["OnAccentSoftBrush"]);
        var dialogTheme = LauncherDialogTheme.FromPalette(palette, LauncherCornerStyle.RoundedFor(this));
        _personalizationTheme = dialogTheme;
        GameDirectoryControl.StorageTheme = () => dialogTheme;
        ModsControl.DialogTheme = dialogTheme;
        WorkshopControl.DialogTheme = dialogTheme;
        PluginsControl.DialogTheme = dialogTheme;
        RenderUpdateCenter();
        LaunchParamsControl.DialogTheme = dialogTheme;
        GameDirectoryControl.ApplyPalette((Brush)Resources["CardBrush"], (Brush)Resources["LineBrush"],
            (Brush)Resources["TextBrush"], (Brush)Resources["MutedBrush"],
            (Brush)Resources["AccentStrongBrush"], (Brush)Resources["AccentSoftBrush"]);
        GameDirectoryControl.ApplyExtendedPalette((Brush)Resources["SurfaceBrush"],
            (Brush)Resources["OnAccentSoftBrush"], highContrast);
        LaunchParamsControl.ApplyPalette((Brush)Resources["CardBrush"], (Brush)Resources["LineBrush"],
            (Brush)Resources["TextBrush"], (Brush)Resources["MutedBrush"],
            (Brush)Resources["AccentStrongBrush"], (Brush)Resources["AccentSoftBrush"]);
        LaunchParamsControl.ApplyExtendedPalette((Brush)Resources["SurfaceBrush"], (Brush)Resources["AccentBrush"],
            (Brush)ContentArea.Resources["DetailOnAccent"], (Brush)Resources["OnAccentSoftBrush"]);
        PrecompileControl.ApplyPalette((Brush)Resources["CardBrush"], (Brush)Resources["LineBrush"],
            (Brush)Resources["TextBrush"], (Brush)Resources["MutedBrush"],
            (Brush)Resources["AccentStrongBrush"], (Brush)Resources["AccentSoftBrush"]);
        UpdateControl.ApplyPalette((Brush)Resources["CardBrush"], (Brush)Resources["LineBrush"],
            (Brush)Resources["TextBrush"], (Brush)Resources["MutedBrush"],
            (Brush)Resources["AccentStrongBrush"], (Brush)Resources["AccentSoftBrush"]);
        UpdateControl.ApplyExtendedPalette((Brush)Resources["SurfaceBrush"], (Brush)Resources["AccentBrush"],
            (Brush)ContentArea.Resources["DetailOnAccent"], (Brush)Resources["OnAccentSoftBrush"]);
        PluginsControl.ApplyPalette((Brush)Resources["CardBrush"], (Brush)Resources["LineBrush"],
            (Brush)Resources["TextBrush"], (Brush)Resources["MutedBrush"],
            (Brush)Resources["AccentStrongBrush"], (Brush)Resources["AccentSoftBrush"], (Brush)Resources["OnAccentSoftBrush"]);
        AiIntegrationControl.ApplyPalette((Brush)Resources["CardBrush"], (Brush)Resources["LineBrush"],
            (Brush)Resources["TextBrush"], (Brush)Resources["MutedBrush"],
            (Brush)Resources["AccentStrongBrush"], (Brush)Resources["AccentSoftBrush"],
            (Brush)Resources["OnAccentSoftBrush"], (Brush)Resources["SurfaceBrush"]);
        WorkshopControl.ApplyPalette((Brush)Resources["CardBrush"], (Brush)Resources["LineBrush"],
            (Brush)Resources["TextBrush"], (Brush)Resources["MutedBrush"],
            (Brush)Resources["AccentStrongBrush"], (Brush)Resources["AccentSoftBrush"]);
        WorkshopControl.ApplyExtendedPalette((Brush)Resources["SurfaceBrush"], (Brush)Resources["OnAccentSoftBrush"], highContrast);
        if (_savesPane is { } saves) ApplySavesPalette(saves);
        if (_repositoryManagePane is { } repositoryPane) ApplyRepositoryPalette(repositoryPane);
        ModsControl.ApplyPalette((Brush)Resources["CardBrush"], (Brush)Resources["LineBrush"],
            (Brush)Resources["TextBrush"], (Brush)Resources["MutedBrush"],
            (Brush)Resources["AccentStrongBrush"], (Brush)Resources["AccentSoftBrush"]);
        ModsControl.ApplyExtendedPalette((Brush)Resources["SurfaceBrush"], (Brush)Resources["OnAccentSoftBrush"], highContrast);
    }

    private void ApplySavesPalette(LauncherRepositoryPane pane)
    {
        pane.SetMotionSuppressed(SuppressSettingsMotion);
        pane.ApplyPalette((Brush)Resources["CardBrush"], (Brush)Resources["LineBrush"],
            (Brush)Resources["TitleBrush"], (Brush)Resources["TextBrush"], (Brush)Resources["MutedBrush"],
            (Brush)Resources["AccentStrongBrush"], (Brush)Resources["AccentSoftBrush"], (Brush)Resources["OnAccentSoftBrush"]);
    }

    private void ApplyRepositoryPalette(RepositoryManagePane pane) =>
        pane.ApplyPalette((Brush)Resources["CardBrush"], (Brush)Resources["LineBrush"],
            (Brush)Resources["TextBrush"], (Brush)Resources["MutedBrush"],
            (Brush)Resources["AccentStrongBrush"], (Brush)Resources["AccentSoftBrush"]);

    // Keep the closed controls and the dropdowns that own keyboard input in sync.
    private IEnumerable<ComboBox> PanelComboBoxes() =>
        _appearanceFields.Concat(_generalAppearanceFields).OfType<ComboBox>()
            .Append(UpdateControl.ModeSelector).Append(PortIntervalComboBox).Append(PortConcurrencyComboBox)
            .Append(AccountColorComboBox).Append(AccountTitleModeComboBox);

    // Only style the closed control. Leave popup surfaces, focus and disabled states to WinUI.
    private void InitializePanelControls()
    {
        void Apply(Control control)
        {
            control.Background = (Brush)Resources["CommandBrush"];
            control.BorderBrush = (Brush)Resources["CommandStrokeBrush"];
            SetPanelControlStates(control);
        }

        foreach (var button in new[] { PortOptionsButton, WidgetsResetLayoutButton, WidgetDanmakuSettingsButton,
                     AccountPreferencesSaveButton, ThemePackPreviewIntroButton, ThemePackPreviewLoadingButton,
                     ThemePackInstallButton, ThemePackRemoveButton, ThemePackOpenWorkshopButton, ThemeLayoutButton })
        {
            Apply(button);
            button.Foreground = (Brush)Resources["TextBrush"];
        }
        SetPanelControlStates(BackButton);
        SetPanelControlStates(DetailSearchButton);
        SetPanelControlStates(DetailOptions);
        SetPanelControlStates(OverviewOptions);
        foreach (var field in PanelComboBoxes())
            Apply(field);
        Apply(NavSearchBox);
        Apply(WidgetGpuOverrideBox);
        Apply(UiScaleNumberBox);
    }

    private void SetPanelControlStates(Control control)
    {
        string prefix = control switch { Button => "Button", ComboBox => "ComboBox", _ => "TextControl" };
        var states = control.Resources;
        states[prefix + "BackgroundPointerOver"] = Resources["CommandHoverBrush"];
        states[prefix + "ForegroundPointerOver"] = Resources["CommandHoverTextBrush"];
        states[prefix + "BorderBrushPointerOver"] = Resources["CommandStrokeBrush"];
        if (prefix == "TextControl")
        {
            states["TextControlBackgroundFocused"] = Resources["CommandBrush"];
            states["TextControlPlaceholderForegroundPointerOver"] = Resources["CommandHoverTextBrush"];
            return;
        }
        states[prefix + "BackgroundPressed"] = Resources["CommandPressedBrush"];
        states[prefix + "ForegroundPressed"] = Resources["CommandHoverTextBrush"];
        states[prefix + "BorderBrushPressed"] = Resources["CommandStrokeBrush"];
    }

    private void SetPaletteResources(LauncherPalette palette, bool highContrast)
    {
        _previewPalette = palette;
        Color panel = palette.Surface;
        Color elevated = highContrast ? palette.Surface : LauncherPalette.Mix(palette.Surface, palette.Background, palette.IsDark ? 0.16 : 0.045);
        Color secondary = palette.Background;
        Color text = palette.Text;
        Color muted = palette.Muted;
        Color line = palette.Line;
        Color accentSoft = palette.AccentSoft;
        SetBrush("SurfaceBrush", panel);
        SetBrush("SecondaryNavigationBrush", secondary);
        SetBrush("CardBrush", elevated);
        SetBrush("TitleBrush", text);
        SetBrush("TextBrush", text);
        SetBrush("MutedBrush", muted);
        SetBrush("LineBrush", line);
        SetBrush("CommandBrush", highContrast ? panel : LauncherControlFill.Rest(palette.IsDark));
        SetBrush("CommandStrokeBrush", highContrast ? line : LauncherControlFill.Stroke(palette.IsDark));
        SetBrush("CommandHoverBrush", highContrast ? accentSoft : LauncherControlFill.Hover(palette.IsDark));
        SetBrush("CommandPressedBrush", highContrast ? accentSoft : LauncherControlFill.Pressed(palette.IsDark));
        SetBrush("CommandHoverTextBrush", highContrast ? palette.OnAccentSoft : text);
        SetBrush("AccentBrush", palette.Accent);
        // Templates retain these brush instances, including when the page is already open.
        // In high contrast the palette provides the system highlight and highlight text.
        var detail = ContentArea.Resources;
        SetDetailBrush("DetailAccent", palette.Accent);
        SetDetailBrush("DetailAccentHover", highContrast ? palette.Accent : LauncherPalette.Mix(palette.Accent, elevated, 0.10));
        SetDetailBrush("DetailAccentPressed", highContrast ? palette.Accent : LauncherPalette.Mix(palette.Accent, elevated, 0.20));
        SetDetailBrush("DetailOnAccent", palette.AccentText);
        void SetDetailBrush(string key, Color color)
        {
            if (detail[key] is SolidColorBrush brush && brush.Color != color)
                brush.Color = color;
        }
        SetBrush("AccentStrongBrush", palette.AccentStrong);
        LauncherSearchTheme.Apply(NavSearchBox, (Brush)Resources[highContrast ? "AccentBrush" : "AccentStrongBrush"],
            (Brush)Resources["CommandStrokeBrush"], highContrast, (Brush)Resources["AccentBrush"]);
        SetBrush("AccentSoftBrush", accentSoft);
        SetBrush("OnAccentSoftBrush", palette.OnAccentSoft);
        SetBrush("CategoryHoverBrush", highContrast ? accentSoft
            : WithAlpha(LauncherPalette.Mix(palette.Surface, palette.Accent, palette.IsDark ? 0.26 : 0.18), palette.IsDark ? (byte)136 : (byte)152));
        SetBrush("CategoryPressedBrush", highContrast ? accentSoft
            : WithAlpha(LauncherPalette.Mix(palette.Surface, palette.Accent, palette.IsDark ? 0.38 : 0.28), palette.IsDark ? (byte)168 : (byte)184));
        SetBrush("SelectedCategoryBrush", accentSoft);
        SetBrush("CategoryTextBrush", highContrast ? text : LauncherPalette.Mix(text, muted, .38));
        SetBrush("SelectedCategoryTextBrush", highContrast ? palette.OnAccentSoft : text);
        SetBrush("CategoryMarkerBrush", palette.AccentStrong);
    }
    private void SetBrush(string key, Color color) { if (Resources[key] is SolidColorBrush brush) brush.Color = color; }
    private static SolidColorBrush Brush(Color color) => new(color);
    private static Color WithAlpha(Color color, byte alpha) => Color.FromArgb(alpha, color.R, color.G, color.B);
    private void ApplyRoundedSettings()
    {
        // 窗口风格选 Win10 时整窗直角：外壳已经把 ControlCornerRadius 写成 0，
        // 这里沿用同一个判据，设置页的卡片 / 字段才不会和主界面两套观感。
        bool rounded = LauncherCornerStyle.RoundedFor(this);
        var surfaceDesign = new CornerRadius(0);
        var controlDesign = new CornerRadius(6);
        var badgeDesign = new CornerRadius(4);
        var control = new CornerRadius(rounded ? 6 : 0);
        // Keep the flat settings rows continuous in the Windows 10 style. Only
        // change the closed picker, leaving popup and interaction states intact.
        bool flatPickers = !rounded && !_highContrast;
        foreach (var picker in _appearanceFields.Concat(_generalAppearanceFields).OfType<ComboBox>())
        {
            picker.Background = (Brush)Resources[flatPickers ? "FlatPickerBackgroundBrush" : "CommandBrush"];
            picker.BorderBrush = (Brush)Resources[flatPickers ? "LineBrush" : "CommandStrokeBrush"];
            if (flatPickers)
                picker.BorderThickness = new Thickness(1);
            else
                picker.ClearValue(Control.BorderThicknessProperty);
        }
        foreach (var button in _categories)
            LauncherCornerStyle.Apply(button, Control.CornerRadiusProperty, controlDesign, rounded);
        foreach (var field in _appearanceFields)
            LauncherCornerStyle.Apply(field, Control.CornerRadiusProperty, controlDesign, rounded);
        foreach (var field in _generalAppearanceFields)
            LauncherCornerStyle.Apply(field, Control.CornerRadiusProperty, controlDesign, rounded);
        LauncherCornerStyle.Apply(AccountColorComboBox, Control.CornerRadiusProperty, controlDesign, rounded);
        LauncherCornerStyle.Apply(AccountTitleModeComboBox, Control.CornerRadiusProperty, controlDesign, rounded);
        foreach (var row in _appearanceCards.Concat(_generalAppearanceCards))
            row.CornerRadius = new CornerRadius(0);
        foreach (var card in new[] { PortUpdateOptionsCard, PortUpdateListCard, WidgetsLayoutCard, BuiltInWidgetsCard, PluginWidgetsCard })
            LauncherCornerStyle.Apply(card, Border.CornerRadiusProperty, surfaceDesign, rounded);
        foreach (var field in new Control[] { NavSearchBox, PortAutoCheckToggle, PortAutoApplyToggle, PortIntervalComboBox,
                     PortConcurrencyComboBox, WidgetsResetLayoutButton, WidgetDanmakuSettingsButton, WidgetGpuOverrideBox })
            LauncherCornerStyle.Apply(field, Control.CornerRadiusProperty, controlDesign, rounded);
        LauncherCornerStyle.Apply(AccountDetails, Border.CornerRadiusProperty, surfaceDesign, rounded);
        LauncherCornerStyle.Apply(AccountPreferencesCard, Border.CornerRadiusProperty, surfaceDesign, rounded);
        LauncherCornerStyle.Apply(StarScoutTelemetryCard, Border.CornerRadiusProperty, surfaceDesign, rounded);
        LauncherCornerStyle.Apply(StarScoutTelemetryToggle, Control.CornerRadiusProperty, controlDesign, rounded);
        LauncherCornerStyle.Apply(AboutVersionCard, Border.CornerRadiusProperty, surfaceDesign, rounded);
        LauncherCornerStyle.Apply(AboutMetaCard, Border.CornerRadiusProperty, surfaceDesign, rounded);
        LauncherCornerStyle.Apply(AboutEmblemBadge, Border.CornerRadiusProperty, new CornerRadius(12), rounded);
        LauncherCornerStyle.Apply(AboutEmblemBar, Border.CornerRadiusProperty, new CornerRadius(2, 2, 0, 0), rounded);
        LauncherCornerStyle.Apply(AboutVersionBadge, Border.CornerRadiusProperty, new CornerRadius(6), rounded);
        LauncherCornerStyle.Apply(AboutChannelBadge, Border.CornerRadiusProperty, badgeDesign, rounded);
        foreach (var button in new[] { BackButton, DetailSearchButton, OverviewOptions, DetailOptions, AccountActionButton, OpenAuthorizationButton,
                     AccountPreferencesSaveButton, StarScoutAdviceButton, PortCheckNowButton, PortUpdateAllButton,
                     AboutLinkWebsiteButton, AboutLinkGitHubButton, AboutLinkGtaHubButton, AboutLinkChangelogButton,
                     AboutCopyInfoButton })
            LauncherCornerStyle.Apply(button, Control.CornerRadiusProperty, controlDesign, rounded);
        UpdateControl.ApplyCornerRadius(control);
        LaunchParamsControl.ApplyCornerRadius(control);
        ModsControl.ApplyCornerRadius(control);
        WorkshopControl.ApplyCornerRadius(control);
        AiIntegrationControl.ApplyCornerRadius(control);
        LauncherCornerStyle.Sweep(PluginsControl, rounded);
        LauncherCornerStyle.Sweep(AboutPeopleHost, rounded);
        _focusFrost.SyncAllCornerRadii();

        // 只在档位真的变了时记一行：没有截图能力时，这是设置页也跟着变直角的唯一凭据。
        if (_roundedSettingsApplied != rounded)
        {
            _roundedSettingsApplied = rounded;
            LauncherLog.Write("appearance", $"设置页{(rounded ? "圆角" : "直角")}：卡片 " +
                $"{BackgroundSummaryButton.CornerRadius.TopLeft:0}，返回按钮 {BackButton.CornerRadius.TopLeft:0}");
        }
    }

    private void SetScaleFieldVisibility(bool show)
    {
        if (_scaleFieldShown == show)
            return;

        _scaleFieldShown = show;
        UiScaleNumberBox.IsEnabled = show;
        double from = ScaleValuePanel.Visibility == Visibility.Visible ? ScaleValuePanel.Opacity : 0;
        _scaleFieldStoryboard?.Stop();
        _scaleFieldStoryboard = null;
        if (_reduceMotion || !_isOpen)
        {
            ScaleValuePanel.Opacity = show ? 1 : 0;
            ScaleValuePanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            return;
        }

        if (show)
            ScaleValuePanel.Visibility = Visibility.Visible;
        var animation = new DoubleAnimation
        {
            From = from, To = show ? 1 : 0, Duration = TimeSpan.FromMilliseconds(160),
            EasingFunction = new CubicEase { EasingMode = show ? EasingMode.EaseOut : EasingMode.EaseIn }
        };
        Storyboard.SetTarget(animation, ScaleValuePanel);
        Storyboard.SetTargetProperty(animation, "Opacity");
        var storyboard = new Storyboard();
        storyboard.Children.Add(animation);
        storyboard.Completed += (_, _) =>
        {
            if (!ReferenceEquals(_scaleFieldStoryboard, storyboard))
                return;
            _scaleFieldStoryboard = null;
            ScaleValuePanel.Opacity = show ? 1 : 0;
            ScaleValuePanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            storyboard.Stop();
        };
        _scaleFieldStoryboard = storyboard;
        storyboard.Begin();
    }

    private void UpdateDetailPaneClip(double width, double height)
    {
        if (DetailHost.Visibility != Visibility.Visible || !double.IsFinite(width) || !double.IsFinite(height))
            return;
        double safeW = Math.Max(0, width);
        double safeH = Math.Max(0, height);
        var current = DetailPaneClip.Rect;
        if (current.X == 0 && current.Y == 0 && Math.Abs(current.Width - safeW) < 0.5 && Math.Abs(current.Height - safeH) < 0.5)
            return;
        DetailPaneClip.Rect = new Windows.Foundation.Rect(0, 0, safeW, safeH);
    }

    // The same buttons stay in the visual tree across breakpoints. No duplicate
    // commands, additional flyouts, focus registration or second settings models.
    internal bool IsSettingsOverview => _selectedIndex < 0;
    private (bool Overview, bool Compact)? _navigationLayout;

    internal event Action<ShellPage>? SectionChanged;
    internal event Action? SkinSectionChanged;
    // Initial layout is ready, but the incoming page has not been presented yet.
    internal event Action? OverviewPrepared;
    private string? _lastSkinSection;
    internal string? CurrentSkinSection
    {
        get
        {
            if (_selectedIndex < 0 || _categories[_selectedIndex].Tag is not string tag || tag == "workshopSection")
                return null;
            return (tag.EndsWith("Section", StringComparison.Ordinal) ? tag[..^7] : tag).ToLowerInvariant();
        }
    }

    internal void SelectThemesCategory() => OpenProtocolCategory(ThemeManagementButton);

    private bool UsesWorkshopControl(int index) => index >= 0 &&
        (_categories[index] == WorkshopButton || _categories[index] == ThemeManagementButton);

    private ShellPage SectionOf(int index) => index < 0 ? ShellPage.Settings : _categories[index].Tag switch
    {
        "modsSection" or "pluginsSection" or "workshopSection" or "themesSection" => ShellPage.Workshop,
        _ => ShellPage.Settings
    };
    private bool InLibrary => SectionOf(_selectedIndex) != ShellPage.Settings;
    private bool InWorkshop => SectionOf(_selectedIndex) == ShellPage.Workshop;
    private string NavigationLabel(int index) =>
        _text(_categories[index].Tag switch
        {
            "workshopSection" => "shellDiscover",
            "modsSection" => "shellMods",
            "pluginsSection" => "shellPlugins",
            "themesSection" => "skinThemesSection",
            _ => (string)_categories[index].Tag
        });

    // Deep links, the title bar and the optional rail share the actual pages.
    // A section change invalidates the width even when the window is stationary.
    private ShellPage? _navigationSection;
    private void SyncNavigationSection()
    {
        var section = SectionOf(_selectedIndex);
        SyncDrawerArtwork();
        if (_navigationSection != section)
        {
            _navigationSection = section;
            _navigationLayout = null;
            _lastResponsiveLayout = null;
            _lastDetailResponsiveLayout = null;
        }
        PaneHeading.Text = _text(section switch
        {
            ShellPage.Workshop => "workshopSection",
            ShellPage.Launch => "shellLaunch",
            _ => "settings"
        });
        if (_selectedIndex < 0 && SectionOf(_lastCategoryIndex) != ShellPage.Settings) _lastCategoryIndex = 0;
        LauncherGroup.Visibility = InWorkshop ? Visibility.Visible : Visibility.Collapsed;
        ApplyNavSearchFilter();
        if (_isOpen && !_isClosing)
        {
            SectionChanged?.Invoke(section);
            if (_lastSkinSection != CurrentSkinSection)
            {
                _lastSkinSection = CurrentSkinSection;
                SkinSectionChanged?.Invoke();
            }
        }
        SyncCategoryDial();
    }

    private IEnumerable<Button> NavigationButtons()
    {
        if (IsSettingsDetail && !HasDetailCategories) return [];
        var navigation = InWorkshop ? LauncherGroup.Children.OfType<Button>()
            : _overviewEntries.Select(entry => entry.Button);
        return navigation.Where(button => button.Visibility == Visibility.Visible && button.IsEnabled);
    }

    private const double WorkshopRailInset = 8;
    private const double WorkshopRailWidth = ShellPageHeader.RowHeight + 2 * WorkshopRailInset;

    private void LayoutNavigation(bool overview, bool compact)
    {
        if (_navigationLayout == (overview, compact)) return;
        _navigationLayout = (overview, compact);
        if (!HasDetailCategories) ResetDetailCategories();
        SetOverviewMode(overview);
        if (HasDetailCategories) OverviewTiles.Visibility = Visibility.Visible;
        ApplyNavSearchFilter();

        // Keep the same accessible back command in the visible page header.
        var header = IsSettingsDetail ? CategoryHeader : PaneHeader;
        if (!header.Children.Contains(BackButton))
        {
            var previousHeader = IsSettingsDetail ? PaneHeader : CategoryHeader;
            previousHeader.Children.Remove(BackButton);
            header.Children.Insert(0, BackButton);
        }
        PaneSurface.Visibility = IsSettingsDetail && !HasDetailCategories ? Visibility.Collapsed : Visibility.Visible;
        DetailSearchButton.Visibility = IsSettingsDetail ? Visibility.Visible : Visibility.Collapsed;
        DetailOptions.Visibility = IsSettingsDetail ? Visibility.Visible : Visibility.Collapsed;
        CategoryHeader.Visibility = InWorkshop ? Visibility.Collapsed : Visibility.Visible;
        BackButton.Width = BackButton.Height = InWorkshop && compact ? ShellPageHeader.RowHeight : 34;
        if (IsSettingsDetail)
        {
            BackButton.Margin = new Thickness(0, 0, 12, 0);
            return;
        }
        CategoryList.Margin = compact || overview ? new Thickness(0) : new Thickness(2, 0, 8, 2);
        CategoryNavigation.Margin = overview ? new Thickness(20, 0, 20, 14)
            : compact ? WorkshopRailMargin(0, 8) : new Thickness(12, 0, 12, 8);
        PaneHeading.Visibility = overview || compact ? Visibility.Collapsed : Visibility.Visible;
        BackButton.Margin = compact ? new Thickness(0) : new Thickness(0, 0, 12, 0);
        foreach (var link in _libraryLinks)
        {
            link.Button.Height = compact ? ShellPageHeader.RowHeight : 36;
            LauncherFocusFrost.SetContentPadding(link.Button, compact ? new Thickness(0) : new Thickness(11, 0, 11, 0),
                HorizontalAlignment.Stretch);
            link.Button.FontSize = 14;
            // In the rail the marker overlays the edge. Do not reserve the label's columns beside the icon.
            Grid.SetColumn(link.Icon, compact ? 0 : 1);
            Grid.SetColumnSpan(link.Icon, compact ? 3 : 1);
            Grid.SetColumnSpan(link.Marker, compact ? 3 : 1);
            link.Marker.HorizontalAlignment = HorizontalAlignment.Left;
            link.Marker.Margin = compact ? new Thickness(4, 0, 0, 0) : new Thickness(0);
            link.Label.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
            ToolTipService.SetToolTip(link.Button, compact ? link.Label.Text : null);
        }
        // In the workshop the local navigation is a horizontal shelf. Giving
        // the whole width to the catalog also leaves room for install feedback.
        bool horizontal = InWorkshop && !compact;
        PaneChrome.ColumnDefinitions[0].Width = horizontal ? GridLength.Auto : new GridLength(1, GridUnitType.Star);
        PaneChrome.ColumnDefinitions[1].Width = horizontal ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        Grid.SetRow(CategoryNavigation, horizontal ? 0 : 1);
        Grid.SetRowSpan(CategoryNavigation, 1);
        Grid.SetColumn(CategoryNavigation, horizontal ? 1 : 0);
        LauncherGroup.Orientation = horizontal ? Orientation.Horizontal : Orientation.Vertical;
        LauncherGroup.Spacing = horizontal ? 8 : 4;
        PaneSurface.VerticalAlignment = horizontal ? VerticalAlignment.Top : VerticalAlignment.Stretch;
        PaneSurface.Height = horizontal ? 64 : double.NaN;
        if (horizontal)
        {
            foreach (var button in NavigationButtons())
            {
                button.Height = ShellPageHeader.RowHeight;
                LauncherFocusFrost.SetContentPadding(button, new Thickness(13, 0, 13, 0));
                button.FontSize = 15;
            }
        }
        if (!overview) CategoryScroll.ChangeView(null, 0, null, true);
        if (_selectedIndex >= 0) DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, RevealCategory);
    }

    // The surface already contributes its trailing separator to the rail inset.
    private Thickness WorkshopRailMargin(double top, double bottom) =>
        new(WorkshopRailInset, top, WorkshopRailInset - PaneSurface.BorderThickness.Right, bottom);

    private void UpdateResponsiveLayout()
    {
        if (_updatingResponsiveLayout || ActualWidth <= 0)
            return;

        bool navigationOnly = _selectedIndex < 0 && DetailPane.Visibility != Visibility.Visible;
        if (_lastResponsiveLayout is { } cached &&
            Math.Abs(cached.Width - ActualWidth) < 0.5 &&
            Math.Abs(cached.Height - ActualHeight) < 0.5 &&
            cached.NavigationOnly == navigationOnly)
            return;

        _updatingResponsiveLayout = true;
        try
        {
            _lastResponsiveLayout = (ActualWidth, ActualHeight, navigationOnly);
            double availableWidth = Math.Max(0, ActualWidth);
            bool overview = navigationOnly;
            bool compactNavigation = !navigationOnly && availableWidth < CompactNavigationWidth;
            FitDrawerArtwork();
            LayoutNavigation(overview, compactNavigation);
            var strip = SettingsOverviewLayout.CategoryStrip(HasDetailCategories ? _detailCategoryPreset : null, availableWidth);
            if (HasDetailCategories)
            {
                bool tabs = strip.Height > 0;
                PaneChrome.ColumnDefinitions[0].Width = new GridLength(1, GridUnitType.Star);
                PaneChrome.ColumnDefinitions[1].Width = new GridLength(0);
                Grid.SetRow(CategoryNavigation, 1);
                Grid.SetRowSpan(CategoryNavigation, 1);
                Grid.SetColumn(CategoryNavigation, 0);
                PaneSurface.VerticalAlignment = tabs ? VerticalAlignment.Top : VerticalAlignment.Stretch;
                PaneSurface.Height = tabs ? strip.Height : double.NaN;
                LayoutDetailCategories(tabs);
            }
            bool horizontal = InWorkshop && !compactNavigation || strip.Height > 0;
            double navigationWidth = horizontal || navigationOnly ? availableWidth : IsSettingsDetail ? strip.Width :
                compactNavigation ? WorkshopRailWidth : Math.Min(availableWidth, NavigationPaneWidth);
            double remaining = horizontal ? availableWidth : Math.Max(0, availableWidth - navigationWidth);
            if (Math.Abs(PaneSurface.MaxWidth - availableWidth) >= 0.5)
                PaneSurface.MaxWidth = availableWidth;
            if (Math.Abs(PaneSurface.Width - navigationWidth) >= 0.5)
                PaneSurface.Width = navigationWidth;
            PaneTranslation.X = 0;

            bool shortPane = ActualHeight is > 0 and < 445;
            // The shell tabs already provide top-level navigation. Preserve the
            // back action for narrow detail views and non-shell entry points.
            bool showBack = !_openedFromShell || compactNavigation || (_selectedIndex >= 0 && !InWorkshop);
            bool moveFocus = !showBack && BackButton.FocusState != FocusState.Unfocused;
            BackButton.Visibility = showBack ? Visibility.Visible : Visibility.Collapsed;
            if (moveFocus) SectionFocusTarget.Focus(FocusState.Keyboard);
            bool shellHeader = !showBack && !overview;
            PaneHeader.MinHeight = shellHeader ? ShellPageHeader.RowHeight : 0;
            if (overview)
            {
                LayoutOverviewFrame(showBack);
                LayoutOverviewTiles();
            }
            else
            {
                double headerLeft = showBack ? 16 : ShellPageHeader.Left;
                double headerTop = shellHeader ? ShellPageHeader.Top(shortPane) : shortPane ? 8 : 11;
                var headerMargin = InWorkshop && compactNavigation ? WorkshopRailMargin(8, 4)
                    : new Thickness(headerLeft, headerTop, 14, shortPane ? 4 : 6);
                if (PaneHeader.Margin != headerMargin)
                    PaneHeader.Margin = headerMargin;
                if (InWorkshop && horizontal)
                    CategoryNavigation.Margin = new Thickness(20, headerMargin.Top, 14, headerMargin.Bottom);
            }

            double detailHostWidth = InWorkshop || IsSettingsDetail ? remaining : Math.Min(remaining, MaxDetailPaneWidth);
            if (!_isOpen)
                DrawerTranslation.X = -(navigationWidth + (DetailPane.Visibility == Visibility.Visible ? detailHostWidth : 0));

            // 一级导航展开且二级详情页折叠时跳过详情树尺寸与卡片改写，避免 gen=1 首次布局在折叠子树上触发 LayoutCycle。
            if (navigationOnly)
                return;

            if (_lastDetailResponsiveLayout is { } detailCached &&
                Math.Abs(detailCached.Width - ActualWidth) < 0.5 &&
                Math.Abs(detailCached.Height - ActualHeight) < 0.5)
                return;
            _lastDetailResponsiveLayout = (ActualWidth, ActualHeight);

            var detailMargin = horizontal ? new Thickness(0, InWorkshop ? 64 : strip.Height, 0, 0) : new Thickness(navigationWidth, 0, 0, 0);
            if (DetailHost.Margin != detailMargin)
                DetailHost.Margin = detailMargin;
            // 两层容器初始宽度为 Auto (NaN)，首次布局时必须显式赋值。
            if (double.IsNaN(DetailHost.Width) || Math.Abs(DetailHost.Width - detailHostWidth) >= 0.5)
                DetailHost.Width = detailHostWidth;
            if (double.IsNaN(DetailPane.Width) || Math.Abs(DetailPane.Width - detailHostWidth) >= 0.5)
                DetailPane.Width = detailHostWidth;
            UpdateDetailPaneClip(detailHostWidth, Math.Max(0, ActualHeight));

            // Align settings with the centered index while letting the backdrop fill the window.
            double inset = Math.Max(detailHostWidth < 640 ? 16 : 24, (detailHostWidth - 1000) / 2);
            double leftMargin = IsSettingsDetail ? inset : compactNavigation ? 12 : detailHostWidth < 900 ? 24 : 32;
            // Keep the entire hit area inside the empty gutter, including at high zoom.
            if (IsSettingsDetail) DialEdge.Width = SettingsDialLayout.RevealWidth(inset);
            double extraGutter = IsSettingsDetail && !HasDetailCategories
                ? MeasureCategoryDial().ExtraGutter(inset) : 0;
            if (DialOpen) LayoutCategoryDial();
            DialGutter.Width = DialOpen ? extraGutter : 0;
            double rightMargin = IsSettingsDetail ? inset : compactNavigation ? 6 : detailHostWidth < 900 ? 28 : detailHostWidth < 1300 ? 44 : 68;
            var contentMargin = new Thickness(leftMargin, InWorkshop ? 4 : ShellPageHeader.DetailTop(shortPane), rightMargin, shortPane ? 10 : 22);
            if (ContentArea.Margin != contentMargin)
                ContentArea.Margin = contentMargin;
            RefreshDialPixelGrid();
            // Pick one field arrangement for both dial states. Widths must not
            // switch between 132 and 168 DIP in the middle of a reveal.
            double detailWidth = Math.Max(0, detailHostWidth - leftMargin - rightMargin - extraGutter);
            bool stackCards = detailWidth < 450;
            _minimumDetailWidth = detailWidth;
            UpdateControl.SetLayoutWidthLimit(detailWidth - UpdatesPageScrollViewer.Padding.Right);
            // Reserve the toggle, gap and card padding even with the dial closed.
            // Otherwise a wrapped description can move all subsequent controls.
            const double toggleAndSpacing = 64 + 12 + 5;
            RememberWindowBoundsText.MaxWidth = extraGutter > 0
                ? Math.Max(0, detailWidth - GeneralSettingsScrollViewer.Padding.Right - toggleAndSpacing)
                : double.PositiveInfinity;
            UpdateAboutAndPortResponsiveLayout(detailWidth);
            GeneralSettingsContent.Spacing = PersonalizationContent.Spacing = shortPane ? 4 : 6;
            // 通用页的两张外观卡片（左侧快捷栏、窗口比例）沿用同样的内边距与窄屏堆叠规则。
            foreach (var card in _appearanceCards.Concat(_generalAppearanceCards))
            {
                card.Padding = shortPane ? new Thickness(1, 9, 4, 9) : new Thickness(1, 13, 4, 13);
                card.MinHeight = shortPane ? 56 : 64;
                if (card.Child is not Grid row)
                    continue;
                row.ColumnDefinitions[1].Width = new GridLength(stackCards ? 0 : detailWidth < 540 ? 132 : 168);
                row.ColumnSpacing = stackCards ? 0 : 12;
                row.RowSpacing = stackCards ? 5 : 0;
                if (row.Children[0] is FrameworkElement label && row.Children[1] is FrameworkElement field)
                {
                    Grid.SetColumnSpan(label, stackCards ? 2 : 1);
                    Grid.SetColumn(field, stackCards ? 0 : 1);
                    Grid.SetColumnSpan(field, stackCards ? 2 : 1);
                    Grid.SetRow(field, stackCards ? 1 : 0);
                }
            }
            Grid.SetColumn(ScaleValuePanel, stackCards ? 0 : 1);
            Grid.SetColumnSpan(ScaleValuePanel, stackCards ? 2 : 1);
            Grid.SetRow(ScaleValuePanel, stackCards ? 2 : 1);
        }
        finally
        {
            _updatingResponsiveLayout = false;
        }
    }
    private void Pane_SizeChanged(object sender, SizeChangedEventArgs args) => UpdateResponsiveLayout();
    private void DetailHost_SizeChanged(object sender, SizeChangedEventArgs args) =>
        UpdateDetailPaneClip(args.NewSize.Width, args.NewSize.Height);

    private void CategoryButton_Click(object sender, RoutedEventArgs args)
    {
        if (sender is Button button)
            OpenCategoryPage(Array.IndexOf(_categories, button));
    }
    private void SelectCategory(int index)
    {
        if (index < 0 || index >= _categories.Length)
            return;

        if (_selectedIndex < 0)
        {
            _lastCategoryIndex = index;
            UpdateSelectionVisuals();
        }
    }

    private void OpenCategoryPage(int index, bool focusDetail = false, SettingSearchResult? search = null,
        string? workshopKind = null)
    {
        if (!_isOpen || _isClosing || index < 0 || index >= _categories.Length)
            return;

        if (_selectedIndex == index)
        {
            if (workshopKind is not null)
                WorkshopControl.SetKindFilter(workshopKind);
            if (focusDetail && FirstCategoryFocusStop(index) is { } currentFirst)
                FocusControl(currentFirst);
            if (search?.Reveal is not null) QueueSettingReveal(search);
            return;
        }

        bool drill = IsSettingsOverview && SectionOf(index) == ShellPage.Settings;
        ChangeSettingsPage(drill, () =>
        {
            SelectDetail(index, focusDetail, search is not null, workshopKind);
            if (drill) RecordPreferenceVisit(index, search);
            if (search?.Reveal is not null) QueueSettingReveal(search);
        });
    }

    private void SelectDetail(int index, bool focusDetail, bool fromSearch, string? workshopKind)
    {
        _personalizationDialog?.Hide();
        int previousIndex = _selectedIndex;
        bool switchingTab = previousIndex >= 0 && DetailPane.Visibility == Visibility.Visible;
        _selectedIndex = _lastCategoryIndex = index;
        SyncNavigationSection();
        if (_categories[index] == PersonalizationButton &&
            !_access.Current.WelcomeSeen.Contains("theme") &&
            !_access.Edit(settings => settings.WelcomeSeen.Add("theme")))
            SetAppearanceSaveFailed(true);
        if (focusDetail)
            EnterLevelSoundRequested?.Invoke(this, EventArgs.Empty);
        CategoryHeading.Text = NavigationLabel(index);
        UpdateCategoryVisibility();
        UpdateSelectionVisuals();
        DetailHost.Visibility = Visibility.Visible;
        DetailPane.Visibility = Visibility.Visible;
        UpdateResponsiveLayout();
        AutomationProperties.SetName(BackButton, _text("back"));
        int deferredGeneration = _pageTransitionGeneration;
        bool suppressEntrance = !_reduceMotion;
        bool enteringWorkshop = UsesWorkshopControl(index) && previousIndex != index;
        // Let the frame presenting the active nav highlight and switched page commit first,
        // then run heavier page content refresh on the next dispatch tick.
        // Workshop and Mods already queue inventory reads. Start those immediately
        // so the tab transition and the data load overlap.
        if (switchingTab && !InWorkshop && !fromSearch)
        {
            _pendingTabRefresh = () =>
            {
                if (_isOpen && !_isClosing && _selectedIndex == index && _pageTransitionGeneration == deferredGeneration)
                    UpdateCategoryContent(suppressChildEntrance: suppressEntrance);
            };
            if (_tabRefreshTimer is null)
            {
                _tabRefreshTimer = DispatcherQueue.CreateTimer();
                _tabRefreshTimer.Interval = TimeSpan.FromMilliseconds(60);
                _tabRefreshTimer.IsRepeating = false;
                _tabRefreshTimer.Tick += (_, _) =>
                {
                    var action = _pendingTabRefresh;
                    _pendingTabRefresh = null;
                    action?.Invoke();
                };
            }
            _tabRefreshTimer.Stop();
            _tabRefreshTimer.Start();
        }
        else
        {
            _tabRefreshTimer?.Stop();
            _pendingTabRefresh = null;
            // Returning from local management keeps the discovery filter. An explicit
            // Browse themes command still takes priority over the previous selection.
            bool restoreDiscovery = previousIndex >= 0 && _categories[previousIndex] == ThemeManagementButton;
            UpdateCategoryContent(suppressChildEntrance: suppressEntrance,
                workshopKind: enteringWorkshop ? workshopKind ?? (restoreDiscovery ? null : "all") : null);
        }
        if (switchingTab && InWorkshop && SectionOf(previousIndex) == ShellPage.Workshop)
            AnimateWorkshopTab(previousIndex, index);
        if (focusDetail && FirstCategoryFocusStop(index) is { } first)
            FocusControl(first);
    }

    private Control? FirstCategoryFocusStop(int index) =>
        index == Array.IndexOf(_categories, PersonalizationButton) ? AppearanceFocusStops().FirstOrDefault() ?? BackButton
            : index == Array.IndexOf(_categories, WidgetsButton) ? WidgetsFocusStops().FirstOrDefault() ?? BackButton
            : index == Array.IndexOf(_categories, NotificationsButton) ? NotificationStops().FirstOrDefault() ?? BackButton
            : index == Array.IndexOf(_categories, AccountButton) ? AccountPreferenceStops().FirstOrDefault() ?? AccountActionButton
            : index == Array.IndexOf(_categories, ConnectionButton) ? ConnectionFocusStops().FirstOrDefault() ?? BackButton
            : index == Array.IndexOf(_categories, SavesButton)
                ? _savesPane?.FocusStops().FirstOrDefault() ?? BackButton
                : index == Array.IndexOf(_categories, RepositoryButton)
                    ? _repositoryManagePane?.FocusStops().FirstOrDefault() ?? BackButton
                : index == Array.IndexOf(_categories, PrecompileButton)
                    ? PrecompileControl.FocusStops().FirstOrDefault() ?? BackButton
                : index == Array.IndexOf(_categories, ModsButton)
                    ? ModsControl.FocusStops().FirstOrDefault() ?? BackButton
                : index == Array.IndexOf(_categories, UpdatesButton) ? UpdateFocusStops().FirstOrDefault() ?? BackButton
                : index == Array.IndexOf(_categories, GeneralButton) ? GeneralSettingsFocusStops().FirstOrDefault() ?? BackButton
                : index == Array.IndexOf(_categories, GameDirectoryButton) ? GameDirectoryControl.FocusStops().FirstOrDefault() ?? BackButton
                : index == Array.IndexOf(_categories, LaunchParamsButton) ? LaunchParamsControl.FocusStops().FirstOrDefault() ?? BackButton
                : UsesWorkshopControl(index) ? WorkshopControl.FocusStops().FirstOrDefault() ?? BackButton
                : index == Array.IndexOf(_categories, PluginsButton) ? PluginsControl.FocusStops().FirstOrDefault() ?? BackButton
                : index == Array.IndexOf(_categories, AiIntegrationButton) ? AiIntegrationControl.FocusStops().FirstOrDefault() ?? BackButton
                : index == Array.IndexOf(_categories, AboutButton) ? AboutFocusStops().FirstOrDefault() ?? BackButton
                : BackButton;

    private void ReturnToNavigation()
    {
        if (!_isOpen || _isClosing)
            return;
        if (_selectedIndex < 0)
        {
            RequestDismiss();
            return;
        }

        BackNavigationRequested?.Invoke(this, EventArgs.Empty);
        ReturnToNavigationWithoutSound();
    }

    internal bool CapturingShortcut => LaunchParamsControl.IsCapturingKeybind;

    internal void HandleEscapeFromOutside()
    {
        if (!_isOpen || _isClosing)
            return;
        if (DismissDial()) return;
        if (IsSettingsOverview && (_showRecentSettings || NavSearchBox.Text.Length > 0))
        {
            ClearSettingResults();
            return;
        }
        if (_selectedIndex >= 0 && _categories[_selectedIndex] == RepositoryButton &&
            _repositoryManagePane?.TryReturnToRepositoryList() == true) return;
        NavigateBackOrDismiss();
    }

    private void NavigateBackOrDismiss(bool keyboard = true)
    {
        if (_selectedIndex >= 0 && _categories[_selectedIndex] == SavesButton &&
            _savesPane?.TryCloseSlotDetails() == true) return;
        BackNavigationRequested?.Invoke(this, EventArgs.Empty);
        if (_selectedIndex >= 0)
            ReturnToNavigationWithoutSound(keyboard);
        else
            RequestDismiss();
    }

    internal bool HasOpenTransientPopup => _personalizationDialog is not null || _themeRemovalMenu is not null || _preferenceMenu is not null ||
        PanelComboBoxes().Append(ConnectionSettingsControl.OpenComboBox)
        .Any(combo => combo?.IsDropDownOpen == true) || _savesPane?.IsMenuOpen == true;

    internal bool IsFocusWithinPane(object? focused)
    {
        for (var element = focused as DependencyObject; element is not null; element = VisualTreeHelper.GetParent(element))
            if (ReferenceEquals(element, this))
                return true;
        return false;
    }

    private void ReturnToNavigationWithoutSound(bool keyboard = true)
    {
        if (!_isOpen || _isClosing || _selectedIndex < 0)
            return;
        if (InLibrary) RequestDismiss();
        else ShowCategoryList(keyboard);
    }

    private void BackButton_Click(object sender, RoutedEventArgs args)
    {
        if (!_isOpen || _isClosing)
            return;
        HideDial(immediate: true);
        NavigateBackOrDismiss(BackButton.FocusState == FocusState.Keyboard);
    }

    private void StartSliderRepeatSound(VirtualKey key)
    {
        if (_sliderRepeatTimer.IsRunning)
            return;
        SliderProgressSoundRequested?.Invoke(this, EventArgs.Empty);
        _sliderRepeatTimer.Start();
    }

    private void StopSliderRepeatSound() => _sliderRepeatTimer.Stop();

    private void Pane_PreviewKeyUp(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key is VirtualKey.Left or VirtualKey.Right)
            StopSliderRepeatSound();
    }

    private void CancelPageTransition()
    {
        FinishWorkshopMotion();
        _pageTransitionGeneration++;
        FinishPageTransition();
    }

    private void FinishPageTransition()
    {
        var story = _pageStoryboard;
        _pageStoryboard = null;
        PreviousSettingsPage.Visibility = Visibility.Collapsed;
        PreviousSettingsPage.Background = null;
        story?.Stop();
    }

    // Capture the outgoing page before switching the overview and detail surfaces.
    private async void ChangeSettingsPage(bool drill, Action change)
    {
        CancelPageTransition();
        int generation = _pageTransitionGeneration;
        bool entering = IsSettingsOverview;
        RenderTargetBitmap? frame = null;
        bool animate = drill && !SuppressSettingsMotion;
        if (animate)
        {
            string query = NavSearchBox.Text;
            frame = await _settingsCapture.CaptureAsync(SettingsPages);
            // The overview remains interactive while the outgoing frame is captured.
            if (entering && query != NavSearchBox.Text) return;
        }
        if (generation != _pageTransitionGeneration || !_isOpen || _isClosing) return;

        change();
        LauncherCrashContext.Record(LauncherCrashContext.Action.Ready);
        if (!animate || SuppressSettingsMotion || generation != _pageTransitionGeneration || !_isOpen || _isClosing) return;
        try
        {
            // The 36 ms capture budget only affects the outgoing layer. Even if a
            // preceding capture is still pending, the live page always animates.
            var story = _pageStoryboard = new Storyboard { FillBehavior = FillBehavior.HoldEnd };
            double start = entering ? .955 : 1.045;
            Add(SettingsPageScale, "ScaleX", start, 1, 250);
            Add(SettingsPageScale, "ScaleY", start, 1, 250);
            Add(SettingsPages, "Opacity", 0, 1, 180);
            if (frame is not null)
            {
                PreviousSettingsPage.Background = new ImageBrush { ImageSource = frame, Stretch = Stretch.Fill };
                PreviousSettingsPage.Visibility = Visibility.Visible;
                double end = entering ? 1.025 : .975;
                Add(PreviousPageScale, "ScaleX", 1, end, 155);
                Add(PreviousPageScale, "ScaleY", 1, end, 155);
                Add(PreviousSettingsPage, "Opacity", 1, 0, 145);
            }
            story.Completed += (_, _) =>
            {
                if (ReferenceEquals(story, _pageStoryboard)) FinishPageTransition();
            };
            story.Begin();

            void Add(DependencyObject target, string property, double from, double to, int ms)
            {
                var motion = new DoubleAnimation
                {
                    From = from, To = to, Duration = TimeSpan.FromMilliseconds(ms),
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                };
                Storyboard.SetTarget(motion, target);
                Storyboard.SetTargetProperty(motion, property);
                story.Children.Add(motion);
            }
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            System.Diagnostics.Debug.WriteLine($"Settings page transition could not start: {ex}");
            FinishPageTransition();
        }
    }

    private void DetailSearchButton_Click(object sender, RoutedEventArgs args)
    {
        if (!_isOpen || _isClosing || !IsSettingsDetail) return;
        BackNavigationRequested?.Invoke(this, EventArgs.Empty);
        ShowCategoryList(search: true);
    }

    internal void ShowCategoryList(bool keyboard = false, bool search = false)
    {
        if (!_isOpen || _isClosing || IsSettingsOverview || InLibrary) return;
        _personalizationDialog?.Hide();
        ChangeSettingsPage(true, () =>
        {
            StopSliderRepeatSound();
            _lastCategoryIndex = _selectedIndex;
            _selectedIndex = -1;
            SyncNavigationSection();
            DetailHost.Visibility = Visibility.Collapsed;
            DetailPane.Visibility = Visibility.Collapsed;
            CategoryHeading.Text = string.Empty;
            AutomationProperties.SetName(BackButton, _text("close"));
            UpdateCategoryContent();
            UpdateSelectionVisuals();
            UpdateResponsiveLayout();
            OverviewPrepared?.Invoke();
            RestorePreferenceResults();
            RestoreOverviewFocus(keyboard, search || _showRecentSettings);
        });
    }

    /// <summary>
    /// 切换分类页的可见性。存档与仓库管理页首次选中时创建，扫描仍留给第二段。
    /// 打开面板的第一段就调用它，让正确的分类页立刻可见，内容稍后由
    /// <see cref="UpdateCategoryContent"/> 的第二段填充。
    /// </summary>
    private void UpdateCategoryVisibility()
    {
        LauncherCrashContext.Record(LauncherCrashContext.Action.Settings,
            _selectedIndex >= 0 && _selectedIndex < _categories.Length ? _categories[_selectedIndex].Name : "Categories");
        bool Is(Button category) => _selectedIndex == Array.IndexOf(_categories, category);
        bool account = Is(AccountButton);
        bool general = Is(GeneralButton);
        bool personalization = Is(PersonalizationButton);
        bool widgets = Is(WidgetsButton);
        bool about = Is(AboutButton);
        bool connection = Is(ConnectionButton);
        bool repository = Is(RepositoryButton);
        bool saves = Is(SavesButton);
        bool gameDirectory = Is(GameDirectoryButton);
        bool launchParams = Is(LaunchParamsButton);
        bool precompile = Is(PrecompileButton);
        bool mods = Is(ModsButton);
        bool updates = Is(UpdatesButton);
        bool managingThemes = Is(ThemeManagementButton);
        bool workshop = Is(WorkshopButton) || managingThemes;
        bool plugins = Is(PluginsButton);
        bool aiIntegration = Is(AiIntegrationButton);

        AccountScrollViewer.Visibility = account ? Visibility.Visible : Visibility.Collapsed;
        NotificationsScrollViewer.Visibility = Is(NotificationsButton) ? Visibility.Visible : Visibility.Collapsed;
        GeneralSettingsScrollViewer.Visibility = general ? Visibility.Visible : Visibility.Collapsed;
        PersonalizationScrollViewer.Visibility = personalization ? Visibility.Visible : Visibility.Collapsed;
        WidgetsScrollViewer.Visibility = widgets ? Visibility.Visible : Visibility.Collapsed;
        AboutScrollViewer.Visibility = about ? Visibility.Visible : Visibility.Collapsed;
        if (about)
            RefreshAboutPeople();
        else
            CancelAboutAvatars();
        EmptyContent.Visibility = Visibility.Collapsed;
        ConnectionSettingsControl.Visibility = connection ? Visibility.Visible : Visibility.Collapsed;
        if (saves) EnsureSavesPane().Visibility = Visibility.Visible;
        else if (_savesPane is { } savesPane) savesPane.Visibility = Visibility.Collapsed;
        if (repository) EnsureRepositoryManagePane().Visibility = Visibility.Visible;
        else if (_repositoryManagePane is { } pane) pane.Visibility = Visibility.Collapsed;
        GameDirectoryControl.Visibility = gameDirectory ? Visibility.Visible : Visibility.Collapsed;
        LaunchParamsControl.Visibility = launchParams ? Visibility.Visible : Visibility.Collapsed;
        PrecompileControl.Visibility = precompile ? Visibility.Visible : Visibility.Collapsed;
        ModsControl.Visibility = mods ? Visibility.Visible : Visibility.Collapsed;
        UpdatesPageScrollViewer.Visibility = updates ? Visibility.Visible : Visibility.Collapsed;
        WorkshopControl.SetThemeManagement(managingThemes);
        WorkshopControl.Visibility = workshop ? Visibility.Visible : Visibility.Collapsed;
        if (!workshop) WorkshopControl.StopSearchDelay();
        PluginsControl.Visibility = plugins ? Visibility.Visible : Visibility.Collapsed;
        AiIntegrationControl.Visibility = aiIntegration ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateCategoryContent(bool suppressChildEntrance = false, string? workshopKind = null)
    {
        // 先切换各分类页的可见性，再按分类填内容。
        UpdateCategoryVisibility();
        bool childReduceMotion = _reduceMotion || suppressChildEntrance;
        var account = _selectedIndex == Array.IndexOf(_categories, AccountButton);
        var personalization = _selectedIndex == Array.IndexOf(_categories, PersonalizationButton);
        var widgets = _selectedIndex == Array.IndexOf(_categories, WidgetsButton);
        var about = _selectedIndex == Array.IndexOf(_categories, AboutButton);
        var general = _selectedIndex == Array.IndexOf(_categories, GeneralButton);
        var connection = _selectedIndex == Array.IndexOf(_categories, ConnectionButton);
        var saves = _selectedIndex == Array.IndexOf(_categories, SavesButton);
        var repository = _selectedIndex == Array.IndexOf(_categories, RepositoryButton);
        var gameDirectory = _selectedIndex == Array.IndexOf(_categories, GameDirectoryButton);
        var launchParams = _selectedIndex == Array.IndexOf(_categories, LaunchParamsButton);
        var precompile = _selectedIndex == Array.IndexOf(_categories, PrecompileButton);
        var mods = _selectedIndex == Array.IndexOf(_categories, ModsButton);
        var updates = _selectedIndex == Array.IndexOf(_categories, UpdatesButton);
        var workshop = _selectedIndex == Array.IndexOf(_categories, WorkshopButton);
        var plugins = _selectedIndex == Array.IndexOf(_categories, PluginsButton);
        var aiIntegration = _selectedIndex == Array.IndexOf(_categories, AiIntegrationButton);

        // 「存档」显示存档段；「仓库」显示本地仓库管理（重扫占用 + 播进场动画）。
        if (saves)
            EnsureSavesPane().ShowSection(true, SuppressSettingsMotion, suppressChildEntrance);
        else if (repository)
            EnsureRepositoryManagePane().Activate(childReduceMotion);
        else if (mods)
            RefreshModsCategory();
        else if (workshop)
        {
            if (workshopKind is not null) WorkshopControl.SetKindFilter(workshopKind);
            else WorkshopControl.OnOpened();
        }
        else if (plugins)
            PluginsControl.RefreshIfChanged();
        else if (aiIntegration)
            AiIntegrationControl.Refresh();
        EmptySectionMessage.Text = string.Empty;
        EmptySectionIcon.Glyph = "\uE839";
        if (!connection)
            ConnectionSettingsControl.CancelPendingProbe();
        if (!precompile)
            PrecompileControl.CancelNvidiaProbe();

        // Keep Stage 2 content settled horizontally so it glides cleanly with the single
        // Composition transition without conflicting vertical card bounce.
        if (account)
        {
            RefreshAccountContent();
            AccountContent.Opacity = 1;
            AccountTranslation.Y = 0;
        }
        if (_selectedIndex == Array.IndexOf(_categories, NotificationsButton))
        {
            BuildNotifications();
            NotificationsScrollViewer.ChangeView(null, 0, null, true);
        }
        if (general)
        {
            SyncGeneralLaunchControls();
            GeneralSettingsScrollViewer.ChangeView(null, 0, null, true);
        }
        if (widgets)
        {
            WidgetsScrollViewer.ChangeView(null, 0, null, true);
            RefreshWidgetsPage();
        }
        if (connection)
        {
            ConnectionSettingsControl.RefreshFromRuntime();
            ConnectionSettingsControl.AnimateEntrance(reduceMotion: true);
        }
        if (personalization)
        {
            PersonalizationScrollViewer.ChangeView(null, 0, null, true);
            if (childReduceMotion)
            {
                _appearanceStoryboard?.Stop();
                _appearanceStoryboard = null;
                PersonalizationContent.Opacity = 1;
                PersonalizationTranslation.Y = 0;
                foreach (var card in _appearanceCards)
                    card.Opacity = 1;
            }
            else
            {
                AnimateAppearanceCards();
            }
        }
        if (updates)
        {
            // 面板自己滚到顶：启动器更新与仓库更新每次都从同一处开始读。
            UpdatesPageScrollViewer.ChangeView(null, 0, null, true);
            UpdateControl.Refresh();
            OpenUpdateCenter(childReduceMotion);
            UpdateControl.AnimateEntrance(childReduceMotion);
        }
        if (about)
        {
            AboutScrollViewer.ChangeView(null, 0, null, true);
            if (childReduceMotion)
            {
                _aboutStoryboard?.Stop();
                AboutContent.Opacity = 1;
                AboutTranslation.Y = 0;
            }
            else
            {
                AnimateAboutContent();
            }
        }
        if (gameDirectory)
        {
            GameDirectoryControl.Refresh();
            GameDirectoryControl.AnimateEntrance(childReduceMotion);
        }
        if (launchParams)
        {
            LaunchParamsControl.Refresh();
            LaunchParamsControl.AnimateEntrance(childReduceMotion);
        }
        if (precompile)
        {
            PrecompileControl.Refresh();
            PrecompileControl.AnimateEntrance(childReduceMotion);
        }
        if (!account && XamlRoot is { } root && ReferenceEquals(FocusManager.GetFocusedElement(root), AccountActionButton))
            SectionFocusTarget.Focus(FocusState.Programmatic);
    }

    private void AnimateAccountContent()
    {
        _accountStoryboard?.Stop();
        if (_reduceMotion)
        {
            AccountContent.Opacity = 1;
            AccountTranslation.Y = 0;
            return;
        }

        AccountContent.Opacity = 0;
        AccountTranslation.Y = 10;
        var storyboard = CreateContentEntrance(AccountContent, AccountTranslation, 230, 290);
        _accountStoryboard = storyboard;
        storyboard.Begin();
    }

    private void AnimateEmptyContent()
    {
        _emptyStoryboard?.Stop();
        if (_reduceMotion)
        {
            EmptyContent.Opacity = 1;
            EmptyTranslation.Y = 0;
            return;
        }

        EmptyContent.Opacity = 0;
        EmptyTranslation.Y = 8;
        var storyboard = CreateContentEntrance(EmptyContent, EmptyTranslation, 220, 280);
        _emptyStoryboard = storyboard;
        storyboard.Begin();
    }

    private static Storyboard CreateContentEntrance(FrameworkElement content, TranslateTransform translation,
        int fadeMilliseconds, int moveMilliseconds)
    {
        var storyboard = new Storyboard();
        var fade = new DoubleAnimation
        {
            To = 1,
            Duration = TimeSpan.FromMilliseconds(fadeMilliseconds),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        Storyboard.SetTarget(fade, content);
        Storyboard.SetTargetProperty(fade, "Opacity");
        storyboard.Children.Add(fade);

        var move = new DoubleAnimation
        {
            To = 0,
            Duration = TimeSpan.FromMilliseconds(moveMilliseconds),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        Storyboard.SetTarget(move, translation);
        Storyboard.SetTargetProperty(move, "Y");
        storyboard.Children.Add(move);
        return storyboard;
    }
    private void AnimateAboutContent()
    {
        _aboutStoryboard?.Stop();
        if (_reduceMotion) { AboutContent.Opacity = 1; AboutTranslation.Y = 0; return; }
        AboutContent.Opacity = 0; AboutTranslation.Y = 12;
        var storyboard = new Storyboard();
        var fade = new DoubleAnimation { To = 1, Duration = TimeSpan.FromMilliseconds(240), EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
        Storyboard.SetTarget(fade, AboutContent); Storyboard.SetTargetProperty(fade, "Opacity"); storyboard.Children.Add(fade);
        var move = new DoubleAnimation { To = 0, Duration = TimeSpan.FromMilliseconds(300), EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
        Storyboard.SetTarget(move, AboutTranslation); Storyboard.SetTargetProperty(move, "Y"); storyboard.Children.Add(move);
        _aboutStoryboard = storyboard; storyboard.Begin();
    }
    private void AnimateAppearanceCards()
    {
        _appearanceStoryboard?.Stop();
        _appearanceStoryboard = null;
        if (_reduceMotion) { PersonalizationContent.Opacity = 1; PersonalizationTranslation.Y = 0; foreach (var card in _appearanceCards) card.Opacity = 1; return; }
        PersonalizationContent.Opacity = 0;
        PersonalizationTranslation.Y = 6;
        var storyboard = CreateContentEntrance(PersonalizationContent, PersonalizationTranslation, 180, 240);
        for (var i = 0; i < _appearanceCards.Length; i++)
        {
            var card = _appearanceCards[i];
            card.Opacity = 0;
            var cardFade = new DoubleAnimation
            {
                To = 1,
                BeginTime = TimeSpan.FromMilliseconds(Math.Min(i * 18, 90)),
                Duration = TimeSpan.FromMilliseconds(150),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            };
            Storyboard.SetTarget(cardFade, card);
            Storyboard.SetTargetProperty(cardFade, "Opacity");
            storyboard.Children.Add(cardFade);
        }
        storyboard.Completed += (_, _) =>
        {
            if (!ReferenceEquals(_appearanceStoryboard, storyboard))
                return;
            _appearanceStoryboard = null;
            PersonalizationContent.Opacity = 1;
            PersonalizationTranslation.Y = 0;
            foreach (var card in _appearanceCards)
                card.Opacity = 1;
        };
        storyboard.Begin();
    }

    private void RefreshAccountContent()
    {
        if (AccountContent is null)
            return;

        AccountNicknameText.Text = _nickname ?? string.Empty;
        AccountNicknameText.Visibility = _nickname is null ? Visibility.Collapsed : Visibility.Visible;
        bool disabled = LauncherOnlineStatus.AccountsDisabled;
        bool waiting = !disabled && _pending && _nickname is not null;
        bool canAuthorize = !disabled && _pending && _authorizationPageReady;
        AccountWaitingText.Text = waiting ? _text("accountWaiting") : string.Empty;
        AccountWaitingText.Visibility = waiting ? Visibility.Visible : Visibility.Collapsed;
        string? statusText = disabled ? _text("accountIpDisabled") : _statusTextOverride ?? (_statusKey is null ? null : _text(_statusKey));
        AccountStatusText.Text = statusText ?? string.Empty;
        AccountStatusText.Visibility = statusText is null ? Visibility.Collapsed : Visibility.Visible;
        AccountExpiresText.Text = _expiresText ?? string.Empty;
        AccountExpiresText.Visibility = _expiresText is null || _nickname is null ? Visibility.Collapsed : Visibility.Visible;
        AuthorizationPageHint.Visibility = canAuthorize ? Visibility.Visible : Visibility.Collapsed;
        AccountDetails.Visibility = _nickname is null ? Visibility.Collapsed : Visibility.Visible;
        AccountPreferencesCard.Visibility = _nickname is null || !_accountPreferencesReady ? Visibility.Collapsed : Visibility.Visible;
        UsernameValue.Text = _username ?? string.Empty;
        UidValue.Text = _uid ?? string.Empty;
        RankValue.Text = _text("accountNoRank");
        AccountActionText.Text = _text(_nickname is not null ? "accountSignOut" : _pending ? "accountCancel" : "accountSignIn");
        AccountActionIcon.Glyph = _pending ? "\uE711" : _nickname is null ? "\uE774" : "\uE8AC";
        UpdateAccountPreferenceControls();
        AccountActionButton.IsEnabled = !disabled || _nickname is not null || _pending;
        OpenAuthorizationButton.IsEnabled = canAuthorize;
        OpenAuthorizationButton.Visibility = canAuthorize &&
            _selectedIndex == Array.IndexOf(_categories, AccountButton) ? Visibility.Visible : Visibility.Collapsed;
        AccountActionButton.Visibility = _selectedIndex == Array.IndexOf(_categories, AccountButton) ? Visibility.Visible : Visibility.Collapsed;
        AccountPreferencesHeading.Text = _text("accountPreferencesHeading");
        AccountColorLabel.Text = _text("accountPreferenceColor");
        AccountTitleLabel.Text = _text("accountPreferenceTitle");
        AutomationProperties.SetName(AccountTitleListView, AccountTitleLabel.Text);
        AccountPreferencesSaveButton.Content = _text("accountPreferenceSave");
        AccountTitleHint.Text = _text("accountPreferenceTitleHint");
        AccountBundlesLabel.Text = _text("accountBundlesHeading");
        AccountBundlesEmptyText.Text = _text("accountBundlesEmpty");
        AccountAvatar.ProfilePicture = _avatar;
        AccountAvatar.DisplayName = _nickname ?? string.Empty;
        AccountAvatar.Initials = AccountInitials;
        AutomationProperties.SetName(AccountActionButton, AccountActionText.Text);
    }
    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    private void AccountProfile_SizeChanged(object sender, SizeChangedEventArgs args)
    {
        bool stack = args.NewSize.Width < 820;
        Grid.SetRow(AccountActions, stack ? 1 : 0);
        Grid.SetColumn(AccountActions, stack ? 0 : 2);
        Grid.SetColumnSpan(AccountActions, stack ? 3 : 1);
        AccountActions.Margin = stack ? new Thickness(0, 12, 0, 0) : new Thickness(0);
        AccountActions.Orientation = args.NewSize.Width < 540 ? Orientation.Vertical : Orientation.Horizontal;
    }

    private void AccountActionButton_Click(object sender, RoutedEventArgs args)
    {
        if (_nickname is not null || _pending || !LauncherOnlineStatus.AccountsDisabled)
            AccountActionRequested?.Invoke(this, EventArgs.Empty);
    }
    private void OpenAuthorizationButton_Click(object sender, RoutedEventArgs args)
    {
        if (_pending && _authorizationPageReady && !LauncherOnlineStatus.AccountsDisabled)
            AuthorizationPageRequested?.Invoke(this, EventArgs.Empty);
    }
    private void RevealCategory()
    {
        if (!_isOpen || _isClosing || !InLibrary || !CategoryScroll.IsLoaded) return;
        var selected = _categories[_selectedIndex];
        if (!selected.IsLoaded || selected.Visibility != Visibility.Visible) return;
        double top = selected.TransformToVisual(CategoryScroll).TransformPoint(default).Y;
        double bottom = top + selected.ActualHeight;
        if (top < 0 || bottom > CategoryScroll.ViewportHeight)
            CategoryScroll.ChangeView(null, Math.Max(0, CategoryScroll.VerticalOffset +
                (top < 0 ? top - 5 : bottom - CategoryScroll.ViewportHeight + 5)), null, true);
    }

    private Storyboard? _workshopMotion;
    private Border? _movingDestination;

    private void FinishWorkshopMotion()
    {
        var motion = _workshopMotion;
        _workshopMotion = null;
        motion?.Stop();
        if (_movingDestination is not { } destination) return;
        destination.Opacity = 1;
        _movingDestination = null;
        MovingWorkshopMarker.Visibility = Visibility.Collapsed;
    }

    private void AnimateWorkshopTab(int previous, int index)
    {
        if (_reduceMotion || _highContrast || _appearance.MotionEffects == AppearanceMotionEffects.Speed ||
            LauncherGroup.Parent is not Grid host || !LauncherGroup.IsLoaded) return;
        var source = _libraryLinks.First(l => l.Button == _categories[previous]).Marker;
        var target = _libraryLinks.First(l => l.Button == _categories[index]).Marker;
        if (source.ActualWidth <= 0 || target.ActualWidth <= 0) return;
        var from = source.TransformToVisual(host).TransformPoint(default);
        var to = target.TransformToVisual(host).TransformPoint(default);
        FrameworkElement page = _categories[index] == ModsButton ? ModsControl :
            _categories[index] == PluginsButton ? PluginsControl : WorkshopControl;
        var offset = new TranslateTransform();
        page.RenderTransform = offset;
        var story = _workshopMotion = new Storyboard { FillBehavior = FillBehavior.Stop };
        _movingDestination = target;
        target.Opacity = 0;
        MovingWorkshopMarker.Visibility = Visibility.Visible;
        WorkshopOffset.X = to.X;
        WorkshopOffset.Y = to.Y;
        Add(WorkshopOffset, "X", from.X, to.X, 210);
        Add(WorkshopOffset, "Y", from.Y, to.Y, 210);
        Add(offset, "X", Math.Sign(index - previous) * 26, 0, 230);
        Add(page, "Opacity", .55, 1, 170);
        story.Completed += (_, _) => { if (_workshopMotion == story) FinishWorkshopMotion(); };
        story.Begin();

        void Add(DependencyObject element, string property, double start, double end, int ms)
        {
            var animation = new DoubleAnimation
            {
                From = start, To = end, Duration = TimeSpan.FromMilliseconds(ms),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            Storyboard.SetTarget(animation, element);
            Storyboard.SetTargetProperty(animation, property);
            story.Children.Add(animation);
        }
    }

    private void UpdateSelectionVisuals()
    {
        if (InLibrary) DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, RevealCategory);
        foreach (var link in _libraryLinks)
        {
            bool selected = InLibrary && _categories[_selectedIndex] == link.Button;
            link.Button.Background = (Brush)Resources[_highContrast && selected ? "SelectedCategoryBrush" : "TransparentBrush"];
            _focusFrost.SetPinnedHighlight(link.Button, selected);
            var foreground = (Brush)Resources[selected ? "SelectedCategoryTextBrush" : "CategoryTextBrush"];
            link.Button.Foreground = link.Label.Foreground = foreground;
            link.Icon.Foreground = selected && !_highContrast ? (Brush)Resources["AccentStrongBrush"] : foreground;
            link.Marker.Opacity = selected && link.Marker != _movingDestination ? 1 : 0;
        }
    }

    private void FocusSelectedCategory(int pageGeneration)
    {
        if (!_isOpen || _isClosing || pageGeneration != _pageTransitionGeneration)
            return;
        UpdateSelectionVisuals();
        if (XamlRoot is { } root && FocusManager.GetFocusedElement(root) is Control
            { FocusState: FocusState.Keyboard or FocusState.Pointer } current && IsFocusWithinPane(current))
            return;
        if (_selectedIndex < 0)
            RestoreOverviewFocus(keyboard: false, search: false);
        else if (FirstCategoryFocusStop(_selectedIndex) is { } first)
            FocusControl(first);
        else
            SectionFocusTarget.Focus(FocusState.Programmatic);
    }

    private static bool IsPreferenceEditor(object? element)
    {
        for (var node = element as DependencyObject; node is not null; node = VisualTreeHelper.GetParent(node))
        {
            if (node is TextBox or PasswordBox or RichEditBox or NumberBox or AutoSuggestBox or ComboBox { IsEditable: true })
                return true;
        }
        return false;
    }

    private void Pane_PreviewKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (_personalizationDialog is not null || !_isOpen || _isClosing || XamlRoot is not { } root)
            return;

        var focused = FocusManager.GetFocusedElement(root);
        var key = args.Key;
        if (key == VirtualKey.Escape && _dialPointer != null && DismissDial())
        {
            args.Handled = true;
            return;
        }
        if (_selectedIndex == Array.IndexOf(_categories, LaunchParamsButton) &&
            LaunchParamsControl.IsCapturingKeybind &&
            LaunchParamsControl.TryHandleCaptureKeyDown(args))
            return;
        // 「仓库」页是两级列表：ListView 自己处理 ↑↓ / Enter，「本页」处理 → 进入、← / Esc 返回。
        // 先问它一句，别让分类导航把方向键抢走（否则列表里按一下↓就跳到下一个分类）。
        if (_selectedIndex == Array.IndexOf(_categories, RepositoryButton) &&
            _repositoryManagePane is { } repositoryPane &&
            IsWithin(focused as DependencyObject, repositoryPane) && repositoryPane.WantsKey(key))
            return;
        var openCombo = PanelComboBoxes()
            .Append(ConnectionSettingsControl.OpenComboBox)
            .Append(LaunchParamsControl.OpenComboBox)
            .Append(AiIntegrationControl.OpenComboBox).FirstOrDefault(combo => combo?.IsDropDownOpen == true);
        bool repositoryMenuOpen = _selectedIndex >= 0 &&
            _selectedIndex == Array.IndexOf(_categories, SavesButton) &&
            _savesPane?.IsMenuOpen == true;
        if (repositoryMenuOpen || _themeRemovalMenu is not null || _preferenceMenu is not null)
            return;
        if (openCombo is null && HandleDialKey(focused, key))
        {
            args.Handled = true;
            return;
        }
        if (key == VirtualKey.Enter && focused is ToggleSwitch toggleSwitch)
        {
            args.Handled = true;
            if (toggleSwitch.IsEnabled && !args.KeyStatus.WasKeyDown)
                toggleSwitch.IsOn = !toggleSwitch.IsOn;
            return;
        }
        if (key is VirtualKey.Escape or VirtualKey.Back)
        {
            if (key == VirtualKey.Back && (IsPreferenceEditor(focused) || IsPreferenceEditor(args.OriginalSource)))
                return;
            if (key == VirtualKey.Escape && IsSettingsOverview &&
                (!string.IsNullOrEmpty(NavSearchBox.Text) || _showRecentSettings))
            {
                args.Handled = true;
                ClearSettingResults();
                return;
            }
            args.Handled = true;
            if (openCombo is not null)
            {
                openCombo.IsDropDownOpen = false;
                return;
            }
            if (DismissDial()) return;
            NavigateBackOrDismiss();
            return;
        }
        if (ReferenceEquals(focused, NavSearchBox) || IsWithin(focused as DependencyObject, SettingResults))
        {
            HandleSettingSearchKey(focused, args);
            return;
        }
        var connectionField = ConnectionSettingsControl.FindField(focused);
        var field = FindAppearanceField(focused);
        var accountPreferenceField = FindAccountPreferenceField(focused);
        var category = Array.IndexOf(_categories, focused as Button);
        if (_selectedIndex < 0)
        {
            if (key == VirtualKey.Tab)
            {
                args.Handled = true;
                bool shift = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift)
                    .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
                MoveTab(focused, null, shift);
                return;
            }
            if (ReferenceEquals(focused, OverviewOptions) && key is VirtualKey.Down or VirtualKey.Up &&
                (SettingResults.Visibility == Visibility.Visible || _showRecentSettings || !string.IsNullOrWhiteSpace(NavSearchBox.Text)))
            {
                args.Handled = true;
                if (key == VirtualKey.Down && _settingHits.Length > 0) HandleSettingSearchKey(NavSearchBox, args);
                else FocusControl(NavSearchBox);
                return;
            }
            if (key is VirtualKey.Up or VirtualKey.Down ||
                (category >= 0 && key is VirtualKey.Left or VirtualKey.Right))
            {
                args.Handled = true;
                MoveOverviewFocus(category, key);
                return;
            }
            if (key == VirtualKey.Enter && category >= 0)
            {
                args.Handled = true;
                OpenCategoryPage(category, focusDetail: true);
                return;
            }
            if (key == VirtualKey.Right && (category >= 0 || ReferenceEquals(focused, BackButton)))
            {
                args.Handled = true;
                OpenCategoryPage(category >= 0 ? category : _lastCategoryIndex, focusDetail: true);
                return;
            }
            return;
        }
        if (HandleDetailCategoryKey(category, key))
        {
            args.Handled = true;
            return;
        }
        if (category >= 0 && InWorkshop && LauncherGroup.Orientation == Orientation.Horizontal &&
            key is VirtualKey.Left or VirtualKey.Right or VirtualKey.Down)
        {
            args.Handled = true;
            if (key == VirtualKey.Down) OpenCategoryPage(category, focusDetail: true);
            else
            {
                var tabs = NavigationButtons().ToArray();
                int at = Array.IndexOf(tabs, _categories[category]);
                if (at < 0 || tabs.Length == 0) return;
                var next = tabs[(at + tabs.Length + (key == VirtualKey.Left ? -1 : 1)) % tabs.Length];
                FocusControl(next);
            }
            return;
        }
        if (category >= 0 && (key is VirtualKey.Enter or VirtualKey.Space))
        {
            args.Handled = true;
            OpenCategoryPage(category, focusDetail: true);
            return;
        }
        if (field is Slider slider && (key is VirtualKey.Left or VirtualKey.Right) &&
            ReferenceEquals(slider, ThemeStatusBarScaleSlider))
            StartSliderRepeatSound(key);

        bool generalPage = _selectedIndex == Array.IndexOf(_categories, GeneralButton);
        bool widgetsPage = _selectedIndex == Array.IndexOf(_categories, WidgetsButton);
        bool savesPage = ReferenceEquals(_categories[_selectedIndex], SavesButton);
        bool updatesPage = _selectedIndex == Array.IndexOf(_categories, UpdatesButton);
        bool gameDirectoryPage = _selectedIndex == Array.IndexOf(_categories, GameDirectoryButton);
        bool launchParamsPage = _selectedIndex == Array.IndexOf(_categories, LaunchParamsButton);
        bool modsPage = _selectedIndex == Array.IndexOf(_categories, ModsButton);
        bool workshopPage = UsesWorkshopControl(_selectedIndex);
        bool pluginsPage = _selectedIndex == Array.IndexOf(_categories, PluginsButton);
        bool aboutPage = _selectedIndex == Array.IndexOf(_categories, AboutButton);
        if (savesPage && _savesPane?.IsMenuOpen == true)
            return; // The native popup owns arrows, Tab and Escape while open.
        var previewStops = GetSelectedPageFocusStops();
        var previewField = FindSettingsFocusStop(focused, previewStops);
        if (openCombo is not null)
            return;
        if (IsSettingsDetail && (ReferenceEquals(focused, BackButton) || ReferenceEquals(focused, DetailSearchButton) || ReferenceEquals(focused, DetailOptions)))
        {
            if (key is VirtualKey.Up or VirtualKey.Down)
            {
                args.Handled = true;
                if (previewStops.Length > 0)
                    FocusControl(key == VirtualKey.Down ? previewStops[0] : previewStops[^1]);
                return;
            }
            if (key is VirtualKey.Left or VirtualKey.Right)
            {
                args.Handled = true;
                Control[] actions = [BackButton, DetailSearchButton, DetailOptions];
                int next = Array.IndexOf(actions, (Control)focused!) + (key == VirtualKey.Right ? 1 : -1);
                if ((uint)next < (uint)actions.Length) FocusControl(actions[next]);
                return;
            }
        }
        if (_selectedIndex >= 0 && ReferenceEquals(focused, BackButton) && (key is VirtualKey.Up or VirtualKey.Down))
        {
            args.Handled = true;
            return;
        }
        if (key == VirtualKey.Tab)
        {
            args.Handled = true;
            var shift = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift)
                .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
            MoveTab(focused, field ?? previewField ?? connectionField ?? accountPreferenceField, shift);
            return;
        }

        bool inConnection = _selectedIndex == Array.IndexOf(_categories, ConnectionButton) && connectionField is not null;
        if (inConnection && key is VirtualKey.Up or VirtualKey.Down && focused is not RadioButton)
        {
            args.Handled = true;
            if (ConnectionSettingsControl.FindAdjacent(connectionField!, key == VirtualKey.Down ? 1 : -1) is { } adjacentConnection)
                FocusControl(adjacentConnection);
            return;
        }
        if (_selectedIndex == Array.IndexOf(_categories, AccountButton) && accountPreferenceField is not null &&
            key is VirtualKey.Up or VirtualKey.Down)
        {
            int direction = key == VirtualKey.Down ? 1 : -1;
            if (ReferenceEquals(accountPreferenceField, AccountTitleListView) && focused is ListViewItem rankItem)
            {
                int index = AccountTitleListView.IndexFromContainer(rankItem);
                if (index >= 0 && index + direction >= 0 && index + direction < AccountTitleListView.Items.Count)
                    return; // Let the native multi-select list move between tag choices.
            }
            args.Handled = true;
            if (FindAdjacentAccountPreference(accountPreferenceField, direction) is { } adjacentAccount)
                FocusControl(adjacentAccount);
            return;
        }

        if (previewField is not null)
        {
            if (key is VirtualKey.Up or VirtualKey.Down)
            {
                args.Handled = true;
                int direction = key == VirtualKey.Down ? 1 : -1;
                if (savesPage)
                {
                    FocusControl(_savesPane?.FindSlotNeighbor(previewField, previewStops, vertical: true, direction)
                        ?? SectionFocusTarget);
                    return;
                }
                int target = Array.IndexOf(previewStops, previewField) + direction;
                var sameRow = generalPage ? FindGeneralHorizontalStop(previewField, direction)
                    : updatesPage ? FindUpdateHorizontalStop(previewField, direction)
                    : launchParamsPage ? LaunchParamsControl.FindHorizontalStop(previewField, direction)
                    : aboutPage ? FindAboutHorizontalStop(previewField, direction)
                    : null;
                if (target >= 0 && target < previewStops.Length && ReferenceEquals(previewStops[target], sameRow))
                    target += direction;
                FocusControl(target >= 0 && target < previewStops.Length ? previewStops[target] : SectionFocusTarget);
                return;
            }
            if (key is VirtualKey.Left or VirtualKey.Right)
            {
                if (previewField is TextBox or NumberBox or Slider)
                    return;
                args.Handled = true;
                int direction = key == VirtualKey.Right ? 1 : -1;
                var next = savesPage ? _savesPane?.FindHorizontalStop(previewField, direction)
                    : workshopPage ? WorkshopControl.FindHorizontalStop(previewField, direction)
                    : generalPage ? FindGeneralHorizontalStop(previewField, direction)
                    : updatesPage ? FindUpdateHorizontalStop(previewField, direction)
                    : launchParamsPage ? LaunchParamsControl.FindHorizontalStop(previewField, direction)
                    : aboutPage ? FindAboutHorizontalStop(previewField, direction)
                    : null;
                if (next is not null || direction < 0)
                    FocusControl(next ?? SectionFocusTarget);
                return;
            }
            return; // Enter and Space continue to the focused native control.
        }

        if (key is VirtualKey.Up or VirtualKey.Down)
        {
            var direction = key == VirtualKey.Down ? 1 : -1;
            if (ReferenceEquals(accountPreferenceField, AccountTitleListView) && focused is ListViewItem rankItem)
            {
                var index = AccountTitleListView.IndexFromContainer(rankItem);
                if (index >= 0 && index + direction >= 0 && index + direction < AccountTitleListView.Items.Count)
                    return; // Let the native multi-select list move between tag choices.
            }
            args.Handled = true;
            if (field is not null && !IsAccountPreferenceField(field))
            {
                if (FindAdjacentField(field, direction) is { } adjacent)
                    FocusControl(adjacent);
            }
            else
            {
                int current = category >= 0 ? category : _selectedIndex;
                var items = NavigationButtons().ToArray();
                if (items.Length == 0) return;
                int target = (Array.IndexOf(items, _categories[current]) + direction + items.Length) % items.Length;
                SelectCategory(Array.IndexOf(_categories, items[target]));
                FocusControl(items[target]);
            }
            return;
        }
        if (key == VirtualKey.Enter && field is ComboBox selectedCombo)
        {
            args.Handled = true;
            selectedCombo.IsDropDownOpen = true;
            return;
        }
        if (key == VirtualKey.Enter && connectionField is ComboBox routeCombo)
        {
            args.Handled = true;
            routeCombo.IsDropDownOpen = true;
            return;
        }
        if (key == VirtualKey.Right && category >= 0)
        {
            args.Handled = true;
            OpenCategoryPage(category, focusDetail: true);
            return;
        }
        if (key == VirtualKey.Left && ReferenceEquals(focused, BackButton))
        {
            args.Handled = true;
            ReturnToNavigation();
            return;
        }
        if (key == VirtualKey.Left && field is Slider)
            return;
        if (key == VirtualKey.Left && !ReferenceEquals(field, UiScaleNumberBox))
        {
            bool fromConnection = connectionField is not null && focused is not TextBox && focused is not RadioButton;
            bool fromDetail = field is not null || fromConnection || ReferenceEquals(focused, AccountActionButton)
                || UpdateFocusStops().Contains(focused as Control);
            if (category >= 0)
            {
                args.Handled = true;
                return;
            }
            if (fromDetail)
            {
                args.Handled = true;
                FocusControl(SectionFocusTarget);
            }
            return;
        }
    }

    private Control? FindAppearanceField(object? focused)
    {
        for (var element = focused as DependencyObject; element is not null && !ReferenceEquals(element, this); element = VisualTreeHelper.GetParent(element))
            if (element is Control control && (_appearanceFields.Contains(control) || IsAccountPreferenceField(control)))
                return control;
        return null;
    }

    private Control? FindAccountPreferenceField(object? focused)
    {
        for (var element = focused as DependencyObject; element is not null && !ReferenceEquals(element, this); element = VisualTreeHelper.GetParent(element))
            if (element is Control control && IsAccountPreferenceField(control))
                return control;
        return null;
    }

    private bool IsAccountPreferenceField(Control control) =>
        ReferenceEquals(control, AccountColorComboBox) ||
        ReferenceEquals(control, AccountTitleModeComboBox) || ReferenceEquals(control, AccountTitleListView) ||
        ReferenceEquals(control, AccountPreferencesSaveButton) || ReferenceEquals(control, OpenAuthorizationButton) ||
        ReferenceEquals(control, AccountActionButton) || ReferenceEquals(control, StarScoutAdviceButton) ||
        ReferenceEquals(control, StarScoutTelemetryToggle);

    private Control[] AccountPreferenceStops()
    {
        var stops = new List<Control>();
        stops.AddRange([OpenAuthorizationButton, AccountActionButton]);
        if (_accountPreferencesReady && AccountPreferencesCard.Visibility == Visibility.Visible)
            stops.AddRange([AccountColorComboBox, AccountTitleModeComboBox, AccountTitleListView, AccountPreferencesSaveButton]);
        stops.AddRange([StarScoutAdviceButton, StarScoutTelemetryToggle]);
        return stops.Where(control => control.Visibility == Visibility.Visible && control.IsEnabled).ToArray();
    }

    private Control? FindAdjacentAccountPreference(Control field, int direction)
    {
        var stops = AccountPreferenceStops();
        int next = Array.IndexOf(stops, field) + direction;
        return next >= 0 && next < stops.Length ? stops[next] : null;
    }

    private static bool IsAppearanceStop(Control field)
    {
        if (!field.IsEnabled) return false;
        for (FrameworkElement? node = field; node is not null; node = node.Parent as FrameworkElement)
            if (node.Visibility == Visibility.Collapsed) return false;
        return true;
    }

    private Control[] AppearanceFocusStops()
    {
        // Author slots may have moved out of the original stack. Exclude the fields owned by dialogs.
        var stops = _appearanceFields.Where(field => IsAppearanceStop(field) &&
            (IsWithin(field, PersonalizationMainPanel) || IsWithin(field, SettingsPages))).ToArray();
        if (!SettingsPages.IsLoaded || stops.Any(field => !field.IsLoaded)) return stops;
        return stops.Select(field => (field, point: field.TransformToVisual(SettingsPages).TransformPoint(default)))
            .OrderBy(entry => Math.Round(entry.point.Y)).ThenBy(entry => entry.point.X)
            .Select(entry => entry.field).ToArray();
    }

    private Control? FindAdjacentField(Control field, int direction)
    {
        var stops = AppearanceFocusStops();
        int next = Array.IndexOf(stops, field) + direction;
        return next >= 0 && next < stops.Length ? stops[next] : null;
    }

    private static bool IsWithin(DependencyObject? element, DependencyObject ancestor)
    {
        for (; element is not null; element = VisualTreeHelper.GetParent(element))
            if (ReferenceEquals(element, ancestor))
                return true;
        return false;
    }

    private void RestoreOverviewFocus(bool keyboard, bool search)
    {
        string query = NavSearchBox.Text;
        Control target = search || !string.IsNullOrWhiteSpace(query) ? NavSearchBox : _categories[_lastCategoryIndex];
        var state = keyboard || search ? FocusState.Keyboard : FocusState.Programmatic;
        if (FocusControl(target, state) || XamlRoot is not { } root) return;

        // A newly visible overview may need one layout pass. Never reclaim focus from a later action.
        int generation = _pageTransitionGeneration;
        object? previous = FocusManager.GetFocusedElement(root);
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (!IsOpenAndActive || !IsSettingsOverview || generation != _pageTransitionGeneration ||
                XamlRoot != root || NavSearchBox.Text != query ||
                !ReferenceEquals(previous, FocusManager.GetFocusedElement(root))) return;
            FocusControl(target, state);
        });
    }

    private bool FocusControl(Control control, FocusState state = FocusState.Keyboard)
    {
        if (ReferenceEquals(control, BackButton) && BackButton.Visibility != Visibility.Visible)
            control = SectionFocusTarget;
        if (!control.Focus(state)) return false;
        control.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = !_reduceMotion });
        return true;
    }

    private Control[] GetSelectedPageFocusStops()
    {
        if (_selectedIndex < 0 || _selectedIndex >= _categories.Length)
            return Array.Empty<Control>();

        Control[] stops = ReferenceEquals(_categories[_selectedIndex], GeneralButton) ? GeneralSettingsFocusStops()
            : ReferenceEquals(_categories[_selectedIndex], SavesButton) ? _savesPane?.FocusStops() ?? []
            : ReferenceEquals(_categories[_selectedIndex], RepositoryButton) ? _repositoryManagePane?.FocusStops() ?? []
            : ReferenceEquals(_categories[_selectedIndex], PrecompileButton) ? PrecompileControl.FocusStops()
            : ReferenceEquals(_categories[_selectedIndex], PersonalizationButton) ? AppearanceFocusStops()
            : ReferenceEquals(_categories[_selectedIndex], WidgetsButton) ? WidgetsFocusStops()
            : ReferenceEquals(_categories[_selectedIndex], ConnectionButton) ? ConnectionFocusStops()
            : ReferenceEquals(_categories[_selectedIndex], NotificationsButton) ? NotificationStops()
            : ReferenceEquals(_categories[_selectedIndex], AccountButton) ? AccountPreferenceStops()
            : ReferenceEquals(_categories[_selectedIndex], UpdatesButton) ? UpdateFocusStops()
            : ReferenceEquals(_categories[_selectedIndex], GameDirectoryButton) ? GameDirectoryControl.FocusStops()
            : ReferenceEquals(_categories[_selectedIndex], LaunchParamsButton) ? LaunchParamsControl.FocusStops()
            : ReferenceEquals(_categories[_selectedIndex], ModsButton) ? ModsControl.FocusStops()
            : UsesWorkshopControl(_selectedIndex) ? WorkshopControl.FocusStops()
            : ReferenceEquals(_categories[_selectedIndex], PluginsButton) ? PluginsControl.FocusStops()
            : ReferenceEquals(_categories[_selectedIndex], AiIntegrationButton) ? AiIntegrationControl.FocusStops()
            : ReferenceEquals(_categories[_selectedIndex], AboutButton) ? AboutFocusStops()
            : Array.Empty<Control>();
        return stops.Where(control => control.Visibility == Visibility.Visible && control.IsEnabled).ToArray();
    }

    private void MoveTab(object? focused, Control? field, bool shift)
    {
        var stops = new List<Control>();
        if (BackButton.Visibility == Visibility.Visible) stops.Add(BackButton);
        if (IsSettingsDetail) stops.AddRange([DetailSearchButton, DetailOptions]);
        if (DialFocusStop is { } dial) stops.Add(dial);
        if (NavSearchHost.Visibility == Visibility.Visible && NavSearchBox.IsEnabled)
            stops.Add(NavSearchBox);
        if (NavSearchHost.Visibility == Visibility.Visible) stops.Add(OverviewOptions);
        if (SettingResults.Visibility == Visibility.Visible) stops.Add(SettingResults);
        else if (CategoryScroll.Visibility == Visibility.Visible) stops.AddRange(NavigationButtons());
        stops.AddRange(GetSelectedPageFocusStops()
            .Where(control => control.Visibility == Visibility.Visible && control.IsEnabled));
        if (stops.Count == 0) return;

        int index = stops.IndexOf(field ?? focused as Control ?? BackButton);
        // 焦点落在仓库列表的某一行上时，行本身不是一个焦点站：按它所在的列表算。
        if (index < 0 && focused is DependencyObject node)
            index = stops.FindIndex(stop => IsWithin(node, stop));
        int next = index < 0 ? (shift ? stops.Count - 1 : 0) : (index + (shift ? -1 : 1) + stops.Count) % stops.Count;
        int categoryIndex = Array.IndexOf(_categories, stops[next] as Button);
        if (_selectedIndex < 0 && categoryIndex >= 0)
        {
            _lastCategoryIndex = categoryIndex;
            UpdateSelectionVisuals();
        }
        if (stops[next] == DialEdge) ShowDial(keyboard: true);
        else FocusControl(stops[next]);
    }
    private void Backdrop_Tapped(object sender, TappedRoutedEventArgs args)
    {
        if (!ReferenceEquals(args.OriginalSource, Backdrop))
            return;
        BackNavigationRequested?.Invoke(this, EventArgs.Empty);
        if (_selectedIndex >= 0)
            ReturnToNavigationWithoutSound(keyboard: false);
        else
            RequestDismiss();
    }

    private void ThemeComboBox_SelectionChanged(object sender, SelectionChangedEventArgs args) { if (_appearanceReady && ThemeComboBox.IsEnabled && GetTag(ThemeComboBox) is string tag && Enum.TryParse<AppearanceTheme>(tag, true, out var value)) Commit(_appearance with { Theme = value }); }
    private void WindowStyleComboBox_SelectionChanged(object sender, SelectionChangedEventArgs args) { if (_appearanceReady && WindowStyleComboBox.IsEnabled && GetTag(WindowStyleComboBox) is string tag && Enum.TryParse<AppearanceWindowStyle>(tag, true, out var value)) Commit(_appearance with { WindowStyle = value }); }
    private void MotionEffectsComboBox_SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (_appearanceReady && GetTag(MotionEffectsComboBox) is string tag &&
            Enum.TryParse<AppearanceMotionEffects>(tag, true, out var value))
            Commit(_appearance with { MotionEffects = value });
    }
    private void WindowRatioComboBox_SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (_appearanceReady && GetTag(WindowRatioComboBox) is string tag && Enum.TryParse<AppearanceAspectRatio>(tag, out var ratio))
            Commit(_appearance with { WindowRatio = ratio });
    }
    private void UiScaleModeComboBox_SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (!_appearanceReady || GetTag(UiScaleModeComboBox) is not { } mode)
            return;

        var scaleMode = mode switch
        {
            "Adaptive" => AppearanceScaleMode.Adaptive,
            "Custom" => AppearanceScaleMode.Custom,
            _ => AppearanceScaleMode.System
        };
        int? scale = scaleMode == AppearanceScaleMode.Custom
            ? double.IsFinite(UiScaleNumberBox.Value) ? ReadScale(UiScaleNumberBox.Value) : 100
            : null;
        Commit(_appearance with { UiScale = scale, ScaleMode = scaleMode });
    }
    private void UiScaleNumberBox_ValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (!_appearanceReady || _appearance.ScaleMode != AppearanceScaleMode.Custom || _appearance.UiScale is not int current)
            return;

        int scale = double.IsFinite(args.NewValue) ? ReadScale(args.NewValue) : current;
        if (sender.Value != scale)
        {
            _appearanceReady = false;
            sender.Value = scale;
            _appearanceReady = true;
        }
        Commit(_appearance with { UiScale = scale });
    }
    private static int ReadScale(double value) => (int)Math.Round(Math.Clamp(value,
        LauncherAppearanceSettings.MinimumUiScale, LauncherAppearanceSettings.MaximumUiScale), MidpointRounding.AwayFromZero);
    private static string? GetTag(ComboBox combo) => (combo.SelectedItem as ComboBoxItem)?.Tag as string;
    internal void InvalidatePendingWallpaperImport() => WallpaperImportGeneration++;

    internal Func<LauncherAppearanceSettings, LauncherAppearanceSettings, bool, bool>? SaveAppearance { private get; set; }

    private bool Commit(LauncherAppearanceSettings settings, bool reset = false)
    {
        if (settings == _appearance)
            return true;
        var previous = _appearance;
        bool saved = SaveAppearance?.Invoke(previous, settings, reset) == true;
        // The window synchronously applies the accepted value or the session-only preview.
        if (_appearance != previous)
            _appearanceChanged.Publish(_appearance);
        return saved;
    }

    private void RequestDismiss(bool shellTransition = false)
    {
        if (!_isOpen || _isClosing)
            return;
        // A user backing out of a top-level page takes the reverse shell
        // transition. Programmatic dismissals still complete their own task.
        if (_openedFromShell && !shellTransition && _pendingDismissal is null && ShellBackRequested is { } goBack)
        {
            goBack();
            return;
        }
        StopSliderRepeatSound();
        CancelPageTransition();
        _isClosing = true;
        HideDial(immediate: true);
        CancelAboutAvatars();
        ClearPreferenceNavigation();
        _personalizationDialog?.Hide();
        Closing?.Invoke(this, EventArgs.Empty);
        // 先取消自检，等抽屉滑出后再折叠子页，避免动画中途露出空白底板。
        AiIntegrationControl.Deactivate();
        _repositoryManagePane?.Deactivate();
        Animate(false, ++_animationGeneration, shellTransition);
    }
    private void Animate(bool opening, int generation, bool shellTransition = false)
    {
        int pageGeneration = _pageTransitionGeneration;
        // Stop 会还原基础值，反向开合前先记录当前进度。
        double progress = Math.Clamp(Backdrop.Opacity, 0, 1);
        _activeStoryboard?.Stop();
        _activeStoryboard = null;
        Backdrop.Opacity = progress;
        LogBackdropState(opening ? "打开动画开始" : "返回主界面动画开始", opening, generation);
        double closedDrawerOffset = !_usesShellBackground
            ? -(PaneWidth + (DetailPane.Visibility == Visibility.Visible ? DetailWidth : 0)) : -22;
        if (opening && !_usesShellBackground) EnsureHomeBlur();
        double target = opening ? 1 : 0;
        double durationMs = (opening ? 250 : 240) * Math.Abs(target - progress);
        DrawerTranslation.X = closedDrawerOffset * (1 - progress);
        // Top-level navigation owns both directions. Keep the pane's normal
        // drawer transition for all other entry points and subsequent dismissals.
        if (shellTransition || _reduceMotion || _highContrast || _appearance.MotionEffects == AppearanceMotionEffects.Speed || durationMs < 1)
        {
            OverlayRoot.Opacity = 1;
            Backdrop.Opacity = opening ? 1 : 0;
            PaneTranslation.X = 0;
            DrawerTranslation.X = opening ? 0 : closedDrawerOffset;
            CompleteAnimation(opening, generation, pageGeneration);
            return;
        }
        var storyboard = new Storyboard();
        // 位移和压暗共享时长、曲线；合成器从压暗进度派生模糊强度与裁剪边界。
        AddSpline(DrawerTranslation, nameof(TranslateTransform.X), DrawerTranslation.X, opening ? 0 : closedDrawerOffset);
        AddSpline(Backdrop, nameof(UIElement.Opacity), progress, target);
        if (_usesShellBackground)
            AddSpline(DrawerHost, nameof(UIElement.Opacity), progress, target);
        storyboard.Completed += (_, _) => CompleteAnimation(opening, generation, pageGeneration);
        _activeStoryboard = storyboard;
        storyboard.Begin();

        void AddSpline(DependencyObject target, string property, double from, double to)
        {
            var anim = new DoubleAnimationUsingKeyFrames { };
            anim.KeyFrames.Add(new DiscreteDoubleKeyFrame { KeyTime = KeyTime.FromTimeSpan(TimeSpan.Zero), Value = from });
            anim.KeyFrames.Add(new SplineDoubleKeyFrame
            {
                KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(durationMs)),
                Value = to,
                KeySpline = new KeySpline
                {
                    ControlPoint1 = opening ? new(0.16, 1.0) : new(0.40, 0.0),
                    ControlPoint2 = opening ? new(0.30, 1.0) : new(0.20, 1.0)
                }
            });
            Storyboard.SetTarget(anim, target);
            Storyboard.SetTargetProperty(anim, property);
            storyboard.Children.Add(anim);
        }
    }
    private void CompleteAnimation(bool opening, int generation, int pageGeneration)
    {
        if (generation != _animationGeneration) return;
        _activeStoryboard?.Stop();
        _activeStoryboard = null;
        if (opening)
        {
            DrawerTranslation.X = 0;
            PaneTranslation.X = 0;
            OverlayRoot.Opacity = 1;
            Backdrop.Opacity = 1;
            // 内容可能还没填：动画路径下第二段早已跑完，直接给焦点；
            // 减少动画路径下 Animate 是同步走到这里的，必须把填充和焦点一起
            // 交给队列，否则「先可见再填内容」就退化回在 Open() 里同步填充。
            if (_openContentGeneration == generation)
            {
                FocusSelectedCategory(pageGeneration);
                return;
            }
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Normal, () =>
            {
                if (generation != _animationGeneration || !_isOpen || _isClosing)
                    return;
                ApplyOpenContent(generation);
                FocusSelectedCategory(pageGeneration);
            });
            return;
        }
        // 收尾：实色遮罩归零。不摘画刷：AcrylicBrush 摘掉再挂回来，重开瞬间要重新生成合成层，正是那一下闪的来处。
        // 毛玻璃的两层（左侧抽屉 / 二级页底板）在这里只是被折叠，全程没有参与过 alpha 动画。
        PaneTranslation.X = 0;
        DetailHost.Visibility = Visibility.Collapsed;
        DetailPane.Visibility = Visibility.Collapsed;
        AiIntegrationControl.Visibility = Visibility.Collapsed;
        DrawerTranslation.X = -PaneWidth;
        Backdrop.Opacity = 0;
        OverlayRoot.Opacity = 1;
        Visibility = Visibility.Collapsed;
        LogBackdropState("返回主界面收尾（折叠）", opening: false, generation);
        _isOpen = false;
        _isClosing = false;
        var completion = _pendingDismissal;
        _pendingDismissal = null;
        try
        {
            _dismissed.Publish(EventArgs.Empty);
            if (Dismissed is { } external)
            {
                foreach (EventHandler subscriber in external.GetInvocationList())
                {
                    try { subscriber(this, EventArgs.Empty); }
                    catch (Exception error)
                    {
                        try { LauncherLog.Write("settings", $"Dismissed failed ({error.GetType().Name})"); }
                        catch (Exception) { }
                    }
                }
            }
            if (generation == _animationGeneration && !_isOpen &&
                _returnFocus is { IsLoaded: true, IsTabStop: true, IsEnabled: true, Visibility: Visibility.Visible })
                _returnFocus.Focus(FocusState.Programmatic);
        }
        finally
        {
            completion?.TrySetResult(generation == _animationGeneration && !_isOpen);
        }
    }

    /// <summary>
    /// 返回主界面时背景会不会闪，取决于「谁在做 alpha 动画」。这行日志就是那份证据：
    /// 遮罩是不是实色、它现在的不透明度、两个毛玻璃层的 opacity 有没有被动画碰过。
    /// </summary>
    private void LogBackdropState(string stage, bool opening, int generation) =>
        LauncherLog.Write("backdrop",
            $"settings {stage}: opening={opening} gen={generation} " +
            $"overlayOpacity={OverlayRoot.Opacity:0.###} scrimOpacity={Backdrop.Opacity:0.###} " +
            $"scrimBrush={LauncherPaneDiagnostics.DescribeBrush(Backdrop.Background)} " +
            $"paneBrush={LauncherPaneDiagnostics.DescribeBrush(NavigationSurface.Background)} paneOpacity={PaneSurface.Opacity:0.###} " +
            $"detailBrush={LauncherPaneDiagnostics.DescribeBrush(DetailPane.Background)} detailOpacity={DetailPane.Opacity:0.###} " +
            $"detailVisibility={DetailPane.Visibility}");

    /// <summary>
    /// 收尾时实色遮罩的画刷被摘掉了（不留半透明残值），重新打开要把它装回遮罩层。
    /// 画刷本身的颜色由 <see cref="ApplyMotionEffects"/> 按材质的等效实色算好，这里不重算。
    /// </summary>
    private void RestoreBackdropBrush()
    {
        if (Backdrop.Background is null)
            ApplyMotionEffects(_appearance.MotionEffects, _highContrast);
    }
    private double PaneWidth => IsSettingsDetail
        ? SettingsOverviewLayout.CategoryStrip(HasDetailCategories ? _detailCategoryPreset : null, ActualWidth).Width
        : PaneSurface.Width > 0 ? PaneSurface.Width : NavigationPaneWidth;
    private double DetailWidth => DetailPane.Width > 0 ? DetailPane.Width : 680;
    private const double NavigationPaneWidth = 226;

    /// <summary>
    /// 详情页宽度上限。超过这个宽度就"紧挨一级栏右侧显示"，右边留窗口底色 ——
    /// 卡片拉得太宽，一行文字会跑到很难扫读的长度。
    /// </summary>
    private const double MaxDetailPaneWidth = 1280;
}
