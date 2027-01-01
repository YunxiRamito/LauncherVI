using System.Diagnostics;
using LauncherVI.Plugins;

namespace LauncherVI;

internal static class LaunchSessionChecks
{
    private sealed class Clock : TimeProvider
    {
        internal long Seconds;
        public override long TimestampFrequency => 1;
        public override long GetTimestamp() => Seconds;
    }

    private sealed class Observer : ILaunchObserver
    {
        internal readonly List<string> Events = [];
        internal GameExitInfo? Last;
        public void OnGameLaunching(LaunchSessionInfo info) => Events.Add("prepare " + info.RepositoryId);
        public void OnGameStarted(LaunchSessionInfo info) => Events.Add("start " + info.ProcessId);
        public void OnGameExited(GameExitInfo info)
        {
            Last = info;
            Events.Add("exit " + info.RepositoryId);
        }
    }

    internal static void Run(Action<bool, string> check)
    {
        var clock = new Clock();
        var plugin = new Observer();
        var legacy = new PluginLaunchNotifications(plugin, (_, error) => throw error);
        legacy.Started(new() { RepositoryId = "previous" });
        legacy.Exited(new() { RepositoryId = "previous" });
        check(plugin.Events.Count == 0, "late legacy registration ignores an unannounced attempt");
        legacy.Launching(new() { RepositoryId = "announced" });
        legacy.Exited(new() { RepositoryId = "announced" });
        legacy.Exited(new() { RepositoryId = "announced" });
        check(plugin.Events.SequenceEqual(["prepare announced", "exit announced"]),
            "the next legacy attempt closes exactly once");
        plugin.Events.Clear();
        var callbacks = legacy.Legacy ?? throw new InvalidOperationException();
        var sessions = new LaunchSessions(clock, callbacks.OnGameLaunching, callbacks.OnGameStarted,
            callbacks.OnGameExited, legacy.Notify);
        LaunchSessions.Attempt Begin(string id) => sessions.Begin(new() { RepositoryId = id });
        // Unstarted Process instances deliberately have no OS handles. PID reuse must not match.
        var normal = Begin("normal");
        clock.Seconds += 30;
        normal.AttachGame(new Process(), 42);
        check(normal.TryWatch() && !normal.TryWatch(), "only one watcher can claim a run");
        clock.Seconds += 120;
        check(normal.Finish(0) && !normal.Finish(0), "only one real exit schedules maintenance");
        check(plugin.Last is { DurationSeconds: 120, ExitCode: 0 } &&
            plugin.Events.SequenceEqual(["prepare normal", "start 42", "exit normal"]), "exclude preparation time");

        plugin.Events.Clear();
        foreach (string repo in new[] { "failed", "cancelled" })
        {
            var aborted = Begin(repo);
            aborted.AbortPreparation();
            aborted.AbortPreparation();
            check(plugin.Last is { DurationSeconds: 0, ExitCode: -1 }, "no running time before start");
        }
        check(plugin.Events.SequenceEqual(["prepare failed", "exit failed", "prepare cancelled", "exit cancelled"]),
            "one terminal notification per aborted launch without started");
        var old = Begin("old");
        old.AttachGame(new Process(), 42);
        old.TryWatch();
        var retry = Begin("retry");
        var next = new Process();
        retry.AttachGame(next, 42);
        old.AbortPreparation();
        check(!old.Finish(1) && sessions.Current == next && sessions.Plugin?.RepositoryId == "retry",
            "late exit cannot release retry even with same PID");
        retry.AbortPreparation();
        check(retry.TryWatch() && !retry.TryWatch(), "fallback watcher after cancellation following start");
        retry.Forced = true;
        check(retry.Finish(-1, 2.5) && plugin.Last is { DurationSeconds: 2.5, ExitCode: -1 },
            "actual process time wins over delayed watcher");
        check(plugin.Events.Count(e => e == "exit old") == 1 && plugin.Events.Count(e => e == "exit retry") == 1,
            "legacy replacement and force stop each close once");

        var script = Begin("custom");
        script.AttachGame(new Process(), 10, deferStarted: true);
        check(script.Finish(1, 0.25) && plugin.Last?.DurationSeconds == 0.25 &&
            plugin.Events.TakeLast(2).SequenceEqual(["prepare custom", "exit custom"]),
            "early custom script failure keeps the legacy grace period");
        var previous = Begin("previous");
        previous.AttachGame(new Process(), 11);
        var pending = Begin("pending");
        check(!previous.Finish(1) && sessions.Plugin?.RepositoryId == "pending",
            "no old crash recovery during the next handoff");
        pending.AbortPreparation();
        var background = Begin("background");
        var older = new Process();
        background.AttachGame(older, 14);
        var foreground = sessions.Begin(new() { RepositoryId = "foreground" }, recovery: true);
        foreground.AttachGame(new Process(), 15);
        check(sessions.Game.Recovery && foreground.Finish(0) && sessions.Current == older &&
            !sessions.Game.Recovery && sessions.Plugin is null, "restore previous stop target without replaying plugins");
        background.Finish(0);

        var wrapper = Begin("wrapper");
        var parent = new Process();
        wrapper.AttachWrapper(parent);
        clock.Seconds += 10;
        check(sessions.Current == parent && sessions.Plugin?.ProcessId == 0, "wrapper is stoppable but not a game");
        wrapper.AttachGame(new Process(), 7);
        clock.Seconds += 4;
        sessions.ClosePlugin();
        check(plugin.Last?.DurationSeconds == 4 && sessions.Current != parent, "handoff excludes wrapper time");
        int events = plugin.Events.Count;
        check(!wrapper.Finish(null) && plugin.Events.Count == events, "window close and cancelled wait");
        var noGame = Begin("no-window");
        noGame.AttachWrapper(new Process());
        noGame.AbortPreparation();
        check(noGame.TryWatch() && !noGame.Finish(0) && sessions.Plugin is null, "wrapper exit skips maintenance");
        check(sessions.Current is null && !sessions.Game.IsRunning, "all process ownership released");
        CheckConcurrentObservers(check);
        Engine.MirrorChecks.Run(check);
    }

    private sealed class Recorder : IGameProcessObserver
    {
        internal readonly List<GameProcessEvent> Changes = [];
        public void OnGameProcessChanged(GameProcessEvent change) => Changes.Add(change);
    }

    private sealed class Faulty : IGameProcessObserver, ILaunchHandoffObserver
    {
        public void OnGameProcessChanged(GameProcessEvent change) => throw new InvalidOperationException();
        public Task<bool> PrepareForGameLaunchAsync(CancellationToken cancellation) => Task.FromResult(true);
        public void OnGameLaunching(LaunchSessionInfo session) => throw new NotSupportedException();
        public void OnGameStarted(LaunchSessionInfo session) => throw new NotSupportedException();
        public void OnGameExited(GameExitInfo session) => throw new NotSupportedException();
    }

    private static void CheckConcurrentObservers(Action<bool, string> check)
    {
        var clock = new Clock();
        var legacy = new Observer();
        var recorder = new Recorder();
        var faulty = new Faulty();
        int errors = 0;
        var dual = new PluginLaunchNotifications(faulty, (_, _) => errors++);
        var observer = new PluginLaunchNotifications(recorder, (_, error) => throw error);
        check(dual.Legacy is null && dual.Handoff == faulty && observer.Legacy is null,
            "opt-in selects one lifecycle and preserves handoff");
        var sessions = new LaunchSessions(clock, legacy.OnGameLaunching, legacy.OnGameStarted, legacy.OnGameExited,
            change => { dual.Notify(change); observer.Notify(change); });
        LaunchSessions.Attempt Begin() => sessions.Begin(new() { RepositoryId = "same", Executable = "plan.exe" });
        var events = recorder.Changes;
        GameProcessEvent[] For(Guid id) => events.Where(e => e.AttemptId == id).ToArray();

        var first = Begin();
        var a = events.Single();
        clock.Seconds += 30;
        first.AttachGame(new Process(), 71);
        first.AttachGame(first.Process!, 71);
        first.ReportStarted(71);
        clock.Seconds += 10;
        var second = Begin();
        var b = events.Last();
        check(a.AttemptId != Guid.Empty && a.AttemptId != b.AttemptId && a.ProcessId == 0 &&
            b.Stage == GameProcessStage.Launching && events.Count == 3, "replacement leaves first process open");
        check(legacy.Last is { ExitCode: -1, DurationSeconds: 10 } &&
            legacy.Events.SequenceEqual(["prepare same", "start 71", "exit same", "prepare same"]),
            "legacy replacement closes before the second preparation");
        second.AttachGame(new Process(), 71);
        second.AbortPreparation();
        check(second.TryWatch() && events.Count == 4, "cancellation after start keeps observation until exit");
        clock.Seconds += 110;
        check(!first.Finish(3) && !first.Finish(4) && second.IsVisible &&
            For(a.AttemptId) is [{ Stage: GameProcessStage.Launching },
                { Stage: GameProcessStage.Started, ProcessId: 71 },
                { Stage: GameProcessStage.Exited, ProcessId: 71, ExitCode: 3, DurationSeconds: 120 }],
            "late exit with reused PID goes to the original attempt exactly once");
        second.Forced = true;
        check(second.Finish(-1, 2.5) && For(b.AttemptId).Length == 3 &&
            events.Last() is { Stage: GameProcessStage.Exited, ProcessId: 71, ExitCode: -1, DurationSeconds: 2.5 },
            "force stop retains measured time and known negative exit code");
        check(legacy.Events.SequenceEqual(["prepare same", "start 71", "exit same", "prepare same", "start 71", "exit same"]),
            "legacy never receives a second exit for a superseded run");

        var cancelled = Begin();
        cancelled.AttachWrapper(new Process());
        cancelled.AbortPreparation();
        cancelled.AbortPreparation();
        var abort = events.Last();
        var retry = Begin();
        retry.AttachWrapper(new Process());
        clock.Seconds += 20;
        cancelled.Finish(0);
        retry.AttachGame(new Process(), 99);
        clock.Seconds += 4;
        retry.Finish(0);
        check(abort is { Stage: GameProcessStage.Aborted, ProcessId: 0, ExitCode: null, DurationSeconds: 0 } &&
            For(abort.AttemptId).Length == 2 && events.Last().AttemptId != abort.AttemptId,
            "cancelled wrapper cannot end retry");
        check(For(events.Last().AttemptId) is [{ ProcessId: 0 }, { ProcessId: 99 },
            { Stage: GameProcessStage.Exited, ProcessId: 99, DurationSeconds: 4 }],
            "only the verified child starts the retry clock");
        var script = Begin();
        script.AttachGame(new Process(), 42, deferStarted: true);
        script.Finish(2, 0.25);
        check(events[^2] is { Stage: GameProcessStage.Started, ProcessId: 42 } &&
            events[^1] is { Stage: GameProcessStage.Exited, ProcessId: 42, ExitCode: 2, DurationSeconds: 0.25 } &&
            legacy.Events.TakeLast(2).SequenceEqual(["prepare same", "exit same"]), "script grace applies only to legacy");

        var old = Begin();
        old.AttachGame(new Process(), 10);
        var failed = Begin();
        failed.AbortPreparation();
        check(events.Last().Stage == GameProcessStage.Aborted && sessions.Plugin is null &&
            sessions.Current == old.Process, "failed second launch never replays the first to legacy observers");
        var live = Begin();
        live.AttachGame(new Process(), 11);
        sessions.EndObservation();
        int count = events.Count;
        sessions.EndObservation();
        old.Finish(null);
        live.Finish(0);
        check(events.Count == count && events.TakeLast(2).All(e => e.Stage == GameProcessStage.Detached &&
            e.ExitCode is null) && events.TakeLast(2).Select(e => e.ProcessId).Order().SequenceEqual([10, 11]),
            "window close detaches both processes once without fabricating an exit");
        check(errors == events.Count && sessions.Current is null, "each observer exception isolated");
        var replacement = new Recorder();
        var reloaded = new PluginLaunchNotifications(replacement, (_, error) => throw error);
        reloaded.Notify(events[1]);
        reloaded.Notify(events[4]);
        check(replacement.Changes.Count == 0, "a hot replacement cannot inherit orphan starts or exits");
        reloaded.Notify(a);
        reloaded.Notify(a);
        reloaded.Notify(events[1]);
        reloaded.Notify(events[1]);
        reloaded.Notify(events[4] with { ProcessId = 72 });
        reloaded.Notify(events[4]);
        reloaded.Notify(events[4]);
        check(replacement.Changes.SequenceEqual(For(a.AttemptId)),
            "duplicate transitions and wrong-PID exits cannot corrupt the matching subscription");
    }
}
