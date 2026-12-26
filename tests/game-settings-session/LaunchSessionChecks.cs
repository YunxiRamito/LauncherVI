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
        var sessions = new LaunchSessions(clock, plugin.OnGameLaunching, plugin.OnGameStarted, plugin.OnGameExited);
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
        check(GameSettingsSession.Recovery && foreground.Finish(0) && sessions.Current == older &&
            !GameSettingsSession.Recovery && sessions.Plugin is null, "restore previous stop target without replaying plugins");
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
        check(sessions.Current is null && !GameSettingsSession.IsRunning, "all process ownership released");
    }
}
