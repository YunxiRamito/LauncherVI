using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using LauncherVI.Engine;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.Foundation;
using Windows.UI.ViewManagement;
using VirtualKey = Windows.System.VirtualKey;

namespace LauncherVI;

public sealed partial class MainWindow : Window
{
    private readonly List<Control> _spatialControls = new();

    /// <summary>
    /// 方向键导航用的控件中心缓存。`TransformToVisual` 是布局相关操作，
    /// 每次按键对「源 + 每个候选项」各算一遍的话，快速连按就是几百次变换 → 界面卡。
    /// 布局变了就整体作废（下面 LayoutUpdated / SizeChanged 里置 false）。
    /// </summary>
    private readonly Dictionary<Control, Point> _spatialCenters = new();
    private bool _spatialCentersValid;
    private readonly LauncherFocusFrost _mainFocusFrost = new();
    // 语言 = 设置里的覆盖（空串跟随系统）交给 LauncherText 解析；它按系统区域收敛到四张词表之一。
    private readonly LauncherText _text;
    private readonly DispatcherQueueTimer _greetingTimer;
    private readonly DispatcherQueueTimer _onlineStatusTimer;
    private bool _greetingTimerEnabled;
    private bool _timersLowPower;
    private DateTimeOffset _lastGreetingTickUtc = DateTimeOffset.MinValue;
    // 令牌到期前静默续期：五分钟看一次剩余时间，剩下不到一小时就在后台换新的。
    private readonly DispatcherQueueTimer _accountTimer;
    private LauncherConfiguration _configuration = LauncherConfiguration.BuiltIn();
    private LauncherAccount? _account => _identity.Profile;
    private ImageSource? _accountAvatar;
    private string? _accountStatus;
    private bool _reduceMotion = !new UISettings().AnimationsEnabled;
    private bool _compactLayout;
    private bool _shortHomeStack;
    private bool _closed;
    private bool _themePlaybackHidesCaption;
    private int _themePlaybackRestoreVersion;
    private bool _customTitleBarRegistered;
    private bool _holdNativeCaption = true;
    private bool _titleBarUpdateDeferredWhileMinimized;

    private readonly LauncherRepositoryPickerPanel RepositoryPickerPanel;

    private readonly ModuleManager _modules = new(fault =>
        LauncherLog.Write("modules", $"{fault.Operation} failed ({fault.ExceptionType}, {fault.Module?.ToString() ?? "Core"})"));

    private readonly UpdateStaging _staging;
    private readonly Func<string> _dataDirectory;
    private readonly Func<string> _reportHistoryPath;
    private readonly WelcomeThemeSource _welcomeSource;
    private readonly Action _syncDisplayVersion;
    private readonly PresenceRefresh _presence;
    private readonly WidgetPreferences _widgetPreferences;
    private readonly DashboardSource _cards;
    private readonly ProtocolListener _listener;
    private readonly Func<WindowNetwork, CancellationToken, Task<LauncherNotices>> _fetchNotices;
    private readonly Func<LauncherRepositoryRegistration, CancellationToken, Action<string>, Task<UpdateCheckResult>> _checkPorts;
    private readonly Func<LauncherCloseAction> _readCloseAction;
    private readonly Action<LauncherCloseAction> _saveCloseAction;
    private readonly WindowSettings _settingsSession;
    private readonly GameDirectoryAccess _gamePaths;
    private readonly RepositoryAccess _repositories;
    private readonly LauncherPortOperation _portOperation;
    private readonly LauncherUpdateCoordinator _updateCoordinator;
    private readonly LauncherJobManager _jobs;

    private readonly LaunchRecovery _recovery;
    private readonly GamePreflight _gamePreflight;
    private readonly ShaderPreflight _shaderPreflight;
    private readonly LaunchSettingsWrites _launchWrites;
    private readonly UpdateSettingsWrites _updateWrites;

    private readonly ModStatusQuery _modStatus;
    private readonly OperationReports _operationReports;
    private readonly UpdateStartup _updateStartup;
    private readonly CrashDumpMaintenance _dumpMaintenance;

    private readonly Func<LauncherWindowBounds?> _loadBounds;
    private readonly Func<LauncherWindowBounds, bool> _saveBounds;

    internal MainWindow(WindowSettings settings, PresenceRefresh presence, RepositoryConfigurationRefresh refreshConfiguration,
        Func<ModuleLifetime, WidgetPreferences> widgetPreferences, DashboardSource cards, ProtocolListener listener,
        Func<WindowNetwork, CancellationToken, Task<LauncherNotices>> fetchNotices,
        Func<LauncherRepositoryRegistration, CancellationToken, Action<string>, Task<UpdateCheckResult>> checkPorts,
        Func<CancellationToken, RepositoryIcons> createIcons,
        Func<LauncherCloseAction> readCloseAction, Action<LauncherCloseAction> saveCloseAction,
        Func<bool> showAiButton, Action syncDisplayVersion, Func<ModuleLifetime, UpdateStartup> createStartup, Func<string> dataDirectory,
        Func<string> reportHistoryPath, WelcomeThemeSource welcomeSource, SkinEditorSession layouts, Updates.NoticeHistory history,
        Func<LauncherWindowBounds?> loadBounds, Func<LauncherWindowBounds, bool> saveBounds, ManagedSettings managed, LaunchRecovery recovery, CrashDumpMaintenance dumpMaintenance,
        Func<ModuleLifetime, Action, ModStatusQuery> createModStatus,
        LaunchSettingsWrites launchWrites, UpdateSettingsWrites updateWrites, ScoutSettingsWrites scoutWrites,
        GameDirectoryAccess gamePaths, RepositoryAccess repositories,
        LauncherPortOperation portOperation, LauncherUpdateCoordinator updateCoordinator, LauncherJobManager jobs, SemaphoreSlim dialogs,
        PreferenceAccess preferences, PersonalCenter personalCenter, SignInFlow signIn, OnlineRecheck recheck, WindowNetwork network,
        Func<System.Net.Http.HttpClient> reportClient, WindowAccount identity)
    {
        _updateStartup = createStartup(_modules.Update);
        _operationReports = new(_modules.Core, settings.Read, repositories.Read, reportClient);
        _dataDirectory = dataDirectory;
        _reportHistoryPath = reportHistoryPath;
        _welcomeSource = welcomeSource;
        _estimate = new(_modules.Account);
        _syncDisplayVersion = syncDisplayVersion;
        _widgetPreferences = widgetPreferences(_modules.Widgets);
        _cards = cards;
        _listener = listener;
        _showPermissionWarning = ReadPermissionWarning();
        _fetchNotices = fetchNotices;
        _checkPorts = checkPorts;
        _readCloseAction = readCloseAction;
        _saveCloseAction = saveCloseAction;
        _settingsSession = settings;
        _skinLayoutStore = layouts;
        _noticeHistory = history;
        _loadBounds = loadBounds;
        _saveBounds = saveBounds;
        _summary = new(_modules.Account, ScoutDatabase.LoadAsync, () => _closed, UpdateDatabaseStatus, ShowSummary);
        _servers = new(_modules.Connection, () => !_hiddenInTray && !_hostWindowState.IsMinimized,
            UpdateDatabaseStatus, UpdateServerCards, ScoutServers.LoadAsync, ScoutServerMetrics.LoadAsync);
        _dumpMaintenance = dumpMaintenance;
        _modStatus = createModStatus(_modules.Mod, QueueModBridgeChanged);
        _preferences = new(preferences);
        _personalCenter = personalCenter;
        _signIn = signIn;
        _recheck = recheck;
        _network = network;
        _presence = presence;
        _configurationRefresh = refreshConfiguration;
        _deferredExit = new(settings.Game);
        _infoWindowClient = new(() => settings.Current.Notifications, key => _pluginHost?.NotificationCatalog.DefaultFor(key) == true);
        _updateWrites = updateWrites;
        _scout = new(_modules.Account, scoutWrites, identity, () => settings.Current.Telemetry,
            () => _account?.Uid ?? 0, () => _closed, value => PreferencesPane.SetStarScoutConsent(value),
            () => { RefreshAccountPreferences(force: true); UpdateAccountDisplay(); },
            ScoutSyncSaveFailed, AskScoutRetryAsync);
        _recovery = recovery;
        _icons = createIcons(_modules.Repository.Token);
        _identity = identity;
        _renewal = identity.Renewal(() => _account,
            () => _closed || _network.AccountsDisabled || _network.ManualOffline,
            () => _network.NetworkToken, PublishRenewal, _modules.Account.Token);
        _captureCloud = () => LauncherCloudSaveClient.Capture(preferences, _renewal.ForRequestAsync);
        _launchWrites = launchWrites;
        _extraChoices = new(launchWrites.EditExtras);
        _staging = new(settings.Read);
        _text = new(CultureInfo.CurrentUICulture, _settingsSession.Current.Ui.Language);
        _gamePaths = gamePaths;
        _repositories = repositories;
        _gamePreflight = new(settings.Read, gamePaths.GameExePath, gamePaths.SelectGameDirectory, _text.Get);
        _shaderPreflight = new(VersionFor, launchWrites.MarkPipelineWarmed);
        _portOperation = portOperation;
        _cloud = new(settings, new(portOperation, settings.Read), _modules.Save, _captureCloud, CloudLoginAsync,
            AskCloudSavesAsync, ConfirmCloudSaveAsync,
            (id, key) => ShowLauncherNotice(id, _text.Get("savesCloudTitle"), _text.Get(key)),
            () => PreferencesPane.RefreshCloudSaveAccess());
        _updateCoordinator = updateCoordinator;
        _jobs = jobs;
        LauncherCrashContext.StartWindow();
        Task<ThemeInventory>? initialThemeScan = null;
        try
        {
            _modules.Theme.Start("themes.scan", () => initialThemeScan = BeginThemeScan());
            InitializeComponent();
            Root.Resources[LauncherCornerStyle.StateKey] = new WindowChromeState(dialogs);
            RegisterShutdown();
            BindAccountConsumers();
            _repositoryChanged.Subscribe(_modules.Mod, "mod.bridge", _ => _pluginHost?.NotifyModBridgeChanged());
            _repositoryChanged.Subscribe(_modules.Plugin, "repository.changed",
                repo => _pluginHost?.Events.RaiseRepositoryChanged(repo, repo));
            LoopingMotion.Register(Root, _hostWindowState);
            ConsolePane.AttachServices(jobs, () => _settingsSession.Current.GameDir);
            AiChatDrawer.AttachServices(settings, managed, jobs, portOperation, repositories, gamePaths,
                () => Volatile.Read(ref _portWatchClient)?.Current, _renewal.ForRequestAsync, () => preferences.Session().Login);
            PreferencesPane.NotificationClient = _infoWindowClient;
            PreferencesPane.BindPanes(settings, gamePaths, repositories, portOperation, updateCoordinator, jobs,
                _renewal.ForRequestAsync, _operationReports, new(_modules.Mod, _modules.Plugin, _modules.Update, _modules.Workshop, _modules.Widgets), launchWrites.EditExtras, BindCloudSaves);
            ParamsFlyout.AttachServices(repositories, settings);
            _infoWindowClient.Attach(DispatcherQueue, _text, NoticeStyle, () => _account?.Uid ?? 0);
            Root.GotFocus += (_, e) => LauncherCrashContext.Record(LauncherCrashContext.Action.Focus, e.OriginalSource?.GetType().Name);
            Root.AddHandler(UIElement.TappedEvent, new TappedEventHandler((_, e) =>
                LauncherCrashContext.Record(LauncherCrashContext.Action.Tap, e.OriginalSource?.GetType().Name)), true);
            Activated += (_, e) => LauncherCrashContext.Record(e.WindowActivationState == WindowActivationState.Deactivated
                ? LauncherCrashContext.Action.Deactivated : LauncherCrashContext.Action.Activated);
            SmoothVisualEdges(Root);
            Title = $"Launcher VI · v{LauncherBuildInfo.DisplayVersion}";
            VersionBadgeText.Text = "v" + LauncherBuildInfo.DisplayVersion;
            _modules.Update.Start("InitializeTitleUpdates", () => InitializeTitleUpdates());
            // Load this optional XBF outside MainWindow's XAML factory. A failed child
            // must not invalidate the entire shell or hide the underlying exception.
            RepositoryPickerPanel = LauncherRepositoryPickerPanel.CreateForShell(_updateStartup.Probing,
                repositories.Publish, _icons, _modules.Repository.Token);
            _modules.Repository.OnClose("repository.picker", RepositoryPickerPanel.Shutdown);
            _multiplayer = new(_modules.GameLaunch, network, () => MultiplayerIdentity.Capture(identity, preferences),
                new(settings, repositories, portOperation, updateCoordinator, network,
                    () => new(SelectedRepository, RepositoryPickerPanel.SelectedVersion), () => jobs.Active().Count > 0),
                new(() => MpBusy, () => _text.Language, SyncLobbyArtwork, PaintMultiplayer, MpError,
                    () => PlayThemeSound("select"), SignInMultiplayerAsync, ShowMultiplayerStatusAsync,
                    AskMultiplayerAnswersAsync, TrustMultiplayerAsync, PickMultiplayerSourceAsync, LaunchMultiplayerAsync));
            RepositoryPickerPanel.Name = nameof(RepositoryPickerPanel);
            Canvas.SetZIndex(RepositoryPickerPanel, Canvas.GetZIndex(SavePickerPanel));
            ScaledContent.Children.Insert(ScaledContent.Children.IndexOf(SavePickerPanel), RepositoryPickerPanel);
            SavePickerPanel.ShareAppearance(RepositoryPickerPanel);
            ServerPickerPanel.ShareAppearance(RepositoryPickerPanel);
            ConfigureNativeTitleBar();
            ConfigureSpatialNavigation();
            _modules.Connection.Start("InitializeOnlineStatusUi", () => InitializeOnlineStatusUi());
            _onlineStatusTimer = DispatcherQueue.CreateTimer();
            _onlineStatusTimer.Interval = TimeSpan.FromSeconds(5);
            void OnlineTick(DispatcherQueueTimer sender, object args) => _modules.Connection.TryRun("online.tick", () =>
            {
                _network.Tick();
                RequestOnlineRefresh(false);
#if MODULE_FAULT_TESTS
                LauncherLog.Write("modules", "online.tick received");
#endif
            });
            _onlineStatusTimer.Tick += OnlineTick;
            _modules.Connection.OnClose("online.unsubscribe", () => _onlineStatusTimer.Tick -= OnlineTick);
            _modules.Connection.Start("onlineStatusTimer", _onlineStatusTimer.Start);
            InitializeLabels();
            RepositoryPicker.AttachPanel(RepositoryPickerPanel);
            RepositoryPicker.OpenRequested += (_, _) => OpenCatalogFromPicker();
            // 面板里的进入/返回走主题音效，和键盘导航保持一致。
            RepositoryPickerPanel.SoundRequested += (_, id) => PlayThemeSound(id);
            // 日志页与画面参数浮层的 Esc / 返回 / 关闭 / 点背板：同一个入口，同一声音。
            ConsolePane.SoundRequested += (_, id) => PlayThemeSound(id);
            ConsolePane.AskAiRequested += (_, _) =>
            {
                ConsolePane.Dismiss();
                var ctx = new Ai.AiErrorContext(
                    Title: "运行日志异常排查",
                    Summary: "请分析当前运行日志中最近的警告或报错并给出修复建议。",
                    Stage: "console_log",
                    RepoId: SelectedRepository);
                _ = _modules.AI.RunAsync("ai.error-context", () => AiChatDrawer.OpenWithErrorContextAsync(ctx, MoreButton, _reduceMotion));
            };
            ParamsFlyout.SoundRequested += (_, id) => PlayThemeSound(id);
            AiChatDrawer.SoundRequested += (_, id) => PlayThemeSound(id);
            AiChatDrawer.BindProtocolDispatch(HandleProtocolRequest);
            AiChatDrawer.DeepSettingsPane = PreferencesPane;
            AiChatDrawer.BindLauncherContext(CaptureAiLauncherContext);
            AiChatDrawer.BindLiveState(ReadAiUiState);
            AiChatDrawer.CheckUpdateRequested = () => CheckForUpdatesAsync(interactive: true);
            AiChatDrawer.RefreshRepositoriesRequested = () => RefreshCloudArchiveAsync(force: true);
            AiChatDrawer.ConfirmShaderCleanup = ConfirmAiShaderCleanupAsync;
            AiChatDrawer.ManageOldShaderCache = ManageAiOldShaderCacheAsync;
            AiChatDrawer.ListInstallableExtras = ListAiInstallableExtras;
            AiChatDrawer.ConfirmExtraInstall = ConfirmAiExtraInstallAsync;
            AiChatDrawer.BackgroundReplyReady += (_, preview) =>
            {
                if (!_closed) ShowLauncherNotice(LauncherInfoWindowClient.AiReplyId, _text.Get("aiResponseAvailable"), preview);
            };
            AiChatDrawer.ConversationReset += (_, _) => _infoWindowClient.ClearAiReply();
            AiChatDrawer.Opened += (_, _) =>
            {
                _infoWindowClient.ClearAiReply();
                SetMainInteractive(false);
            };
            AiChatDrawer.BusyChanged += (_, _) => UpdateAiEntrySweep();
            AiTitleButton.Loaded += (_, _) => UpdateAiEntrySweep();
            AiChatDrawer.OpenAiSettingsRequested += (_, _) =>
                OpenSettingsCategory(PreferencesPane.SelectAiIntegrationCategory, AiTitleButton, initialCategory: "aiIntegration");
            AiChatDrawer.OpenAccountSettingsRequested += (_, _) => OpenAccountSettings(AiTitleButton);
            _modules.AI.TryRun("ai.quickButton", () => ApplyAiQuickButtonVisibility(showAiButton()));
            var uiQueue = DispatcherQueue;
            void OnAiSettingsChanged(object? sender, Ai.LauncherAiSettings settings)
            {
                bool visible = settings.ShowHomeQuickButton;
                uiQueue.TryEnqueue(() =>
                {
                    if (!_closed)
                        ApplyAiQuickButtonVisibility(visible);
                });
            }
            _modules.AI.OnClose("ai.settings", () => Ai.LauncherAiSettingsStore.SettingsChanged -= OnAiSettingsChanged);
            Ai.LauncherAiSettingsStore.SettingsChanged += OnAiSettingsChanged;
            // 目录刷新后记住的版本可能已经不存在，面板会清掉它；这里跟着把按钮与副标题重算一遍。
            RepositoryPickerPanel.SelectionAdjusted += (_, _) => RefreshSelectionAfterCatalog();
            // The selected version can stay in the catalog while its launch requirements change.
            RepositoryPickerPanel.LaunchRequirementsChanged += (_, _) =>
            {
                if (!_closed) UpdateLaunchAvailability();
            };
            RepositoryPickerPanel.LauncherUpdateRequested += (_, _) =>
                OpenSettingsCategory(PreferencesPane.SelectUpdatesCategory, initialCategory: "updates");
            RepositoryPickerPanel.CustomRepositoryRequested += (_, _) =>
                _ = _modules.Repository.RunAsync("repository.configure", ConfigureCustomRepositoryAsync);
            RepositoryPickerPanel.RetiredVersionUninstallRequested += (repo, version) =>
                _ = _modules.Repository.RunAsync("repository.uninstall", () =>
                    PreferencesPane.RequestRetiredVersionUninstallAsync(repo, version,
                        message => ShowLauncherNotice("repository.uninstall", _text.Get("repoManageConfirmVersionTitle"), message)));
            RepositoryPicker.SelectionChanged += RepositoryPicker_SelectionChanged;
            // 面板与按钮的过渡都尊重系统“减少动画”设置。
            RepositoryPicker.ReduceMotion = _reduceMotion;
            RepositoryPickerPanel.ReduceMotion = _reduceMotion;
            _modules.Account.Start("InitializeAvatarMenu", () => InitializeAvatarMenu());
            ShowGreetingPresence(null, loading: true);
            _modules.Theme.Start("appearance", InitializeAppearance);
            if (initialThemeScan is { } scan)
            {
                if (!_modules.Theme.Start("themes", () => InitializeThemeSystem(scan)))
                    _ = _modules.Theme.ObserveAsync("themes.scan", scan);
                initialThemeScan = null;
            }
            ApplyConfiguration(_configuration, deferPanelLoad: true);
            // 官网背景图在 Root_Loaded 之后再应用：窗口构造期间解码并赋值位图会和首次
            // 布局竞争，正是启动时 stowed exception（0xC000027B）的来源之一。
            UpdateAccountDisplay();
            _modules.Account.Start("telemetry", InitializeTelemetryUi);
            PreferencesPane.AccountActionRequested += AccountActionRequested;
            _modules.Account.OnClose("settings.AccountActionRequested", () => PreferencesPane.AccountActionRequested -= AccountActionRequested);
            PreferencesPane.AccountPreferencesLoadRequested += AccountPreferencesLoadRequested;
            _modules.Account.OnClose("settings.AccountPreferencesLoadRequested", () => PreferencesPane.AccountPreferencesLoadRequested -= AccountPreferencesLoadRequested);
            PreferencesPane.AccountPreferencesSaveRequested += AccountPreferencesSaveRequested;
            _modules.Account.OnClose("settings.AccountPreferencesSaveRequested", () => PreferencesPane.AccountPreferencesSaveRequested -= AccountPreferencesSaveRequested);
            PreferencesPane.AuthorizationPageRequested += AuthorizationPageRequested;
            _modules.Account.OnClose("settings.AuthorizationPageRequested", () => PreferencesPane.AuthorizationPageRequested -= AuthorizationPageRequested);
            PreferencesPane.UpdateCheckRequested += UpdateCheckRequested;
            _modules.Update.OnClose("settings.UpdateCheckRequested", () => PreferencesPane.UpdateCheckRequested -= UpdateCheckRequested);
            PreferencesPane.UpdateInstallRequested += UpdateInstallRequested;
            _modules.Update.OnClose("settings.UpdateInstallRequested", () => PreferencesPane.UpdateInstallRequested -= UpdateInstallRequested);
            var preferencesBinding = new UpdatePreferences(_modules.Update, _updateWrites, _startupUpdate,
                _updateOperation, _backgroundDownload, () => GameOrLaunchActive, _updateNotesRequest.Stop,
                _preparingUpdate.Invalidate, ResumeSilentUpdate, () => _lastUpdateSnapshot,
                () => _availableUpdate?.Version, PublishUpdateState, () => UpdatePreferenceSaved(false));
            PreferencesPane.UpdateSourcePreferenceChanged += preferencesBinding.SourceChanged;
            PreferencesPane.UpdateModeChanged += preferencesBinding.ModeChanged;
            _modules.Update.OnClose("update.preferences", () =>
            {
                PreferencesPane.UpdateSourcePreferenceChanged -= preferencesBinding.SourceChanged;
                PreferencesPane.UpdateModeChanged -= preferencesBinding.ModeChanged;
            });
            // 设置 → 通用 → 语言：文案是各处现取 LauncherText 得来的，这里统一负责换词表与重刷。
            PreferencesPane.LanguageChangeRequested += LanguageChangeRequested;
            _modules.Core.OnClose("language.unbind", () => PreferencesPane.LanguageChangeRequested -= LanguageChangeRequested);
            // 设置页「仓库」卸载 / 切换版本之后：先把首页面板的选择对齐到设置里真正的状态，
            // 再走同一套重算（RefreshRepositoryList → UpdateLaunchAvailability），
            // 卸载掉的仓库于是回到「一键部署」，切换过的版本不会再显示「切换版本」。
            PreferencesPane.RepositoryStateChanged.Subscribe(_modules.Repository, "settings.installed", _ =>
            {
                if (RepositoryPicker.IsOpen)
                {
                    // 在版本页直接卸载时保留当前层级、筛选和已展开的更新日志。
                    RefreshRepositoryList(deferPanelLoad: true, useSavedSelection: true);
                    RepositoryPickerPanel.RefreshInstalledVersions();
                }
                else
                {
                    RefreshRepositoryList(deferPanelLoad: true, useSavedSelection: true);
                }
            });
            EventHandler onRepositoryPickerRequested = (_, _) => _ = _modules.Repository.RunAsync("OpenRepositoryPickerFor", () => OpenRepositoryPickerForAsync(null));
            PreferencesPane.RepositoryPickerRequested += onRepositoryPickerRequested;
            _modules.Repository.OnClose("settings.RepositoryPickerRequested", () => PreferencesPane.RepositoryPickerRequested -= onRepositoryPickerRequested);
            Action<string?> onWorkshopRepositoryPickerRequested = repo => _ = _modules.Repository.RunAsync("OpenRepositoryPickerFor", () => OpenRepositoryPickerForAsync(repo));
            PreferencesPane.WorkshopRepositoryPickerRequested += onWorkshopRepositoryPickerRequested;
            _modules.Repository.OnClose("settings.WorkshopRepositoryPickerRequested", () => PreferencesPane.WorkshopRepositoryPickerRequested -= onWorkshopRepositoryPickerRequested);
            _modules.Workshop.Start("workshop.progress", InitializeWorkshopProgress);
            Root.PreviewKeyDown += SettingsPane_GlobalPreviewKeyDown;
            Root.PreviewKeyDown += RepositoryPanel_GlobalPreviewKeyDown;
            PreferencesPane.Opened.Subscribe(_modules.Core, "settings.focus", _ =>
            {
                SetMainInteractive(false);
                UpdateFocusTargets();
            });
            // 每次打开设置面板都重读一份账号弹幕偏好：弹幕插件里的 🎨 面板可能刚改过颜色 / 标签，
            // 两边改的是同一份数据，这里不能拿上次那份糊弄玩家。
            PreferencesPane.Opened.Subscribe(_modules.Account, "settings.preferences", _ => RefreshAccountPreferences(force: true));
            var closed = PreferencesPane.ClosedNotifications;
            closed.Subscribe(_modules.Connection, "settings.stop-probe", _ => PreferencesPane.CancelPendingConnectionProbe());
            closed.Subscribe(_modules.Core, "settings.restore", _ =>
            {
                RefreshMainInteractive();
                UpdateFocusTargets();
            });
            closed.Subscribe(_modules.Repository, "settings.selection", _ => RenderRepositorySelection());
            closed.Subscribe(_modules.GameLaunch, "settings.launch-hint", _ => UpdateLaunchHint());
            closed.Subscribe(_modules.GameLaunch, "settings.availability", _ => UpdateLaunchAvailability());
            closed.Subscribe(_modules.GameLaunch, "settings.shaders", _ => ScheduleAutoPruneShaders("settings"));
            closed.Subscribe(_modules.GameLaunch, "settings.dumps", _ => ScheduleAutoCleanCrashDumps("settings"));
            // 运行日志二级界面关闭后恢复主界面交互，与设置面板同一套语义。
            void OnOverlayDismissed(object? sender, EventArgs args)
            {
                if (_closed) return;
                RefreshMainInteractive();
                UpdateFocusTargets();
            }
            ConsolePane.Dismissed += OnOverlayDismissed;
            Root.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(ConsolePane.OnShellPointerPressed), true);
            ParamsFlyout.Dismissed += OnOverlayDismissed;
            AiChatDrawer.Dismissed += OnOverlayDismissed;
            RepositoryPickerPanel.Dismissed += OnOverlayDismissed;
            if (MultiplayerPageEnabled)
            {
                void OnServerDismissed(object? sender, EventArgs args)
                {
                    if (_closed) return;
                    OnOverlayDismissed(sender, args);
                    if (MpVisible && !MainInteractionBlocked && E5Server.IsEnabled) E5Server.Focus(FocusState.Programmatic);
                }
                ServerPickerPanel.Dismissed += OnServerDismissed;
                long visibility = ServerPickerPanel.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, (_, _) =>
                {
                    if (ServerPickerPanel.IsOpen) SetMainInteractive(false);
                });
                _modules.GameLaunch.OnClose("lobby.picker", () =>
                {
                    ServerPickerPanel.Dismissed -= OnServerDismissed;
                    ServerPickerPanel.UnregisterPropertyChangedCallback(UIElement.VisibilityProperty, visibility);
                });
            }
            void OnSaveDismissed(object? sender, EventArgs args)
            {
                if (_closed) return;
                OnOverlayDismissed(sender, args);
                if (!MainInteractionBlocked && SavePickerButton.IsEnabled) SavePickerButton.Focus(FocusState.Programmatic);
            }
            void OnSaveSound(object? sender, string id) => _modules.Theme.TryRun("save.sound", () => PlayThemeSound(id));
            void ManageSaves()
            {
                if (_closed || MainInteractionBlocked) return;
                _modules.Theme.TryRun("save.sound", () => PlayThemeSound("selected"));
                OpenSettingsCategory(PreferencesPane.SelectSavesCategory, SavePickerButton, "savesSection");
            }
            _modules.Save.OnClose("save.picker", () =>
            {
                SavePickerPanel.Dismissed -= OnSaveDismissed;
                SavePickerPanel.SoundRequested -= OnSaveSound;
                SavePickerPanel.CloudRequested -= TogglePickerCloud;
                SavePickerPanel.ManageRequested -= ManageSaves;
            });
            SavePickerPanel.Dismissed += OnSaveDismissed;
            SavePickerPanel.SoundRequested += OnSaveSound;
            SavePickerPanel.CloudRequested += TogglePickerCloud;
            SavePickerPanel.ManageRequested += ManageSaves;
            RepositoryPickerPanel.Dismissed += (_, _) => ApplyPendingRepositoryRefresh();
            ParamsFlyout.ParamsChanged += (_, _) => UpdateLaunchHint();
            ParamsFlyout.WorkshopRequested += publish =>
            {
                if (_closed || _launchLoadingScreenOpen) return;
                OpenSettingsCategory(() => PreferencesPane.OpenPresetWorkshop(publish), ParamsButton, "workshopSection");
            };
            ParamsFlyout.FullSettingsRequested += pageId =>
            {
                if (_closed || _launchLoadingScreenOpen) return;
                PreferencesPane.PrepareLaunchProfilePage(pageId);
                OpenSettingsCategory(PreferencesPane.SelectLaunchParamsCategory, ParamsButton, "launchParams");
            };
            Action<string> onQuickSettingsRequested = pageId => _ = _modules.GameLaunch.RunAsync("settings.quick", async () =>
            {
                if (!PreferencesPane.IsOpenAndActive || !await PreferencesPane.DismissAsync()
                    || _closed || _launchLoadingScreenOpen || MainOverlayOpen) return;
                PlayThemeSound("selected");
                OpenQuickParams(pageId);
            });
            PreferencesPane.QuickSettingsRequested += onQuickSettingsRequested;
            _modules.GameLaunch.OnClose("settings.QuickSettingsRequested", () => PreferencesPane.QuickSettingsRequested -= onQuickSettingsRequested);
            _greetingTimer = DispatcherQueue.CreateTimer();
            _greetingTimer.Interval = TimeSpan.FromSeconds(30);
            _greetingTimer.Tick += (_, _) =>
            {
                // Limited and offline modes retry every 60 seconds, independent of the greeting.
                if (_network.Current.Mode != OnlineMode.Normal) return;
                _lastGreetingTickUtc = DateTimeOffset.UtcNow;
                _ = _modules.Account.RunAsync("RefreshGreetingPresence", () => RefreshGreetingPresenceAsync());
                // 同一拍顺便把账号弹幕偏好拉齐（默认 ≥120 秒才真发请求，设置页开着时是 10 秒）：
                // 插件里改了颜色 / 标签，启动器这边的账号色块与昵称徽章不用等到下次登录才跟上。
                RefreshAccountPreferences(force: false);
            };
            _accountTimer = DispatcherQueue.CreateTimer();
            _accountTimer.Interval = TimeSpan.FromMinutes(5);
            _accountTimer.Tick += (_, _) => AccountRenewalTick();
            _modules.Account.Start("accountTimer", _accountTimer.Start);
            ApplyWindowRatio();
            Root.Loaded += Root_Loaded;
            _modules.Core.Start("StartActivationListener", () => StartActivationListener());
            ContentViewport.SizeChanged += (_, args) => ResizeScaledContent(args.NewSize.Width, args.NewSize.Height);
            ParamsFlyout.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, (_, _) => SyncHomePanelShade());
            ConsolePane.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, (_, _) => SyncHomePanelShade());
            RepositoryPickerPanel.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, PickerVisibilityChanged);
            long saveVisibility = SavePickerPanel.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, PickerVisibilityChanged);
            _modules.Save.OnClose("save.visibility", () => SavePickerPanel.UnregisterPropertyChangedCallback(UIElement.VisibilityProperty, saveVisibility));
            void PickerVisibilityChanged(DependencyObject sender, DependencyProperty property)
            {
                SyncHomePanelShade();
                bool open = RepositoryPickerPanel.Visibility == Visibility.Visible || SavePickerPanel.IsOpen;
                // 面板打开时底层触发卡片完全被盖住；隐藏之以避免焦点霜化 1.03x 放大时从浮窗右下角露边。
                RepositoryStatusRow.Opacity = open ? 0 : 1;
                RepositoryStatusRow.IsHitTestVisible = !open;
                if (open)
                {
                    SetMainInteractive(false);
                    SyncRepositoryPickerAnchor();
                }
            }
            ControlPanel.Loaded += (_, _) =>
            {
                UpdateFocusTargets();
                SyncRepositoryPickerAnchor();
            };
            ControlPanel.SizeChanged += (_, _) =>
            {
                UpdateFocusTargets();
                SyncRepositoryPickerAnchor();
            };
        }
        catch
        {
            _closed = true;
            if (initialThemeScan is not null) _ = _modules.Theme.ObserveAsync("themes.scan", initialThemeScan);
            _modules.Dispose();
            throw;
        }
    }

    private void RegisterShutdown()
    {
        _modules.Core.OnClose("window", () => LauncherCrashContext.Record(LauncherCrashContext.Action.Closed));
        _modules.GameLaunch.OnClose("launch.progress", StopLaunchProgressAnimation);
        _modules.Connection.OnClose("online.timer", () => _onlineStatusTimer?.Stop());
        _modules.Connection.OnClose("online.ui", DisposeOnlineStatusUi);
        _modules.Core.OnClose("settings", PreferencesPane.CancelPendingDismissal);
        // Detach from running games. Closing the window must never terminate the game.
        _modules.Plugin.OnClose("plugins", EndPluginSessionIfOpen);
        _modules.Core.OnClose("lifetime.cancel", _modules.RequestStop);
        _modules.GameLaunch.OnClose("launch.cancel", _preparation.Cancel);
        _modules.Connection.OnClose("connection", PreferencesPane.CancelPendingConnectionProbe);
        _modules.Core.OnClose("window.root", () =>
        {
            if (Root.XamlRoot is { } root) root.Changed -= ContentRoot_Changed;
        });
        _modules.Core.OnClose("window.bounds", () => SaveCurrentWindowBounds());
        _modules.Core.OnClose("window.transition", () => FinishHorizonTransition());
        _modules.GameLaunch.OnClose("launch.animation", StopLaunchExpansion);
        _modules.Theme.OnClose("theme.cover", () => ThemePlayback.HasStartupCover = null);
        _modules.Theme.OnClose("theme.intro", () => ThemePlayback.IntroFadingOut -= RevealHomeBehindIntro);
        _modules.Widgets.OnClose("home", DisposeHomeCanvas);
        _modules.Theme.OnClose("appearance", DisposeAppearance);
        _modules.Theme.OnClose("theme.preview", () =>
        {
            _ = _modules.Theme.CancelOwnedAsync("preview.stop", ref _themePreviewCancellation);
            StopWelcomeThemePicker();
        });
        _modules.Theme.OnClose("theme.sound", () => _themeSoundPlayer.Close(_modules.Theme));
        _modules.Theme.OnClose("theme.playback", ThemePlayback.DisposePlayback);
        _modules.Update.OnClose("updates.apply", () => TryLaunchStagedUpdateOnExit());
        _modules.Core.OnClose("eco", () => _windowEcoQoS.SetEnabled(false));
        _modules.Theme.OnClose("intro.skip", SkipWordmark);
        _modules.Theme.OnClose("intro.release", ReleaseWordmark);
        _modules.Update.OnClose("updates.game", () => _settingsSession.Game.Changed -= OnUpdateGameStateChanged);
        _modules.Update.OnClose("updates.preparation", InvalidatePreparedUpdate);
        _modules.Update.OnClose("updates.background", CancelBackgroundDownload);
        _modules.Update.OnClose("updates.notes", _updateNotesRequest.Stop);
        _modules.Update.OnClose("updates", _updateOperation.Stop);
        _modules.Repository.OnClose("ports.cancel", _portUpdates.Dispose);
        _modules.Repository.OnClose("ports.timer", StopPortTimer);
        _modules.Repository.OnClose("port.updates", DisposePortUpdates);
        _modules.Repository.OnClose("icons", DisposeIconPrefetch);
        _modules.Core.OnClose("info", () => _infoWindowClient.Dispose());
        _modules.Account.OnClose("account.identity", _identity.Clear);
        _modules.Account.OnClose("greeting", () => _greetingTimer?.Stop());
        _modules.Account.OnClose("account", () => _accountTimer?.Stop());
        Closed += (_, _) =>
        {
            _closed = true;
            _greetingTimerEnabled = false;
            _modules.Dispose();
            _modules.Core.Cleanup("health", () =>
            {
                foreach (var health in _modules.Snapshot().Append(_modules.Core.Health))
                    if (health.Failures > 0)
                        LauncherLog.Write("modules", $"health {health.Module?.ToString() ?? "Core"} starts={health.Started} faults={health.Failures}");
            });
        };
    }

    /// <summary>
    /// 用户换了界面语言：先落盘，再把"设过文案的地方"沿现有路径重走一遍。
    ///
    /// 文案不是绑在属性上刷新的，而是各处调 <see cref="LauncherText.Get"/> 现取，
    /// 所以换语言只做两件事：换掉这一份 LauncherText 的语言（窗口里每个面板都持有它，
    /// 下一次取文案就是新语言），再让外壳与设置面板把当初写过的文案重设一次——
    /// 外壳走 InitializeLabels + ApplyConfiguration，设置面板与调色板走 ApplyAppearance
    /// （现有的重建路径），都不另起一套。
    /// </summary>
    private void LanguageChangeRequested(string language)
    {
        string normalized = LauncherText.NormalizeLanguage(language);
        SettingsReload.ChangeLanguage(_modules,
            () => _settingsSession.SaveLanguage(normalized),
            () => ShowLauncherNotice("settings.save", _text.Get("settings"), _text.Get("updatePreferenceSaveFailed")),
            () => _text.SetLanguage(normalized), () => ThemePlayback.CaptionLanguage = _text.Language,
            () => InitializeLabels(),
            () => UpdateGreetingProfile(_account is null ? null : NicknameText.Text, _account?.Uid),
            () => ShowGreetingPresence(_lastGreetingPresence.Online, _lastGreetingPresence.Loading),
            () => ApplyConfiguration(_configuration), () => ApplyAppearance(), RefreshPortUpdatePanel,
            () => { if (_dashboardCardOptions.AnyEnabled) UpdateDashboardCards(_dashboardCardOptions); },
            () => _pluginHost?.Events.RaiseLanguageChanged(_text.Language),
            () => _widgetsSurface?.SetLanguage(_text.Language));
    }

    private void ConfigureNativeTitleBar()
    {
        ThemePlayback.CaptionLanguage = _text.Language;
        ThemePlayback.PlaybackPresentationChanged += SetThemePlaybackPresentation;
        ThemePlayback.HasStartupCover = () => StartupCover.Visibility == Visibility.Visible;
        ThemePlayback.IntroFadingOut += RevealHomeBehindIntro;
        TitleBar.Loaded += (_, _) => UpdateCaptionInset();
        TitleBar.SizeChanged += (_, _) => UpdateCaptionInset();
    }

    private void SetThemePlaybackPresentation(bool hideCaption)
    {
        if (_closed || _themePlaybackHidesCaption == hideCaption)
            return;

        _themePlaybackHidesCaption = hideCaption;
        UpdateWallpaperPlaybackState();
        int restoreVersion = ++_themePlaybackRestoreVersion;
        bool startup = _startupHomePending;
        if (hideCaption && !startup)
            TransitionHomeChrome(show: false);
        if (hideCaption && startup && ThemePlayback.HasLauncherRun)
        {
            Grid.SetRow(ThemePlayback, 0);
            Grid.SetRowSpan(ThemePlayback, 2);
            WelcomeDrag.Visibility = WelcomeHost.Visibility = Visibility.Collapsed;
        }
        ApplyOverlayVisibility();
        UpdateFocusTargets();
        if (hideCaption)
        {
            if (_launchLoadingScreenOpen)
                SetMainInteractive(false);
            OnMaximizeAllowedChanged(IsMaximizeAllowed);
            return;
        }

        // Restore after the playback layer finishes tearing down its XAML tree.
        _ = DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            if (!_closed && !_themePlaybackHidesCaption && restoreVersion == _themePlaybackRestoreVersion)
            {
                RefreshMainInteractive();
                if (!startup && !_startupHomePending)
                    TransitionHomeChrome(show: true);
            }
        });
    }

    /// <summary>
    /// 标题栏形态只跟「这套 Windows 支不支持自绘标题栏」有关，<b>和显示器比例无关</b>。
    /// <para>
    /// 这里曾经按显示器比例分叉：比例不兼容（例如标称 21:9、实际是 43:18 的 3440×1440）
    /// 就 SetBorderAndTitleBar(true, false) 拿掉系统标题栏、自己画最小化/关闭，拖动则交给
    /// 顶层 HWND 拦 WM_NCHITTEST 返回 HTCAPTION。那条路在 WinUI 3 里永远走不通：XAML 内容
    /// 住在 Microsoft.UI.Content.DesktopChildSiteBridge 子窗口里，真实鼠标命中落在子窗口上，
    /// 顶层窗口的 WM_NCHITTEST 根本不会被问到 —— 于是窗口既拖不动也最大不了。
    /// 现在显示器比例只决定「能不能最大化」（IsMaximizable，见 RefreshMaximizeEligibility），
    /// 标题栏一律交给框架，任何比例、任何显示器都能拖。
    /// </para>
    /// </summary>
    partial void OnMaximizeAllowedChanged(bool allowed)
    {
        if (AppWindow.Presenter is not OverlappedPresenter presenter)
            return;

        if (presenter.State == OverlappedPresenterState.Minimized)
        {
            _titleBarUpdateDeferredWhileMinimized = true;
            return;
        }
        _titleBarUpdateDeferredWhileMinimized = false;

        if (_themePlaybackHidesCaption || _holdNativeCaption)
        {
            TitleBarContainer.Visibility = (!_themePlaybackHidesCaption || _revealingHome) && CaptionEntrance.Visibility == Visibility.Visible
                ? Visibility.Visible : Visibility.Collapsed;
            SyncTitleBarScrimVisibility();
            if (_customTitleBarRegistered)
            {
                SetTitleBar(null);
                _customTitleBarRegistered = false;
            }

            // Keep the current presenter and resize border; only remove its caption.
            if (presenter.HasTitleBar || !presenter.HasBorder)
                presenter.SetBorderAndTitleBar(true, false);
            return;
        }

        if (!AppWindowTitleBar.IsCustomizationSupported())
        {
            if (!presenter.HasTitleBar) presenter.SetBorderAndTitleBar(true, true);
            TitleBarContainer.Visibility = Visibility.Visible;
            SyncTitleBarScrimVisibility();
            return;
        }

        // 自绘标题栏生效期间 Presenter 报 HasTitleBar=false，所以只在还没接管时补一次边框与
        // 标题栏；否则每次状态刷新都会把刚接管的标题栏又还回系统。
        if (!_customTitleBarRegistered && (!presenter.HasTitleBar || !presenter.HasBorder))
            presenter.SetBorderAndTitleBar(true, true);

        TitleBarContainer.Visibility = Visibility.Visible;
        SyncTitleBarScrimVisibility();
        if (!ExtendsContentIntoTitleBar)
            ExtendsContentIntoTitleBar = true;
        if (!_customTitleBarRegistered)
        {
            SetTitleBar(TitleBar);
            _customTitleBarRegistered = true;
        }

        AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
        SetCaptionColors();
        UpdateCaptionInset();
    }

    private void UpdateCaptionInset()
    {
        if (_closed || TitleBar.XamlRoot is not { } root)
            return;

        double scale = root.RasterizationScale;
        if (!double.IsFinite(scale) || scale <= 0)
            return;

        double inset = 0;
        if (ExtendsContentIntoTitleBar)
        {
            double raw = AppWindow.TitleBar.RightInset / scale;
            if (double.IsFinite(raw) && raw > 0)
                inset = raw;
        }

        if (CaptionEntrance.Visibility == Visibility.Visible)
            inset = MinimizeMark.Width * 3;
        CaptionInset.Width = new GridLength(inset);
        // Only the right-hand commands and entrance glyphs follow the native caption height.
        double captionHeight = ExtendsContentIntoTitleBar ? AppWindow.TitleBar.Height / scale : 0;
        CaptionEntrance.Height = captionHeight is >= 32 and <= 64 ? captionHeight : 48;
        double slot = inset > 0 ? Math.Clamp(inset / 3, 36, 60) : 48;
        AiTitleButton.Width = MoreButton.Width = slot;
        AiTitleButton.Height = MoreButton.Height = CaptionEntrance.Height;
        UpdateTitleHitRegions();
    }

    private void ResizeScaledContent(double width, double height)
    {
        if (width <= 0 || height <= 0)
            return;

        // The native viewport is fixed by the window. Change the layout space
        // before WinUI scales it, so scrolling and directional focus still fit.
        // WinUI already follows the monitor DPI. An explicit percentage replaces
        // that factor rather than multiplying it (125% on a 150% monitor is 125%).
        double scale = EffectiveUiScaleFactor(width, height);
        PreferencesPane.SetAboutAvatarScale(scale * (Root.XamlRoot?.RasterizationScale ?? 1));
        // Render 1:1 with native window DIPs when following system DPI so Viewbox never
        // introduces subpixel stretching or jagged rounded corners.
        var targetStretch = Math.Abs(scale - 1d) < 0.001
            ? Microsoft.UI.Xaml.Media.Stretch.None
            : Microsoft.UI.Xaml.Media.Stretch.Fill;
        if (ScaledViewport.Stretch != targetStretch)
            ScaledViewport.Stretch = targetStretch;

        ScaledContent.Width = Math.Round(width / scale);
        ScaledContent.Height = Math.Round(height / scale);
        UpdateLayoutWidth(ScaledContent.Width, scale);
        QueueSyncOverlayGeometry();
    }

    // The dock follows the canvas. The title bar keeps a fixed window inset.
    private static double HomeGutter(double width) => Math.Round(Math.Clamp(width * .055 - 18, 12, 72));

    private void ArrangeHomeDock(double width, double height, double space, double uiScale)
    {
        // The plugin lives outside the scaled viewport. Reserve its slot in addition
        // to the account, before allocating the remaining width to the launch controls.
        bool danmaku = _overlayMounts.Any(mount => mount.Plugin.IsDanmakuWidget && !mount.HiddenByPlugin);
        // Match DanmakuDockLayout.ToggleSize in native DIPs before reserving scaled space.
        double nativeWidth = PluginOverlayHost.ActualWidth, nativeHeight = PluginOverlayHost.ActualHeight;
        double toggleHeight = danmaku ? Math.Clamp(Math.Round(24 + nativeWidth / 125 + nativeHeight / 70), 34, 40) : 0;
        double toggleWidth = nativeWidth < 700 || nativeHeight < 350 ? toggleHeight : 80;
        double inset = danmaku ? Math.Ceiling((toggleWidth + 10) / uiScale) : 0;
        DanmakuSeparator.Visibility = danmaku ? Visibility.Visible : Visibility.Collapsed;
        HomeProfile.Padding = new Thickness(inset, 0, 2, 0);
        // The avatar grows with both dimensions of the home canvas. Unlike the
        // native overlay it already participates in the user's UI scale.
        double avatar = Math.Clamp(Math.Round(24 + width / 125 + height / 70), 34, 46);
        double progress = (avatar - 34) / 12;
        GreetingAvatar.Width = GreetingAvatar.Height = avatar;
        bool small = width < 820 || height < 420;
        double actionHeight = small ? 54 : 60;
        HomeProfile.MinHeight = Math.Max(actionHeight, (toggleHeight + 6) / uiScale);
        GreetingAvatarButton.MinHeight = small ? 44 : 48;
        ProfileContents.ColumnSpacing = 7 + Math.Round(3 * progress);
        ProfileWords.Spacing = 1 + Math.Round(2 * progress);
        NicknameText.FontSize = GreetingSignedOutText.FontSize = 14 + 2 * progress;
        GreetingPresenceText.FontSize = 11.5 + progress;
        double budget = Math.Max(0, space - (CenteredHome ? 0 : BottomDock.ColumnSpacing) - inset - 4);
        const double minPanel = 208;
        double desiredProfile = _greetingProfileHasIdentity ? 220 : 192;
        double profile = Math.Clamp(budget - minPanel, avatar + 27, desiredProfile);
        double preferred = small ? 248 : 304;
        double panel = CenteredHome ? Math.Min(space, Math.Clamp(space * .48, 290, 468))
            : Math.Min(LeftHome ? Math.Clamp(space * .38, preferred, 440) : preferred, Math.Max(0, budget - profile));
        ControlPanel.Width = ControlPanel.MaxWidth = Math.Floor(panel);
        double divider = danmaku ? 7 : 0;
        double contentWidth = Math.Max(0, Math.Min(GreetingAvatarButton.MaxWidth + divider,
            CenteredHome ? budget : budget - ControlPanel.Width));
        HomeProfile.MaxWidth = contentWidth + inset + 4;
        if (CenteredHome)
        {
            // Leave room above the centered controls for the ranking, title and fixed status line.
            double gap = Math.Round(Math.Clamp((height - 346 - HomeHintRow.Height.Value) * .4, 0, 160));
            SkinLayoutScope.NativeMargin(HomeProfile, new Thickness(0, gap, 0, 0));
        }
        GreetingProfileRow.MaxWidth = contentWidth;
        double words = Math.Max(0, contentWidth - divider - avatar - ProfileContents.ColumnSpacing - 15);
        ProfileWords.MaxWidth = words;
        ProfileWords.Visibility = words >= 46 ? Visibility.Visible : Visibility.Collapsed;
        FitGreetingBadge();
        RepositoryRow.Height = new GridLength(small ? 38 : 42);
        ActionsRow.Height = new GridLength(actionHeight);
        BottomDock.RowSpacing = small ? 4 : 7;
    }

    private void FitGreetingBadge()
    {
        // Reserve the full nickname before offering spare space to a single title.
        bool show = GreetingRankBadge.DataContext is LauncherRankBadgeData && ProfileWords.Visibility == Visibility.Visible;
        if (show)
        {
            var unbounded = new Size(double.PositiveInfinity, double.PositiveInfinity);
            NicknameText.Measure(unbounded);
            GreetingRankBadge.Measure(unbounded);
            double badge = GreetingRankBadge.DesiredSize.Width + GreetingRankSlot.Margin.Left;
            show = Math.Ceiling(NicknameText.DesiredSize.Width + badge) <= ProfileWords.MaxWidth;
        }
        GreetingRankSlot.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateLayoutWidth(double width, double? uiScaleOverride = null)
    {
        if (width <= 0 || _closed) return;
        double uiScale = uiScaleOverride ?? EffectiveUiScaleFactor();
        double available = Math.Max(0, width);
        double height = AvailableHomeHeight;
        if (_mountedLayout is { Page: "home", Pack.Skin.Appearance.HomeLayout: "centered" } mounted &&
            mounted.CompactCenter != NeedsCompactCenter) QueueSkinPresentation();
        bool compact = available < 700;
        bool narrow = available < 820;
        bool slim = OnLaunchPage && (narrow || height < 480);
        double gutter = OnLaunchPage ? (compact ? 13 : narrow ? 22 : Math.Clamp(available * .041, 32, 78))
            : HomeGutter(available);
        double shelf = OnLaunchPage ? Math.Clamp(available * .25, 125, 275) : 0;
        double gap = OnLaunchPage ? Math.Clamp(available * .036, 12, 58) : 0;
        double space = Math.Max(0, available - shelf - gap - gutter * 2);
        _shortHomeStack = height < (OnLaunchPage ? 445 : 350);
        _compactLayout = compact;
        if (_slimShelf != slim)
        {
            _slimShelf = slim;
            _shelfDirty = true;
        }
        LaunchShelf.Width = shelf;
        LaunchShelf.Margin = new Thickness(gutter, _shortHomeStack ? 6 : 20, 0, _shortHomeStack ? 6 : 20);
        ShelfTitle.FontSize = slim ? 20 : 31;
        if (OnLaunchPage)
            ShelfTitle.Text = _text.Language == "en" && shelf < 195 ? "Repos" : _text.Get("shellProjects");
        ShelfScroll.Padding = new Thickness(0, 1, slim ? 3 : 9, 3);
        BottomDock.ColumnSpacing = compact ? 6 : 14;
        double bottom = OnLaunchPage ? (_shortHomeStack ? 7 : height < 550 ? 20 : Math.Clamp(height * .066, 26, 74))
            : Math.Round(Math.Clamp(height * .085 - 14, 8, 74));
        BottomDock.Margin = new Thickness(gutter + shelf + gap, 0, gutter, bottom);
        SkinLayoutScope.NativeMargin(HomeMenu, new Thickness(0, 0, 0, _shortHomeStack ? 0 : 7));
        SkinLayoutScope.NativeMargin(DashboardCardsHost, new Thickness(gutter, compact ? 12 : 21, 0, 0));
        SkinLayoutScope.NativeWidth(DashboardCardsHost, compact ? 264 : 300);
        // Let PortWatch use its existing compact layout when the dock grows.
        double reserve = PluginSurfaceHost.Content is LauncherWidgetsSurface ? HomeHintRow.Height.Value : 0;
        PluginSurfaceHost.Margin = new Thickness(0, 0, 0, reserve);
        if (OnLaunchPage)
        {
            BottomDock.RowSpacing = _shortHomeStack ? 4 : 18;
            ControlPanel.Width = ControlPanel.MaxWidth = Math.Clamp(space - BottomDock.ColumnSpacing,
                Math.Min(252, space), 425);
            SelectedFps.Width = Math.Clamp(space - ControlPanel.Width - BottomDock.ColumnSpacing, 0, 242);
            RepositoryRow.Height = new GridLength(_shortHomeStack ? 48 : 56);
            ActionsRow.Height = new GridLength(_shortHomeStack ? 60 : 69);
        }
        else
        {
            ArrangeHomeDock(available, height, space, uiScale);
        }
        bool compactDock = !OnLaunchPage && (available < 820 || height < 420);
        ControlPanel.ColumnSpacing = OnLaunchPage ? 8 : 6;
        double parameterSize = OnLaunchPage ? 48 : compactDock ? 40 : 44;
        ControlPanel.ColumnDefinitions[1].Width = new GridLength(parameterSize);
        ParamsButton.Height = CenteredHome || LeftHome ? ActionsRow.Height.Value : parameterSize;
        ParamsGlyph.FontSize = OnLaunchPage ? 21 : compactDock ? 17 : 18;
        SkinLayoutScope.NativeMargin(RepositoryStatusRow, new Thickness(0, 0, 0, OnLaunchPage ? 8 : 6));
        RepositoryStatusRow.ColumnSpacing = ControlPanel.ColumnSpacing;
        RepositoryPicker.SetCompactLayout(compactDock);
        FitHomeIdentity(space, height, compact);
        int slots = space >= 514 ? 3 : space >= 333 ? 2 : 1;
        if (slots != _buildSlots || _shelfDirty)
        {
            _buildSlots = slots;
            RefreshShelf();
        }
        SyncRepositoryPickerAnchor();
        QueueSyncOverlayGeometry();
    }

    private void SyncRepositoryPickerAnchor()
    {
        double width = ControlPanel.ActualWidth > 0
            ? ControlPanel.ActualWidth
            : !double.IsNaN(ControlPanel.Width) && ControlPanel.Width > 0
                ? ControlPanel.Width
                : ControlPanel.MaxWidth;
        double rightMargin = BottomDock.Margin.Right;
        double? saveRight = null;
        double bottomGap = 0;
        // XML may reparent the selector and the editor can transform it in place. Measure
        // the real row in the popup's coordinate space, including the applied transform.
        bool moved = RepositoryStatusRow.Parent != ControlPanel ||
            _skinEditorPage?.Slots.Any(slot => slot.Element == RepositoryStatusRow && slot.IsAdjusted) == true;
        var anchor = moved ? RepositoryStatusRow : ControlPanel;
        double? top = null;
        if (anchor.IsLoaded && anchor.ActualWidth > 0 && ScaledContent.ActualWidth > 0)
        {
            try
            {
                var bounds = anchor.TransformToVisual(ScaledContent)
                    .TransformBounds(new Windows.Foundation.Rect(0, 0, anchor.ActualWidth, anchor.ActualHeight));
                if (bounds.Width > 0)
                {
                    width = bounds.Width;
                    rightMargin = Math.Max(0, ScaledContent.ActualWidth - bounds.Right);
                }

                // 浮窗底边停在启动按钮行上方 6px 处：RowSpacing 为 8px，因此能彻底盖住上方的仓库触发卡片不露底边，
                // 同时与底部「启动 / 选择目录」和参数按钮保持 6px 净空。
                if (moved && bounds.Height > 0 && ScaledContent.ActualHeight > 0)
                {
                    if (bounds.Bottom < ScaledContent.ActualHeight * .5)
                        top = Math.Max(4, bounds.Top);
                    else
                        bottomGap = Math.Max(4, ScaledContent.ActualHeight - bounds.Bottom);
                }
                else if (LaunchActionHost.IsLoaded && LaunchActionHost.ActualHeight > 0 && ScaledContent.ActualHeight > 0)
                {
                    var launchBounds = LaunchActionHost.TransformToVisual(ScaledContent)
                        .TransformBounds(new Windows.Foundation.Rect(0, 0, LaunchActionHost.ActualWidth, LaunchActionHost.ActualHeight));
                    if (launchBounds.Height > 0)
                        bottomGap = Math.Max(0, ScaledContent.ActualHeight - launchBounds.Top) + 6;
                }
                if (SavePickerPanel.IsOpen && SavePickerButton.IsLoaded && SavePickerButton.ActualWidth > 0)
                {
                    var saveBounds = SavePickerButton.TransformToVisual(ScaledContent)
                        .TransformBounds(new Rect(0, 0, SavePickerButton.ActualWidth, SavePickerButton.ActualHeight));
                    saveRight = ScaledContent.ActualWidth - saveBounds.Right;
                }
            }
            catch (Exception error) when (error is InvalidOperationException or ArgumentException)
            {
            }
        }
        RepositoryPickerPanel.SetDockAnchor(width, rightMargin, bottomGap, top);
        SavePickerPanel.SetDockAnchor(new LauncherPickerDock(saveRight ?? rightMargin, bottomGap, top));
    }

    private void Root_Loaded(object sender, RoutedEventArgs args) =>
        _ = _modules.Core.RunAsync("Root_Loaded", RootLoadedAsync);

    private async Task RootLoadedAsync()
    {
        Root.Loaded -= Root_Loaded;
        if (Root.XamlRoot is { } xamlRoot)
            xamlRoot.Changed += ContentRoot_Changed;
        ResizeScaledContent(ContentViewport.ActualWidth, ContentViewport.ActualHeight);
        // The native shell stays responsive during validation of local packages. A slow drive
        // cannot hold recovery mode, protocol activations or the startup cover indefinitely.
        if (!_initialThemeLoad.IsCompleted && !_skinRecovery && !_hasProtocolActivation && !_listener.NotificationProbe)
        {
            _startupHomePending = true;
            await Task.WhenAny(_initialThemeLoad, Task.Delay(1800, _modules.Core.Token));
            if (_closed) return;
        }
        BeginHomeStartup();
        _greetingTimerEnabled = true;
        _modules.Account.Start("greetingTimer", _greetingTimer.Start);
        SyncBackgroundTimers();
        UpdateFocusTargets();
        UpdateCaptionInset();
        WireRenderSuspension();

        if (_listener.NotificationProbe)
        {
#if MODULE_FAULT_TESTS
            if (Environment.GetEnvironmentVariable("LAUNCHER_VI_PROBE_DANMAKU_RELOAD") == "1")
            {
                InitializeHomeCanvas();
                _ = _modules.Widgets.RunAsync("danmaku.reload", ProbeDanmakuReloadAsync);
                return;
            }
#endif
#if DEBUG
            var companionProbe = Environment.GetEnvironmentVariable("LAUNCHER_VI_STATUS_PROBE");
            if (companionProbe is "companion" or "companion-mod" or "lobby")
            {
                _greetingTimerEnabled = false;
                _greetingTimer.Stop();
                _accountTimer.Stop();
                ShowGreetingPresence(null);
                RefreshRepositoryList();
                InitializeHomeCanvas();
                if (companionProbe == "lobby" && MultiplayerPageEnabled)
                    DispatcherQueue.TryEnqueue(() => _ = _modules.Core.RunAsync("lobby.demo", () => NavigateToAsync(ShellPage.Multiplayer)));
                if (companionProbe == "companion-mod")
                    _ = _modules.Mod.RunAsync("RunModsProbe", () => RunModsProbeAsync());
                return;
            }
            if (Environment.GetEnvironmentVariable("LAUNCHER_VI_STATUS_PROBE") == "graphics")
            {
                _greetingTimerEnabled = false;
                _greetingTimer.Stop();
                _accountTimer.Stop();
                DispatcherQueue.TryEnqueue(() => _ = _modules.Core.RunAsync("graphics.probe", async () =>
                {
                    if (Root.XamlRoot is { } root && LauncherPortProfiles.FindById("revictory") is { } profile)
                        await PortProfileFirstLaunchDialog.ShowAsync(_settingsSession, root, "ReVIctory", profile, _settingsSession.Current, _text,
                            LauncherDialogTheme.FromPalette(GetShellPalette(), _appearance.WindowStyle == AppearanceWindowStyle.Windows11),
                            DispatcherQueue, _modules.Core.Token, build: "test", reduceMotion: _reduceMotion);
                }));
                return;
            }
            // Reuse the isolated test instance and data directory. No live requests,
            // protocol activation or account are needed for the status flyout.
            if (Environment.GetEnvironmentVariable("LAUNCHER_VI_STATUS_PROBE") is "offline" or "limited")
            {
                _greetingTimerEnabled = false;
                _greetingTimer.Stop();
                _accountTimer.Stop();
                PublishStatusFixture(recovered: false);
                return;
            }
#endif
            DispatcherQueue.TryEnqueue(() => OpenSettingsCategory(PreferencesPane.SelectNotificationsCategory, initialCategory: "notifications"));
            return;
        }

        // 非首屏所需的网络/更新检查与图标预热放到首帧绘制之后，避免抢占启动首屏渲染。
        _updateStartup.Begin();
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, async () =>
        {
            if (_closed || !await _updateStartup.ReadyAsync(StartThemeSoundPreload) || _closed) return;
            // Start decoding the intro before any nonessential catalog/plugin work.
            // First-run onboarding still needs the services initialized below.
            bool startIntro = _startupHomePending && !_preparingHome && WelcomeHost.Visibility != Visibility.Visible;
            if (startIntro) _ = _modules.Core.RunAsync("home", () => CompleteHomeStartupAsync());
            _modules.Repository.Start("RefreshRepositoryList", () => RefreshRepositoryList());
            _modules.Update.Start("InitializeUpdateSupport", () => InitializeUpdateSupport());
            _modules.Update.Start("InitializeLauncherNotices", InitializeLauncherNotices);
            _modules.Update.Start("StartPendingUpdatePromotionWatchdog", StartPendingUpdatePromotionWatchdog);
            _modules.Update.Start("LauncherUninstallRegistry.SyncDisplayVersion", _syncDisplayVersion);
            _modules.Repository.Start("InitializePortUpdates", () => InitializePortUpdates());
            InitializeHomeCanvas();
            _modules.Repository.Start("StartIconPrefetch", () => StartIconPrefetch());
            _operationReports.FlushPending();
            _ = _modules.Account.RunAsync("greeting", () => RefreshGreetingPresenceAsync());
            var accountRestore = _modules.Account.RunAsync("account-session", () => RestoreAccountAsync());
            _ = _modules.Repository.RunAsync("catalog", () => RefreshCloudArchiveAsync(force: false));
            _ = _modules.Repository.RunAsync("configuration", RefreshConfigurationAsync);
            _ = _modules.Account.RunAsync("telemetry-install", _scout.ReportInstallAsync);
            _ = _modules.Widgets.RunAsync("dashboard-cards", () => RefreshDashboardCardsAsync());
            if (!startIntro) _ = _modules.Core.RunAsync("home", () => CompleteHomeStartupAsync(accountRestore));
            _modules.GameLaunch.Start("ScheduleAutoPruneShaders", () => ScheduleAutoPruneShaders("startup"));
            _modules.GameLaunch.Start("ScheduleAutoCleanCrashDumps", () => ScheduleAutoCleanCrashDumps("startup"));
            _ = _modules.AI.RunAsync("ai-issue-followups", RefreshAiIssueFollowUpsAsync);
            _modules.Core.Start("RunUiProbe", () => RunUiProbe());
        });
    }

    /// <summary>
    /// Automation hook for UI verification: LAUNCHER_VI_PROBE=repository opens the
    /// repository sheet once loaded so a screenshot can capture it headlessly;
    /// <c>crash</c> opens the game crash dialog with the screenshot decoy armed,
    /// <c>crashraw</c> opens the same dialog without it (the control group for
    /// proving the capture exclusion actually changed what a screenshot contains).
    /// </summary>
    private void RunUiProbe()
    {
        string probe = Environment.GetEnvironmentVariable("LAUNCHER_VI_PROBE") ?? string.Empty;
        if (probe.Length == 0)
            return;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_closed)
                return;
#if MODULE_FAULT_TESTS
            if (probe == "tray-exit")
            {
                _ = _modules.GameLaunch.RunAsync("tray.probe", ReplayTrayExitAsync);
                return;
            }
            if (probe == "port-batch")
            {
                _ = _modules.Repository.RunAsync("ports.probe", ReplayDeploymentAsync);
                return;
            }
            if (probe == "overlay")
            {
                _ = _modules.Widgets.RunAsync("overlay.probe", ProbeOverlayAsync);
                return;
            }
#endif
            if (string.Equals(probe, "repository", StringComparison.OrdinalIgnoreCase))
                RepositoryPickerPanel.Show(SelectedRepository);
            else if (string.Equals(probe, "console", StringComparison.OrdinalIgnoreCase))
                OpenConsolePane();
            else if (string.Equals(probe, "mods", StringComparison.OrdinalIgnoreCase))
                _ = _modules.Mod.RunAsync("RunModsProbe", () => RunModsProbeAsync());
            else if (string.Equals(probe, "crash", StringComparison.OrdinalIgnoreCase))
                _ = _modules.GameLaunch.RunAsync("RunCrashDialogProbe", () => RunCrashDialogProbeAsync(decoys: true));
            else if (string.Equals(probe, "crashraw", StringComparison.OrdinalIgnoreCase))
                _ = _modules.GameLaunch.RunAsync("RunCrashDialogProbe", () => RunCrashDialogProbeAsync(decoys: false));
        });
    }

    /// <summary>UI 探针专用：等首页画完再弹崩溃弹窗，否则截图会和入场动画抢时间。</summary>
    private async Task RunCrashDialogProbeAsync(bool decoys)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(3), _modules.Core.Token).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        if (_closed)
            return;
        LauncherLog.Write("ui", $"UI 探针：打开崩溃弹窗（截图诱饵={(decoys ? "开" : "关")}）");
        await ShowGameCrashDialogAsync("UI 探针模拟的崩溃原因", unchecked((int)0xC0000005),
            "UI 探针模拟的错误报告正文", decoys).ConfigureAwait(true);
        LauncherLog.Write("ui", "UI 探针：崩溃弹窗已关闭");
    }

    /// <summary>
    /// UI 探针专用：等首页画完再打开「设置 → Mod」，给本地 .dll 的启用/禁用与卸载按钮截图验收用。
    /// 打开的还是真实数据目录里的 Mod 列表，不额外造数据。
    /// </summary>
    private async Task RunModsProbeAsync()
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(2), _modules.Core.Token).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        if (_closed)
            return;
        LauncherLog.Write("ui", "UI 探针：打开 设置 → Mod");
        PreferencesPane.Open(NavWorkshop, SuppressPageMotion, _text.Get, "modsSection");
    }

    private void ContentRoot_Changed(XamlRoot root, XamlRootChangedEventArgs args)
    {
        if (_closed)
            return;

        ResizeScaledContent(ContentViewport.ActualWidth, ContentViewport.ActualHeight);
        UpdateCaptionInset();
    }

    private static readonly ConditionalWeakTable<FrameworkElement, Storyboard> ActiveEntranceStoryboards = new();

    private static void StopEntrance(FrameworkElement element)
    {
        if (ActiveEntranceStoryboards.TryGetValue(element, out var previous))
        {
            ActiveEntranceStoryboards.Remove(element);
            StopHomeStoryboard(previous);
        }
    }

    private void AnimateEntrance(FrameworkElement element, TimeSpan delay, double fadeFrom = 0, int direction = 0)
    {
        StopEntrance(element);
        if (!AnimateHome) return;
        // 先把最终静止态写进本地属性，再以 FillBehavior.Stop + KeyFrames 驱动入场：
        // 即使动画被重入打断、窗口最小化挂起或元素被卸载，Stopped 后也回落到 Opacity=1 / Y=0，
        // 不会停在半透明或 6px 偏移的初值上。
        var translation = element.RenderTransform as TranslateTransform ?? new TranslateTransform();
        translation.X = translation.Y = 0;
        if (!ReferenceEquals(element.RenderTransform, translation))
            element.RenderTransform = translation;

        if (fadeFrom < 1)
            element.Opacity = 1;

        var storyboard = new Storyboard { FillBehavior = FillBehavior.Stop };
        if (fadeFrom < 1)
        {
            var opacity = new DoubleAnimationUsingKeyFrames();
            opacity.KeyFrames.Add(new DiscreteDoubleKeyFrame { KeyTime = TimeSpan.Zero, Value = fadeFrom });
            if (delay > TimeSpan.Zero)
                opacity.KeyFrames.Add(new DiscreteDoubleKeyFrame { KeyTime = delay, Value = fadeFrom });
            opacity.KeyFrames.Add(new EasingDoubleKeyFrame
            {
                KeyTime = delay + TimeSpan.FromMilliseconds(160),
                Value = 1,
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            });
            Storyboard.SetTarget(opacity, element);
            Storyboard.SetTargetProperty(opacity, "Opacity");
            storyboard.Children.Add(opacity);
        }
        var movement = new DoubleAnimationUsingKeyFrames();
        double offset = direction == 0 ? 6 : direction * 20;
        movement.KeyFrames.Add(new DiscreteDoubleKeyFrame { KeyTime = TimeSpan.Zero, Value = offset });
        if (delay > TimeSpan.Zero)
            movement.KeyFrames.Add(new DiscreteDoubleKeyFrame { KeyTime = delay, Value = offset });
        movement.KeyFrames.Add(new EasingDoubleKeyFrame
        {
            KeyTime = delay + TimeSpan.FromMilliseconds(direction == 0 ? 200 : 167),
            Value = 0,
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        });
        Storyboard.SetTarget(movement, translation);
        Storyboard.SetTargetProperty(movement, direction == 0 ? "Y" : "X");
        storyboard.Children.Add(movement);
        storyboard.Completed += (_, _) =>
        {
            if (!ActiveEntranceStoryboards.TryGetValue(element, out var current) || !ReferenceEquals(current, storyboard))
                return;
            ActiveEntranceStoryboards.Remove(element);
        };
        ActiveEntranceStoryboards.AddOrUpdate(element, storyboard);
        try { storyboard.Begin(); }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            StopEntrance(element);
        }
    }

    private void SettingsPane_GlobalPreviewKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (SkinEditorOpen) return;
        if (args.Handled || TransientOverlayOpen || !PreferencesPane.IsOpen || args.Key != VirtualKey.Escape || Root.XamlRoot is not { } root)
            return;

        if (PreferencesPane.HasOpenTransientPopup)
            return;

        var focused = FocusManager.GetFocusedElement(root);
        if (PreferencesPane.IsFocusWithinPane(focused))
            return;

        args.Handled = true;
        PreferencesPane.HandleEscapeFromOutside();
    }

    /// <summary>
    /// 仓库面板是覆盖层：正常情况下键盘焦点在面板里，Esc 由面板自己处理。
    /// 一旦焦点被空间导航漏到外壳上（例如列表到边界后按 ↑），这里兜住 Esc / Back，
    /// 免得面板开着却关不掉。
    /// </summary>
    private void RepositoryPanel_GlobalPreviewKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (!args.Handled && ServerPickerPanel.IsOpen &&
            (args.Key is VirtualKey.Escape or VirtualKey.GamepadB or VirtualKey.GoBack ||
             args.Key == VirtualKey.Back && Root.XamlRoot is { } serverRoot && FocusManager.GetFocusedElement(serverRoot) is not TextBox)
            && ShellOwnsShortcut())
        {
            args.Handled = true;
            ServerPickerPanel.RequestBack();
            return;
        }
        if (!args.Handled && SavePickerPanel.IsOpen &&
            args.Key is VirtualKey.Escape or VirtualKey.Back or VirtualKey.GamepadB or VirtualKey.GoBack && ShellOwnsShortcut())
        {
            args.Handled = true;
            SavePickerPanel.RequestBack();
            return;
        }
        if (args.Handled || !RepositoryPicker.IsOpen || Root.XamlRoot is not { } root)
            return;
        if (args.Key is not (VirtualKey.Escape or VirtualKey.Back))
            return;
        if (RepositoryPickerPanel.IsFocusWithin(FocusManager.GetFocusedElement(root)))
            return;

        args.Handled = true;
        // 焦点漏到外壳时也是用户在按 Esc 关面板，所以走面板自己的返回入口，
        // 免得这条兜底路径关得掉面板却没有声音。
        RepositoryPickerPanel.GoBack();
    }

    private void OpenShellSection(Button returnFocus, string category)
    {
        if (PreferencesPane.IsOpen || _launchLoadingScreenOpen || _startupHomePending)
            return;
        RepositoryPickerPanel.Dismiss();
        SetMainInteractive(false);
        PreferencesPane.Open(returnFocus, SuppressPageMotion, _text.Get, category);
    }

    // The in-place progress indicator deliberately leaves ForceStopButton accessible.
    // Only full-screen playback and overlaid panes own all home interactions.
    private bool TransientOverlayOpen => ConsolePane.IsOpen || ParamsFlyout.IsOpen
        || AiChatDrawer.IsOpen || RepositoryPicker.IsOpen || SavePickerPanel.IsOpen || ServerPickerPanel.IsOpen;

    private bool MainOverlayOpen => PreferencesPane.IsOpen || TransientOverlayOpen;

    private bool ShellInteractionBlocked => _closed || _startupHomePending || _themePlaybackHidesCaption
        || _launchLoadingScreenOpen || _customRepositoryDialogOpen || TransientOverlayOpen;

    private bool MainInteractionBlocked => ShellInteractionBlocked || PreferencesPane.IsOpen || SkinEditorOpen;

    // The title bar can route between top-level pages, but never through a closing pane.
    private bool TitleUpdateInteractionBlocked => ShellInteractionBlocked
        || (PreferencesPane.IsOpen && !PreferencesPane.IsOpenAndActive);

    private void SetMainInteractive(bool enabled)
    {
        if (_closed) return;
        enabled = enabled && !MainInteractionBlocked;
        Stage.IsHitTestVisible = enabled && _visiblePage != ShellPage.Multiplayer;
        MultiplayerPane.IsHitTestVisible = enabled && _visiblePage == ShellPage.Multiplayer;
        E5Server.IsTabStop = E5Join.IsTabStop = E5Details.IsTabStop = E5Profile.IsTabStop = E5News.IsTabStop =
            MultiplayerPane.IsHitTestVisible;
        enabled = enabled && _visiblePage != ShellPage.Multiplayer;
        LauncherAnnouncementBar.IsEnabled = enabled && _barNotice is not null && _visiblePage == ShellPage.Home;
        DatabaseHost.IsHitTestVisible = enabled && OnLaunchPage &&
            DatabaseHost.Visibility == Visibility.Visible;
        ShelfBrowse.IsTabStop = enabled;
        foreach (Button button in ShelfItems.Children.OfType<Button>()) button.IsTabStop = enabled;
        foreach (Button button in BuildChoices.Children.OfType<Button>()) button.IsTabStop = enabled;
        if (!enabled) HideFramePreview();
        foreach (Control control in _spatialControls)
            control.IsTabStop = enabled;
    }

    /// <summary>
    /// 按当前真正打开的面板/动画重算主界面交互，而不是依赖"进入时置灰、退出时恢复"是否配对。
    /// 任何可能被别的流程抢先改变状态的 finally 都应该调这个，而不是直接 SetMainInteractive(true)。
    /// </summary>
    private void RefreshMainInteractive() => SetMainInteractive(true);

    private void ConfigureSpatialNavigation()
    {
        InitializeShell();
        // 登记表必须和「Tab 能停下来的控件」一一对应：漏一个，焦点停在它上面时方向键
        // 就整段失效（SpatialControl_PreviewKeyDown 只认这张表，不在表里就没人接），
        // 用户看到的就是「方向键不按预期走、回车打开的不是仓库列表」。
        _spatialControls.AddRange(new Control[]
        {
            HomeGraphics, HomeRepository, HomeSaves, LauncherAnnouncementDetails,
            GreetingAvatarButton, RepositoryPicker.FocusTargetButton, SavePickerButton,
            InstallWarningButton, TaskWarningButton, SkipShaderButton, LaunchButton, ForceStopButton,
            ParamsButton, AiTitleButton, MoreButton
        });
        foreach (var item in HomeMenu.Children.OfType<Button>())
            _mainFocusFrost.Attach(item);
        if (MultiplayerPageEnabled)
        {
            _mainFocusFrost.Attach(E5Join, isPrimaryAccent: true);
            foreach (var control in new[] { E5Server, E5Details, E5News, E5Profile }) _mainFocusFrost.Attach(control);
        }
        _mainFocusFrost.Attach(GreetingAvatarButton);
        _mainFocusFrost.Attach(LauncherAnnouncementDetails);
        LauncherAnnouncementDetails.Loaded += (_, _) => UpdateFocusTargets();
        _mainFocusFrost.Attach(SavePickerButton);
        _mainFocusFrost.Attach(TaskWarningButton);
        _mainFocusFrost.Attach(RepositoryPicker.FocusTargetButton);
        _mainFocusFrost.Attach(InstallWarningButton);
        _mainFocusFrost.Attach(LaunchButton, isPrimaryAccent: true);
        _mainFocusFrost.Attach(ForceStopButton);
        _mainFocusFrost.Attach(SkipShaderButton);
        _mainFocusFrost.Attach(ParamsButton);
        // Caption commands use the same rectangular states as the native window controls.
        _mainFocusFrost.Attach(DatabaseRefresh);
        Root.PreviewKeyDown += SpatialControl_PreviewKeyDown;
        HookRepositoryKeyboardDiagnostics();
        foreach (Control control in _spatialControls)
        {
            control.GotFocus += FocusControl_GotFocus;
            control.LostFocus += FocusControl_LostFocus;
        }

        // 窗口失焦再回来时，XAML 常把焦点清掉：用户看到的是「原来那个选中框没了，
        // 还得重新 Tab 一次」。激活回来时若焦点不在任何可导航控件上，就把上一次的
        // 键盘焦点还给它；已经在别的可导航控件上就不动（别抢用户的选择）。
        Activated += (_, args) =>
        {
            if (args.WindowActivationState == WindowActivationState.Deactivated)
                return;
            DispatcherQueue.TryEnqueue(() =>
            {
                if (MainInteractionBlocked || Root.XamlRoot is not { } xamlRoot)
                    return;
                if (FocusManager.GetFocusedElement(xamlRoot) is Control { IsLoaded: true, IsEnabled: true })
                    return;
                if (_lastKeyboardFocus is { } restore && CanReceiveShellFocus(restore))
                    restore.Focus(FocusState.Keyboard);
            });
        };
    }

    private void UpdateFocusTargets()
    {
        if (!ControlPanel.IsLoaded || !GreetingAvatarButton.IsLoaded)
            return;

        BeginSpatialSearch();
        try
        {
            foreach (Control source in _spatialControls)
            {
                if (!CanReceiveShellFocus(source))
                {
                    source.XYFocusLeft = source.XYFocusRight = source.XYFocusUp = source.XYFocusDown = null;
                    continue;
                }
                SetDirectionalTarget(source, FocusNavigationDirection.Left);
                SetDirectionalTarget(source, FocusNavigationDirection.Right);
                SetDirectionalTarget(source, FocusNavigationDirection.Up);
                SetDirectionalTarget(source, FocusNavigationDirection.Down);
            }

        }
        finally { EndSpatialSearch(); }
    }

    private readonly Dictionary<Control, bool> _spatialVisibility = new();

    private void BeginSpatialSearch()
    {
        _spatialCenters.Clear();
        _spatialVisibility.Clear();
        _spatialCentersValid = true;
    }

    private void EndSpatialSearch()
    {
        _spatialCentersValid = false;
        _spatialVisibility.Clear();
    }

    private void SetDirectionalTarget(Control source, FocusNavigationDirection direction)
    {
        Control? candidate = FindSpatialNeighbor(source, direction);
        switch (direction)
        {
            case FocusNavigationDirection.Left: source.XYFocusLeft = candidate; break;
            case FocusNavigationDirection.Right: source.XYFocusRight = candidate; break;
            case FocusNavigationDirection.Up: source.XYFocusUp = candidate; break;
            case FocusNavigationDirection.Down: source.XYFocusDown = candidate; break;
        }
    }

    // IsLoaded and the child's own Visibility are insufficient. The shell keeps the
    // other page arranged, and a theme can move a live button under a collapsed host.
    private bool CanReceiveShellFocus(Control? control)
    {
        if (control is null) return false;
        if (_spatialCentersValid && _spatialVisibility.TryGetValue(control, out bool cached)) return cached;
        bool available = IsPresented();
        if (_spatialCentersValid) _spatialVisibility[control] = available;
        return available;

        bool IsPresented()
        {
            if (!control.IsLoaded || !control.IsEnabled || !control.IsTabStop ||
                control.ActualWidth <= 0 || control.ActualHeight <= 0 || control.XamlRoot != Root.XamlRoot) return false;
            if (control == LauncherAnnouncementDetails &&
                (_barNotice is null || _visiblePage != ShellPage.Home || !LauncherAnnouncementBar.IsOpen)) return false;
            for (DependencyObject? current = control; current is not null; current = VisualTreeHelper.GetParent(current))
            {
                if (current is UIElement element &&
                    (element.Visibility != Visibility.Visible || !element.IsHitTestVisible || element.Opacity <= 0)) return false;
                if (current == Root) return true;
            }
            return false;
        }
    }

    private Button? AvailableButton(Button? button) => CanReceiveShellFocus(button) ? button : null;

    private Button? _lastHomeCommand;
    private Button? HomeMenuTarget => AvailableButton(_lastHomeCommand) ??
        HomeMenu.Children.OfType<Button>().FirstOrDefault(CanReceiveShellFocus);

    private Button? HomeActionTarget => AvailableButton(LaunchButton) ?? AvailableButton(ForceStopButton)
        ?? AvailableButton(ParamsButton);

    private Button? FirstDockButton => AvailableButton(RepositoryPicker.FocusTargetButton)
        ?? AvailableButton(SavePickerButton) ?? HomeActionTarget;

    private Control? FindSpatialNeighbor(Control source, FocusNavigationDirection direction)
    {
        var picker = RepositoryPicker.FocusTargetButton;
        var avatar = AvailableButton(GreetingAvatarButton);
        var top = DetachedNavigation ? null : ActiveShellLink;
        var bottom = BottomNavigationActive ? ActiveShellLink : null;
        var side = SideNavigationActive ? ActiveShellLink : null;
        if (side is not null && direction == FocusNavigationDirection.Left &&
            (source == picker || source == LauncherAnnouncementDetails))
            return ReachableShelfButton() ?? side;
        if (source is Button command && command.Parent == HomeMenu)
        {
            // A home skin can expose this same strip without the repository shelf or builds.
            return direction switch
            {
                FocusNavigationDirection.Left => AdjacentButton(HomeMenu, command, -1) ?? ReachableShelfButton() ?? side,
                FocusNavigationDirection.Right => AdjacentButton(HomeMenu, command, 1),
                FocusNavigationDirection.Down => ReachableBuildButton() ?? FirstDockButton ?? bottom,
                FocusNavigationDirection.Up => AvailableButton(LauncherAnnouncementDetails) ?? top,
                _ => null
            };
        }
        if (source == LauncherAnnouncementDetails)
        {
            if (direction == FocusNavigationDirection.Down) return HomeMenuTarget ?? FirstDockButton ?? bottom;
            if (direction == FocusNavigationDirection.Up) return top;
        }
        var save = AvailableButton(SavePickerButton);
        var hint = AvailableButton(InstallWarningButton) ?? AvailableButton(TaskWarningButton);
        if (source == picker && direction == FocusNavigationDirection.Right) return save ?? avatar;
        if (source == save && direction == FocusNavigationDirection.Left) return AvailableButton(picker);
        if (source == save && direction == FocusNavigationDirection.Right) return avatar;
        if (source == save && direction == FocusNavigationDirection.Down) return HomeActionTarget;
        if (source == ParamsButton && direction == FocusNavigationDirection.Up) return save ?? AvailableButton(picker);
        if (source == hint && direction == FocusNavigationDirection.Up) return HomeActionTarget;
        if (source == hint && direction == FocusNavigationDirection.Down) return CenteredHome ? avatar : bottom;
        if (source == FirstDockButton && direction == FocusNavigationDirection.Up)
            return ReachableBuildButton() ?? HomeMenuTarget ?? AvailableButton(LauncherAnnouncementDetails) ?? top;
        if (source == picker && direction == FocusNavigationDirection.Left && ReachableShelfButton() is { } shelf)
            return shelf;

        bool action = source == LaunchButton || source == ForceStopButton || source == ParamsButton;
        if (action && hint is not null && direction == FocusNavigationDirection.Down) return hint;
        if (bottom is not null && direction == FocusNavigationDirection.Down && (action || source == avatar))
            return CenteredHome && avatar is not null && source != avatar ? avatar : bottom;
        if (source == avatar && direction == FocusNavigationDirection.Up && CenteredHome)
            return HomeActionTarget ?? FirstDockButton;
        if (source == avatar && direction == FocusNavigationDirection.Left)
            return AvailableButton(ParamsButton);
        if (source == ParamsButton && direction == FocusNavigationDirection.Right && avatar is not null)
            return avatar;
        if (source == LaunchButton && direction == FocusNavigationDirection.Left)
            return ReachableShelfButton() ?? side ?? avatar;
        if (action && direction == FocusNavigationDirection.Up && CanReceiveShellFocus(picker))
            return picker;
        if (source == picker && direction == FocusNavigationDirection.Down)
            return HomeActionTarget ?? bottom;

        Point sourceCenter = GetCenter(source);
        Vector2 forward = direction switch
        {
            FocusNavigationDirection.Left => new Vector2(-1, 0),
            FocusNavigationDirection.Right => new Vector2(1, 0),
            FocusNavigationDirection.Up => new Vector2(0, -1),
            _ => new Vector2(0, 1)
        };

        Control? nearest = null;
        double bestScore = double.MaxValue;
        foreach (Control candidate in _spatialControls)
        {
            if (candidate == source || candidate == GreetingAvatarButton || !CanReceiveShellFocus(candidate))
                continue;

            Point center = GetCenter(candidate);
            double dx = center.X - sourceCenter.X;
            double dy = center.Y - sourceCenter.Y;
            double forwardDistance = dx * forward.X + dy * forward.Y;
            if (forwardDistance <= 2)
                continue;

            double lateralDistance = Math.Abs(dx * forward.Y - dy * forward.X);
            double score = forwardDistance + (1.65 * lateralDistance) + (lateralDistance * lateralDistance / (forwardDistance + 1));
            if (score >= bestScore)
                continue;
            bestScore = score;
            nearest = candidate;
        }
        return nearest;
    }

    private Point GetCenter(FrameworkElement element)
    {
        if (_spatialCentersValid && element is Control cached && _spatialCenters.TryGetValue(cached, out Point known))
            return known;

        GeneralTransform transform = element.TransformToVisual(ControlPanel);
        Point center = transform.TransformPoint(new Point(element.ActualWidth / 2, element.ActualHeight / 2));
        if (element is Control control)
            _spatialCenters[control] = center;
        return center;
    }

    private void SpatialControl_PreviewKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (SkinEditorOpen) return;
        if (args.Handled || MainInteractionBlocked || args.KeyStatus.IsMenuKeyDown)
            return;

        FocusNavigationDirection? direction = ShellDirectionKey(args.Key) switch
        {
            VirtualKey.Left => FocusNavigationDirection.Left,
            VirtualKey.Right => FocusNavigationDirection.Right,
            VirtualKey.Up => FocusNavigationDirection.Up,
            VirtualKey.Down => FocusNavigationDirection.Down,
            _ => null
        };
        if (direction is null || Root.XamlRoot is not { } root || FocusManager.GetFocusedElement(root) is not Control focused
            || !_spatialControls.Contains(focused) || !CanReceiveShellFocus(focused) || !ShellOwnsShortcut())
            return;

        // Consume arrows even at the edge so a closed ComboBox cannot change its selection.
        args.Handled = true;
        if (!OnLaunchPage && direction == FocusNavigationDirection.Up && focused == FirstDockButton &&
            HomeMenuTarget is null && TryFocusOverlayDock())
        {
            PlayThemeSound("select");
            return;
        }
        // 主界面的「选择」音在这里发：方向键的焦点移动就发生在这一句，而本处理器是 Root 隧道阶段
        // 最先跑的一个（注册早于音效判定的订阅），轮到时焦点已经挪完、Handled 也已是 true，
        // 音效判定那条「焦点变了没变」的比对永远是 false。谁移动焦点谁出声，前后才不会一边没声、
        // 一边又叠两声。（481d339 把注册从 Stage 挪到 Root 之后，主界面这段「选择」音就是断在这儿。）
        // 每按一次按键最多重算一轮中心点：缓存一整轮，下一次按键再重新算。
        Control? neighbor;
        BeginSpatialSearch();
        try { neighbor = FindSpatialNeighbor(focused, direction.Value); }
        finally { EndSpatialSearch(); }
        bool moved = neighbor is not null && neighbor.Focus(FocusState.Keyboard);
        if (moved) RememberShellEntry(focused, neighbor!);
        ThemeKeySoundDiag($"主界面移动 key={args.Key} from={DescribeElement(focused)} " +
                          $"to={DescribeElement(neighbor)} moved={moved}");
        if (moved)
            PlayThemeSound("select");
    }

    /// <summary>最近一次拿到键盘焦点的内容控件：窗口失焦再回来时用它恢复。</summary>
    private Control? _lastKeyboardFocus;

    /// <summary>上一次焦点缩放动画的时间戳：快速连按时用它做节流。</summary>
    private DateTime _lastFocusPop;

    private void FocusControl_GotFocus(object sender, RoutedEventArgs args)
    {
        if (sender is not FrameworkElement element)
            return;

        if (element is Control focusedControl)
            _lastKeyboardFocus = focusedControl;
        if (element is Button command && command.Parent == HomeMenu)
            _lastHomeCommand = command;

        if (_reduceMotion)
            return;

        // 快速连按方向键时，每跳一格都起一个 Storyboard（缩放 1.025）会把合成队列塞满，
        // 表现就是「多次按下界面会卡」。120ms 内的连续跳格只做位移、不做放大。
        DateTime now = DateTime.UtcNow;
        if ((now - _lastFocusPop).TotalMilliseconds < 120)
            return;
        _lastFocusPop = now;

        AnimateFocus(element, 1.025, TimeSpan.FromMilliseconds(150));
    }

    private void FocusControl_LostFocus(object sender, RoutedEventArgs args)
    {
        if (sender is FrameworkElement element && !_reduceMotion)
            AnimateFocus(element, 1.0, TimeSpan.FromMilliseconds(190));
    }

    private static void AnimateFocus(FrameworkElement element, double targetScale, TimeSpan duration)
    {
        if (element.RenderTransform is not ScaleTransform scale)
            return;

        static SplineDoubleKeyFrame CreateFrame(double value, KeyTime time) => new()
        {
            Value = value,
            KeyTime = time,
            KeySpline = new KeySpline { ControlPoint1 = new Point(0.22, 1), ControlPoint2 = new Point(0.36, 1) }
        };

        var xAnimation = new DoubleAnimationUsingKeyFrames();
        xAnimation.KeyFrames.Add(CreateFrame(targetScale, KeyTime.FromTimeSpan(duration)));
        Storyboard.SetTarget(xAnimation, scale);
        Storyboard.SetTargetProperty(xAnimation, "ScaleX");

        var yAnimation = new DoubleAnimationUsingKeyFrames();
        yAnimation.KeyFrames.Add(CreateFrame(targetScale, KeyTime.FromTimeSpan(duration)));
        Storyboard.SetTarget(yAnimation, scale);
        Storyboard.SetTargetProperty(yAnimation, "ScaleY");

        var storyboard = new Storyboard();
        storyboard.Children.Add(xAnimation);
        storyboard.Children.Add(yAnimation);
        storyboard.Begin();
    }

    /// <summary>Remember the chosen project and build date so the shell reopens on them next launch.</summary>
    private void PersistSelectedRepository()
    {
        string repo = RepositoryPickerPanel.SelectedRepo;
        if (repo.Length == 0)
            return;
        string version = RepositoryPickerPanel.SelectedVersion;
        var owner = _settingsSession.Current;
        var ui = owner.Ui;
        if (string.Equals(ui.SelectedRepo, repo, StringComparison.Ordinal)
            && string.Equals(ui.SelectedVersion, version, StringComparison.Ordinal))
            return;
        if (!_settingsSession.SelectRepository(owner, ui.SelectedRepo, ui.SelectedVersion, repo, version))
        {
            ShowLauncherNotice("settings.save", _text.Get("settings"), _text.Get("updatePreferenceSaveFailed"));
            return;
        }
        _repositoryChanged.Publish(repo);
    }

    private readonly ModuleEvent<string> _repositoryChanged = new();

    private void RepositoryPicker_SelectionChanged(object? sender, EventArgs args) => RefreshSelectionAfterCatalog();

    private void LaunchButton_Click(object sender, RoutedEventArgs args) =>
        _ = _modules.GameLaunch.RunAsync("LaunchButton_Click", LaunchButtonAsync);


    private async Task LaunchButtonAsync()
    {
        if (PreferencesPane.IsOpen || RequiredUpdateBlocking || SkinEditorOpen || _admission.Waiting)
            return;
        PlayThemeSound("selected");
        // 仅在当前动作真正需要游戏目录时才先引导选择目录；未部署端口（允许先下载）与契约明确无需游戏目录的端口不拦截。
        bool choose;
        if (SelectedRepository == CustomRepositoryId)
        {
            if (await _localChecks.CheckAsync(true, CaptureLocalPort, _modules.GameLaunch.Token) is not { } state ||
                _admission.Waiting || PreferencesPane.IsOpen || RequiredUpdateBlocking || SkinEditorOpen) return;
            choose = state.ChooseDirectory;
        }
        else choose = LaunchButtonNeedsGameDirectory();
        if (choose)
        {
            await ChooseGameDirectoryAsync();
            return;
        }
        await RunLaunchFlowAsync(fromButton: true);
    }

    private void ForceStopButton_Click(object sender, RoutedEventArgs args)
    {
        if (PreferencesPane.IsOpen)
            return;
        ForceStopCurrentLaunch();
    }
}
