using LauncherVI.Engine;

namespace LauncherVI;

internal sealed class LaunchExtraChoices(Func<string, Action<Dictionary<string, string>>, bool> editExtras)
{
    private int _extrasTempSkipGeneration = -1;
    internal InterruptedExtras Interrupted { get; private init; } = new();
    private HashSet<string> _extrasTempSkippedInLaunch = new(StringComparer.OrdinalIgnoreCase);
    private HashSet<string> _scannedBuilds = new(StringComparer.OrdinalIgnoreCase);
    private string _scope = "";
    private bool _allowLegacy;

    internal LaunchExtraChoices ForBuild(string version, string buildId, bool allowLegacy) => new(editExtras)
    {
        Interrupted = Interrupted,
        _scope = RepositoryExtras.ChoiceScope(version, buildId),
        _allowLegacy = allowLegacy,
        _extrasTempSkippedInLaunch = _extrasTempSkippedInLaunch,
        _scannedBuilds = _scannedBuilds,
    };

    // Port updates have independent skip lists. Only interrupted prompts cross into a later launch.
    internal LaunchExtraChoices ForPortUpdate() => new(editExtras) { Interrupted = Interrupted };

    internal static InterruptedExtras.Build Identity(InstalledBuild build) =>
        new(build.BuildId, build.InstalledAt, build.Sha256);

    internal static InstalledBuild? CurrentBuild(LaunchTarget target) =>
        LauncherInstalledBuilds.FindCurrent(target.Repo, target.Version, target.Directory, target.Executable);

    internal async Task<InstalledBuild?> ResumeAsync(InstalledPort port, int generation, CancellationToken token)
    {
        var target = LaunchTarget.From(port);
        var prior = Interrupted.Retry(target.Repo, target.Version, target.Directory, target.Executable, generation);
        if (prior is null || port.IsAdopted) return null;
        var live = await Task.Run(() => CurrentBuild(target), token);
        token.ThrowIfCancellationRequested();
        if (!target.Matches(port) || live is null || !Interrupted.Matches(prior, Identity(live))) return null;
        return live;
    }

    internal Task<string> InstallManagedAsync(LauncherPortOperation ports, LauncherSettings settings,
        RepositoryCatalog? catalog, string repo, string build, string extraId, Func<bool> busy,
        Func<bool> active, Func<ManagedExtraPlan?> selected,
        Func<ManagedExtraPlan, Func<bool>, CancellationToken, Task<bool>> confirm, Action quota, CancellationToken token) =>
        ManagedExtraRequest.RunAsync(ports, repo, build, extraId, busy, active, selected,
            () => (settings.EffectivePortsDir, settings.FindInstalled(repo)?.Exe),
            async () =>
            {
                var local = await LauncherRepositoryInstall.FindVerifiedLocalAsync(
                    catalog, settings, repo, build, token);
                return (local?.Directory, local?.FileName);
            }, confirm, ManagedExtraInstaller.InstallAsync,
            plan =>
            {
                if (ExtraState(settings, repo, extraId) != plan.InstalledState)
                    MarkExtraState(repo, extraId, plan.InstalledState);
            }, quota, token);

    internal bool TryScanWorkshop(LauncherSettings settings, InstalledBuild build, bool deploying, bool hasPending)
    {
        if (!deploying)
        {
            if (!hasPending && string.Equals(settings.Stats.LastLaunchedDirectory(build.Repo), build.Directory,
                    StringComparison.OrdinalIgnoreCase)) return false;
            var profile = RepositoryExtras.ChoicesFor(settings.LaunchProfileFor(build.Repo), _scope, _allowLegacy);
            if (profile.GetValueOrDefault(RepositoryExtras.RememberKey) == "1") return false;
        }
        return _scannedBuilds.Add(TempExtraSkipKey(build.Repo, ""));
    }

    private string TempExtraSkipKey(string repo, string id) => $"{repo}\0{_scope}{id}";
    private string StateId(string id) => _scope.Length == 0 ? id : "build." + _scope + id;

    internal string ExtraStateKey(string id) => RepositoryExtras.StateKey(StateId(id));

    internal string ExtraState(LauncherSettings settings, string repo, string id)
    {
        var values = settings.LaunchProfileFor(repo);
        return values.GetValueOrDefault(ExtraStateKey(id))
            ?? values.GetValueOrDefault(RepositoryExtras.StateKey(id)) ?? "";
    }

    internal HashSet<string>? Restore(LauncherSettings settings, string repo,
        IReadOnlyList<PendingRepositoryExtra> pending, string language)
    {
        var profile = RepositoryExtras.ChoicesFor(settings.LaunchProfileFor(repo), _scope, _allowLegacy);
        if (profile.GetValueOrDefault(RepositoryExtras.RememberKey) != "1") return null;
        var selected = RepositoryExtras.ParseIdList(profile.GetValueOrDefault(RepositoryExtras.ChosenKey));
        if (profile.GetValueOrDefault(ModsKey) == "0")
            selected.ExceptWith(pending.Where(i => i.Extra.IsMod).Select(i => i.Extra.Id));
        foreach (var item in pending)
        {
            if (!selected.Contains(item.Extra.Id) || item.Workshop?.Pack is not { } pack) continue;
            var ids = RepositoryExtras.ParseIdList(profile.GetValueOrDefault("pack." + item.Extra.Id));
            if (ids.Count > 0)
            {
                try
                {
                    var plan = WorkshopPackPlanner.Plan(pack, null, ids.ToArray(), [], language);
                    if (ids.SetEquals(plan.Downloads.Select(component => component.Id)))
                    {
                        item.PackComponents = ids.ToArray();
                        continue;
                    }
                }
                catch (InvalidOperationException) { }
            }
            selected.Remove(item.Extra.Id);
        }
        return selected;
    }

    internal bool SetRemoveOld(string repo, bool enabled) => editExtras(repo, profile =>
    {
        if (enabled) profile[RepositoryExtras.RemoveOldKey] = "1";
        else
        {
            profile.Remove(RepositoryExtras.RemoveOldKey);
            profile.Remove(RepositoryExtras.PreviousBuildKey);
        }
    });

    private const string ModsKey = RepositoryExtras.ModsKey;

    internal bool RemembersMods(LauncherSettings settings, string repo) =>
        settings.LaunchProfileFor(repo).GetValueOrDefault(_scope + ModsKey) != "0";

    internal bool SetRememberMods(string repo, bool remember, IEnumerable<string> legacyModIds) => editExtras(repo, values =>
    {
        var profile = RepositoryExtras.ChoicesFor(values, _scope, _allowLegacy);
        if (remember) profile.Remove(ModsKey);
        else
        {
            profile[ModsKey] = "0";
            var legacy = legacyModIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var key in new[] { RepositoryExtras.ChosenKey, RepositoryExtras.UnchosenKey })
            {
                var ids = RepositoryExtras.ParseIdList(profile.GetValueOrDefault(key));
                ids.RemoveWhere(id => id.StartsWith("mod:", StringComparison.OrdinalIgnoreCase) || legacy.Contains(id));
                profile[key] = string.Join(",", ids);
            }
            foreach (string key in profile.Keys.Where(k => k.StartsWith("pack.", StringComparison.OrdinalIgnoreCase)).ToArray())
                profile.Remove(key);
        }
        RepositoryExtras.SaveChoices(values, _scope, profile);
    });

    internal bool RememberExtraChoice(string repo, IReadOnlyList<PendingRepositoryExtra> selected,
        IReadOnlyList<PendingRepositoryExtra> unselected) => editExtras(repo, values =>
    {
        var profile = RepositoryExtras.ChoicesFor(values, _scope, _allowLegacy);
        if (profile.GetValueOrDefault(ModsKey) == "0")
        {
            selected = selected.Where(item => !item.Extra.IsMod).ToArray();
            unselected = unselected.Where(item => !item.Extra.IsMod).ToArray();
        }
        RequiredExtraPolicy.MergeChoices(profile, selected.Select(item => item.Extra.Id),
            unselected.Select(item => item.Extra.Id));
        foreach (var item in unselected) profile.Remove("pack." + item.Extra.Id);
        foreach (var item in selected)
        {
            string key = "pack." + item.Extra.Id;
            if (item.PackComponents is { Length: > 0 } ids) profile[key] = string.Join(",", ids);
            else profile.Remove(key);
        }
        RepositoryExtras.SaveChoices(values, _scope, profile);
    });

    internal bool ClearRememberedExtraChoice(string repo) => editExtras(repo, values =>
    {
        var cleared = new Dictionary<string, string> { [RepositoryExtras.RememberKey] = "0" };
        if (values.GetValueOrDefault(_scope + ModsKey) == "0") cleared[ModsKey] = "0";
        RepositoryExtras.SaveChoices(values, _scope, cleared);
    });

    internal void MarkExtraState(string repo, string id, string state) => MarkExtraStates(repo, [(id, state)]);

    internal void MarkExtraStates(string repo, IEnumerable<(string Id, string State)> updates)
    {
        if (!editExtras(repo, values =>
        {
            foreach ((string id, string state) in updates)
                values[ExtraStateKey(id)] = state;
        })) LauncherLog.Write("launch", "未能保存组件状态，下次启动时重新检查。");
    }

    internal bool ClearExtraStates(string repo, IEnumerable<string> onlyIds) =>
        editExtras(repo, values => RepositoryExtras.RemoveExtraStates(values, onlyIds.Select(StateId)));

    /// <summary>日志里写清楚这条 extras 走哪条路装，省得用户以为又在让端口裸连。</summary>
    internal string DescribeExtra(RepositoryExtra extra)
    {
        if (extra.Source is { IsUsable: true } source)
        {
            var urls = new List<string>();
            if (source.Files.Count > 0)
            {
                foreach (RepositoryExtraFile file in source.Files)
                    urls.Add(file.Url);
            }
            else
            {
                urls.Add(source.Url);
            }
            var shown = urls.Select(url => url.Length > 72 ? url[..72] + "…" : url);
            return $"启动器下载（{string.Join("、", shown)}）";
        }

        return extra.Command.Count > 0
            ? $"端口自己的下载命令 {string.Join(' ', extra.Command)}"
            : "契约没有可用的安装方式";
    }


    internal void Begin(int generation)
    {
        if (_extrasTempSkipGeneration != generation)
        {
            _extrasTempSkipGeneration = generation;
            _extrasTempSkippedInLaunch.Clear();
            _scannedBuilds.Clear();
        }
    }

    internal void Skip(string repo, string id) => _extrasTempSkippedInLaunch.Add(TempExtraSkipKey(repo, id));
    internal bool Skipped(string repo, string id) => _extrasTempSkippedInLaunch.Contains(TempExtraSkipKey(repo, id));
}
