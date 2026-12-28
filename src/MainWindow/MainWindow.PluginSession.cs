using System.Diagnostics;
using LauncherVI.Engine;
using LauncherVI.Plugins;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private LaunchSessions? _sessions;
    private LaunchSessions Sessions => _sessions ??= new(TimeProvider.System,
        info => NotifyPlugin(() => _pluginHost?.NotifyLaunching(info)),
        info => NotifyPlugin(() => _pluginHost?.NotifyStarted(info)),
        exit => NotifyPlugin(() => _pluginHost?.NotifyExited(exit)),
        change => NotifyPlugin(() => _pluginHost?.NotifyProcess(change)));

    private Process? _gameProcess => Sessions.Current;
    private LaunchSessionInfo? _pluginSession => Sessions.Plugin;

    private static void NotifyPlugin(Action notify)
    {
        try { notify(); }
        catch (Exception error) { LauncherLog.Write("plugins", $"启动会话通知失败：{error.Message}"); }
    }

    // End every subscription before plugin shutdown. Running games keep their own exit owners.
    private void EndPluginSessionIfOpen() => Sessions.EndObservation();

    private async Task<LaunchSessions.Attempt> BeginPluginLaunchAsync(LaunchPlan plan, string repositoryId,
        string repositoryVersion, Action<string>? log = null, bool recovery = false, GpuAdapter? recoveryGpu = null)
    {
        Sessions.ClosePlugin();
        var host = _pluginHost;
        if (host is not null)
        {
            try
            {
                foreach (string note in host.ApplyMods(plan, repositoryId, repositoryId, repositoryVersion))
                    log?.Invoke(note);
            }
            catch (Exception error) { LauncherLog.Write("plugins", $"应用插件配置失败：{error.Message}"); }
        }

        if (recovery)
            LauncherLarpLaunch.ApplyRecoveryLimits(plan, recoveryGpu);

        var attempt = Sessions.Begin(new LaunchSessionInfo
        {
            RepositoryId = repositoryId,
            Executable = plan.Exe,
            Arguments = plan.Args.ToArray(),
            WorkingDirectory = plan.Workdir,
            Environment = new Dictionary<string, string>(plan.Env, StringComparer.Ordinal),
        }, recovery);
        if (host is null) return attempt;
        try
        {
            var observers = host.Plugins.Where(p => p.Enabled)
                .Select(p => p.LaunchNotifications?.Handoff).OfType<ILaunchHandoffObserver>().ToArray();
            if (observers.Length > 0 && !await PluginLaunchHandoff.ReleaseAsync(observers))
            {
                log?.Invoke("插件未确认释放离线资源，游戏将继续启动。");
                if (!_closed && attempt.IsVisible)
                    ShowLauncherNotice("plugins.handoff", _text.Get("pluginHandoffTitle"), _text.Get("pluginHandoffPending"));
            }
        }
        catch (Exception error)
        {
            LauncherLog.Write("plugins", $"启动通知失败：{error.Message}");
        }
        return attempt;
    }
}
