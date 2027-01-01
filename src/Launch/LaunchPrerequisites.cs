using LauncherVI.Engine;

namespace LauncherVI;

internal sealed class LaunchPrerequisites(LaunchStages stages, WindowSettings access, ShaderPreflight shaders,
    LaunchSettingsWrites writes, Func<string, string, RepositoryVersion?> versionFor)
{
    internal Task RunAsync(GameLaunchFlow flow, LauncherJob job, LaunchRequest request, LauncherAdapter? adapter,
        RepositoryAccess repositories, GamePreflight game, LaunchMemory memory,
        Func<bool> current, Func<string?> blocked, Action<string> hint, Action diagnostics,
        Func<string, string> text, Func<string> permissionContext, Func<LaunchPreflightFailure?, Task<bool>> check,
        Action afterDeploy, Action starting, Func<Action, Task<InstalledPort?>> install, Action deployed,
        Func<InstalledPort, Task<bool>> extras, Func<LauncherSettings, InstalledPort, Task<PrecompileOutcome>> compile,
        Func<string?> pathError, Func<Task> restore, Action<LaunchStep, InstalledPort?> present,
        Func<InstalledPort, RepositoryVersion?, Task> launch, CancellationToken token)
    {
        string repo = request.Repo;
        return flow.RunStagesAsync<InstalledPort, RepositoryVersion>(
            () => repositories.Launch.RefreshAsync(repositories.Catalog, job, token, request.InstallAction is null),
            blocked, hint, diagnostics, DownloadPackageCache.BeginBatch,
            () => PrepareAsync(job, repo, request.Version, adapter, PathReadyAsync, install, deployed,
                async item => await check(await CheckCacheAsync(job, repo, item, text, permissionContext, token)),
                extras, () => memory.CheckBeforeCompileAsync(token), compile, token),
            pathError, restore, current, present, launch, token);

        async Task<bool> PathReadyAsync(bool installed, string version)
        {
            if (installed) afterDeploy();
            var result = await CheckGameAsync(game, job, repo, version, adapter, current, token);
            bool ready = await check(result);
            stages.EnsureCurrent(token);
            if (installed && ready) starting();
            return ready;
        }
    }

    private Task<LaunchPreflightFailure?> CheckGameAsync(GamePreflight game, LauncherJob job,
        string repo, string version, LauncherAdapter? adapter, Func<bool> current, CancellationToken token)
    {
        stages.EnsureCurrent(token);
        if (version.Length == 0) version = access.Current.FindInstalled(repo)?.Version ?? "";
        var contract = version.Length == 0 ? null : versionFor(repo, version);
        return game.CheckAsync(job, GamePathRequirements.NeedsGamePath(contract, adapter) == true, token, current);
    }

    private async Task<LaunchPreflightFailure?> CheckCacheAsync(LauncherJob job, string repo,
        InstalledPort port, Func<string, string> text, Func<string> permissionContext, CancellationToken token)
    {
        stages.EnsureCurrent(token);
        var probe = await shaders.ProbeAsync(job, access.Current, repo, port, token);
        stages.EnsureCurrent(token);
        return probe is { } issue
            ? LaunchPreflightFailure.Cache(issue.Dir, issue.Step.ToString(),
                issue.Step == LauncherPrecompile.CacheProbeStep.Create, issue.Error, text, permissionContext())
            : null;
    }

    internal bool NeedsCompile(string repo, InstalledPort port, LauncherAdapter? adapter)
    {
        var settings = access.Current;
        var contract = versionFor(repo, port.Version);
        return ShaderPreflight.AutoEnabled(settings, repo, port.Version, contract) &&
            ShaderPreflight.SupportsLaunchPrecompile(contract, adapter, settings, repo, port.Version)
            && !shaders.ShadersReady(settings, repo, port.Version);
    }

    private async Task<(LaunchStep Step, InstalledPort? Port, RepositoryVersion? Contract)> PrepareAsync(
        LauncherJob job, string repo, string requestedVersion, LauncherAdapter? adapter,
        Func<bool, string, Task<bool>> pathReady, Func<Action, Task<InstalledPort?>> install,
        Action deployed, Func<InstalledPort, Task<bool>> cacheReady, Func<InstalledPort, Task<bool>> extrasReady,
        Func<Task> prepareMemory, Func<LauncherSettings, InstalledPort, Task<PrecompileOutcome>> compile,
        CancellationToken token)
    {
        InstalledPort? installed = null;
        bool compiled = false;
        ShaderPreflight.Check check = default;
        PrecompileCommit? target = null;
        void EnsureTarget()
        {
            stages.EnsureCurrent(token);
            if (target?.Current != true) throw new LaunchSupersededException(token);
        }
        InstalledPort Port() => installed ?? throw new InvalidOperationException("Installation not completed");
        var step = await stages.PrepareAsync(
            missing: () => LaunchRequest.Deployment(access.Current.FindInstalled(repo), requestedVersion) != null,
            pathReady: afterDeploy => pathReady(afterDeploy, afterDeploy ? Port().Version : requestedVersion),
            install: async notify => (installed = await install(notify)) != null,
            deployed: deployed,
            cacheReady: () =>
            {
                target = new PrecompileCommit(access, access.Current, Port());
                check = shaders.BeforeExtras(job, access.Current, Port(), adapter, access, writes);
                return cacheReady(Port());
            },
            extrasReady: () =>
            {
                EnsureTarget();
                return extrasReady(Port());
            },
            compile: async () =>
            {
                EnsureTarget();
                // Surface the required-plan error before memory preparation or a cached/unsupported shortcut.
                var contract = versionFor(repo, Port().Version);
                // Extras can refresh the catalogue, or the user can switch the preference
                // while downloads run. Re-evaluate before accepting a previous opt-out.
                if (!ReferenceEquals(check.Contract, contract) ||
                    check.Auto != ShaderPreflight.AutoEnabled(access.Current, repo, Port().Version, contract))
                    check = shaders.BeforeExtras(job, access.Current, Port(), adapter, access, writes);
                bool invalidPlan = access.Current.Precompile.OnLaunch && LauncherVersionContract.RequiredPrecompileError(
                    contract, repo, Port().Version, PrecompileText.FromSettings(access.Current.Ui.Language)) != null;
                if (!invalidPlan && !shaders.AfterExtras(check, job, access.Current, Port(), writes))
                {
                    bool optedOut = !check.Auto
                        && !LauncherVersionContract.RequiresPrecompileContract(contract, repo, Port().Version);
                    return (optedOut ? PrecompileOutcome.SkippedByUser : PrecompileOutcome.Skipped, check.Translated);
                }
                compiled = true;
                if (!invalidPlan) await prepareMemory();
                EnsureTarget();
                return (await compile(access.Current, Port()), check.Translated);
            }, token);
        if (step != LaunchStep.Ready) return (step, installed, null);

        var port = Port();
        var contract = versionFor(repo, port.Version);
        if (stages.ShaderPrecompileSkippedByUser && ShaderWarmup.RequiresContract(contract, port))
            throw new LaunchSupersededException(token);
        step = await stages.ConfirmProfileAsync(compiled, null,
            () => !ReferenceEquals(check.Contract, contract), () => extrasReady(port), token,
            () => ReferenceEquals(contract, versionFor(repo, port.Version)));
        return (step, port, contract);
    }
}
