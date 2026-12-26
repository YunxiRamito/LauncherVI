using LauncherVI.Plugins;

namespace LauncherVI;

/// <summary>
/// One active plugin launch, as required by the existing observer contract.
/// Entry points run on the window dispatcher. Keep identity across awaits:
/// an old watcher must never close a newer launch, even if Windows reuses a PID.
/// </summary>
internal sealed class PluginLaunchTracker(TimeProvider clock)
{
    private long? _started;
    internal LaunchSessionInfo? Current { get; private set; }

    internal void Begin(LaunchSessionInfo session)
    {
        if (Current is not null)
            throw new InvalidOperationException("Finish the previous plugin launch first.");
        Current = session;
    }

    internal bool TryStart(LaunchSessionInfo session, int processId)
    {
        if (!ReferenceEquals(session, Current) || _started.HasValue)
            return false;
        _started = clock.GetTimestamp();
        session.ProcessId = processId;
        return true;
    }

    // Clear ownership before publishing the event. An observer may reenter the host.
    internal GameExitInfo? Finish(LaunchSessionInfo? session, int exitCode, double? processSeconds = null)
    {
        if (session is null || !ReferenceEquals(session, Current))
            return null;
        double seconds = _started is long start
            ? processSeconds ?? clock.GetElapsedTime(start).TotalSeconds
            : 0;
        Current = null;
        _started = null;
        return new GameExitInfo
        {
            RepositoryId = session.RepositoryId,
            Executable = session.Executable,
            ExitCode = exitCode,
            DurationSeconds = Math.Max(0, seconds),
        };
    }
}
