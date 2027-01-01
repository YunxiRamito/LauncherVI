using LauncherVI.Plugins;
using LauncherVI;
using LauncherVI.Ai;
using LauncherVI.Engine;

if (args is ["--window-assembly", var assembly])
{
    CompiledWindowChecks.Verify(assembly);
    return;
}

if (args is ["--observe-game-event"])
{
    static void PublishReceipt(string path, string value)
    {
        var staging = path + ".tmp";
        File.WriteAllText(staging, value);
        File.Move(staging, path);
    }

    var message = System.Text.Json.JsonSerializer.Deserialize<GameProcessEvent>(Console.ReadLine()!)!;
    if (message.RepositoryId == "shutdown")
    {
        PublishReceipt(message.Executable + ".pid", Environment.ProcessId.ToString());
        await Task.Delay(TimeSpan.FromSeconds(30));
    }
    if (message.RepositoryId == "hang") await Task.Delay(TimeSpan.FromSeconds(30));
    if (message.RepositoryId == "fail") Environment.ExitCode = 7;
    if (message.RepositoryId == "good") PublishReceipt(message.Executable, "ok");
    return;
}

{
    foreach (var fault in new[] { "surface", "overlays", "report", "none", "closed" })
    {
        var seen = new List<string>();
        var rescanFailures = new List<string>();
        using var owner = new ModuleManager(f => rescanFailures.Add(f.Operation));
        void Visit(string name)
        {
            if (name == fault) throw new InvalidOperationException(name);
            seen.Add(name);
        }
        if (fault == "closed") owner.Dispose();
        PluginRescan.Run(owner, () => { Visit("scan"); return fault == "none" ? 0 : 1; },
            () => Visit("surface"), () => Visit("overlays"), _ => Visit("report"));
        string[] expected = fault switch
        {
            "closed" => [],
            "none" => ["scan"],
            _ => ["scan", "surface", "overlays", "report"]
        };
        Check(seen.SequenceEqual(expected.Where(name => name != fault)) &&
            rescanFailures.Count == (expected.Length == 4 ? 1 : 0), "plugin rescan " + fault);
    }
    await ThemeSoundSessionChecks.RunAsync(Check);
    await TrayLifetimeChecks.RunAsync(Check);
    await MigrationRestartChecks.RunAsync(Check);
    using var life = new CancellationTokenSource();
    using var view = new CancellationTokenSource();
    var result = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
    int selectedDownloads = 0;
    var selectedIcons = new RepositoryIcons((_, _, _) => { selectedDownloads++; return Task.FromResult("download"); },
        life.Token, id => id == "cached" ? "local" : "");
    Check(await selectedIcons.SelectedAsync("cached", "", () => false, () => true) == "local" &&
        await selectedIcons.SelectedAsync("empty", "", () => false, () => true) == "" && selectedDownloads == 0, "offline local icon");
    Check(await selectedIcons.SelectedAsync("empty", "", () => true, () => true) == "download" && selectedDownloads == 1,
        "online selected icon");
    var pendingIcon = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
    bool sameRepo = true;
    var changing = new RepositoryIcons((_, _, _) => pendingIcon.Task, life.Token);
    var oldSelection = changing.SelectedAsync("old", "logo", () => true, () => sameRepo);
    sameRepo = false;
    pendingIcon.SetResult("old.png");
    Check(await oldSelection == "", "late icon discarded after repository switch");
    using var stoppedIcons = new CancellationTokenSource();
    stoppedIcons.Cancel();
    var stopped = new RepositoryIcons((_, _, _) => throw new Exception(), stoppedIcons.Token);
    Check(stopped.SelectedAsync("closed", "", () => true, () => true).IsCanceled, "closed selection cancels lookup");
    using var iconOwner = new ModuleManager(_ => { });
    var queued = new List<Action>();
    var publishedIcons = new List<string>();
    var prefetch = new RepositoryIcons((_, logo, _) => Task.FromResult(logo), iconOwner.Repository.Token);
    Task QueueIcon(string name) => prefetch.RefreshAsync(iconOwner.Repository, [("same", name)], "same",
        queued.Add, publishedIcons.Add, () => { });
    await QueueIcon("old");
    await QueueIcon("new");
    foreach (var action in queued) action();
    Check(publishedIcons.SequenceEqual(["new"]), "queued icon rejects superseded batch");
    prefetch.Stop(iconOwner.Repository);
    queued.Last()();
    Check(publishedIcons.Count == 1, "stopped icon batch rejects delayed publication");
    int loads = 0;
    var icons = new RepositoryIcons((_, _, ct) =>
    {
        Interlocked.Increment(ref loads);
        return result.Task.WaitAsync(ct);
    }, life.Token);
    var first = icons.LoadAsync("a", "", view.Token);
    var second = icons.LoadAsync("A", "", default);
    view.Cancel();
    result.SetResult("ready");
    Check(first.IsCanceled && await second == "ready" && loads == 1, "independent icon cancellation");
    int attempts = 0;
    var retry = new RepositoryIcons((_, _, _) => ++attempts == 1
        ? throw new IOException() : Task.FromResult("retry"), life.Token);
    Check(await retry.LoadAsync("a", "", default) == "" &&
          await retry.LoadAsync("a", "", default) == "retry", "failed icon can retry");
    for (int iteration = 0; iteration < 100; ++iteration)
    {
        using var shutdown = new CancellationTokenSource();
        var six = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int started = 0;
        var bounded = new RepositoryIcons(async (_, _, ct) =>
        {
            if (Interlocked.Increment(ref started) == 6) six.SetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return "";
        }, shutdown.Token);
        var requests = Enumerable.Range(1, 15).Select(n => bounded.LoadAsync(n.ToString(), "", default)).ToArray();
        await six.Task.WaitAsync(TimeSpan.FromSeconds(5));
        shutdown.Cancel();
        await Task.WhenAll(requests).WaitAsync(TimeSpan.FromSeconds(5));
        if (started != 6 || !bounded.LoadAsync("b", "", default).IsCanceled)
            throw new InvalidOperationException($"Icon shutdown on iteration {iteration}, started {started}");
    }
    Check(true, "icon concurrency and shutdown x100");
}

{
    foreach (var (probe, successAt, expectedCalls) in new[] { (true, 1, 1), (false, 2, 1), (true, 2, 2), (true, 3, 2) })
    {
        int calls = 0;
        bool promoted = await UpdatePromotion.TryAsync(probe, () => false, () => ++calls == successAt, default);
        Check(promoted == (successAt <= expectedCalls) && calls == expectedCalls,
            $"promotion probe {probe} success at {successAt} attempts {expectedCalls}");
    }
    int attempts = 0;
    Check(!await UpdatePromotion.TryAsync(true, () => attempts > 0, () => ++attempts > 1, default)
        && attempts == 1, "crash stops promotion retry");
    using var stopPromotion = new CancellationTokenSource();
    attempts = 0;
    var pendingPromotion = UpdatePromotion.TryAsync(true, () => false, () => ++attempts > 1, stopPromotion.Token);
    stopPromotion.Cancel();
    try { await pendingPromotion; }
    catch (OperationCanceledException) when (stopPromotion.IsCancellationRequested) { }
    Check(pendingPromotion.IsCanceled && attempts == 1, "shutdown cancels promotion retry");
}

foreach (string scenario in new[] { "normal", "timeout", "close", "cleanup", "reenter", "reject", "health" })
{
    var events = new List<string>();
    using var manager = new ModuleManager(f => events.Add(f.Operation));
    var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    int handshakes = 0, preloads = 0, cleanups = 0, resumes = 0;
    int reclaims = 0;
    bool configured = false;
    var startup = new UpdateStartup(manager.Update, scenario != "normal", _ =>
    {
        handshakes++;
        if (scenario == "health") throw new IOException();
        return gate.Task;
    }, (_, _) => Task.FromResult(scenario != "reject"), () => false, () => configured,
        (current, token) =>
        {
            if (current() == "active" && token == manager.Update.Token) reclaims++;
            return Task.CompletedTask;
        });
    Check(!startup.Configure(() => null) && reclaims == 0, "unconfigured feed skips cleanup");
    configured = true;
    Check(startup.Configure(() => "active") && startup.Configure(() => "active") && reclaims == 1,
        "configured feed schedules one cleanup");
    startup.Begin();
    startup.Begin();
    if (scenario != "timeout" && scenario != "close") gate.TrySetResult();
    var ready = startup.ReadyAsync(() => preloads++, scenario == "timeout" ? 1 : 3000);
    if (scenario == "close")
    {
        manager.RequestStop();
        Check(!startup.Configured && !startup.Configure(() => null), "closing disables feed");
    }
    Check(await ready == (scenario != "close") && handshakes == (scenario == "normal" ? 0 : 1) &&
        preloads == (scenario is "normal" or "close" ? 0 : 1), "startup handshake " + scenario);
    gate.TrySetResult();
    await startup.PromoteAsync(manager.Plugin, () =>
    {
        cleanups++;
        if (scenario == "cleanup") throw new IOException();
        if (scenario == "reenter") manager.RequestStop();
    }, () => resumes++);
    Check(cleanups == (scenario is "close" or "reject" ? 0 : 1) &&
        resumes == (scenario is "close" or "reject" or "reenter" ? 0 : 1) &&
        events.Count == (scenario is "health" or "cleanup" ? 1 : 0), "promotion peers " + scenario);
}

foreach (string failed in new[] { "crash-report", "operation-report" })
{
    var errors = new List<string>();
    using var manager = new ModuleManager(f => errors.Add(f.Operation));
    string? completed = null;
    Task Flush(string name) => manager.Core.RunBackgroundAsync(name, _ =>
    {
        if (name == failed) throw new IOException();
        completed = name;
        return Task.CompletedTask;
    });
    await Task.WhenAll(Flush("crash-report"), Flush("operation-report"));
    Check(errors.SequenceEqual([failed]) && completed != null && completed != failed, "report isolation " + failed);
}

foreach (string broken in new[] { "plugins", "appearance", "greeting", "widgets", "denied", "stop" })
{
    var seen = new List<string>();
    using var owner = new ModuleManager(_ => { });
    Action Step(string name) => () =>
    {
        seen.Add(name);
        if (name == broken) throw new IOException();
    };
    if (broken == "stop") owner.RequestStop();
    SettingsReload.ChangeLanguage(owner, () => { seen.Add("commit"); return broken != "denied"; },
        Step("rejected"), () => true, Step("caption"), Step("labels"), Step("greeting"), Step("presence"),
        Step("configuration"), Step("appearance"), Step("ports"), Step("dashboard"), Step("plugins"), Step("widgets"));
    Check(broken switch
    {
        "stop" => seen.Count == 0,
        "denied" => seen.SequenceEqual(["commit", "rejected"]),
        _ => seen.Count == 11 && seen.Last() == "widgets" && seen.Contains("plugins")
    }, "language change isolates " + broken);
}

foreach (string broken in new[] { "", "routes", "theme", "plugins", "widgets", "settings", "stop",
    "repositories", "schedule", "concurrency", "updates" })
{
    var calls = new List<string>();
    var reloadFailures = new List<string>();
    using var reload = new ModuleManager(fault => reloadFailures.Add(fault.Operation));
    Action Step(string name) => () =>
    {
        calls.Add(name);
        if (broken == "stop") reload.RequestStop();
        if (broken == name) throw new IOException();
    };
    bool success = SettingsReload.Run(reload, Step("settings"), Step("routes"), Step("theme"), () => true,
        Step("caption"), Step("labels"), Step("configuration"), Step("plugins"), Step("widgets"),
        Step("appearance"), Step("repositories"), Step("schedule"), Step("concurrency"), Step("updates"));
    Check(success == (broken == "") && (broken switch
    {
        "stop" => calls.SequenceEqual(["settings"]),
        "settings" => calls.SequenceEqual(["settings", "routes", "theme", "appearance"]),
        _ => calls.Contains("plugins") && calls.Contains("widgets") && calls.Contains("repositories")
            && calls.Contains("schedule") && calls.Contains("concurrency") && calls.Contains("updates")
            && calls.Contains("appearance") == (broken != "theme")
    }) && (broken is "" or "stop" ? reloadFailures.Count == 0 : reloadFailures.SequenceEqual(["reload." + broken])),
        "settings reload continues independent consumers " + broken);
}

Check(InstallPolicy.For(false, false, false) == InstallDecision.Ready, "installed version reused");
Check(InstallPolicy.For(true, false, true) == InstallDecision.Install, "switch before checking prior import");
Check(InstallPolicy.For(false, true, true) == InstallDecision.VerifyOnly, "retired import cannot be repaired");
Check(InstallPolicy.For(false, true, false) == InstallDecision.VerifyOnly, "retired installation requires validation");
Check(InstallPolicy.For(false, false, true) == InstallDecision.VerifyOrRepair, "live import permits repair");
using (var dialogs = new SemaphoreSlim(1, 1))
using (var independent = new SemaphoreSlim(1, 1))
{
    var firstWindow = new WindowChromeState(dialogs);
    var secondWindow = new WindowChromeState(dialogs);
    var otherThread = new WindowChromeState(independent);
    firstWindow.Set(false, 8);
    secondWindow.Set(true, 13);
    Check(firstWindow.Resolve(true, 10) == 0 && secondWindow.Resolve(false, 10) == 13,
        "window corner preferences independent");
    firstWindow.Set(null, null);
    Check(firstWindow.Resolve(true, 10) == 10 && secondWindow.Resolve(false, 10) == 13,
        "skin reset isolated");
    secondWindow.Set(null, null);
    Check(secondWindow.Resolve(false, 10) == 0 && firstWindow.Resolve(true, 8) == 8,
        "reverse skin reset isolated");
    Check(firstWindow.Dialogs.Wait(0) && !secondWindow.Dialogs.Wait(0) && otherThread.Dialogs.Wait(0),
        "dialog queue scoped to UI thread");
    firstWindow.Dialogs.Release();
    Check(secondWindow.Dialogs.Wait(0), "next window receives released dialog slot");
}
foreach (string change in new[] { "repo", "version", "clearing", "update", "close", "unchanged" })
{
    var admission = new LaunchAdmission();
    var choice = new LaunchSelection("first", "v1");
    var pendingNotice = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    using var close = new CancellationTokenSource();
    bool clearingShaders = false, blockedByUpdate = false;
    Task<LaunchAdmissionResult> Click() => admission.CheckAsync(() => choice, () => blockedByUpdate,
        () => clearingShaders, () => pendingNotice.Task, close.Token);
    var firstClick = Click();
    Check(admission.Waiting && await Click() == LaunchAdmissionResult.Blocked, "notice reentry " + change);
    if (change == "repo") choice = choice with { Repo = "other" };
    if (change == "version") choice = choice with { Version = "v2" };
    if (change == "clearing") clearingShaders = true;
    if (change == "update") blockedByUpdate = true;
    if (change == "close") close.Cancel();
    pendingNotice.SetResult();
    Check(await firstClick == (change == "unchanged" ? LaunchAdmissionResult.Ready : LaunchAdmissionResult.Blocked)
        && !admission.Waiting, "notice revalidation " + change);
}
{
    var admission = new LaunchAdmission();
    var choice = new LaunchSelection("repo", "v1");
    Check(await admission.CheckAsync(() => throw new Exception("closed picker read"), () => true, () => false,
        () => throw new Exception(), default) == LaunchAdmissionResult.Blocked, "closed window skips picker read");
    var slow = new TaskCompletionSource();
    Check(await admission.CheckAsync(() => choice, () => false, () => false, () => slow.Task, default, 0)
        == LaunchAdmissionResult.Ready && !slow.Task.IsCompleted, "notice timeout preserves shared check");
    slow.SetResult();
    try { await admission.CheckAsync(() => choice, () => false, () => false,
        () => throw new InvalidOperationException(), default); }
    catch (InvalidOperationException) { Check(!admission.Waiting, "notice failure releases admission"); }
    Check(await admission.CheckAsync(() => new(null, ""), () => false, () => false,
        () => throw new Exception(), default) == LaunchAdmissionResult.Ready, "no repository needs no policy check");
}
bool shaderOwner = true;
using (var otherShader = new ShaderSession(() => true, default))
using (var staleShader = new ShaderSession(() => shaderOwner, default))
using (var cancelledShader = new ShaderSession(() => true, new CancellationToken(true)))
{
    staleShader.Check();
    shaderOwner = false;
    try { staleShader.Check(); throw new Exception("stale shader commit"); }
    catch (OperationCanceledException) { Check(otherShader.Active, "expired shader cannot write or stop a peer"); }
    Check(!cancelledShader.Active, "cancel suppresses shader progress");
    otherShader.Dispose();
    Check(!otherShader.Active, "late progress after shader completion ignored");
}
Check(ShaderOutcome.Resolve(false, true, default) == PrecompileOutcome.Aborted, "required shader failure stops launch");
Check(ShaderOutcome.Resolve(false, false, default) == PrecompileOutcome.Skipped, "optional shader failure allows launch");
Check(ShaderOutcome.Resolve(true, true, default) == PrecompileOutcome.Succeeded, "required shader completion");
Check(ShaderOutcome.Resolve(true, false, new CancellationToken(true)) == PrecompileOutcome.Aborted, "cancel supersedes compiler result");
foreach (string stop in new[] { "skip", "required", "launch", "task", "disposed" })
{
    using var launch = new CancellationTokenSource();
    using var task = new CancellationTokenSource();
    using var compiler = new ShaderCancellation(launch.Token, task.Token, stop == "required");
    var shaderToken = compiler.Token;
    if (stop == "disposed") compiler.Dispose();
    compiler.Skip();
    compiler.Skip();
    Check(!launch.IsCancellationRequested && !task.IsCancellationRequested, "skip affects only the compiler");
    if (stop == "launch") launch.Cancel();
    if (stop == "task") task.Cancel();
    Check(compiler.CanContinue == (stop == "skip") &&
        shaderToken.IsCancellationRequested == (stop is not ("required" or "disposed")), "skip arbitration: " + stop);
}

using (var attempt = new SignInAttempt(default, default))
{
    using var bad = attempt.Token.Register(() => throw new InvalidOperationException());
    await attempt.CancelAsync();
    Check(attempt.IsCancellationRequested && !attempt.TimedOut, "sign-in cancellation survives callback failure");
}
using (var expired = new SignInAttempt(default, default, TimeSpan.FromMilliseconds(10)))
{
    await Task.Delay(Timeout.Infinite, expired.Token).ContinueWith(_ => { }).WaitAsync(TimeSpan.FromSeconds(3));
    Check(expired.TimedOut, "sign-in timeout distinguished from cancellation");
}
using (var network = new CancellationTokenSource())
using (var next = new SignInAttempt(default, network.Token))
{
    Check(!next.IsCancellationRequested, "fresh attempt independent of prior cancellation");
    network.Cancel();
    Check(next.IsCancellationRequested && !next.TimedOut, "offline cancels sign-in");
}

var exitFailures = new List<string>();
foreach (bool reverse in new[] { false, true })
{
    using var isolation = new ModuleManager(_ => { });
    var slow = reverse ? isolation.Account : isolation.Plugin;
    var peer = reverse ? isolation.Plugin : isolation.Account;
    using var unblock = new ManualResetEventSlim();
    var began = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var notified = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    using var receiver = peer.Token.Register(() => notified.TrySetResult());
    using var blocker = slow.Token.Register(() =>
    {
        began.TrySetResult();
        unblock.Wait(TimeSpan.FromSeconds(12));
        throw new IOException();
    });
    isolation.RequestStop();
    isolation.RequestStop();
    try
    {
        await began.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Check(await Task.WhenAny(notified.Task, Task.Delay(2500)) == notified.Task && !isolation.Cancellation.IsCompleted,
            $"blocked module cannot delay peer cancellation reverse={reverse}");
    }
    finally { unblock.Set(); }
    await isolation.Cancellation.WaitAsync(TimeSpan.FromSeconds(3));
    Check(slow.Health.Failures == 1 && peer.Health.Failures == 0 && slow.Token.IsCancellationRequested,
        "cancellation failure attributed to owner");
}

using (var preview = new ModuleManager(_ => { }))
using (var release = new ManualResetEventSlim())
{
    CancellationTokenSource? source = new();
    var old = source;
    old.Token.Register(() => { release.Wait(TimeSpan.FromSeconds(5)); throw new IOException(); });
    var stop = preview.Theme.CancelOwnedAsync("preview.stop", ref source);
    try
    {
        Check(source == null && !stop.IsCompleted && preview.Theme.CancelOwnedAsync("again", ref source).IsCompleted,
            "preview cancellation detaches before callbacks and tolerates repeated stop");
    }
    finally { release.Set(); }
    await stop.WaitAsync(TimeSpan.FromSeconds(3));
    Check(preview.Theme.Health.Failures == 1 && preview.Plugin.Health.Failures == 0,
        "preview cancellation failure stays in theme");
}

using (var estimates = new ModuleManager(_ => { }))
{
    var state = new EstimateSession<string>(estimates.Account);
    var delayed = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
    var old = state.SubmitAsync(_ => delayed.Task, () => { });
    Check(state.Busy && !await state.SubmitAsync(_ => delayed.Task, () => { }), "estimate rejects reentry");
    state.Clear();
    Check(await state.SubmitAsync(_ => Task.FromResult<string?>("fresh"), () => { }), "estimate retry after cancellation");
    delayed.SetResult("late");
    Check(!await old && state.Result == "fresh", "estimate rejects late response");
    Check(await state.SubmitAsync(_ => throw new System.Net.Http.HttpRequestException(), () => { }) &&
        state.Status == "EstimateFailed" && !state.Busy, "estimate failure releases request");
    Check(await state.SubmitAsync(_ => Task.FromResult<string?>(null), () => { }) &&
        state.Status == "EstimateEmpty", "estimate distinguishes empty result");
    Check(await state.SubmitAsync(_ => throw new ArithmeticException(), () => { }) &&
        state.Status == "EstimateFailed" && !state.Busy, "unexpected estimate failure allows retry");
    int started = 0;
    Check(!await state.SubmitAsync(_ => { started++; return delayed.Task; }, () => state.Clear()) &&
        started == 0 && !state.Busy, "estimate reset during notification skips network");
    estimates.RequestStop();
    Check(!await state.SubmitAsync(_ => delayed.Task, () => { }), "estimate rejects work on shutdown");
}

using (var exitHost = new ModuleManager(fault => exitFailures.Add(fault.Operation)))
{
    var exits = exitHost.GameLaunch;
    bool captured = false;
    await GameExitTasks.WaitForDeferredExitAsync(GameExitTasks.Start(exits, () => throw new IOException(),
        () => { captured = true; return Task.CompletedTask; }, Task.FromException(new IOException())));
    Check(captured && exitFailures.SequenceEqual(["game.report", "game.metrics"]), "exit failures preserve recovery");
    var slow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    await GameExitTasks.WaitForDeferredExitAsync(GameExitTasks.Start(exits, () => slow.Task, () => Task.CompletedTask, Task.CompletedTask))
        .WaitAsync(TimeSpan.FromSeconds(3));
    Check(!slow.Task.IsCompleted, "exit wait bounded despite pending report");
    slow.SetResult();
}

foreach (string stopAt in new[] { "before", "declined", "save", "memory", "capture", "plugins", "cancel", "hidden", "none" })
{
    var stages = new LaunchStages(false, false, false, "");
    using var cancellation = new CancellationTokenSource();
    var order = new List<string>();
    bool current = stopAt != "before";
    void Enter(string step)
    {
        order.Add(step);
        if (stopAt == step) current = false;
    }
    bool ownsSession = false;
    try
    {
        bool proceed = await stages.HandoffAsync(() => current,
            () => { Enter("save"); return Task.FromResult(stopAt != "declined"); },
            () => { Enter("memory"); return Task.CompletedTask; },
            () => Enter("capture"), async () =>
            {
                await Task.Yield();
                Enter("plugins");
                ownsSession = true;
                if (stopAt == "cancel") cancellation.Cancel();
                return stopAt != "hidden";
            }, cancellation.Token);
        Check(proceed ? stopAt == "none" : stopAt == "declined", "launch handoff result " + stopAt);
    }
    catch (OperationCanceledException)
    {
        Check(stopAt is not ("none" or "declined"), "launch handoff interrupted " + stopAt);
    }
    var count = stopAt switch { "before" => 0, "declined" or "save" => 1, "memory" => 2, "capture" => 3, _ => 4 };
    Check(order.SequenceEqual(new[] { "save", "memory", "capture", "plugins" }.Take(count))
        && ownsSession == (count == 4) && stages.FailureStage == (count >= 3 ? "launch-process" : "launch-save"),
        "handoff ordering and cleanup " + stopAt);
}

static async Task<LaunchStep> ReplayStages(bool oneClick = false, bool trial = false, bool missing = false,
    bool deploy = false, bool repair = false, bool extras = true, bool translated = false,
    PrecompileOutcome outcome = PrecompileOutcome.Succeeded)
{
    var stages = new LaunchStages(oneClick, trial, deploy, "no trial deployment");
    var events = new List<string>();
    var result = await stages.PrepareAsync(() => missing, after =>
        { events.Add(after ? "recheck" : "path"); return Task.FromResult(true); },
        start =>
        {
            if (trial && (missing || deploy)) throw new Exception("trial entered deployment");
            events.Add("install");
            if (repair) start();
            return Task.FromResult(true);
        },
        () => events.Add("deployed"),
        () => { events.Add("cache"); return Task.FromResult(true); },
        () => { events.Add("extras"); return Task.FromResult(extras); },
        () => { events.Add("compile"); return Task.FromResult((outcome, translated)); }, default);
    if (deploy && oneClick) Check(events.SequenceEqual(["install", "deployed", "recheck", "cache", "extras", "compile"]),
        "deploy precedes game path, cache and extras precede compiler");
    if (!extras) Check(!events.Contains("compile"), "no compilation after cancelled extras");
    Check(stages.ShaderPrecompileSkippedByUser == (events.Contains("compile") && outcome == PrecompileOutcome.SkippedByUser),
        "only a user opt-out suppresses native preload");
    return result;
}
Check(await ReplayStages(missing: true) == LaunchStep.Deployed, "vanished installation never implicitly launches");
Check(await ReplayStages(repair: true) == LaunchStep.Deployed, "repair stops in manual mode");
Check(await ReplayStages(deploy: true, oneClick: true) == LaunchStep.Ready, "one-click continues after deployment");
Check(await ReplayStages() == LaunchStep.Compiled, "manual compile stops before launch");
Check(await ReplayStages(translated: true) == LaunchStep.Ready, "pipeline-only warmup continues");
Check(await ReplayStages(outcome: PrecompileOutcome.Skipped) == LaunchStep.Ready, "optional failure continues");
Check(await ReplayStages(outcome: PrecompileOutcome.SkippedByUser) == LaunchStep.Ready, "skip continues without another click");
Check(await ReplayStages(oneClick: true, deploy: true, outcome: PrecompileOutcome.SkippedByUser) == LaunchStep.Ready,
    "skip after one-click deployment continues");
Check(await ReplayStages(extras: false) == LaunchStep.ExtrasCancelled, "extras cancellation");
Check(await ReplayStages(trial: true) == LaunchStep.Ready, "trial uses installed port");
try { await ReplayStages(trial: true, repair: true); throw new Exception("trial repair allowed"); }
catch (InvalidOperationException error) when (error.Message == "no trial deployment") { Check(true, "trial blocks repair"); }
foreach (bool initiallyMissing in new[] { true, false })
{
    try { await ReplayStages(trial: true, deploy: initiallyMissing, missing: !initiallyMissing); throw new Exception("trial installed missing port"); }
    catch (InvalidOperationException error) when (error.Message == "no trial deployment")
    {
        Check(true, $"trial blocks deployment before installation, initially missing={initiallyMissing}");
    }
}

var prefs = new PreferenceRequests();
var oldRead = prefs.Begin(true, true, true)!;
var saving = prefs.Begin(false, false, true)!;
Check(!prefs.Current(oldRead) && !prefs.End(oldRead) && prefs.Current(saving), "old preferences cannot overwrite save");
Check(prefs.Begin(true, true, true) is null && prefs.End(saving), "forced preferences refresh queued once");
prefs.MarkFetched();
Check(prefs.Begin(true, false, false) is null && prefs.Begin(true, true, false) is not null, "idle TTL and forced refresh");

foreach (string failing in new[] { "network", "notices", "appearance", "render", "notify" })
{
    List<string> errors = [], seen = [];
    using var scope = new ModuleManager(fault => errors.Add(fault.Operation));
    void Visit(string name)
    {
        seen.Add(name);
        if (name == failing) throw new IOException();
    }
    void Publish(long? uid, bool signOut) => AccountTransition.Publish(scope, 10, uid, signOut,
        () => Visit("network"), () => Visit("notices"), () => Visit("appearance"), () => Visit("render"), () => Visit("notify"));
    Publish(null, true);
    Check(seen.SequenceEqual(["network", "notices", "appearance", "render", "notify"]) &&
        errors.SequenceEqual(["account." + failing]), "account transition isolated " + failing);
    seen.Clear();
    Publish(10, false);
    Check(seen.SequenceEqual(["appearance", "render", "notify"]), "account same user retains notices " + failing);
    seen.Clear();
    scope.Dispose();
    Publish(null, true);
    Check(seen.Count == 0, "closed account transition " + failing);
}

{
    var budget = new CallbackBudget(TimeSpan.FromMilliseconds(200), TimeSpan.FromSeconds(4));
    int dispatched = 0;
    var rejected = new DispatchReplay(true);
    try { CallbackBudget.Post(rejected, _ => dispatched++, budget); }
    catch (InvalidOperationException) { }
    rejected.Replay();
    Check(dispatched == 0, "rejected plugin dispatch cannot run late");
    var inline = new DispatchReplay(false);
    CallbackBudget.Post(inline, _ => dispatched++, budget);
    inline.Replay();
    Check(dispatched == 1, "plugin service executes once");
    try { CallbackBudget.Post(inline, _ => throw new InvalidOperationException("receiver"), budget); }
    catch (InvalidOperationException e) when (e.Message == "receiver") { dispatched++; }
    Check(dispatched == 2, "inline plugin exception preserved");
    CallbackBudget.Post(inline, _ => dispatched++, null);
    inline.Replay();
    Check(dispatched == 3, "background plugin service executes once");
    var outer = new TaskCompletionSource<bool>();
    var inner = new TaskCompletionSource<bool>();
    var reply = new TaskCompletionSource<int>();
    var firstDialog = budget.HostWaitAsync(() => outer.Task);
    var secondDialog = budget.HostWaitAsync(() => inner.Task);
    var blocked = budget.WaitAsync(reply.Task, default);
    outer.SetResult(true);
    await firstDialog;
    await Task.Delay(300);
    Check(!blocked.IsCompleted, "nested plugin dialog keeps execution paused");
    Check(await new CallbackBudget().WaitAsync(Task.FromResult(1), default) == 1, "dialog does not delay peer");
    using var cancel = new CancellationTokenSource();
    var cancelled = budget.WaitAsync(reply.Task, cancel.Token);
    cancel.Cancel();
    try { await cancelled; Check(false, "cancelled dialog accepted"); }
    catch (OperationCanceledException) { Check(true, "dialog cancellation releases waiter"); }
    Check(await budget.WaitAsync(Task.FromResult(42), default) == 42, "reply accepted during dialog");
    inner.SetResult(true);
    await secondDialog;
    try { await blocked; Check(false, "hung callback accepted"); }
    catch (TimeoutException) { Check(true, "dialog close resumes callback timeout"); }

    var limited = new CallbackBudget(TimeSpan.FromSeconds(3), TimeSpan.FromMilliseconds(100));
    var closeDialog = new TaskCompletionSource<bool>();
    var dialog = limited.HostWaitAsync(() => closeDialog.Task);
    try { await limited.WaitAsync(reply.Task, default); Check(false, "dialog exceeded total deadline"); }
    catch (TimeoutException) { Check(true, "total deadline covers plugin dialog"); }
    closeDialog.SetResult(true);
    await dialog;
    reply.TrySetResult(0);

    var cold = new CallbackBudget(TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(3));
    var dispatcher = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
    var startup = cold.HostWaitAsync(() => dispatcher.Task.WaitAsync(TimeSpan.FromSeconds(2)));
    var frame = cold.WaitAsync(startup, default);
    await Task.Delay(170);
    dispatcher.SetResult(1);
    Check(await frame == 1, "cold dispatcher initialization does not spend plugin execution time");
    try { await cold.WaitAsync(new TaskCompletionSource<int>().Task, default); Check(false, "blocked native view accepted"); }
    catch (TimeoutException) { Check(true, "native view callback is bounded after dispatcher startup"); }
}

foreach (bool failMod in new[] { true, false })
{
    var changes = new ModuleEvent<string>();
    using var owner = new ModuleManager(_ => { });
    List<string> received = [];
    changes.Subscribe(owner.Mod, "mod.bridge", repo =>
    {
        received.Add("mod:" + repo);
        if (repo != "one") return;
        changes.Publish("two");
        if (failMod) throw new IOException();
    });
    changes.Subscribe(owner.Plugin, "repository.changed", repo =>
    {
        received.Add("plugin:" + repo);
        if (!failMod && repo == "one") throw new IOException();
    });
    changes.Publish("one");
    owner.Dispose();
    changes.Publish("closed");
    Check(received.SequenceEqual(["mod:one", "plugin:one", "mod:two", "plugin:two"]) &&
        owner.Mod.Health.Failures == (failMod ? 1 : 0) && owner.Plugin.Health.Failures == (failMod ? 0 : 1),
        $"ordered repository change with isolated {(failMod ? "Mod" : "Plugin")} failure");
}

await DirectoryChecks.RunAsync(Check);

foreach (double dpi in new[] { 1, 1.25, 1.5, 1.75, 2 })
{
    var geometry = new WidgetGeometry(dpi);
    Check(geometry.Edge(-500.5) + geometry.Span(-500.5, 11.25) == geometry.Edge(11.25)
        && geometry.Span(0, 15.5) + geometry.Span(15.5, 301) == geometry.Edge(301)
        && geometry.Edge(100) == 100 * dpi, $"widget shared edges at {dpi}x");
}
Check(WidgetGeometry.Above(4, 3, false) && WidgetGeometry.Above(3, 3, true)
    && !WidgetGeometry.Above(3, 3, false) && !WidgetGeometry.Above(2, 3, true),
    "widget occlusion follows z index then insertion order");

static void Check(bool ok, string name)
{
    if (!ok) throw new InvalidOperationException(name);
    Console.WriteLine("PASS " + name);
}

foreach (var broken in new[] { ModuleId.Account, ModuleId.Repository, ModuleId.Workshop })
{
    var faults = new List<ModuleFault>();
    using var window = new ModuleManager(faults.Add);
    var owners = new[] { window.Account, window.Repository, window.Workshop };
    int finished = 0;
    await Task.WhenAll(owners.Select(owner => owner.RunAsync("background", async () =>
    {
        await Task.Yield();
        if (owner.Health.Module == broken) throw new IOException();
        Interlocked.Increment(ref finished);
    })));
    Check(finished == 2 && faults.Count == 1 && owners.Single(owner => owner.Health.Module == broken).Health.Failures == 1,
        "background failure isolated " + broken);
    window.Dispose();
    foreach (var owner in owners)
        await owner.RunAsync("late", () => { finished++; return Task.CompletedTask; });
    Check(finished == 2, "late background work blocked " + broken);
}

await StartupChecks.RunAsync(Check);
await CoreChecks.RunAsync(Check);
{
    var update = new StartupUpdateCheck();
    Check(!StartupUpdateCheck.Eligible(true, false, false, "V2", "v2") &&
        !StartupUpdateCheck.Eligible(true, true, false, null, "v2") &&
        !StartupUpdateCheck.Eligible(true, false, true, null, "v2") &&
        !StartupUpdateCheck.Eligible(false, false, false, null, "v2") &&
        StartupUpdateCheck.Eligible(true, false, false, null, "v2"), "silent update eligibility");
    Check(update.Resume(true, false, true, false, true, false, true) == StartupUpdateCheck.Next.None &&
        update.ResumePending, "active game defers update");
    Check(update.Resume(false, true, true, false, false, false, false) == StartupUpdateCheck.Next.None &&
        update.Resume(false, false, true, true, false, false, false) == StartupUpdateCheck.Next.None &&
        update.ResumePending, "busy or preparing keeps deferred update");
    Check(update.Resume(false, false, true, false, true, false, true) == StartupUpdateCheck.Next.Prepare &&
        !update.ResumePending, "verified package prepares offline");
    Check(update.Resume(false, false, true, false, true, true, false) == StartupUpdateCheck.Next.None &&
        update.Resume(false, false, true, false, false, false, true) == StartupUpdateCheck.Next.None &&
        update.Resume(false, false, true, false, false, false, false) == StartupUpdateCheck.Next.Download,
        "prepared package and offline mode prevent a new download");
}
{
    var startup = new StartupUpdateCheck();
    var download = new UpdateOperation();
    using var manual = new CancellationTokenSource();
    using var automatic = new CancellationTokenSource();
    bool playing = true, closing = false, allow = false;
    int prepared = 0, resumed = 0;
    var callbacks = new Queue<Action>();
    void Change(bool preparing = false) => startup.GameChanged(() => playing, () => closing, download,
        preparing, () => prepared++, action =>
        {
            if (allow) callbacks.Enqueue(action);
            return allow;
        }, () => resumed++);
    download.TryBegin(manual);
    Change();
    Check(!manual.IsCancellationRequested && !startup.ResumePending, "manual download survives game start");
    download.End(manual);
    download.TryBegin(automatic, automatic: true);
    Change(true);
    Check(automatic.IsCancellationRequested && prepared == 1 && startup.ResumePending,
        "game start cancels automatic work and defers resume");
    download.End(automatic);
    playing = false;
    Change();
    allow = true;
    Change();
    Change();
    Check(callbacks.Count == 1, "rejected enqueue retries and duplicate game exits coalesce");
    playing = true;
    callbacks.Dequeue()();
    Check(resumed == 0 && startup.ResumePending, "new game suppresses old exit");
    playing = false;
    Change();
    callbacks.Dequeue()();
    Check(resumed == 1, "next game exit resumes");
    Change();
    closing = true;
    callbacks.Dequeue()();
    Check(resumed == 1, "shutdown rejects pending update resume");
}
await LaunchFlowChecks.RunAsync(Check);
using var rootBus = new PluginEventBus();
using var abandoned = new PluginEventBus(rootBus);
using var sibling = new PluginEventBus(rootBus);
int retiredCalls = 0, activeCalls = 0;
abandoned.LanguageChanged += (_, _) => throw new IOException();
abandoned.LanguageChanged += (_, _) => retiredCalls++;
abandoned.RepositoryChanged += (_, _) => retiredCalls++;
sibling.LanguageChanged += (_, _) => activeCalls++;
sibling.RepositoryChanged += (_, _) => activeCalls++;
rootBus.RaiseLanguageChanged("en");
Check(retiredCalls == 1 && activeCalls == 1, "language listener fault does not break either scope");
abandoned.Dispose();
rootBus.RaiseRepositoryChanged("repo", "name");
rootBus.RaiseLanguageChanged("zh");
Check(retiredCalls == 1 && activeCalls == 3, "unloaded plugin receives no further events");
int delivered = 0;
Action listeners = () => throw new InvalidOperationException();
listeners += () => delivered++;
void BrokenLog(Exception error) => throw new IOException();
PluginCallbacks.Publish(listeners, listener => listener(), BrokenLog);
Check(delivered == 1, "plugin refresh survives a failed subscriber and logger");
PluginCallbacks.Run(() => throw new IOException(), BrokenLog);
PluginCallbacks.Run(() => delivered++, BrokenLog);
Check(delivered == 2, "cleanup continues after failed disposal and logging");

var initial = new object();
var snapshots = new PublishedSnapshot<object> { Current = initial };
using (var ready = new Barrier(2))
{
    Task<bool> Refresh() => Task.Run(() =>
    {
        var prior = snapshots.Current;
        if (!ready.SignalAndWait(TimeSpan.FromSeconds(5))) throw new TimeoutException();
        return snapshots.TryPublish(prior, new object());
    });
    var results = await Task.WhenAll(Refresh(), Refresh());
    Check(results.Count(ok => ok) == 1, "one concurrent catalog publisher wins");
}
var picker = snapshots.Current = new object();
Check(!snapshots.TryPublish(initial, new object()) && !snapshots.TryPublish(null, initial)
    && ReferenceEquals(picker, snapshots.Current), "late refresh and disk cache preserve picker");

var root = new DirectoryInfo(AppContext.BaseDirectory);
while (root != null && !File.Exists(Path.Combine(root.FullName, "LauncherVI.csproj"))) root = root.Parent;
if (root == null) throw new InvalidOperationException("Missing checkout");
var src = Path.Combine(root.FullName, "src");
Reject(Path.Combine(src, "App", "WindowSettings.cs"), @"\b(LauncherSettingsChanges|LauncherSettingsStore|Program)\.");
void Reject(string path, string forbidden)
{
    foreach (var line in File.ReadLines(path))
    {
        if (line.TrimStart().StartsWith("//", StringComparison.Ordinal)) continue;
        if (System.Text.RegularExpressions.Regex.IsMatch(line, forbidden))
            throw new InvalidOperationException($"Dependency boundary: {path} {line}");
    }
}
foreach (var path in Directory.EnumerateFiles(Path.Combine(src, "Engine"), "*.cs", SearchOption.AllDirectories))
    Reject(path, @"\b(MainWindow|LauncherWorkshopStore|LauncherRuntime(?=\s*\.)|Microsoft\.UI)\b");
Reject(Path.Combine(src, "Plugins", "PluginLaunchCoordinator.cs"), @"\b(MainWindow|Microsoft\.UI|LauncherRuntime)\b");
foreach (var path in Directory.EnumerateFiles(Path.Combine(src, "Core"), "*.cs", SearchOption.AllDirectories))
    Reject(path, @"\b(MainWindow|LauncherRuntime|LauncherSettingsStore|LauncherSettingsChanges|Microsoft\.UI|LauncherVI\.)");
foreach (var path in Directory.EnumerateFiles(src, "*.cs", SearchOption.AllDirectories))
{
    string relative = Path.GetRelativePath(src, path).Replace('\\', '/');
    if (relative is not ("App/App.xaml.cs" or "Engine/LauncherSettingsChanges.cs"))
        Reject(path, @"\bLauncherSettingsChanges\b");
    if (relative is not ("App/App.xaml.cs" or "App/Program.cs" or "App/WorkshopBindings.cs"))
        Reject(path, @"\bProgram\s*\.\s*Runtime\b|\busing\s+(?:static\s+|\w+\s*=\s*)(?:global::)?(?:LauncherVI\.)?Program\s*;");
    if (relative is not ("App/Program.cs" or "App/WorkshopBindings.cs" or "Engine/LauncherRuntime.cs"))
        Reject(path, @"\bLauncherRuntime\b");
    if (relative is not ("App/App.xaml.cs" or "App/Program.cs" or "App/ManagedSettings.cs" or
        "Engine/LauncherSettings.cs" or "Engine/LauncherSettingsChanges.cs" or "Engine/LauncherSettingsUpgrade.cs"))
        Reject(path, @"\bLauncherSettingsStore\b");
}
Console.WriteLine("PASS host dependency checks");

foreach (bool first in new[] { true, false })
{
    int calls = 0;
    EventHandler<LauncherAiSettings> bad = (_, _) => throw new InvalidOperationException("A");
    EventHandler<LauncherAiSettings> good = (_, _) => calls++;
    LauncherAiSettingsStore.SettingsChanged += first ? bad : good;
    LauncherAiSettingsStore.SettingsChanged += first ? good : bad;
    var settings = LauncherAiSettings.Defaults with { AllowLauncherTools = !LauncherAiSettings.Defaults.AllowLauncherTools };
    var result = LauncherAiSettingsStore.Save(settings);
    Check(calls == 1 && result.AllowLauncherTools == settings.AllowLauncherTools &&
        LauncherAiSettingsStore.Load().AllowLauncherTools == settings.AllowLauncherTools, $"save, failing first={first}");
    LauncherAiSettingsStore.SettingsChanged -= bad;
    LauncherAiSettingsStore.SettingsChanged -= good;
}
var original = new LaunchSessionInfo { Arguments = new[] { "first" },
    Environment = new Dictionary<string, string> { ["k"] = "original" } };
var copy = PluginLaunchNotifications.Copy(original);
((string[])copy.Arguments)[0] = "changed";
((IDictionary<string, string>)copy.Environment)["k"] = "changed";
Check(original.Arguments[0] == "first" && original.Environment["k"] == "original", "plugin snapshots");

var healthy = new LegacyProbe(false);
int loggingFaults = 0;
foreach (var observer in new[] { new LegacyProbe(true), healthy })
{
    var notifications = new PluginLaunchNotifications(observer, (_, _) =>
    {
        loggingFaults++;
        throw new IOException();
    });
    notifications.Launching(original);
    notifications.Started(original);
    notifications.Exited(new GameExitInfo());
}
Check(loggingFaults == 3 && healthy.Calls == 3 && original.Arguments[0] == "first",
    "legacy notifications survive simultaneous observer and log faults");

{
    int reads = 0, widgetFailures = 0;
    var preferences = new WidgetPreferences(() => ++reads switch
    {
        1 => throw new IOException(),
        2 => new() { RefreshMinutes = 1 },
        _ => new() { RefreshMinutes = 100 }
    }, () => false, _ => widgetFailures++);
    Check(preferences.Read().RefreshMinutes == 10 && widgetFailures == 1, "widget preference fallback");
    Check(preferences.Interval().TotalMinutes == 2 && preferences.Interval().TotalMinutes == 60,
        "widget refresh reads current bounded interval");
    Check(!preferences.ResetLayout(), "widget layout failure retained");
}
var widgetPath = LauncherWidgetSettingsStore.FilePath;
Check(LauncherWidgetSettingsStore.Update(w => w.EnableFps = false, out var baselineWidgets),
    "widget settings create first snapshot");
Parallel.For(0, 12, i =>
{
    if (!LauncherWidgetSettingsStore.Update(w => w.SetPluginWidgetEnabled($"card{i}", false), out _))
        throw new IOException("Concurrent widget update failed");
});
Check(LauncherWidgetSettingsStore.Update(w => w.Positions["card"] = new() { XRatio = 2 }, out var moved)
    && moved.Positions["card"].XRatio == 1 && moved.PluginWidgets.Count == 12
    && !moved.EnableFps && baselineWidgets.PluginWidgets.Count == 0, "widget writes preserve independent changes");
using (File.Open(widgetPath, FileMode.Open, FileAccess.Read, FileShare.Read))
    Check(!LauncherWidgetSettingsStore.ResetPositions(out _) && LauncherWidgetSettingsStore.Load().Positions.Count == 1
        && !Directory.EnumerateFiles(LauncherPaths.DataDir, "widgets.json.*.tmp").Any(),
        "widget reset rejects locked target without publishing or leaving temp files");
Check(LauncherWidgetSettingsStore.ResetPositions(out var resetWidgets) && resetWidgets.Positions.Count == 0
    && resetWidgets.PluginWidgets.Count == 12, "widget reset only changes layout");
File.WriteAllText(widgetPath, "{");
Check(!LauncherWidgetSettingsStore.Update(w => w.LockLayout = true, out _) && File.ReadAllText(widgetPath) == "{",
    "widget updates preserve unreadable configuration");
File.Delete(widgetPath);

var receipt = Path.Combine(LauncherPaths.DataDir, "receipt");
GameProcessEvent Message(string id) => new(Guid.NewGuid(), GameProcessStage.Launching, id, receipt, 0, null, 0);
using (var stuck = new ProcessObserverWorker(Environment.ProcessPath!, TimeSpan.FromSeconds(2)))
using (var failing = new ProcessObserverWorker(Environment.ProcessPath!, TimeSpan.FromSeconds(10)))
using (var good = new ProcessObserverWorker(Environment.ProcessPath!, TimeSpan.FromSeconds(10)))
{
    stuck.OnGameProcessChanged(Message("hang"));
    failing.OnGameProcessChanged(Message("fail"));
    good.OnGameProcessChanged(Message("good"));
    try { await failing.Completion.WaitAsync(TimeSpan.FromSeconds(12)); throw new Exception("missing worker error"); }
    catch (InvalidOperationException error) when (error.Message.Contains("7")) { }
    try { await stuck.Completion.WaitAsync(TimeSpan.FromSeconds(8)); throw new Exception("missing deadline"); }
    catch (OperationCanceledException) { }
    for (int i = 0; i < 100 && !File.Exists(receipt); i++) await Task.Delay(50);
    Check(File.ReadAllText(receipt) == "ok", "healthy worker survives timeout and failure");
    good.Dispose();
    await good.Completion.WaitAsync(TimeSpan.FromSeconds(5));
}

using (var active = new ProcessObserverWorker(Environment.ProcessPath!, TimeSpan.FromSeconds(25)))
{
    active.OnGameProcessChanged(Message("shutdown"));
    var pidFile = receipt + ".pid";
    for (var i = 0; i < 200 && !File.Exists(pidFile); i++) await Task.Delay(50);
    using var child = System.Diagnostics.Process.GetProcessById(int.Parse(File.ReadAllText(pidFile)));
    active.OnGameProcessChanged(Message("fail"));
    await Task.WhenAll(Task.Run(active.Dispose), Task.Run(active.Dispose)).WaitAsync(TimeSpan.FromSeconds(2));
    await active.Completion.WaitAsync(TimeSpan.FromSeconds(5));
    Check(child.HasExited, "shutdown waits for the active observer and drops queued work");
    try { active.OnGameProcessChanged(Message("fail")); throw new Exception("accepted after stop"); }
    catch (InvalidOperationException) { }
}
using (var replacement = new ProcessObserverWorker(Environment.ProcessPath!, TimeSpan.FromSeconds(10)))
{
    File.Delete(receipt);
    replacement.OnGameProcessChanged(Message("good"));
    for (var i = 0; i < 200 && !File.Exists(receipt); i++) await Task.Delay(50);
    replacement.Dispose();
    await replacement.Completion.WaitAsync(TimeSpan.FromSeconds(5));
    Check(File.ReadAllText(receipt) == "ok", "new observer works after failure and concurrent shutdown");
}

Directory.Delete(LauncherPaths.DataDir, true);

var windowFiles = WindowBoundaries.Verify(root.FullName);
var windowText = string.Join("\n", windowFiles.Select(File.ReadAllText));
var bindings = System.Text.RegularExpressions.Regex.Matches(windowText, @"\bPreferencesPane\.(\w+)\s*\+=\s*([^;]+);");
foreach (System.Text.RegularExpressions.Match binding in bindings)
{
    var handler = System.Text.RegularExpressions.Regex.Escape(binding.Groups[2].Value.Trim());
    var unsubscribe = $@"\bPreferencesPane\.{binding.Groups[1].Value}\s*-=\s*{handler}\s*[;)]";
    Check(System.Text.RegularExpressions.Regex.IsMatch(windowText, unsubscribe), "settings detach " + binding.Groups[1].Value);
}
foreach (var path in windowFiles)
{
    Reject(path, @"\basync\s+void\b|\+=\s*async\b|\b_\s*=\s*(?:\w+\.)*(?!(?:Run|Observe|Complete|CancelOwned)Async\b)\w+Async\s*\(");
    Reject(path, @"\b(LauncherRuntime|LauncherSettingsStore|LauncherSettingsChanges|LauncherAuth)\b");
    Reject(path, @"\b(ManagedExtraInstaller|LauncherRepositoryInstall\.FindVerifiedLocalAsync)\b");
    Reject(path, @"\b(CustomGameRun\.StartAsync|CustomLaunch\.HandoffAsync|ResolveNestedGameDirectoryAsync)\s*\(");
    Reject(path, @"_settingsSession\s*\.\s*Save\b");
    Reject(path, @"\bTryClearRollbackState\s*\(");
    Reject(path, @"\b(LauncherWidgetSettingsStore|LauncherDashboardCardsPreferences|LauncherTrayPreferences|LauncherAiSettingsStore\.Load)\b|LauncherUninstallRegistry\.SyncDisplayVersion\s*\(");
    Reject(path, @"\bLauncherLocalRepository\.(TryReadBatchScript|TryDetectArguments|IsExecutable|IsStandaloneLmb)\b");
    Reject(path, @"LauncherData\.|LauncherConfiguration\.FetchAsync|LauncherTelemetryClient\.(ReportInstallAsync|FetchStarScoutTotalsAsync)");
    Reject(path, @"\b(LauncherIcons|LauncherDashboardCardsClient|LauncherSingleInstance|LauncherNotices\.FetchAsync|LauncherUpdates\.CheckAsync)\b");
    Reject(path, @"TryEnqueue\s*\(\s*async\b");
    Reject(path, @"\b_modules\.Token\b");
    Reject(path, @"\b(UpdateTrustConfiguration|UpdateHealth|UpdateMaintenance|new\s+UpdateFeedClient|LauncherHttpAccess|LauncherPaths\.(DataDir|CacheDir)|KnownGoodRun\.Exists|LauncherWindowBoundsStore|SkinEditorStore|LauncherSettingsPaths|LauncherPaths\.WriteAllTextAtomic|new\s+NoticeHistory)\b");
    Reject(path, @"\b(File|Directory)\s*\.\s*\w+\s*\(|\b(Process\.(Start|Kill)|Task\.Run|TryCommit)\s*\(");
    if (Path.GetFileName(path) != "MainWindow.xaml.cs") Reject(path, @"^\s*Closed\s*\+=");
}
foreach (var path in Directory.EnumerateFiles(Path.Combine(src, "Launch"), "*.cs"))
    Reject(path, @"\b(MainWindow|LauncherRuntime|LauncherSettingsStore|LauncherSettingsChanges|Microsoft\.UI)\b");

foreach (var path in Directory.EnumerateFiles(Path.Combine(src, "Plugins"), "*.cs", SearchOption.AllDirectories))
    Reject(path, @"\b(LauncherRuntime|MainWindow)\b");

var failures = new List<string>();
using var lifecycleHost = new ModuleManager(fault => failures.Add(fault.Operation));
var lifecycle = lifecycleHost.Core;
await lifecycle.RunAsync("sync", () => throw new InvalidOperationException());
await lifecycle.RunAsync("async", async () => { await Task.Yield(); throw new InvalidOperationException(); });
await lifecycle.RunAsync("next", () => Task.CompletedTask);
lifecycleHost.Dispose();
await lifecycle.RunAsync("closed", () => throw new Exception());
lifecycle.OnClose("late", () => failures.Add("released"));
Check(failures.SequenceEqual(["sync", "async", "released"]), "startup factories and late disposal");

await lifecycle.ObserveAsync("game.exit", Task.FromException(new IOException()));
Check(failures.Last() == "game.exit", "owned process failures observed after shutdown");

using (var stopped = new ModuleManager(_ => { }))
{
    stopped.RequestStop();
    bool opened = false, released = false;
    await stopped.AI.RunAsync("open", () => { opened = true; return Task.CompletedTask; });
    await stopped.Account.CompleteAsync("cancel", () => throw new IOException());
    await stopped.Theme.CompleteAsync("hide", async () => { await Task.Yield(); throw new IOException(); });
    await stopped.GameLaunch.CompleteAsync("exit", () => { released = true; return Task.CompletedTask; });
    Check(!opened && released, "stop rejects a new drawer and retains game cleanup");
    Check(stopped.Account.Health.Failures == 1 && stopped.Theme.Health.Failures == 1 &&
        stopped.GameLaunch.Health.Failures == 0, "late cleanup failures remain with their modules");
}

using (var cleanupHost = new ModuleManager(_ => throw new IOException()))
{
    var cleanup = cleanupHost.GameLaunch;
    bool completed = false;
    cleanup.TryRun("prune", () => throw new IOException());
    cleanup.TryRun("finish", () => completed = true);
    cleanupHost.Dispose();
    Check(completed && !cleanup.TryRun("late", () => completed = false), "maintenance failure permits independent cleanup");
}

var brokenSink = new BrokenTraceListener();
System.Diagnostics.Trace.Listeners.Add(brokenSink);
var jobs = new LauncherJobManager();
int jobEvents = 0, localEvents = 0;
jobs.Changed += _ => throw new InvalidOperationException();
jobs.Changed += _ => jobEvents++;
var job = jobs.Start("check", "check");
job.Changed += _ => throw new InvalidOperationException();
job.Changed += _ => localEvents++;
job.SetProgress(40);
job.Finish();
Check(jobEvents == 3 && localEvents == 2 && !job.IsRunning, "job observers fail independently");

var preparation = new LaunchPreparation();
var firstJob = jobs.Start("launch", "first");
var firstToken = preparation.Begin(default, firstJob);
Check(preparation.TryReportFailure(firstJob) && !preparation.TryReportFailure(firstJob), "one failure per attempt");
using var callbackEntered = new ManualResetEventSlim();
using var releaseCallback = new ManualResetEventSlim();
using var callbackHook = firstToken.Register(() =>
{
    callbackEntered.Set();
    releaseCallback.Wait(TimeSpan.FromSeconds(10));
    throw new InvalidOperationException();
});
using var badJobHook = firstJob.Token.Register(() => throw new InvalidOperationException());
try
{
    await Task.Run(preparation.Cancel).WaitAsync(TimeSpan.FromSeconds(3));
    Check(callbackEntered.Wait(TimeSpan.FromSeconds(3)) && firstJob.State == LauncherJobState.Cancelled &&
        firstJob.Token.IsCancellationRequested, "blocked cancellation does not stall job cleanup");
}
finally { releaseCallback.Set(); }
Check(firstToken.IsCancellationRequested, "launch cancellation");
try { preparation.Finish(() => throw new IOException()); }
catch (IOException) { }
Check(!preparation.Active, "watcher failure releases preparation");
var nextJob = jobs.Start("launch", "next");
var nextToken = preparation.Begin(default, nextJob);
Check(!preparation.TryReportFailure(firstJob) && !nextToken.IsCancellationRequested &&
    preparation.TryReportFailure(nextJob), "stale callback cannot affect next launch");
preparation.End();
Check(!preparation.Active && preparation.Job == null, "preparation released");
{
    int generation = preparation.NewAttempt();
    var stopped = jobs.Start("launch", "forced");
    preparation.Begin(default, stopped);
    Check(preparation.Owns(generation, stopped) && !preparation.Owns(generation - 1, stopped)
        && !preparation.Owns(generation, firstJob), "preparation binds generation and job");
    preparation.MarkForceStopped();
    var updateJob = jobs.Start("update", "independent");
    Check(preparation.CanProcessExtras(generation, updateJob, true) &&
        !preparation.CanProcessExtras(generation, stopped, false) &&
        !preparation.CanProcessExtras(generation - 1, updateJob, true), "port update independent of launch force stop");
    Check(!preparation.Owns(generation, stopped) && !preparation.TryReportFailure(stopped),
        "force stop invalidates progress and report before cancellation");
    preparation.End();
    generation = preparation.NewAttempt();
    var failed = jobs.Start("launch", "failed");
    preparation.Begin(default, failed);
    failed.Finish(LauncherJobState.Failed);
    Check(preparation.Owns(generation, failed) && preparation.TryReportFailure(failed, out var elapsedSeconds)
        && elapsedSeconds >= 0 && !preparation.TryReportFailure(failed), "failed job retains one report only");
    preparation.End();
}

int activity = 0;
void Broken() => throw new InvalidOperationException();
void Count() => activity++;
var transfers = new LauncherDownloadGate();
transfers.ActivityChanged += Broken;
transfers.ActivityChanged += Count;
using (transfers.Bind("transfer"))
using (var idle = new CancellationTokenSource())
using (new LauncherDownloadGate.Body(idle, TimeSpan.FromSeconds(30)))
    Check(transfers.CanPause("transfer"), "download active despite observer");
transfers.ActivityChanged -= Broken;
transfers.ActivityChanged -= Count;
Check(activity == 2 && !transfers.CanPause("transfer"), "transfer released despite observer");

System.Diagnostics.Trace.Listeners.Remove(brokenSink);
Check(brokenSink.Calls > 0, "throwing diagnostic sink was exercised");
var steps = new List<string>();
using (var releaseStop = new ManualResetEventSlim())
{
    int stopped = 0, errors = 0;
    var scope = new ModuleManager(_ => Interlocked.Increment(ref errors));
    var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    using var registration = scope.Token.Register(() =>
    {
        entered.SetResult();
        releaseStop.Wait(TimeSpan.FromSeconds(5));
        throw new IOException();
    });
    scope.Core.OnClose("cancel", scope.RequestStop);
    scope.Account.OnClose("other", () => stopped++);
    scope.RequestStop();
    scope.Dispose();
    await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
    Check(stopped == 1 && scope.Token.IsCancellationRequested && !scope.Cancellation.IsCompleted,
        "slow cancellation permits independent cleanup");
    releaseStop.Set();
    await scope.Cancellation.WaitAsync(TimeSpan.FromSeconds(3));
    Check(errors == 1 && scope.Token.IsCancellationRequested, "one cancellation failure and stable late token");
}

var modules = new ModuleManager(fault => { steps.Add(fault.Operation); throw new Exception("logger"); });
modules.Theme.OnClose("A.stop", () => throw new InvalidOperationException());
modules.Workshop.OnClose("B.stop", () => steps.Add("released"));
Check(!modules.Theme.Start("A", () => throw new Exception()), "optional failure");
Check(modules.Workshop.Start("B", () => steps.Add("ready")), "independent startup");
modules.Dispose();
modules.Dispose();
Check(steps.SequenceEqual(["A", "ready", "A.stop", "released"]), "ordered cleanup despite failing logger");
try { modules.Mod.Start("C", () => { }); throw new Exception("accepted after shutdown"); }
catch (ObjectDisposedException) { }

namespace LauncherVI.Engine
{
    internal static class LauncherLog
    {
        internal static void Write(string name, string line) { }
        internal static void WriteGameOutput(string name, string line) { }
    }
    internal static class LauncherPaths
    {
        internal static readonly string DataDir = Path.Combine(Environment.GetEnvironmentVariable("GTAVI_TMP")
            ?? Path.GetTempPath(), Guid.NewGuid().ToString("N"));
    }
}
namespace LauncherVI.Mcp { internal enum McpFileAccessMode { Ask } }
namespace LauncherVI.Ai
{
    internal static class LauncherAiSecretStore
    {
        internal static string ProtectToBase64(string? value) => throw new NotSupportedException();
        internal static string UnprotectFromBase64(string? value) => throw new NotSupportedException();
    }
}

sealed class BrokenTraceListener : System.Diagnostics.TraceListener
{
    public int Calls { get; private set; }
    public override void Write(string? message) { Calls++; throw new IOException(); }
    public override void WriteLine(string? message) => Write(message);
}

sealed class LegacyProbe(bool fail) : ILaunchObserver
{
    internal int Calls { get; private set; }
    private void Record()
    {
        if (fail) throw new InvalidOperationException();
        Calls++;
    }
    public void OnGameLaunching(LaunchSessionInfo session)
    {
        if (fail) ((string[])session.Arguments)[0] = "changed";
        if (session.Arguments[0] == "first" || fail) Record();
    }
    public void OnGameStarted(LaunchSessionInfo session) => Record();
    public void OnGameExited(GameExitInfo session) => Record();
}

sealed class DispatchReplay(bool reject) : SynchronizationContext
{
    private Action? _pending;
    public override void Post(SendOrPostCallback callback, object? state)
    {
        _pending = () => callback(state);
        if (reject) throw new InvalidOperationException("reject");
        Replay();
    }
    internal void Replay() => _pending?.Invoke();
}
