using System.Diagnostics;
using System.Runtime.InteropServices;
using LauncherVI.Engine;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.Windows.ApplicationModel.DynamicDependency;

namespace LauncherVI;

/// <summary>
/// 自定义入口（<c>DISABLE_XAML_GENERATED_MAIN</c>）。
/// <para>
/// 启动器改成框架依赖之后，机器上必须装有 Windows App Runtime 1.8；缺了的话 WinUI 会在
/// 启动阶段直接崩，用户看不到任何有用信息。这里在碰任何 WinUI 类型之前先查一次，
/// 缺了就弹一个小窗，问要不要现在打开下载页。
/// </para>
/// <para>
/// 同一个 exe 还兼「镜像控制台宿主」（<c>--console-host</c>，见 <see cref="ConsoleHostMode"/>）：
/// 那条分支在碰任何 WinUI 类型之前就返回，用的是这份自包含运行时。
/// </para>
/// <para>
/// 重复启动只唤起已有窗口并静默退出，不弹提示框，也不初始化第二套 XAML。
/// </para>
/// </summary>
public static class Program
{
    internal static LauncherRuntime Runtime { get; } = new(() => LauncherSettingsStore.Current, LauncherSettingsStore.Save);

    private const string RuntimeDownloadUrl =
        "https://aka.ms/windowsappsdk/1.8/1.8.260710003/windowsappruntimeinstall-x64.exe";

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length > 0 && args[0] == PluginWorker.Switch)
            return PluginWorker.Run(args);

        if (args.Length > 0 && args[0] == LauncherMemoryCleanup.Switch)
            return LauncherMemoryCleanup.RunHelper(args);

        // 控制台宿主分流：镜像控制台就是本 exe 的另一个实例（--console-host），
        // 这样它用的是这份自包含运行时，发布产物里不用再塞第二份 .NET。
        // 必须放在最前面 —— 只要碰过 WinUI/XAML（Application.Start 一个进程只能来一次），
        // 这个进程就再也回不到纯控制台了，引导缺运行时的分支也不该在这条路上跑。
        if (ConsoleHostMode.IsRequest(args))
            return ConsoleHostMode.Run(args);

        // 纯 stdio JSON-RPC 2.0 MCP 服务分流：零端口、零 WinUI/XAML 初始化，
        // 让任何 MCP 客户端都能通过 LauncherVI.exe --mcp 直接交互。
        if (Mcp.McpServerMode.IsRequest(args))
            return Mcp.McpServerMode.Run(Program.Runtime.Start, () => new(
                new SaveAccess(Program.Runtime.PortOperation, () => Program.Runtime.Settings),
                Program.Runtime.Jobs, Program.Runtime.Repositories, Program.Runtime.GameReady, ManagedSettings.Create()));

        if (LauncherWindowStartup.Prepare(args, out bool healthProbe) is int exitCode)
            return exitCode;

        if (args is ["--restore-upgrade-settings"])
            return RestoreUpgradeSettings();

#if !LAUNCHER_SELF_CONTAINED
        // 自包含产物把 Microsoft.WindowsAppRuntime.dll 摆在 exe 旁边，那就是它自己的运行时；
        // 这时候还去 Bootstrap 等于问系统再要一份并不需要的，系统没有就白弹一个「缺运行时」。
        // 编译期常量没传到主工程时（0.2.1.2 的包就是这样）靠这一条兜住。
        if (!File.Exists(Path.Combine(AppContext.BaseDirectory, "Microsoft.WindowsAppRuntime.dll")))
        {
            try
            {
                if (!Bootstrap.TryInitialize(Microsoft.WindowsAppSDK.Release.MajorMinor,
                        Microsoft.WindowsAppSDK.Release.VersionTag,
                        new PackageVersion(Microsoft.WindowsAppSDK.Runtime.Version.UInt64),
                        Bootstrap.InitializeOptions.None, out int error))
                    return healthProbe ? 2 : ReportMissingRuntime($"0x{error:X8}");
            }
            catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
            {
                return healthProbe ? 2 : ReportMissingRuntime(error.Message);
            }
        }
#endif

        return RunApp(healthProbe);
    }

    // Explicit local recovery only. Single-instance ownership and the install lock
    // have already been checked. This remains usable if WinUI cannot initialize.
    private static int RestoreUpgradeSettings()
    {
        var text = new LauncherText(System.Globalization.CultureInfo.CurrentUICulture);
        try
        {
            var preview = LauncherSettingsStore.PreviewUpgradeRestore();
            text.SetLanguage(preview.Language);
            const uint confirmDefaultNo = 0x04 | 0x30 | 0x100;
            if (ShowMessage(text.Get("upgradeRecoveryPrompt"), "Launcher VI", confirmDefaultNo) != 6)
                return 2;

            var registered = LauncherInstalledBuilds.Load();
            bool StillInstalled(InstalledPort port)
            {
                if (string.IsNullOrWhiteSpace(port.Exe) || Path.GetFileName(port.Exe) != port.Exe ||
                    !Path.IsPathFullyQualified(port.PortDir) || port.SizeBytes <= 0 ||
                    !registered.Any(item => item.Repo == port.Repo && item.Version == port.Version &&
                        item.Directory == port.PortDir && item.FileName == port.Exe && item.SizeBytes == port.SizeBytes))
                    return false;
                var executable = new FileInfo(Path.Combine(port.PortDir, port.Exe));
                return executable.Exists && executable.Length == port.SizeBytes &&
                    !executable.Attributes.HasFlag(FileAttributes.ReparsePoint) &&
                    !LauncherInstalledBuilds.HasPendingInstall(port.PortDir);
            }
            if (LauncherSettingsStore.RestoreUpgrade(preview, StillInstalled))
            {
                ShowMessage(text.Get("upgradeRecoveryDone"), "Launcher VI", 0x40);
                return 0;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or
            System.Text.Json.JsonException or ArgumentException or InvalidOperationException or NotSupportedException)
        {
            LauncherLog.Write("settings", $"升级设置恢复失败：{error.GetType().Name}");
        }
        ShowMessage(text.Get("upgradeRecoveryFailed"), "Launcher VI", 0x10);
        return 1;
    }

    // Keep WinUI type resolution out of Main until the framework is on the package graph.
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static int RunApp(bool healthProbe)
    {
        Exception? startupError = null;
        try
        {
            WinRT.ComWrappersSupport.InitializeComWrappers();
            Application.Start(p =>
            {
                // WinUI 自动生成的 Main 会做这一步，手写入口必须自己补上：
                // 没有它，所有 await 续体都落在工作线程上，之后碰 XAML 就是
                // RPC_E_WRONG_THREAD（0x8001010E），界面会整片黑掉。
                var context = new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread());
                SynchronizationContext.SetSynchronizationContext(context);
                try { new App(); }
                catch (Exception error) when (LauncherStartupRepair.IsMissingResource(error))
                {
                    // Keep the original exception if the WinRT callback wraps it.
                    startupError = error;
                    throw;
                }
            });
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            startupError ??= error;
        }

        // No XAML or Application.Current dependency in the recovery prompt.
        startupError = App.StartupResourceError ?? startupError;
        if (startupError is null)
            return 0;
        bool missingResource = LauncherStartupRepair.IsMissingResource(startupError);
        if (App.HandleUnhandledCrash(missingResource ? "xaml" : "appdomain", startupError, triggerRollbackIfPending: true)
            || healthProbe)
            return 1;
        if (missingResource)
            OfferInstallerRepair();
        else
            ShowMessage($"启动器启动失败：{startupError.Message}", "Launcher VI", 0x10);
        return 1;
    }

    private static void OfferInstallerRepair()
    {
        string language = System.Globalization.CultureInfo.CurrentUICulture.Name;
        try
        {
            if (Program.Runtime.Settings.Ui.Language is { Length: > 0 } selected)
                language = selected;
        }
        catch
        {
            // The settings store may be unavailable during early startup.
        }
        const uint yesNoWarningDefaultNo = 0x04 | 0x30 | 0x100;
        if (ShowMessage(LauncherStartupRepair.Prompt(language), "Launcher VI", yesNoWarningDefaultNo) != 6)
            return;
        try
        {
            Process.Start(new ProcessStartInfo(LauncherStartupRepair.DownloadPage) { UseShellExecute = true });
        }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            ShowMessage(LauncherStartupRepair.DownloadPage, "Launcher VI", 0x40);
        }
    }

    /// <summary>缺运行时：问一句，愿意就打开下载页。</summary>
    private static int ReportMissingRuntime(string state)
    {
        const uint okCancel = 0x00000001 | 0x00000040;
        string logPath = Path.Combine(LauncherPaths.DefaultDataDir, "prereq.log");
        int answer = ShowMessage(
            $"无法加载 Windows App Runtime 1.8（x64）。\n\n" +
            $"Windows App SDK 诊断：{state}\n\n" +
            "请安装或修复微软提供的 Windows App Runtime，再重新启动。\n" +
            "官方下载地址：\n\n" +
            $"{RuntimeDownloadUrl}\n\n补装记录：{logPath}\n\n现在就打开下载页吗？",
            "Launcher VI · 缺少运行时", okCancel);
        if (answer != 1)
            return 2;

        try
        {
            Process.Start(new ProcessStartInfo(RuntimeDownloadUrl) { UseShellExecute = true });
        }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            ShowMessage($"打不开浏览器，请手动下载：\n{RuntimeDownloadUrl}", "Launcher VI", 0x40);
        }

        return 2;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "MessageBoxW")]
    private static extern int MessageBox(IntPtr owner, string text, string caption, uint type);

    private static int ShowMessage(string text, string caption, uint type) =>
        MessageBox(IntPtr.Zero, text, caption, type);
}
