using System.Diagnostics;
using LauncherVI.Engine;
using LauncherVI.Plugins;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private PluginLaunchCoordinator? _launchCoordinator;
    private PluginLaunchCoordinator LaunchCoordinator => _launchCoordinator ??= new(() => _pluginHost, _settingsSession.Game);
    private LaunchSessions Sessions => LaunchCoordinator.Sessions;

    private Process? _gameProcess => Sessions.Current;
    private bool AnyGameRunning => Sessions.AnyRunning(LauncherProcess.IsRunningNoPump);
    private LaunchSessionInfo? _pluginSession => Sessions.Plugin;

    // End every subscription before plugin shutdown. Running games keep their own exit owners.
    private void EndPluginSessionIfOpen() => Sessions.EndObservation();

    private Task<LaunchSessions.Attempt> BeginPluginLaunchAsync(LaunchPlan plan, string repositoryId,
        string repositoryVersion, Action<string>? log = null, bool recovery = false, GpuAdapter? recoveryGpu = null, CancellationToken token = default)
        => LaunchCoordinator.BeginAsync(plan, repositoryId, repositoryVersion, log, recovery, recoveryGpu, () =>
        {
            if (!_closed)
                ShowLauncherNotice("plugins.handoff", _text.Get("pluginHandoffTitle"), _text.Get("pluginHandoffPending"));
        }, token);
}
