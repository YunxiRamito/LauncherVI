using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using LauncherVI.Engine;
using LauncherVI.Updates;

namespace LauncherVI;

/// <summary>在初始化 WinUI 之前决定哪个进程可以创建主窗口。</summary>
internal static class LauncherWindowStartup
{
    /// <returns>仅窗口宿主返回 null；其余进程直接返回对应退出码。</returns>
    internal static int? Prepare(string[] args, out bool healthProbe,
        Func<string, string?>? readVersion = null, Func<ProcessStartInfo, bool>? startProcess = null)
    {
        healthProbe = args.Length > 0 && args[0] == "--launchervi-health-v1";
        // 更新助手持有安装锁，直到新进程报告 READY。普通双击必须先等它释放，
        // 否则会在等待更新期间抢占互斥体，阻止新进程启动。
        string? installDir = healthProbe ? null : UpdateWatchdog.TryGetCurrentInstallDirectory();
        bool waited = false;
        if (installDir is not null && !UpdateWatchdog.WaitForInstallLockRelease(installDir, TimeSpan.FromSeconds(15), out waited))
        {
            LauncherLog.Warn("update", "检测到自更新事务仍在进行，本次启动已让位退出。");
            return 0;
        }

        // The CLR can map this assembly before Main observes the install lock.
        // Check the binaries only after contention or a different pending build.
        // Restart before claiming the mutex, preserving any protocol invocation.
        var pending = installDir is null ? null : UpdateWatchdog.TryReadPendingUpdate(installDir);
        if (installDir is not null && pending?.RecoveryRequired != true &&
            (waited || (pending is not null && pending.NewVersion != LauncherBuildInfo.Version)))
        {
            if (RestartIfChanged(installDir, args, readVersion, startProcess) is int result)
                return result;
        }

        // 报告 READY 的进程随后就是用户正在使用的客户端，必须一直持有窗口互斥体。
        if (LauncherSingleInstance.TryBecomeOwner())
        {
            // An interrupted installation can still be running the previous executable.
            // Only the owner may request recovery, before any XAML or cleanup is loaded.
            if (installDir is not null && pending is { RecoveryRequired: true })
            {
                if (UpdateHelperLauncher.TryLaunchPendingRollbackSync(installDir, "interrupted-update"))
                    return 0;
                LauncherLog.Error("update", "无法启动中断更新的恢复助手，已保留恢复点并停止加载。");
                return 1;
            }
            if (installDir is not null)
                UpdateWatchdog.CleanupReplacedArtifacts(installDir);
            return null;
        }

        if (healthProbe)
        {
            // 不能让其他进程代报健康，直接向更新助手报告失败。
            LauncherLog.Warn("update", "已有启动器持有主窗口，更新后的进程无法接管。");
            return 1;
        }

        bool isProtocol = LauncherProtocol.TryGetRequest(null, Environment.GetCommandLineArgs(), out var protocolRequest);
        var request = isProtocol ? protocolRequest : LauncherProtocolRequest.Open;
        // 主窗口收到 Open 后会从托盘或最小化状态恢复并前置。只有管道未应答时
        // 才从当前进程尝试唤起同路径窗口，避免重复抢焦点。
        if (!LauncherSingleInstance.TrySendRequest(request, isProtocol ? 6000 : 3000))
        {
            LauncherLog.Write("protocol", "已有实例在运行，但激活投递超时。");
            if (request.Activation != LauncherProtocolActivation.ReloadSettings)
                LauncherProtocol.TryReturnToRunningWindow();
        }
        return 0;
    }

    private static int? RestartIfChanged(string install, string[] args,
        Func<string, string?>? readVersion, Func<ProcessStartInfo, bool>? startProcess)
    {
        try
        {
            if (!StringComparer.OrdinalIgnoreCase.Equals(UpdateWatchdog.TryGetCurrentInstallDirectory(), install))
                throw new IOException("Installation directory changed.");
            readVersion ??= static file => FileVersionInfo.GetVersionInfo(file).FileVersion;
            string exe = Path.Combine(install, "LauncherVI.exe");
            string? version = readVersion(exe);
            // Verify both files agree. Restarting an inconsistent installation would loop.
            if (!Version.TryParse(version, out var parsed) || parsed.Revision < 0 ||
                version != readVersion(Path.Combine(install, "LauncherVI.dll")))
                throw new IOException("Installation version mismatch.");
            if (version == LauncherBuildInfo.Version)
                return null;

            var start = new ProcessStartInfo(exe) { WorkingDirectory = install, UseShellExecute = false };
            foreach (string arg in args) start.ArgumentList.Add(arg);
            if (startProcess is not null) return startProcess(start) ? 0 : 1;
            using var process = Process.Start(start);
            return process is null ? 1 : 0;
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or Win32Exception or
            UnauthorizedAccessException or ArgumentException or System.Security.SecurityException)
        {
            LauncherLog.Warn("update", $"更新后无法确认或启动磁盘版本，已停止加载旧界面：{error.GetType().Name}");
            return 1;
        }
    }
}
