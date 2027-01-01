using LauncherVI.Engine;

namespace LauncherVI;

internal readonly record struct GameExitResult(GameExitObservation Evidence, bool Forced, bool StartupFailure,
    bool Retried, bool CloseRequested = false, bool PreparationCompleted = true)
{
    internal bool Crashed => !Forced && Evidence.Code != 0;
    internal bool CanRetry => Crashed && StartupFailure && PreparationCompleted && !Retried && !CloseRequested;
    internal bool CanFinish(bool beforeWindow) => PreparationCompleted && !Forced && !Crashed && !beforeWindow;
}

// An exit belongs to one attempt. The window can stop accepting UI work at any await,
// but releasing the process and settling its sampler are unconditional.
internal sealed class GameExitFlow(LaunchSessions.Attempt attempt, ModuleLifetime lifetime,
    GameSettingsSession.DeferredExit deferredExit, Func<bool> windowAvailable,
    Action<int?, bool, string?>? publishSample, bool retried = false, bool preparationCompleted = true) : IDisposable
{
    private GameExitResult? _result;
    private Task _report = Task.CompletedTask;
    internal Task Background { get; private set; } = Task.CompletedTask;
    private bool _ownsWatch;
    private bool _sampleSent;
    private bool _retryAttempted;
    private bool _presented;

    internal string? ResolveVersion(string? captured, Func<string?> lookup)
    {
        if (captured is null) lifetime.TryRun("game.version", () => captured = lookup());
        return captured;
    }

    internal bool CanPresent => _result.HasValue && !lifetime.Token.IsCancellationRequested &&
        windowAvailable() && attempt.CanPresentExit;

    internal async Task<GameExitResult?> ObserveAsync(string? executable, bool custom, bool beforeWindow,
        Func<bool?> enteredWorld, Func<GameExitResult, Task> record, Func<GameExitResult, Task> snapshot,
        Action<LaunchSessions.Attempt, int?, double?> release, GameExitCompletion? completion = null)
    {
        if (!attempt.TryWatch()) return null;
        _ownsWatch = true;
        try
        {
            // No custom program identity in public diagnostic evidence, even for a crash.
            var observed = await GameExitObservation.ReadAsync(attempt.Process!, custom ? null : executable, lifetime.Token);
            if (observed is not { } evidence) return null;
            bool? inWorld = null;
            bool startup = evidence.Code != 0 && !attempt.Forced &&
                lifetime.TryRun("game.world", () => inWorld = enteredWorld()) &&
                LaunchExitPolicy.IsStartupFailure(evidence.Code, evidence.Seconds, beforeWindow, attempt.Forced, inWorld);
            // Finish clears the process's close request. Keep the user's intent for retry
            // policy without treating a normal close as a kill or changing the exit code.
            var result = new GameExitResult(evidence, attempt.Forced, startup, retried, attempt.CloseRequested,
                preparationCompleted);
            _result = result;

            // During deferred quit the metrics write itself may be waiting for this outcome.
            if (!result.Crashed || deferredExit.Pending || !attempt.CanHandleExit) PublishSample();
            Background = GameExitTasks.Start(lifetime,
                () => _report = record(result), () => snapshot(result), attempt.LocalMetrics);
            if (completion != null && result.CanFinish(beforeWindow) && attempt.CanHandleExit && windowAvailable())
                completion.Reserve(attempt.Settings);
            if (deferredExit.Pending && !deferredExit.Finishing)
                await GameExitTasks.WaitForDeferredExitAsync(Background);
            return attempt.CanHandleExit ? result : null;
        }
        finally
        {
            release(attempt, _result?.Evidence.Code, _result?.Evidence.Seconds);
        }
    }

    // Retry plugins may take longer than the sampler's grace period. A failed handoff
    // leaves the original crash available for diagnosis, without overwriting its sample.
    internal async Task<bool> TryRestartAsync(Func<Task<bool>> restart)
    {
        if (_retryAttempted || _result is not { CanRetry: true } || !CanPresent) return false;
        _retryAttempted = true;
        PublishSample();
        bool started = false;
        await lifetime.RunAsync("game.retry", async () => started = await restart());
        return started;
    }

    internal async Task PresentAsync(Action hint, Action restore, bool beforeWindow, Func<Task>? backup,
        Func<bool>? deferRestore = null)
    {
        if (_presented || _result is not { } result || !CanPresent) return;
        _presented = true;
        if (result.Crashed)
        {
            lifetime.TryRun("game.restore", restore);
            if (CanPresent) lifetime.TryRun("game.hint", hint);
            return;
        }
        lifetime.TryRun("game.hint", hint);
        bool normal = result.CanFinish(beforeWindow);
        if (CanPresent && (!normal || deferRestore?.Invoke() != true)) lifetime.TryRun("game.restore", restore);
        if (normal && backup != null && CanPresent)
            await lifetime.RunAsync("game.backup", backup);
    }

    internal async Task<bool> WaitForReportAsync()
    {
        if (!_report.IsCompleted && CanPresent)
            await Task.WhenAny(_report, Task.Delay(250, lifetime.Token));
        return CanPresent;
    }

    internal void PublishSample(string? summary = null)
    {
        if (!_ownsWatch || _sampleSent || publishSample is null) return;
        _sampleSent = true;
        lifetime.Cleanup("game.sample", () => publishSample(_result?.Evidence.Code, _result?.Forced ?? attempt.Forced, summary));
    }

    public void Dispose() => PublishSample();
}
