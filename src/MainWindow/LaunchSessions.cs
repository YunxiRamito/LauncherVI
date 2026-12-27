using System.Diagnostics;
using LauncherVI.Plugins;

namespace LauncherVI;

/// <summary>
/// UI thread only. Each process retains its own exit owner. The legacy plugin API has
/// one visible launch, so replacing that notification never releases a live process.
/// </summary>
internal sealed class LaunchSessions(TimeProvider clock, Action<LaunchSessionInfo> launching,
    Action<LaunchSessionInfo> started, Action<GameExitInfo> exited, Action<GameProcessEvent> processChanged)
{
    private readonly List<Attempt> _live = [];
    private Attempt? _visible;
    internal LaunchSessionInfo? Plugin => _visible?.Info;
    internal Attempt? Active => _live.LastOrDefault();
    internal Process? Current => Active?.Process;
    internal bool AnyRunning(Func<Process, bool> running) => _live.Any(run => running(run.Process!));
    internal GameSettingsSession.StopRequests Stops { get; } = new();

    internal Attempt Begin(LaunchSessionInfo info, bool recovery = false)
    {
        ClosePlugin();
        var attempt = new Attempt(this, info, recovery);
        _visible = attempt;
        processChanged(attempt.Observation);
        launching(info);
        return attempt;
    }

    internal void ClosePlugin() => _visible?.Close(-1);

    internal void EndObservation()
    {
        ClosePlugin();
        foreach (var run in _live.ToArray()) run.EndProcessObservation(null);
    }

    internal sealed class Attempt(LaunchSessions owner, LaunchSessionInfo info, bool recovery)
    {
        private long? _start;
        internal bool HasStartedGame => _start.HasValue;
        internal Task LocalMetrics { get; set; } = Task.CompletedTask;
        private bool _finished;
        // Snapshot the target before exposing the mutable legacy DTO to plugins.
        internal GameProcessEvent Observation { get; private set; } = new(Guid.NewGuid(),
            GameProcessStage.Launching, info.RepositoryId, info.Executable, 0, null, 0);
        internal LaunchSessionInfo Info => info;
        internal GameSettingsSession.Run Settings { get; } = new(info.RepositoryId, recovery);
        internal Process? Process { get; private set; }
        internal bool Watching { get; private set; }
        internal bool Forced { get; set; }
        internal bool IsVisible => owner._visible == this;
        internal bool CanHandleExit => owner.Active == this && (owner._visible is null || IsVisible) && _start.HasValue;

        // Nerr remains the stop target until a verified child takes over.
        internal void AttachWrapper(Process process)
        {
            Process = process;
            owner._live.Add(this);
        }

        internal void AttachGame(Process game, int pid, bool deferStarted = false)
        {
            if (_start.HasValue && ReferenceEquals(Process, game)) return;
            if (Process is { } wrapper)
            {
                owner.Stops.Clear(wrapper);
                wrapper.Dispose();
            }
            else
                owner._live.Add(this);
            Process = game;
            _start = owner.Now;
            Settings.Started(game);
            // Losing the notification during shutdown must never prevent owning a live process.
            if (Observation.Stage == GameProcessStage.Launching)
            {
                Observation = Observation with { Stage = GameProcessStage.Started, ProcessId = pid };
                owner.NotifyProcess(Observation);
            }
            if (!deferStarted) ReportStarted(pid);
        }

        internal void ReportStarted(int pid)
        {
            if (!IsVisible || info.ProcessId != 0 || _start is null) return;
            info.ProcessId = pid;
            owner.NotifyStarted(info);
        }

        internal bool TryWatch()
        {
            if (Watching || _finished || Process is null) return false;
            Watching = true;
            return true;
        }

        internal void AbortPreparation()
        {
            if (_start is null) Close(-1);
        }

        internal void Close(int code, double? seconds = null)
        {
            if (!IsVisible) return;
            owner._visible = null;
            if (_start is null) EndProcessObservation(null);
            owner.NotifyExited(new GameExitInfo
            {
                RepositoryId = info.RepositoryId,
                Executable = info.Executable,
                ExitCode = code,
                DurationSeconds = Math.Max(0, seconds ?? (_start is long start ? owner.Elapsed(start) : 0)),
            });
        }

        internal void EndProcessObservation(int? code, double? seconds = null)
        {
            if (Observation.Stage is not (GameProcessStage.Launching or GameProcessStage.Started)) return;
            Observation = Observation with
            {
                Stage = _start is null ? GameProcessStage.Aborted :
                    code.HasValue ? GameProcessStage.Exited : GameProcessStage.Detached,
                ExitCode = _start.HasValue ? code : null,
                DurationSeconds = _start is long start ? Math.Max(0, seconds ?? owner.Elapsed(start)) : 0,
            };
            owner.NotifyProcess(Observation);
        }

        // Only an observed foreground game exit may initiate maintenance or recovery.
        internal bool Finish(int? code, double? seconds = null)
        {
            if (_finished || Process is not { } process) return false;
            _finished = true;
            // Freeze the fallback duration before disposal or either set of plugin callbacks.
            seconds ??= _start is long start ? owner.Elapsed(start) : 0;
            bool current = CanHandleExit && code.HasValue;
            owner._live.Remove(this);
            owner.Stops.Clear(process);
            GameSettingsSession.Ended(process);
            process.Dispose();
            Close(code ?? -1, seconds);
            EndProcessObservation(code, seconds);
            return current;
        }
    }

    private long Now => clock.GetTimestamp();
    private double Elapsed(long start) => clock.GetElapsedTime(start).TotalSeconds;
    private void NotifyProcess(GameProcessEvent change) => processChanged(change);
    private void NotifyStarted(LaunchSessionInfo info) => started(info);
    private void NotifyExited(GameExitInfo info) => exited(info);
}
