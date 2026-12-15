using LauncherVI.Engine;
using LauncherVI.Updates;

namespace LauncherVI;

/// <summary>在初始化 WinUI 之前决定哪个进程可以创建主窗口。</summary>
internal static class LauncherWindowStartup
{
    /// <returns>仅窗口宿主返回 null；其余进程直接返回对应退出码。</returns>
    internal static int? Prepare(string[] args, out bool healthProbe)
    {
        healthProbe = args.Length > 0 && args[0] == "--launchervi-health-v1";
        // 更新助手持有安装锁，直到新进程报告 READY。普通双击必须先等它释放，
        // 否则会在等待更新期间抢占互斥体，阻止新进程启动。
        string? installDir = healthProbe ? null : UpdateWatchdog.TryGetCurrentInstallDirectory();
        if (installDir is not null && !UpdateWatchdog.WaitForInstallLockRelease(installDir, TimeSpan.FromSeconds(15)))
        {
            LauncherLog.Warn("update", "检测到自更新事务仍在进行，本次启动已让位退出。");
            return 0;
        }

        // 报告 READY 的进程随后就是用户正在使用的客户端，必须一直持有窗口互斥体。
        if (LauncherSingleInstance.TryBecomeOwner())
        {
            // An interrupted installation can still be running the previous executable.
            // Only the owner may request recovery, before any XAML or cleanup is loaded.
            if (installDir is not null && UpdateWatchdog.TryReadPendingUpdate(installDir) is { RecoveryRequired: true })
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
}
