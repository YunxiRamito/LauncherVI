using System.Diagnostics;
using LauncherVI;
using LauncherVI.Engine;

if (args is ["--exit-probe", var exitCode])
{
    Environment.ExitCode = int.Parse(exitCode);
    return;
}
if (args is ["--darner-window-probe"])
{
    DarnerPreloadWindowChecks.RunChild();
    return;
}
if (args is ["--darner-probe"])
{
    await Console.In.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15));
    Environment.ExitCode = 37;
    return;
}

int checks = 0;
void Check(bool condition, string reason)
{
    if (!condition) throw new InvalidOperationException(reason);
    checks++;
}

{
    foreach (string failure in new[] { "exit-notice", "observation", "shaders", "dumps", "deferred-exit", "availability", "stop-button", "close" })
    {
        var faults = new List<string>();
        var calls = new List<string>();
        using var modules = new ModuleManager(fault => faults.Add(fault.Operation));
        bool closed = false;
        void Step(string name)
        {
            calls.Add(name);
            if (failure == "close" && name == "shaders") closed = true;
            if (name == failure) throw new InvalidOperationException(name);
        }
        var releaseSessions = new LaunchSessions(TimeProvider.System, _ => { }, _ => { }, _ => Step("exit-notice"),
            change => { if (change.Stage == LauncherVI.Plugins.GameProcessStage.Exited) Step("observation"); });
        var pendingExit = new GameSettingsSession.DeferredExit(releaseSessions.Game);
        var active = releaseSessions.Begin(new() { RepositoryId = "release" });
        active.AttachGame(new Process(), 17);
        Check(pendingExit.Request(), "hold launcher exit until game release");
        void Complete() => GameRelease.Complete(active, 0, 1, modules.GameLaunch, pendingExit,
            () => closed, () => false, () => Step("shaders"), () => Step("dumps"),
            () => Step("deferred-exit"), () => Step("availability"), () => Step("stop-button"));
        Complete();
        Check(!releaseSessions.Game.IsRunning && releaseSessions.Active == null, "session released after " + failure);
        if (failure == "close")
            Check(calls.SequenceEqual(["exit-notice", "observation", "shaders"]), "no work after close");
        else
            Check(calls.SequenceEqual(["exit-notice", "observation", "shaders", "dumps", "deferred-exit", "availability", "stop-button"])
                && faults.SequenceEqual(["game." + failure]), "independent release after " + failure);
        closed = true;
        Complete();
        Check(calls.Count == (failure == "close" ? 3 : 7), "repeat release after " + failure);
    }
    foreach (var point in new[] { "closing", "opening", "cancel" })
    {
        List<string> notices = [];
        List<string> stages = [];
        LaunchSessions? reentrant = null;
        reentrant = new LaunchSessions(TimeProvider.System,
            info => notices.Add("begin " + info.RepositoryId), _ => { }, info =>
            {
                notices.Add("end " + info.RepositoryId);
                if (point == "closing" && info.RepositoryId == "old")
                    reentrant!.Begin(new() { RepositoryId = "new" });
            }, change =>
            {
                stages.Add($"{change.RepositoryId} {change.Stage}");
                if (change is { RepositoryId: "outer", Stage: LauncherVI.Plugins.GameProcessStage.Launching })
                {
                    if (point == "opening") reentrant!.Begin(new() { RepositoryId = "new" });
                    if (point == "cancel") reentrant!.ClosePlugin();
                }
            });
        reentrant.Begin(new() { RepositoryId = "old" });
        var stale = reentrant.Begin(new() { RepositoryId = "outer" });
        Check(!stale.IsVisible && reentrant.Plugin?.RepositoryId == (point == "cancel" ? null : "new"),
            "latest session owns synchronous reentry " + point);
        reentrant.ClosePlugin();
        reentrant.ClosePlugin();
        Check(notices.SequenceEqual(point == "cancel" ? ["begin old", "end old"] :
            new[] { "begin old", "end old", "begin new", "end new" }), "paired legacy notifications " + point);
        Check(stages.Count == (point == "opening" ? 6 : 4) && stages.Distinct().Count() == stages.Count &&
            stages.Count(x => x.EndsWith("Aborted")) == stages.Count / 2, "paired process stages " + point);
    }
    var launches = new LaunchSessions(TimeProvider.System, _ => { }, _ => { }, _ => { }, _ => { });
    using var child = new Process();
    var first = launches.Begin(new() { RepositoryId = "original", Executable = "game.exe" });
    first.AttachGame(child, 17, deferStarted: true);
    Check(launches.VisibleGame is null, "unreported process");
    first.ReportStarted(17);
    first.Info.RepositoryId = "edited";
    first.Info.ProcessId = 19;
    Check(launches.VisibleGame is { Session.RepositoryId: "original", Session.ProcessId: 17 } pair &&
        ReferenceEquals(pair.Process, child), "immutable process target");
    var retry = launches.Begin(new() { RepositoryId = "retry" });
    Check(launches.VisibleGame is null, "previous game cannot be a retry target");
    retry.AbortPreparation();
    launches.EndObservation();
    Check(launches.VisibleGame is null, "closed target");
    first.Finish(0);
}

foreach (string scenario in new[] { "stale", "failure", "record" })
{
    var sessions = new LaunchSessions(TimeProvider.System, _ => { }, _ => { }, _ => { }, _ => { });
    var faults = new List<string>();
    using var modules = new ModuleManager(fault => faults.Add(fault.Operation));
    bool current = true, watched = false, reported = false;
    int cleanup = 0;
    bool started = await GameExitRetry.RunAsync(modules.GameLaunch,
        () =>
        {
            current = scenario != "stale";
            return Task.FromResult(sessions.Begin(new() { RepositoryId = "retry" }));
        },
        () => current,
        _ => scenario == "record" ? Process.GetCurrentProcess() : throw new IOException(),
        () => { },
        a => { watched = true; a.Finish(0); return Task.CompletedTask; },
        () => throw new IOException(), _ => reported = true,
        a => { cleanup++; a?.AbortPreparation(); });
    Check(cleanup == 1 && started == (scenario == "record") && watched == started &&
        reported == (scenario == "failure") && faults.Contains("game.series-s-record") == started,
        $"retry lifecycle {scenario}");
}

var crash = new GameExitResult(new GameExitObservation(1, DateTime.UnixEpoch, null, 1, 123, "probe.exe"),
    Forced: false, StartupFailure: true, Retried: false);
var original = new LaunchPlan
{
    Exe = "probe.exe", Workdir = "test", Args = ["run"], Env = new() { ["a"] = "b" },
    Context = new() { ["key"] = "value" }, Notes = ["original"]
};
var series = GameExitRetry.Select(crash, original, null, null, true, new());
Check(series is { Kind: GameRetryKind.SeriesS } && series.Plan.Args.SequenceEqual(["run", "--test-retry"]),
    "eligible startup failure uses the adapter's Series S arguments");
series!.Plan.Env.Clear();
series.Plan.Context.Clear();
series.Plan.Notes.Clear();
Check(original.Args.Count == 1 && original.Env["a"] == "b" && original.Context["key"] == "value"
    && original.Notes.Single() == "original", "Series S plugin contributions cannot change original evidence");
Check(GameExitRetry.Select(crash, original, null, null, false, new()) is null &&
    GameExitRetry.Select(crash, original, null, null, true, new(Supported: false)) is null &&
    GameExitRetry.Select(crash, original, null, null, true, new(Configured: true)) is null,
    "opt-out, unsupported and already-configured Series S");
Check(GameExitRetry.Select(crash, new LaunchPlan { Workdir = "fatal" }, null, null, true, new()) is null,
    "fatal log from this run blocks Series S");
Check(GameExitRetry.Select(crash with { Evidence = crash.Evidence with { Code = 78 } }, original, null, null,
    true, new()) is null, "unknown exit is not a reason to switch profiles");
Check(GameExitRetry.Select(crash with { Retried = true }, original, null, null, true, new()) is null,
    "a previous Larp or Series S retry blocks a later Series S retry");

var root = Environment.GetEnvironmentVariable("GTAVI_TMP") ?? AppContext.BaseDirectory;
var package = Path.Combine(root, "exit-probe-" + Guid.NewGuid().ToString("N"));
var shaders = Path.Combine(package, "shader-replace");
Directory.CreateDirectory(shaders);
try
{
    var larp = new LaunchPlan { Exe = Path.Combine(package, "larp.exe"), Workdir = package,
        Args = ["run", "--", "game-arg"], Env = new() { ["LARP_FRAME_GENERATION"] = "1" }, Notes = ["original"] };
    var output = new LauncherLarpLaunch.Output();
    Check(GameExitRetry.Select(crash, larp, output, null, true, new()) is null,
        "an ineligible Larp failure cannot become a Series S retry");
    output.Observe("host GPU device removed");
    var gpu = new GpuAdapter("Nvidia", 4096, "test");
    var recovery = GameExitRetry.Select(crash, larp, output, gpu, true, new());
    Check(recovery is { Kind: GameRetryKind.Larp } && recovery.Plan.Args.Contains("1600")
        && recovery.Plan.Args.TakeLast(2).SequenceEqual(["--", "game-arg"]), "actual Larp limits and passthrough preserved");
    var cloud = new CloudBackupSession();
    int records = 0, reports = 0;
    var lower = recovery!.Prepare(gpu, cloud, () => records++, _ => reports++);
    var fallback = series.Prepare(gpu, cloud, () => records++, _ => reports++);
    Check(lower.Output != null && lower.Output != output && lower.Gpu == gpu && lower.Record == null &&
        lower.Hint == "launchLarpRecovery" && lower.Cloud == cloud, "Larp has fresh output and carries backup");
    fallback.Record?.Invoke();
    fallback.Failure(new InvalidOperationException());
    Check(fallback.Output == null && fallback.Gpu == null && fallback.Cloud == cloud &&
        fallback.Hint == "launchSeriesSRetry" && records == 1 && reports == 1, "Series S records and carries backup");
    recovery.Plan.Notes.Clear();
    recovery.Plan.Env.Clear();
    Check(larp.Notes.Count == 1 && larp.Env["LARP_FRAME_GENERATION"] == "1" && larp.Args.Count == 3,
        "Larp contributions cannot modify original evidence");
    Check(GameExitRetry.Select(crash with { Retried = true }, larp, output, gpu, true, new()) is null,
        "a previous Series S or Larp retry blocks a later Larp retry");
    Check(GameExitRetry.Select(crash with { CloseRequested = true }, larp, output, gpu, true, new()) is null,
        "an explicit close request suppresses Larp recovery");
}
finally
{
    Directory.Delete(shaders);
    Directory.Delete(package);
}

foreach (var (code, forced, world) in new[] { (0, false, false), (1, true, false),
    (unchecked((int)0xC000013A), false, false), (1, false, true) })
{
    using var run = new Replay(code);
    run.Attempt.Forced = forced;
    var result = await run.ObserveAsync(enteredWorld: world);
    Check(result is { StartupFailure: false } && result.Value.Forced == forced, "ineligible for a startup retry");
    bool attempted = false;
    Check(!await run.Flow.TryRestartAsync(() => Task.FromResult(attempted = true)) && !attempted,
        "clean exit, force stop, console shutdown and gameplay cannot restart");
    run.Flow.Dispose();
    Check(run.Samples is [{ } sample] && sample.Code == code && sample.Forced == forced, "one authoritative outcome");
    Check(run.ReleasedOnce && run.Flow.CanPresent, "release ownership before window actions");
}

{
    using var run = new Replay(1);
    var process = run.Attempt.Process!;
    int calls = 0;
    run.Attempt.PreparationClose = _ => false;
    Check(!await run.Sessions.RequestCloseAsync(process, default) && !run.Attempt.CloseRequested &&
        run.Sessions.Stops.ActionFor(process, long.MaxValue) == GameSettingsSession.StopAction.Close,
        "a disappearing audio dialog cannot arm a forced stop for the game");
    run.Attempt.PreparationClose = target => target == process && ++calls == 1;
    Check(await run.Sessions.RequestCloseAsync(process, default) && calls == 1 && run.Attempt.CloseRequested,
        "CNF stop uses the active preparation dialog");
    Check(!await run.Sessions.RequestCloseAsync(process, default) && calls == 1,
        "CNF stop is posted once");
}

foreach (bool sent in new[] { true, false })
{
    using var run = new Replay(1);
    var process = run.Attempt.Process!;
    using var other = new Process();
    Check(!await run.Sessions.RequestCloseAsync(other, default, _ => throw new Exception("wrong process"))
        && !run.Attempt.CloseRequested, "a stale stop button cannot suppress a different game's recovery");
    using var gate = new ManualResetEventSlim();
    var pending = run.Sessions.RequestCloseAsync(process, default, target =>
        target == process && gate.Wait(TimeSpan.FromSeconds(5)) && sent);
    Check(!pending.IsCompleted && run.Attempt.CloseRequested &&
        run.Sessions.Stops.ActionFor(process, long.MaxValue) == GameSettingsSession.StopAction.Wait,
        "even a slow close cannot escalate during dispatch");
    Check(!await run.Sessions.RequestCloseAsync(process, default, _ => throw new Exception("duplicate")),
        "stop reentry ignored");
    gate.Set();
    bool posted = await pending;
    Check(posted == sent && run.Sessions.Stops.ActionFor(process, Environment.TickCount64) ==
        (sent ? GameSettingsSession.StopAction.Wait : GameSettingsSession.StopAction.Force),
        "only a delivered close request needs the double-click grace period");
    var result = await run.ObserveAsync();
    Check(result is { Evidence.Code: 1, Forced: false, CloseRequested: true, CanRetry: false }
        && !run.Attempt.CloseRequested && run.ReleasedOnce, "intent survives release without falsifying the exit code");
    Check(GameExitRetry.Select(result!.Value, original, null, null, true, new()) is null &&
        !await run.Flow.TryRestartAsync(() => throw new Exception("restarted a stopped game")) && run.Faults.Count == 0,
        "a nonzero exit after Stop cannot restart with Series S or another plan");
    run.Flow.Dispose();
    Check(run.Samples is [{ Code: 1, Forced: false }], "a requested close never becomes a forced sample");
}

{
    var sessions = new LaunchSessions(TimeProvider.System, _ => { }, _ => { }, _ => { }, _ => { });
    LaunchSessions.StopPlan? Plan(bool pending = false, int generation = 1, bool closing = false) =>
        sessions.PlanStop(closing, pending, false, generation, _ => true, 100);
    Check(Plan() is null && Plan(true, closing: true) is null, "ignore idle and closing stop clicks");
    Check(Plan(true) is { Target: null, Pending: true } && Plan(true) != Plan(true, 2), "cancel only the same deployment");
    var first = sessions.Begin(new() { RepositoryId = "earlier" });
    var earlier = new Process();
    first.AttachGame(earlier, 21);
    var originalStop = new LaunchSessions.TrayCommand(Plan(), true);
    var preview = new LaunchSessions.TrayCommand(Plan(pending: true, closing: true), true);
    Check(preview.Action == LaunchSessions.TrayAction.Show && originalStop.Resolve(preview) == LaunchSessions.TrayAction.Show &&
        preview.Resolve(originalStop) == LaunchSessions.TrayAction.Show, "loading preview suppresses stale tray actions");
    var last = sessions.Begin(new() { RepositoryId = "later" });
    last.AttachGame(new Process(), 22);
    var latestStop = new LaunchSessions.TrayCommand(Plan(), true);
    Check(originalStop.Resolve(latestStop) == LaunchSessions.TrayAction.Show &&
        latestStop.Resolve(latestStop) == LaunchSessions.TrayAction.Stop, "tray stop cannot follow a replacement");
    bool Running(Process target) => target == earlier;
    var occupied = new LaunchSessions.TrayCommand(sessions.PlanStop(false, false, false, 1, Running, 100),
        sessions.AnyRunning(Running));
    Check(occupied.Occupied && occupied.Plan == null && occupied.Action == LaunchSessions.TrayAction.Show,
        "earlier game blocks start without redirecting stop");
    Check(last.NeedsWatcher, "attached process needs an exit observer");
    last.Finish(0);
    Check(!last.NeedsWatcher && !last.TryWatch(), "released process cannot acquire a watcher");
    Check(latestStop.Resolve(new(Plan(), true)) == LaunchSessions.TrayAction.Show, "stale tray stop cannot target earlier game");
    first.Finish(0);
    var idle = new LaunchSessions.TrayCommand(Plan(), sessions.AnyRunning(Running));
    Check(idle.Action == LaunchSessions.TrayAction.Start && idle.Resolve(occupied) == LaunchSessions.TrayAction.Show,
        "tray launch requires unchanged idle state");
    var attempt = sessions.Begin(new() { RepositoryId = "fast-close" });
    var process = new Process();
    attempt.AttachGame(process, 42);
    var firstPlan = Plan();
    Check(firstPlan is { Action: GameSettingsSession.StopAction.Close } && firstPlan.Value.Target == process,
        "normal stop belongs to exact process");
    Check(attempt.TryWatch() && Plan(true) is { Target: null } && Plan() == firstPlan,
        "deployment cancellation leaves existing watcher alone");
    using var release = new ManualResetEventSlim();
    var closing = sessions.RequestCloseAsync(process, default, _ => !release.Wait(TimeSpan.FromSeconds(5)));
    Check(Plan() is { Action: GameSettingsSession.StopAction.Wait }, "pending close never escalates");
    attempt.Finish(1);
    Check(Plan() != firstPlan, "expired stop plan after process exit");
    release.Set();
    bool sent = await closing;
    Check(!sent && !sessions.Stops.Requested(process) && sessions.Active is null,
        "finishing during close dispatch cannot resurrect a stop request for a disposed process");
}

{
    using var run = new Replay(1);
    var target = run.Attempt.Process!;
    Check(!await run.Sessions.RequestCloseAsync(target, default, _ => throw new InvalidOperationException())
        && run.Sessions.Stops.ActionFor(target, Environment.TickCount64) == GameSettingsSession.StopAction.Force,
        "a failed dispatch releases the wait without killing the game");
    run.Sessions.Stops.Record(target, true, Environment.TickCount64);
    using var stop = new CancellationTokenSource();
    var grace = run.Sessions.WaitForGraceAsync(target, stop.Token);
    stop.Cancel();
    try { await grace; throw new Exception("grace ignored cancellation"); }
    catch (OperationCanceledException) { Check(grace.IsCanceled, "window closure cancels grace"); }
}

foreach (bool custom in new[] { false, true })
{
    using var run = new Replay(23);
    var result = await run.ObserveAsync(custom: custom);
    Check(result is { StartupFailure: true, Crashed: true, Evidence: { Code: 23, Seconds: >= 0, Ended: not null } },
        "real child exit evidence captured before release");
    var evidence = result!.Value.Evidence;
    Check(custom ? evidence is { PublicProcessId: null, Executable: null }
        : evidence.PublicProcessId == run.Id && evidence.Executable == "probe.exe", "custom executable and PID stay private");
    Check(run.Events.SequenceEqual(["report", "snapshot", "release", "dispose"]), "both writes start before release");
    Check(run.ReleasedOnce && !run.Attempt.Finish(99), "duplicate release refused");
    using var duplicate = run.CreateFlow();
    Check(await duplicate.ObserveAsync(null, false, true, () => null, _ => throw new InvalidOperationException(),
        _ => throw new InvalidOperationException(), (_, _, _) => throw new InvalidOperationException()) is null,
        "only the first watcher owns this process");
    duplicate.Dispose();
    Check(run.Samples.Count == 0, "duplicate watcher cannot settle the sampler");
    run.Flow.PublishSample("observed");
    run.Flow.Dispose();
    Check(run.Samples is [{ Code: 23, Summary: "observed" }], "detailed summary published exactly once");
}

foreach (bool custom in new[] { true, false })
{
    using var run = new Replay(42);
    string? version = "captured";
    bool recorded = false;
    Check(run.Flow.ResolveVersion(version, () => throw new IOException()) == version && run.Faults.Count == 0,
        "exit uses captured version without reading settings");
    var observed = await run.ObserveAsync(custom: custom, record: () =>
    {
        version = run.Flow.ResolveVersion(null, () => throw new IOException());
        recorded = true;
        return Task.CompletedTask;
    }, snapshot: () => throw new IOException(), worldProbe: () => throw new InvalidDataException());
    Check(recorded && version is null && run.ReleasedOnce && !run.Sessions.Game.IsRunning &&
        run.Faults.SequenceEqual(["game.world", "game.version", "game.snapshot"]),
        "diagnostic failure and missing version still release and report");
    Check(observed is { Crashed: true, Evidence.Code: 42 } && (!custom ||
        observed.Value.Evidence is { PublicProcessId: null, Executable: null }),
        "crash privacy survives diagnostic failure");
}

foreach (bool failReport in new[] { true, false })
{
    using var run = new Replay(0);
    run.Attempt.LocalMetrics = Task.FromException(new IOException());
    await run.ObserveAsync(record: () => failReport ? throw new IOException() : Task.CompletedTask,
        snapshot: () => failReport ? Task.CompletedTask : Task.FromException(new IOException()));
    Check(run.Faults.SequenceEqual([failReport ? "game.report" : "game.snapshot", "game.metrics"]),
        "report, snapshot and metrics failures are observed independently");
    Check(run.ReleasedOnce && run.Events.Contains("report") && run.Events.Contains("snapshot"),
        "sync or async write failure cannot strand a process or skip a sibling write");
    var next = run.Sessions.Begin(new() { RepositoryId = "next" });
    next.AttachGame(new Process(), run.Id);
    Check(next.Finish(0) && !run.Sessions.Game.IsRunning, "new session can finish after a write failure");
}

using (var run = new Replay(1))
{
    using var retried = run.CreateFlow(retried: true);
    var result = await retried.ObserveAsync("probe.exe", false, true, () => null, _ => Task.CompletedTask,
        _ => Task.CompletedTask, (attempt, code, seconds) => attempt.Finish(code, seconds));
    Check(result is { StartupFailure: true, CanRetry: false } &&
        !await retried.TryRestartAsync(() => Task.FromResult(true)), "a retried process is diagnosed without another restart");
}

using (var run = new Replay(1))
{
    Check(run.Deferred.Request(), "exit deferred for a tracked game");
    run.Attempt.LocalMetrics = run.SamplingFinished.Task;
    await run.ObserveAsync();
    Check(run.Events.SequenceEqual(["sample", "report", "snapshot", "release", "dispose", "quit"]),
        "deferred crash settles the sampler before waiting for its metrics");
    Check(run.ReleasedOnce && !run.Flow.CanPresent && !run.Deferred.TryComplete(), "deferred quit completes only once");
}

using (var run = new Replay(1))
{
    var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    run.Deferred.Request();
    await run.ObserveAsync(record: () => pending.Task).WaitAsync(TimeSpan.FromSeconds(8));
    Check(!pending.Task.IsCompleted && run.ReleasedOnce && run.Events.Last() == "quit",
        "a stalled report cannot hold deferred quit");
    pending.SetException(new IOException());
    Check(await run.FirstFault.Task.WaitAsync(TimeSpan.FromSeconds(3)) == "game.report",
        "a late report exception remains observed");
}

foreach (bool throwOnRetry in new[] { false, true })
{
    using var run = new Replay(1);
    await run.ObserveAsync();
    bool sampleReady = false;
    bool restarted = await run.Flow.TryRestartAsync(() =>
    {
        sampleReady = run.SamplingFinished.Task.IsCompletedSuccessfully;
        var failed = run.Sessions.Begin(new() { RepositoryId = "same" }, recovery: true);
        failed.AbortPreparation();
        return throwOnRetry ? throw new IOException() : Task.FromResult(false);
    });
    Check(!restarted && sampleReady && await run.Flow.WaitForReportAsync(),
        "a rejected or faulted retry still allows the original crash dialog");
    Check(run.Faults.Contains("game.retry") == throwOnRetry, "retry fault is isolated");
    Check(!await run.Flow.TryRestartAsync(() => Task.FromResult(true)), "at most one retry per exit");
    run.Flow.PublishSample("late details");
    Check(run.Samples is [{ Code: 1, Summary: null }], "late analysis cannot overwrite the original sample");
}

using (var run = new Replay(1))
{
    await run.ObserveAsync();
    bool restarted = await run.Flow.TryRestartAsync(() =>
    {
        var retry = run.Sessions.Begin(new() { RepositoryId = "same" });
        retry.AttachGame(new Process(), run.Id);
        retry.Finish(0);
        return Task.FromResult(true);
    });
    Check(restarted && !run.Flow.CanPresent && run.Samples.Count == 1,
        "even a short-lived retry with the same PID supersedes the original crash");
}

using (var run = new Replay(1))
{
    var next = run.Sessions.Begin(new() { RepositoryId = "next" });
    next.AttachGame(new Process(), run.Id);
    Check(await run.ObserveAsync() is null && run.Sessions.Active == next && !run.Flow.CanPresent,
        "an older exit cannot release or restore a newer game");
    Check(run.ReleasedOnce && run.Samples is [{ Code: 1 }] && next.Finish(0), "older outcome and release still completed");
    Check(!run.Flow.CanPresent, "the old UI stays retired after the newer game ends");
}

using (var run = new Replay(1))
{
    var next = run.Sessions.Begin(new() { RepositoryId = "same" });
    next.AttachGame(new Process(), run.Id);
    next.Finish(0);
    Check(await run.ObserveAsync() is null && run.ReleasedOnce && !run.Flow.CanPresent,
        "a newer game that already exited still supersedes the old run");
}

using (var run = new Replay(1))
{
    var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    await run.ObserveAsync(record: () => pending.Task, worldProbe: () => throw new IOException());
    Check(run.Faults.SequenceEqual(["game.world"]) && run.ReleasedOnce && run.Events.Contains("snapshot"),
        "a broken world probe cannot skip the original writes and release");
    Check(!await run.Flow.TryRestartAsync(() => Task.FromResult(true)) &&
        await run.Flow.WaitForReportAsync().WaitAsync(TimeSpan.FromSeconds(3)) && !pending.Task.IsCompleted,
        "unknown world state disables retry but a slow report cannot suppress the dialog");
    pending.SetResult();
}

using (var run = new Replay(1))
{
    var report = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    await run.ObserveAsync(record: () => report.Task);
    var waiting = run.Flow.WaitForReportAsync();
    run.WindowOpen = false;
    report.SetResult();
    Check(!await waiting && !await run.Flow.TryRestartAsync(() => Task.FromResult(true)),
        "closing during the history grace period suppresses late dialogs and retries");
}

using (var run = new Replay(0))
{
    await run.ObserveAsync(record: () => { run.Modules.RequestStop(); return Task.CompletedTask; });
    Check(run.Events.Contains("snapshot") && run.ReleasedOnce && !run.Flow.CanPresent,
        "stop during a report still starts the in-flight snapshot");
}

foreach (string change in new[] { "current", "close", "new launch", "stop after show" })
{
    using var run = new Replay(1);
    await run.ObserveAsync();
    Check(await run.Flow.WaitForReportAsync(), "eligible when the crash dialog joins the queue");
    var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    async Task<bool> OpenWhenReadyAsync(Func<bool> canShow)
    {
        await gate.Task;
        return canShow();
    }
    Func<bool> current = () => run.Flow.CanPresent;
    var queued = OpenWhenReadyAsync(current);
    if (change == "close") run.WindowOpen = false;
    if (change == "new launch")
    {
        var newer = run.Sessions.Begin(new() { RepositoryId = "same" });
        newer.AttachGame(new Process(), run.Id);
        newer.Finish(0);
    }
    gate.SetResult();
    Check(await queued == (change is "current" or "stop after show"),
        $"dialog queue revalidates the original exit after waiting: {change}");
    if (change == "stop after show") run.Modules.RequestStop();
    Check(current() == (change == "current"), $"post-dialog actions require a current run: {change}");
}

using (var run = new Replay(1))
{
    run.Modules.RequestStop();
    Check(await run.ObserveAsync() is null && run.ReleasedOnce, "cancelled wait releases without inventing evidence");
    run.Flow.Dispose();
    Check(run.Samples is [{ Code: null }] && !run.Events.Contains("report") && !run.Events.Contains("snapshot"),
        "a cancelled wait always unblocks the sampler");
}

await PluginSessionChecks.RunAsync(Check);
await GameStartChecks.RunAsync(Check);
await DarnerStartChecks.RunAsync(Check);
for (int broken = 0; broken < 5; broken++)
{
    int reports = 0;
    using var modules = new ModuleManager(_ => reports++);
    var calls = new int[5];
    var route = GameOutput.Route(modules.GameLaunch, Enumerable.Range(0, 5)
        .Select<int, (string, Action<string>?)>(i => ("sink", line =>
        {
            if (i == broken && line == "bad") throw new IOException();
            calls[i]++;
        })).ToArray());
    route("bad");
    route("bad");
    route("ok");
    Check(reports == 1 && calls[broken] == 1 && calls.Sum() == 13, $"output fault isolated at {broken}");
    long before = GC.GetAllocatedBytesForCurrentThread();
    for (int i = 0; i < 1000; i++) route("ok");
    Check(GC.GetAllocatedBytesForCurrentThread() == before, "no per-line dispatch allocation");
    modules.RequestStop();
    route("late");
    Check(calls.Sum() == 5013, "ignore output after shutdown");
}

foreach (var scenario in new[] { "hint", "restore", "backup", "close", "replace", "forced", "early", "crash", "crash-close" })
{
    bool crashReplay = scenario.StartsWith("crash", StringComparison.Ordinal);
    using var run = new Replay(crashReplay ? 1 : 0);
    run.Attempt.Forced = scenario == "forced";
    await run.ObserveAsync();
    List<string> steps = [];
    void Step(string step)
    {
        steps.Add(step);
        if (scenario == step || (scenario == "crash" && step == "restore")) throw new InvalidOperationException(step);
        if ((scenario == "close" && step == "hint") || (scenario == "crash-close" && step == "restore"))
            run.WindowOpen = false;
        if (scenario == "replace" && step == "restore") run.Sessions.Begin(new() { RepositoryId = "next" }).Finish(null);
    }
    Task Present() => run.Flow.PresentAsync(() => Step("hint"), () => Step("restore"), scenario == "early",
        () => { Step("backup"); return Task.CompletedTask; });
    await Present();
    await Present();
    run.Flow.Dispose();
    string[] expected = scenario switch
    {
        "close" => ["hint"],
        "replace" or "early" or "forced" => ["hint", "restore"],
        "crash" => ["restore", "hint"],
        "crash-close" => ["restore"],
        _ => ["hint", "restore", "backup"]
    };
    Check(steps.SequenceEqual(expected), "independent exit steps " + scenario);
    Check(run.ReleasedOnce && run.Samples.Count == 1, "exit cleanup " + scenario);
    if (scenario is "hint" or "restore" or "backup" or "crash")
        Check(run.Faults.SequenceEqual(["game." + (crashReplay ? "restore" : scenario)]), "exit isolation " + scenario);
}

await GameRunSamplingChecks.RunAsync(Check);
await GameExitCompletionChecks.RunAsync(Check);
Check(Replay.AllGames.Count > 0 && Replay.AllGames.All(game => !game.IsRunning), "all settings sessions released");
Console.WriteLine($"Game exit checks passed: {checks}");

sealed class Replay : IDisposable
{
    internal static readonly List<GameSettingsSession> AllGames = [];
    private sealed class ProbeProcess(List<string> events) : Process
    {
        protected override void Dispose(bool disposing)
        {
            if (disposing) events.Add("dispose");
            base.Dispose(disposing);
        }
    }

    internal readonly List<string> Faults = [];
    internal readonly List<string> Events = [];
    internal readonly List<(int? Code, bool Forced, string? Summary)> Samples = [];
    internal readonly TaskCompletionSource SamplingFinished = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal readonly TaskCompletionSource<string> FirstFault = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal readonly LaunchSessions Sessions = new(TimeProvider.System, _ => { }, _ => { }, _ => { }, _ => { });
    internal readonly GameSettingsSession.DeferredExit Deferred;
    internal readonly ModuleManager Modules;
    internal readonly LaunchSessions.Attempt Attempt;
    internal readonly GameExitFlow Flow;
    internal readonly int Id;
    internal bool WindowOpen = true;
    internal bool ReleasedOnce => Events.Count(e => e == "release") == 1 && Events.Count(e => e == "dispose") == 1;

    internal Replay(int code)
    {
        Deferred = new(Sessions.Game);
        AllGames.Add(Sessions.Game);
        Modules = new(fault =>
        {
            Faults.Add(fault.Operation);
            FirstFault.TrySetResult(fault.Operation);
        });
        Attempt = Sessions.Begin(new() { RepositoryId = "same" });
        var info = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true };
        if (Path.GetFileNameWithoutExtension(info.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            info.ArgumentList.Add(typeof(Replay).Assembly.Location);
        info.ArgumentList.Add("--exit-probe");
        info.ArgumentList.Add(code.ToString());
        var process = new ProbeProcess(Events) { StartInfo = info };
        if (!process.Start()) throw new InvalidOperationException("Could not start the exit probe.");
        Id = process.Id;
        Attempt.AttachGame(process, Id);
        Flow = CreateFlow();
    }

    internal GameExitFlow CreateFlow(bool retried = false) => new(Attempt, Modules.GameLaunch, Deferred, () => WindowOpen,
        (code, forced, summary) =>
        {
            Events.Add("sample");
            Samples.Add((code, forced, summary));
            SamplingFinished.TrySetResult();
        }, retried);

    internal Task<GameExitResult?> ObserveAsync(bool custom = false, bool enteredWorld = false,
        Func<Task>? record = null, Func<Task>? snapshot = null, Func<bool?>? worldProbe = null) =>
        Flow.ObserveAsync(Path.Combine("folder", "probe.exe"), custom, true, worldProbe ?? (() => enteredWorld),
            _ => { Events.Add("report"); return record?.Invoke() ?? Task.CompletedTask; },
            _ => { Events.Add("snapshot"); return snapshot?.Invoke() ?? Task.CompletedTask; },
            (attempt, code, seconds) =>
            {
                Events.Add("release");
                attempt.Finish(code, seconds);
                if (!Deferred.TryComplete()) return;
                WindowOpen = false;
                Events.Add("quit");
            });

    public void Dispose()
    {
        Flow.Dispose();
        Attempt.Finish(null);
        Modules.Dispose();
    }
}

namespace LauncherVI { internal sealed class CloudBackupSession { } }
