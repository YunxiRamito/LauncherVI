namespace LauncherVI;

// The process owner records the exit code before releasing the handle. Cancelling
// launch preparation alone says nothing about whether the game was force-stopped.
internal readonly record struct GameRunExitOutcome(int? ExitCode, bool ForceStopped, string ErrorSummary);

internal sealed class GameRunSampling(LaunchSessions.Attempt attempt, ModuleLifetime lifetime,
    Func<GameRunSampling, Task> watch)
{
    private readonly TaskCompletionSource<GameRunExitOutcome> _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _metrics = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Func<GameRunSampling, Task>? _watch = watch;
    private int _metricsQueued;
    private readonly TaskCompletionSource _observed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // Cleanup belongs to the original attempt even if another game is visible now.
    internal static async Task EnsureWatcherAsync(ModuleLifetime lifetime, LaunchSessions.Attempt? owner,
        Func<LaunchSessions.Attempt, Task> fallback, GameRunSampling? sample = null)
    {
        if (owner == null) return;
        lifetime.Cleanup("game.abort", owner.AbortPreparation);
        if (sample != null)
        {
            await sample.ObserveExitAsync(preparationCompleted: false);
            if (!owner.Watching) await sample._observed.Task;
        }
        if (!owner.Watching && owner.Process != null)
            await lifetime.CompleteAsync("game.exit", () => fallback(owner));
    }

    internal Task<GameRunExitOutcome> Outcome => _exit.Task;
    internal Task SamplerFinished { get; private set; } = Task.CompletedTask;
    internal bool PreparationCompleted { get; private set; }

    internal async Task CompleteStartupAsync(bool earlyExit, Func<bool> running, Action recordDirectory,
        Func<Task> dismiss, Action minimize, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!earlyExit && running()) lifetime.TryRun("launch.directory", recordDirectory);
        await lifetime.RunAsync("launch.dismiss", dismiss);
        token.ThrowIfCancellationRequested();
        if (!earlyExit && running()) lifetime.TryRun("launch.minimize", minimize);
        _ = ObserveExitAsync(preparationCompleted: true);
    }

    // Both the normal path and the preparation finally block run on the owner thread.
    // Claim the same observer once, keeping its version, plan and original sampler.
    internal async Task ObserveExitAsync(bool preparationCompleted)
    {
        if (_watch is not { } observe) return;
        _watch = null;
        PreparationCompleted = preparationCompleted;
        try
        {
            if (attempt.HasStartedGame)
                await lifetime.CompleteAsync("game.exit", () => observe(this));
        }
        finally
        {
            // No game, a cancelled wait, or a failed observer has no authoritative code.
            Publish(null, attempt.HasStartedGame && attempt.Forced, null);
            _observed.TrySetResult();
        }
    }

    internal void Publish(int? code, bool forced, string? summary) =>
        _exit.TrySetResult(new GameRunExitOutcome(code, forced, summary ?? string.Empty));

    // The local write may finish before the sampler uploads, or no sample may be produced.
    internal Task ObserveSamplerAsync(Task sampler)
    {
        attempt.LocalMetrics = _metrics.Task;
        return SamplerFinished = WatchSamplerAsync(sampler);
    }

    private async Task WatchSamplerAsync(Task sampler)
    {
        try { await lifetime.ObserveAsync("launch.sampler", sampler).ConfigureAwait(false); }
        finally { FinishMetrics(); }
    }

    internal Task DispatchFeedbackAsync(Func<Action, bool> enqueue, Func<Task> show)
    {
        var posted = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!enqueue(() =>
        {
            try { posted.TrySetResult(lifetime.Token.IsCancellationRequested ? Task.CompletedTask : show()); }
            catch (Exception error) { posted.TrySetException(error); }
        })) return Task.CompletedTask;
        return posted.Task.Unwrap().WaitAsync(lifetime.Token);
    }

    internal async Task QueueMetricsAsync(Func<Action, bool> enqueue, Func<Task> write)
    {
        if (Interlocked.Exchange(ref _metricsQueued, 1) != 0)
        {
            await _metrics.Task.ConfigureAwait(false);
            return;
        }

        // An accepted dispatcher item can disappear during shutdown. The sampler
        // must then release its process handle without waiting for a UI callback.
        using var stop = lifetime.Token.Register(FinishMetrics);
        try
        {
            if (!_metrics.Task.IsCompleted && enqueue(() => _ = WriteAsync()))
                await _metrics.Task.ConfigureAwait(false);
        }
        finally { FinishMetrics(); }

        async Task WriteAsync()
        {
            try
            {
                if (!_metrics.Task.IsCompleted)
                    await lifetime.RunAsync("game.personal-metrics", write);
            }
            finally { FinishMetrics(); }
        }
    }

    private void FinishMetrics() => _metrics.TrySetResult();
}
