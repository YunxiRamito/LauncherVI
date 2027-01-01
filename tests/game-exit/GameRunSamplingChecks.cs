using System.Diagnostics;
using LauncherVI;

internal static class GameRunSamplingChecks
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(8);

    internal static async Task RunAsync(Action<bool, string> check)
    {
        using var modules = new ModuleManager(_ => { });
        var sessions = new LaunchSessions(TimeProvider.System, _ => { }, _ => { }, _ => { }, _ => { });
        foreach (bool wrapper in new[] { false, true })
        {
            var attempt = sessions.Begin(new() { RepositoryId = "pending" });
            if (wrapper) attempt.AttachWrapper(new Process());
            int observations = 0;
            var pending = new GameRunSampling(attempt, modules.GameLaunch, _ =>
            {
                observations++;
                return Task.CompletedTask;
            });
            await pending.ObserveExitAsync(preparationCompleted: false);
            check(await pending.Outcome.WaitAsync(Deadline) is { ExitCode: null, ForceStopped: false } && observations == 0,
                "failure before the game attaches cannot report a force-stop or start a game observer");
            attempt.AbortPreparation();
            if (wrapper)
            {
                check(attempt.TryWatch(), "Nerr wrapper still needs its normal release watcher");
                attempt.Finish(null);
            }
        }

        foreach (bool fail in new[] { false, true })
        {
            var old = sessions.Begin(new() { RepositoryId = "delayed" });
            old.AttachGame(new Process(), 1);
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var delayed = new GameRunSampling(old, modules.GameLaunch, async _ =>
            {
                await gate.Task;
                if (fail) throw new IOException();
                if (old.TryWatch()) old.Finish(0);
            });
            int fallback = 0;
            Task Watch(LaunchSessions.Attempt owner)
            {
                fallback++;
                if (owner.TryWatch()) owner.Finish(null);
                return Task.CompletedTask;
            }
            var first = delayed.ObserveExitAsync(true);
            var cleanup = GameRunSampling.EnsureWatcherAsync(modules.GameLaunch, old, Watch, delayed);
            check(!cleanup.IsCompleted && fallback == 0, "do not race a pending observer");
            var next = sessions.Begin(new() { RepositoryId = "next" });
            next.AttachGame(new Process(), 2);
            gate.SetResult();
            await Task.WhenAll(first, cleanup).WaitAsync(Deadline);
            await GameRunSampling.EnsureWatcherAsync(modules.GameLaunch, old, Watch, delayed);
            check(old.Watching && fallback == (fail ? 1 : 0) && sessions.Active == next && !next.Watching,
                $"delayed observer cannot take over the next session, failure={fail}");
            next.Finish(0);
        }

        {
            var faults = new List<string>();
            using var stopping = new ModuleManager(error => faults.Add(error.ToString()!));
            var owned = new LaunchSessions(TimeProvider.System, _ => { }, _ => { },
                _ => throw new IOException(), _ => { });
            var wrapper = owned.Begin(new() { RepositoryId = "wrapper" });
            wrapper.AttachWrapper(new Process());
            stopping.RequestStop();
            await GameRunSampling.EnsureWatcherAsync(stopping.GameLaunch, wrapper, owner =>
            {
                if (owner.TryWatch()) owner.Finish(null);
                throw new IOException();
            });
            check(wrapper.Watching && owned.Active == null && faults.Count == 2,
                "shutdown isolates both abort and synchronous watcher errors");
        }

        foreach (string scenario in new[] { "early", "replaced", "cancel", "directory", "dismiss", "normal" })
        {
            using var replay = new Replay(0);
            using var cancellation = new CancellationTokenSource();
            int observations = 0, writes = 0, minimized = 0;
            bool current = true;
            var sample = new GameRunSampling(replay.Attempt, replay.Modules.GameLaunch, _ =>
            {
                observations++;
                return Task.CompletedTask;
            });
            try
            {
                await sample.CompleteStartupAsync(scenario == "early", () => current, () =>
                {
                    writes++;
                    if (scenario == "directory") throw new IOException();
                }, async () =>
                {
                    await Task.Yield();
                    if (scenario == "replaced") current = false;
                    if (scenario == "cancel") cancellation.Cancel();
                    if (scenario == "dismiss") throw new InvalidOperationException();
                }, () => minimized++, cancellation.Token);
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
            finally { await sample.ObserveExitAsync(false); }
            check(observations == 1 && sample.PreparationCompleted == (scenario != "cancel") &&
                writes == (scenario == "early" ? 0 : 1) &&
                minimized == (scenario is "early" or "replaced" or "cancel" ? 0 : 1),
                $"startup completion observes once and checks current process: {scenario}");
        }

        foreach (var (code, prepared, forced) in new[] { (0, true, false), (0, false, false), (1, false, false),
            (1, false, true), (1, true, false) })
        {
            using var run = new Replay(code);
            run.Attempt.Forced = forced;
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int observers = 0;
            bool retried = false, publishedBeforeRetry = false;
            var sampling = new GameRunSampling(run.Attempt, run.Modules.GameLaunch, async owner =>
            {
                observers++;
                await gate.Task;
                using var flow = new GameExitFlow(run.Attempt, run.Modules.GameLaunch, run.Deferred, () => true,
                    owner.Publish, preparationCompleted: owner.PreparationCompleted);
                await flow.ObserveAsync("probe.exe", false, true, () => null, _ => Task.CompletedTask,
                    _ => Task.CompletedTask, (attempt, exitCode, seconds) => attempt.Finish(exitCode, seconds));
                await flow.TryRestartAsync(() =>
                {
                    retried = true;
                    publishedBeforeRetry = owner.Outcome.IsCompletedSuccessfully;
                    return Task.FromResult(false);
                });
                flow.PublishSample("details");
            });
            var sampler = sampling.ObserveSamplerAsync(sampling.Outcome);
            var watcher = sampling.ObserveExitAsync(prepared);
            await sampling.ObserveExitAsync(preparationCompleted: false);
            check(!sampling.Outcome.IsCompleted && observers == 1 && sampling.PreparationCompleted == prepared,
                "preparation and its finally hand off the same pending watcher only once");
            gate.SetResult();
            await Task.WhenAll(watcher, sampler, run.Attempt.LocalMetrics).WaitAsync(Deadline);
            var actual = await sampling.Outcome;
            check(actual.ExitCode == code && actual.ForceStopped == forced && !sessions.Game.IsRunning,
                "the child exit and actual stop intent win even if preparation was cancelled");
            check(retried == (prepared && code != 0 && !forced) && (!retried || publishedBeforeRetry),
                "an interrupted preparation never restarts, an eligible retry settles the first sampler");
            sampling.Publish(null, !forced, "late");
            check(await sampling.Outcome == actual, "late completion cannot rewrite the sampler's outcome");
        }

        using (var run = new Replay(1))
        {
            run.Modules.RequestStop();
            var sampling = new GameRunSampling(run.Attempt, run.Modules.GameLaunch, async owner =>
            {
                using var flow = new GameExitFlow(run.Attempt, run.Modules.GameLaunch, run.Deferred, () => false,
                    owner.Publish);
                await flow.ObserveAsync(null, false, true, () => null, _ => Task.CompletedTask, _ => Task.CompletedTask,
                    (attempt, code, seconds) => attempt.Finish(code, seconds));
            });
            await sampling.ObserveExitAsync(preparationCompleted: false).WaitAsync(Deadline);
            check(await sampling.Outcome.WaitAsync(Deadline) is { ExitCode: null, ForceStopped: false }
                && !sessions.Game.IsRunning, "stopping still releases the game and settles a cancelled wait");
        }

        foreach (string path in new[] { "accepted", "refused", "shutdown", "failed write", "no metrics" })
            await ReplayMetricsAsync(path, check);
    }

    private static async Task ReplayMetricsAsync(string path, Action<bool, string> check)
    {
        var faults = new List<string>();
        using var modules = new ModuleManager(fault => faults.Add(fault.Operation));
        var sessions = new LaunchSessions(TimeProvider.System, _ => { }, _ => { }, _ => { }, _ => { });
        var attempt = sessions.Begin(new() { RepositoryId = "sample" });
        var run = new GameRunSampling(attempt, modules.GameLaunch, _ => Task.CompletedTask);
        var upload = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Action? queued = null;
        int writes = 0;

        async Task CollectAsync()
        {
            if (path == "no metrics") return;
            await run.QueueMetricsAsync(action =>
            {
                if (path == "refused") return false;
                queued = action;
                return true;
            }, () =>
            {
                writes++;
                return path == "failed write" ? Task.FromException(new IOException()) : Task.CompletedTask;
            });
            if (!modules.Stopping) await upload.Task;
        }

        var sampler = run.ObserveSamplerAsync(CollectAsync());
        if (path is "accepted" or "failed write" or "shutdown")
            check(queued is not null && !attempt.LocalMetrics.IsCompleted, "accepted metrics wait for the dispatcher");
        if (path == "shutdown") modules.RequestStop();
        else queued?.Invoke();
        await attempt.LocalMetrics.WaitAsync(Deadline);
        if (path == "shutdown")
        {
            await sampler.WaitAsync(Deadline);
            queued?.Invoke();
        }
        else if (path != "no metrics")
            check(!sampler.IsCompleted, "local completion does not wait for upload");
        upload.SetResult();
        await sampler.WaitAsync(Deadline);
        check(writes == (path is "accepted" or "failed write" ? 1 : 0), $"local metric writes: {path}");
        check(faults.Contains("game.personal-metrics") == (path == "failed write"), $"local failure isolated: {path}");
        await run.ObserveExitAsync(preparationCompleted: false);
        attempt.AbortPreparation();
    }
}
