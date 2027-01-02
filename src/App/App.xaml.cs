using Microsoft.UI.Xaml;

namespace LauncherVI;

public partial class App : Application
{
    private static string SkinEditorPath()
    {
        string? directory = Environment.GetEnvironmentVariable("LAUNCHER_APPEARANCE_DIR");
        const string name = "skin-layouts.json";
        return !string.IsNullOrEmpty(directory) && Path.IsPathFullyQualified(directory)
            ? Path.Combine(directory, name) : Engine.LauncherSettingsPaths.Current(name);
    }

    internal static void RecoverWorkshop()
    {
        LauncherWorkshopRegistry.Default().AdoptLegacyExtras();
        _ = Task.Run(() => LauncherWorkshopStore.RecoverModRecords());
        Engine.DownloadPackageCache.StartCleanup();
    }

    private static bool CanCleanDownloads()
    {
        var network = LauncherOnlineStatus.Current;
        return network.Mode != OnlineMode.Offline && !network.Failures.Any(feature =>
            feature is OnlineFeature.Workshop or OnlineFeature.Repository or OnlineFeature.Dependencies or OnlineFeature.Downloads);
    }

    private static void InvalidateOfflineCatalogs()
    {
        if (CanCleanDownloads()) return;
        // A reconnect must not revive an obsolete list or a pending response from the previous session.
        Engine.DownloadPackageCache.BeginWorkshopCatalog()([]);
        Engine.DownloadPackageCache.BeginRepositoryCatalog()([]);
    }

    private static int _unhandledCrashOccurred;
    private static int _rollbackLaunched;
    private static Exception? _lastReportedException;

    private Window? _window;

    internal static bool HasUnhandledCrashOccurred => Volatile.Read(ref _unhandledCrashOccurred) != 0;
    internal static Exception? StartupResourceError { get; private set; }

    private readonly bool _widgetWorker;
    public App() : this(false) { }

    internal App(bool widgetWorker)
    {
        _widgetWorker = widgetWorker;
#if DEBUG
        // The dotnet host lives outside the app folder, so its default resource index is unrelated.
        if (string.Equals(System.IO.Path.GetFileName(Environment.ProcessPath), "dotnet.exe", StringComparison.OrdinalIgnoreCase))
            ResourceManagerRequested += (_, args) => args.CustomResourceManager =
                new Microsoft.Windows.ApplicationModel.Resources.ResourceManager(
                    System.IO.Path.Combine(AppContext.BaseDirectory, "LauncherVI.pri"));
#endif
        try { InitializeComponent(); }
        catch (Exception error) when (LauncherStartupRepair.IsMissingResource(error))
        {
            // Finish constructing the Application so OnLaunched can exit the native
            // message loop without launching a window or signaling a healthy update.
            StartupResourceError = error;
            return;
        }
        if (_widgetWorker) return;
        UnhandledException += (_, args) =>
        {
            HandleUnhandledCrash("xaml", args.Exception, triggerRollbackIfPending: true);
        };

        // 0xC000027B (stowed exception) bypasses Application.UnhandledException when the
        // fault happens off the UI thread, so the domain-level hooks are the only place
        // that can record those. They run too late to recover, but the log names the cause.
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            HandleUnhandledCrash("appdomain", args.ExceptionObject as Exception, triggerRollbackIfPending: true);
        };
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            HandleUnhandledCrash("unobserved", args.Exception, triggerRollbackIfPending: false);
        };
    }

    internal static bool HandleUnhandledCrash(string source, Exception? error, bool triggerRollbackIfPending)
    {
        if (triggerRollbackIfPending)
            Interlocked.Exchange(ref _unhandledCrashOccurred, 1);

        LogCrash(source, error);

        string? installDir = Updates.UpdateWatchdog.TryGetCurrentInstallDirectory();
        Updates.PendingUpdateRecord? pending = installDir is not null
            ? Updates.UpdateWatchdog.TryReadPendingUpdateForVersion(installDir, LauncherBuildInfo.Version)
            : null;
        bool willRollback = triggerRollbackIfPending && installDir is not null && pending is not null;

        try
        {
            bool duplicate = error is not null && ReferenceEquals(error, Volatile.Read(ref _lastReportedException));
            if (!duplicate)
            {
                if (error is not null)
                    Volatile.Write(ref _lastReportedException, error);

                string selectedRepo = string.Empty;
                string locale = System.Globalization.CultureInfo.CurrentUICulture.Name;
                var extraPrivateRoots = new List<string>();
                try
                {
                    var settings = Program.Runtime.Settings;
                    selectedRepo = settings.Ui.SelectedRepo;
                    if (!string.IsNullOrWhiteSpace(settings.Ui.Language))
                        locale = settings.Ui.Language;
                    if (!string.IsNullOrWhiteSpace(settings.GameDir)) extraPrivateRoots.Add(settings.GameDir);
                    if (!string.IsNullOrWhiteSpace(settings.DeployRoot)) extraPrivateRoots.Add(settings.DeployRoot);
                    if (!string.IsNullOrWhiteSpace(settings.ShaderRoot)) extraPrivateRoots.Add(settings.ShaderRoot);
                    if (!string.IsNullOrWhiteSpace(settings.Saves.Dir)) extraPrivateRoots.Add(settings.Saves.Dir);
                    if (!string.IsNullOrWhiteSpace(settings.Saves.BackupDir)) extraPrivateRoots.Add(settings.Saves.BackupDir);
                }
                catch
                {
                    // Settings may be unavailable during early startup faults.
                }

                string? updateHelperLogPath = installDir is not null
                    ? Updates.UpdateWatchdog.GetUpdateHelperLogPath(installDir)
                    : null;

                Engine.LauncherCrashReporter.WriteCrashReceipt(
                    appVersion: LauncherBuildInfo.Version,
                    source: source,
                    exception: error,
                    selectedRepo: selectedRepo,
                    locale: locale,
                    wasRollback: willRollback,
                    rollbackFromVersion: willRollback ? pending?.NewVersion : null,
                    rollbackToVersion: willRollback ? pending?.PreviousVersion : null,
                    updateHelperLogPath: updateHelperLogPath,
                    extraPrivateRoots: extraPrivateRoots);
            }
        }
        catch
        {
            // Receipt capture must never block or re-throw inside crash handlers.
        }

        if (willRollback && installDir is not null && pending is not null
            && Interlocked.Exchange(ref _rollbackLaunched, 1) == 0)
        {
            string reason = $"{source}: {error?.GetType().Name ?? "UnhandledCrash"}: {error?.Message ?? string.Empty}";
            if (Updates.UpdateHelperLauncher.TryLaunchPendingRollbackSync(installDir, reason))
            {
                try
                {
                    Engine.LauncherLog.Warn("update",
                        $"观察期内捕获未处理崩溃（{source}），已拉起自动回退：{pending.NewVersion} -> {pending.PreviousVersion}");
                }
                catch { }
                return true;
            }
        }

        return false;
    }

    private static bool TryHandlePendingBootCrashLimit(out Updates.PendingUpdateRecord? attempt)
    {
        attempt = null;
        try
        {
            string? installDir = Updates.UpdateWatchdog.TryGetCurrentInstallDirectory();
            if (installDir is null)
                return false;

            if (!Updates.UpdateWatchdog.TryRecordStartupAttempt(
                    installDir, LauncherBuildInfo.Version, out var pending, out bool exceededLimit)
                || pending is null)
            {
                return false;
            }

            Engine.LauncherLog.Write("update",
                $"启动观察期：版本 {pending.NewVersion} 第 {pending.BootAttempts}/{pending.MaxCrashBoots} 次启动");

            if (!exceededLimit)
            {
                attempt = pending;
                return false;
            }

            if (Interlocked.Exchange(ref _rollbackLaunched, 1) != 0)
                return true;

            string reason = $"boot-crash-limit-exceeded ({pending.BootAttempts}/{pending.MaxCrashBoots})";
            Engine.LauncherLog.Warn("update",
                $"版本 {pending.NewVersion} 连续 {pending.BootAttempts} 次未通过启动观察期（上限 {pending.MaxCrashBoots}），立即触发自动回退至 {pending.PreviousVersion}");
            if (Updates.UpdateHelperLauncher.TryLaunchPendingRollbackSync(installDir, reason))
                return true;

            Engine.LauncherLog.Error("update", "触发自动回退失败：无法拉起 UpdateHelper --rollback-pending");
            // Keep the pending record and stop before promoting or launching the possibly broken build.
            return true;
        }
        catch (Exception error)
        {
            try { Engine.LauncherLog.Warn("update", $"启动观察期检查异常：{error.GetType().Name}: {error.Message}"); }
            catch { }
            return false;
        }
    }

    private static void LogCrash(string source, Exception? error)
    {
        try
        {
            string thread = Environment.CurrentManagedThreadId.ToString(System.Globalization.CultureInfo.InvariantCulture);
            Engine.LauncherLog.Error($"crash:{source}", $"thread={thread} {error}");
        }
        catch
        {
            // Logging must never mask the original failure.
        }
    }

    private readonly ThreadLocal<SemaphoreSlim> _dialogs = new(() => new(1, 1));

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        if (_widgetWorker) return;
        if (StartupResourceError is null)
        {
            try
            {
                LaunchWindow(args);
                return;
            }
            catch (Exception error) when (LauncherStartupRepair.IsMissingResource(error))
            {
                StartupResourceError = error;
            }
        }
        Exit();
    }

    private void LaunchWindow(LaunchActivatedEventArgs args)
    {
        Program.Runtime.Start();
        // 设置收根 · 步 2：把旧位置的 UI 设置（外观 / 连接 / 卡片 / 托盘）搬进数据目录。
        // 幂等：状态文件读到 settingsLayout=2 就直接返回；失败不写状态，下次启动重试。
        Engine.SettingsLayoutMigrator.EnsureCurrentLayout();
        bool isProtocol = LauncherProtocol.TryGetRequest(args.Arguments, Environment.GetCommandLineArgs(), out var protocolRequest);
        // 单实例判定和重复启动的静默转发已经在 Program.Main 里做完：能走到
        // OnLaunched 的进程一定已经持有窗口宿主互斥体，这里不再重复竞争。

        // 启动观察期检查：跳过自更新首次 --launchervi-health-v1 探测本身，
        // 仅在后续正常启动发现前几次未达稳定观察期便退出/崩溃超限时立即触发自动回退。
        Updates.PendingUpdateRecord? attempt = null;
        if (!UpdateHealth.IsUpdateHealthProbeActive() && TryHandlePendingBootCrashLimit(out attempt))
        {
            Exit();
            return;
        }

        LauncherProtocol.EnsureCurrentUserRegistration();
        // Bind before the normal recovery and the delayed post-update health confirmation alike.
        Engine.DownloadPackageCache.AllowCleanup = CanCleanDownloads;
        Engine.DownloadPackageCache.ProtectedPackages = static () => LauncherWorkshopRegistry.Default()
            .ReadInventory().Where(record => record.SourceType == "local").Select(record => record.Sha256);
        LauncherOnlineStatus.Changed += InvalidateOfflineCatalogs;
        if (!UpdateHealth.IsUpdateHealthProbeActive())
            App.RecoverWorkshop();
        var preferences = new PreferenceAccess(() => LauncherAccountClient.CurrentSession, () => LauncherOnlineStatus.AccountRouting,
                () => LauncherOnlineStatus.Current, () => LauncherOnlineStatus.NetworkToken,
                () => { var site = LauncherConnectionRuntime.SiteRouteDecision; return (site.EffectiveSource, site.Automatic); },
                LauncherAccountClient.GetPreferencesAsync, LauncherAccountClient.SavePreferencesAsync);
        var window = new MainWindow(
            new(() => Program.Runtime.Settings, Engine.LauncherSettingsStore.ReloadLive,
                Engine.LauncherSettingsStore.TryCommit, Engine.LauncherSettingsChanges.PersistSaveSelection,
                () => Engine.LauncherSettingsStore.Load(persistMigration: false).DiskRevision),
            new(() => LauncherData.ServiceOrigin("LAUNCHER_TRAFFIC_ORIGIN", "https://vi.ramirinko.top"),
                LauncherBuildInfo.DisplayVersion, LauncherData.Json, LauncherData.RequestAsync, LauncherData.GetPublicAsync),
            new(LauncherConfiguration.FetchAsync, LauncherData.GetAsync),
            owner => new(LauncherWidgetSettingsStore.Load, () => LauncherWidgetSettingsStore.ResetPositions(out _),
                error => owner.Report("widgets.settings", error)),
            new(() => LauncherDashboardCardsPreferences.Load(), LauncherDashboardCardsClient.FetchAsync),
            new(LauncherSingleInstance.NotificationProbe, LauncherSingleInstance.RunServerAsync),
            (network, token) => Engine.LauncherNotices.FetchAsync(network.CreateHandler(LauncherNetworkScope.PublicWebsite), token),
            Engine.LauncherUpdates.CheckAsync,
            lifetime => new((repo, logo, token) => Engine.LauncherIcons.EnsureAsync(repo, logo,
                Program.Runtime.Settings.Cloud.DashboardUrl, token), lifetime, repo => Engine.LauncherIcons.Resolve(repo)),
            () => LauncherTrayPreferences.CloseAction(), action => LauncherTrayPreferences.SaveCloseAction(action),
            () => Ai.LauncherAiSettingsStore.Load().ShowHomeQuickButton, () => LauncherUninstallRegistry.SyncDisplayVersion(),
            update => new(update, UpdateHealth.IsUpdateHealthProbeActive(),
                token => UpdateHealth.ReportUpdateHealthIfRequestedAsync(token, RecoverWorkshop),
                (probe, token) => UpdateMaintenance.PromoteAsync(probe, () => HasUnhandledCrashOccurred, token),
                () => HasUnhandledCrashOccurred, UpdateMaintenance.ConfigureFeed, UpdateMaintenance.ReclaimAsync),
            () => Engine.LauncherPaths.DataDir,
            () => Path.Combine(Engine.LauncherPaths.DataDir, "run-history.json"),
            new(() => Engine.LauncherHttpAccess.Client, () => Path.Combine(Engine.LauncherPaths.CacheDir, "theme-packs")),
            new(SkinEditorPath, Engine.LauncherPaths.WriteAllTextAtomic),
            new(Path.Combine(Engine.LauncherPaths.DataDir, "launcher-notices.seen"),
                Engine.LauncherPaths.WriteAllTextAtomic, error => Engine.LauncherLog.Write("notices", $"公告历史读写失败：{error.GetType().Name}")),
            LauncherWindowBoundsStore.Load, LauncherWindowBoundsStore.Save,
            ManagedSettings.Create(), new LaunchRecovery(WorkshopRunInventory.Read),
            new Engine.CrashDumpMaintenance(() => Engine.LauncherInstalledBuilds.Load().Select(b => b.FileName)),
            (module, changed) => new ModStatusQuery(LauncherWorkshopStore.LoadDeployedBuilds,
                () => LauncherWorkshopRegistry.Default().ReadInventory(),
                check => _ = module.RunAsync("mod.entry", () => Task.Run(check, module.Token)),
                module.Token, () => module.TryRun("mod.changed", changed)),
            new(Engine.LauncherSettingsChanges.MarkPipelineWarmed, Engine.LauncherSettingsChanges.SetPrecompileUnsupported,
                Engine.LauncherSettingsStore.TryRecordLaunch,
                Engine.LauncherSettingsStore.RecordLaunchedDirectory, Engine.LauncherSettingsChanges.SaveCustomRepository,
                Engine.LauncherSettingsChanges.EditExtras),
            new(Engine.LauncherSettingsChanges.SetUpdateMode, Engine.LauncherSettingsChanges.SetUpdateSource,
                Engine.LauncherSettingsChanges.SkipLauncherVersion),
            new(Engine.LauncherSettingsStore.RetryScoutWithdrawal, Engine.LauncherSettingsStore.CommitScoutChoice,
                Engine.LauncherSettingsChanges.EditScoutSync, LauncherTelemetryClient.UpdateStarScoutConsentAsync,
                LauncherBenchmarkCollector.GetHardwareSpec, LauncherTelemetryClient.ReportHardwareAsync),
            new(Program.Runtime.GameExePath, path => Engine.LauncherSettingsChanges.SelectGameDirectory(Program.Runtime.Settings, path)),
            new(Program.Runtime.Repositories,
                new(() => LauncherOnlineStatus.Current.Mode == OnlineMode.Offline,
                    token => Task.Run(() => Engine.LauncherRepositoryContractCache.LoadOffline(), token),
                    (current, token) => LaunchCatalog.FetchAsync(Engine.LauncherHttpAccess.Client, current, token)),
                token => new Engine.RepositoryDownloader(Engine.LauncherHttpAccess.Client).FetchCatalogAsync(token),
                () => Program.Runtime.Catalog, Program.Runtime.AdapterFor, Program.Runtime.RegisterInstalledPort,
                port => Engine.LauncherSettingsStore.SaveInstallation(port),
                new(Program.Runtime.UpdateCoordinator.AcquireRepoWriteLockAsync, () => Program.Runtime.Settings,
                    Engine.LauncherSettingsStore.InstalledVersionsForUpdate, Engine.LauncherSettingsStore.TryCommit,
                    Program.Runtime.AdapterFor, Program.Runtime.RegisterInstalledPort)),
            Program.Runtime.PortOperation, Program.Runtime.UpdateCoordinator, Program.Runtime.Jobs, _dialogs.Value!,
            preferences, new(preferences, LauncherAccountClient.GetPersonalCenterUriAsync,
                LauncherAccountClient.OpenAuthorizationPageAsync),
            new(preferences.Session, preferences.Network, () => LauncherOnlineStatus.AccountsDisabled,
                LauncherAccountClient.SignInAsync, LauncherAccountClient.OpenAuthorizationPageAsync,
                LauncherAccountClient.RevokeAsync, AccountRestore.RunAsync),
            new(() => LauncherOnlineStatus.Current, preferences.Network, LauncherOnlineStatus.SetManualOffline,
                LauncherOnlineStatus.TryBeginReconnect, token => LauncherConnectionRuntime.RecheckSiteRoutesAsync(token, force: true)),
            LauncherOnlineStatus.ForWindow(),
            () => new System.Net.Http.HttpClient(OnlineOperation.Guard(LauncherConnectionHttp.CreateHandler(
                LauncherConnectionRuntime.Settings, LauncherNetworkScope.PublicWebsite))) { Timeout = Timeout.InfiniteTimeSpan },
            new(preferences.Session, LauncherAccountClient.AccessTokenFor, LauncherAccountClient.TryForgetToken,
                LauncherAccountClient.RenewWithOutcomeAsync, LauncherAccountClient.RenewalLeadTime));
        _window = window;
        window.Closed += (_, _) => LauncherOnlineStatus.Changed -= InvalidateOfflineCatalogs;
        if (attempt is { } boot && Updates.UpdateWatchdog.TryGetCurrentInstallDirectory() is { } install)
        {
            window.Closed += (_, _) =>
            {
                if (!HasUnhandledCrashOccurred && Updates.UpdateWatchdog.TryRecordCleanExit(install, boot))
                    Engine.LauncherLog.Write("update", "观察期内正常关闭，本次启动不记为失败。");
            };
        }
        string icon = System.IO.Path.Combine(AppContext.BaseDirectory, "assets", "launcher-vi.ico");
        if (System.IO.File.Exists(icon))
            window.AppWindow.SetIcon(icon);
        if (isProtocol)
            window.HandleProtocolRequest(protocolRequest);

        window.Activate();
        window.InitializeTrayIcon();
    }

    /// <summary>The main window's HWND, needed by the file and folder pickers.</summary>
    internal static nint MainWindowHandle()
    {
        if (Current is not App app || app._window is null)
            return IntPtr.Zero;
        return WinRT.Interop.WindowNative.GetWindowHandle(app._window);
    }
}
