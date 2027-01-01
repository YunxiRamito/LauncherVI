using LauncherVI.Engine;
using LauncherVI.Shared;

namespace LauncherVI;

internal readonly record struct NvidiaProfileCrashFix(
        string Repo,
        string Exe,
        string Workdir,
        NvidiaProfileProtocol Protocol,
        int TargetMiB);

internal readonly record struct Rdna4UpscalerCrashFix(
        string Repo,
        PortLaunchProfile? Profile);

internal sealed record GameCrashPresentation(string Reason, int Code, string Report, NvidiaProfileCrashFix? Nvidia,
    Rdna4UpscalerCrashFix? Rdna4, string? Version, double? Seconds, DateTimeOffset? Ended, Ai.AiDialogEvidence? Evidence);

internal sealed class GameExitCoordinator(OperationReports reports, ModuleLifetime lifetime, GameSettingsSession.DeferredExit deferredExit,
    Func<bool> available, Func<LauncherSettings> settings, Func<string?, LauncherAdapter?> adapterFor,
    Action<string, string> recordDirectory, Func<string, string> text, Action<LaunchSessions.Attempt, int?, double?> release,
    Action cleanup, Action<string?> hintChanged, Action restore, Func<string, string, Func<bool>, Task> showError,
    Func<GameCrashPresentation, Func<bool>, Task> showCrash)
{
    internal async Task WatchAsync(LaunchSessions.Attempt attempt, LaunchPlan? plan, string repo,
        LauncherLarpLaunch.Output? larpOutput, GpuAdapter? larpGpu, bool retried,
        GameRunSampling? sampling,
        FallbackFpsCollector? benchmarkFpsObserver, bool exitedBeforeWindow, string? runVersion,
        RepositoryVersion? runContract, string? runPortDir,
        Task<KnownGoodRun?>? recoveryCapture, Func<GameExitResult, string?, Task> record,
        Func<GameExitRetry, string?, Task<bool>>? restart, GameExitActions actions)
    {
        void PublishSample(int? exitCode, bool forced, string? summary)
        {
            if (sampling is null) return;
            if (summary is null && exitCode is int failure && failure != 0 && !forced)
                lifetime.TryRun("game.sample-summary", () => summary = LaunchCrashDiagnostics.BuildTelemetryCrashSummary(
                    failure, larpOutput?.Failures ?? LauncherLarpLaunch.Failure.None, larpOutput?.LastPipelineHash,
                    null, null, null, benchmarkFpsObserver?.DetectedErrorSummary));
            sampling.Publish(exitCode, forced, summary);
        }

        bool custom = repo == LauncherLocalRepository.Id;
        using var flow = new GameExitFlow(attempt, lifetime, deferredExit,
            available, PublishSample, retried, sampling?.PreparationCompleted ?? true);
        using var completion = new GameExitCompletion(deferredExit, lifetime, actions, () => flow.CanPresent, restore);
        var observed = await flow.ObserveAsync(plan?.Exe, custom, exitedBeforeWindow, () => benchmarkFpsObserver?.EnteredWorld,
            run =>
            {
                runVersion = flow.ResolveVersion(runVersion, () => settings().FindInstalled(repo)?.Version);
                return record(run, runVersion);
            },
            run => LaunchRecovery.CompleteAsync(recoveryCapture, run.Evidence.Code, run.Evidence.Seconds,
                run.Forced, attempt.Settings.SafeMode),
            release, plan == null ? null : completion);
        if (observed is not { } result) return;
        var outcome = result.Evidence;
        int code = outcome.Code;

        // Recovery launches skip the normal window wait. Keep the original build even on deferred quit.
        if (result.PreparationCompleted && !result.Forced && code == 0 && runPortDir != null && !exitedBeforeWindow)
            lifetime.Cleanup("game.directory", () => recordDirectory(repo, runPortDir));

        if (!flow.CanPresent) return;
        if (!result.Crashed)
        {
            await flow.PresentAsync(() => hintChanged(result.Forced ? text("launchForceStopped") : null),
                restore, exitedBeforeWindow || plan == null,
                () => completion.CompleteAsync(Task.WhenAll(flow.Background, sampling?.SamplerFinished ?? Task.CompletedTask)),
                completion.WantsExit);
            return;
        }

        var nativeExit = LaunchCrashDiagnostics.NativeFault(outcome);
        bool startupReported = false;
        void ReportStartupExit(string? detail)
        {
            if (startupReported || !result.StartupFailure || !flow.CanPresent) return;
            startupReported = true;
            lifetime.TryRun("game.failure-report", () => reports.ReportLaunchFailure(
                "launch-early-exit", custom ? null : detail, exitCode: code, repo: repo,
                operation: custom ? "Custom" : exitedBeforeWindow ? "BeforeWindow" : "EarlyExit",
                elapsedSeconds: outcome.Seconds, nativeExit: nativeExit, runVersion: runVersion));
        }

        if (restart is not null && result.CanRetry && plan is not null)
        {
            GameExitRetry? retry = null;
            await lifetime.RunAsync("game.retry-plan", async () =>
            {
                bool seriesEnabled = repo.Length > 0 && settings().Launch.AutoRetrySeriesS;
                var adapter = larpOutput is null ? adapterFor(repo) : null;
                retry = await Task.Run(() => GameExitRetry.Select(result, plan, larpOutput, larpGpu,
                    seriesEnabled, adapter), lifetime.Token);
            });
            if (retry is not null && await flow.TryRestartAsync(() =>
                restart(retry, runVersion))) return;
        }

        if (!flow.CanPresent) return;
        await flow.PresentAsync(() => hintChanged(null), restore, exitedBeforeWindow, null);
        if (!flow.CanPresent) return;
        GameCrashAnalysis? analysis = null;
        Rdna4UpscalerCrashFix? rdna4Fix = null;
        if (result.StartupFailure && plan is not null && LauncherLarpLaunch.IsRdna4Target(repo, plan.Exe)
            && !LauncherPortRegistry.IsNerrNative(repo, runVersion ?? runContract?.Name)
            && !LauncherEngineHook.IsContract(runContract) && !LauncherPortRegistry.IsEngineHook(repo))
            lifetime.TryRun("game.upscaler-fix", () => rdna4Fix = new(repo,
                LauncherPortProfiles.ResolveForRepo(repo, runContract, portDir: runPortDir)));
        if (plan is not null)
            await lifetime.RunAsync("game.crash-analysis", async () =>
                analysis = await GameCrashAnalysis.CollectAsync(outcome, plan, repo, result.StartupFailure, larpOutput,
                    larpGpu, runContract, runPortDir, rdna4Fix is { } fix ? GameSettingPins.Rdna4UpscalerKey(fix.Profile) : null,
                    benchmarkFpsObserver?.DetectedErrorSummary, text,
                    flow.PublishSample, ReportStartupExit, lifetime.Token));
        if (!flow.CanPresent) return;
        if (analysis is null || plan is null)
        {
            flow.PublishSample();
            ReportStartupExit(benchmarkFpsObserver?.DetectedErrorSummary);
            string summary = $"0x{code:X8}";
            string report = LaunchCrashDiagnostics.BuildCrashDiagnosticReport(settings(), repo, code, summary, null);
            await showError(summary, report, () => flow.CanPresent);
            return;
        }

        lifetime.TryRun("game.crash-cleanup", cleanup);
        var (reason, detail, offerUpscalerFix, dialogEvidence) = analysis;
        if (!offerUpscalerFix) rdna4Fix = null;
        string diagnosticReport = LaunchCrashDiagnostics.BuildCrashDiagnosticReport(
            settings(), repo, code, detail, custom ? null : plan);
        NvidiaProfileCrashFix? nvFix = null;
        if (LauncherNvidiaProfile.IsDeviceRemovedCrash(code, larpOutput?.Failures ?? LauncherLarpLaunch.Failure.None, detail)
            && LauncherNvidiaProfile.IsCandidatePort(repo, plan.Exe))
        {
            await lifetime.RunAsync("game.nvidia-probe", async () =>
            {
                var probe = await LauncherNvidiaProfile.ProbeAsync(repo, plan.Exe, plan.Workdir, adapters: null, lifetime.Token);
                if (probe.Status == NvidiaProfileStatus.NeedsApply)
                    nvFix = new NvidiaProfileCrashFix(repo, plan.Exe, plan.Workdir, probe.Protocol, probe.TargetMiB);
            });
        }
        if (!flow.CanPresent) return;
        // Defer Event 1000 lookup until an authorized check matches this exact process exit.
        if (nativeExit is { } identity)
            LauncherVI.Mcp.McpRunEvidence.RememberNative(repo, runVersion, new DateTimeOffset(identity.ExitedUtc), code,
                async token =>
                {
                    var reading = await identity.InspectAsync(token).ConfigureAwait(false);
                    return new LauncherVI.Mcp.McpRunEvidence.NativeReading(reading.Status,
                        reading.Fault?.Module, reading.Fault?.Offset);
                },
                processId: identity.ProcessId);
        if (!await flow.WaitForReportAsync()) return;
        await showCrash(new(reason, code, diagnosticReport, nvFix, rdna4Fix, runVersion, outcome.Seconds,
            outcome.Ended, outcome.Ended is null ? null : dialogEvidence), () => flow.CanPresent);
    }
}
