using System.Net.Http;
using System.Text.RegularExpressions;
using LauncherVI.Engine;
using LauncherVI.Plugins;

namespace LauncherVI;

internal sealed record OrphanCompanionCandidate(
    string PluginId,
    string DisplayName,
    WorkshopInstalledRecord PluginRecord,
    IReadOnlyList<string> RemovedModNames);

/// <summary>
/// Pure WinUI-free helpers for Mod companion Launcher plugin version comparisons,
/// batch companion deduplication, and shared-reference-safe orphan detection on Mod uninstall.
/// </summary>
internal static partial class LauncherWorkshopStore
{
    internal sealed record CompanionHint(string ModId, string PluginId, string Message, string? TargetId);

    // Hints never add installation or removal dependencies. Only a verified catalog entry is actionable.
    internal static IEnumerable<CompanionHint> MissingCompanionHints(
        IEnumerable<WorkshopInstalledRecord> records, IReadOnlyList<WorkshopItem> catalog,
        IEnumerable<string> installedPluginIds, string language, Func<string, string, string> text)
    {
        const string radioId = "better-radio", quickId = "com.betterradio.quick";
        var mods = records.Where(m => m.Kind == "mod" && m.SourceType == "workshop").ToArray();
        if (mods.Length == 0) yield break;
        var installed = installedPluginIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var map = CaptureModCompanionMap(mods, catalog)
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
        // The original Better Radio listing predates companion declarations.
        if (mods.Any(m => m.Id.Equals(radioId, StringComparison.OrdinalIgnoreCase)))
            map.TryAdd(radioId, [quickId]);

        var missing = map.Values.SelectMany(ids => ids).Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(id => !installed.Contains(id))
            .Select(id => new WorkshopCompanionPlugin(id, false, new Dictionary<string, string>())).ToArray();
        var resolved = LauncherWorkshopCatalogParser.ResolveCompanionDeclarations(missing, null, catalog, [])
            .ToDictionary(item => item.Declaration.Id, StringComparer.OrdinalIgnoreCase);
        foreach (var (modId, ids) in map)
        foreach (var id in ids)
        {
            if (id.Equals(modId, StringComparison.OrdinalIgnoreCase) || !resolved.TryGetValue(id, out var item) ||
                item.UnavailableReason is "bundled" or "builtin") continue;
            bool radio = modId.Equals(radioId, StringComparison.OrdinalIgnoreCase) &&
                id.Equals(quickId, StringComparison.OrdinalIgnoreCase);
            string title = item.PluginItem?.LocalizedTitle(language) ?? (radio ? "Better Radio" : id);
            string message = string.Format(text("modsCompanionMissing", "未安装配套插件「{0}」"), title);
            if (!item.CanInstallOrUpdate)
                message = radio && item.UnavailableReason == "missing"
                    ? string.Format(text("modsCompanionPending", "未安装配套插件「{0}」，Mod 可独立使用。"), title)
                    : message + " · " + text("workshopCompanionUnavailable", "不可用");
            yield return new(modId, id, message, item.CanInstallOrUpdate ? item.PluginItem?.Id : null);
        }
    }

    // Companion declarations describe a relationship, not a minimum compatible version.
    // Only the exact pair confirmed by the author gets a version recommendation.
    internal static IEnumerable<(WorkshopItem Other, bool Recommended)> UpdateCompanions(
        WorkshopItem item, IReadOnlyList<WorkshopItem> catalog)
    {
        if (item.Kind is not ("plugin" or "mod")) yield break;
        foreach (var other in catalog.DistinctBy(x => x.Id, StringComparer.OrdinalIgnoreCase))
        {
            var mod = item.Kind == "mod" ? item : other;
            var plugin = item.Kind == "plugin" ? item : other;
            if (mod.Kind != "mod" || plugin.Kind != "plugin" || plugin.PackageMode == "builtin" ||
                !LauncherVersionRequirement.Allows(plugin.MinLauncherVersion) ||
                !other.TryPackage(out _) || !HostedDownloads.Digest(other.PackageSha256)) continue;
            bool radio = mod.Id == "better-radio" && plugin.Id == "com.betterradio.quick" &&
                mod.Version == "2.0.6" && plugin.Version == "2.4.0";
            if (radio || mod.CompanionPlugins.Any(c => c.Id.Equals(plugin.Id, StringComparison.OrdinalIgnoreCase)))
                yield return (other, radio);
        }
    }

    private static readonly Regex s_pluginVersion = new(
        @"^v?([0-9]+(?:\.[0-9]+){0,3})(?:[-.]?(alpha|beta|rc)[.-]?([0-9]*))?(?:\+[a-z0-9.-]+)?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    internal static bool HasPluginUpdate(string? installedVersion, string? catalogVersion)
    {
        if (string.IsNullOrWhiteSpace(catalogVersion))
            return false;
        if (string.IsNullOrWhiteSpace(installedVersion))
            return true;

        string currentRaw = installedVersion.Trim();
        string nextRaw = catalogVersion.Trim();
        if (string.Equals(currentRaw, nextRaw, StringComparison.OrdinalIgnoreCase))
            return false;

        int[]? current = ParseSortableVersion(currentRaw);
        int[]? next = ParseSortableVersion(nextRaw);
        if (current is not null && next is not null)
            return next.AsSpan().SequenceCompareTo(current) > 0;

        // Fall back to string inequality for non-standard opaque tags so updates are not missed.
        return !string.Equals(currentRaw, nextRaw, StringComparison.OrdinalIgnoreCase);
    }

    private static int[]? ParseSortableVersion(string? value)
    {
        if (value is not { Length: > 0 and <= 96 })
            return null;
        var match = s_pluginVersion.Match(value.Trim());
        if (!match.Success)
            return null;
        string[] parts = match.Groups[1].Value.Split('.');
        int[] numbers = new int[6];
        for (int i = 0; i < parts.Length; i++)
        {
            if (!int.TryParse(parts[i], out numbers[i]))
                return null;
        }
        numbers[4] = match.Groups[2].Value.ToLowerInvariant() switch
        {
            "alpha" => 0,
            "beta" => 1,
            "rc" => 2,
            _ => 3,
        };
        if (match.Groups[3].Length > 0 && !int.TryParse(match.Groups[3].Value, out numbers[5]))
            return null;
        return numbers;
    }

    /// <summary>
    /// Aggregates and deduplicates companion plugin declarations across multiple Mods
    /// (for batch install and batch update dialogs). If any Mod marks a companion as
    /// <c>required</c>, the merged declaration becomes <c>required</c>.
    /// </summary>
    internal static IReadOnlyList<ResolvedWorkshopCompanion> CollectBatchCompanions(
        IReadOnlyList<WorkshopItem> mods,
        IReadOnlyList<WorkshopItem> catalog,
        IReadOnlyList<WorkshopInstalledRecord> installedRecords,
        IReadOnlySet<string>? builtInPluginIds = null,
        IReadOnlyDictionary<string, string>? loadedPluginVersions = null,
        Version? currentLauncherVersion = null)
    {
        if (mods.Count == 0)
            return [];

        var mergedOrder = new List<string>();
        var mergedMap = new Dictionary<string, WorkshopCompanionPlugin>(StringComparer.OrdinalIgnoreCase);

        foreach (var mod in mods)
        {
            if (!string.Equals(mod.Kind, "mod", StringComparison.OrdinalIgnoreCase) || mod.CompanionPlugins.Count == 0)
                continue;
            foreach (var decl in mod.CompanionPlugins)
            {
                if (!LauncherWorkshopCatalogParser.IsValidExtensionId(decl.Id) ||
                    string.Equals(decl.Id, mod.Id, StringComparison.OrdinalIgnoreCase))
                    continue;

                if (mergedMap.TryGetValue(decl.Id, out var existing))
                {
                    bool required = existing.Required || decl.Required;
                    var reasons = existing.Reasons.Count > 0 ? existing.Reasons : decl.Reasons;
                    mergedMap[decl.Id] = new WorkshopCompanionPlugin(existing.Id, required, reasons);
                }
                else
                {
                    mergedOrder.Add(decl.Id);
                    mergedMap[decl.Id] = decl;
                }
            }
        }

        if (mergedOrder.Count == 0)
            return [];

        var declarations = mergedOrder.Select(id => mergedMap[id]).ToList();
        return LauncherWorkshopCatalogParser.ResolveCompanionDeclarations(
            declarations,
            excludeSelfId: null,
            catalog,
            installedRecords,
            builtInPluginIds,
            loadedPluginVersions,
            currentLauncherVersion);
    }

    /// <summary>
    /// Snapshots companion plugin IDs declared by the specified Mod records (from both persisted
    /// ledger metadata and the live catalog if available) BEFORE deleting those records.
    /// </summary>
    internal static IReadOnlyDictionary<string, IReadOnlyList<string>> CaptureModCompanionMap(
        IEnumerable<WorkshopInstalledRecord> records,
        IReadOnlyList<WorkshopItem>? catalog = null)
    {
        var result = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        var modsById = new Dictionary<string, WorkshopItem>(StringComparer.OrdinalIgnoreCase);
        if (catalog is not null)
        {
            foreach (var item in catalog)
            {
                if (string.Equals(item.Kind, "mod", StringComparison.OrdinalIgnoreCase) &&
                    !string.IsNullOrWhiteSpace(item.Id) &&
                    !modsById.ContainsKey(item.Id))
                {
                    modsById[item.Id] = item;
                }
            }
        }

        foreach (var rec in records)
        {
            if (!string.Equals(rec.Kind, "mod", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(rec.Id))
                continue;
            if (!result.TryGetValue(rec.Id, out var set))
            {
                set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                result[rec.Id] = set;
            }
            if (rec.CompanionPlugins is not null)
            {
                foreach (string cid in rec.CompanionPlugins)
                {
                    if (LauncherWorkshopCatalogParser.IsValidExtensionId(cid))
                        set.Add(cid);
                }
            }
            if (modsById.TryGetValue(rec.Id, out var catalogMod))
            {
                foreach (var comp in catalogMod.CompanionPlugins)
                {
                    if (LauncherWorkshopCatalogParser.IsValidExtensionId(comp.Id))
                        set.Add(comp.Id);
                }
            }
        }

        var finalMap = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in result)
        {
            if (pair.Value.Count > 0)
                finalMap[pair.Key] = pair.Value.ToList();
        }
        return finalMap;
    }

    /// <summary>
    /// Identifies Workshop-installed companion plugins that are safe to gently offer for removal
    /// after uninstalling one or more Mod builds:
    /// 1) Only triggers for Mods that now have ZERO remaining registered builds across all deployed repos;
    /// 2) Only includes companion plugins currently installed via Workshop ledger;
    /// 3) Excludes any companion still referenced by another still-installed Mod (via companionPlugins or dependencies);
    /// 4) Never suggests removing built-in plugins or bundled widgets.
    /// </summary>
    internal static IReadOnlyList<OrphanCompanionCandidate> FindOrphanCompanionsAfterModRemoval(
        IReadOnlyList<string> removedModIds,
        IReadOnlyList<WorkshopInstalledRecord> currentRecords,
        IReadOnlyList<WorkshopItem> catalog,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? removedModCompanionIds = null,
        IReadOnlySet<string>? builtInPluginIds = null,
        string language = "zh-CN")
    {
        if (removedModIds.Count == 0)
            return [];

        var remainingActiveMods = currentRecords
            .Where(r => string.Equals(r.Kind, "mod", StringComparison.OrdinalIgnoreCase))
            .ToList();

        var remainingActiveModIds = new HashSet<string>(
            remainingActiveMods.Select(r => r.Id),
            StringComparer.OrdinalIgnoreCase);

        var fullyRemovedModIds = removedModIds
            .Where(id => !string.IsNullOrWhiteSpace(id) && !remainingActiveModIds.Contains(id))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (fullyRemovedModIds.Count == 0)
            return [];

        var catalogMods = new Dictionary<string, WorkshopItem>(StringComparer.OrdinalIgnoreCase);
        var catalogPlugins = new Dictionary<string, WorkshopItem>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in catalog)
        {
            if (string.IsNullOrWhiteSpace(item.Id))
                continue;
            if (string.Equals(item.Kind, "mod", StringComparison.OrdinalIgnoreCase) && !catalogMods.ContainsKey(item.Id))
                catalogMods[item.Id] = item;
            else if (string.Equals(item.Kind, "plugin", StringComparison.OrdinalIgnoreCase) && !catalogPlugins.ContainsKey(item.Id))
                catalogPlugins[item.Id] = item;
        }

        // Collect all plugin IDs referenced by any STILL-INSTALLED Mod (companionPlugins or dependencies).
        var stillReferencedPluginIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var activeMod in remainingActiveMods)
        {
            if (activeMod.CompanionPlugins is not null)
            {
                foreach (string cid in activeMod.CompanionPlugins)
                {
                    if (!string.IsNullOrWhiteSpace(cid))
                        stillReferencedPluginIds.Add(cid);
                }
            }
            if (activeMod.Dependencies is not null)
            {
                foreach (string depId in activeMod.Dependencies)
                {
                    if (!string.IsNullOrWhiteSpace(depId))
                        stillReferencedPluginIds.Add(depId);
                }
            }
            if (catalogMods.TryGetValue(activeMod.Id, out var catMod))
            {
                foreach (var comp in catMod.CompanionPlugins)
                    stillReferencedPluginIds.Add(comp.Id);
                foreach (string depId in catMod.EffectiveDependencies)
                    stillReferencedPluginIds.Add(depId);
            }
        }

        // Collect candidate companion plugin IDs from the fully-removed Mods.
        var candidateOrder = new List<string>();
        var candidateSources = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

        void AddCandidate(string pluginId, string modName)
        {
            if (!LauncherWorkshopCatalogParser.IsValidExtensionId(pluginId))
                return;
            if (!candidateSources.TryGetValue(pluginId, out var modsList))
            {
                modsList = [];
                candidateSources[pluginId] = modsList;
                candidateOrder.Add(pluginId);
            }
            if (!modsList.Contains(modName, StringComparer.OrdinalIgnoreCase))
                modsList.Add(modName);
        }

        foreach (string modId in fullyRemovedModIds)
        {
            string modName = catalogMods.TryGetValue(modId, out var catMod)
                ? catMod.LocalizedTitle(language)
                : modId;

            if (catMod is not null)
            {
                foreach (var comp in catMod.CompanionPlugins)
                    AddCandidate(comp.Id, modName);
            }
            if (removedModCompanionIds is not null && removedModCompanionIds.TryGetValue(modId, out var persistedIds))
            {
                foreach (string cid in persistedIds)
                    AddCandidate(cid, modName);
            }
        }

        if (candidateOrder.Count == 0)
            return [];

        var installedPluginRecords = new Dictionary<string, WorkshopInstalledRecord>(StringComparer.OrdinalIgnoreCase);
        foreach (var rec in currentRecords)
        {
            if (string.Equals(rec.Kind, "plugin", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(rec.SourceType, "workshop", StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(rec.Id) &&
                !string.IsNullOrWhiteSpace(rec.InstalledPath) &&
                Directory.Exists(rec.InstalledPath) &&
                !installedPluginRecords.ContainsKey(rec.Id))
            {
                installedPluginRecords[rec.Id] = rec;
            }
        }

        var orphans = new List<OrphanCompanionCandidate>();
        foreach (string pluginId in candidateOrder)
        {
            if (IsBundledWidgetId(pluginId))
                continue;
            if (builtInPluginIds is not null && builtInPluginIds.Contains(pluginId))
                continue;
            if (stillReferencedPluginIds.Contains(pluginId))
                continue;
            if (!installedPluginRecords.TryGetValue(pluginId, out var pluginRecord))
                continue;

            if (catalogPlugins.TryGetValue(pluginId, out var catPlugin) &&
                string.Equals(catPlugin.PackageMode, "builtin", StringComparison.OrdinalIgnoreCase))
                continue;

            string displayName = catPlugin is not null
                ? catPlugin.LocalizedTitle(language)
                : pluginRecord.EffectiveDisplayName;

            orphans.Add(new OrphanCompanionCandidate(
                PluginId: pluginRecord.Id,
                DisplayName: displayName,
                PluginRecord: pluginRecord,
                RemovedModNames: candidateSources[pluginId]));
        }

        return orphans;
    }

    private static WorkshopOperationResult RepairChanged(string language) => new(false, Loc(language,
        "无法唯一确认原安装位置或版本，请刷新 Mod 列表后重试。",
        "無法唯一確認原安裝位置或版本，請重新整理 Mod 清單後再試。",
        "The original installation or version could not be identified. Refresh Mods and retry.",
        "元のインストール先またはバージョンを特定できません。Mod 一覧を更新して再試行してください。"));

    private static ModTargetBuild? RepairTarget(WorkshopInstalledRecord record)
    {
        var matches = LauncherInstalledBuilds.Load().Where(b =>
            b.Repo.Equals(record.TargetRepo, StringComparison.OrdinalIgnoreCase) &&
            b.Version == record.TargetVersion && b.BuildId == record.TargetBuildId).Take(2).ToArray();
        if (matches is not [var build] || !Path.IsPathFullyQualified(build.Directory) ||
            !LauncherPaths.TryResolveFileInside(build.Directory, build.FileName, out var exe) ||
            new FileInfo(exe).Length != build.SizeBytes)
            return null;
        var target = new ModTargetBuild(build.Repo, build.Version, build.BuildId, build.Directory, build.FileName);
        return MatchesTargetBuild(record, target) ? target : null;
    }

    /// <summary>
    /// Same-version redeploy / one-click repair: re-verifies local cache or re-downloads the verified
    /// package from the Workshop catalog and cleanly redeploys the Mod with preflight OS file-lock
    /// probing, full backup/rollback, preserved player configs, and preserved enabled/disabled state.
    /// </summary>
    internal static async Task<WorkshopOperationResult> RepairModRecordAsync(
        WorkshopInstalledRecord record,
        IReadOnlyList<WorkshopItem> catalog,
        IProgress<double>? progress = null,
        CancellationToken cancellation = default,
        LauncherWorkshopRegistry? registry = null,
        HttpClient? httpClientOverride = null,
        Func<string, string?>? runningProcessChecker = null,
        string language = "zh-CN")
    {
        cancellation.ThrowIfCancellationRequested();
        var reg = registry ?? LauncherWorkshopRegistry.Default();
        if (!string.Equals(record.Kind, "mod", StringComparison.OrdinalIgnoreCase))
            return new WorkshopOperationResult(false, Loc(language, "仅 Mod 支持重新部署或修复。", "僅 Mod 支援重新部署或修復。",
                "Only Mods support redeploy/repair.", "Mod のみ再配置・修復に対応しています。"));

        var matches = reg.FindAll("mod", record.Id).Where(r => LauncherWorkshopRegistry.MatchesModTarget(
            r, "mod", record.Id, record.TargetRepo, record.InstalledPath)).ToArray();
        if (matches is not [var current] || !SameInstall(current, record) ||
            ModInstallId(current) != ModInstallId(record) || current.SourceType != record.SourceType ||
            current.InstallLayout != record.InstallLayout || RepairTarget(current) is not { } targetBuild)
            return RepairChanged(language);
        if (current.SourceType != "workshop" || IsXboxTrigger(current.Id))
            return RepairMod(current, language, reg, runningProcessChecker);

        string? running = CheckRunningProcess(targetBuild.Directory, targetBuild.FileName, runningProcessChecker);
        if (!string.IsNullOrEmpty(running))
            return new WorkshopOperationResult(false, FormatProcessLocked(language, targetBuild.Repo, running),
                current.InstalledPath, current, ProcessLocked: true);

        string stagingDir = LauncherPaths.EnsureDir(Path.Combine(LauncherPaths.CacheDir, "workshop-staging"));
        string? stagedPackage = null;
        try
        {
            var catalogItem = string.Equals(current.SourceType, "workshop", StringComparison.OrdinalIgnoreCase)
                ? catalog.FirstOrDefault(i => string.Equals(i.Kind, "mod", StringComparison.OrdinalIgnoreCase) &&
                                              string.Equals(i.Id, current.Id, StringComparison.OrdinalIgnoreCase))
                : null;

            if (catalogItem is not null && catalogItem.Version == current.Version &&
                catalogItem.InstallLayout == current.InstallLayout &&
                catalogItem.PackageSha256 is { Length: 64 } hash && hash.All(Uri.IsHexDigit) &&
                (string.IsNullOrEmpty(current.Sha256) || hash.Equals(current.Sha256, StringComparison.OrdinalIgnoreCase)) &&
                (catalogItem.TargetRepos.Count == 0 || catalogItem.TargetRepos.Contains(current.TargetRepo, StringComparer.OrdinalIgnoreCase)) &&
                (!IsViseRuntime(current.Id) || IsViseRuntimePackage(catalogItem)) &&
                (!current.Id.Equals("community.leonidasub", StringComparison.OrdinalIgnoreCase) || IsLeonidaPackage(catalogItem)) &&
                catalogItem.TryPackage(out var uri) && LauncherVersionRequirement.Allows(catalogItem.MinLauncherVersion))
            {
                string fileName = LauncherPaths.SafeSegment(catalogItem.Id) + ".zip";
                string rawName = Path.GetFileName(uri!.AbsolutePath);
                if (catalogItem.PackageHosting.Length == 0 && !string.IsNullOrWhiteSpace(rawName) &&
                    rawName.IndexOfAny(Path.GetInvalidFileNameChars()) < 0)
                    fileName = rawName;

                stagedPackage = Path.Combine(stagingDir, $"repair-{Guid.NewGuid():N}-{fileName}");
                var (dlOk, dlErr, actualSha) = await DownloadItemAsync(
                    catalogItem, uri!, stagedPackage, progress, cancellation, httpClientOverride, language).ConfigureAwait(false);
                if (!dlOk)
                    return new WorkshopOperationResult(false, dlErr, current.InstalledPath, current);

                await AppendLeonidaSubAsync(catalogItem, stagedPackage, progress, cancellation, httpClientOverride, language)
                    .ConfigureAwait(false);

                cancellation.ThrowIfCancellationRequested();
                string displayName = catalogItem.LocalizedTitle(language);
                var deployRes = DeployModPackageToTarget(
                    packagePath: stagedPackage,
                    packageFileName: fileName,
                    packageSha256: actualSha,
                    id: catalogItem.Id,
                    displayName: displayName,
                    version: catalogItem.Version,
                    sourceType: "workshop",
                    installLayout: catalogItem.InstallLayout,
                    proxyFiles: catalogItem.EffectiveProxyFiles,
                    proxyMarker: catalogItem.ProxyMarker,
                    configPath: catalogItem.ConfigPath,
                    target: targetBuild,
                    registry: reg,
                    runningProcessChecker: runningProcessChecker,
                    language: language,
                    dependencies: ModDependencies(catalogItem, catalog),
                    repair: current, companions: catalogItem.CompanionPlugins);

                if (deployRes.Ok)
                {
                    progress?.Report(1.0);
                    return new WorkshopOperationResult(true, Loc(language,
                        $"已重新部署并修复「{displayName}」（v{catalogItem.Version}）。",
                        $"已重新部署並修復「{displayName}」（v{catalogItem.Version}）。",
                        $"Redeployed and repaired \"{displayName}\" (v{catalogItem.Version}).",
                        $"「{displayName}」（v{catalogItem.Version}）を再配置して修復しました。"),
                        deployRes.InstalledPath, deployRes.Record);
                }
                return deployRes;
            }

            // Offline / local fallback: try verified DownloadPackageCache by record SHA-256.
            if (current.Sha256 is { Length: 64 } && current.Sha256.All(Uri.IsHexDigit) &&
                !current.Id.Equals("community.leonidasub", StringComparison.OrdinalIgnoreCase))
            {
                using var lease = await DownloadPackageCache.AcquireAsync(current.Sha256, cancellation).ConfigureAwait(false);
                if (lease is not null)
                {
                    string fileName = LauncherPaths.SafeSegment(current.Id) + ".zip";
                    stagedPackage = Path.Combine(stagingDir, $"repair-cache-{Guid.NewGuid():N}-{fileName}");
                    if (await lease.RestoreAsync(stagedPackage, size: 0, cancellation, maxBytes: MaxPackageBytes).ConfigureAwait(false))
                    {
                        cancellation.ThrowIfCancellationRequested();
                        var deployRes = DeployModPackageToTarget(
                            packagePath: stagedPackage,
                            packageFileName: fileName,
                            packageSha256: current.Sha256,
                            id: current.Id,
                            displayName: current.EffectiveDisplayName,
                            version: current.Version,
                            sourceType: current.SourceType,
                            installLayout: current.InstallLayout,
                            proxyFiles: current.ProxyFiles,
                            proxyMarker: current.ProxyMarker,
                            configPath: current.ConfigPath,
                            target: targetBuild,
                            registry: reg,
                            runningProcessChecker: runningProcessChecker,
                            language: language,
                            dependencies: Requires(current).ToArray(),
                            repair: current);
                        if (deployRes.Ok)
                        {
                            progress?.Report(1.0);
                            return new WorkshopOperationResult(true, Loc(language,
                                $"已从本地校验缓存重新部署并修复「{current.EffectiveDisplayName}」。",
                                $"已從本機驗證快取重新部署並修復「{current.EffectiveDisplayName}」。",
                                $"Redeployed and repaired \"{current.EffectiveDisplayName}\" from verified local cache.",
                                $"検証済みローカルキャッシュから「{current.EffectiveDisplayName}」を再配置して修復しました。"),
                                deployRes.InstalledPath, deployRes.Record);
                        }
                        return deployRes;
                    }
                }
            }

            // Final fallback: local cross-build file repair for missing files.
            return RepairMod(current, language, reg, runningProcessChecker);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException or UnauthorizedAccessException)
        {
            LauncherLog.Write("workshop", $"RepairModRecordAsync failed for {record.Id}: {error.Message}");
            return new WorkshopOperationResult(false, Loc(language,
                $"修复失败：{error.Message}",
                $"修復失敗：{error.Message}",
                $"Repair failed: {error.Message}",
                $"修復に失敗しました：{error.Message}"), current.InstalledPath, current);
        }
        finally
        {
            if (!string.IsNullOrEmpty(stagedPackage))
            {
                try { if (File.Exists(stagedPackage)) File.Delete(stagedPackage); } catch { }
            }
        }
    }

    // A plugin can only repair the exact Workshop installation approved in the host dialog.
    internal static async Task<(bool Ok, string Message)> RepairModByIdAsync(
        ModBridgeSnapshot expected, CancellationToken cancellation,
        IReadOnlyList<WorkshopItem> catalogOverride, string language = "zh-CN",
        LauncherWorkshopRegistry? registry = null, HttpClient? httpClientOverride = null,
        Func<string, string?>? runningProcessChecker = null)
    {
        cancellation.ThrowIfCancellationRequested();
        var reg = registry ?? LauncherWorkshopRegistry.Default();
        var candidates = reg.FindAll("mod", expected.ModId).Where(r =>
            r.TargetRepo.Equals(expected.SelectedRepository, StringComparison.OrdinalIgnoreCase) &&
            r.TargetVersion == expected.SelectedVersion && r.TargetBuildId == expected.BuildId).ToArray();
        if (candidates is not [var target] || target.SourceType != "workshop" || IsXboxTrigger(target.Id) ||
            !expected.CanRepair || expected.Busy || expected.IsGameRunning ||
            target.Version != expected.InstalledVersion || target.Enabled != expected.EnabledInSelectedRepo ||
            ModInstallId(target) != expected.InstallId || RepairTarget(target) is not { } build ||
            !LauncherWorkshopRegistry.SameNormalizedPath(expected.InstallPath, target.InstalledPath) ||
            !LauncherWorkshopRegistry.SameNormalizedPath(expected.SelectedBuildDirectory, build.Directory))
            return (false, RepairChanged(language).Message);

        var result = await RepairModRecordAsync(target, catalogOverride, cancellation: cancellation,
            registry: reg, httpClientOverride: httpClientOverride, runningProcessChecker: runningProcessChecker,
            language: language).ConfigureAwait(false);
        return (result.Ok, result.Message);
    }
}
