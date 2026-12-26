using LauncherVI.Plugins;

namespace LauncherVI;

/// <summary>One subscription per loaded plugin instance. A replacement starts with no inherited attempts.</summary>
internal sealed class PluginLaunchNotifications(object instance, Action<string, Exception> log)
{
    internal ILaunchObserver? Legacy { get; } = instance is IGameProcessObserver ? null : instance as ILaunchObserver;
    internal ILaunchHandoffObserver? Handoff { get; } = instance as ILaunchHandoffObserver;
    private readonly IGameProcessObserver? _observer = instance as IGameProcessObserver;
    private readonly Dictionary<Guid, int> _active = [];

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

        try { _observer.OnGameProcessChanged(change); }
        catch (Exception error) { log(nameof(IGameProcessObserver.OnGameProcessChanged), error); }
    }
}
