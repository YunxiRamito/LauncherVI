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
    private DeploymentMods(InstalledBuild build, LauncherText text, IReadOnlyList<WorkshopItem> catalog)
    {
        _build = build;
        _text = text;
        _catalog = catalog;
        _target = new(build.Repo, build.Version, build.BuildId, build.Directory, build.FileName);
    }

    internal static async Task<DeploymentMods> AddChoicesAsync(InstalledBuild build, LauncherText text,
        List<PendingRepositoryExtra> pending, CancellationToken token)
    {
        IReadOnlyList<WorkshopItem> catalog = [];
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
        var mods = new DeploymentMods(build, text, catalog);
        string? lastUsed = LauncherRuntime.Settings.Stats.LastLaunchedDirectory(build.Repo);
        await Task.Run(() => mods.Append(pending, lastUsed), token);
        return mods;
    }

    private void Append(List<PendingRepositoryExtra> pending, string? lastUsed)
    {
        var preferred = LauncherWorkshopStore.PreferredModDirectory(_build, lastUsed, LauncherInstalledBuilds.Load());
        bool Preferred(WorkshopInstalledRecord r) => LauncherWorkshopRegistry.MatchesBuildPath(r.InstalledPath, preferred);
        var records = LauncherWorkshopRegistry.Default().Load().Where(r => r.Kind == "mod" &&
            r.TargetRepo.Equals(_target.Repo, StringComparison.OrdinalIgnoreCase)).ToList();
        var installed = records.Where(r => LauncherWorkshopStore.MatchesTargetBuild(r, _target)).ToList();
        bool Present(string id) => installed.Any(r => r.Id.Equals(id, StringComparison.OrdinalIgnoreCase) &&
            LauncherWorkshopStore.GetModHealth(r) != ModHealth.Missing);
        var items = _catalog.Where(i => WorkshopBatch.Supports(i, _target))
            .DistinctBy(i => i.Id, StringComparer.OrdinalIgnoreCase).ToDictionary(i => i.Id, StringComparer.OrdinalIgnoreCase);
        var active = installed.Where(LauncherWorkshopStore.DependencyActive).Select(r => r.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (LauncherWorkshopStore.VisePrefix(_target.Directory) != null &&
            !installed.Any(r => r.Id.Equals(LauncherWorkshopCatalogParser.ViseRuntimeId, StringComparison.OrdinalIgnoreCase)))
            active.Add(LauncherWorkshopCatalogParser.ViseRuntimeId);
        var disabled = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        const string trainer = "community.worldsmith";
        void Add(string id, string title, string description, long bytes, bool migrate, string[] dependencies,
            bool defaultMigration = false)
        {
            if (id == trainer) pending.RemoveAll(p => p.Extra.Id.Equals("worldsmith", StringComparison.OrdinalIgnoreCase));
            pending.Add(new PendingRepositoryExtra(new RepositoryExtra { Id = "mod:" + id, IsMod = true },
                _target.Directory, false, title, description, bytes, id, migrate, dependencies, defaultMigration));
        }

        if (Present(trainer)) pending.RemoveAll(p => p.Extra.Id == "worldsmith");
        foreach (var record in records.OrderByDescending(Preferred).ThenByDescending(r => r.InstalledAt, StringComparer.OrdinalIgnoreCase))
        {
            if (Present(record.Id) || _copies.ContainsKey(record.Id) ||
                LauncherWorkshopRegistry.MatchesBuildPath(record.InstalledPath, _target.Directory) ||
                !LauncherWorkshopStore.SupportsWorkshopBuild(record.Id, _target) ||
                LauncherWorkshopStore.GetModHealth(record) != ModHealth.Ready) continue;
            var source = _catalog.FirstOrDefault(i => i.Id == record.Id);
            if (source != null && !items.ContainsKey(record.Id)) continue;
            var current = installed.FirstOrDefault(r => r.Id.Equals(record.Id, StringComparison.OrdinalIgnoreCase));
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
            Add(record.Id, record.EffectiveDisplayName + " · v" + record.Version,
                origin + " · " + _text.Get(effective.Enabled ? "modsStateEnabled" : "modsStateDisabled") + "\n" + config, 0, true,
                effective.Enabled ? LauncherWorkshopStore.Requires(effective).Distinct(StringComparer.OrdinalIgnoreCase).ToArray() : [],
                Preferred(record));
        }

        foreach (var item in items.Values.OrderByDescending(i => i.Downloads))
        {
            if (Present(item.Id) || _copies.ContainsKey(item.Id) ||
                installed.Any(r => r.Id == item.Id) || WorkshopModConflict.Find(item, _target, records) != null) continue;
            var deps = WorkshopModDialogs.Requirements(item, _catalog, _text.Language);
            bool cached = DownloadPackageCache.Contains(item.PackageSha256, item.SizeBytes);
            string description = _text.Get(cached ? "modsFromCache" : "modsNeedDownload");
            if (deps.Length != 0)
                description += " · " + WorkshopModDialogs.RequiredCount(deps.Length, _text.Language)
                    + " · " + string.Join(" + ", deps.Select(d => d.Name));
            if (item.BackupNotice) description += "\n" + item.LocalizedBackupNotice(_text.Language, _text.Get("workshopBackupNoticeDefault"));
            _new[item.Id] = item;
            Add(item.Id, item.LocalizedTitle(_text.Language) + " · v" + item.Version, description,
                cached ? 0 : item.SizeBytes, false, deps.Select(d => d.Id).ToArray());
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
        pending.RemoveAll(p => p.ModId is { } id && !disabled.Contains(id) && !available.Contains(id));
    }

    internal async Task<string?> ApplyAsync(IReadOnlyList<PendingRepositoryExtra> selected,
        Action<string> status, CancellationToken token)
    {
        var remaining = selected.Where(p => p.ModId != null).ToList();
        var warnings = new List<string>();
        var coordinator = LauncherRuntime.UpdateCoordinator;
        var preQueued = new Dictionary<string, LauncherUpdateCoordinator.UpdateTaskHandle>(StringComparer.OrdinalIgnoreCase);

        try
        {
            // Pre-enqueue every mod/plugin to be downloaded so all items appear immediately in the
            // top bar list instead of showing up batch by batch as dependencies finish.
            foreach (var pendingItem in remaining.Where(p => !p.Migrate && _new.ContainsKey(p.ModId!)))
            {
                token.ThrowIfCancellationRequested();
                var item = _new[pendingItem.ModId!];
                if (preQueued.ContainsKey(item.Id)) continue;
                var handle = coordinator.Track(
                    string.Equals(item.Kind, "plugin", StringComparison.OrdinalIgnoreCase) ? "plugin" : "mod",
                    item.LocalizedTitle(_text.Language),
                    _target.Repo,
                    _target.Repo,
                    isUpdate: false);
                preQueued[item.Id] = handle;
                handle.ReportStatus(_text.Get("updatesQueued"));
            }

            while (remaining.Count > 0)
            {
                token.ThrowIfCancellationRequested();
                var active = LauncherWorkshopRegistry.Default().Load()
                    .Where(r => LauncherWorkshopStore.MatchesTargetBuild(r, _target) && LauncherWorkshopStore.DependencyActive(r))
                    .Select(r => r.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
                if (LauncherWorkshopStore.VisePrefix(_target.Directory) != null)
                    active.Add(LauncherWorkshopCatalogParser.ViseRuntimeId);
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
                    var copy = await Task.Run(() => LauncherWorkshopStore.MigrateModsOnRepoUpgrade(_build,
                        selectedIds: copies, sources: _copies), token);
                    Transfers.Add(copy);
                    foreach (string warning in copy.Warnings) LauncherLog.Write("workshop", warning);
                }
                var incoming = ready.Where(p => !p.Migrate).Select(p => _new[p.ModId!]).ToArray();
                if (incoming.Length > 0)
                {
                    string result = await WorkshopBatch.InstallAsync(incoming, _target, _catalog, _text, status, token,
                        preQueuedHandles: preQueued);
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
                leftover.Complete(false, _text.Get("consoleStateCancelled"));
                leftover.Dispose();
            }
            preQueued.Clear();
        }
        return warnings.Count == 0 ? null : string.Join("\n", warnings);
    }
}
