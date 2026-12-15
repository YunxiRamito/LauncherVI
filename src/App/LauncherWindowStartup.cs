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
            if (installDir is not null)
                UpdateWatchdog.CleanupReplacedArtifacts(installDir);
            return null;
        }

        if (healthProbe)
        {
            // 不能让其他进程代报健康，也不能让更新助手卡在重复启动弹窗上。
            LauncherLog.Warn("update", "已有启动器持有主窗口，更新后的进程无法接管。");
            return 1;
        }

        bool isProtocol = LauncherProtocol.TryGetRequest(null, Environment.GetCommandLineArgs(), out var protocolRequest);
        var request = isProtocol ? protocolRequest : LauncherProtocolRequest.Open;
        // 普通重复启动的激活包很小，等 6 秒才弹框太迟钝；协议回调继续给足 6 秒。
        bool delivered = LauncherSingleInstance.TrySendRequest(request, isProtocol ? 6000 : 3000);
        if (delivered)
        {
            LauncherProtocol.TryReturnToRunningWindow();
            LauncherLog.Write("app", "已有启动器在运行：已请求它显示窗口，本实例退出。");
        }
        else
        {
            LauncherLog.Write("protocol", "已有实例在运行，但激活投递超时。");
            LauncherLog.Write("app", "已有启动器在运行：无法通知它前置窗口，本实例退出。");
        }

        // 协议回调（浏览器点链接）静默转发即可；普通再启动一次才需要说明「为什么又退出来了」。
        if (!isProtocol)
            LauncherDuplicateNotice.Show(delivered);
        return 0;
    }
}
