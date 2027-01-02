using System.Diagnostics;
using System.Net.Http;
using LauncherVI.Engine;
using LauncherVI.Shared;

namespace LauncherVI;

internal sealed record GameRunRequest(LaunchSessions.Attempt Attempt, LauncherJob Job, string Repo,
    string Version, string PortDirectory, LaunchPlan Plan, LarpSafeMode.Choice Mode, bool NerrNative,
    LauncherLarpLaunch.Output? LarpOutput, LaunchParamsSettings Parameters, bool ShowConsole);

internal sealed record GameRunView(Action SafeMode, Action<string> Progress, Action RefreshStop,
    Func<Task> Dismiss, Action Minimize, Func<int?, bool> PresentAudio);

internal sealed record GameRunReporting(Func<bool> Consented, Func<ScoutCaptureFeedback, Task> Feedback,
    Func<Action, bool> Dispatch, Func<PersonalMetrics, Task> Metrics, Func<StarScoutReportHost> StartScout)
{
    internal StarScoutReportHost? Pair(bool backup)
    {
        if (!Consented()) return null;
        var scout = StartScout();
        scout.WaitForBackup = backup;
        return scout;
    }

    internal static PersonalMetrics ConvertSample(BenchmarkTelemetryPayload sample)
    {
        // ETW presentation with frame generation can back-calculate an underlying frame rate.
        // Only show the observed output in that case, never the inferred native value.
        bool native = sample.CaptureStatus == "ok" && !sample.PresentedAvgFps.HasValue;
        static string? Known(string? value) => PersonalRunHistory.ValidLabel(value)
            && value is not ("unknown" or "none") && !value!.Contains('/') ? value : null;
        return new PersonalMetrics(native ? sample.AvgFps : null, sample.PresentedAvgFps,
            native ? sample.Low1Fps : null, sample.PeakVramGb, sample.PeakRamGb, sample.StutterPct,
            native ? sample.EarlyAvgFps : null, native ? sample.LateAvgFps : null,
            Known(sample.Resolution), Known(sample.Upscaler), Known(sample.FrameGenType), sample.SamplingDurationSec);
    }
}

internal sealed record LaunchSaveView(Action<string?> Report, Func<SaveOperationResult?, string> Describe,
    Func<string, Func<bool>, Task<bool>> Ask, Func<string, Task> Fail, Func<Task> Resume, Action Starting, PrepareCloudSave PrepareCloud);

internal sealed record LaunchPlanView(Func<string, string> Text, Action<string, string?, string?> Report,
    Func<string, Task> Fail, LarpSafeMode.Prompt Choose,
    Func<LaunchPlan, LarpSafeMode.Choice, CancellationToken, Task<LaunchPlan?>> Preflight,
    Func<LaunchPlan, GpuAdapter?, CancellationToken, Task> PrepareHeap,
    Func<PortLaunchProfile?, string, string> Conflict, Action Cancelled);

internal sealed class GameRunCoordinator(ModuleLifetime lifetime, LaunchSettingsWrites writes,
    WindowSettings access, LaunchPreparation preparation)
{
    private LaunchSessions.Attempt? _attempt;
    private GameRunSampling? _sampling;

    internal void EnsureWatcher(Func<LaunchSessions.Attempt, Task> fallback) =>
        _ = lifetime.CompleteAsync("game.interrupted", () =>
            GameRunSampling.EnsureWatcherAsync(lifetime, _attempt, fallback, _sampling));

    internal async Task LaunchAsync(GameLaunchFlow flow, LaunchStages stages, LauncherJob job,
        LaunchRequest request, InstalledPort installed, LauncherAdapter? adapter, RepositoryVersion? contract,
        RepositoryCatalog? catalog, Func<bool> current, LaunchPlanView viewPlan, LaunchRecovery recovery,
        LaunchSaveView save, LaunchMemory memory, Func<LaunchPlan, string, Task<LaunchSessions.Attempt>> begin,
        Func<LaunchSessions.Attempt, (GameRunView View, GameRunReporting Reporting)> bind,
        Func<GameRunRequest, GpuAdapter?, GameRunSampling, FallbackFpsCollector, bool, Task<KnownGoodRun?>?, CloudBackupSession?, StarScoutReportHost?, Task> watch,
        Func<string> missingWindow, CancellationToken token, MultiplayerLaunch? multiplayer = null)
    {
        string repo = request.Repo;
        stages.EnsureCurrent(token);
        // FasterMP P11 exposes an address-only join. Never issue a grant for a client
        // that cannot deliver it to the server, even if a caller bypassed the lobby.
        if (multiplayer is { RequiresTicketTransport: true })
            throw new InvalidOperationException(viewPlan.Text("mpticketUnavailable"));
        var selected = await GameLaunchPlanner.SelectAsync(flow, job, repo, access.Current, installed, adapter,
            contract, catalog?.Find(repo), request.Trial, catalog, access, current, viewPlan.Text, viewPlan.Report,
            viewPlan.Fail, viewPlan.Choose, viewPlan.Preflight, viewPlan.PrepareHeap, viewPlan.Conflict,
            viewPlan.Cancelled, token);
        if (selected == null) return;
        flow.CheckPlan(selected.Current, token);
        if (multiplayer is not null && (selected.Prepared.NerrNative || !multiplayer.MatchesExecutable(selected.Plan.Exe) ||
            !multiplayer.Matches(repo, request.Version, installed)))
            throw new InvalidOperationException(viewPlan.Text("mprecheck"));

        Task<bool> ApplySaveAsync(LauncherSettings live) => LaunchSavePreparation.PrepareAsync(
            live, repo, selected.Plan.Env, selected.Plan.Exe, () => access.PersistSaveSelection(live, false), selected.Current,
            line => job.Log(line), line => job.Log(line, "warn"), save.Report, save.Describe, save.Ask, save.Fail,
            async () =>
            {
                var unchanged = LaunchSavePreparation.TrackSelection(live, repo);
                await save.Resume();
                if (!token.IsCancellationRequested && selected.Current() && unchanged()) save.Starting();
            }, token);
        CloudBackupSession? backup = null;
        async Task<bool> PrepareSavesAsync()
        {
            if (!await selected.Saves.ApplyAsync(ApplySaveAsync) || !selected.Current()) return false;
            token.ThrowIfCancellationRequested();
            var result = await save.PrepareCloud(repo, selected.Plan, request.Operation, selected.Current, token);
            token.ThrowIfCancellationRequested();
            if (!selected.Current()) return false;
            if (result.Stop)
            {
                await save.Fail(viewPlan.Text("savesCloudReplaceFailed"));
                return false;
            }
            backup = result.Backup;
            return true;
        }
        var handoff = await selected.HandoffAsync(stages, job, repo, installed, request.Trial, recovery,
            PrepareSavesAsync,
            () => memory.BeforeGameAsync(viewPlan.Text("launchStarting"), token),
            version => begin(selected.Plan, version), owner => _attempt = owner, token, captureRecovery: multiplayer is null);
        if (handoff is not { } ready) return;
        var run = ready.Run;
        if (stages.ShaderPrecompileSkippedByUser)
            run = run with { Plan = LauncherYukibare.SkipAutomaticPreload(repo, run.Plan) };
        MultiplayerServer? connection = null;
        if (multiplayer != null)
        {
            try { connection = await multiplayer.ResolveAsync(run.Plan.Exe, selected.Current, token); }
            catch (HttpRequestException error)
            {
                throw new InvalidOperationException(viewPlan.Text("mp" + MultiplayerSession.HttpError(error.StatusCode)));
            }
            flow.CheckPlan(selected.Current, token);
            if (connection == null) throw new InvalidOperationException(viewPlan.Text("mprecheck"));
        }
        var (view, reporting) = bind(run.Attempt);
        StarScoutReportHost? paired = null;
        lifetime.TryRun("launch.pair-scout", () => paired = reporting.Pair(backup != null));
        bool started = await StartAsync(run, selected.Current, view, reporting, paired,
            (owner, fps, observation) => watch(run, selected.Prepared.Gpu, owner, fps,
                observation == StartupWindowObservation.ExitedBeforeWindow,
                observation == StartupWindowObservation.Seen ? ready.Capture : null, backup, paired), token, connection, multiplayer);
        if (!started) throw new System.IO.IOException(missingWindow());
    }

    private async Task<bool> StartAsync(GameRunRequest request, Func<bool> current, GameRunView view, GameRunReporting reporting, StarScoutReportHost? paired,
        Func<GameRunSampling, FallbackFpsCollector, StartupWindowObservation, Task> watch,
        CancellationToken token, MultiplayerServer? connection, MultiplayerLaunch? multiplayer)
    {
        var (attempt, job, repo, runVersion, runPortDir, plan, mode, nerrNative, larpOutput, activeParams, showConsole) = request;
        PreparedLaunch.LogPlan(job, plan);
        // 日志模式：输出照样回显到这里，同时多开一个命令行窗口显示同一份内容。
        if (showConsole)
            job.Log("日志模式：命令行窗口已打开，输出会同时显示在那里");
        var benchmarkFpsObserver = new FallbackFpsCollector();
        var darner = DarnerNative.Create(repo, runVersion, plan, ProcessOwnershipProbe.ReadProcessParents);
        // stdout may arrive synchronously before TrackGameRunAsync installs the real gate.
        benchmarkFpsObserver.AttachActivityGate(static () => false);

        var windowObservation = StartupWindowObservation.Unknown;
        var run = new GameRunSampling(attempt, lifetime, owner => watch(owner, benchmarkFpsObserver, windowObservation));
        _sampling = run;
        Process StartProcess()
        {
            var environment = LarpSafeMode.EnvironmentFor(plan, mode);
            if (connection is not null)
            {
                environment = LauncherLarpLaunch.MultiplayerEnvironmentFor(plan.Exe, environment,
                    connection.Address, connection.IsOfficial);
                if (!current() || !MultiplayerLaunch.Fresh(connection)) throw new OperationCanceledException(token);
            }
            return LauncherExe.StartTracked(plan.Exe, plan.Args, plan.Workdir, environment,
                GameOutput.Route(lifetime,
                    ("game.safe", line => { if (larpOutput != null && LarpSafeMode.IsBanner(line)) view.SafeMode(); }),
                    ("game.larp", line => larpOutput?.Observe(line)),
                    ("game.darner", darner is null ? null : darner.ObserveText),
                    ("game.fps", line => { if (reporting.Consented()) benchmarkFpsObserver.ObserveText(line); }),
                    ("game.log", job.LogGameOutput),
                    ("game.progress", view.Progress)), showConsole);
        }
        async Task<Process?> ObserveChildAsync(Process wrapper, CancellationToken cancellation)
        {
            lifetime.TryRun("launch.wrapper-stop", view.RefreshStop);
            if (darner is null) return await GameWindowObserver.ObserveNerrGameAsync(wrapper, runPortDir, cancellation);
            if (plan.Env.GetValueOrDefault("DARNER_LAUNCHER") != "0" ||
                !LauncherDarnerLaunch.NativeOnly(repo, runVersion))
                return await darner.ObserveAsync(wrapper, cancellation);

            // Stay on the launcher's dispatcher for WinEvent delivery and release.
            using var windows = new DarnerPreloadWindow(wrapper);
            bool Cancel(Process target) => ReferenceEquals(target, wrapper) && windows.Cancel(target.Id);
            var game = darner.ObserveAsync(wrapper, cancellation);
            try
            {
                while (!game.IsCompleted)
                {
                    bool active = attempt.OwnsVisible(wrapper) && windows.Poll();
                    if (active != (attempt.PreparationClose is not null))
                    {
                        attempt.PreparationClose = active ? Cancel : null;
                        lifetime.TryRun("launch.darner-stop", view.RefreshStop);
                    }
                    await Task.WhenAny(game, Task.Delay(150));
                }
                return await game;
            }
            finally
            {
                attempt.PreparationClose = null;
                lifetime.TryRun("launch.darner-stop", view.RefreshStop);
            }
        }
        var started = await GameProcessHandoff.StartAsync(attempt, StartProcess,
            nerrNative || darner is not null ? ObserveChildAsync : null,
            game => preparation.ForceStopped || attempt.Abandoned(game),
            token, TimeProvider.System, current, darner);
        if (started is not { } game) return false;
        var (startedProcess, runStartedAt) = game;
        if (nerrNative) job.Log("已识别 Nerr Native 游戏窗口。");
        if (darner?.ParentPid is int wrapperPid)
        {
            if (reporting.Consented()) benchmarkFpsObserver.BindDarnerNative(wrapperPid, darner.Directory);
            job.Log("已接管 Darner Native 游戏进程。");
        }
        bool cnf = CnfStartupObserver.Matches(repo, plan.Exe);
        bool cancelledAudio = false;
        if (cnf)
        {
            // Start foreground sampling only after CNF has finished its one-time conversion.
            lifetime.TryRun("launch.stop-button", view.RefreshStop);
            var result = await ObserveCnfAsync(startedProcess, attempt, view, reporting.Dispatch, token);
            windowObservation = result.Window;
            cancelledAudio = result.Cancelled || token.IsCancellationRequested || attempt.Forced;
        }
        bool launched = !cnf || (windowObservation == StartupWindowObservation.Seen && !cancelledAudio);
        // 采样与退出观察共用同一次启动的版本和结局，准备任务取消不代表游戏已退出。
        Task feedbackClosed = Task.CompletedTask;
        var sampler = LauncherBenchmarkCollector.TrackGameRunAsync(
            startedProcess,
            repo,
            runVersion,
            LauncherLaunch.DescribeArgv(plan.Args),
            launched ? reporting.Consented : static () => false,
            lifetime.Token,
            benchmarkFpsObserver,
            plan.Env,
            activeParams,
            runStartedAt,
            run.Outcome,
            feedback => feedbackClosed = run.DispatchFeedbackAsync(reporting.Dispatch, () => reporting.Feedback(feedback)),
            payload => run.QueueMetricsAsync(reporting.Dispatch, () => reporting.Metrics(GameRunReporting.ConvertSample(payload))),
            reporting.StartScout, paired);
        _ = run.ObserveSamplerAsync(CompleteReportingAsync());
        async Task CompleteReportingAsync()
        {
            await sampler.ConfigureAwait(false);
            await feedbackClosed.WaitAsync(lifetime.Token).ConfigureAwait(false);
        }
        lifetime.TryRun("launch.stop-button", view.RefreshStop);
        if (!launched)
        {
            // The exit watcher still owns crash diagnostics and process cleanup.
            job.Finish(cancelledAudio ? LauncherJobState.Cancelled : LauncherJobState.Failed);
        }
        else
        {
            if (multiplayer != null) _ = lifetime.RunAsync("multiplayer.history", multiplayer.RecordAsync);
            lifetime.TryRun("launch.statistics", () =>
            {
                if (!writes.TryRecordLaunch())
                    LauncherLog.Write("launch", "游戏已启动，本次启动统计未保存。");
            });
            _ = lifetime.RunAsync("launch.telemetry", () =>
                LauncherTelemetryClient.ReportGameLaunchAsync(repo, LauncherBuildInfo.DisplayVersion, lifetime.Token));
            job.SetProgress(100, "started", plan.Exe);
            job.Finish();
        }
        if (!cnf) windowObservation = await GameWindowObserver.ObserveStartupWindowAsync(startedProcess, token);
        token.ThrowIfCancellationRequested();
        if (reporting.Consented()) benchmarkFpsObserver.StartupWindow = windowObservation;
        if (!attempt.OwnsVisible(startedProcess)) return true;
        await run.CompleteStartupAsync(windowObservation == StartupWindowObservation.ExitedBeforeWindow,
            () => launched &&
                !preparation.ForceStopped && !attempt.Abandoned(startedProcess) && LauncherProcess.IsRunningNoPump(startedProcess),
            () => writes.RecordLaunchedDirectory(repo, runPortDir), view.Dismiss, view.Minimize, token);
        return true;
    }

    private async Task<CnfStartupResult> ObserveCnfAsync(Process process, LaunchSessions.Attempt attempt,
        GameRunView view, Func<Action, bool> dispatch, CancellationToken token)
    {
        void Reset()
        {
            attempt.PreparationClose = null;
            if (attempt.OwnsVisible(process))
                lifetime.TryRun("launch.audio-reset", () => { view.PresentAudio(null); view.RefreshStop(); });
        }

        async Task<bool> PresentAsync(int? percent, Func<Process, bool>? cancel)
        {
            var ack = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!dispatch(() =>
            {
                if (ack.Task.IsCompleted || token.IsCancellationRequested || !attempt.OwnsVisible(process))
                {
                    ack.TrySetResult(false);
                    return;
                }
                bool visible = false;
                bool ok = lifetime.TryRun("launch.audio", () =>
                {
                    visible = view.PresentAudio(percent);
                    var next = visible ? cancel : null;
                    if (attempt.PreparationClose == next) return;
                    attempt.PreparationClose = next;
                    view.RefreshStop();
                });
                ack.TrySetResult(ok && visible);
            })) return false;
            // A queue can accept work and then stop pumping during shutdown.
            try { return await ack.Task.WaitAsync(TimeSpan.FromSeconds(1), token).ConfigureAwait(false); }
            catch (TimeoutException)
            {
                ack.TrySetResult(false);
                dispatch(Reset);
                return false;
            }
        }

        try { return await CnfStartupObserver.ObserveAsync(process, PresentAsync, token); }
        finally { Reset(); }
    }
}
