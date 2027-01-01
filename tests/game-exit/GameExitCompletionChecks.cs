using LauncherVI;

internal static class GameExitCompletionChecks
{
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(8);

    internal static async Task RunAsync(Action<bool, string> check)
    {
        foreach (string mode in new[] { "default", "auto", "manual", "later", "reopen", "reopen-before", "replace",
            "crash", "crash-manual", "forced", "early", "invalid", "timeout", "offline", "no-backup", "stale-account",
            "retry", "exit", "return", "dialog-error", "retry-stale", "shutdown", "unsafe-retry", "unsafe-exit",
            "enable-late", "disable-late", "setting-error" })
        {
            using var run = new Replay(mode.StartsWith("crash", StringComparison.Ordinal) ? 9 : 0);
            run.Attempt.Forced = mode == "forced";
            bool manual = mode is "manual" or "crash-manual";
            bool normal = mode is not ("crash" or "crash-manual" or "early" or "forced");
            bool automatic = !manual && mode is not ("default" or "later" or "enable-late");
            bool unavailable = mode is "unsafe-retry" or "unsafe-exit";
            bool failed = unavailable || mode is "retry" or "exit" or "return" or "dialog-error" or "retry-stale";
            bool active = true;
            int uploads = 0, asks = 0, exits = 0, restores = 0;
            var progress = Signal();
            var scout = Signal();
            var dismissed = Signal();
            var retryClosed = Signal();
            var retried = Signal();
            var report = Signal();
            void Restore() => restores++;
            void Exit()
            {
                check(!run.Deferred.Finishing && !run.Deferred.Pending && !run.Sessions.Game.IsRunning,
                    mode + " exits after releasing its own session");
                run.WindowOpen = false;
                exits++;
            }
            async Task<GameBackupOutcome> Backup(bool retry)
            {
                uploads++;
                check((uploads == 2) == retry, mode + " retries only by explicit choice");
                if (retry)
                {
                    retried.TrySetResult();
                    return new(GameBackupState.Complete, retryClosed.Task);
                }
                await progress.Task;
                return new(mode == "invalid" ? GameBackupState.Invalidated :
                    unavailable ? GameBackupState.Unavailable :
                    failed ? GameBackupState.Failed : GameBackupState.Complete, dismissed.Task);
            }
            Task<GameBackupChoice> Ask(bool canRetry, Func<bool> current)
            {
                asks++;
                check(canRetry == !unavailable, mode + " only safe backups offer a retry");
                check(current() && report.Task.IsCompleted && scout.Task.IsCompleted && dismissed.Task.IsCompleted,
                    mode + " dialog waits for this game's report and notices");
                if (mode == "dialog-error") throw new InvalidOperationException();
                if (mode == "retry-stale") active = false;
                return Task.FromResult(mode switch
                {
                    "retry" or "retry-stale" or "unsafe-retry" => GameBackupChoice.Retry,
                    "exit" or "unsafe-exit" => GameBackupChoice.Exit,
                    _ => GameBackupChoice.Return,
                });
            }
            var actions = new GameExitActions(() => mode == "setting-error" ? throw new IOException() : automatic, Exit, scout.Task,
                mode == "no-backup" ? null : Backup, () => active, Ask);
            using var completion = new GameExitCompletion(run.Deferred, run.Modules.GameLaunch, actions,
                () => run.Flow.CanPresent, Restore, mode == "timeout" ? TimeSpan.FromMilliseconds(75) : Limit);
            if (manual) check(run.Deferred.Request(), mode + " manual quit accepted while playing");
            if (mode == "reopen-before") run.Deferred.Cancel();
            if (mode == "crash-manual") report.TrySetResult();
            var outcome = await run.Flow.ObserveAsync(null, false, mode == "early", () => true,
                _ => report.Task, _ => Task.CompletedTask,
                (attempt, code, seconds) => GameRelease.Complete(attempt, code, seconds, run.Modules.GameLaunch,
                    run.Deferred, () => false, () => !run.WindowOpen, () => { }, () => { }, Exit, () => { }, () => { }),
                completion).WaitAsync(Limit);
            check(outcome.HasValue && run.Deferred.Finishing == normal && exits == (mode == "crash-manual" ? 1 : 0),
                mode + " only a regular exit holds the process release");
            var pending = run.Flow.PresentAsync(() => { }, Restore, mode == "early",
                () => completion.CompleteAsync(run.Flow.Background), completion.WantsExit);
            if (normal && mode != "no-backup")
                check(uploads == 1 && !pending.IsCompleted && exits == 0 && restores ==
                    (mode is "default" or "later" or "reopen-before" or "enable-late" or "setting-error" ? 1 : 0),
                    mode + " startup behavior");
            if (mode == "later")
                check(run.Deferred.Decide(false, false, () => false) == GameSettingsSession.DeferredExit.Decision.WaitForGame,
                    "quit requested during backup cannot bypass the upload");
            if (mode == "enable-late") automatic = true;
            if (mode == "disable-late") automatic = false;
            progress.TrySetResult();
            if (mode == "reopen") run.Deferred.Cancel();
            if (mode == "replace") run.Sessions.Begin(new() { RepositoryId = "new" });
            if (mode == "shutdown") run.Modules.RequestStop();
            if (mode == "stale-account") active = false;
            if (mode == "offline") report.TrySetException(new IOException());
            else report.TrySetResult();
            dismissed.TrySetResult();
            if (normal && mode != "timeout")
                check(exits == 0 && asks == 0, mode + " no quit or prompt while scout is open");
            if (mode != "timeout") scout.TrySetResult();
            if (mode == "retry")
            {
                await retried.Task.WaitAsync(Limit);
                check(exits == 0 && !pending.IsCompleted, "successful retry waits for its own notice");
                retryClosed.TrySetResult();
            }
            await pending.WaitAsync(Limit);
            scout.TrySetResult();
            if (normal) await completion.CompleteAsync(Task.CompletedTask);
            completion.Dispose();
            bool shouldQuit = mode is "auto" or "manual" or "later" or "crash-manual" or "retry" or "exit"
                or "no-backup" or "offline" or "unsafe-exit";
            check(exits == (shouldQuit ? 1 : 0) && asks == (failed ? 1 : 0) &&
                uploads == (!normal || mode == "no-backup" ? 0 : mode == "retry" ? 2 : 1),
                mode + " final decision and exact upload count");
            check(!run.Deferred.Pending && !run.Deferred.Finishing && !run.Deferred.TryComplete(),
                mode + " no delayed second exit");
            string[] expectedFaults = mode switch
            {
                "offline" => ["game.report"],
                "setting-error" => ["game.exit-setting"],
                "timeout" or "dialog-error" => ["game.finish"],
                _ => [],
            };
            check(run.Faults.SequenceEqual(expectedFaults), mode + " isolates only the injected failure");
            if (mode is "invalid" or "timeout" or "return" or "retry-stale" or "dialog-error" or "stale-account")
                check(restores == 1, mode + " returns to the main window");
        }

        using var sample = new Replay(0);
        var sampling = new GameRunSampling(sample.Attempt, sample.Modules.GameLaunch, _ => Task.CompletedTask);
        var upload = Signal();
        var sampler = sampling.ObserveSamplerAsync(upload.Task);
        await sampling.QueueMetricsAsync(action => { action(); return true; }, () => Task.CompletedTask);
        check(sample.Attempt.LocalMetrics.IsCompleted && !sampling.SamplerFinished.IsCompleted,
            "local statistics do not signal the end of Star Scout");
        var closed = Signal();
        var feedback = sampling.DispatchFeedbackAsync(action => { action(); return true; }, () => closed.Task);
        check(!feedback.IsCompleted && sampling.DispatchFeedbackAsync(_ => false, () => throw new Exception()).IsCompleted,
            "a dispatched feedback toast has a lifetime but rejected dispatch returns immediately");
        closed.TrySetResult();
        upload.TrySetResult();
        await Task.WhenAll(feedback, sampler).WaitAsync(Limit);
        check(sampling.SamplerFinished.IsCompletedSuccessfully, "sampler settles after its upload");
        Action? queued = null;
        bool shown = false;
        var late = sampling.DispatchFeedbackAsync(action => { queued = action; return true; },
            () => { shown = true; return Task.CompletedTask; });
        sample.Modules.RequestStop();
        try { await late.WaitAsync(Limit); }
        catch (OperationCanceledException) when (sample.Modules.GameLaunch.Token.IsCancellationRequested) { }
        queued!();
        check(late.IsCanceled && !shown, "a feedback event queued before shutdown cannot open a late window");
    }
}
