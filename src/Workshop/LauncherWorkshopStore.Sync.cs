using System.IO;
using System.Net.Http;
using LauncherVI.Engine;

namespace LauncherVI;

internal sealed record ModSyncStep(ModTargetBuild Target, string Id, string Title, string Action,
    string Message, bool IsDependency, bool Enabled, WorkshopInstalledRecord? Source,
    WorkshopInstalledRecord? Existing, WorkshopItem? Package, IReadOnlyList<string> Dependencies)
{
    internal bool CanApply => Action != "skip";
}

internal sealed record ModSyncResult(ModSyncStep Step, bool Ok, string Message);

internal static partial class LauncherWorkshopStore
{
    private static string SyncChanged(string language) => Loc(language,
        "安装状态已改变，请重新预览。", "安裝狀態已變更，請重新預覽。",
        "Installation changed. Preview again.", "インストール状態が変わりました。再度プレビューしてください。");

    // A preview is read-only. Resolve each root independently, committing its additional
    // dependencies to the preview only when the complete chain is usable on this build.
    internal static IReadOnlyList<ModSyncStep> PlanModSync(IReadOnlyList<WorkshopInstalledRecord> selection,
        IReadOnlyList<ModTargetBuild> targets, IReadOnlyList<WorkshopItem> catalog, string language = "zh-CN",
        LauncherWorkshopRegistry? registry = null, bool allowNewerPackages = false)
    {
        if (selection.Count == 0 || targets.Count == 0) return [];
        var comparer = StringComparer.OrdinalIgnoreCase;
        var selected = selection.DistinctBy(r => r.Id, comparer).ToDictionary(r => r.Id, comparer);
        var packages = catalog.Where(i => i.Kind == "mod").DistinctBy(i => i.Id, comparer).ToDictionary(i => i.Id, comparer);
        var builds = LoadManualModTargets();
        var sourceBuild = builds.FirstOrDefault(b => selection.All(r => MatchesTargetBuild(r, b)));
        var reg = registry ?? LauncherWorkshopRegistry.Default();
        List<WorkshopInstalledRecord> records;
        lock (LauncherWorkshopRegistry.MutationGate) records = reg.ReadInventory();
        var source = new Dictionary<string, WorkshopInstalledRecord>(comparer);
        if (sourceBuild != null)
            foreach (var r in records.Where(r => MatchesTargetBuild(r, sourceBuild)))
                source.TryAdd(r.Id, r);
        var result = new List<ModSyncStep>();
        string Skip(string reason) => Loc(language, "跳过 · ", "略過 · ", "Skip · ", "スキップ · ") + reason;
        string incompatible = Loc(language, "不支持该构建", "不支援此組建", "Unsupported build", "非対応のビルド");
        string conflict = Loc(language, "目标文件冲突", "目標檔案衝突", "Destination file conflict", "コピー先のファイルが競合");
        string mismatch = Loc(language, "版本或来源不同，保留现有文件", "版本或來源不同，保留現有檔案",
            "Version or source differs. Existing files kept.", "バージョンまたは提供元が異なるため既存ファイルを保持");
        string same = Loc(language, "已同步", "已同步", "Already in sync", "同期済み");
        foreach (var target in targets.DistinctBy(t => LauncherWorkshopRegistry.NormalizePath(t.Directory), comparer))
        {
            var existing = records.Where(r => MatchesTargetBuild(r, target)).ToList();
            var done = new Dictionary<string, ModSyncStep>(comparer);
            var proxies = new Dictionary<string, WorkshopItem>(comparer);
            foreach (var root in selected.Values)
            {
                if (done.ContainsKey(root.Id)) continue;
                var pending = new Dictionary<string, ModSyncStep>(comparer);
                var planned = new Dictionary<string, WorkshopItem>(proxies, comparer);
                var path = new HashSet<string>(comparer);

                ModSyncStep Visit(string id)
                {
                    var src = source.GetValueOrDefault(id);
                    var prior = existing.FirstOrDefault(r => comparer.Equals(id, r.Id));
                    var item = packages.GetValueOrDefault(id);
                    bool automatic = !selected.TryGetValue(id, out var requested);
                    bool enabled = requested?.Enabled ?? true;
                    string title = item?.LocalizedTitle(language) ?? requested?.EffectiveDisplayName ?? src?.EffectiveDisplayName ?? id;
                    var deps = item != null ? ModDependencies(item, catalog) : src == null ? [] : Requires(src).ToList();
                    ModSyncStep Step(string action, string message) =>
                        new(target, id, title, action, message, automatic, enabled, src, prior, item, deps);
                    ModSyncStep Block(string reason) => Step("skip", Skip(reason));

                    if (sourceBuild == null || !builds.Contains(target) || selected.Count != selection.Count ||
                        (requested != null && (src == null || !SameInstall(requested, src) || GetModHealth(src) != ModHealth.Ready)))
                        return Block(SyncChanged(language));
                    if (src?.PackComponents != null || prior?.PackComponents != null || item?.Pack != null ||
                        (target.IsCustom && (item == null || !SupportsCustomMod(item) || src?.SourceType == "local")) ||
                        LauncherWorkshopRegistry.SameNormalizedPath(sourceBuild.Directory, target.Directory) ||
                        src?.InstallLayout == LauncherWorkshopCatalogParser.LayoutAppDataMods ||
                        item?.InstallLayout == LauncherWorkshopCatalogParser.LayoutAppDataMods ||
                        !SupportsWorkshopBuild(id, target) || LegacyExtraPending(id, target))
                        return Block(incompatible);
                    if (src?.SourceType == "local")
                    {
                        if (automatic || !comparer.Equals(sourceBuild.Repo, target.Repo) || item != null ||
                            ResolveDeployMode(src.InstallLayout, target.Repo, target.Directory) !=
                            ResolveDeployMode(src.InstallLayout, sourceBuild.Repo, sourceBuild.Directory))
                            return Block(Loc(language, "本地导入仅支持同仓库相同布局", "本機匯入僅支援同儲存庫相同配置",
                                "Local imports require the same repository and layout", "ローカル Mod は同じリポジトリと配置のみ対応"));
                    }
                    else
                    {
                        if (item == null || !item.TryPackage(out _) || item.PackageSha256 is not { Length: 64 } hash ||
                            !hash.All(Uri.IsHexDigit) || item.SizeBytes > MaxPackageBytes ||
                            !LauncherVersionRequirement.Allows(item.MinLauncherVersion) ||
                            (IsViseRuntime(id) && !IsViseRuntimePackage(item)) ||
                            !IsCompatibleWorkshopPackage(item))
                            return Block(incompatible);
                        if (src != null)
                        {
                            if (src.SourceType != "workshop" || src.InstallLayout != item.InstallLayout)
                                return Block(mismatch);
                            // Opting in allows a fresh install only. Never replace a target, accept
                            // a repack of the same version, or relax checks for another repository.
                            if (src.Version == item.Version)
                            {
                                if (!comparer.Equals(src.Sha256, hash)) return Block(mismatch);
                            }
                            else if (!allowNewerPackages || prior != null || !comparer.Equals(sourceBuild.Repo, target.Repo) ||
                                !CanUpdateMod(src, item) || IsModVersionSkipped?.Invoke(item.Id, item.Version) == true)
                                return Block(mismatch);
                        }
                    }

                    string action = "install";
                    if (prior != null)
                    {
                        if (src == null || prior.SourceType != src.SourceType || prior.Version != src.Version ||
                            !comparer.Equals(prior.Sha256, src.Sha256) || prior.InstallLayout != src.InstallLayout)
                            return Block(mismatch);
                        var health = GetModHealth(prior, verifyHashes: true);
                        if (health == ModHealth.Conflict || existing.Any(r => r != prior && Overlaps(prior, r)))
                            return Block(conflict);
                        if (health == ModHealth.Missing)
                            action = "repair";
                        else if (prior.Enabled == enabled)
                            return Block(same);
                        else action = enabled ? "enable" : "disable";
                        if (!enabled && prior.Enabled && (AffectedMods([prior], reg).Count != 0 ||
                            BlockingExtra([prior], language) != null))
                            return Block(Loc(language, "其他 Mod 正在使用", "其他 Mod 正在使用", "In use by other mods", "他の Mod が使用中"));
                    }
                    else if (item != null && ((IsViseRuntime(id) && !CanAddViseRuntime(target, item)) ||
                        WorkshopModConflict.Find(item, target, records, planned) != null))
                        return Block(conflict);

                    if (target.IsCustom && action == "repair") return Block(incompatible);
                    // Catalog eligibility governs new installs and toggles. A previously registered
                    // build can still use the same local repair as RepairMod, with no layout or state change.
                    if (item is { TargetRepos.Count: > 0 } && !item.TargetRepos.Contains(target.Repo, comparer) &&
                        !(action == "repair" && src != null && prior != null && prior.Enabled == enabled &&
                          comparer.Equals(sourceBuild.Repo, target.Repo) && prior.TargetVersion == target.Version &&
                          prior.TargetBuildId == target.BuildId &&
                          LauncherWorkshopRegistry.SameNormalizedPath(prior.InstalledPath, target.Directory) &&
                          LauncherWorkshopRegistry.SameNormalizedPath(src.InstalledPath, sourceBuild.Directory) &&
                          prior.Files.Count == src.Files.Count && prior.Files.All(f =>
                              prior.FileHashes.TryGetValue(f, out var hash) && hash == src.FileHashes.GetValueOrDefault(f))))
                        return Block(incompatible);

                    // Even a missing file can be owned by another package. The staged payload
                    // is checked again at commit time, including layouts that change per build.
                    if (prior == null && src != null && src.InstallLayout == LauncherWorkshopCatalogParser.LayoutModsDir &&
                        LauncherWorkshopRegistry.SameNormalizedPath(src.InstalledPath, sourceBuild.Directory) &&
                        (existing.Any(r => r.Files.Any(f => src.FileHashes.ContainsKey(f))) || src.Files.Any(f =>
                            !LauncherPaths.TryResolveInside(target.Directory, f, out string path) ||
                            LauncherPaths.HasReparsePoint(target.Directory, Path.GetDirectoryName(path)!) ||
                            Occupied(path) || (IsToggleablePlugin(f) && Occupied(path + DisabledSuffix)))))
                        return Block(conflict);

                    if (action != "disable")
                    {
                        foreach (var dep in deps)
                        {
                            if (done.TryGetValue(dep, out var approved) || pending.TryGetValue(dep, out approved))
                            {
                                if (approved.CanApply && approved.Enabled) continue;
                                if (approved.CanApply || MissingDependency(records, target, id, [dep]) != null)
                                    return Block(DependencyMissing(language, dep).Message);
                                continue;
                            }
                            if (MissingDependency(records, target, id, [dep]) == null) continue;
                            if (!path.Add(dep) || path.Count > 128 ||
                                (!selected.ContainsKey(dep) && existing.Any(r => comparer.Equals(dep, r.Id) && !r.Enabled)))
                                return Block(DependencyMissing(language, dep).Message);
                            var next = Visit(dep);
                            path.Remove(dep);
                            if (!next.CanApply || !next.Enabled) return Block(DependencyMissing(language, dep).Message);
                            pending.Add(dep, next);
                        }
                    }

                    string message = action switch
                    {
                        "repair" => Loc(language, "补齐缺失文件", "補齊遺失檔案", "Restore missing files", "不足ファイルを修復"),
                        "enable" => Loc(language, "启用", "啟用", "Enable", "有効化"),
                        "disable" => Loc(language, "禁用", "停用", "Disable", "無効化"),
                        "install" when src != null && item != null && src.Version != item.Version =>
                            Loc(language, "安装工坊新版", "安裝工坊新版", "Install newer Workshop version", "ワークショップの新版をインストール") +
                            $" · {src.Version} → {item.Version}",
                        _ => Loc(language, "安装", "安裝", "Install", "インストール") + " · " + (item?.Version ?? src?.Version)
                    };
                    if (action is "install" or "repair" && !enabled)
                        message += Loc(language, " · 禁用", " · 停用", " · Disabled", " · 無効");
                    else if (action == "repair" && prior?.Enabled == false)
                        message += Loc(language, " · 启用", " · 啟用", " · Enable", " · 有効化");
                    return Step(action, message);
                }

                path.Add(root.Id);
                var step = Visit(root.Id);
                if (step.CanApply)
                {
                    proxies = planned;
                    foreach (var child in pending.Values)
                    {
                        done.Add(child.Id, child);
                        result.Add(child);
                    }
                }
                done.Add(root.Id, step);
                result.Add(step);
            }
        }
        return result;
    }

    private sealed class SyncProgress(IProgress<(int Index, int Total, string Title, double Fraction)>? progress,
        int index, int total, string title) : IProgress<double>
    {
        public void Report(double value) => progress?.Report((index, total, title, Math.Clamp(value, 0, 1)));
    }

    // A user can skip the offered version while reviewing the plan or waiting for the download.
    private static bool SkippedUpgrade(ModSyncStep step) =>
        step.Action == "install" && step.Source is { } source && step.Package is { } package &&
        source.Version != package.Version && IsModVersionSkipped?.Invoke(step.Id, package.Version) == true;

    // Recheck the exact source, target build and ledger while holding the mutation gate,
    // including after the possibly long download. Never turn an install into an update.
    private static bool SyncCurrent(ModSyncStep step, IReadOnlyList<WorkshopInstalledRecord> records)
    {
        if (SkippedUpgrade(step)) return false;
        var builds = LoadManualModTargets();
        if (!builds.Contains(step.Target) || !LauncherPaths.TryResolveFileInside(step.Target.Directory, step.Target.FileName, out _))
            return false;
        if (step.Source is { } src && (!records.Any(r => SameInstall(r, src) && r.SourceType == src.SourceType &&
            r.InstallLayout == src.InstallLayout && GetModHealth(r) == ModHealth.Ready) ||
            !builds.Any(b => MatchesTargetBuild(src, b)))) return false;
        var targets = records.Where(r => MatchesTargetBuild(r, step.Target) &&
            r.Id.Equals(step.Id, StringComparison.OrdinalIgnoreCase)).ToArray();
        return step.Existing is not { } prior ? targets.Length == 0 :
            targets is [var current] && SameInstall(prior, current) && current.SourceType == prior.SourceType &&
            current.InstallLayout == prior.InstallLayout &&
            GetModHealth(current, verifyHashes: true) == (step.Action == "repair" ? ModHealth.Missing : ModHealth.Ready);
    }

    // ModsPane.Sync owns the exclusive PortOperation for this whole plan.
    internal static async Task<IReadOnlyList<ModSyncResult>> RunModSyncAsync(IReadOnlyList<ModSyncStep> plan,
        IProgress<(int Index, int Total, string Title, double Fraction)>? progress,
        CancellationToken cancellation, string language = "zh-CN", LauncherWorkshopRegistry? registry = null,
        HttpClient? httpClientOverride = null, Func<string, string?>? runningProcessChecker = null)
    {
        var reg = registry ?? LauncherWorkshopRegistry.Default();
        using var cache = DownloadPackageCache.BeginBatch();
        var jobs = plan.Where(s => s.CanApply).ToArray();
        var results = new List<ModSyncResult>();
        foreach (var step in jobs)
        {
            if (cancellation.IsCancellationRequested) break;
            var reporter = new SyncProgress(progress, results.Count + 1, jobs.Length, step.Title);
            reporter.Report(0);
            try
            {
                if (results.FirstOrDefault(r => !r.Ok && r.Step.Target == step.Target &&
                    step.Dependencies.Contains(r.Step.Id, StringComparer.OrdinalIgnoreCase)) is { } failed)
                    results.Add(new(step, false, DependencyMissing(language, failed.Step.Title).Message));
                else if (SkippedUpgrade(step))
                    results.Add(new(step, false, SyncChanged(language)));
                else if (step.Action == "install" && step.Package is { } item)
                {
                    var result = await SyncModUnderOperationAsync(item, [step.Target], [], reporter, cancellation,
                        reg, httpClientOverride, runningProcessChecker, language, sync: step).ConfigureAwait(false);
                    results.Add(new(step, result.Ok, result.Details.FirstOrDefault()?.Message ?? result.Summary));
                }
                else
                {
                    using var lease = AcquireRepoWriteLock == null ? null :
                        await AcquireRepoWriteLock(step.Target.Repo, cancellation).ConfigureAwait(false);
                    lock (LauncherWorkshopRegistry.MutationGate)
                    {
                        cancellation.ThrowIfCancellationRequested();
                        results.Add(ApplyLocal(step));
                    }
                }
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { break; }
            catch (Exception e) when (InventoryError(e) || e is HttpRequestException)
            {
                results.Add(new(step, false, e.Message));
            }
            reporter.Report(1);
        }
        return results;

        ModSyncResult ApplyLocal(ModSyncStep step)
        {
            var records = reg.ReadInventory();
            ModSyncResult Changed() => new(step, false, SyncChanged(language));
            if (!SyncCurrent(step, records)) return Changed();
            var target = step.Target;
            if (CheckRunningProcess(target.Directory, target.FileName, runningProcessChecker) is { Length: > 0 } proc)
                return new(step, false, FormatProcessLocked(language, target.Repo, proc));
            if (step.Enabled && MissingDependency(records, target, step.Id, step.Dependencies) is { } dep)
                return new(step, false, DependencyMissing(language, dep).Message);

            if (step.Action is "install" or "repair")
            {
                var build = LauncherInstalledBuilds.Find(target.Repo, target.Version, target.BuildId);
                if (build == null || !LauncherWorkshopRegistry.SameNormalizedPath(build.Directory, target.Directory) ||
                    !SupportsWorkshopBuild(step.Id, target) || LegacyExtraPending(step.Id, target) || step.Source is not { } src)
                    return Changed();
                var owners = records.Where(r => LauncherWorkshopRegistry.MatchesBuildPath(r.InstalledPath, target.Directory)).ToList();
                if (step.Existing is not { } prior)
                {
                    if (src.SourceType != "local" || src.Files.Any(f => !src.FileHashes.ContainsKey(f)) ||
                        GetModHealth(src, true) != ModHealth.Ready) return Changed();
                    var copy = MigrateSingleModRecord(src, build, target.Directory, reg, owners);
                    return new(step, copy.Ok, copy.Ok ? step.Message : SyncChanged(language));
                }
                if (owners.Any(o => !SameInstall(o, prior) && Overlaps(prior, o)) ||
                    !RestoreMissingFiles(src, prior, build).Ok) return Changed();
                CopyGeneratedConfigs(src, prior, owners);
                if (prior.Enabled == step.Enabled) return new(step, true, step.Message);
            }
            if (step.Existing == null) return Changed();
            var change = ChangeModsUnderWriteLocks([step.Existing], step.Enabled, null, reg, runningProcessChecker, language);
            return new(step, change.Ok, change.Message);
        }
    }
}
