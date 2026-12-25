using System.Diagnostics;
using LauncherVI.Engine;
using LauncherVI.Plugins;

namespace LauncherVI;

/// <summary>
/// One place that keeps the plugin launch bookkeeping honest.
///
/// The contract promises <see cref="IModProvider.Contribute"/> before every launch and
/// <see cref="ILaunchObserver"/> for every start and stop. Before this helper each launch path
/// did its own thing: the main flow notified all three phases, the custom-repository flow
/// notified none of them (but still produced an exit), and the Series S / Larp retries produced
/// an start and an exit without a matching "launching". Plugins that keep a state machine ended
/// up permanently "running".
/// </summary>
public sealed partial class MainWindow
{
    /// <summary>The launch plugins were told about, while it is still open.</summary>
    private LaunchSessionInfo? _pluginSession;

    /// <summary>
    /// Runs the mod pipeline and tells plugins a launch is starting.
    ///
    /// Returns the session so the caller can hand it to <see cref="MarkPluginSessionStarted"/>.
    /// A plugin that throws only loses its own contribution: the launch continues.
    /// </summary>
    private async Task<LaunchSessionInfo> BeginPluginLaunchAsync(LaunchPlan plan, string repositoryId,
        string repositoryVersion, Action<string>? log = null)
    {
        // 上一次启动若没走到自然结束（脚本秒退、强停后立刻重来），先给它补一个结束：
        // 否则新会话会把它顶掉，插件永远停在 running。
        EndPluginSessionIfOpen();

        var session = new LaunchSessionInfo
        {
            RepositoryId = repositoryId,
            Executable = plan.Exe,
            Arguments = plan.Args.ToArray(),
            WorkingDirectory = plan.Workdir,
            Environment = new Dictionary<string, string>(plan.Env, StringComparer.Ordinal),
        };
        _pluginSession = session;

        if (_pluginHost is null)
            return session;

        try
        {
            foreach (string note in _pluginHost.ApplyMods(plan, repositoryId, repositoryId, repositoryVersion))
                log?.Invoke(note);

            // ApplyMods may have appended arguments / environment; the session reports the final
            // shape, not the one plugins saw at entry.
            session.Arguments = plan.Args.ToArray();
            session.Environment = new Dictionary<string, string>(plan.Env, StringComparer.Ordinal);
            _pluginHost.NotifyLaunching(session);
            var observers = _pluginHost.Plugins.Where(p => p.Enabled)
                .Select(p => p.LaunchObserver).OfType<ILaunchHandoffObserver>().ToArray();
            if (observers.Length > 0 && !await PluginLaunchHandoff.ReleaseAsync(observers))
            {
                log?.Invoke("插件未确认释放离线资源，游戏将继续启动。");
                if (!_closed)
                    ShowLauncherNotice("plugins.handoff", _text.Get("pluginHandoffTitle"), _text.Get("pluginHandoffPending"));
            }
        }
        catch (Exception error)
        {
            LauncherLog.Write("plugins", $"启动通知失败：{error.Message}");
        }
        return session;
    }

    /// <summary>Tells plugins the process exists (and its pid), if a launch is open.</summary>
    private void MarkPluginSessionStarted(Process? process)
    {
        if (_pluginSession is null || process is null || _pluginHost is null)
            return;

        try
        {
            _pluginSession.ProcessId = process.Id;
            _pluginHost.NotifyStarted(_pluginSession);
        }
        catch (Exception error)
        {
            LauncherLog.Write("plugins", $"启动完成通知失败：{error.Message}");
        }
    }

    /// <summary>Closes the open session, telling plugins how it ended. Safe to call twice.</summary>
    private void EndPluginSession(int exitCode, double durationSeconds)
    {
        LaunchSessionInfo? session = _pluginSession;
        if (session is null)
            return;
        _pluginSession = null;

        try
        {
            _pluginHost?.NotifyExited(new GameExitInfo
            {
                RepositoryId = session.RepositoryId,
                Executable = session.Executable,
                ExitCode = exitCode,
                DurationSeconds = durationSeconds,
            });
        }
        catch (Exception error)
        {
            LauncherLog.Write("plugins", $"退出通知失败：{error.Message}");
        }

        if (!_closed)
        {
            ScheduleAutoPruneShaders("game-exit");
            ScheduleAutoCleanCrashDumps("game-exit");
        }
    }

    /// <summary>
    /// Closes a session that never reached its natural exit (force stop, window closed, launch
    /// threw). Uses -1 as the exit code, the same sentinel <see cref="GameExitInfo"/> documents.
    /// </summary>
    private void EndPluginSessionIfOpen(int exitCode = -1)
    {
        if (_pluginSession is null)
            return;
        double duration = _launchFlowStartedAt is { } started
            ? Math.Max(0, (DateTime.UtcNow - started).TotalSeconds)
            : 0;
        EndPluginSession(exitCode, duration);
    }
}
