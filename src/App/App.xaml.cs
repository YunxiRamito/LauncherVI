using Microsoft.UI.Xaml;

namespace LauncherVI;

public partial class App : Application
{
    internal static void RecoverWorkshop()
    {
        LauncherWorkshopRegistry.Default().AdoptLegacyExtras();
        _ = Task.Run(() => LauncherWorkshopStore.RecoverModRecords());
        Engine.DownloadPackageCache.StartCleanup();
    }

    private static int _unhandledCrashOccurred;
    private static int _rollbackLaunched;
    private static Exception? _lastReportedException;

    private Window? _window;

    internal static bool HasUnhandledCrashOccurred => Volatile.Read(ref _unhandledCrashOccurred) != 0;
    internal static Exception? StartupResourceError { get; private set; }

    public App()
    {
        try { InitializeComponent(); }
        catch (Exception error) when (LauncherStartupRepair.IsMissingResource(error))
        {
            // Finish constructing the Application so OnLaunched can exit the native
            // message loop without launching a window or signaling a healthy update.
            StartupResourceError = error;
            return;
        }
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
                    var settings = Engine.LauncherRuntime.Settings;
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

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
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
        Engine.LauncherRuntime.Start();
        // 设置收根 · 步 2：把旧位置的 UI 设置（外观 / 连接 / 卡片 / 托盘）搬进数据目录。
        // 幂等：状态文件读到 settingsLayout=2 就直接返回；失败不写状态，下次启动重试。
        Engine.SettingsLayoutMigrator.EnsureCurrentLayout();
        bool isProtocol = LauncherProtocol.TryGetRequest(args.Arguments, Environment.GetCommandLineArgs(), out var protocolRequest);
        // 单实例判定和重复启动的静默转发已经在 Program.Main 里做完：能走到
        // OnLaunched 的进程一定已经持有窗口宿主互斥体，这里不再重复竞争。

        // 启动观察期检查：跳过自更新首次 --launchervi-health-v1 探测本身，
        // 仅在后续正常启动发现前几次未达稳定观察期便退出/崩溃超限时立即触发自动回退。
        Updates.PendingUpdateRecord? attempt = null;
        if (!MainWindow.IsUpdateHealthProbeActive() && TryHandlePendingBootCrashLimit(out attempt))
        {
            Exit();
            return;
        }

        LauncherProtocol.EnsureCurrentUserRegistration();
        if (!MainWindow.IsUpdateHealthProbeActive())
            App.RecoverWorkshop();
        var window = new MainWindow();
        _window = window;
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

    internal static MainWindow? LauncherWindow => (Current as App)?._window as MainWindow;

    /// <summary>The main window's HWND, needed by the file and folder pickers.</summary>
    internal static nint MainWindowHandle()
    {
        if (Current is not App app || app._window is null)
            return IntPtr.Zero;
        return WinRT.Interop.WindowNative.GetWindowHandle(app._window);
    }
}
