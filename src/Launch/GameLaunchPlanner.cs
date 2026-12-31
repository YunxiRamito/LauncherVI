using LauncherVI.Engine;
using LauncherVI.Shared;

namespace LauncherVI;

internal enum PlanFailure { SelectionChanged, Contract, Missing, XboxTitle }

internal sealed record PreparedLaunch(LaunchPlan Plan, LauncherSettings Settings,
    bool NerrNative, bool LarpFamily, GpuAdapter? Gpu)
{
    internal bool EngineHook { get; init; }

    internal void SyncMenu(LauncherJob job, string repo, LaunchPlan plan, LaunchTrial? trial, PortLaunchProfile? portProfile)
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
            : "环境：" + string.Join("; ", plan.Env.Select(pair => pair.Key + "=" + pair.Value)));
        foreach (string note in plan.Notes)
            job.Log($"说明：{note}");
        job.Log($"工作目录：{plan.Workdir}");
    }
}

internal static class GameLaunchPlanner
{
    // Same contract, adapter fallback and profile routing as Prepare, without sidecars,
    // GPU probing, parameter commits, or launching a process. Run the probe off the UI thread.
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
            if (trial is null && !access.TryCommit(draft =>
                {
                    if (!ReferenceEquals(settings, access.Current)) return false;
                    LauncherLaunch.ReconcileParams(adapter, draft.EffectiveParamsFor(repo));
                    return true;
                }, (live, _) => LauncherLaunch.ReconcileParams(adapter, live.EffectiveParamsFor(repo))))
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
            plan = LauncherLarpLaunch.ApplyRdna4Workaround(plan, repo, settings.Launch.Rdna4DisableUpscalerRepos);
        }
        return new(plan, planSettings, nerrNative, isLarpFamily, larpGpu) { EngineHook = engineHook };
    }
}
