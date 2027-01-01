using LauncherVI;
using LauncherVI.Engine;

internal static class LaunchFlowChecks
{
    private static async Task CheckPresentationAsync(Action<bool, string> check)
    {
        using var host = new ModuleManager(_ => { });
        bool active = true;
        var stages = new LaunchStages(false, false, false, "", () => active);
        int paints = 0;
        Task Present(Func<Task> loading, CancellationToken token) => stages.PresentAsync(host.GameLaunch, true,
            () => host.Save.TryRun("launch.card", () => throw new IOException()),
            () => throw new IOException(), () => throw new IOException(),
            () => host.Theme.RunAsync("launch.loading", loading),
            () => { paints++; return Task.CompletedTask; }, token);
        await Present(() => throw new IOException(), default);
        check(paints == 1 && host.GameLaunch.Health.Failures == 2 && host.Save.Health.Failures == 1 &&
            host.Theme.Health.Failures == 1, "launch continues after independent display failures");
        var sequence = new List<string>();
        await stages.PresentAsync(host.GameLaunch, true, () => { }, () => sequence.Add("expand"),
            () => sequence.Add("stop"), () => { sequence.Add("loading"); return Task.CompletedTask; },
            () => { sequence.Add("paint"); return Task.CompletedTask; }, default,
            () => { sequence.Add("stage"); throw new IOException(); });
        check(sequence.SequenceEqual(["expand", "stop", "loading", "stage", "paint"]) &&
            host.GameLaunch.Health.Failures == 3, "custom launch stage fault preserves paint order");
        using var stop = new CancellationTokenSource();
        foreach (bool cancel in new[] { false, true })
        {
            active = true;
            var gate = new TaskCompletionSource();
            var pending = Present(() => gate.Task, stop.Token);
            if (cancel) stop.Cancel();
            else active = false;
            gate.SetResult();
            try { await pending; }
            catch (OperationCanceledException) { }
            check(pending.IsCanceled && paints == 1, cancel ? "cancel during launch display" : "selection changed during launch display");
        }
    }

    private static async Task CheckAttemptAsync(Action<bool, string> check)
    {
        foreach (string path in new[] { "ok", "cancel", "force", "obsolete", "late", "close", "dialog", "error" })
        {
            int faults = 0, watched = 0, finished = 0, dialogs = 0, dismissed = 0;
            string? hint = null;
            using var host = new ModuleManager(_ => faults++);
            var preparation = new LaunchPreparation();
            int generation = preparation.NewAttempt();
            var flow = new GameLaunchFlow(preparation, host.GameLaunch, new LauncherJob("launch", path),
                new LaunchStages(false, false, false, ""));
            await flow.RunAttemptAsync(_ =>
            {
                if (path == "ok") return Task.CompletedTask;
                if (path == "close") host.RequestStop();
                if (path == "force") preparation.MarkForceStopped();
                if (path is "dialog" or "error" or "obsolete") throw new IOException(path);
                throw new OperationCanceledException();
            }, _ => { }, () => watched++, () => path != "obsolete" && generation == preparation.Generation,
            message =>
            {
                dialogs++;
                if (path == "dialog") throw new IOException();
                return Task.CompletedTask;
            }, async () =>
            {
                dismissed++;
                await Task.Yield();
                if (path == "late") preparation.NewAttempt();
            }, key => hint = key, () => { finished++; return Task.CompletedTask; });
            check(watched == 1 && finished == 1 && !preparation.Active && faults == (path == "dialog" ? 1 : 0)
                && dialogs == (path is "dialog" or "error" ? 1 : 0)
                && dismissed == (path is "cancel" or "force" or "late" ? 1 : 0)
                && hint == (path switch { "cancel" => "launchCancelled", "force" => "launchForceStopped", _ => null }),
                $"launch attempt {path}");
        }
    }

    private static async Task CheckCustomAsync(Action<bool, string> check)
    {
        foreach (string mode in new[] { "cancel", "throw", "released", "unattached", "normal" })
        {
            using var host = new ModuleManager(_ => { });
            var flow = new CustomLaunchFlow(new(), host.GameLaunch, _ => { });
            int observed = 0;
            var exit = new TaskCompletionSource();
            var work = flow.TrackAsync(() => mode switch
            {
                "cancel" => Task.FromCanceled(new CancellationToken(true)),
                "throw" => Task.FromException(new IOException()),
                _ => Task.CompletedTask
            }, () => mode is not ("released" or "unattached"), () => { observed++; return exit.Task; });
            check(work.IsCompleted && observed == (mode is "released" or "unattached" ? 0 : 1),
                $"custom exit observer survives preparation {mode}");
            exit.SetResult();
            try { await work; }
            catch (OperationCanceledException) when (mode == "cancel") { }
            catch (IOException) when (mode == "throw") { }
        }

        foreach (string path in new[] { "report", "watch", "stop", "close", "obsolete", "dialog", "normal" })
        {
            List<string> faults = [];
            using var host = new ModuleManager(f => faults.Add(f.Operation));
            var preparation = new LaunchPreparation();
            preparation.NewAttempt();
            int reports = 0, watched = 0, restored = 0, started = 0, shown = 0;
            var flow = new CustomLaunchFlow(preparation, host.GameLaunch, failure =>
            {
                reports++;
                if (path == "report") throw new IOException();
            });
            async Task Start(CancellationToken token)
            {
                started++;
                await Task.Yield();
                await Run();
                if (path == "close") host.RequestStop();
                if (path == "stop") preparation.MarkForceStopped();
                if (path == "obsolete") throw new OperationCanceledException();
                token.ThrowIfCancellationRequested();
                if (path == "normal") return;
                if (path == "report") flow.Fail("launch-early-exit", 1);
                throw new IOException();
            }
            Task Run() => flow.RunAsync(Start, () => path == "obsolete", () =>
            {
                watched++;
                if (path == "watch") throw new IOException();
            }, _ =>
            {
                shown++;
                return path == "dialog" ? Task.FromException(new IOException()) : Task.CompletedTask;
            }, () => { restored++; return Task.CompletedTask; });

            await Run();
            int failures = path is "report" or "watch" or "dialog" ? 1 : 0;
            check(started == 1 && watched == 1 && restored == 1 && !preparation.Active &&
                reports == failures && shown == failures && faults.Count == failures, $"custom launch cleanup {path}");
            if (path == "close") continue;
            preparation.NewAttempt();
            await new CustomLaunchFlow(preparation, host.GameLaunch, _ => { }).RunAsync(
                _ => Task.CompletedTask, () => false, () => watched++,
                _ => Task.CompletedTask, () => Task.CompletedTask);
            check(watched == 2 && !preparation.Active, $"custom launch retry {path}");
        }
    }

    private sealed class Batch(Action release) : IDisposable
    {
        public void Dispose() => release();
    }

    private static async Task CheckStagesAsync(Action<bool, string> check)
    {
        foreach (var step in new[] { LaunchStep.AskAi, LaunchStep.OpenFullSettings, LaunchStep.ExtrasCancelled,
            LaunchStep.Deployed, LaunchStep.Compiled })
        {
            using var modules = new ModuleManager(_ => { });
            var flow = new GameLaunchFlow(new(), modules.GameLaunch, new("launch", "publish"), new(true, false, false, ""));
            int refresh = 0, available = 0, cleared = 0, probes = 0;
            string? hint = null, notice = null;
            flow.PublishStep(step, () => ++probes == 1, () => true, () => cleared++, () => refresh++,
                () => available++, key => hint = key, (_, key) => notice = key, default);
            bool navigate = step is LaunchStep.AskAi or LaunchStep.OpenFullSettings;
            string? expected = step switch
            {
                LaunchStep.Deployed => "launchDeployCompleteCompileHint",
                LaunchStep.Compiled => "launchCompileCompleteLaunchHint",
                _ => null
            };
            check(flow.Destination == (navigate ? step : LaunchStep.Ready) && hint == expected && notice == expected &&
                probes == (step == LaunchStep.Deployed ? 1 : 0) && refresh == (step == LaunchStep.Compiled ? 1 : 0) &&
                available == (navigate ? 0 : 1) && cleared == (expected == null ? 1 : 0), $"publish {step}");
        }
        foreach (string fault in new[] { "refresh", "probe", "cancel", "throw" })
        {
            using var modules = new ModuleManager(_ => { });
            using var stop = new CancellationTokenSource();
            var job = new LauncherJob("launch", fault);
            job.Finish(LauncherJobState.Done);
            var flow = new GameLaunchFlow(new(), modules.GameLaunch, job, new(true, false, false, ""));
            bool active = true;
            int probes = 0, hints = 0, notices = 0;
            flow.PublishStep(LaunchStep.Deployed, () => { probes++; active = fault != "probe"; return false; },
                () => active, () => { }, () => { }, () => active = fault != "refresh",
                _ => { hints++; if (fault == "cancel") stop.Cancel(); else throw new IOException(); },
                (_, key) => notices += key == "launchDeployCompleteLaunchHint" ? 1 : 10, stop.Token);
            check(job.State == LauncherJobState.Done && probes == (fault == "refresh" ? 0 : 1) &&
                hints == (fault is "refresh" or "probe" ? 0 : 1) && notices == (fault == "throw" ? 1 : 0),
                $"stage publication isolation {fault}");
        }

        foreach (string scenario in new[] { "ready", "deploy", "compile", "path", "cancel", "stale", "release", "blocked", "stale-block", "stale-batch", "failure" })
        {
            using var modules = new ModuleManager(_ => { });
            var preparation = new LaunchPreparation();
            var job = new LauncherJob("launch", scenario);
            bool active = true;
            var stages = new LaunchStages(true, false, false, "", () => active);
            var flow = new GameLaunchFlow(preparation, modules.GameLaunch, job, stages);
            int released = 0, presented = 0, launches = 0, watches = 0;
            var step = scenario switch
            {
                "deploy" => LaunchStep.Deployed, "compile" => LaunchStep.Compiled,
                "path" => LaunchStep.PathFailed, _ => LaunchStep.Ready
            };
            await flow.RunAsync(token => flow.RunStagesAsync<string, string>(
                () => Task.CompletedTask, () =>
                {
                    if (scenario == "stale-block") active = false;
                    return scenario is "blocked" or "stale-block" ? "reason" : null;
                }, _ => check(active, "blocked hint still current"), () => { },
                () =>
                {
                    if (scenario == "stale-batch") active = false;
                    return new Batch(() =>
                    {
                        released++;
                        if (scenario == "release") throw new IOException();
                    });
                },
                async () =>
                {
                    await Task.Yield();
                    if (!active) throw new Exception("expired preparation");
                    if (scenario == "cancel") preparation.Cancel();
                    if (scenario == "stale") active = false;
                    if (scenario == "failure") throw new IOException();
                    return (step, "port", "contract");
                }, () => "path", () => Task.CompletedTask, () => active,
                (_, _) => presented++, (port, contract) =>
                {
                    check(port == "port" && contract == "contract" && released == 0, "launch uses prepared batch");
                    launches++;
                    job.Finish(LauncherJobState.Done);
                    return Task.CompletedTask;
                }, token), _ => { }, () => watches++);
            check(!preparation.Active && watches == 1 && released == (scenario is "blocked" or "stale-block" ? 0 : 1) &&
                launches == (scenario is "ready" or "release" ? 1 : 0) &&
                presented == (scenario is "deploy" or "compile" ? 1 : 0) &&
                job.State == (scenario switch
                {
                    "path" or "failure" or "blocked" => LauncherJobState.Failed,
                    "cancel" or "stale" or "stale-block" or "stale-batch" => LauncherJobState.Cancelled,
                    _ => LauncherJobState.Done
                }), $"launch stage ownership {scenario}");
        }
    }

    internal static async Task RunAsync(Action<bool, string> check)
    {
        var picker = new LaunchSelection("original", "");
        var guard = new LaunchSelectionGuard(() => picker, ("original", "v1"));
        picker = new("original", "v2");
        check(!guard.Current(), "unrequested version change stops preparation");
        guard.Adopt("v2");
        check(guard.Current() && guard.Saved == ("original", "v1"), "deployment accepts version without losing initial settings");
        picker = new("different", "v2");
        check(!guard.Current(), "same version in a different repository is stale");
        foreach (string scenario in new[] { "report", "cancel", "changed", "late" })
        {
            using var modules = new ModuleManager(_ => { });
            using var cancel = new CancellationTokenSource();
            bool active = scenario != "changed";
            if (scenario == "cancel") cancel.Cancel();
            var task = new LauncherJob("launch", "probe");
            var probe = new GameLaunchFlow(new(), modules.GameLaunch, task,
                new LaunchStages(true, false, false, "", () => active));
            int reports = 0, dialogs = 0;
            try
            {
                await probe.RejectPreflightAsync("detail", () =>
                {
                    reports++;
                    if (scenario == "late") active = false;
                    throw new IOException();
                }, () => { dialogs++; return Task.CompletedTask; }, cancel.Token);
                check(scenario == "report" && task.State == LauncherJobState.Failed && dialogs == 1,
                    "preflight failure survives a broken reporter");
            }
            catch (OperationCanceledException)
            {
                check(scenario != "report" && reports == (scenario == "late" ? 1 : 0) && dialogs == 0,
                    $"preflight suppresses obsolete diagnostics {scenario}");
            }
        }
        foreach (string kind in new[] { "directory", "archive", "cache", "ok" })
        {
            using var modules = new ModuleManager(_ => { });
            var routingJob = new LauncherJob("launch", "probe");
            var routingFlow = new GameLaunchFlow(new(), modules.GameLaunch, routingJob, new LaunchStages(true, false, false, ""));
            LaunchPreflightFailure? routingFailure = kind switch
            {
                "directory" => new("Missing", "missing", "hint"),
                "archive" => new("ArchivesEmpty", "empty", null),
                "cache" => LaunchPreflightFailure.Cache("dir", "Write", false, "error",
                    key => key == "launchCacheFailedFormat" ? "{0}/{1}/{2}" : key, "context"),
                _ => null
            };
            List<string> calls = [];
            bool ready = await routingFlow.CheckPreflightAsync(routingFailure,
                (stage, detail, operation) => calls.Add($"{stage}:{detail}:{operation}"),
                calls.Add, (title, detail) => { calls.Add(title + ":" + detail); return Task.CompletedTask; }, default);
            string[] expected = kind switch
            {
                "directory" => ["launch-game-dir:missing:Missing", "hint"],
                "archive" => ["launch-archives::ArchivesEmpty", "launchGameArchivesTitle:empty"],
                "cache" => ["launch-cache:error:Write", "launchCacheFailedTitle:dir/launchCacheStepWrite/error\nlaunchCacheHint\ncontext"],
                _ => []
            };
            check(ready == (kind == "ok") && calls.SequenceEqual(expected), $"preflight routing {kind}");
        }
        await CheckStagesAsync(check);
        foreach (string path in new[] { "settings", "current", "repo", "version", "closed", "fail", "reenter", "ai", "guest", "ai-change" })
        {
            var saved = new LaunchSelection(path == "current" ? "port" : "old", "1");
            var navigation = new LaunchNavigation(path is "ai" or "guest" or "ai-change" ? LaunchStep.AskAi : LaunchStep.OpenFullSettings,
                "port", saved);
            if (path == "repo") saved = new("other", "1");
            if (path == "version") saved = new("old", "2");
            bool active = path != "closed";
            int writes = 0;
            var page = navigation.Resolve(() => active, () => saved, id =>
            {
                writes++;
                if (path == "fail") return false;
                saved = saved with { Repo = id };
                if (path == "reenter") active = false;
                return true;
            }, () =>
            {
                if (path == "ai-change") saved = new("new", "2");
                return path != "guest";
            });
            check(writes == (path is "settings" or "fail" or "reenter" ? 1 : 0) && page == (path switch
            {
                "settings" or "current" => LaunchPage.Settings,
                "ai" => LaunchPage.Ai,
                "fail" => LaunchPage.SaveFailed,
                _ => LaunchPage.None
            }), $"launch navigation {path}");
        }
        await CheckPresentationAsync(check);
        await CheckAttemptAsync(check);
        await CheckCustomAsync(check);
        await CheckCancellationAsync(check);
        await CheckProfilesAsync(check);
        await CheckInterruptedExtrasAsync(check);
        await CheckPlansAsync(check);
        foreach (var interruption in new[] { "content", "update", "stop", "restore", "availability", "button", "custom" })
        {
            using var modules = new ModuleManager(_ => { });
            var session = new LaunchPreparation();
            int generation = session.NewAttempt();
            List<string> steps = [];
            bool visible = true;
            void Step(string name)
            {
                steps.Add(name);
                if (name != interruption) return;
                if (name == "content") visible = false;
                else session.NewAttempt();
            }
            bool publish = await session.RestoreAsync(generation, modules.GameLaunch, modules.Repository, modules.Update,
                () => Step("content"), () => Step("update"), () => visible, () => Step("stop"),
                () => { Step("restore"); return Task.CompletedTask; }, () => Step("availability"), () => Step("button"),
                interruption == "custom" ? null : () => Step("destination"));
            string[] ordered = ["content", "update", "stop", "restore", "availability", "button"];
            check(!publish && steps.SequenceEqual(ordered.Take(interruption == "custom" ? ordered.Length :
                Array.IndexOf(ordered, interruption) + 1)), "stop stale launch restoration " + interruption);
        }
        foreach (var broken in new[] { "content", "update", "restart", "close" })
        {
            List<string> errors = [];
            using var modules = new ModuleManager(f => errors.Add(f.Operation));
            var session = new LaunchPreparation();
            int generation = session.NewAttempt();
            bool visible = true;
            List<string> steps = [];
            void Run(string name)
            {
                steps.Add(name);
                if (name == broken) throw new IOException();
            }
            bool publish = await session.RestoreAsync(generation, modules.GameLaunch, modules.Repository, modules.Update,
                () => Run("content"), () => Run("update"), () => visible, () => Run("stop"), async () =>
                {
                    await Task.Yield();
                    Run("restore");
                    if (broken == "restart") session.NewAttempt();
                    if (broken == "close") visible = false;
                }, () => { }, () => { }, () => { });
            check(steps.SequenceEqual(["content", "update", "stop", "restore"]) &&
                (broken is "restart" or "close" ? !publish && errors.Count == 0 :
                    publish && errors.SequenceEqual(["launch.resume-" + broken])), $"launch restoration {broken}");
        }

        List<string> faults = [];
        using var host = new ModuleManager(fault => faults.Add(fault.Operation));
        var preparation = new LaunchPreparation();
        int old = preparation.NewAttempt();
        preparation.Begin(host.GameLaunch.Token);
        preparation.MarkForceStopped();
        bool reentryRejected = false;
        try { preparation.NewAttempt(); }
        catch (InvalidOperationException) { reentryRejected = true; }
        preparation.End();
        check(reentryRejected && preparation.Generation == old && preparation.ForceStopped, "running game retains stop after preparation");
        check(preparation.NewAttempt() != old && !preparation.ForceStopped, "next launch invalidates old feedback and resets stop");
        foreach (var step in Enum.GetValues<LaunchStep>())
        {
            var task = new LauncherJob("launch", step.ToString());
            var run = new GameLaunchFlow(preparation, host.GameLaunch, task, new LaunchStages(false, false, false, ""));
            object port = new();
            int restores = 0;
            bool present = await run.CompletePreparationAsync(step, port, "path", () =>
            {
                restores++;
                return Task.CompletedTask;
            }, () => true, default);
            var expected = step switch
            {
                LaunchStep.Ready or LaunchStep.Aborted => LauncherJobState.Running,
                LaunchStep.Deployed or LaunchStep.Compiled => LauncherJobState.Done,
                LaunchStep.PathFailed => LauncherJobState.Failed,
                _ => LauncherJobState.Cancelled
            };
            check(task.State == expected && restores == (expected == LauncherJobState.Done ? 1 : 0)
                && present == (step is not (LaunchStep.Aborted or LaunchStep.PathFailed))
                && task.Result == (step == LaunchStep.Deployed ? port : null)
                && task.Error == (step == LaunchStep.PathFailed ? "path" : null), $"preparation result {step}");
        }
        foreach (bool cancel in new[] { true, false })
        {
            using var stop = new CancellationTokenSource();
            bool current = true;
            var task = new LauncherJob("launch", "late");
            var run = new GameLaunchFlow(preparation, host.GameLaunch, task, new LaunchStages(false, false, false, ""));
            bool present = await run.CompletePreparationAsync(LaunchStep.Compiled, null, null, async () =>
            {
                await Task.Yield();
                if (cancel) stop.Cancel(); else current = false;
            }, () => current, stop.Token);
            var expired = new LauncherJob("launch", "expired");
            var oldRun = new GameLaunchFlow(preparation, host.GameLaunch, expired, new LaunchStages(false, false, false, ""));
            check(!await oldRun.CompletePreparationAsync(LaunchStep.Ready, null, null,
                () => throw new Exception("stale restore"), () => current, stop.Token)
                && expired.State == LauncherJobState.Cancelled, $"expired launch is cancelled cancel={cancel}");
            check(!present && task.State == LauncherJobState.Done, $"skip stale completion notice cancel={cancel}");
        }
        int watches = 0;
        var stages = new LaunchStages(true, false, false, "trial");
        var job = new LauncherJob("launch", "first");
        var flow = new GameLaunchFlow(preparation, host.GameLaunch, job, stages);
        bool reported = false;
        var failure = await flow.RunAsync(_ =>
        {
            stages.FailureStage = "launch-save";
            throw new IOException();
        }, error =>
        {
            reported = error.Stage == "launch-save" && preparation.TryReportFailure(job);
            throw new InvalidOperationException("report failed");
        }, () => { watches++; throw new InvalidOperationException("watcher failed"); });
        check(reported, "launch fault is attributed before preparation ends");
        check(failure is { Stage: "launch-save", Error: IOException } && job.State == LauncherJobState.Failed &&
            faults.SequenceEqual(["launch.failure-report", "launch.watch"]) && watches == 1 && !preparation.Active,
            "report and watcher failure still settle the job and release preparation");

        stages.FailureStage = "deploy-install";
        var download = new LauncherJob("launch", "timeout");
        flow = new GameLaunchFlow(preparation, host.GameLaunch, download, stages);
        var timedOut = await flow.RunAsync(_ => Task.FromException(new OperationCanceledException()),
            _ => { }, () => watches++);
        check(timedOut is { Stage: "deploy-download", Operation: "Timeout", Cancelled: false } &&
            download.State == LauncherJobState.Failed, "unrequested download timeout remains a fault");

        var cancelled = new LauncherJob("launch", "cancelled");
        flow = new GameLaunchFlow(preparation, host.GameLaunch, cancelled, stages);
        var stopped = await flow.RunAsync(async token =>
        {
            await Task.Yield();
            preparation.Cancel();
            token.ThrowIfCancellationRequested();
        }, _ => throw new Exception("reported cancellation"), () => watches++);
        check(stopped is { Cancelled: true } && cancelled.State == LauncherJobState.Cancelled &&
            !preparation.Active && faults.Count == 2, "user cancellation during deployment is not a timeout");

        var completed = new LauncherJob("launch", "started");
        flow = new GameLaunchFlow(preparation, host.GameLaunch, completed, stages);
        var afterStart = await flow.RunAsync(_ =>
        {
            completed.Finish();
            throw new IOException("window observation failed");
        }, _ => throw new Exception("reported an already completed job"), () => watches++);
        check(afterStart is { Error: IOException } && completed.State == LauncherJobState.Done && faults.Count == 2,
            "after start, watcher handoff does not rewrite a completed launch");

        var next = new LauncherJob("launch", "next");
        flow = new GameLaunchFlow(preparation, host.GameLaunch, next, stages);
        var result = await flow.RunAsync(token =>
        {
            token.ThrowIfCancellationRequested();
            next.Finish();
            return Task.CompletedTask;
        }, _ => throw new Exception("unexpected error"), () => watches++);
        check(result is null && next.State == LauncherJobState.Done && !preparation.Active && watches == 5,
            "a new launch succeeds after mixed failures with one handoff per run");

        var existing = new LauncherJob("launch", "existing");
        var original = preparation.Begin(host.Token, existing);
        var duplicate = new LauncherJob("launch", "duplicate");
        flow = new GameLaunchFlow(preparation, host.GameLaunch, duplicate, stages);
        var rejected = await flow.RunAsync(_ => throw new Exception("duplicate start"), _ => { }, () => watches++);
        check(rejected is { Cancelled: true } && duplicate.State == LauncherJobState.Cancelled &&
            preparation.Job == existing && existing.IsRunning && !original.IsCancellationRequested && watches == 5,
            "a duplicate launch cannot release the active owner's job or watcher");
        existing.Finish();
        preparation.End();

        host.RequestStop();
        var closed = new LauncherJob("launch", "closed");
        flow = new GameLaunchFlow(preparation, host.GameLaunch, closed, stages);
        var late = await flow.RunAsync(_ => throw new Exception("late start"), _ => { }, () => watches++);
        check(late is { Cancelled: true } && closed.State == LauncherJobState.Cancelled && !preparation.Active,
            "closed window cannot start a new game");
    }

    private static async Task CheckCancellationAsync(Action<bool, string> check)
    {
        var catalog = new object();
        var snapshot = catalog;
        try
        {
            await new LaunchStages(true, false, false, "changed").ConfirmProfileAsync(true, null, () => false,
                () => { catalog = new object(); return Task.FromResult(true); }, default,
                () => ReferenceEquals(snapshot, catalog));
            throw new Exception("stale catalog accepted");
        }
        catch (InvalidOperationException error) when (error.Message == "changed")
        {
            check(true, "contract replacement during extras prevents stale launch");
        }

        using var changed = new CancellationTokenSource();
        try
        {
            await new LaunchStages(true, false, false, "trial").ConfirmProfileAsync(true, null, () => false,
                () => { changed.Cancel(); return Task.FromResult(false); }, changed.Token);
            throw new Exception("stale profile rejection");
        }
        catch (OperationCanceledException) when (changed.IsCancellationRequested)
        {
            check(true, "cancelled profile check cannot publish a stale rejection");
        }
        string[] order = ["path", "install", "deployed", "recheck", "cache", "extras", "compile"];
        foreach (bool replaced in new[] { false, true })
        foreach (bool success in new[] { true, false })
        foreach (var stop in order)
        {
            bool active = true;
            var stages = new LaunchStages(true, false, false, "trial", () => active);
            using var cancellation = new CancellationTokenSource();
            List<string> steps = [];
            Task<bool> Visit(string name)
            {
                steps.Add(name);
                if (stop == name && replaced) active = false;
                else if (stop == name) cancellation.Cancel();
                return Task.FromResult(stop != name || success);
            }
            try
            {
                await stages.PrepareAsync(() => true, after => Visit(after ? "recheck" : "path"),
                    _ => Visit("install"), () => _ = Visit("deployed"), () => Visit("cache"),
                    () => Visit("extras"), async () =>
                    {
                        await Visit("compile");
                        return (stop == "compile" && !success ? PrecompileOutcome.Aborted : PrecompileOutcome.Succeeded, false);
                    }, cancellation.Token);
                throw new Exception($"missed cancellation after {stop}");
            }
            catch (OperationCanceledException error) when (replaced ? error is LaunchSupersededException : cancellation.IsCancellationRequested)
            {
                check(steps.SequenceEqual(order.Take(Array.IndexOf(order, stop) + 1)), $"no work after {stop} cancellation, success={success}, replaced={replaced}");
            }
        }
    }

    private static async Task CheckProfilesAsync(Action<bool, string> check)
    {
        foreach (var choice in Enum.GetValues<PortProfileFirstLaunchAction>())
        {
            var stages = new LaunchStages(false, false, false, "trial");
            int extras = 0;
            var result = await stages.ConfirmProfileAsync(false, () => Task.FromResult(choice),
                () => false, () => Task.FromResult(++extras == 1), default);
            check(choice switch
            {
                PortProfileFirstLaunchAction.AskAi => result == LaunchStep.AskAi && extras == 0,
                PortProfileFirstLaunchAction.OpenFullSettings => result == LaunchStep.OpenFullSettings && extras == 0,
                _ => result == LaunchStep.Ready && extras == 1
            }, $"profile action controls the next stage: {choice}");
        }
        var trial = new LaunchStages(false, true, false, "trial");
        check(await trial.ConfirmProfileAsync(false, () => throw new Exception("trial prompt"),
            () => false, () => throw new Exception("duplicate extras"), default) == LaunchStep.Ready,
            "trial skips prompt and unchanged dependencies");
        foreach (bool compiled in new[] { true, false })
            check(await trial.ConfirmProfileAsync(compiled, null,
                () => !compiled, () => Task.FromResult(false), default) == LaunchStep.ExtrasCancelled,
                $"cancelled extras stop the plan after {(compiled ? "compilation" : "catalog refresh")}");
        using var stop = new CancellationTokenSource();
        try
        {
            await new LaunchStages(false, false, false, "trial").ConfirmProfileAsync(false,
                () => { stop.Cancel(); return Task.FromResult(PortProfileFirstLaunchAction.AskAi); },
                () => false, () => throw new Exception("late extras"), stop.Token);
            throw new Exception("late navigation");
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            check(true, "closing during the first-launch prompt prevents late navigation");
        }
    }

    private static async Task CheckInterruptedExtrasAsync(Action<bool, string> check)
    {
        var choices = new InterruptedExtras();
        var build = new InterruptedExtras.Build("release", "day-1", "hash");
        var first = choices.Begin("a", "1", "dir/", "game.exe", build, 4);
        var second = choices.Begin("b", "1", "dir2", "game.exe", build, 4);
        InterruptedExtras.Attempt? Retry(int generation) => choices.Retry("A", "1", "DIR", "GAME.EXE", generation);
        check(Retry(5) is null, "An unfinished choice has no result");
        choices.Finish(first, interrupted: true);
        choices.Finish(second, interrupted: true);
        check(Retry(4) is null && Retry(5) == first, "Interrupted choices resume only on the next launch");
        check(choices.Retry("a", "2", "dir", "game.exe", 5) is null &&
            choices.Retry("a", "1", "other", "game.exe", 5) is null &&
            choices.Retry("a", "1", "dir", "another.exe", 5) is null,
            "Interrupted choices never cross versions, directories or executables");
        var retry = choices.Begin("a", "1", "dir", "game.exe", build, 5);
        choices.Finish(first, interrupted: false);
        check(!choices.Current(first) && Retry(6) == retry, "A late completion cannot clear a newer prompt");
        choices.Finish(retry, interrupted: false);
        choices.Finish(first, interrupted: true);
        check(Retry(6) is null && choices.Retry("b", "1", "dir2", "game.exe", 6) == second,
            "Explicit skip settles just one deployment and a late interruption cannot revive it");
        var fresh = choices.Begin("b", "1", "dir2", "game.exe", build with { InstalledAt = "day-2" }, 6);
        check(!fresh.Interrupted && !choices.Current(second), "Reinstalling does not inherit a deferred selection");
        check(new InterruptedExtras().Retry("b", "1", "dir2", "game.exe", 6) is null,
            "Deferred choices never escape their window");
        var replacement = build with { Id = "nightly" };
        check(!choices.Matches(fresh, replacement) && !choices.Current(fresh),
            "A new build sharing the same path invalidates the old handoff");
        var updated = choices.Begin("b", "1", "dir2", "game.exe", build, 7);
        choices.Finish(updated, true);
        check(!choices.Matches(updated, build with { Sha256 = "other" }) && !choices.Current(updated),
            "A replaced executable with the same build ID cannot inherit a prompt");

        foreach (string mode in new[] { "close", "lost", "failed", "cancelled", "retired", "newer", "temporary", "confirmed" })
        {
            var session = new InterruptedExtras();
            var attempt = session.Begin("a", "1", "dir", "game.exe", build, 10);
            using var cancel = new CancellationTokenSource();
            int faults = 0;
            bool current = true;
            InterruptedExtras.Attempt? later = null;
            async Task<PromptResult?> Show()
            {
                await Task.Yield();
                if (mode == "lost") return null;
                if (mode == "failed") throw new InvalidOperationException("No presenter");
                if (mode == "cancelled") cancel.Cancel();
                if (mode == "retired") current = false;
                if (mode == "newer")
                {
                    later = session.Begin("a", "1", "dir", "game.exe", build, 11);
                    session.Finish(later, true);
                }
                return new(mode switch
                {
                    "temporary" => RepositoryExtrasDialogAction.SkipAllTemporary,
                    "close" => RepositoryExtrasDialogAction.Interrupted,
                    _ => RepositoryExtrasDialogAction.DownloadSelected,
                });
            }
            var answer = session.AskAsync(attempt, Show, static reply => reply.Action,
                () => current, _ => faults++, cancel.Token);
            PromptResult? submitted = null;
            try { submitted = await answer; }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
            bool accepted = mode is "temporary" or "confirmed";
            if (submitted != null) session.Finish(attempt, interrupted: false);
            session.Finish(attempt, interrupted: accepted); // A duplicate, contradictory completion must be harmless.
            var resume = session.Retry("a", "1", "dir", "game.exe", 12);
            check((submitted != null) == accepted && answer.IsCanceled == (mode == "cancelled") &&
                faults == (mode == "failed" ? 1 : 0) && resume == (accepted ? null : later ?? attempt) &&
                session.Deferred("a", "1", "dir/", "game.exe", build, 10) == (!accepted && later == null) &&
                !session.Deferred("a", "1", "dir", "game.exe", replacement, 10),
                "Only a current, explicit answer settles an interrupted deployment: " + mode);
        }
    }

    private sealed record PromptResult(RepositoryExtrasDialogAction Action);

    private static async Task CheckPlansAsync(Action<bool, string> check)
    {
        foreach (var failure in Enum.GetValues<PlanFailure>())
        {
            List<string> errors = [];
            using var modules = new ModuleManager(f => errors.Add(f.Operation));
            var flow = new GameLaunchFlow(new(), modules.GameLaunch, new LauncherJob("launch", "plan"),
                new LaunchStages(false, false, false, ""));
            string? report = null;
            string detail;
            try
            {
                detail = flow.PlanError(failure, "contract", "port", key => key == "launchMissingExeFormat" ? "{0}" : key,
                    (stage, message, operation) =>
                    {
                        report = stage + "/" + message + operation;
                        throw new IOException();
                    });
            }
            catch (InvalidOperationException ex) when (failure == PlanFailure.SelectionChanged) { detail = ex.Message; }
            check((detail, report) == (failure switch
            {
                PlanFailure.SelectionChanged => ("recoverySelectionChanged", (string?)null),
                PlanFailure.Missing => ("port", "launch-executable/Missing"),
                PlanFailure.XboxTitle => ("launchXboxTitleAsPort", "launch-executable/XboxTitle"),
                _ => ("contract", "launch-plan/contract")
            }) && errors.Count == (report == null ? 0 : 1), $"plan failure {failure}");
        }
        foreach (bool cancel in new[] { false, true })
        {
            using var modules = new ModuleManager(_ => { });
            using var source = new CancellationTokenSource();
            var task = new LauncherJob("launch", "review");
            var stages = new LaunchStages(false, false, false, "") { FailureStage = "launch-plan" };
            var flow = new GameLaunchFlow(new(), modules.GameLaunch, task, stages);
            bool published = false;
            var planResult = await flow.RunAsync(async _ =>
            {
                flow.CheckPlan(() => true, source.Token);
                await Task.Yield();
                if (cancel) source.Cancel();
                flow.CheckPlan(() => cancel, source.Token);
                published = true;
            }, _ => published = true, () => { });
            check(!published && planResult is { Cancelled: true } && task.State == LauncherJobState.Cancelled,
                $"discard late plan cancel={cancel}");
        }
    }
}
