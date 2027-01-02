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
    internal GameSettingsSession Game { get; init; } = new();
    private readonly List<Attempt> _live = [];
    private Attempt? _visible;
    private long _beginVersion;
    private Guid _lastGame;
    internal LaunchSessionInfo? Plugin => _visible?.Info;
    internal Attempt? Active => _live.LastOrDefault();
    internal Process? Current => Active?.Process;
    internal (GameProcessEvent Session, Process Process)? VisibleGame =>
        _visible is { Reported: true, Process: { } process, Observation.Stage: GameProcessStage.Started } run &&
        ReferenceEquals(run, Active) ? (run.Observation, process) : null;
    internal bool AnyRunning(Func<Process, bool> running) => _live.Any(run => running(run.Process!));
    internal GameSettingsSession.StopRequests Stops { get; } = new();

    internal readonly record struct StopPlan(Attempt? Owner, Process? Target, GameSettingsSession.StopAction? Action,
        int Generation, bool Pending);

    internal enum TrayAction { Show, Start, Stop }

    internal readonly record struct TrayCommand(StopPlan? Plan, bool Occupied)
    {
        internal TrayAction Action => Plan != null ? TrayAction.Stop : Occupied ? TrayAction.Show : TrayAction.Start;
        internal TrayAction Resolve(TrayCommand current) => this == current ? Action : TrayAction.Show;
    }

    internal bool CancellingDeployment(bool inFlight) => inFlight && Active is null or { Watching: true };

    internal StopPlan? PlanStop(bool closing, bool inFlight, bool loading, int generation,
        Func<Process, bool> running, long now)
    {
        if (closing) return null;
        var owner = Active;
        var process = owner?.Process;
        bool pending = inFlight || loading;
        if (process is null || !running(process) || CancellingDeployment(inFlight))
            return pending ? new StopPlan(owner, null, null, generation, true) : null;
        return new StopPlan(owner, process, Stops.ActionFor(process, now), generation, pending);
    }

    internal async Task<bool> RequestCloseAsync(Process target, CancellationToken token,
        Func<Process, bool>? send = null)
    {
        token.ThrowIfCancellationRequested();
        if (Current != target || Stops.Requested(target)) return false;
        // A hidden preparation dialog cannot receive Process.CloseMainWindow.
        // Capture its request on the owner thread before starting the worker.
        var preparationClose = send is null ? Active?.PreparationClose : null;
        send ??= preparationClose;
        Stops.Begin(target);
        bool sent = false;
        try
        {
            sent = await Task.Run(() =>
            {
                if (send != null) return send(target);
                target.Refresh();
                return Engine.LauncherProcess.IsRunningNoPump(target) && target.CloseMainWindow();
            }, token);
            return sent;
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException or NotSupportedException)
        {
            return false;
        }
        finally
        {
            // Exit or wrapper handoff may already have removed this request.
            // The audio window can disappear between the click and dispatch.
            // A missed cancellation must not arm a forced stop of the new game window.
            if (preparationClose != null && !sent) Stops.Clear(target);
            else if (Stops.Requested(target)) Stops.Record(target, sent, Environment.TickCount64);
        }
    }

    internal async Task<bool> WaitForGraceAsync(Process target, CancellationToken token)
    {
        while (Current == target && Stops.RemainingGraceMs(target, Environment.TickCount64) is > 0 and var ms)
            await Task.Delay(ms, token);
        return !token.IsCancellationRequested && Current == target && Stops.Requested(target);
    }

    internal Attempt Begin(LaunchSessionInfo info, bool recovery = false)
    {
        var version = ++_beginVersion;
        ClosePlugin();
        var attempt = new Attempt(this, info, recovery);
        // Closing the previous session may synchronously start a newer one.
        if (version != _beginVersion) return attempt;
        _visible = attempt;
        processChanged(attempt.Observation);
        if (attempt.IsVisible)
        {
            attempt.Announced = true;
            launching(info);
        }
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
        internal bool Announced { get; set; }
        internal bool Reported { get; private set; }
        internal bool HasStartedGame => _start.HasValue;
        internal Task LocalMetrics { get; set; } = Task.CompletedTask;
        private bool _finished;
        // Snapshot the target before exposing the mutable legacy DTO to plugins.
        internal GameProcessEvent Observation { get; private set; } = new(Guid.NewGuid(),
            GameProcessStage.Launching, info.RepositoryId, info.Executable, 0, null, 0);
        internal LaunchSessionInfo Info => info;
        internal GameSettingsSession.Run Settings { get; } = new(owner.Game, info.RepositoryId, recovery);
        internal Process? Process { get; private set; }
        internal bool Watching { get; private set; }
        internal bool Forced { get; set; }
        internal Func<Process, bool>? PreparationClose { get; set; }
        internal bool CloseRequested => Process is { } process && owner.Stops.Requested(process);
        internal bool IsVisible => owner._visible == this;
        internal bool OwnsVisible(Process target) =>
            !_finished && IsVisible && owner.Active == this && Process == target;
        internal bool Abandoned(Process target) => !OwnsVisible(target) || Forced || CloseRequested;
        private bool LatestGame => owner._lastGame == Observation.AttemptId;
        internal bool CanHandleExit => LatestGame && owner.Active == this && (owner._visible is null || IsVisible);
        // A failed retry may briefly own the plugin handoff without starting a new game.
        // Once another game starts, even a quick exit must not revive this run's dialog.
        internal bool CanPresentExit => _finished && LatestGame && owner._visible is null && owner.Active is null;

        private Process? _stopping;

        internal async Task<Exception?> ForceStopAsync(Process target, Func<Process, bool> running,
            Action<Process>? terminate = null)
        {
            if (_finished || owner.Active != this || Process != target || Forced || _stopping != null || !running(target))
                return null;
            _stopping = target;
            Forced = true;
            try
            {
                await Task.Run(() =>
                {
                    if (terminate is null) target.Kill(entireProcessTree: true);
                    else terminate(target);
                });
                return null;
            }
            catch (Exception error)
            {
                if (_finished || Process != target || !running(target)) return null;
                Forced = false;
                return CanHandleExit ? error : null;
            }
            finally
            {
                // Finish or wrapper handoff may have released ownership while Kill was running.
                if (_stopping == target) _stopping = null;
                if (_finished || Process != target) target.Dispose();
            }
        }

        private void Release(Process target)
        {
            if (_stopping == target) _stopping = null;
            else target.Dispose();
        }

        // A wrapper remains the stop target until a verified child takes over.
        internal void AttachWrapper(Process process)
        {
            Process = process;
            owner._live.Add(this);
        }

        // Darner still writes to the inherited pipes while it watches startup.
        // Keep the original reader alive without giving it a second exit watcher.
        private Process? _outputOwner;

        internal void ReplaceWrapper(Process replacement)
        {
            var wrapper = Process!;
            owner.Stops.Clear(wrapper);
            if (_outputOwner is null) _outputOwner = wrapper;
            else Release(wrapper);
            Process = replacement;
        }

        internal void AttachGame(Process game, int pid, bool deferStarted = false, bool keepWrapperOutput = false)
        {
            if (_start.HasValue && ReferenceEquals(Process, game)) return;
            if (Process is { } wrapper)
            {
                owner.Stops.Clear(wrapper);
                if (!ReferenceEquals(wrapper, game))
                {
                    if (keepWrapperOutput && _outputOwner is null) _outputOwner = wrapper;
                    else Release(wrapper);
                }
                Forced = false;
            }
            else
                owner._live.Add(this);
            Process = game;
            _start = owner.Now;
            owner._lastGame = Observation.AttemptId;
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
            Reported = true;
            info.ProcessId = pid;
            owner.NotifyStarted(info);
        }

        internal bool NeedsWatcher => !Watching && !_finished && Process != null;

        internal bool TryWatch()
        {
            if (!NeedsWatcher) return false;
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
            if (!Announced) return;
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
        internal bool Finish(int? code, double? seconds = null, Action<string, Exception>? report = null)
        {
            if (_finished || Process is not { } process) return false;
            _finished = true;
            // Freeze the fallback duration before disposal or either set of plugin callbacks.
            seconds ??= _start is long start ? owner.Elapsed(start) : 0;
            bool current = CanHandleExit && code.HasValue;
            owner._live.Remove(this);
            owner.Stops.Clear(process);
            owner.Game.Ended(process);
            try
            {
                try
                {
                    Release(process);
                    _outputOwner?.Dispose();
                    _outputOwner = null;
                }
                catch (Exception error) when (report != null) { report("game.dispose", error); }
            }
            finally
            {
                try { Close(code ?? -1, seconds); }
                catch (Exception error) when (report != null) { report("game.exit-notice", error); }
                finally
                {
                    try { EndProcessObservation(code, seconds); }
                    catch (Exception error) when (report != null) { report("game.observation", error); }
                }
            }
            return current;
        }
    }

    private long Now => clock.GetTimestamp();
    private double Elapsed(long start) => clock.GetElapsedTime(start).TotalSeconds;
    private void NotifyProcess(GameProcessEvent change) => processChanged(change);
    private void NotifyStarted(LaunchSessionInfo info) => started(info);
    private void NotifyExited(GameExitInfo info) => exited(info);
}
