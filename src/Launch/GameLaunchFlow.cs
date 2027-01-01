using System.ComponentModel;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using LauncherVI.Engine;

namespace LauncherVI;

internal enum PlanFailure { SelectionChanged, Contract, Missing, XboxTitle }

internal readonly record struct LaunchInterruption(string Stage, Exception? Error, string? Operation = null)
{
    internal bool Cancelled => Error is null;
}

// A single preparation owns its job until the process watcher takes over. UI failure,
// reporting failure and losing the window must all leave the next launch possible.
internal sealed class GameLaunchFlow(LaunchPreparation preparation, ModuleLifetime lifetime,
    LauncherJob job, LaunchStages stages)
{
    internal LaunchStep Destination { get; private set; } = LaunchStep.Ready;

    internal void PublishStep(LaunchStep step, Func<bool> needsCompile, Func<bool> current,
        Action clearHint, Action refreshHint, Action availability, Action<string> sticky,
        Action<string, string> notice, CancellationToken token)
    {
        bool Active() => !token.IsCancellationRequested && current();
        void Show(string name, Action action)
        {
            if (Active()) lifetime.TryRun(name, action);
        }

        if (!Active()) return;
        if (step is LaunchStep.OpenFullSettings or LaunchStep.AskAi or LaunchStep.ExtrasCancelled)
        {
            Show("launch.clear", clearHint);
            if (step == LaunchStep.ExtrasCancelled) Show("launch.availability", availability);
            else if (Active()) Destination = step;
            return;
        }
        if (step is not (LaunchStep.Deployed or LaunchStep.Compiled)) return;
        bool deployed = step == LaunchStep.Deployed;
        if (!deployed) Show("launch.refresh-hint", refreshHint);
        Show("launch.availability", availability);
        string key = "launchCompileCompleteLaunchHint";
        if (deployed && (!Active() || !lifetime.TryRun("launch.next-step", () =>
            key = needsCompile() ? "launchDeployCompleteCompileHint" : "launchDeployCompleteLaunchHint"))) return;
        Show("launch.sticky", () => sticky(key));
        Show("launch.notice", () => notice(deployed ? "launchDeployNow" : "launchCompileShaders", key));
    }

    internal void CheckPlan(Func<bool> current, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!current()) throw new OperationCanceledException(token);
    }

    internal async Task<bool> CheckPreflightAsync(LaunchPreflightFailure? problem,
        Action<string, string?, string> report, Action<string> hint, Func<string, string, Task> present,
        CancellationToken token)
    {
        stages.EnsureCurrent(token);
        if (problem is null) return true;
        if (problem.Hint is { } key)
        {
            lifetime.TryRun("launch.directory-report", () =>
                report("launch-game-dir", problem.Message, problem.Operation));
            stages.EnsureCurrent(token);
            hint(key);
            return false;
        }

        bool cache = problem.CacheError is not null;
        return await RejectPreflightAsync(problem.Message,
            () => report(cache ? "launch-cache" : "launch-archives", problem.CacheError, problem.Operation),
            () => present(cache ? "launchCacheFailedTitle" : "launchGameArchivesTitle", problem.Message), token);
    }

    internal async Task<bool> RejectPreflightAsync(string detail, Action report,
        Func<Task> present, CancellationToken token)
    {
        stages.EnsureCurrent(token);
        lifetime.TryRun("launch.preflight-report", report);
        stages.EnsureCurrent(token);
        job.Finish(LauncherJobState.Failed, null, detail);
        stages.EnsureCurrent(token);
        await lifetime.RunAsync("launch.preflight-error", present);
        return false;
    }

    internal string PlanError(PlanFailure failure, string contractError, string directory,
        Func<string, string> text, Action<string, string?, string?> report)
    {
        if (failure == PlanFailure.SelectionChanged)
            throw new InvalidOperationException(text("recoverySelectionChanged"));
        lifetime.TryRun("launch.plan-report", () =>
        {
            if (failure == PlanFailure.Contract) report("launch-plan", contractError, null);
            else report("launch-executable", null, failure.ToString());
        });
        return failure switch
        {
            PlanFailure.Missing => string.Format(text("launchMissingExeFormat"), directory),
            PlanFailure.XboxTitle => text("launchXboxTitleAsPort"),
            _ => contractError.Length > 0 ? contractError : text("launchNoLaunchContract")
        };
    }

    // Keep the download batch alive through planning and handoff, including all early returns.
    internal async Task RunStagesAsync<TPort, TContract>(Func<Task> refresh, Func<string?> blocked,
        Action<string> hint, Action diagnostics, Func<IDisposable> beginBatch,
        Func<Task<(LaunchStep Step, TPort? Port, TContract? Contract)>> prepare,
        Func<string?> pathError, Func<Task> restore, Func<bool> current,
        Action<LaunchStep, TPort?> present, Func<TPort, TContract?, Task> launch, CancellationToken token)
        where TPort : class where TContract : class
    {
        stages.EnsureCurrent(token);
        await refresh();
        stages.EnsureCurrent(token);
        var reason = blocked();
        stages.EnsureCurrent(token);
        if (reason != null)
        {
            job.Finish(LauncherJobState.Failed, null, reason);
            if (!token.IsCancellationRequested && current()) lifetime.TryRun("launch.blocked", () => hint(reason));
            return;
        }
        lifetime.TryRun("launch.diagnostics", diagnostics);
        stages.EnsureCurrent(token);
        var batch = beginBatch();
        try
        {
            stages.EnsureCurrent(token);
            var (step, port, contract) = await prepare();
            if (!await CompletePreparationAsync(step, port, pathError(), restore, current, token)) return;
            stages.EnsureCurrent(token);
            if (step != LaunchStep.Ready)
            {
                present(step, port);
                return;
            }
            stages.FailureStage = "launch-plan";
            await launch(port ?? throw new InvalidOperationException("Missing prepared port"), contract);
        }
        finally { lifetime.Cleanup("launch.cache-release", batch.Dispose); }
    }

    internal async Task<bool> CompletePreparationAsync(LaunchStep step, object? installed, string? pathError,
        Func<Task> restore, Func<bool> current, CancellationToken token)
    {
        if (token.IsCancellationRequested || !current())
        {
            job.Finish(LauncherJobState.Cancelled);
            return false;
        }
        switch (step)
        {
            case LaunchStep.Ready: return true;
            case LaunchStep.Aborted: return false;
            case LaunchStep.PathFailed:
                job.Finish(LauncherJobState.Failed, null, pathError);
                return false;
            case LaunchStep.OpenFullSettings:
            case LaunchStep.AskAi:
            case LaunchStep.ExtrasCancelled:
                job.Finish(LauncherJobState.Cancelled);
                break;
            case LaunchStep.Deployed:
            case LaunchStep.Compiled:
                job.Finish(LauncherJobState.Done, step == LaunchStep.Deployed ? installed : null);
                if (job.State != LauncherJobState.Done || token.IsCancellationRequested || !current()) return false;
                await restore();
                break;
            default: throw new ArgumentOutOfRangeException(nameof(step));
        }
        return !token.IsCancellationRequested && current();
    }

    internal async Task RunAttemptAsync(Func<CancellationToken, Task> launch, Action<LaunchInterruption> report,
        Action ensureWatcher, Func<bool> current, Func<string, Task> failure, Func<Task> dismiss,
        Action<string> hint, Func<Task> finish)
    {
        try
        {
            if (await RunAsync(launch, report, ensureWatcher) is not { } stop || !current()) return;
            if (stop.Error is { } error)
                await lifetime.RunAsync("launch.failure-dialog", () => failure(error.Message));
            else
            {
                await lifetime.RunAsync("launch.dismiss", dismiss);
                if (current())
                    lifetime.TryRun("launch.cancel-hint", () => hint(preparation.ForceStopped
                        ? "launchForceStopped" : "launchCancelled"));
            }
        }
        finally { await lifetime.CompleteAsync("launch.finish", finish); }
    }

    internal async Task<LaunchInterruption?> RunAsync(Func<CancellationToken, Task> launch,
        Action<LaunchInterruption> report, Action ensureWatcher)
    {
        if (preparation.Active)
        {
            job.Finish(LauncherJobState.Cancelled);
            return new LaunchInterruption(stages.FailureStage, null);
        }
        var token = preparation.Begin(lifetime.Token, job);
        try
        {
            token.ThrowIfCancellationRequested();
            await launch(token);
            return null;
        }
        catch (OperationCanceledException error) when (error is LaunchSupersededException || token.IsCancellationRequested || stages.FailureStage != "deploy-install")
        {
            job.Finish(LauncherJobState.Cancelled);
            return new LaunchInterruption(stages.FailureStage, null);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException
            or ArgumentException or HttpRequestException or InvalidDataException or Win32Exception or COMException
            or OperationCanceledException)
        {
            var failure = error is OperationCanceledException
                ? new LaunchInterruption("deploy-download", error, "Timeout")
                : new LaunchInterruption(stages.FailureStage, error);
            if (job.State != LauncherJobState.Done)
                lifetime.TryRun("launch.failure-report", () => report(failure));
            job.Finish(LauncherJobState.Failed, null, error.Message);
            return failure;
        }
        finally
        {
            // An already started game still needs a watcher during shutdown.
            preparation.Finish(() => lifetime.Cleanup("launch.watch", ensureWatcher));
            if (job.IsRunning)
                job.Finish(token.IsCancellationRequested ? LauncherJobState.Cancelled : LauncherJobState.Failed);
        }
    }
}
