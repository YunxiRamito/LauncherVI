using LauncherVI;
using LauncherVI.Engine;

internal static class LaunchFlowChecks
{
    internal static async Task RunAsync(Action<bool, string> check)
    {
        await CheckCancellationAsync(check);
        await CheckProfilesAsync(check);
        var choices = new InterruptedExtras();
        choices.Defer("a", "1", "dir/", 4);
        choices.Defer("b", "1", "dir2", 4);
        check(!choices.ShouldRetry("a", "1", "dir", 4) && choices.ShouldRetry("A", "1", "DIR", 5),
            "Interrupted choices resume only on the next launch");
        check(!choices.ShouldRetry("a", "2", "dir", 5) && !choices.ShouldRetry("a", "1", "other", 5),
            "Interrupted choices never cross versions or directories");
        choices.Clear("a", "1", "dir");
        check(!choices.ShouldRetry("a", "1", "dir", 5) && choices.ShouldRetry("b", "1", "dir2", 5),
            "Completing one deployment keeps another repository pending");

        List<string> faults = [];
        using var host = new ModuleManager(fault => faults.Add(fault.Operation));
        var preparation = new LaunchPreparation();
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
        string[] order = ["path", "install", "deployed", "recheck", "cache", "extras", "compile"];
        foreach (var stop in order)
        {
            var stages = new LaunchStages(true, false, false, "trial");
            using var cancellation = new CancellationTokenSource();
            List<string> steps = [];
            Task<bool> Visit(string name)
            {
                steps.Add(name);
                if (stop == name) cancellation.Cancel();
                return Task.FromResult(true);
            }
            try
            {
                await stages.PrepareAsync(() => true, after => Visit(after ? "recheck" : "path"),
                    _ => Visit("install"), () => _ = Visit("deployed"), () => Visit("cache"),
                    () => Visit("extras"), async () =>
                    {
                        await Visit("compile");
                        return (PrecompileOutcome.Succeeded, false);
                    }, cancellation.Token);
                throw new Exception($"missed cancellation after {stop}");
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                check(steps.SequenceEqual(order.Take(Array.IndexOf(order, stop) + 1)), $"no work after {stop} cancellation");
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
}
