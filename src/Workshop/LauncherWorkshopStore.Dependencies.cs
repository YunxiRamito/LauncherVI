using LauncherVI.Engine;

namespace LauncherVI;

internal sealed partial class LauncherWorkshopRegistry
{
    // Backfill only the installed version. A newer release can require different loaders.
    internal void UpgradeDependencies(IReadOnlyList<WorkshopItem> catalog)
    {
        lock (s_gate)
        {
            // A best-effort read is suitable for display only. Never downgrade an unfamiliar ledger.
            List<WorkshopInstalledRecord> records;
            try { records = ReadInventory(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or
                ArgumentException or InvalidDataException or NotSupportedException or InvalidOperationException)
            {
                return;
            }
            bool changed = false;
            foreach (var r in records.Where(r => r.Kind == "mod" && r.SourceType == "workshop" && r.Dependencies is null))
            {
                var item = catalog.FirstOrDefault(i => i.Kind == "mod" &&
                    i.Id.Equals(r.Id, StringComparison.OrdinalIgnoreCase) && i.Version == r.Version &&
                    (string.IsNullOrEmpty(r.Sha256) || string.Equals(i.PackageSha256, r.Sha256, StringComparison.OrdinalIgnoreCase)));
                if (item is null) continue;
                r.Dependencies = LauncherWorkshopStore.ModDependencies(item, catalog);
                changed = true;
            }
            if (!changed) return;
            try { Save(records); }
            catch (System.Text.Json.JsonException) { /* The ledger was replaced during backfill. */ }
        }
    }
}

internal static partial class LauncherWorkshopStore
{
    private const string ViseLuauId = "community.vise-luau";
    private const string ViseLuauPlugin = "plugins/vise-luau.asi";

    private static string ViseRelative(string file) => WithoutVisePrefix(file.Replace('\\', '/'));

    private static bool LocalLuauLoader(WorkshopInstalledRecord record) =>
        record.SourceType == "local" && record.InstallLayout == LauncherWorkshopCatalogParser.LayoutVisePlugins &&
        record.Files.Any(f => ViseRelative(f).Equals(ViseLuauPlugin, StringComparison.OrdinalIgnoreCase));

    // Local ZIPs with their own ASI entry can host scripts themselves. Library files
    // below scripts/lib are not entry points. Older imports stored an empty edge list.
    private static bool LocalScriptOnly(WorkshopInstalledRecord record) =>
        record.SourceType == "local" && record.InstallLayout == LauncherWorkshopCatalogParser.LayoutVisePlugins &&
        record.Files.Any(f => IsViseEntry(ViseRelative(f), "scripts/", ".luau")) &&
        !record.Files.Any(f => IsViseEntry(ViseRelative(f), "plugins/", ".asi"));

    // Plugins and themes have separate, global lifecycles. Only Mod dependencies are per build.
    internal static List<string> ModDependencies(WorkshopItem item, IReadOnlyList<WorkshopItem>? catalog = null) =>
        item.EffectiveDependencies.Where(id => catalog is null || !catalog.Any(i =>
            i.Id.Equals(id, StringComparison.OrdinalIgnoreCase) && i.Kind != "mod") ||
            catalog.Any(i => i.Id.Equals(id, StringComparison.OrdinalIgnoreCase) && i.Kind == "mod"))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    internal static IEnumerable<string> Requires(WorkshopInstalledRecord record)
    {
        if (record.Dependencies is not null)
            foreach (var id in record.Dependencies)
                if (!string.IsNullOrWhiteSpace(id)) yield return id;
        // Old ledgers contain no edges. Never infer Luau from an arbitrary scripts/ asset.
        if (record.InstallLayout == LauncherWorkshopCatalogParser.LayoutVisePlugins && !IsViseRuntime(record.Id))
            yield return LauncherWorkshopCatalogParser.ViseRuntimeId;
        if (record.Dependencies is not { Count: > 0 } && LocalScriptOnly(record))
            yield return ViseLuauId;
        if (record.Dependencies is not { Count: > 0 } && record.SourceType == "workshop" &&
            record.Id.ToLowerInvariant() is "community.no-honor" or "community.ober-driver" or "community.palmshift"
                or "community.vi-emotes" or "community.leonida-patrol")
        {
            yield return LauncherWorkshopCatalogParser.ViseRuntimeId;
            yield return ViseLuauId;
        }
    }

    private static ModTargetBuild BuildOf(WorkshopInstalledRecord record) =>
        new(record.TargetRepo, record.TargetVersion, record.TargetBuildId, record.InstalledPath);

    internal static bool DependsOn(WorkshopInstalledRecord child, WorkshopInstalledRecord parent) =>
        Requires(child).Any(id => id.Equals(parent.Id, StringComparison.OrdinalIgnoreCase) ||
            (id.Equals(ViseLuauId, StringComparison.OrdinalIgnoreCase) && LocalLuauLoader(parent))) &&
        MatchesTargetBuild(parent, BuildOf(child));

    private static bool SameInstall(WorkshopInstalledRecord a, WorkshopInstalledRecord b) =>
        a.Kind == "mod" && b.Kind == "mod" && a.Id.Equals(b.Id, StringComparison.OrdinalIgnoreCase) &&
        a.TargetRepo.Equals(b.TargetRepo, StringComparison.OrdinalIgnoreCase) &&
        LauncherWorkshopRegistry.SameNormalizedPath(a.InstalledPath, b.InstalledPath) &&
        a.TargetBuildId == b.TargetBuildId && a.TargetVersion == b.TargetVersion &&
        a.InstalledAt == b.InstalledAt && a.Sha256 == b.Sha256 && a.Version == b.Version &&
        a.Enabled == b.Enabled && a.Files.SequenceEqual(b.Files, StringComparer.OrdinalIgnoreCase);

    internal static bool DependencyActive(WorkshopInstalledRecord record) =>
        DependencyActive(record, requireComplete: false);

    // Keep bulk UI queries inexpensive. Before writing, inspect all tracked prerequisites,
    // including non-entry files such as data packs, without hashing their contents.
    private static bool DependencyActive(WorkshopInstalledRecord record, bool requireComplete)
    {
        if (!record.Enabled || record.Files.Count == 0 || !IsRecordPresentOnDisk(record)) return false;
        if ((requireComplete || IsViseRuntime(record.Id) || record.Id.Equals(ViseLuauId, StringComparison.OrdinalIgnoreCase)) &&
            GetModHealth(record) != ModHealth.Ready) return false;
        return record.Files.Where(IsToggleablePlugin).All(path =>
            LauncherPaths.TryResolveFileInside(record.InstalledPath, path, out _) &&
            !Path.Exists(Path.Combine(record.InstalledPath, path + DisabledSuffix)));
    }

    // Check the installed graph, not a different version in today's online catalog.
    private static string? MissingDependency(IReadOnlyList<WorkshopInstalledRecord> records, ModTargetBuild target,
        string rootId, IEnumerable<string> dependencies)
    {
        var visiting = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { rootId };
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? Visit(string id)
        {
            if (visited.Contains(id)) return null;
            if (!visiting.Add(id) || visiting.Count > 128) return id;
            var found = records.FirstOrDefault(r => r.Id.Equals(id, StringComparison.OrdinalIgnoreCase) && MatchesTargetBuild(r, target));
            if (IsViseRuntime(id) && VisePrefix(target.Directory) is null) return id;
            bool luau = id.Equals(ViseLuauId, StringComparison.OrdinalIgnoreCase);
            if (luau)
            {
                found ??= records.FirstOrDefault(r => LocalLuauLoader(r) && MatchesTargetBuild(r, target));
                // A manual loader must be active beside the unique VISE core. A stale
                // disabled twin or a loader in a different prefix cannot satisfy the edge.
                if (VisePrefix(target.Directory) is not { } prefix ||
                    !LauncherPaths.TryResolveFileInside(target.Directory, prefix + ViseLuauPlugin, out var plugin) ||
                    Occupied(plugin + DisabledSuffix))
                    return found?.EffectiveDisplayName ?? "VISE Luau";
            }
            if (found is null)
            {
                if (!IsViseRuntime(id) && !luau) return id;
            }
            else
            {
                if (!DependencyActive(found, requireComplete: true)) return found.EffectiveDisplayName;
                foreach (string next in Requires(found))
                    if (Visit(next) is { } missing) return missing;
            }
            visiting.Remove(id);
            visited.Add(id);
            return null;
        }
        foreach (var id in dependencies)
            if (Visit(id) is { } missing) return missing;
        return null;
    }

    private static WorkshopOperationResult DependencyMissing(string language, string name) => new(false, Loc(language,
        $"请确认此构建已安装并启用前置 Mod「{name}」。若已启用，请校验并修复其文件。",
        $"請確認此組建已安裝並啟用前置 Mod「{name}」。若已啟用，請驗證並修復其檔案。",
        $"Make sure “{name}” is installed and enabled in this build. If already enabled, verify and repair its files.",
        $"このビルドで前提 Mod「{name}」がインストールされ、有効になっているか確認してください。有効な場合はファイルを検証して修復してください。"));

    private static WorkshopOperationResult UnreadableModRegistry(string language) => new(false, Loc(language,
        "无法识别工坊安装记录。请检查启动器版本或从备份恢复记录后重试。",
        "無法辨識工坊安裝記錄。請檢查啟動器版本或從備份還原記錄後重試。",
        "The Workshop installation records could not be read. Check your launcher version or restore a backup and retry.",
        "ワークショップのインストール記録を読み取れません。ランチャーのバージョンを確認するか、バックアップから記録を復元して再試行してください。"));

    // Repository extras have no workshop record and cannot be cascaded. Only an installed
    // top-level script in the same build is an entry point (not lib/, a disabled file or a ZIP).
    internal static string? BlockingExtra(IEnumerable<WorkshopInstalledRecord> targets, string language)
    {
        var loaders = targets.Where(r => IsViseRuntime(r.Id) ||
            r.Id.Equals(ViseLuauId, StringComparison.OrdinalIgnoreCase) || LocalLuauLoader(r)).ToArray();
        if (loaders.Length == 0) return null;
        foreach (var build in LauncherInstalledBuilds.Load())
        {
            if (build.Extras is null || !loaders.Any(r =>
                r.TargetRepo.Equals(build.Repo, StringComparison.OrdinalIgnoreCase) &&
                LauncherWorkshopRegistry.SameNormalizedPath(r.InstalledPath, build.Directory))) continue;
            foreach (var (id, extra) in build.Extras)
            {
                if (extra?.Files is null || !Path.IsPathFullyQualified(extra.Target ?? "") ||
                    !LauncherPaths.TryResolveInside(build.Directory, extra.Target!, out var root)) continue;
                foreach (var file in extra.Files)
                {
                    if (file?.RelativePath is not { Length: > 0 } rel ||
                        !rel.EndsWith(".luau", StringComparison.OrdinalIgnoreCase) ||
                        Path.IsPathRooted(rel) || rel.Contains(':') || rel.Replace('\\', '/').Split('/').Any(s => s is "" or "." or "..") ||
                        !LauncherPaths.TryResolveInside(root, rel, out var full) ||
                        !ViseLocations.Any(prefix => LauncherWorkshopRegistry.SameNormalizedPath(
                            Path.Combine(build.Directory, prefix, "scripts"), Path.GetDirectoryName(full))) ||
                        !LauncherPaths.TryResolveFileInside(build.Directory, full, out _)) continue;
                    string name = $"{id} · {Path.GetFileName(full)} · {build.Repo} {build.Version} ({build.BuildId})";
                    return Loc(language,
                        $"仓库组件「{name}」正在使用此前置。请先在对应构建中移除该组件。未更改任何文件。",
                        $"儲存庫元件「{name}」正在使用此前置。請先在對應組建中移除該元件。未變更任何檔案。",
                        $"Repository component “{name}” requires this loader. Remove that component from this build first. No files were changed.",
                        $"リポジトリの追加コンポーネント「{name}」がこのローダーを使用しています。先に該当ビルドから削除してください。ファイルは変更されていません。");
                }
            }
        }
        return null;
    }

    internal static IReadOnlyList<WorkshopInstalledRecord> AffectedMods(
        IReadOnlyList<WorkshopInstalledRecord> roots, LauncherWorkshopRegistry? registry = null)
    {
        var all = (registry ?? LauncherWorkshopRegistry.Default()).Load().Where(r => r.Kind == "mod").ToArray();
        var queue = new Queue<WorkshopInstalledRecord>(roots);
        var affected = new HashSet<WorkshopInstalledRecord>();
        while (queue.TryDequeue(out var parent))
            foreach (var child in all)
                if (!affected.Contains(child) && DependsOn(child, parent) && affected.Add(child))
                    queue.Enqueue(child);
        // Include selected children in the disclosure for a bulk operation too.
        return affected.Where(r => r.Enabled && IsRecordPresentOnDisk(r)).ToArray();
    }

    // Topologically order only the requested records. Never auto-enable a prerequisite.
    private static List<WorkshopInstalledRecord>? DependencyOrder(IEnumerable<WorkshopInstalledRecord> records)
    {
        var pending = records.Distinct().ToList();
        var ordered = new List<WorkshopInstalledRecord>();
        while (pending.Count > 0)
        {
            var ready = pending.Where(r => !pending.Any(parent => DependsOn(r, parent))).ToList();
            if (ready.Count == 0) return null;
            ordered.AddRange(ready);
            foreach (var r in ready) pending.Remove(r);
        }
        return ordered;
    }

    internal static WorkshopOperationResult SetModEnabled(WorkshopInstalledRecord record, bool enable,
        LauncherWorkshopRegistry? registry = null, Func<string, string?>? runningProcessChecker = null,
        string language = "zh-CN", IReadOnlyList<WorkshopInstalledRecord>? approvedDependents = null) =>
        ChangeMods([record], enable, approvedDependents, registry, runningProcessChecker, language);

    internal static WorkshopOperationResult UninstallModRecord(WorkshopInstalledRecord record,
        LauncherWorkshopRegistry? registry = null, Func<string, string?>? runningProcessChecker = null,
        string language = "zh-CN", IReadOnlyList<WorkshopInstalledRecord>? approvedDependents = null) =>
        ChangeMods([record], null, approvedDependents, registry, runningProcessChecker, language);

    // null removes the selected packages. Unselected dependents are only disabled after approval.
    internal static WorkshopOperationResult ChangeMods(IReadOnlyList<WorkshopInstalledRecord> selection, bool? enable,
        IReadOnlyList<WorkshopInstalledRecord>? approvedDependents, LauncherWorkshopRegistry? registry = null,
        Func<string, string?>? runningProcessChecker = null, string language = "zh-CN")
    {
        using var operation = TryBeginModUpdate();
        if (operation == null) return new(false, OperationBusy(language));
        var leases = new Stack<IDisposable>();
        try
        {
            if (AcquireRepoWriteLock is { } acquire)
            {
                var keys = selection.Concat(approvedDependents ?? [])
                    .Select(r => r.TargetRepo.Trim().ToLowerInvariant())
                    .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal);
                // Single-item toggles can run on the UI thread. Never block it
                // waiting for an update whose continuation may need that thread.
                using var wait = new CancellationTokenSource();
                foreach (var key in keys)
                {
                    var pending = acquire(key, wait.Token);
                    if (!pending.IsCompleted) wait.Cancel();
                    try { leases.Push(pending.GetAwaiter().GetResult()); }
                    catch (OperationCanceledException) when (wait.IsCancellationRequested)
                    {
                        return new(false, OperationBusy(language));
                    }
                    if (wait.IsCancellationRequested) return new(false, OperationBusy(language));
                }
            }
            return ChangeModsUnderWriteLocks(selection, enable, approvedDependents, registry, runningProcessChecker, language);
        }
        catch (Exception error) when (InventoryError(error))
        {
            return new(false, error.Message);
        }
        finally
        {
            while (leases.TryPop(out var lease)) lease.Dispose();
        }
    }

    // A dependency cascade only touches approved records. The enclosing
    // operation must already own their repository locks before entering here.
    private static WorkshopOperationResult ChangeModsUnderWriteLocks(
        IReadOnlyList<WorkshopInstalledRecord> selection, bool? enable,
        IReadOnlyList<WorkshopInstalledRecord>? approvedDependents, LauncherWorkshopRegistry? registry,
        Func<string, string?>? runningProcessChecker, string language)
    {
        var reg = registry ?? LauncherWorkshopRegistry.Default();
        lock (LauncherWorkshopRegistry.MutationGate)
        {
            List<WorkshopInstalledRecord> all;
            try { all = reg.ReadInventory(); }
            catch (System.Text.Json.JsonException) { return UnreadableModRegistry(language); }
            catch (Exception error) when (InventoryError(error)) { return RepairChanged(language); }
            WorkshopOperationResult Changed() => new(false, Loc(language,
                "安装状态或依赖关系已更改，请刷新后重试。", "安裝狀態或相依關係已變更，請重新整理後再試。",
                "The installation or dependencies changed. Refresh and try again.",
                "インストール状態または依存関係が変わりました。更新して再試行してください。"));
            if (selection.Count == 0) return Changed();
            var targets = new List<WorkshopInstalledRecord>();
            foreach (var requested in selection)
            {
                var current = all.FirstOrDefault(r => SameInstall(requested, r));
                if (current is null || targets.Contains(current)) return Changed();
                targets.Add(current);
            }
            var changes = new HashSet<WorkshopInstalledRecord>(targets);
            if (enable != true)
            {
                var affected = AffectedMods(targets, reg);
                if (BlockingExtra(targets.Concat(affected), language) is { } blocked)
                    return new(false, blocked);
                foreach (var child in affected)
                {
                    if (targets.Any(t => SameInstall(t, child))) continue;
                    if (approvedDependents?.Any(r => SameInstall(r, child)) != true)
                        return new(false, Loc(language,
                            $"「{child.EffectiveDisplayName}」依赖此 Mod，请先确认同时禁用。",
                            $"「{child.EffectiveDisplayName}」依賴此 Mod，請先確認同時停用。",
                            $"“{child.EffectiveDisplayName}” requires this Mod. Confirm disabling it too.",
                            $"「{child.EffectiveDisplayName}」が依存しています。同時に無効化することを確認してください。"));
                    var current = all.FirstOrDefault(r => SameInstall(child, r));
                    if (current is null) return Changed();
                    changes.Add(current);
                }
            }
            var order = DependencyOrder(changes);
            if (order is null || order.Any(r => !IsCurrentCustomRecord(r))) return Changed();
            if (enable != true) order.Reverse();
            // Check every build before the first irreversible deletion.
            if (enable is null && targets.Count > 1)
                foreach (var item in order.DistinctBy(r => r.InstalledPath, StringComparer.OrdinalIgnoreCase))
                    if (CheckRunningProcess(item.InstalledPath, null, runningProcessChecker) is { Length: > 0 } proc)
                        return new(false, FormatProcessLocked(language, item.TargetRepo, proc), ProcessLocked: true);
            int removed = 0;
            var done = new List<WorkshopInstalledRecord>();
            WorkshopOperationResult result = new(true, "");
            foreach (var record in order)
            {
                if (enable is null && targets.Contains(record))
                {
                    result = UninstallModRecordCore(record, reg, runningProcessChecker, language);
                    if (result.Ok) removed++;
                }
                else
                {
                    bool desired = enable == true;
                    if (record.Enabled == desired) continue;
                    if (desired && MissingDependency(all, BuildOf(record), record.Id, Requires(record)) is { } missing)
                        result = DependencyMissing(language, missing);
                    else
                        result = SetModEnabledCore(record, desired, reg, runningProcessChecker, language);
                    if (result.Ok) done.Add(record);
                }
                if (!result.Ok)
                {
                    // Do not re-enable a child after its prerequisite has been removed.
                    if (removed != 0)
                        return new(false, Loc(language,
                            $"已卸载 {removed} 项，其余操作已停止。", $"已解除安裝 {removed} 項，其餘操作已停止。",
                            $"Removed {removed} items. Remaining operations stopped.",
                            $"{removed} 件を削除し、残りの操作を中止しました。") + " " + result.Message);
                    foreach (var previous in done.AsEnumerable().Reverse())
                        if (!SetModEnabledCore(previous, enable != true, reg, runningProcessChecker, language).Ok)
                            return new(false, Loc(language,
                                "操作失败，部分 Mod 状态未恢复，请刷新并检查。", "操作失敗，部分 Mod 狀態未復原，請重新整理並檢查。",
                                "Some Mod states could not be restored. Refresh and check the list.",
                                "一部の Mod の状態を復元できませんでした。更新して確認してください。"));
                    return result;
                }
            }
            for (int i = 0; i < targets.Count; i++)
            {
                selection[i].Enabled = targets[i].Enabled;
                selection[i].DisabledFiles = targets[i].DisabledFiles;
            }
            return removed > 1 ? new(true, Loc(language,
                $"已卸载 {removed} 项。", $"已解除安裝 {removed} 項。",
                $"Uninstalled {removed} items.", $"{removed} 件をアンインストールしました。")) : result;
        }
    }
}
