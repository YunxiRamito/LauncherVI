using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using LauncherVI.Engine;

namespace LauncherVI;
/// <summary>升级时把已登记的 Mod 迁到同一仓库的新构建（纯搬迁自 LauncherWorkshopStore.cs）。</summary>
internal static partial class LauncherWorkshopStore
{
    // Path ownership must still block overwrites when a directory has been reused. It is
    // not sufficient evidence that a mod belongs to the currently selected build, though.
    internal static bool MatchesDeploymentBuild(WorkshopInstalledRecord record, ModTargetBuild target)
    {
        if (record.PackComponents != null || record.PackLayout != null) return MatchesPackTarget(record, target);
        return MatchesTargetBuild(record, target) &&
            (record.InstallLayout == LauncherWorkshopCatalogParser.LayoutAppDataMods ||
                record.TargetVersion == target.Version && record.TargetBuildId == target.BuildId);
    }

    internal static bool SupportsDeploymentCopy(WorkshopInstalledRecord source, ModTargetBuild target,
        IReadOnlyList<ModTargetBuild> builds) =>
        source.PackComponents == null && source.PackLayout == null &&
        source.InstallLayout != LauncherWorkshopCatalogParser.LayoutAppDataMods &&
        source.TargetRepo.Equals(target.Repo, StringComparison.OrdinalIgnoreCase) &&
        !MatchesTargetBuild(source, target) && builds.Any(b => MatchesDeploymentBuild(source, b)) &&
        SupportsWorkshopBuild(source.Id, target) && !LegacyExtraPending(source.Id, target) &&
        (!IsXboxTrigger(source.Id) || CanInstallXboxTrigger(target)) &&
        (!IsViseRuntime(source.Id) || (ViseRunnerPrefix(target.Directory, target.FileName) != null &&
            !ViseCoreElsewhere(target.Directory, null) && !HasStandaloneViceHook(target.Directory)));

    // An empty profile is intentional too. Never assemble a default from unrelated old builds.
    internal static string? PreferredModDirectory(InstalledBuild target, string? lastUsed,
        IReadOnlyList<InstalledBuild> builds)
    {
        return builds.Where(b => b.Repo.Equals(target.Repo, StringComparison.OrdinalIgnoreCase) &&
                !LauncherWorkshopRegistry.SameNormalizedPath(b.Directory, target.Directory) &&
                LauncherPaths.TryResolveFileInside(b.Directory, b.FileName, out _))
            .OrderByDescending(b => LauncherWorkshopRegistry.SameNormalizedPath(b.Directory, lastUsed))
            .ThenByDescending(b => DateTimeOffset.TryParse(b.InstalledAt, out var when) ? when : DateTimeOffset.MinValue)
            .Select(b => b.Directory).FirstOrDefault();
    }

    internal static ModMigrationSummary MigrateDefaultMods(InstalledBuild target, string? lastUsed,
        IReadOnlySet<string>? excludedIds, IReadOnlySet<string>? chosen)
    {
        var preferred = PreferredModDirectory(target, lastUsed, LauncherInstalledBuilds.Load());
        var registry = LauncherWorkshopRegistry.Default();
        var sources = DefaultModSources(target, preferred, registry.ReadInventory(), excludedIds, chosen);
        return MigrateModsOnRepoUpgrade(target, registry, sources: sources);
    }

    internal static Dictionary<string, WorkshopInstalledRecord> DefaultModSources(InstalledBuild target,
        string? preferred, IEnumerable<WorkshopInstalledRecord> records, IReadOnlySet<string>? excludedIds,
        IReadOnlySet<string>? chosen) =>
        records.Where(r => r.Kind == "mod" &&
                r.TargetRepo.Equals(target.Repo, StringComparison.OrdinalIgnoreCase) &&
                !LauncherWorkshopRegistry.MatchesBuildPath(r.InstalledPath, target.Directory) &&
                excludedIds?.Contains(r.Id) != true &&
                (LauncherWorkshopRegistry.MatchesBuildPath(r.InstalledPath, preferred) || chosen?.Contains("mod:" + r.Id) == true))
            .OrderByDescending(r => LauncherWorkshopRegistry.MatchesBuildPath(r.InstalledPath, preferred))
            .ThenByDescending(r => r.InstalledAt, StringComparer.OrdinalIgnoreCase)
            .DistinctBy(r => r.Id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(r => r.Id, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Automatically migrates tracked Workshop &amp; local Mods from older builds of the SAME repository
    /// when a new version/build is deployed, preserving enabled/disabled state and proxy DLL conflict protection.
    /// Never throws into repository installation if an individual file is locked or missing.
    /// </summary>
    internal static ModMigrationSummary MigrateModsOnRepoUpgrade(
        InstalledBuild newBuild,
        LauncherWorkshopRegistry? registry = null,
        Func<string, string?>? runningProcessChecker = null,
        IReadOnlySet<string>? selectedIds = null, IReadOnlySet<string>? excludedIds = null,
        IReadOnlyDictionary<string, WorkshopInstalledRecord>? sources = null)
    {
        lock (LauncherWorkshopRegistry.MutationGate)
            return MigrateUnderLock(newBuild, registry, runningProcessChecker, selectedIds, excludedIds, sources);
    }

    private static ModMigrationSummary MigrateUnderLock(InstalledBuild newBuild, LauncherWorkshopRegistry? registry,
        Func<string, string?>? runningProcessChecker, IReadOnlySet<string>? selectedIds, IReadOnlySet<string>? excludedIds,
        IReadOnlyDictionary<string, WorkshopInstalledRecord>? sources)
    {
        if (string.IsNullOrWhiteSpace(newBuild.Repo) ||
            string.IsNullOrWhiteSpace(newBuild.Directory) ||
            !Directory.Exists(newBuild.Directory))
        {
            return new ModMigrationSummary(0, 0, [], []);
        }

        var reg = registry ?? LauncherWorkshopRegistry.Default();
        var inventory = reg.ReadInventory();
        var repoMods = inventory.Where(r => r.Kind == "mod" &&
            r.TargetRepo.Equals(newBuild.Repo, StringComparison.OrdinalIgnoreCase) &&
            (selectedIds == null || selectedIds.Contains(r.Id)) && excludedIds?.Contains(r.Id) != true &&
            (sources == null || sources.ContainsKey(r.Id))).ToList();
        if (repoMods.Count == 0 && sources is not { Count: > 0 })
            return new ModMigrationSummary(0, 0, [], []);

        string newDirFull = LauncherWorkshopRegistry.NormalizePath(newBuild.Directory);
        var owners = inventory.Where(r => LauncherWorkshopRegistry.MatchesBuildPath(r.InstalledPath, newDirFull)).ToList();
        var migratedNames = new List<string>();
        var configs = new ModConfigTransfer();
        var warnings = new List<string>();
        int migrated = 0;
        int skipped = 0;
        bool accessDenied = false;

        string? lockedProc = CheckRunningProcess(newDirFull, newBuild.FileName, runningProcessChecker);
        if (!string.IsNullOrEmpty(lockedProc))
        {
            string warn = $"跳过迁移 {newBuild.Repo} 的 Mod：检测到进程 {lockedProc} 正在运行。";
            LauncherLog.Write("workshop", warn);
            warnings.Add(warn);
            return new ModMigrationSummary(0, repoMods.DistinctBy(r => r.Id, StringComparer.OrdinalIgnoreCase).Count(), migratedNames, warnings);
        }

        // A missing installation is repairable. Preserve the target's version, layout and toggle
        // state. Never let an unrelated build change those choices when a directory is recreated.
        var pending = new List<WorkshopInstalledRecord>();
        var repairs = new Dictionary<WorkshopInstalledRecord, WorkshopInstalledRecord>();
        if (sources != null)
            foreach (var id in selectedIds ?? sources.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase))
                if (!repoMods.Any(r => r.Id.Equals(id, StringComparison.OrdinalIgnoreCase)))
                {
                    skipped++;
                    warnings.Add($"跳过 {id}：所选来源已移除。");
                }
        foreach (var group in repoMods.GroupBy(r => r.Id, StringComparer.OrdinalIgnoreCase))
        {
            // Component layout, runtime copies and version pins are per build.
            if (group.Any(r => r.PackComponents != null))
            {
                skipped++;
                warnings.Add($"请在新构建的工坊中选择 {group.Key} 的模组包组件。");
                continue;
            }
            var existing = group.FirstOrDefault(r => LauncherWorkshopRegistry.MatchesBuildPath(r.InstalledPath, newDirFull));
            if (existing != null)
            {
                var health = GetModHealth(existing);
                if (health == ModHealth.Ready)
                {
                    if (sources != null) skipped++;
                    continue;
                }
                if (health == ModHealth.Conflict || IsXboxTrigger(existing.Id))
                {
                    skipped++;
                    warnings.Add($"跳过 {group.Key}：目标文件冲突，请检查安装目录。");
                    continue;
                }
            }
            var source = group.Where(r => r != existing &&
                (sources == null || (sources.TryGetValue(r.Id, out var approved) && SameInstall(approved, r) &&
                    ModInstallId(approved) == ModInstallId(r) && approved.SourceType == r.SourceType &&
                    approved.InstallLayout == r.InstallLayout)) &&
                (existing == null || (existing.Version == r.Version && existing.Sha256 == r.Sha256 &&
                    existing.SourceType == r.SourceType && existing.InstallLayout == r.InstallLayout)))
                .OrderByDescending(r => r.InstalledAt, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault(r => GetModHealth(r) == ModHealth.Ready);
            if (source == null)
            {
                skipped++;
                warnings.Add($"跳过 {group.Key}：没有完整的本地副本。");
                continue;
            }
            pending.Add(source);
            if (existing != null) repairs.Add(source, existing);
        }
        var destination = new ModTargetBuild(newBuild.Repo, newBuild.Version, newBuild.BuildId, newDirFull, newBuild.FileName);
        while (pending.Count > 0)
        {
            // Different old builds may supply each component. All edges now point to the new build.
            var sourceRec = pending.FirstOrDefault(child => !Requires(child).Any(id =>
                pending.Any(parent => parent.Id.Equals(id, StringComparison.OrdinalIgnoreCase))));
            if (sourceRec is null)
            {
                skipped += pending.Count;
                warnings.Add($"跳过循环依赖：{string.Join(", ", pending.Select(r => r.Id))}");
                break;
            }
            pending.Remove(sourceRec);
            if (!SupportsWorkshopBuild(sourceRec.Id, destination) || LegacyExtraPending(sourceRec.Id, destination))
            {
                skipped++;
                warnings.Add($"跳过 {sourceRec.Id}：目标版本不兼容或尚有旧组件未接管。");
                continue;
            }
            var prior = repairs.GetValueOrDefault(sourceRec);
            if (prior != null && owners.Any(r => r != prior && Overlaps(prior, r)))
            {
                skipped++;
                warnings.Add($"跳过 {sourceRec.Id}：目标构建存在其他归属。");
                continue;
            }
            if ((prior ?? sourceRec).Enabled && MissingDependency(reg.Load(), destination, sourceRec.Id, Requires(prior ?? sourceRec)) is { } missing)
            {
                skipped++;
                warnings.Add($"跳过 {sourceRec.Id}：目标构建中缺少可用的 {missing}。");
                continue;
            }

            // Each build owns its own stock SDL. Never copy or detach the source build's backup.
            if (IsXboxTrigger(sourceRec.Id))
            {
                try
                {
                    var target = new ModTargetBuild(newBuild.Repo, newBuild.Version, newBuild.BuildId, newDirFull, newBuild.FileName);
                    if (ValidTriggerRecord(sourceRec) && InstallXboxTrigger(target,
                        Path.Combine(sourceRec.InstalledPath, sourceRec.Enabled ? Sdl : TriggerDisabled),
                        sourceRec.EffectiveDisplayName, reg, "zh-CN", sourceRec.Enabled).Ok)
                    {
                        migrated++;
                        migratedNames.Add(sourceRec.EffectiveDisplayName);
                        continue;
                    }
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
                {
                    LauncherLog.Write("workshop", $"Xbox trigger migration failed: {error.Message}");
                }
                skipped++;
                warnings.Add($"跳过 {sourceRec.Id}，请检查源文件和新仓库的 SDL3.dll。");
                continue;
            }

            // appdata-mods lives outside version directories; just update version metadata.
            if (string.Equals(sourceRec.InstallLayout, LauncherWorkshopCatalogParser.LayoutAppDataMods, StringComparison.OrdinalIgnoreCase))
            {
                var updated = CloneRecord(sourceRec);
                updated.TargetVersion = newBuild.Version;
                updated.TargetBuildId = newBuild.BuildId;
                reg.ReplaceRecord(sourceRec, updated);
                continue;
            }

            try
            {
                // Package-owned settings travel with the regular copy plan. Count them only
                // after it commits, distinguishing files already present during repair.
                var tracked = ModMenu.AvailableConfigs(sourceRec)
                    .Where(f => sourceRec.Files.Contains(f, StringComparer.OrdinalIgnoreCase)).ToArray();
                int kept = prior == null ? 0 : tracked.Count(f =>
                    LauncherPaths.TryResolveFileInside(prior.InstalledPath, f, out _));
                var (ok, warnMsg, newRecord) = prior != null
                    ? RestoreMissingFiles(sourceRec, prior, newBuild)
                    : MigrateSingleModRecord(sourceRec, newBuild, newDirFull, reg, owners);
                if (ok && newRecord is not null)
                {
                    migrated++;
                    migratedNames.Add(newRecord.EffectiveDisplayName);
                    configs.Copied += tracked.Length - kept;
                    configs.Preserved += kept;
                    foreach (var error in CopyGeneratedConfigs(sourceRec, newRecord, owners, configs))
                    {
                        accessDenied |= error is UnauthorizedAccessException;
                        warnings.Add($"已迁移 {newRecord.Id}，但未能复制个人配置：{error.Message}");
                    }
                    LauncherLog.Write("workshop",
                        $"Migrated mod {newRecord.Id} ({(newRecord.Enabled ? "enabled" : "disabled")}) -> {newBuild.Repo} ({newBuild.Version})");
                }
                else
                {
                    skipped++;
                    if (!string.IsNullOrWhiteSpace(warnMsg))
                    {
                        warnings.Add(warnMsg);
                        LauncherLog.Write("workshop", warnMsg);
                    }
                }
            }
            catch (Exception error) when (InventoryError(error))
            {
                skipped++;
                accessDenied |= error is UnauthorizedAccessException;
                string warn = $"迁移 Mod {sourceRec.Id} 到 {newBuild.Repo} ({newBuild.Version}) 失败：{error.Message}";
                warnings.Add(warn);
                LauncherLog.Write("workshop", warn);
            }
        }

        return new ModMigrationSummary(migrated, skipped, migratedNames, warnings, accessDenied) { Configs = configs };
    }

    // Run only after registration. Player files never become uninstallable package files.
    private static List<Exception> CopyGeneratedConfigs(WorkshopInstalledRecord source,
        WorkshopInstalledRecord target, IReadOnlyList<WorkshopInstalledRecord> owners, ModConfigTransfer? counts = null)
    {
        counts ??= new();
        var errors = new List<Exception>();
        try
        {
            foreach (var (src, dst) in ModMenu.GeneratedConfigs(source, target))
            {
                if (src == null) { counts.Missing++; continue; }
                try
                {
                    string parent = Path.GetDirectoryName(dst)!;
                    if (LauncherPaths.HasReparsePoint(target.InstalledPath, parent))
                        throw new IOException("配置目标目录无效。");
                    if (LauncherPaths.TryResolveFileInside(target.InstalledPath, dst, out _))
                    {
                        counts.Preserved++;
                        continue;
                    }
                    if (Occupied(dst) || Occupied(dst + DisabledSuffix) || owners.Any(owner => owner.Files.Any(file =>
                            LauncherPaths.TryResolveInside(owner.InstalledPath, file, out var owned) &&
                            owned.Equals(dst, StringComparison.OrdinalIgnoreCase))))
                        throw new IOException("配置目标位置存在冲突。");
                    Directory.CreateDirectory(parent);
                    File.Copy(src, dst, overwrite: false);
                    counts.Copied++;
                }
                catch (Exception error) when (InventoryError(error)) { errors.Add(error); }
            }
        }
        catch (Exception error) when (InventoryError(error)) { errors.Add(error); }
        counts.Failed += errors.Count;
        foreach (var error in errors)
            LauncherLog.Write("workshop", $"未能复制 {target.Id} 的个人配置：{error.Message}");
        return errors;
    }

    private static (bool Ok, string Warning, WorkshopInstalledRecord? Record) MigrateSingleModRecord(
        WorkshopInstalledRecord sourceRec,
        InstalledBuild newBuild,
        string newDirFull, LauncherWorkshopRegistry reg, IReadOnlyList<WorkshopInstalledRecord> owners)
    {
        string oldRoot = Path.GetFullPath(sourceRec.InstalledPath);
        bool oldRootIsModsSubdir = string.Equals(
            Path.GetFileName(oldRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)),
            "mods",
            StringComparison.OrdinalIgnoreCase);

        bool targetUsesProxy = ShouldUseProxyLayout(sourceRec.InstallLayout, newBuild.Repo, newDirFull);
        bool runtime = IsViseRuntime(sourceRec.Id);
        bool vise = ProtectedViseRecord(sourceRec);
        string? prefix = runtime ? ViseRunnerPrefix(newDirFull, newBuild.FileName) : vise ? VisePrefix(newDirFull) : null;
        if (sourceRec.Id == ViceHookId && ViceHookReserved(newDirFull))
            return (false, "跳过独立 ViceHook，目标已有其他组件或手动停用的文件。", null);
        if (NeedsViceHookBridge(sourceRec.Id) &&
            (HasStandaloneViceHook(newDirFull) || !LauncherPaths.TryResolveFileInside(newDirFull, prefix + "ViceHook.dll", out _)))
            return (false, $"跳过 {sourceRec.Id}：请检查 VISE 兼容组件和独立 ViceHook 冲突。", null);
        if (runtime && (prefix is null || ViseCoreElsewhere(newDirFull, null)))
            return (false, $"跳过 {sourceRec.Id}：新构建已有 VISE 或无法确定游戏程序位置。", null);
        if (vise && prefix is null)
            return (false, $"跳过 {sourceRec.Id}：新版本中需要且只能有一份可用的 vise_core.dll。", null);

        // Build copy plan first so proxy conflicts abort cleanly before copying anything.
        var copyPlan = new List<(string SrcFull, string DstFull, string CanonicalRel, string ActualRel, bool IsDisabled, string Sha256)>();
        var disabledSet = new HashSet<string>(sourceRec.DisabledFiles, StringComparer.OrdinalIgnoreCase);
        var configs = ModMenu.ModifiedConfigs(sourceRec);

        foreach (string rawRel in sourceRec.Files)
        {
            if (string.IsNullOrWhiteSpace(rawRel))
                continue;
            string rel = rawRel.Replace('\\', '/').TrimStart('/');
            bool isProxy = IsProxyRelativePath(rel, sourceRec.ProxyFiles);
            if (isProxy && !targetUsesProxy)
                continue;

            bool isDisabled = !sourceRec.Enabled &&
                (disabledSet.Contains(rel + DisabledSuffix) ||
                 (!File.Exists(Path.Combine(oldRoot, rel.Replace('/', Path.DirectorySeparatorChar))) &&
                  File.Exists(Path.Combine(oldRoot, (rel + DisabledSuffix).Replace('/', Path.DirectorySeparatorChar)))));

            string srcRel = isDisabled ? rel + DisabledSuffix : rel;
            if (!LauncherPaths.TryResolveFileInside(oldRoot, srcRel.Replace('/', Path.DirectorySeparatorChar), out string srcFull))
                return (false, $"跳过 {sourceRec.Id}：源文件缺失。", null);

            string canonicalDestRel = oldRootIsModsSubdir && !rel.StartsWith("mods/", StringComparison.OrdinalIgnoreCase) && !isProxy
                ? "mods/" + rel
                : rel;
            if (vise)
            {
                string relative = WithoutVisePrefix(rel);
                if (!(runtime ? ViseRuntimeFiles.Contains(relative, StringComparer.OrdinalIgnoreCase) : SafeVisePath(relative, sourceRec)))
                    return (false, $"跳过 {sourceRec.Id}：无效的 VISE 文件位置。", null);
                canonicalDestRel = prefix + relative;
            }
            string actualDestRel = isDisabled ? canonicalDestRel + DisabledSuffix : canonicalDestRel;

            if (!LauncherPaths.TryResolveInside(newDirFull, actualDestRel.Replace('/', Path.DirectorySeparatorChar), out string dstFull) ||
                LauncherPaths.HasReparsePoint(newDirFull, Path.GetDirectoryName(dstFull) ?? newDirFull))
                return (false, $"跳过 {sourceRec.Id}：目标路径无效。", null);

            string fileSha = ComputeFileSha256(srcFull);
            if (sourceRec.FileHashes.TryGetValue(rel, out var original))
            {
                if (!fileSha.Equals(original, StringComparison.OrdinalIgnoreCase) &&
                    !configs.Contains(rel) && !IsPersonalSetting(sourceRec, rel))
                    return (false, $"跳过 {sourceRec.Id}：源文件已更改。", null);
                fileSha = original; // Preserve the vendor digest, including when copying player preferences.
            }
            else if (vise)
                return (false, $"跳过 {sourceRec.Id}：缺少源插件校验信息。", null);
            string active = Path.Combine(newDirFull, canonicalDestRel);
            if (Occupied(active) || Occupied(active + DisabledSuffix))
                return (false, $"跳过 {sourceRec.Id}：目标已有同名文件。", null);

            copyPlan.Add((srcFull, dstFull, canonicalDestRel, actualDestRel, isDisabled, fileSha));
        }

        if (copyPlan.Count == 0 || (vise && copyPlan.Count != sourceRec.Files.Count))
            return (false, $"迁移 Mod {sourceRec.Id} 时未找到可复制的已追踪文件。", null);

        if (LoaderConflict(newDirFull, copyPlan.Select(p => p.ActualRel)))
            return (false, $"跳过 {sourceRec.Id}：{LoaderConflictMessage("zh-CN")}", null);

        var migratedRec = CloneRecord(sourceRec);
        migratedRec.TargetVersion = newBuild.Version;
        migratedRec.TargetBuildId = newBuild.BuildId;
        migratedRec.InstalledPath = newDirFull;
        migratedRec.FileHashes = copyPlan.ToDictionary(p => p.CanonicalRel, p => p.Sha256, StringComparer.OrdinalIgnoreCase);
        migratedRec.Files = [.. migratedRec.FileHashes.Keys];
        migratedRec.DisabledFiles = copyPlan.Where(p => p.IsDisabled).Select(p => p.ActualRel).ToList();
        migratedRec.InstallId = Guid.NewGuid().ToString("N");
        migratedRec.InstalledAt = DateTimeOffset.UtcNow.ToString("O");
        if (owners.Any(o => Overlaps(migratedRec, o)))
            return (false, $"跳过 {sourceRec.Id}：文件已有其他归属。", null);

        int created = 0;
        try
        {
            foreach (var entry in copyPlan)
            {
                string? parent = Path.GetDirectoryName(entry.DstFull);
                if (!string.IsNullOrEmpty(parent))
                    Directory.CreateDirectory(parent);
                File.Copy(entry.SrcFull, entry.DstFull, overwrite: false);
                created++;
            }
            reg.Upsert(migratedRec);
            return (true, string.Empty, migratedRec);
        }
        catch
        {
            foreach (var entry in copyPlan.Take(created))
                if (LauncherPaths.TryResolveFileInside(newDirFull, entry.DstFull, out _)) File.Delete(entry.DstFull);
            throw;
        }
    }

    private static WorkshopInstalledRecord CloneRecord(WorkshopInstalledRecord src) => new()
    {
        Id = src.Id,
        Kind = src.Kind,
        SourceType = src.SourceType,
        DisplayName = src.DisplayName,
        Version = src.Version,
        Sha256 = src.Sha256,
        TargetRepo = src.TargetRepo,
        TargetVersion = src.TargetVersion,
        TargetBuildId = src.TargetBuildId,
        InstalledPath = src.InstalledPath,
        Files = [.. src.Files],
        FileHashes = new Dictionary<string, string>(src.FileHashes, StringComparer.OrdinalIgnoreCase),
        PackLayout = src.PackLayout,
        PackTargetPrefix = src.PackTargetPrefix,
        PackComponents = src.PackComponents?.Select(c => c with { Files = [.. c.Files] }).ToList(),
        PlayerConfigs = src.PlayerConfigs is null ? null : [.. src.PlayerConfigs],
        Enabled = src.Enabled,
        DisabledFiles = [.. src.DisabledFiles],
        InstallLayout = src.InstallLayout,
        Dependencies = src.Dependencies is null ? null : [.. src.Dependencies],
        CompanionPlugins = src.CompanionPlugins is null ? null : [.. src.CompanionPlugins],
        ProxyFiles = [.. src.ProxyFiles],
        ProxyMarker = src.ProxyMarker,
        ConfigPath = src.ConfigPath,
        InstallId = src.InstallId,
        InstalledAt = src.InstalledAt,
    };
}
