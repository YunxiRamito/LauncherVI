using LauncherVI.Engine;

namespace LauncherVI;

internal sealed class RepositoryConfiguration(InstalledBuild target, RepositoryVersion version,
    LauncherUpdateCoordinator transfers, LaunchExtraChoices choices, LauncherText text, WindowSettings access)
{
    private readonly InstalledPort _port = new()
    {
        Repo = target.Repo, Version = target.Version, PortDir = target.Directory,
        Exe = target.FileName, Source = target.Source,
    };
    private readonly LauncherSettings _owner = access.Current;
    private string? _revision = access.Current.DiskRevision;
    internal bool RemembersMods => _scope.RemembersMods(access.Current, target.Repo);

    internal bool ChangePreference(bool? rememberMods, bool removeOld)
    {
        if (IsStale) return false;
        bool saved = rememberMods is { } remember
            ? _scope.SetRememberMods(target.Repo, remember, version.Extras.Where(e => e.IsMod).Select(e => e.Id))
            : choices.SetRemoveOld(target.Repo, removeOld);
        if (saved) _revision = access.Current.DiskRevision;
        return saved;
    }
    internal bool IsStale => !ReferenceEquals(_owner, access.Current) || _revision != access.Current.DiskRevision;
    private OptionalExtraBatch _batch = null!;
    private IReadOnlyDictionary<string, string> _environment = null!;
    private LaunchExtraChoices _scope = null!;
    internal IReadOnlyList<PendingRepositoryExtra> Items { get; private set; } = [];
    internal IReadOnlyCollection<string> CheckedIds { get; private set; } = [];
    internal IReadOnlyList<string> InstalledMods => _batch.Mods?.InstalledTitles ?? [];
    internal sealed record ComponentStatus(string Id, string Title, string Description, string? RequiredStatus);
    internal IReadOnlyList<ComponentStatus> Components { get; private set; } = [];
    internal bool CatalogAvailable => _batch.Mods?.CatalogAvailable == true;

    internal async Task<bool> LoadAsync(CancellationToken token)
    {
        if (_port.IsAdopted || version.Retired || !version.IsLauncherCompatible || version.InvalidRequiredExtras ||
            !version.Builds.Any(build => LauncherRepositoryContractCache.MatchesBuild(target, build)) ||
            !LauncherRepositoryInstall.Same(_owner.RepoDirFor(target.Repo, target.Version, target.BuildId), target.Directory) ||
            LauncherInstalledBuilds.HasPendingInstall(target.Directory)) return false;

        var active = _owner.FindInstalled(target.Repo);
        _scope = choices.ForBuild(target.Version, target.BuildId, active != null &&
            LauncherRepositoryInstall.Same(active.Version, target.Version) &&
            LauncherRepositoryInstall.Same(active.PortDir, target.Directory));
        var context = LauncherLaunch.BuildContractContext(_port, _owner, version);
        var resolved = LauncherVersionContract.ResolveSettings(version, context);
        _environment = LauncherVersionContract.BuildLaunchEnvironment(version, context, resolved);
        _batch = new OptionalExtraBatch(transfers, _scope, text, access.Read, _port, version, context);
        Items = await _batch.ScanAsync(_owner, resolved, target, null, token, () => !IsStale);
        token.ThrowIfCancellationRequested();
        if (IsStale) return false;
        // Deployed and required components are read-only. Keep them out of the
        // picker, remembered choices and installation queue, even on an empty build.
        ComponentStatus Describe(RepositoryExtra item, string? status = null) =>
            new(item.Id, _batch.Localized(item.Titles, item.Id), _batch.Localized(item.Bodies, ""), status);
        var components = _batch.Installed.Select(item => Describe(item)).ToList();
        foreach (var item in version.Extras.Where(e => e.Required))
        {
            var path = LauncherVersionContract.Expand(item.Target, context);
            var check = await RepositoryExtras.CheckRequiredFilesAsync(item, path, token, _port.PortDir);
            token.ThrowIfCancellationRequested();
            if (IsStale) return false;
            components.Add(Describe(item, text.Get(check.Installed ? "repoCheckExtrasVerified"
                : check.IntegrityFailure ? "repoCheckExtrasFailed" : "repoCheckExtrasMissing")));
        }
        Components = components;
        CheckedIds = _scope.Restore(_owner, target.Repo, Items, text.Language) ?? [];
        return true;
    }

    // 调用方持有端口独占租约。校验指定构建，不允许 GPU 自动匹配到另一目录。
    internal async Task<string?> ApplyAsync(RepositoryCatalog catalog, LauncherJob job,
        IReadOnlyList<PendingRepositoryExtra> selected, Func<bool> current, Action<string> status, CancellationToken token)
    {
        if (!ReferenceEquals(version, catalog.Find(target.Repo)?.Versions.FirstOrDefault(v =>
                LauncherRepositoryInstall.Same(v.Name, target.Version))) ||
            await LauncherRepositoryInstall.FindVerifiedLocalAsync(catalog, access.Current, target.Repo,
                target.Version, token, target) == null || !await _batch.TargetsValidAsync(selected, token))
            return text.Get("repoConfigChanged");
        token.ThrowIfCancellationRequested();
        if (!current() || IsStale)
            return text.Get("repoConfigChanged");
        var ids = selected.Select(item => item.Extra.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!_scope.RememberExtraChoice(target.Repo, selected, Items.Where(i => !ids.Contains(i.Extra.Id)).ToArray()))
            return text.Get("repoConfigSaveFailed");
        if (!current()) return text.Get("repoConfigChanged");
        if (selected.Count == 0) return null;
        var (hint, warning) = await _batch.InstallAsync(job, selected, _environment, current, status, token);
        if (!current()) return text.Get("repoConfigChanged");
        if (hint != null || warning != null) return hint ?? warning;
        return _batch.Mods?.Transfers.Any(transfer => transfer.Warnings.Count > 0) == true
            ? text.Get("repoConfigFailed") : null;
    }
}
