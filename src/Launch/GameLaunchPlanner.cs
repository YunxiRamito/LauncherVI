using LauncherVI.Engine;
using LauncherVI.Shared;

namespace LauncherVI;

internal sealed record PreparedLaunch(LaunchPlan Plan, LauncherSettings Settings,
    bool NerrNative, bool LarpFamily, GpuAdapter? Gpu)
{
    internal bool EngineHook { get; init; }

    internal readonly record struct Review(LaunchPlan? Plan, LarpSafeMode.Choice Mode, string? Conflict);

    internal async Task<Review> ReviewAsync(LauncherJob job, string repo, PortLaunchProfile? profile,
        LaunchTrial? trial, LarpSafeMode.Prompt choose,
        Func<LaunchPlan, LarpSafeMode.Choice, CancellationToken, Task<LaunchPlan?>> preflight,
        Func<LaunchPlan, GpuAdapter?, CancellationToken, Task> prepareHeap, Func<bool> current, Action check, CancellationToken token)
    {
        check();
        var mode = LarpFamily ? await LarpSafeMode.ChooseAsync(Plan, current, choose, token) : LarpSafeMode.Choice.Automatic;
        check();
        if (mode == LarpSafeMode.Choice.Cancel) return default;
        var plan = await preflight(Plan, mode, token);
        check();
        if (plan is null) return default;
        if (trial?.Conflict(profile, Settings.EffectiveParamsFor(repo), plan) is { } conflict)
            return new(null, mode, conflict);
        if (LarpFamily || LauncherNvidiaProfile.IsCandidatePort(repo, plan.Exe))
            await prepareHeap(plan, Gpu, token);
        check();
        SyncMenu(job, repo, plan, trial, profile);
        return new(plan, mode, null);
    }

    private void SyncMenu(LauncherJob job, string repo, LaunchPlan plan, LaunchTrial? trial, PortLaunchProfile? portProfile)
    {
        var activeParams = Settings.EffectiveParamsFor(repo);
        if (ReferenceEquals(plan, Plan) && trial is null && !NerrNative && !EngineHook && portProfile is null && activeParams.OverrideGameSettings)
        {
            var menuSynced = LauncherLaunch.SyncRuntimeMenuSettings(plan, activeParams, LauncherPaths.DataDir);
            if (menuSynced.Count > 0)
                job.Log($"已同步 F1 菜单配置文件（防止旧保存覆盖启动参数）：{string.Join("；", menuSynced)}");
        }

    }

    internal Task<KnownGoodRun?>? CaptureAsync(LaunchRecovery recovery, LaunchPlan plan, LaunchTrial? trial,
        LarpSafeMode.Choice mode, InstalledPort installed, PortLaunchProfile? profile) =>
        trial is null && ReferenceEquals(plan, Plan) && mode != LarpSafeMode.Choice.Safe
            && (!LarpFamily || !LarpSafeMode.ExplicitlySafe(plan))
            ? recovery.CaptureAsync(Settings, installed, profile) : null;

    internal static void LogPlan(LauncherJob job, LaunchPlan plan)
    {
        job.Log($"启动：{plan.Exe}");
        job.Log($"参数：{LauncherLaunch.DescribeArgv(plan.Args)}");
        job.Log(plan.Env.Count == 0
            ? "环境：继承启动器进程"
            : "环境：" + string.Join("; ", plan.Env.Select(pair => pair.Key + "=" +
                (pair.Key.Equals("SIXM_LAUNCH_JOIN", StringComparison.OrdinalIgnoreCase) ? "[server]" : pair.Value))));
        foreach (string note in plan.Notes)
            job.Log($"说明：{note}");
        job.Log($"工作目录：{plan.Workdir}");
    }
}

internal sealed record LaunchPlanSelection(PreparedLaunch Prepared, PortLaunchProfile? Profile,
    LaunchPlan Plan, LarpSafeMode.Choice Mode, LaunchTarget Target, LaunchSaveSession Saves)
{
    internal bool Current() => Saves.Current();
    internal async Task<(GameRunRequest Run, Task<KnownGoodRun?>? Capture)?> HandoffAsync(
        LaunchStages stages, LauncherJob job, string repo, InstalledPort installed, LaunchTrial? trial,
        LaunchRecovery recovery, Func<Task<bool>> save, Func<Task> memory,
        Func<string, Task<LaunchSessions.Attempt>> begin, Action<LaunchSessions.Attempt> register,
        CancellationToken token, bool captureRecovery = true)
    {
        var parameters = Prepared.Settings.EffectiveParamsFor(repo);
        var output = Prepared.LarpFamily ? new LauncherLarpLaunch.Output() : null;
        Task<KnownGoodRun?>? capture = null;
        LaunchSessions.Attempt? attempt = null;
        if (!await stages.HandoffAsync(Current, save, memory,
            () => capture = captureRecovery ? Prepared.CaptureAsync(recovery, Plan, trial, Mode, installed, Profile) : null,
            async () =>
            {
                attempt = await begin(Target.Version);
                register(attempt);
                if (Profile is not null) attempt.Settings.TrackProfileKeys(GameSettingPins.RuntimeKeys(Profile));
                return attempt.IsVisible;
            }, token)) return null;

        return (new GameRunRequest(attempt!, job, repo, Target.Version, Target.Directory, Plan,
            Mode, Prepared.NerrNative, output, parameters, Prepared.Settings.Ui.LogMode), capture);
    }
}

internal static class GameLaunchPlanner
{
    // Same contract, adapter fallback and profile routing as Prepare, without sidecars,
    // GPU probing, parameter commits, or launching a process. Run the probe off the UI thread.
    internal static Func<string?> CompletedSaveRoute(LaunchPlan completed)
    {
        var environment = new Dictionary<string, string>(completed.Env, StringComparer.OrdinalIgnoreCase);
        return () => LauncherSaves.ResolveRuntimeSavesDir(environment, LauncherPaths.DataDir);
    }

    internal static Func<string?> PreviewSaveRoute(LauncherSettings settings, InstalledPort installed,
        LauncherAdapter? adapter, RepositoryVersion? contract, RepositoryCatalog? catalog)
    {
        int profile = settings.Saves.Profile;
        var snapshot = settings.WithIsolatedParameters(installed.Repo);
        return () =>
        {
            var plan = LauncherLaunch.PlanFor(contract, snapshot, installed, adapter, catalog, applySidecars: false, out _);
            if (plan is null) return null;
            plan = LauncherLarpLaunch.Prepare(plan, null, LauncherLaunch.GameExePath(snapshot), LauncherPaths.DataDir);
            return LaunchSavePreparation.Route(profile, plan.Env, plan.Exe);
        };
    }

    internal static async Task<LaunchPlanSelection?> SelectAsync(GameLaunchFlow flow, LauncherJob job, string repo,
        LauncherSettings settings, InstalledPort installed, LauncherAdapter? adapter, RepositoryVersion? version,
        RepositoryRecord? record, LaunchTrial? trial, RepositoryCatalog? catalog, WindowSettings access,
        Func<bool> current, Func<string, string> text, Action<string, string?, string?> report,
        Func<string, Task> fail, LarpSafeMode.Prompt choose,
        Func<LaunchPlan, LarpSafeMode.Choice, CancellationToken, Task<LaunchPlan?>> preflight,
        Func<LaunchPlan, GpuAdapter?, CancellationToken, Task> prepareHeap,
        Func<PortLaunchProfile?, string, string> conflictReason, Action cancelled, CancellationToken token)
    {
        var target = LaunchTarget.From(installed);
        bool Current() => current() && ReferenceEquals(settings, access.Current) && target.Matches(installed)
            && target.Matches(settings.FindInstalled(repo));
        void Check() => flow.CheckPlan(Current, token);
        Check();
        var profile = LauncherPortProfiles.ResolveForRepo(repo, version, record, installed.PortDir);
        var prepared = Prepare(job, repo, settings, installed, adapter, version, profile, trial,
            catalog, access, out var failure, out var error);
        Check();
        if (prepared is null)
        {
            await fail(flow.PlanError(failure, error, installed.PortDir, text, report));
            return null;
        }
        var review = await prepared.ReviewAsync(job, repo, profile, trial, choose, preflight, prepareHeap, Current, Check, token);
        Check();
        if (review.Conflict is { } conflict)
        {
            string reason = conflictReason(profile, conflict);
            job.Finish(LauncherJobState.Cancelled, null, reason);
            await fail(reason);
            return null;
        }
        if (review.Plan is { } plan) return new(prepared, profile, plan, review.Mode, target, new LaunchSaveSession(settings, repo, Current));
        job.Finish(LauncherJobState.Cancelled);
        cancelled();
        return null;
    }

    internal static bool SaveCorrections(WindowSettings access, LauncherSettings settings, LauncherAdapter adapter, string repo) =>
        access.TryCommit(draft =>
        {
            if (!ReferenceEquals(settings, access.Current)) return false;
            LauncherLaunch.ReconcileParams(adapter, draft.EffectiveParamsFor(repo));
            return true;
        }, (live, _) => LauncherLaunch.ReconcileParams(adapter, live.EffectiveParamsFor(repo)));

    internal static PreparedLaunch? Prepare(LauncherJob job, string repo, LauncherSettings settings,
        InstalledPort installed, LauncherAdapter? adapter, RepositoryVersion? contractVersion,
        PortLaunchProfile? portProfile, LaunchTrial? trial, RepositoryCatalog? catalog, WindowSettings access,
        out PlanFailure failure, out string contractError)
    {
        failure = PlanFailure.SelectionChanged;
        contractError = string.Empty;
        var planSettings = trial is null ? settings.WithIsolatedParameters(repo) : trial.Matches(installed)
            ? trial.Project(settings, portProfile) : null;
        if (planSettings is null) return null;
        var activeParams = planSettings.EffectiveParamsFor(repo);
        var corrected = adapter is null
            ? []
            : LauncherLaunch.ReconcileParams(adapter, activeParams);
        if (corrected.Count > 0 && adapter is not null)
        {
            job.Log($"参数已按 {adapter.Repo} 的取值修正：{string.Join("；", corrected)}", "warn");
            if (trial is null && !SaveCorrections(access, settings, adapter, repo))
                job.Log("无法保存参数修正，本次启动仍使用修正值", "warn");
        }

        var plan = LauncherLaunch.PlanFor(contractVersion, planSettings, installed, adapter,
            catalog, trial is null, out contractError);
        if (plan is null)
        {
            failure = PlanFailure.Contract;
            return null;
        }
        if (plan.Exe.Length == 0 || !File.Exists(plan.Exe))
        {
            failure = PlanFailure.Missing;
            return null;
        }
        if (LauncherExe.IsXboxTitle(plan.Exe))
        {
            failure = PlanFailure.XboxTitle;
            return null;
        }
        bool nerrNative = LauncherPortRegistry.IsNerrNative(repo, installed.Version);
        bool engineHook = LauncherEngineHook.IsContract(contractVersion) || LauncherPortRegistry.IsEngineHook(repo);
        bool isLarpFamily = !nerrNative && !engineHook && (LauncherLarpLaunch.IsPackage(plan.Exe) || LauncherPortRegistry.IsLarpFamily(repo));
        var larpGpu = isLarpFamily ? LauncherLarpLaunch.SelectGpu(LauncherGpuInventory.Detect()) : null;
        if (!nerrNative && !engineHook)
        {
            plan = LauncherLarpLaunch.Prepare(plan, larpGpu, LauncherLaunch.GameExePath(planSettings), LauncherPaths.DataDir);
            plan = LauncherLarpLaunch.ApplyRdna4Workaround(plan, repo, planSettings.Launch.Rdna4DisableUpscalerRepos, portProfile);
        }
        return new(plan, planSettings, nerrNative, isLarpFamily, larpGpu) { EngineHook = engineHook };
    }
}
