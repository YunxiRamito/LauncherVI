using LauncherVI.Engine;

namespace LauncherVI;

internal sealed class DeploymentMods
{
    private readonly InstalledBuild _build;
    private readonly LauncherText _text;
    private readonly IReadOnlyList<WorkshopItem> _catalog;
    private readonly ModTargetBuild _target;
    private readonly Dictionary<string, WorkshopItem> _new = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, WorkshopInstalledRecord> _copies = new(StringComparer.OrdinalIgnoreCase);
    internal List<ModMigrationSummary> Transfers { get; } = [];
    internal List<string> TransferNotes { get; } = [];
    internal bool CatalogAvailable { get; }
    internal IReadOnlyList<string> InstalledTitles { get; private set; } = [];
    private readonly LauncherUpdateCoordinator _coordinator;

    private DeploymentMods(LauncherUpdateCoordinator coordinator, InstalledBuild build, LauncherText text, IReadOnlyList<WorkshopItem>? catalog)
    {
        _coordinator = coordinator;
        _build = build;
        _text = text;
        CatalogAvailable = catalog != null;
        _catalog = catalog ?? [];
        _target = new(build.Repo, build.Version, build.BuildId, build.Directory, build.FileName);
    }

    internal static async Task<DeploymentMods> AddChoicesAsync(LauncherUpdateCoordinator coordinator, LauncherSettings settings, InstalledBuild build, LauncherText text,
        List<PendingRepositoryExtra> pending, CancellationToken token)
    {
        IReadOnlyList<WorkshopItem>? catalog = null;
        if (!LauncherOnlineStatus.ManualOffline)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            try { catalog = (await LauncherWorkshopClient.FetchExtensionsAsync(timeout.Token)).Items; }
            catch (Exception error) when (!token.IsCancellationRequested)
            {
                LauncherLog.Write("workshop", $"Deployment catalog unavailable ({error.GetType().Name})");
            }
        }
        token.ThrowIfCancellationRequested();
        var mods = new DeploymentMods(coordinator, build, text, catalog);
        string? lastUsed = settings.Stats.LastLaunchedDirectory(build.Repo);
        await Task.Run(() => mods.Append(pending, lastUsed), token);
        return mods;
    }

    private HashSet<string> ActiveDependencies(IReadOnlyList<WorkshopInstalledRecord> owners)
    {
        var active = owners.Where(r => LauncherWorkshopStore.MatchesDeploymentBuild(r, _target) &&
                LauncherWorkshopStore.DependencyActive(r))
            .Select(r => r.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (LauncherWorkshopStore.VisePrefix(_target.Directory) != null &&
            !owners.Any(r => r.Id.Equals(LauncherWorkshopCatalogParser.ViseRuntimeId, StringComparison.OrdinalIgnoreCase)))
            active.Add(LauncherWorkshopCatalogParser.ViseRuntimeId);
        return active;
    }

    private void Append(List<PendingRepositoryExtra> pending, string? lastUsed)
    {
        var builds = LauncherWorkshopStore.LoadDeployedBuilds();
        if (!builds.Contains(_target) || !LauncherWorkshopStore.CurrentDeploymentTarget(_target)) return;
        var preferred = LauncherWorkshopStore.PreferredModDirectory(_build, lastUsed, LauncherInstalledBuilds.Load());
        bool Preferred(WorkshopInstalledRecord r) => LauncherWorkshopRegistry.MatchesBuildPath(r.InstalledPath, preferred);
        var records = LauncherWorkshopRegistry.Default().Load().Where(r => r.Kind == "mod" &&
            r.TargetRepo.Equals(_target.Repo, StringComparison.OrdinalIgnoreCase)).ToList();
        var owners = records.Where(r => LauncherWorkshopStore.MatchesTargetBuild(r, _target)).ToList();
        InstalledTitles = owners.Where(r => LauncherWorkshopStore.MatchesDeploymentBuild(r, _target) &&
                LauncherWorkshopStore.GetModHealth(r) == ModHealth.Ready)
            .DistinctBy(r => r.Id, StringComparer.OrdinalIgnoreCase)
            .Select(r => r.Enabled ? r.EffectiveDisplayName : r.EffectiveDisplayName + " · " + _text.Get("modsStateDisabled"))
            .ToArray();
        bool Present(string id) => owners.Any(r => r.Id.Equals(id, StringComparison.OrdinalIgnoreCase) &&
            (!LauncherWorkshopStore.MatchesDeploymentBuild(r, _target) || LauncherWorkshopStore.GetModHealth(r) != ModHealth.Missing));
        var items = _catalog.Where(i => i.Kind == "mod" && !LauncherWorkshopStore.LegacyExtraPending(i.Id, _target) &&
                (i.Pack is null ? WorkshopBatch.Supports(i, _target) : LauncherWorkshopStore.SupportsDeploymentPack(i, _target)) &&
                (!i.Id.Equals(LauncherWorkshopCatalogParser.ViseRuntimeId, StringComparison.OrdinalIgnoreCase) ||
                    LauncherWorkshopStore.CanAddViseRuntime(_target, i)))
            .DistinctBy(i => i.Id, StringComparer.OrdinalIgnoreCase).ToDictionary(i => i.Id, StringComparer.OrdinalIgnoreCase);
        var active = ActiveDependencies(owners);
        var disabled = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        const string trainer = "community.worldsmith";
        void Add(string id, string title, string description, long bytes, bool migrate, string[] dependencies,
            WorkshopItem? workshop, bool defaultMigration = false)
        {
            if (id == trainer) pending.RemoveAll(p => p.Extra.Id.Equals("worldsmith", StringComparison.OrdinalIgnoreCase));
            pending.Add(new PendingRepositoryExtra(new RepositoryExtra { Id = "mod:" + id, IsMod = true },
                _target.Directory, false, title, description, bytes, id, migrate, dependencies, defaultMigration, workshop));
        }

        if (Present(trainer)) pending.RemoveAll(p => p.Extra.Id == "worldsmith");
        // The migration store cannot copy pack layouts or pins across builds. Offer the
        // current catalogue pack instead, even if the other build was used most recently.
        var packIds = records.Where(r => r.PackComponents != null).Select(r => r.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var record in records.OrderByDescending(Preferred).ThenByDescending(r => r.InstalledAt, StringComparer.OrdinalIgnoreCase))
        {
            if (packIds.Contains(record.Id) || Present(record.Id) || _copies.ContainsKey(record.Id) ||
                !LauncherWorkshopStore.SupportsDeploymentCopy(record, _target, builds) ||
                LauncherWorkshopStore.GetModHealth(record) != ModHealth.Ready) continue;
            if (!items.TryGetValue(record.Id, out var source) &&
                _catalog.Any(i => i.Id.Equals(record.Id, StringComparison.OrdinalIgnoreCase))) continue;
            if (source?.Pack != null) continue;
            var current = owners.FirstOrDefault(r => r.Id.Equals(record.Id, StringComparison.OrdinalIgnoreCase));
            if (current != null && (current.Version != record.Version || current.Sha256 != record.Sha256 ||
                current.SourceType != record.SourceType || current.InstallLayout != record.InstallLayout)) continue;
            var effective = current ?? record;
            _copies.Add(record.Id, record);
            if (!effective.Enabled) disabled.Add(record.Id);
            var origin = LauncherWorkshopRegistry.MatchesBuildPath(record.InstalledPath, lastUsed)
                ? string.Format(_text.Get("modsLastUsed"), record.TargetVersion)
                : Preferred(record) ? _text.Get("modsFromOther") + " · " + record.TargetVersion
                : string.Format(_text.Get("modsOtherSource"), record.TargetVersion);
            var files = ModMenu.AvailableConfigs(record).ToArray();
            var config = files.Length == 0 ? _text.Get("modsTransferNone") :
                string.Format(_text.Get("modsTransferFiles"), files.Length, string.Join(", ", files.Select(System.IO.Path.GetFileName)));
            if (source != null && LauncherWorkshopStore.CanUpdateMod(record, source))
                origin += " · " + LauncherWorkshopStore.Loc(_text.Language,
                    $"迁移保留原版，工坊有 v{source.Version}", $"移轉保留原版，工坊有 v{source.Version}",
                    $"Keeps this version. Workshop v{source.Version} available",
                    $"現在の版を移行します。ワークショップに v{source.Version} あり");
            Add(record.Id, record.EffectiveDisplayName + " · v" + record.Version,
                origin + " · " + _text.Get(effective.Enabled ? "modsStateEnabled" : "modsStateDisabled") + "\n" + config, 0, true,
                effective.Enabled ? LauncherWorkshopStore.Requires(effective).Distinct(StringComparer.OrdinalIgnoreCase).ToArray() : [],
                source, Preferred(record));
        }

        foreach (var item in items.Values.OrderByDescending(i => i.Downloads))
        {
            if (_copies.ContainsKey(item.Id) || owners.Any(r => r.Id.Equals(item.Id, StringComparison.OrdinalIgnoreCase)) ||
                WorkshopModConflict.Find(item, _target, records) != null) continue;
            var deps = WorkshopModDialogs.Requirements(item, _catalog, _text.Language);
            long bytes = item.Pack is { } pack
                ? pack.Components.Where(c => !DownloadPackageCache.Contains(c.Sha256, c.SizeBytes)).Sum(c => c.SizeBytes)
                : DownloadPackageCache.Contains(item.PackageSha256, item.SizeBytes) ? 0 : item.SizeBytes;
            string description = _text.Get(bytes == 0 ? "modsFromCache" : "modsNeedDownload");
            if (deps.Length != 0)
                description += " · " + WorkshopModDialogs.RequiredCount(deps.Length, _text.Language)
                    + " · " + string.Join(" + ", deps.Select(d => d.Name));
            if (item.BackupNotice) description += "\n" + item.LocalizedBackupNotice(_text.Language, _text.Get("workshopBackupNoticeDefault"));
            _new[item.Id] = item;
            Add(item.Id, item.LocalizedTitle(_text.Language) + " · v" + item.Version, description,
                bytes, false, deps.Select(d => d.Id).ToArray(), item);
        }

        // Only offer choices with a usable chain. A disabled local copy must stay disabled.
        var available = new HashSet<string>(active, StringComparer.OrdinalIgnoreCase);
        int count;
        do
        {
            count = available.Count;
            foreach (var item in pending)
                if (item.ModId is { } id && !disabled.Contains(id) &&
                    (item.Requires ?? []).All(available.Contains)) available.Add(id);
        }
        while (available.Count != count);
        var blocked = pending.Where(p => p.ModId is { } id && !disabled.Contains(id) && !available.Contains(id))
            .Select(p => p.ModId!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        pending.RemoveAll(p => p.ModId is { } id && blocked.Contains(id));

        // Explain omissions from the preferred profile, without making blocked rows selectable.
        foreach (var record in records.Where(Preferred).DistinctBy(r => r.Id, StringComparer.OrdinalIgnoreCase))
        {
            if (Present(record.Id) || (_copies.ContainsKey(record.Id) && !blocked.Contains(record.Id))) continue;
            string reason = blocked.Contains(record.Id) ? _text.Get("workshopModUpdateDependency")
                : LauncherWorkshopStore.GetModHealth(record) switch
                {
                    ModHealth.Missing => _text.Get("modsFileMissing"),
                    ModHealth.Conflict => _text.Get("modsFileChanged"),
                    _ when owners.Any(r => r.Id.Equals(record.Id, StringComparison.OrdinalIgnoreCase)) =>
                        LauncherWorkshopStore.Loc(_text.Language, "目标版本或来源不同", "目標版本或來源不同",
                            "Target version or source differs", "移行先のバージョンまたは提供元が異なります"),
                    _ => LauncherWorkshopStore.Loc(_text.Language, "请在工坊核对构建和安装包要求", "請在工坊核對組建和安裝包要求",
                        "Check build and package requirements in the Workshop", "ワークショップでビルドとパッケージの要件を確認してください"),
                };
            TransferNotes.Add(record.EffectiveDisplayName + " · " + reason);
        }
    }

    internal async Task<string?> ApplyAsync(IReadOnlyList<PendingRepositoryExtra> selected,
        Action<string> status, CancellationToken token)
    {
        var remaining = selected.Where(p => p.ModId != null).ToList();
        var login = LauncherAccountClient.CurrentSession;
        var warnings = new List<string>();
        var coordinator = _coordinator;
        var preQueued = new Dictionary<string, LauncherUpdateCoordinator.UpdateTaskHandle>(StringComparer.OrdinalIgnoreCase);
        var packSelections = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);

        try
        {
            // Pre-enqueue every mod/plugin to be downloaded so all items appear immediately in the
            // top bar list instead of showing up batch by batch as dependencies finish.
            foreach (var pendingItem in remaining.Where(p => !p.Migrate && _new.ContainsKey(p.ModId!)))
            {
                token.ThrowIfCancellationRequested();
                var item = _new[pendingItem.ModId!];
                if (preQueued.ContainsKey(item.Id)) continue;
                if (item.Pack != null && pendingItem.PackComponents is { } components)
                    packSelections[item.Id] = [.. components];
                var handle = coordinator.Track(
                    string.Equals(item.Kind, "plugin", StringComparison.OrdinalIgnoreCase) ? "plugin" : "mod",
                    item.LocalizedTitle(_text.Language),
                    _target.Repo,
                    _target.Repo,
                    isUpdate: false);
                preQueued[item.Id] = handle;
                handle.ReportQueued(_text.Get("updatesQueued"));
            }

            while (remaining.Count > 0)
            {
                token.ThrowIfCancellationRequested();
                var active = ActiveDependencies(LauncherWorkshopRegistry.Default().Load()
                    .Where(r => LauncherWorkshopStore.MatchesTargetBuild(r, _target)).ToList());
                var ready = remaining.Where(p => (p.Requires ?? []).All(active.Contains)).ToList();
                if (ready.Count == 0)
                {
                    int blocked = remaining.Count(p => p.Migrate);
                    if (blocked > 0) Transfers.Add(new(0, blocked, [], [_text.Get("workshopModUpdateDependency")]));
                    string depMsg = _text.Get("workshopModUpdateDependency");
                    foreach (var blockedItem in remaining)
                    {
                        if (blockedItem.ModId != null && preQueued.Remove(blockedItem.ModId, out var blockedHandle))
                        {
                            blockedHandle.Complete(false, depMsg);
                            blockedHandle.Dispose();
                        }
                    }
                    warnings.Add(depMsg + " " + string.Join(", ", remaining.Select(p => p.Title)));
                    break;
                }
                var copies = ready.Where(p => p.Migrate).Select(p => p.ModId!).ToHashSet(StringComparer.OrdinalIgnoreCase);
                if (copies.Count > 0)
                {
                    status(_text.Get("modsFromOther"));
                    using var writeLease = await coordinator.AcquireRepoWriteLockAsync(_target.Repo, token);
                    var copy = await Task.Run(() =>
                    {
                        var builds = LauncherWorkshopStore.LoadDeployedBuilds();
                        if (!builds.Contains(_target) || !LauncherWorkshopStore.CurrentDeploymentTarget(_target) ||
                            copies.Any(id => !_copies.TryGetValue(id, out var source) ||
                                !LauncherWorkshopStore.SupportsDeploymentCopy(source, _target, builds)))
                            return new ModMigrationSummary(0, copies.Count, [], [_text.Get("workshopModUpdateChanged")]);
                        return LauncherWorkshopStore.MigrateModsOnRepoUpgrade(_build, selectedIds: copies, sources: _copies);
                    }, token);
                    Transfers.Add(copy);
                    foreach (string warning in copy.Warnings) LauncherLog.Write("workshop", warning);
                }
                var incoming = ready.Where(p => !p.Migrate).Select(p => _new[p.ModId!]).ToArray();
                if (incoming.Length > 0)
                {
                    string result = await WorkshopBatch.InstallAsync(coordinator, incoming, _target, _catalog, _text, status, token,
                        preQueuedHandles: preQueued, packSelections: packSelections, deploymentLogin: login);
                    LauncherLog.Write("workshop", result);
                    if (result.Contains('\n')) warnings.Add(result);
                }
                remaining.RemoveAll(ready.Contains);
            }
        }
        finally
        {
            foreach (var leftover in preQueued.Values)
            {
                leftover.Cancelled(_text.Get("consoleStateCancelled"));
                leftover.Dispose();
            }
            preQueued.Clear();
        }
        return warnings.Count == 0 ? null : string.Join("\n", warnings);
    }
}
