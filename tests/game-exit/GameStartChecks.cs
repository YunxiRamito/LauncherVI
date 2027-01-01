using System.Diagnostics;
using LauncherVI;

internal static class GameStartChecks
{
    private sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Now = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    internal static async Task RunAsync(Action<bool, string> check)
    {
        await ForceStopChecksAsync(check);
        var clock = new Clock();
        var started = new List<int>();
        var sessions = new LaunchSessions(clock, _ => { }, info => started.Add(info.ProcessId), _ => { }, _ => { });
        using var stop = new CancellationTokenSource();
        var direct = sessions.Begin(new() { RepositoryId = "direct" });
        var ordinary = await GameProcessHandoff.StartAsync(direct, () =>
        {
            stop.Cancel();
            return Process.GetCurrentProcess();
        }, null, _ => false, stop.Token, clock);
        check(ordinary?.Process == sessions.Current && ordinary?.StartedAt == DateTimeOffset.UnixEpoch &&
            direct.HasStartedGame && started.SequenceEqual([Environment.ProcessId]) &&
            sessions.Game.IsRunning && sessions.Game.Overrides.Count == 0,
            "a game started during cancellation still has a session");
        check(direct.OwnsVisible(ordinary!.Value.Process) && !direct.Abandoned(ordinary.Value.Process),
            "active process belongs to its visible attempt");
        sessions.Stops.Record(ordinary.Value.Process, true, 0);
        check(direct.Abandoned(ordinary.Value.Process), "close requests stop startup UI");
        direct.Finish(0);
        check(!direct.OwnsVisible(ordinary.Value.Process), "finished owner cannot update UI");
        using var during = new CancellationTokenSource();
        var late = sessions.Begin(new() { RepositoryId = "cancel-during-check" });
        try
        {
            await GameProcessHandoff.StartAsync(late, () => throw new Exception("late start"), null,
                _ => false, during.Token, clock, () => { during.Cancel(); return true; });
            throw new Exception("late cancellation ignored");
        }
        catch (OperationCanceledException) { late.AbortPreparation(); }
        check(sessions.Current == null && started.Count == 1, "cancellation during final check prevents start");
        var blocked = sessions.Begin(new() { RepositoryId = "cancelled" });
        try
        {
            await GameProcessHandoff.StartAsync(blocked, () => throw new Exception("started after stop"), null,
                _ => false, stop.Token, clock);
            throw new Exception("cancelled start was not rejected");
        }
        catch (OperationCanceledException) { blocked.AbortPreparation(); }
        check(sessions.Current is null && started.Count == 1, "pre-start cancellation has no game notification");

        var stale = sessions.Begin(new() { RepositoryId = "stale" });
        try
        {
            await GameProcessHandoff.StartAsync(stale, () => throw new Exception("started obsolete deployment"),
                null, _ => false, default, clock, () => false);
            throw new Exception("obsolete launch accepted");
        }
        catch (OperationCanceledException) { stale.AbortPreparation(); }
        check(sessions.Current is null && started.Count == 1, "stale deployment cannot start a process");

        foreach (string path in new[] { "game", "missing", "cancelled", "replaced", "closing" })
        {
            using var cancellation = new CancellationTokenSource();
            var attempt = sessions.Begin(new() { RepositoryId = "wrapper" });
            var waiting = new TaskCompletionSource<Process?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var wrapper = Process.GetCurrentProcess();
            var handoff = GameProcessHandoff.StartAsync(attempt, () => wrapper, (_, _) => waiting.Task,
                _ => path == "closing", cancellation.Token, clock);
            check(sessions.Current == wrapper && !attempt.HasStartedGame && !sessions.Game.IsRunning,
                "preparation remains cancellable without announcing a game");
            clock.Now = clock.Now.AddSeconds(30);
            var child = path == "missing" ? null : Process.GetCurrentProcess();
            if (path == "cancelled") cancellation.Cancel();
            if (path == "replaced") sessions.Begin(new() { RepositoryId = "other" }).AbortPreparation();
            int before = started.Count;
            waiting.SetResult(child);
            try
            {
                var result = await handoff;
                check(path == "game" ? result?.Process == child && result?.StartedAt == clock.Now &&
                    started.Count == before + 1 && sessions.Current == child :
                    path == "missing" && result is null && started.Count == before && sessions.Current == wrapper,
                    $"wrapper result and launch time: {path}");
            }
            catch (OperationCanceledException) when (path is "cancelled" or "replaced" or "closing")
            {
                check(sessions.Current == wrapper && !attempt.HasStartedGame && started.Count == before,
                    $"late child cannot replace a stopped wrapper: {path}");
                try { _ = child!.Id; throw new Exception("late handle leaked"); }
                catch (InvalidOperationException) { check(true, "unclaimed child handle released"); }
            }
            finally { attempt.Finish(null); }
        }
    }

    private static async Task ForceStopChecksAsync(Action<bool, string> check)
    {
        var sessions = new LaunchSessions(new Clock(), _ => { }, _ => { }, _ => { }, _ => { });
        var run = sessions.Begin(new());
        var wrapper = Process.GetCurrentProcess();
        run.AttachWrapper(wrapper);
        using var release = new ManualResetEventSlim();
        int calls = 0;
        var stop = run.ForceStopAsync(wrapper, _ => true, _ =>
        {
            Interlocked.Increment(ref calls);
            release.Wait(TimeSpan.FromSeconds(5));
            throw new InvalidOperationException();
        });
        check(run.Forced && !stop.IsCompleted, "forced stop returns before tree termination finishes");
        await run.ForceStopAsync(wrapper, _ => true, _ => Interlocked.Increment(ref calls));
        var game = Process.GetCurrentProcess();
        run.AttachGame(game, game.Id);
        check(!run.Forced && wrapper.Id == game.Id, "handoff retains the busy wrapper handle only");
        release.Set();
        check(await stop == null && calls == 1 && !run.Forced, "obsolete stop has no retry prompt or duplicate");
        var error = await run.ForceStopAsync(game, _ => true, _ => throw new InvalidOperationException());
        check(error != null && !run.Forced, "failed termination permits retry");
        release.Reset();
        var retry = run.ForceStopAsync(game, _ => true, _ => release.Wait(TimeSpan.FromSeconds(5)));
        run.Finish(0);
        var next = sessions.Begin(new());
        next.AttachGame(Process.GetCurrentProcess(), Environment.ProcessId);
        check(game.Id == Environment.ProcessId && run.Forced, "early exit retains busy handle and forced outcome");
        release.Set();
        check(await retry == null && !next.Forced && next == sessions.Active, "late stop preserves next attempt");
        next.Finish(0);
        foreach (var retired in new[] { wrapper, game })
        {
            try { _ = retired.Id; check(false, "retired process still attached"); }
            catch (InvalidOperationException) { check(true, "retired handle released after stop"); }
        }
    }
}
