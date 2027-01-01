using LauncherVI.Plugins;

namespace LauncherVI;

/// <summary>One subscription per loaded plugin instance. A replacement starts with no inherited attempts.</summary>
internal sealed class PluginLaunchNotifications(object instance, Action<string, Exception> log, bool allowHandoff = true,
    IGameProcessObserver? processObserver = null)
{
    internal ILaunchObserver? Legacy { get; } = processObserver != null || instance is IGameProcessObserver ? null : instance as ILaunchObserver;
    internal ILaunchHandoffObserver? Handoff { get; } = allowHandoff ? instance as ILaunchHandoffObserver : null;
    private readonly IGameProcessObserver? _observer = processObserver ?? instance as IGameProcessObserver;
    private readonly Dictionary<Guid, int> _active = [];
    private bool _announced;

    internal static LaunchSessionInfo Copy(LaunchSessionInfo source) => new()
    {
        RepositoryId = source.RepositoryId,
        Executable = source.Executable,
        Arguments = source.Arguments.ToArray(),
        WorkingDirectory = source.WorkingDirectory,
        Environment = new Dictionary<string, string>(source.Environment, StringComparer.Ordinal),
        ProcessId = source.ProcessId
    };

    internal static GameExitInfo Copy(GameExitInfo source) => new()
    {
        RepositoryId = source.RepositoryId,
        Executable = source.Executable,
        ExitCode = source.ExitCode,
        DurationSeconds = source.DurationSeconds
    };

    internal void Launching(LaunchSessionInfo info)
    {
        _announced = Legacy != null;
        LegacyCall(nameof(ILaunchObserver.OnGameLaunching), observer => observer.OnGameLaunching(Copy(info)));
    }

    internal void Started(LaunchSessionInfo info)
    {
        // A replacement or a late first snapshot did not see the visible attempt begin.
        if (!_announced) return;
        LegacyCall(nameof(ILaunchObserver.OnGameStarted), observer => observer.OnGameStarted(Copy(info)));
    }

    internal void Exited(GameExitInfo info)
    {
        if (!_announced) return;
        _announced = false;
        LegacyCall(nameof(ILaunchObserver.OnGameExited), observer => observer.OnGameExited(Copy(info)));
    }

    private void LegacyCall(string name, Action<ILaunchObserver> call)
    {
        if (Legacy is { } observer) PluginCallbacks.Run(() => call(observer), error => log(name, error));
    }

    internal void Notify(GameProcessEvent change)
    {
        if (_observer is null) return;
        // Commit before calling user code. A throwing plugin still receives its later transitions.
        var id = change.AttemptId;
        if (change.Stage == GameProcessStage.Launching)
        {
            if (!_active.TryAdd(id, 0)) return;
        }
        else if (change.Stage == GameProcessStage.Started)
        {
            if (!_active.TryGetValue(id, out int pid) || pid != 0 || change.ProcessId <= 0) return;
            _active[id] = change.ProcessId;
        }
        else
        {
            if (!_active.TryGetValue(id, out int pid) || pid != change.ProcessId) return;
            _active.Remove(id);
        }

        PluginCallbacks.Run(() => _observer.OnGameProcessChanged(change),
            error => log(nameof(IGameProcessObserver.OnGameProcessChanged), error));
    }
}

internal static class PluginCallbacks
{
    internal static void Run(Action action, Action<Exception> report)
    {
        try { action(); }
        catch (Exception error)
        {
            try { report(error); }
            catch (Exception) { /* Diagnostics must not break the next callback. */ }
        }
    }

    internal static void Publish<T>(T? subscribers, Action<T> invoke, Action<Exception> report) where T : Delegate
    {
        if (subscribers is null) return;
        foreach (T subscriber in subscribers.GetInvocationList())
            Run(() => invoke(subscriber), report);
    }
}
