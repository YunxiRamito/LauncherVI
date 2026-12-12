using Microsoft.UI.Xaml;

namespace LauncherVI;

public partial class App : Application
{
    private static int _unhandledCrashOccurred;
    private static int _rollbackLaunched;
    private static Exception? _lastReportedException;

    private Window? _window;

    internal static bool HasUnhandledCrashOccurred => Volatile.Read(ref _unhandledCrashOccurred) != 0;

    public App()
    {
        InitializeComponent();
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

    private static bool TryHandlePendingBootCrashLimit()
    {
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
                return false;

            if (Interlocked.Exchange(ref _rollbackLaunched, 1) != 0)
                return true;

            string reason = $"boot-crash-limit-exceeded ({pending.BootAttempts}/{pending.MaxCrashBoots})";
            Engine.LauncherLog.Warn("update",
                $"版本 {pending.NewVersion} 连续 {pending.BootAttempts} 次未通过启动观察期（上限 {pending.MaxCrashBoots}），立即触发自动回退至 {pending.PreviousVersion}");
            if (Updates.UpdateHelperLauncher.TryLaunchPendingRollbackSync(installDir, reason))
                return true;

            Engine.LauncherLog.Error("update", "触发自动回退失败：无法拉起 UpdateHelper --rollback-pending");
            return false;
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
        Engine.LauncherRuntime.Start();
        // 设置收根 · 步 2：把旧位置的 UI 设置（外观 / 连接 / 卡片 / 托盘）搬进数据目录。
        // 幂等：状态文件读到 settingsLayout=2 就直接返回；失败不写状态，下次启动重试。
        Engine.SettingsLayoutMigrator.EnsureCurrentLayout();
        bool isProtocol = LauncherProtocol.TryGetRequest(args.Arguments, Environment.GetCommandLineArgs(), out var protocolRequest);
        // 互斥体在每次启动时都要争取，不能只在带协议参数时争：窗口宿主必须是「持有互斥体
        // 的那个进程」，否则普通启动的实例不持有它，后到的 ramirinkovi://account 会误判
        // 没有实例在跑，照样开出第二个主窗口、两套进程内登录态。
        if (!LauncherSingleInstance.TryBecomeOwner())
        {
            // 已有实例持有窗口：把激活交给它。没有协议参数时按「打开窗口」处理，
            // 这样重复双击启动器也只会前置原窗口，不会出现两个主界面。
            var requested = isProtocol ? protocolRequest : LauncherProtocolRequest.Open;
            if (!LauncherSingleInstance.TrySendRequest(requested))
                Engine.LauncherLog.Write("protocol", "已有实例在运行，但激活投递超时。");
            else
                LauncherProtocol.TryReturnToRunningWindow();
            Exit();
            return;
        }

        // 启动观察期检查：跳过自更新首次 --launchervi-health-v1 探测本身，
        // 仅在后续正常启动发现前几次未达稳定观察期便退出/崩溃超限时立即触发自动回退。
        if (!MainWindow.IsUpdateHealthProbeActive() && TryHandlePendingBootCrashLimit())
        {
            Exit();
            return;
        }

        LauncherProtocol.EnsureCurrentUserRegistration();
        var window = new MainWindow();
        _window = window;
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
