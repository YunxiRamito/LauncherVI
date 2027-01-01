using System.IO;
using System.Text.Json;
using LauncherVI.Engine;

namespace LauncherVI;

internal enum ModHealth { Ready, Missing, Conflict }

internal sealed partial class LauncherWorkshopRegistry
{
    internal List<WorkshopInstalledRecord> ReadInventory() => LoadCore(strict: true);

    internal string InventoryStamp() => File.Exists(_filePath) ? LauncherWorkshopStore.ComputeFileSha256(_filePath) : "";

    internal void SaveRecovered(List<WorkshopInstalledRecord> records)
    {
        string backup = _filePath + ".pre-recovery.bak";
        if (!File.Exists(backup)) File.Copy(_filePath, backup, overwrite: false);
        SaveCore(records);
    }
}

internal static partial class LauncherWorkshopStore
{
    private static bool InventoryError(Exception e) => e is IOException or UnauthorizedAccessException or
        ArgumentException or NotSupportedException or InvalidOperationException or JsonException or InvalidDataException;

    private static bool Occupied(string path) => Path.Exists(path) || new FileInfo(path).LinkTarget is not null;

    private static bool IsNativeSetting(WorkshopInstalledRecord record, string rel) =>
        record.SourceType == "workshop" && NativePlugin(record.Id) is { } name &&
        WithoutVisePrefix(rel).Equals($"plugins/{name}.ini", StringComparison.OrdinalIgnoreCase);

    private static bool IsPersonalSetting(WorkshopInstalledRecord record, string rel) =>
        IsNativeSetting(record, rel) ||
        (IsViseRuntime(record.Id) && WithoutVisePrefix(rel).Equals("vise.ini", StringComparison.OrdinalIgnoreCase)) ||
        (record.Id.Equals(EmotesId, StringComparison.OrdinalIgnoreCase) &&
         WithoutVisePrefix(rel).Equals("plugins/vi-emotes-pose.ini", StringComparison.OrdinalIgnoreCase));

    // The fast UI path never hashes large audio banks. Recovery always verifies every byte.
    internal static ModHealth GetModHealth(WorkshopInstalledRecord record, bool verifyHashes = false)
    {
        try { return InspectInventory(record, verifyHashes, requireExact: false); }
        catch (Exception e) when (InventoryError(e)) { return ModHealth.Conflict; }
    }

    private static ModHealth InspectInventory(WorkshopInstalledRecord record, bool verifyHashes, bool requireExact)
    {
        string root = record.InstalledPath;
        if (record.Kind != "mod" || !Path.IsPathFullyQualified(root)) return ModHealth.Conflict;
        if (!Directory.Exists(root) || record.Files.Count == 0) return ModHealth.Missing;
        if ((record.PackLayout is not null || record.PackComponents is not null) &&
            (WorkshopPack.IsUrsaLayout(record.PackLayout) || record.DisabledFiles.Count != 0 || record.Files.Any(IsToggleablePlugin)) &&
            !ValidPackInventory(record)) return ModHealth.Conflict;
        if (IsXboxTrigger(record.Id)) return ValidTriggerRecord(record) ? ModHealth.Ready : ModHealth.Conflict;
        var status = ModHealth.Ready;
        HashSet<string>? configs = null;
        var checkedParents = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in record.Files)
        {
            if (string.IsNullOrWhiteSpace(raw)) return ModHealth.Conflict;
            string rel = raw.Replace('\\', '/');
            bool entry = IsToggleablePlugin(rel);
            bool disabled = record.DisabledFiles.Contains(rel + DisabledSuffix, StringComparer.OrdinalIgnoreCase);
            if (!LocalModMigration.SafeRelative(rel) || disabled != (entry && !record.Enabled) ||
                !LauncherPaths.TryResolveInside(root, rel, out string path))
                return ModHealth.Conflict;
            string parent = Path.GetDirectoryName(path)!;
            if (checkedParents.Add(parent) && LauncherPaths.HasReparsePoint(root, parent)) return ModHealth.Conflict;
            if (entry && Occupied(disabled ? path : path + DisabledSuffix)) return ModHealth.Conflict;
            if (disabled) path += DisabledSuffix;
            if (!File.Exists(path))
            {
                if (Occupied(path)) return ModHealth.Conflict;
                if (requireExact || !verifyHashes) return ModHealth.Missing;
                status = ModHealth.Missing;
                continue;
            }
            if (new FileInfo(path).LinkTarget != null) return ModHealth.Conflict;
            if (!verifyHashes) continue;
            if (!record.FileHashes.TryGetValue(rel, out var hash))
            {
                if (requireExact || ProtectedViseRecord(record)) return ModHealth.Conflict;
                continue;
            }
            // A new copy may only be adopted from an exact source. The two
            // generated tables are mutable only in an already-owned installation.
            if (!requireExact && OwnedUrsaMergedTable(record, rel)) continue;
            if (hash.Equals(ComputeFileSha256(path), StringComparison.OrdinalIgnoreCase)) continue;
            if (requireExact || entry || (!IsPersonalSetting(record, rel) &&
                !(configs ??= ModMenu.ModifiedConfigs(record)).Contains(rel))) return ModHealth.Conflict;
        }
        return status;
    }

    // Earlier launchers copied files but moved their registry entry. Do not infer ownership
    // from file names. Only consider intact registered builds of the same repository and
    // complete manifests with matching hashes. Never modify a build during this pass.
    internal static int RecoverModRecords(LauncherWorkshopRegistry? registry = null)
    {
        var reg = registry ?? LauncherWorkshopRegistry.Default();
        try
        {
            // Large packages can contain hundreds of audio files. Keep the UI and
            // installation gate available while hashing, then commit only a current snapshot.
            string stamp;
            List<WorkshopInstalledRecord> records;
            lock (LauncherWorkshopRegistry.MutationGate)
            {
                stamp = reg.InventoryStamp();
                records = reg.ReadInventory();
            }
            int before = records.Count;
            var builds = LauncherInstalledBuilds.Load();
            if (builds.Count == 0) return 0;
            var buildStamp = JsonSerializer.Serialize(builds);
            InspectBuilds(records, builds);
            if (records.Count == before) return 0;
            lock (LauncherWorkshopRegistry.MutationGate)
            {
                if (stamp != reg.InventoryStamp() || buildStamp != JsonSerializer.Serialize(LauncherInstalledBuilds.Load()))
                    return 0;
                reg.SaveRecovered(records);
                return records.Count - before;
            }
        }
        catch (Exception e) when (InventoryError(e))
        {
            LauncherLog.Write("workshop", $"Inventory recovery deferred ({e.GetType().Name}).");
            return 0;
        }
    }

    private static void InspectBuilds(List<WorkshopInstalledRecord> records, IReadOnlyList<InstalledBuild> builds)
    {
        var originals = records.Where(r => r.Kind == "mod" && r.Files.Count != 0 &&
            r.InstallLayout != LauncherWorkshopCatalogParser.LayoutAppDataMods && !IsXboxTrigger(r.Id) &&
            r.Files.Count == r.FileHashes.Count && r.Files.All(f => !string.IsNullOrEmpty(f) &&
            r.FileHashes.GetValueOrDefault(f) is { Length: 64 })).ToList();
        if (originals.Count == 0) return;
        foreach (var build in builds)
        {
            if (!Path.IsPathFullyQualified(build.Directory) || build.SizeBytes <= 0 ||
                !LauncherPaths.TryResolveFileInside(build.Directory, build.FileName, out var exe) ||
                new FileInfo(exe).Length != build.SizeBytes) continue;
            var target = new ModTargetBuild(build.Repo, build.Version, build.BuildId, build.Directory, build.FileName);
            var owners = records.Where(r => LauncherWorkshopRegistry.MatchesBuildPath(
                r.InstalledPath, build.Directory)).ToList();
            var detected = new List<WorkshopInstalledRecord>();
            foreach (var source in originals.Where(r => build.Repo.Equals(r.TargetRepo, StringComparison.OrdinalIgnoreCase)))
            {
                if (!SupportsWorkshopBuild(source.Id, target) ||
                    (source.Id == EmotesId && build.Extras?.ContainsKey(EmotesExtra) == true) ||
                    owners.Any(r => r.Id.Equals(source.Id, StringComparison.OrdinalIgnoreCase))) continue;
                var copy = CloneRecord(source);
                copy.InstalledPath = build.Directory;
                copy.TargetVersion = build.Version;
                copy.TargetBuildId = build.BuildId;
                copy.InstallId = Guid.NewGuid().ToString("N");
                copy.InstalledAt = build.InstalledAt;
                try
                {
                    // The other build may have used a different on/off state. Verify the
                    // inferred state consistently for every entry, including the opposite slot.
                    if (copy.Files.FirstOrDefault(IsToggleablePlugin) is { } entry &&
                        LauncherPaths.TryResolveInside(copy.InstalledPath, entry, out var slot))
                    {
                        copy.Enabled = !File.Exists(slot + DisabledSuffix);
                        copy.DisabledFiles = copy.Enabled ? [] :
                            copy.Files.Where(IsToggleablePlugin).Select(f => f + DisabledSuffix).ToList();
                    }
                    if (InspectInventory(copy, verifyHashes: true, requireExact: true) == ModHealth.Ready)
                        detected.Add(copy);
                }
                catch (Exception e) when (InventoryError(e)) { /* Retain the original registry. */ }
            }

            // Ambiguous ownership must not let either uninstaller claim a shared path.
            foreach (var candidate in detected)
            {
                if (owners.Concat(detected).Any(other => other != candidate && Overlaps(candidate, other))) continue;
                if (owners.Any(r => r.Id.Equals(candidate.Id, StringComparison.OrdinalIgnoreCase))) continue;
                records.Add(candidate);
                owners.Add(candidate);
            }
        }
    }

    private static bool Overlaps(WorkshopInstalledRecord candidate, WorkshopInstalledRecord other)
    {
        if (other.Id.Equals(candidate.Id, StringComparison.OrdinalIgnoreCase))
            return other.Version != candidate.Version || other.Sha256 != candidate.Sha256 ||
                other.SourceType != candidate.SourceType || other.InstallLayout != candidate.InstallLayout ||
                !other.Files.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(candidate.Files);
        string prefix = LauncherWorkshopRegistry.SameNormalizedPath(other.InstalledPath, candidate.InstalledPath)
            ? "" : "mods/";
        return other.Files.Any(f => !string.IsNullOrEmpty(f) && candidate.FileHashes.ContainsKey(prefix + f.Replace('\\', '/')));
    }

    // Called only after a successful disk removal. Never drop records for shared,
    // still-present, re-registered, appdata or merely hidden builds.
    internal static int ForgetDeletedBuilds(string repo, string? version, IReadOnlyList<string> folders,
        LauncherWorkshopRegistry? registry = null)
    {
        if (folders.Count == 0) return 0;
        var reg = registry ?? LauncherWorkshopRegistry.Default();
        try
        {
            lock (LauncherWorkshopRegistry.MutationGate)
            {
                var remaining = LauncherInstalledBuilds.Load();
                var records = reg.ReadInventory();
                int removed = records.RemoveAll(r => r.Kind == "mod" &&
                    r.InstallLayout != LauncherWorkshopCatalogParser.LayoutAppDataMods &&
                    repo.Equals(r.TargetRepo, StringComparison.OrdinalIgnoreCase) &&
                    (string.IsNullOrEmpty(version) || version.Equals(r.TargetVersion, StringComparison.OrdinalIgnoreCase)) &&
                    Path.IsPathFullyQualified(r.InstalledPath) && !Path.Exists(r.InstalledPath) &&
                    folders.Any(folder => Path.IsPathFullyQualified(folder) && !Path.Exists(folder) &&
                        LauncherPaths.IsInside(folder, r.InstalledPath)) &&
                    !remaining.Any(b => LauncherWorkshopRegistry.MatchesBuildPath(r.InstalledPath, b.Directory)));
                if (removed != 0) reg.Save(records);
                return removed;
            }
        }
        catch (Exception e) when (InventoryError(e))
        {
            LauncherLog.Write("workshop", $"Could not update removed builds ({e.GetType().Name}).");
            return 0;
        }
    }

    // The original target manifest is the authority. Repair can only fill holes, never replace
    // files, move toggles or transfer ownership. Roll back just this invocation's new files.
    private static (bool Ok, string Warning, WorkshopInstalledRecord? Record) RestoreMissingFiles(
        WorkshopInstalledRecord source, WorkshopInstalledRecord prior, InstalledBuild build)
    {
        string reason = $"跳过 {prior.Id}：本地副本、路径或已有文件未通过校验。";
        if (prior.TargetVersion != build.Version || prior.TargetBuildId != build.BuildId ||
            !LauncherWorkshopRegistry.SameNormalizedPath(prior.InstalledPath, build.Directory) ||
            GetModHealth(prior, true) != ModHealth.Missing) return (false, reason, null);
        if (prior.Id == ViceHookId && ViceHookReserved(build.Directory)) return (false, reason, null);
        if (prior.Enabled && LoaderConflict(build.Directory, prior.Files))
            return (false, LoaderConflictMessage("zh-CN"), null);
        if (IsViseRuntime(prior.Id))
        {
            string? prefix = ViseRunnerPrefix(build.Directory, build.FileName);
            if (prefix == null || ViseCoreElsewhere(build.Directory, prefix) ||
                !prior.Files.Contains(prefix + "vise_core.dll", StringComparer.OrdinalIgnoreCase)) return (false, reason, null);
        }
        if (NeedsViceHookBridge(prior.Id) &&
            (HasStandaloneViceHook(build.Directory) || VisePrefix(build.Directory) is not { } location ||
             !LauncherPaths.TryResolveFileInside(build.Directory, location + "ViceHook.dll", out _)))
            return (false, reason, null);
        var plan = new List<(string From, string To, string Hash)>();
        var sourcePaths = source.Files.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var rel in prior.Files)
        {
            if (ProtectedViseRecord(prior) && !(IsViseRuntime(prior.Id)
                ? ViseRuntimeFiles.Contains(WithoutVisePrefix(rel), StringComparer.OrdinalIgnoreCase)
                : SafeVisePath(WithoutVisePrefix(rel), prior))) return (false, reason, null);
            string actual = prior.DisabledFiles.Contains(rel + DisabledSuffix, StringComparer.OrdinalIgnoreCase)
                ? rel + DisabledSuffix : rel;
            string path = Path.Combine(build.Directory, actual);
            if (File.Exists(path)) continue;
            string src = source.DisabledFiles.Contains(rel + DisabledSuffix, StringComparer.OrdinalIgnoreCase)
                ? rel + DisabledSuffix : rel;
            if (!sourcePaths.Contains(rel) || !prior.FileHashes.TryGetValue(rel, out var hash) ||
                hash != source.FileHashes.GetValueOrDefault(rel) ||
                !LauncherPaths.TryResolveFileInside(source.InstalledPath, src, out var from) ||
                !hash.Equals(ComputeFileSha256(from), StringComparison.OrdinalIgnoreCase)) return (false, reason, null);
            plan.Add((from, path, hash));
        }
        var created = new List<string>();
        bool complete = false;
        try
        {
            foreach (var file in plan)
            {
                var parent = Path.GetDirectoryName(file.To)!;
                if (LauncherPaths.HasReparsePoint(build.Directory, parent)) return (false, reason, null);
                Directory.CreateDirectory(parent);
                File.Copy(file.From, file.To, overwrite: false);
                created.Add(file.To);
                if (!file.Hash.Equals(ComputeFileSha256(file.To), StringComparison.OrdinalIgnoreCase)) return (false, reason, null);
            }
            if (GetModHealth(prior) != ModHealth.Ready) return (false, reason, null);
            complete = true;
            return (true, "", prior);
        }
        finally
        {
            if (!complete)
                foreach (string path in created)
                    if (LauncherPaths.TryResolveFileInside(build.Directory, path, out _)) File.Delete(path);
        }
    }

    internal static IReadOnlyList<WorkshopInstalledRecord> OrderForRepair(IEnumerable<WorkshopInstalledRecord> records) =>
        DependencyOrder(records) ?? records.ToList();

    internal static WorkshopOperationResult RepairMod(WorkshopInstalledRecord record, string language = "zh-CN",
        LauncherWorkshopRegistry? registry = null, Func<string, string?>? runningProcessChecker = null)
    {
        var reg = registry ?? LauncherWorkshopRegistry.Default();
        WorkshopOperationResult Denied() => new(false, Loc(language,
            "系统拒绝文件访问。请检查源目录的读取权限和目标目录的写入权限。",
            "系統拒絕檔案存取。請檢查來源目錄的讀取權限和目標目錄的寫入權限。",
            "File access denied. Check read access to the source and write access to the destination.",
            "ファイルへのアクセスが拒否されました。コピー元の読み取り権限とコピー先の書き込み権限を確認してください。"));
        WorkshopOperationResult unavailable = new(false, Loc(language,
            "没有完整的同版本副本或文件有冲突。请核对安装目录后通过工坊重装。",
            "沒有完整的同版本副本或檔案有衝突。請核對安裝目錄後透過工坊重新安裝。",
            "Matching files are unavailable or in conflict. Check the installation folder and reinstall from Workshop.",
            "同じバージョンのファイルが不足または競合しています。フォルダーを確認し、ワークショップから再インストールしてください。"));
        lock (LauncherWorkshopRegistry.MutationGate)
        {
            try
            {
                var current = reg.ReadInventory().FirstOrDefault(r => SameInstall(r, record));
                if (current == null || GetModHealth(current, true) != ModHealth.Missing) return unavailable;
                var build = LauncherInstalledBuilds.Find(current.TargetRepo, current.TargetVersion, current.TargetBuildId);
                if (build == null || !LauncherWorkshopRegistry.SameNormalizedPath(current.InstalledPath, build.Directory) ||
                    !LauncherPaths.TryResolveFileInside(build.Directory, build.FileName, out _)) return unavailable;
                if (current.Enabled && MissingDependency(reg.Load(), BuildOf(current), current.Id, Requires(current)) is { } dep)
                    return DependencyMissing(language, dep);
                if (CheckRunningProcess(build.Directory, build.FileName, runningProcessChecker) is { Length: > 0 } proc)
                    return new(false, FormatProcessLocked(language, build.Repo, proc), ProcessLocked: true);
                var result = MigrateModsOnRepoUpgrade(build, reg, runningProcessChecker,
                    new HashSet<string>(StringComparer.OrdinalIgnoreCase) { current.Id });
                if (result.MigratedCount != 1)
                {
                    return result.AccessDenied ? Denied() : unavailable;
                }
                return new(true, Loc(language, "已从本地副本修复。", "已從本機副本修復。",
                    "Repaired from local files.", "ローカルファイルから修復しました。"));
            }
            catch (Exception e) when (InventoryError(e))
            {
                LauncherLog.Write("workshop", $"Repair failed for {record.Id} ({e.GetType().Name}).");
                return e is UnauthorizedAccessException ? Denied() : unavailable;
            }
        }
    }
}
