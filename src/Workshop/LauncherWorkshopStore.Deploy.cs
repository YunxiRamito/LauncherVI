using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using LauncherVI.Engine;

namespace LauncherVI;
/// <summary>把 Mod 包部署到目标构建目录（纯搬迁自 LauncherWorkshopStore.cs）。</summary>
internal static partial class LauncherWorkshopStore
{
    private static bool IsViseEntry(string path, string folder, string extension) =>
        path.StartsWith(folder, StringComparison.OrdinalIgnoreCase) &&
        path.EndsWith(extension, StringComparison.OrdinalIgnoreCase) &&
        path.Length > folder.Length + extension.Length && path.LastIndexOf('/') == folder.Length - 1;

    private static bool IsViseScript(string path) =>
        path.StartsWith("scripts/", StringComparison.OrdinalIgnoreCase) &&
        path.EndsWith(".luau", StringComparison.OrdinalIgnoreCase);

    private static bool IsViseFolder(string path) =>
        path.StartsWith("plugins/", StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith("scripts/", StringComparison.OrdinalIgnoreCase);

    // Some upstream archives include a bin/ wrapper, installer commands and a
    // source tree. Only bin/scripts is an alternative payload, never arbitrary bin/.
    private static bool IsWrappedScript(string path) =>
        path.StartsWith("bin/scripts/", StringComparison.OrdinalIgnoreCase);

    private static string VisePayloadPath(string path) => IsWrappedScript(path) ? path[4..] : path;

    private static string[] ViseEntries(ZipArchive archive) => ViseEntries(archive.Entries
        .Where(e => e.Name.Length > 0).Select(e => e.FullName.Replace('\\', '/')).ToArray());

    private static string[] ViseEntries(string[] entries)
    {
        if (entries.Any(p => p.StartsWith("bin/plugins/", StringComparison.OrdinalIgnoreCase)) ||
            entries.Any(IsWrappedScript) && entries.Any(IsViseFolder))
            throw new InvalidDataException("Unsupported or mixed VISE package layout.");
        if (entries.Any(IsWrappedScript))
        {
            entries = entries.Select(VisePayloadPath).ToArray();
            if (!entries.Any(IsViseScript)) throw new InvalidDataException("Missing bin/scripts entry point.");
        }
        bool hasScripts = entries.Any(IsViseScript);
        if (entries.Any(n => n.StartsWith("mods/", StringComparison.OrdinalIgnoreCase)
            || n.StartsWith("proxy/", StringComparison.OrdinalIgnoreCase)))
        {
            if (hasScripts) throw new InvalidDataException("Mixed VISE and native layouts.");
            return [];
        }
        // Preserve the pre-script local ID when an ASI package gains Luau companions.
        var roots = entries.Where(n => IsViseEntry(n, "plugins/", ".asi")).ToArray();
        if (roots.Length == 0 && hasScripts)
        {
            roots = entries.Where(n => IsViseEntry(n, "scripts/", ".luau")).ToArray();
            if (roots.Length == 0) throw new InvalidDataException("Missing VISE script entry point.");
        }
        return roots.Select(n => n.ToLowerInvariant()).Order(StringComparer.Ordinal).ToArray();
    }

    private static string LocalZipLayout(ZipArchive archive, out string[] plugins, out List<string> proxies)
    {
        plugins = ViseEntries(archive);
        proxies = archive.Entries.Where(e => e.Name.Length != 0 &&
                e.FullName.Replace('\\', '/').TrimStart('/').StartsWith("proxy/", StringComparison.OrdinalIgnoreCase))
            .Select(e => e.Name).Where(n => !string.IsNullOrWhiteSpace(n)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (plugins.Length != 0) return LauncherWorkshopCatalogParser.LayoutVisePlugins;
        return proxies.Count != 0 ? LauncherWorkshopCatalogParser.LayoutAutoLarp : LauncherWorkshopCatalogParser.LayoutModsDir;
    }

    internal static bool IsLocalViseZip(string path) => LocalImportLayout(path) == LauncherWorkshopCatalogParser.LayoutVisePlugins;

    internal static string LocalImportLayout(string path)
    {
        const string normal = LauncherWorkshopCatalogParser.LayoutModsDir;
        if (!path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) return normal;
        try
        {
            if (new FileInfo(path).Length > MaxPackageBytes) return normal;
            using var archive = ZipFile.OpenRead(path);
            return LocalZipLayout(archive, out _, out _);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return normal; // Import will report the archive error.
        }
    }

    private static readonly string[] ViseLocations = ["", "bin/", "bin/vise/"];
    private const string ViseBundle = "vise-bundle.json";
    private static readonly string[] RequiredViseRuntimeFiles =
        ["xinput1_4.dll", "vise_core.dll", "ViceHook.dll", "vise.ini", "profiles/1.0.2.1.json", "profiles/natives.1.0.2.1.json"];
    private static readonly string[] ViseRuntimeFiles = [.. RequiredViseRuntimeFiles, ViseBundle];

    private static void ValidateViseBundle(ZipArchiveEntry entry, string version)
    {
        // VISE reads this manifest beside vise_core.dll. Its optional plugins
        // describe the upstream distribution and never authorize extra files.
        if (entry.Length is <= 0 or > 65536) throw new InvalidDataException("Invalid VISE manifest size.");
        try
        {
            using var input = entry.Open();
            byte[] bytes = new byte[(int)entry.Length];
            input.ReadExactly(bytes);
            if (input.ReadByte() != -1) throw new InvalidDataException("Invalid VISE manifest size.");
            using var document = JsonDocument.Parse(bytes);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("schema", out var schema) || schema.ValueKind != JsonValueKind.String ||
                !schema.ValueEquals("vise.bundle_manifest.v1") ||
                !root.TryGetProperty("version", out var value) || value.ValueKind != JsonValueKind.String ||
                !value.ValueEquals(version) || root.EnumerateObject().Count(p => p.NameEquals("version")) != 1)
                throw new InvalidDataException("Invalid VISE bundle version.");
        }
        catch (JsonException ex) { throw new InvalidDataException("Invalid VISE manifest.", ex); }
    }

    private static bool IsViseRuntime(string id) =>
        string.Equals(id, LauncherWorkshopCatalogParser.ViseRuntimeId, StringComparison.OrdinalIgnoreCase);

    internal static bool IsViseRuntimePackage(WorkshopItem item) =>
        IsViseRuntime(item.Id) && item.Kind == "mod" && item.PackageMode == "mod-package" &&
        item.InstallLayout == LauncherWorkshopCatalogParser.LayoutProxyRoot &&
        item.EffectiveProxyFiles.Contains("xinput1_4.dll", StringComparer.OrdinalIgnoreCase) &&
        item.PackageSha256 is { Length: 64 } hash && hash.All(Uri.IsHexDigit) &&
        item.TryPackage(out _);

    // Existing VODKA installations may host the core under bin/vise/. For new installs
    // the proxy must always sit beside the selected executable, never in a guessed folder.
    internal static string? VisePrefix(string root)
    {
        string? found = null;
        foreach (string prefix in ViseLocations)
        {
            if (!LauncherPaths.TryResolveFileInside(root, prefix + "vise_core.dll", out _)) continue;
            if (found is not null) return null;
            found = prefix;
        }
        return found;
    }

    private static string? ViseRunnerPrefix(string root, string fileName)
    {
        if (!fileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
            !LauncherPaths.TryResolveFileInside(root, fileName, out string exe)) return null;
        string dir = Path.GetDirectoryName(Path.GetRelativePath(root, exe)) ?? "";
        return dir.Length == 0 ? "" : dir.Equals("bin", StringComparison.OrdinalIgnoreCase) ? "bin/" : null;
    }

    private static bool ViseCoreElsewhere(string root, string? allowed, bool includeDisabled = true) =>
        ViseLocations.Any(prefix => prefix != allowed &&
            (Path.Exists(Path.Combine(root, prefix + "vise_core.dll")) ||
             includeDisabled && Path.Exists(Path.Combine(root, prefix + "vise_core.dll" + DisabledSuffix))));

    private static readonly string[] StandaloneViceHookPaths = ["mods/ViceHook.dll", "bin/mods/ViceHook.dll"];

    private static bool HasStandaloneViceHook(string root) =>
        StandaloneViceHookPaths.Any(path => Path.Exists(Path.Combine(root, path)));

    // Check final destinations, including legacy bundles with a different Mod ID.
    // ViceHook.dll beside vise_core.dll is VISE's own bridge. Disabled files do not load.
    private static bool LoaderConflict(string root, IEnumerable<string> activePaths)
    {
        bool standalone = false, core = false;
        foreach (string path in activePaths)
        {
            if (!path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) continue;
            string rel = path.Replace('\\', '/');
            standalone |= StandaloneViceHookPaths.Contains(rel, StringComparer.OrdinalIgnoreCase);
            core |= rel.EndsWith("vise_core.dll", StringComparison.OrdinalIgnoreCase) &&
                ViseLocations.Any(prefix => rel.Equals(prefix + "vise_core.dll", StringComparison.OrdinalIgnoreCase));
        }
        return (standalone && (core || ViseCoreElsewhere(root, null, includeDisabled: false))) ||
            (core && HasStandaloneViceHook(root));
    }

    private static string LoaderConflictMessage(string language) => Loc(language,
        "VISE 与独立版 ViceHook 不能同时启用。请先禁用其中一个加载器。未修改文件。",
        "VISE 與獨立版 ViceHook 不能同時啟用。請先停用其中一個載入器。未修改檔案。",
        "VISE and standalone ViceHook cannot run together. Disable one loader first. No files were changed.",
        "VISE と単体版 ViceHook は同時に使用できません。先に一方を無効にしてください。ファイルは変更していません。");

    internal static bool CanAddViseRuntime(ModTargetBuild target, WorkshopItem runtime) =>
        IsViseRuntimePackage(runtime) && LauncherVersionRequirement.Allows(runtime.MinLauncherVersion) &&
        (runtime.TargetRepos.Count == 0 || runtime.TargetRepos.Contains(target.Repo, StringComparer.OrdinalIgnoreCase)) &&
        !HasStandaloneViceHook(target.Directory) && !ViseCoreElsewhere(target.Directory, null) &&
        ViseRunnerPrefix(target.Directory, target.FileName) is not null;

    private static string WithoutVisePrefix(string path) =>
        path.StartsWith("bin/vise/", StringComparison.OrdinalIgnoreCase) ? path[9..] :
        path.StartsWith("bin/", StringComparison.OrdinalIgnoreCase) ? path[4..] : path;

    private static bool ProtectedViseRecord(WorkshopInstalledRecord record) =>
        record.InstallLayout == LauncherWorkshopCatalogParser.LayoutVisePlugins || IsViseRuntime(record.Id);

    // VISE 0.9.x resolves these four wheel fonts from its root. No other ZIP gets root writes.
    private static bool HasWheelFonts(string sourceType, string id, string version, string sha256) =>
        sourceType == "workshop" && EmotesId.Equals(id, StringComparison.OrdinalIgnoreCase) && version == "2.0.1" &&
        "7812e1754d6a95b3b2e4d2173a0cd0e122dea43dd109e8db102c2d680005c652".Equals(sha256, StringComparison.OrdinalIgnoreCase);

    private static bool WheelFont(string path) => path is
        "vi_emotes/ui/fn/fonts/BurbankBigCondensed-Black.ttf" or "vi_emotes/ui/fn/fonts/burbanksmall-bold.ttf" or
        "vi_emotes/ui/fn/fonts/HeadingNow_76BoldItalic.otf" or "vi_emotes/ui/fn/fonts/HeadingNow_86BoldItalic.otf";

    private static bool SafeVisePath(string path, WorkshopInstalledRecord? owner = null) =>
        SafeVisePath(path, owner != null && HasWheelFonts(owner.SourceType, owner.Id, owner.Version, owner.Sha256));

    private static bool SafeVisePath(string path, bool wheelFonts) =>
        (IsViseFolder(path) || wheelFonts && WheelFont(path)) && LocalModMigration.SafeRelative(path) &&
        !path.EndsWith(DisabledSuffix, StringComparison.OrdinalIgnoreCase) &&
        (!IsToggleablePlugin(path) || Path.GetFileName(path).Length + DisabledSuffix.Length <= 255);

    // A menu may use either the deployed build paths or paths relative to the VISE core.
    // Require one convention for the entire menu and the same loader for all files.
    internal static string? ViseMenuPrefix(string root, string menu, IEnumerable<string> files)
    {
        if (VisePrefix(root) is not { } prefix) return null;
        bool Deployed(string path) => path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
            SafeVisePath(path[prefix.Length..]);
        if (!Deployed(menu.Replace('\\', '/'))) return null;
        if (files.All(Deployed)) return "";
        return files.All(file => SafeVisePath(file)) ? prefix : null;
    }

    private static bool ViseFileMatches(WorkshopInstalledRecord record, string relative, string fullPath) =>
        record.FileHashes.TryGetValue(relative, out string? hash) &&
        LauncherPaths.TryResolveFileInside(record.InstalledPath, fullPath, out string path) &&
        string.Equals(hash, ComputeFileSha256(path), StringComparison.OrdinalIgnoreCase);

    private static Task<WorkshopOperationResult> DeployModPackageToTargetAsync(
        CancellationToken cancellation,
        string packagePath,
        string packageFileName,
        string packageSha256,
        string id,
        string displayName,
        string version,
        string sourceType,
        string installLayout,
        IReadOnlyList<string> proxyFiles,
        string proxyMarker,
        string configPath,
        ModTargetBuild target,
        LauncherWorkshopRegistry registry,
        Func<string, string?>? runningProcessChecker,
        string language,
        LocalModMigration? migration = null,
        WorkshopModUpdate? update = null,
        IReadOnlyList<string>? dependencies = null, ModSyncStep? sync = null,
        WorkshopInstalledRecord? repair = null, IReadOnlyList<WorkshopCompanionPlugin>? companions = null,
        bool repoWriteHeld = false)
    {
        // Local migration already holds the gate around its shadow registry and
        // owns compensation for the entire selection. Never wait for a lease inside it.
        if (migration != null)
        {
            lock (LauncherWorkshopRegistry.MutationGate) return Task.FromResult(Publish(false));
        }
        return PublishModAsync(target, cancellation, language, Publish, repoWriteHeld);

        WorkshopOperationResult Publish(bool writeLocked)
        {
            if (sync != null && !SyncCurrent(sync, registry.ReadInventory())) return new(false, SyncChanged(language));
            if (LegacyExtraPending(id, target)) return new(false, LegacyExtraNotice(language));
            if (!SupportsWorkshopBuild(id, target) || target.IsCustom && (migration != null || !CustomLayout(id, installLayout)))
                return new(false, Loc(language, "此 Mod 不支持所选仓库版本。", "此 Mod 不支援所選儲存庫版本。",
                    "This mod does not support the selected build.", "選択したビルドはこの Mod に対応していません。"));
            var required = dependencies ?? [];
            if (MissingDependency(registry.Load(), target, id, required) is { } missing)
                return DependencyMissing(language, missing);
            return DeployChecked(packagePath, packageFileName, packageSha256, id, displayName, version, sourceType,
                installLayout, proxyFiles, proxyMarker, configPath, target, registry, runningProcessChecker,
                language, migration, update, required, sync, repair, companions, cancellation, writeLocked);
        }
    }

    private static WorkshopOperationResult DeployChecked(
        string packagePath, string packageFileName, string packageSha256, string id, string displayName, string version,
        string sourceType, string installLayout, IReadOnlyList<string> proxyFiles, string proxyMarker, string configPath,
        ModTargetBuild target, LauncherWorkshopRegistry registry, Func<string, string?>? runningProcessChecker,
        string language, LocalModMigration? migration, WorkshopModUpdate? update, IReadOnlyList<string> dependencies, ModSyncStep? sync,
        WorkshopInstalledRecord? repair, IReadOnlyList<WorkshopCompanionPlugin>? companions, CancellationToken cancellation,
        bool writeLocked)
    {
        string layout = LauncherWorkshopCatalogParser.NormalizeInstallLayout(installLayout);
        bool isAppDataMods = string.Equals(layout, LauncherWorkshopCatalogParser.LayoutAppDataMods, StringComparison.OrdinalIgnoreCase);

        string baseDir = isAppDataMods
            ? ResolveAppDataModsDir(target.Repo, id)
            : target.Directory;

        bool preview = migration?.Preview == true;
        string? running = preview ? null : CheckRunningProcess(target.Directory, target.FileName, runningProcessChecker);
        if (!string.IsNullOrEmpty(running))
        {
            return new WorkshopOperationResult(
                false,
                FormatProcessLocked(language, target.Repo, running),
                baseDir,
                ProcessLocked: true);
        }

        if (IsXboxTrigger(id) && (migration != null || sourceType != "workshop" || version != "1.0.1" ||
            packageSha256 != TriggerPackage || layout != LauncherWorkshopCatalogParser.LayoutProxyRoot ||
            proxyFiles is not [Sdl] || !string.IsNullOrEmpty(proxyMarker) || !SupportsXboxTrigger(target)))
            return TriggerConflict(language);
        string baseFull = Path.GetFullPath(baseDir);
        if (LauncherPaths.HasReparsePoint(isAppDataMods ? LauncherPaths.DataDir : baseFull, baseFull))
            return RepairChanged(language);
        if (RecoverPublication(baseFull, target, registry, language, writeLocked) is { } pending)
            return pending;
        if (!preview) LauncherPaths.EnsureDir(baseFull);
        var deployMode = ResolveDeployMode(layout, target.Repo, baseFull);
        bool useProxy = deployMode == ResolvedModDeployMode.ProxyRoot;
        bool runtime = IsViseRuntime(id);
        bool vise = runtime || deployMode == ResolvedModDeployMode.VisePlugins;
        string? visePrefix = runtime ? ViseRunnerPrefix(baseFull, target.FileName) : vise ? VisePrefix(baseFull) : null;
        bool viceHook = id == ViceHookId;
        if ((viceHook || id == KeroseneId) &&
            (sourceType != "workshop" || !packageFileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ||
             !ValidBundle(id, version, packageSha256, deployMode)))
            return RepairChanged(language);
        if (viceHook && ViceHookReserved(baseFull))
            return new(false, Loc(language,
                "检测到其他目录中的 ViceHook 组件或手动停用的文件。请先检查现有安装。",
                "偵測到其他目錄中的 ViceHook 元件或手動停用的檔案。請先檢查現有安裝。",
                "Found ViceHook components in another folder or manually disabled files. Check the existing installation first.",
                "別のフォルダーに ViceHook の構成ファイルがあるか、手動で無効になっています。既存のインストールを確認してください。"));
        if (NeedsViceHookBridge(id) && (HasStandaloneViceHook(baseFull) || visePrefix is null ||
            !LauncherPaths.TryResolveFileInside(baseFull, visePrefix + "ViceHook.dll", out _)))
            return new(false, Loc(language,
                "请检查 VISE 的 ViceHook 兼容组件，避免同时加载 mods 中的独立 ViceHook。未修改文件。",
                "請檢查 VISE 的 ViceHook 相容元件，避免同時載入 mods 中的獨立 ViceHook。未修改檔案。",
                "Check the VISE ViceHook bridge and avoid loading standalone ViceHook from mods. No files were changed.",
                "VISE の ViceHook 互換機能を確認し、mods の単体版 ViceHook との併用は避けてください。ファイルは変更していません。"));
        if (runtime && (!useProxy || visePrefix is null || ViseCoreElsewhere(baseFull, visePrefix)))
            return new(false, Loc(language,
                "无法确定唯一的 VISE 安装位置，请检查游戏程序和已有加载器。",
                "無法確定唯一的 VISE 安裝位置，請檢查遊戲程式與現有載入器。",
                "Cannot determine a unique VISE location. Check the runner and existing loaders.",
                "VISE の導入先を特定できません。実行ファイルと既存のローダーを確認してください。"));
        if (vise && (visePrefix is null || !packageFileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)))
            return new WorkshopOperationResult(false, Loc(language,
                "请选择 VISE 插件或脚本 ZIP，并确认根目录、bin/ 和 bin/vise/ 中只有一处包含 vise_core.dll。",
                "請選擇 VISE 外掛或指令碼 ZIP，並確認根目錄、bin/ 和 bin/vise/ 中只有一處包含 vise_core.dll。",
                "Choose a VISE plugin or script ZIP and keep exactly one vise_core.dll in the build root, bin/ or bin/vise/.",
                "VISE プラグインまたはスクリプトの ZIP を選択し、ルート、bin/、bin/vise/ のいずれか一か所にだけ vise_core.dll を置いてください。"));
        List<WorkshopInstalledRecord> records;
        string inventoryStamp = registry.InventoryStamp();
        try { records = registry.ReadInventory(); }
        catch (Exception error) when (InventoryError(error)) { return RepairChanged(language); }
        var matches = records.Where(r => LauncherWorkshopRegistry.MatchesModTarget(r, "mod", id, target.Repo, baseFull)).ToArray();
        if (matches.Length > 1) return RepairChanged(language);
        var previous = matches.SingleOrDefault();
        if (target.IsCustom && previous != null && !MatchesTargetBuild(previous, target)) return RepairChanged(language);
        // Only the component planner can replace a pack or retire one of its files.
        if (previous?.PackComponents != null || previous?.PackLayout != null) return RepairChanged(language);
        if (repair != null && (previous == null || !SameInstall(repair, previous) ||
            ModInstallId(previous) != ModInstallId(repair) || previous.SourceType != "workshop" ||
            previous.InstallLayout != layout || previous.Version != version || RepairTarget(previous) != target))
            return RepairChanged(language);
        if (sync != null && previous != null) return new(false, SyncChanged(language));
        if (update is not null && (!update.Matches(previous) || !IsRecordPresentOnDisk(previous!)))
            return new(false, Loc(language, "安装状态已改变，请重新检查更新。", "安裝狀態已變更，請重新檢查更新。",
                "The installation changed. Check for updates again.", "インストール状況が変わりました。もう一度更新を確認してください。"));
        if (migration is not null && previous is not null)
            return migration.Block("already_registered");
        var proxySet = new HashSet<string>(proxyFiles, StringComparer.OrdinalIgnoreCase);

        // Stage extraction plan into a temporary folder first so we can verify hashes & proxy conflicts BEFORE touching target!
        string tempStage = preview ? "" : PackageStage.CreateStage();
        var publication = new ModPublication(baseFull, tempStage);
        LauncherModRollback.PendingSnapshot? snapshot = null;
        ModSnapshotState snapshotState = ModSnapshotState.NotRequested;
        string failure;

        try
        {
            var plannedFiles = new List<(string StagedPath, string TargetRel, bool IsProxy, string Sha256)>();

            if (packageFileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                BuildZipDeployPlan(
                    packagePath,
                    tempStage,
                    deployMode,
                    visePrefix,
                    proxySet,
                    plannedFiles, migration is not null || runtime, HasWheelFonts(sourceType, id, version, packageSha256),
                    sourceType == "workshop" ? id : "", runtime ? version : null);
                if (runtime)
                {
                    var files = plannedFiles.Select(f => f.TargetRel).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    if (files.Count != plannedFiles.Count || !files.IsSupersetOf(RequiredViseRuntimeFiles) ||
                        !files.IsSubsetOf(ViseRuntimeFiles) ||
                        !plannedFiles.Any(f => f.IsProxy && f.TargetRel.Equals("xinput1_4.dll", StringComparison.OrdinalIgnoreCase)))
                        throw new InvalidDataException("Invalid VISE runtime file list.");
                    for (int i = 0; i < plannedFiles.Count; i++)
                    {
                        var file = plannedFiles[i];
                        file.TargetRel = visePrefix + file.TargetRel;
                        plannedFiles[i] = file;
                    }
                }
            }
            else
            {
                string safeFile = Path.GetFileName(packageFileName);
                if (string.IsNullOrWhiteSpace(safeFile) || safeFile.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                    return new WorkshopOperationResult(false, "Mod 文件名不安全。");

                bool isProxyFile = useProxy && proxySet.Contains(safeFile);
                string rel = SingleFileTarget(deployMode, safeFile);
                string staged = Path.Combine(tempStage, "file-0");
                if (!preview) File.Copy(packagePath, staged, overwrite: true);
                plannedFiles.Add((staged, rel, isProxyFile, preview ? packageSha256 : ComputeFileSha256(staged)));
            }

            if (IsXboxTrigger(id))
            {
                if (plannedFiles is not [{ IsProxy: true, TargetRel: Sdl, Sha256: TriggerDll }])
                    return TriggerConflict(language);
                cancellation.ThrowIfCancellationRequested();
                return InstallXboxTrigger(target, plannedFiles[0].StagedPath, displayName, registry, language, sync?.Enabled ?? true);
            }

            // A matching proxy hash or marker must not grant a second Mod ownership of the SDL backup.
            if (plannedFiles.Any(p => IsTriggerSlot(p.TargetRel)) &&
                registry.Load().Any(r => IsXboxTrigger(r.Id) && ClaimsTriggerSlot(r, baseFull)))
                return TriggerConflict(language);

            if (plannedFiles.Count == 0 || target.IsCustom && !plannedFiles.Any(f => IsToggleablePlugin(f.TargetRel)))
            {
                return new WorkshopOperationResult(false, Loc(language,
                    "压缩包中没有适用于该仓库布局的 Mod 文件。",
                    "壓縮檔中沒有適用於該倉庫佈局的 Mod 檔案。",
                    "Archive contains no mod files matching this repository layout.",
                    "このリポジトリ配置に適用できる Mod ファイルがアーカイブ内にありません。"));
            }

            bool preserveDisabledState = sync?.Enabled == false || previous?.Enabled == false;
            if (!isAppDataMods && !preserveDisabledState && LoaderConflict(baseFull, plannedFiles.Select(p => p.TargetRel)))
                return new(false, LoaderConflictMessage(language));

            if (migration is not null)
            {
                var check = migration.Check(target, registry, packageSha256, deployMode, plannedFiles.Select(p => p.TargetRel).ToArray());
                if (preview || !check.Ok) return check;
            }

            // Probe before hashing. A locked file must stop the entire operation before its siblings move.
            if (migration is null)
            {
                var paths = plannedFiles.Select(p => p.TargetRel);
                var lockCandidates = paths.SelectMany(rel => CandidateFiles(baseFull, rel));
                if (previous != null)
                    lockCandidates = lockCandidates.Concat(previous.Files.SelectMany(rel => CandidateFiles(previous.InstalledPath, rel)));
                if (FindLockedFile(lockCandidates) is { } locked)
                    return new(false, FormatFileLocked(language, target.Repo, locked), baseFull, ProcessLocked: true);
            }

            var keepConfigs = previous == null ? new HashSet<string>() : ModMenu.ModifiedConfigs(previous);
            WorkshopOperationResult FileConflict(string relative) => new(false, Loc(language,
                $"保留已有或已修改的文件，安装已取消：{relative}",
                $"保留已有或已修改的檔案，安裝已取消：{relative}",
                $"Installation stopped to preserve an existing or modified file: {relative}",
                $"既存または変更済みのファイルを保護するため、導入を中止しました：{relative}"));
            WorkshopOperationResult ProxyConflict(string path) => new(false,
                FormatProxyConflict(language, Path.GetFileName(path), target.Repo), baseFull, ProxyConflict: true);
            if (sync != null)
            {
                // Missing files still belong to their tracked package.
                var incoming = new WorkshopInstalledRecord
                {
                    Kind = "mod", Id = id, InstalledPath = baseFull,
                    FileHashes = plannedFiles.ToDictionary(f => f.TargetRel, f => f.Sha256, StringComparer.OrdinalIgnoreCase)
                };
                if (registry.ReadInventory().Any(r => LauncherWorkshopRegistry.MatchesBuildPath(r.InstalledPath, baseFull) &&
                    Overlaps(incoming, r))) return new(false, SyncChanged(language));
            }
            var owned = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var plannedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var pf in plannedFiles)
            {
                if (!LocalModMigration.SafeRelative(pf.TargetRel) ||
                    pf.TargetRel.EndsWith(DisabledSuffix, StringComparison.OrdinalIgnoreCase) ||
                    !LauncherPaths.TryResolveInside(baseFull, pf.TargetRel, out var path) ||
                    !plannedPaths.Add(path) || LauncherPaths.HasReparsePoint(baseFull, Path.GetDirectoryName(path)!) ||
                    new FileInfo(path).LinkTarget != null ||
                    (IsToggleablePlugin(pf.TargetRel) && new FileInfo(path + DisabledSuffix).LinkTarget != null))
                    throw new InvalidDataException($"Invalid Mod destination: {pf.TargetRel}");
            }

            HashSet<string>? pandaLegacyPaths = null;
            string? copiedPlayerIni = null;
            if (previous != null)
            {
                if (sourceType == "workshop" && id == "PandaMart" && version == "8" &&
                    layout == LauncherWorkshopCatalogParser.LayoutVisePlugins && IsMisplacedPandaMart(previous) &&
                    target.Repo == previous.TargetRepo && MatchesTargetBuild(previous, target) &&
                    LauncherWorkshopRegistry.SameNormalizedPath(previous.InstalledPath, baseFull) &&
                    string.Equals(packageSha256, LauncherWorkshopCatalogParser.PandaMartV8Hash, StringComparison.OrdinalIgnoreCase))
                {
                    // The old mods-dir installer also tracked the archive's licenses and source.
                    // Only files explicitly present in this exact ZIP can be retired.
                    using var archive = OpenPackage(packagePath);
                    pandaLegacyPaths = archive.Entries.Where(e => e.Name.Length != 0)
                        .Select(e => "mods/" + e.FullName).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    if (previous.Files.Any(rel => !pandaLegacyPaths.Contains(rel))) return RepairChanged(language);
                }
                if (previous.InstallLayout != layout && pandaLegacyPaths == null)
                    throw new InvalidDataException("Mod layout conflict.");
                foreach (string rel in previous.Files)
                {
                    if (string.IsNullOrEmpty(rel) || !LocalModMigration.SafeRelative(rel) ||
                        rel.EndsWith(DisabledSuffix, StringComparison.OrdinalIgnoreCase))
                        return RepairChanged(language);
                    string actual = LauncherModRollback.RecordedPath(previous, rel);
                    if ((vise && pandaLegacyPaths == null && !(runtime ? ViseRuntimeFiles.Contains(WithoutVisePrefix(rel), StringComparer.OrdinalIgnoreCase)
                                  : SafeVisePath(WithoutVisePrefix(rel), previous))) ||
                        !LauncherPaths.TryResolveInside(previous.InstalledPath, actual, out string path) ||
                        LauncherPaths.HasReparsePoint(baseFull, Path.GetDirectoryName(path) ?? baseFull) ||
                        new FileInfo(path).LinkTarget is not null)
                        throw new InvalidDataException("Invalid Mod ledger path.");
                    if (IsToggleablePlugin(rel))
                    {
                        if ((actual == rel) != previous.Enabled) return RepairChanged(language);
                        string opposite = actual == rel ? path + DisabledSuffix : path[..^DisabledSuffix.Length];
                        if (Occupied(opposite)) return FileConflict(rel);
                    }
                    if (!File.Exists(path))
                    {
                        if (Occupied(path)) return FileConflict(actual);
                        continue;
                    }
                    if (pandaLegacyPaths != null && rel.Equals("mods/plugins/pandamart.ini", StringComparison.OrdinalIgnoreCase) &&
                        (keepConfigs.Contains(rel) || !ViseFileMatches(previous, rel, path)))
                    {
                        // Copy only the user's INI into staging. Keep its original in
                        // place and retain the vendor digest for future maintenance.
                        copiedPlayerIni = visePrefix + "plugins/pandamart.ini";
                        var iniFile = plannedFiles.Single(p => p.TargetRel == copiedPlayerIni);
                        File.Copy(path, iniFile.StagedPath, overwrite: true);
                        continue;
                    }
                    if (keepConfigs.Contains(rel)) continue;
                    if (!LauncherPaths.TryResolveFileInside(baseFull, path, out _)) return FileConflict(actual);
                    string digest = ComputeFileSha256(path);
                    bool verified = digest.Equals(previous.FileHashes.GetValueOrDefault(rel), StringComparison.OrdinalIgnoreCase);
                    if (pandaLegacyPaths != null && !verified && IsToggleablePlugin(rel)) return RepairChanged(language);
                    if (!verified && IsNativeSetting(previous, rel))
                    {
                        keepConfigs.Add(rel);
                        continue;
                    }
                    if (viceHook && !verified) return RepairChanged(language);
                    if (repair != null && !verified && (IsPersonalSetting(previous, rel) ||
                        Path.GetExtension(rel).ToLowerInvariant() is ".ini" or ".toml" or ".cfg" or ".json" or ".xml" or ".yaml" or ".yml"))
                    {
                        keepConfigs.Add(rel);
                        continue;
                    }
                    if (IsProxyRelativePath(rel, previous.ProxyFiles) &&
                        !IsOwnedProxyFile(path, previous.ProxyMarker, previous.FileHashes.GetValueOrDefault(rel)))
                        return ProxyConflict(path);
                    // Explicit repair can replace damaged payload only in the same registered
                    // slot with the original package hash (checked below). Never retire edits.
                    if (!verified && (repair == null || previous.FileHashes.GetValueOrDefault(rel) is not { Length: 64 } ||
                        !plannedFiles.Any(p => p.TargetRel.Equals(rel, StringComparison.OrdinalIgnoreCase))))
                        return FileConflict(actual);
                    if (!owned.TryAdd(path, digest)) return RepairChanged(language);
                }
            }

            // Never adopt (or later delete) a player's pre-existing or edited settings.
            string? settings = runtime ? visePrefix + "vise.ini" :
                vise && sourceType == "workshop" && id.Equals(EmotesId, StringComparison.OrdinalIgnoreCase)
                    ? visePrefix + "plugins/vi-emotes-pose.ini" : null;
            if (settings != null && LauncherPaths.TryResolveFileInside(baseFull, settings, out string ini) && !owned.ContainsKey(ini))
            {
                plannedFiles.RemoveAll(f => f.TargetRel.Equals(settings, StringComparison.OrdinalIgnoreCase));
                plannedPaths.Remove(ini);
            }

            // Older ledgers omitted the bundle manifest. Only the original verified
            // runtime archive may fill that slot, subject to normal ownership checks.
            if (repair != null && plannedFiles.Any(p =>
                (!repair.Files.Contains(p.TargetRel, StringComparer.OrdinalIgnoreCase) &&
                 !(runtime && p.TargetRel == visePrefix + ViseBundle &&
                   string.Equals(repair.Sha256, packageSha256, StringComparison.OrdinalIgnoreCase))) ||
                (repair.FileHashes.TryGetValue(p.TargetRel, out var oldHash) &&
                 !oldHash.Equals(p.Sha256, StringComparison.OrdinalIgnoreCase))))
                return RepairChanged(language);

            // Reconcile by actual destination, including legacy ledgers rooted at <build>/mods.
            // All edits stay in this private snapshot until the single atomic registry write.
            foreach (var other in records.ToArray())
            {
                if (other == previous || other.Kind != "mod" ||
                    !LauncherWorkshopRegistry.MatchesBuildPath(other.InstalledPath, baseFull))
                    continue;

                int originalCount = other.Files.Count;
                foreach (string rel in other.Files.ToArray())
                {
                    if (!LauncherPaths.TryResolveInside(other.InstalledPath, rel, out var path)) continue;
                    if (!plannedPaths.Contains(path))
                    {
                        owned.Remove(path);
                        owned.Remove(path + DisabledSuffix);
                        continue;
                    }
                    if (other.PackComponents != null || other.PackLayout != null || pandaLegacyPaths != null ||
                        viceHook || repair != null || sync != null || migration != null || IsXboxTrigger(other.Id) ||
                        other.SourceType == sourceType || IsProxyRelativePath(rel, other.ProxyFiles))
                        return RepairChanged(language);

                    string actual = other.DisabledFiles.Contains(rel + DisabledSuffix, StringComparer.OrdinalIgnoreCase)
                        ? path + DisabledSuffix : path;
                    if (!ViseFileMatches(other, rel, actual) ||
                        !owned.TryAdd(actual, other.FileHashes[rel])) return FileConflict(rel);
                    if (IsToggleablePlugin(rel) && Occupied(actual == path ? path + DisabledSuffix : path))
                        return RepairChanged(language);

                    other.Files.Remove(rel);
                    other.DisabledFiles.RemoveAll(f => f.Equals(rel + DisabledSuffix, StringComparison.OrdinalIgnoreCase));
                    other.FileHashes.Remove(rel);
                    other.PlayerConfigs?.RemoveAll(f => f.Equals(rel, StringComparison.OrdinalIgnoreCase));
                }
                if (originalCount > 0 && other.Files.Count == 0) records.Remove(other);
            }

            // Check for preserved files and third-party proxies before the first move.
            foreach (var pf in plannedFiles)
            {
                if (keepConfigs.Contains(pf.TargetRel)) continue;
                string resolvedDest = Path.GetFullPath(Path.Combine(baseFull, pf.TargetRel));
                if (pf.IsProxy && File.Exists(resolvedDest))
                {
                    if (!IsOwnedProxyFile(resolvedDest, proxyMarker, previous?.FileHashes.GetValueOrDefault(pf.TargetRel), pf.Sha256))
                        return ProxyConflict(resolvedDest);
                    // Only a recognized legacy workshop proxy can predate its ledger.
                    if (previous == null && sourceType == "workshop" && !vise && !viceHook &&
                        migration == null && sync == null && repair == null && update == null)
                        owned.TryAdd(resolvedDest, ComputeFileSha256(resolvedDest));
                }
                bool Conflict(string path) => !owned.ContainsKey(path) && Occupied(path);
                if (Conflict(resolvedDest) || (IsToggleablePlugin(pf.TargetRel) && Conflict(resolvedDest + DisabledSuffix)))
                    return FileConflict(pf.TargetRel);
            }

            var trackedRelFiles = new List<string>(plannedFiles.Count);
            var disabledRelFiles = new List<string>();
            var fileHashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var deployedProxyNames = new List<string>();

            foreach (var pf in plannedFiles)
            {
                if (keepConfigs.Contains(pf.TargetRel))
                {
                    trackedRelFiles.Add(pf.TargetRel);
                    fileHashes[pf.TargetRel] = pf.Sha256;
                    continue;
                }
                bool writeDisabled = preserveDisabledState && IsToggleablePlugin(pf.TargetRel);
                string actualRel = writeDisabled ? pf.TargetRel + DisabledSuffix : pf.TargetRel;
                trackedRelFiles.Add(pf.TargetRel);
                if (writeDisabled)
                    disabledRelFiles.Add(actualRel);
                fileHashes[pf.TargetRel] = pf.Sha256;
                if (pf.IsProxy)
                {
                    string pName = Path.GetFileName(pf.TargetRel);
                    if (!deployedProxyNames.Contains(pName, StringComparer.OrdinalIgnoreCase))
                        deployedProxyNames.Add(pName);
                }
            }

            var playerConfigs = trackedRelFiles.Where(f => keepConfigs.Contains(f) || f == copiedPlayerIni).ToList();
            var modRecord = new WorkshopInstalledRecord
            {
                Id = id,
                Kind = "mod",
                SourceType = sourceType,
                DisplayName = displayName,
                Version = version,
                Sha256 = packageSha256,
                TargetRepo = target.Repo,
                TargetVersion = target.Version,
                TargetBuildId = target.BuildId,
                InstalledPath = baseFull,
                Files = trackedRelFiles,
                FileHashes = fileHashes,
                PlayerConfigs = playerConfigs.Count == 0 ? null : playerConfigs,
                Enabled = !preserveDisabledState,
                DisabledFiles = disabledRelFiles,
                InstallLayout = layout,
                Dependencies = [.. dependencies],
                InstallId = Guid.TryParse(previous?.InstallId, out var installId) && installId != Guid.Empty
                    ? installId.ToString("N") : Guid.NewGuid().ToString("N"),
                CompanionPlugins = companions == null ? previous?.CompanionPlugins :
                    companions.Count == 0 ? null : companions.Select(c => c.Id).ToList(),
                ProxyFiles = deployedProxyNames.Count > 0 ? deployedProxyNames : [.. proxyFiles],
                ProxyMarker = proxyMarker,
                ConfigPath = LauncherWorkshopCatalogParser.NormalizeSafeConfigPathToken(configPath),
                InstalledAt = DateTimeOffset.UtcNow.ToString("O"),
            };

            // Capture only after target, ownership and layout preflight. Keep the
            // old rollback point live until both files and ledger have committed.
            cancellation.ThrowIfCancellationRequested();
            if (migration == null && repair == null && previous?.SourceType == "workshop" && sourceType == "workshop" &&
                (update != null || previous.Version != version || previous.InstallLayout != layout ||
                 !string.Equals(previous.Sha256, packageSha256, StringComparison.OrdinalIgnoreCase) ||
                 !plannedPaths.SetEquals(previous.Files.Select(f => Path.GetFullPath(Path.Combine(previous.InstalledPath, f))))))
            {
                snapshotState = ModSnapshotState.Unavailable;
                try { snapshot = CaptureRollbackSnapshot(previous, modRecord); }
                catch (Exception error) when (InventoryError(error))
                {
                    LauncherLog.Write("workshop", $"Snapshot unavailable for {id}: {error.Message}");
                }
                cancellation.ThrowIfCancellationRequested();
                if (GuardModSnapshot(previous, modRecord, update, snapshot, language) is { } blocked)
                    return blocked;
            }

            cancellation.ThrowIfCancellationRequested();
            if (migration == null)
            {
                var writes = plannedFiles.Where(f => !keepConfigs.Contains(f.TargetRel))
                    .Select(f => LauncherModRollback.RecordedPath(modRecord, f.TargetRel)).ToArray();
                if (target.IsCustom && !CurrentDeploymentTarget(target)) return RepairChanged(language);
                publication.Begin(registry, inventoryStamp, target, modRecord, owned, writes);
            }
            foreach (var pf in plannedFiles)
            {
                if (keepConfigs.Contains(pf.TargetRel)) continue;
                string actual = LauncherModRollback.RecordedPath(modRecord, pf.TargetRel);
                string destination = Path.GetFullPath(Path.Combine(baseFull, actual));
                if (migration != null)
                    migration.CreateFile(pf.StagedPath, destination, pf.Sha256);
                else
                    publication.Create(pf.StagedPath, destination,
                        pf.TargetRel == copiedPlayerIni ? ComputeFileSha256(pf.StagedPath) : pf.Sha256);
            }

            if (repair != null && GetModHealth(modRecord, verifyHashes: true) != ModHealth.Ready)
                throw new InvalidDataException(Loc(language,
                    "修复后文件校验失败。", "修復後檔案驗證失敗。",
                    "Repaired files did not pass verification.", "修復後のファイルの検証に失敗しました。"));
            publication.Register(registry, records, previous, modRecord);
            if (snapshot?.Publish() == true) snapshotState = ModSnapshotState.Available;

            bool configurationWarning = false;
            try
            {
                publication.Prune();
                if (migration is null && sourceType == "workshop" && keepConfigs.Count == 0 && copiedPlayerIni == null)
                    ModMenu.ApplyPreferences(modRecord);
                if (sync?.Source is { } sourceRecord)
                    configurationWarning = CopyGeneratedConfigs(sourceRecord, modRecord, records).Count != 0;
            }
            catch (Exception error) when (InventoryError(error))
            {
                configurationWarning = true;
                LauncherLog.Write("workshop", $"Post-install configuration failed for {id}: {error.Message}");
            }

            LauncherLog.Write("workshop",
                $"Deployed mod {id} ({version}, layout={layout}, proxy={useProxy}, {trackedRelFiles.Count} files) -> {target.Repo} ({baseFull})");

            var deployment = new ModDeploymentResult(publication.Stage, Snapshot: snapshotState,
                ConfigurationWarning: configurationWarning);
            string warning = DeploymentWarning(language, deployment);
            return new WorkshopOperationResult(true, Loc(language,
                $"Mod「{displayName}」已安装至 {target.Repo}。",
                $"Mod「{displayName}」已安裝至 {target.Repo}。",
                $"Mod \"{displayName}\" installed to {target.Repo}.",
                $"Mod「{displayName}」を {target.Repo} にインストールしました。") + (warning.Length == 0 ? "" : " " + warning), baseFull, modRecord)
                { Deployment = deployment };
        }
        catch (Exception error) when (InventoryError(error))
        {
            if (!preview) LauncherLog.Write("workshop", $"Deploy mod {id} to {target.Repo} failed: {error.Message}");
            failure = Loc(language,
                $"部署到 {target.Repo} 失败：{error.Message}",
                $"部署到 {target.Repo} 失敗：{error.Message}",
                $"Deploy to {target.Repo} failed: {error.Message}",
                $"{target.Repo} への配置に失敗しました：{error.Message}");
        }
        finally
        {
            snapshot?.Dispose();
            if (migration == null) publication.Finish();
            else if (!preview) LauncherPaths.DeleteTree(tempStage);
        }
        bool incomplete = publication.Compensation == ModCompensation.Incomplete;
        return new(false, incomplete ? IncompleteRollback(language, publication.RecoveryDirectory) : failure, baseFull)
        {
            Deployment = new(publication.Stage, publication.Compensation, RecoveryDirectory: incomplete ? publication.RecoveryDirectory : null)
        };
    }

    private static string IncompleteRollback(string language, string folder) => Loc(language,
        $"未能完整恢复原文件。请先不要启动游戏，保留备份目录并核对文件：{folder}",
        $"未能完整還原原始檔案。請先不要啟動遊戲，保留備份目錄並核對檔案：{folder}",
        $"Some original files could not be restored. Before launching, keep the backup and check the files in {folder}",
        $"元のファイルをすべて復元できませんでした。ゲームを起動する前にバックアップを保管し、ファイルを確認してください。{folder}");

    private static string SingleFileTarget(ResolvedModDeployMode mode, string name) => mode switch
    {
        ResolvedModDeployMode.AppDataMods or ResolvedModDeployMode.ProxyRoot => name,
        ResolvedModDeployMode.DllLoaderDir => "DLL_Loader/dlls/" + name,
        _ => "mods/" + name,
    };

    // Use the publication mapper in its no-extraction mode. Preview never runs recovery,
    // creates a target directory, updates the ledger, or authorizes a later overwrite.
    internal sealed record ModFilePreview(ModTargetBuild Build, string Root, string[] Added, string[] Existing);

    internal static async Task<IReadOnlyList<ModFilePreview>> PreviewModFilesAsync(
        WorkshopItem item, IReadOnlyList<ModTargetBuild> targets, string language, CancellationToken token,
        HttpClient? client = null, Action<long, long>? bytes = null)
    {
        token.ThrowIfCancellationRequested();
        if (item.Kind != "mod" || targets.Count == 0 || !item.TryPackage(out var uri) || uri is null ||
            targets.Any(t => t.IsCustom && (!SupportsCustomMod(item) || !CurrentDeploymentTarget(t))) ||
            !LauncherVersionRequirement.Allows(item.MinLauncherVersion) || !IsCompatibleWorkshopPackage(item))
            throw new InvalidDataException();
        using var stage = new PackageStage();
        var download = await stage.DownloadAsync(item, uri, new TransferProgress(null, bytes), token, client, language).ConfigureAwait(false);
        if (!download.Ok) throw new InvalidDataException(download.Error);
        string name = PackageStage.FileName(item, uri);
        var previews = new List<ModFilePreview>();
        var proxies = new HashSet<string>(item.EffectiveProxyFiles, StringComparer.OrdinalIgnoreCase);
        bool runtime = IsViseRuntime(item.Id);
        foreach (var target in targets)
        {
            token.ThrowIfCancellationRequested();
            var mode = ResolveDeployMode(item.InstallLayout, target.Repo, target.Directory);
            bool appData = mode == ResolvedModDeployMode.AppDataMods;
            string root = appData ? ResolveAppDataModsDir(target.Repo, item.Id) : target.Directory;
            if (!Path.IsPathFullyQualified(root) || LauncherPaths.HasReparsePoint(appData ? LauncherPaths.DataDir : root, root))
                throw new InvalidDataException();
            string? prefix = runtime ? ViseRunnerPrefix(root, target.FileName) :
                mode == ResolvedModDeployMode.VisePlugins ? VisePrefix(root) ?? ViseRunnerPrefix(root, target.FileName) : "";
            if (prefix is null) throw new InvalidDataException();
            var files = new List<(string StagedPath, string TargetRel, bool IsProxy, string Sha256)>();
            if (name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                BuildZipDeployPlan(stage.Package, "", mode, prefix, proxies, files, runtime,
                    HasWheelFonts("workshop", item.Id, item.Version, download.Sha256), item.Id, runtime ? item.Version : null);
            else files.Add(("", SingleFileTarget(mode, name), false, ""));
            if (files.Count == 0 || target.IsCustom && !files.Any(f => IsToggleablePlugin(f.TargetRel)))
                throw new InvalidDataException();
            var added = new List<string>();
            var existing = new List<string>();
            foreach (var file in files)
            {
                token.ThrowIfCancellationRequested();
                string relative = runtime ? prefix + file.TargetRel : file.TargetRel;
                if (!LocalModMigration.SafeRelative(relative) ||
                    !LauncherPaths.TryResolveInside(root, Path.Combine(root, relative), out string path) ||
                    LauncherPaths.HasReparsePoint(root, path))
                    throw new InvalidDataException();
                (Path.Exists(path) || Path.Exists(path + DisabledSuffix) ? existing : added).Add(relative);
            }
            previews.Add(new(target, root, added.ToArray(), existing.ToArray()));
        }
        return previews;
    }

    private static void BuildZipDeployPlan(
        string zipPath,
        string tempStage,
        ResolvedModDeployMode deployMode,
        string? visePrefix,
        HashSet<string> proxySet,
        List<(string StagedPath, string TargetRel, bool IsProxy, string Sha256)> plannedFiles,
        bool migration = false, bool wheelFonts = false, string workshopId = "", string? viseBundleVersion = null)
    {
        using var archive = OpenPackage(zipPath);
        if (migration && archive.Entries.Count > 512) throw new InvalidDataException("Too many Mod files.");
        var validEntries = new List<(ZipArchiveEntry Entry, string NormName)>();

        foreach (var entry in archive.Entries)
        {
            if (string.IsNullOrEmpty(entry.Name))
                continue;
            string norm = entry.FullName.Replace('\\', '/').TrimStart('/');
            if (migration && (entry.FullName[0] is '/' or '\\' || ((entry.ExternalAttributes >> 16) & 0xf000) == 0xa000 ||
                !LocalModMigration.SafeRelative(norm))) throw new InvalidDataException("Unsafe Mod package path.");
            if (norm.Length == 0 || norm.StartsWith("__MACOSX/", StringComparison.OrdinalIgnoreCase))
                continue;
            validEntries.Add((entry, norm));
        }

        bool vise = deployMode == ResolvedModDeployMode.VisePlugins;
        if (vise || workshopId == ViceHookId)
            MapUpstreamEntries(workshopId, validEntries, archive);
        else if (!migration && deployMode is ResolvedModDeployMode.NativeModsDir or ResolvedModDeployMode.DllLoaderDir &&
            NativePlugin(workshopId) is null && !NeedsViceHookBridge(workshopId) && !IsXboxTrigger(workshopId) &&
            workshopId is not (EmotesId or "PandaMart"))
            NormalizeNativeZip(archive, validEntries, proxySet);
        if (vise && ViseEntries(validEntries.Select(f => f.NormName).ToArray()).Length == 0)
            throw new InvalidDataException("VISE ZIP: expected plugins/*.asi or scripts/*.luau.");
        bool hasModsFolder = validEntries.Any(e => e.NormName.StartsWith("mods/", StringComparison.OrdinalIgnoreCase));
        bool hasProxyFolder = validEntries.Any(e => e.NormName.StartsWith("proxy/", StringComparison.OrdinalIgnoreCase));

        var seenRel = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int stageIdx = 0;

        foreach (var (entry, norm) in validEntries)
        {
            string? targetRel = null;
            bool isProxy = false;

            switch (deployMode)
            {
                case ResolvedModDeployMode.VisePlugins:
                    string payload = VisePayloadPath(norm);
                    if (!IsViseFolder(payload) && !(wheelFonts && WheelFont(payload))) continue;
                    if (!SafeVisePath(payload, wheelFonts) || entry.FullName[0] is '/' or '\\' ||
                        (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0 ||
                        ((entry.ExternalAttributes >> 16) & 0xf000) == 0xa000)
                        throw new InvalidDataException($"Invalid VISE entry: {norm}");
                    targetRel = visePrefix + payload;
                    break;
                case ResolvedModDeployMode.AppDataMods:
                {
                    if (norm.StartsWith("proxy/", StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (hasModsFolder && !norm.StartsWith("mods/", StringComparison.OrdinalIgnoreCase))
                        continue;
                    string stripped = norm.StartsWith("mods/", StringComparison.OrdinalIgnoreCase)
                        ? norm["mods/".Length..]
                        : norm;
                    if (string.IsNullOrWhiteSpace(stripped) || proxySet.Contains(Path.GetFileName(stripped)))
                        continue;
                    targetRel = stripped;
                    break;
                }
                case ResolvedModDeployMode.NativeModsDir:
                {
                    if (norm.StartsWith("proxy/", StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (hasModsFolder)
                    {
                        if (!norm.StartsWith("mods/", StringComparison.OrdinalIgnoreCase))
                            continue;
                        targetRel = norm;
                    }
                    else
                    {
                        string fileName = Path.GetFileName(norm);
                        if (proxySet.Contains(fileName) && !norm.Contains('/'))
                            continue;
                        targetRel = "mods/" + norm;
                    }
                    break;
                }
                case ResolvedModDeployMode.DllLoaderDir:
                {
                    if (norm.StartsWith("proxy/", StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (hasModsFolder)
                    {
                        if (!norm.StartsWith("mods/", StringComparison.OrdinalIgnoreCase))
                            continue;
                        string stripped = norm["mods/".Length..];
                        if (string.IsNullOrWhiteSpace(stripped))
                            continue;
                        targetRel = "DLL_Loader/dlls/" + stripped;
                    }
                    else
                    {
                        string fileName = Path.GetFileName(norm);
                        if (proxySet.Contains(fileName) && !norm.Contains('/'))
                            continue;
                        targetRel = "DLL_Loader/dlls/" + norm;
                    }
                    break;
                }
                case ResolvedModDeployMode.ProxyRoot:
                {
                    if (viseBundleVersion != null && norm.Equals(ViseBundle, StringComparison.OrdinalIgnoreCase))
                    {
                        targetRel = ViseBundle;
                        break;
                    }
                    if (hasProxyFolder)
                    {
                        // Unified archive with dedicated standalone proxy/ folder (e.g. proxy/winmm.dll):
                        // deploy ONLY proxy/* directly to repo root, skipping mods/* and root metadata files.
                        if (!norm.StartsWith("proxy/", StringComparison.OrdinalIgnoreCase))
                            continue;
                        string stripped = norm["proxy/".Length..];
                        if (string.IsNullOrWhiteSpace(stripped))
                            continue;
                        targetRel = stripped;
                        isProxy = proxySet.Count == 0
                            ? stripped.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) && !stripped.Contains('/')
                            : proxySet.Contains(Path.GetFileName(stripped)) && !stripped.Contains('/');
                    }
                    else if (hasModsFolder)
                    {
                        // Archive has mods/* + root proxy DLL (no proxy/ folder).
                        string fileName = Path.GetFileName(norm);
                        if (!norm.Contains('/') && proxySet.Contains(fileName))
                        {
                            targetRel = norm;
                            isProxy = true;
                        }
                        else if (norm.StartsWith("mods/", StringComparison.OrdinalIgnoreCase))
                        {
                            targetRel = norm;
                        }
                    }
                    else
                    {
                        // Flat proxy-root archive.
                        string fileName = Path.GetFileName(norm);
                        bool matchesProxy = !norm.Contains('/') && proxySet.Contains(fileName);
                        targetRel = norm;
                        isProxy = matchesProxy;
                    }
                    break;
                }
            }

            if (string.IsNullOrWhiteSpace(targetRel))
                continue;

            string cleanRel = targetRel.Replace('\\', '/').TrimStart('/');
            if (viseBundleVersion != null && cleanRel.Equals(ViseBundle, StringComparison.OrdinalIgnoreCase))
            {
                if (norm != ViseBundle || !IsViseRuntime(workshopId))
                    throw new InvalidDataException("Unexpected VISE manifest path.");
                ValidateViseBundle(entry, viseBundleVersion);
            }
            if (cleanRel.Length == 0 || !seenRel.Add(cleanRel))
            {
                if (vise || migration) throw new InvalidDataException($"Duplicate Mod entry: {cleanRel}");
                continue;
            }

            if (tempStage.Length == 0)
            {
                plannedFiles.Add(("", cleanRel, isProxy, ""));
                continue;
            }

            string stagedFile = Path.Combine(tempStage, $"file-{stageIdx++}");
            if (!LauncherPaths.TryResolveInside(tempStage, stagedFile, out string resolvedStage))
                throw new InvalidDataException($"压缩包包含非法路径：{entry.FullName}");

            ExtractChecked(entry, resolvedStage);
            string digest = ComputeFileSha256(resolvedStage);
            if (workshopId == ViceHookId && digest != ViceHookFiles[entry.FullName].Hash)
                throw new InvalidDataException("ViceHook component hash mismatch.");
            plannedFiles.Add((resolvedStage, cleanRel, isProxy, digest));
        }
    }

    internal sealed class TransferProgress(IProgress<double>? ratio, Action<long, long>? bytes) : IProgress<double>
    {
        public void Report(double value) => ratio?.Report(value);

        internal void ReportBytes(long received, long total)
        {
            // Multi-part downloads use (1, 1) as a synthetic completion marker.
            if (total > 1 && received <= total) bytes?.Invoke(received, total);
        }
    }

    private static async Task<(bool Ok, string Error, string Sha256)> DownloadAndVerifyAsync(
        Uri uri,
        string tempFile,
        string? expectedSha256,
        IProgress<double>? progress,
        CancellationToken cancellation,
        HttpClient? httpClientOverride,
        string language,
        long declaredSize = 0,
        string hosting = "", bool githubFirst = false, bool allowGithubFallback = false,
        long remainingArchiveBytes = 0)
    {
        if (!LauncherWorkshopCatalogParser.TryPackage(uri.OriginalString, hosting, declaredSize, expectedSha256, out _) ||
            declaredSize is < 0 or > MaxPackageBytes)
            throw new InvalidDataException(Loc(language, "安装包地址或大小无效。", "安裝包網址或大小無效。",
                "Invalid package URL or size.", "パッケージの URL またはサイズが無効です。"));
        double completed = 0;
        var byteSink = progress as TransferProgress;
        void Report(long received, long totalBytes)
        {
            byteSink?.ReportBytes(received, totalBytes);
            if (totalBytes <= 0) return;
            double next = Math.Clamp((double)received / totalBytes, 0, 0.90);
            if (next <= completed) return;
            completed = next;
            progress?.Report(next);
        }
        try
        {
            string digest = await WorkshopPackageCache.FetchAsync(tempFile, expectedSha256, declaredSize, async () =>
            {
                using var online = new OnlineOperation(OnlineFeature.Workshop, cancellation);
                return await RepositoryDownloadRoutes.DownloadPackageAsync(uri, tempFile, declaredSize,
                    MaxPackageBytes, expectedSha256, Report, cancellation,
                    () => DownloadWorkshopOriginAsync(uri, tempFile, expectedSha256, Report, cancellation,
                        httpClientOverride, language, declaredSize, hosting),
                    githubFirst: githubFirst, allowGithubFallback: allowGithubFallback).ConfigureAwait(false);
            }, cancellation, language, remainingArchiveBytes).ConfigureAwait(false);
            Report(1, 1);
            return (true, string.Empty, digest);
        }
        catch (InvalidDataException invalid) { return (false, invalid.Message, string.Empty); }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested && !OnlineOperation.SessionToken.IsCancellationRequested)
        {
            return (false, Loc(language, "安装包下载超时。", "安裝包下載逾時。", "Package download timed out.", "パッケージのダウンロードがタイムアウトしました。"), "");
        }
    }

    private static async Task<string> DownloadWorkshopOriginAsync(Uri uri, string tempFile, string? expectedSha256,
        Action<long, long> report, CancellationToken cancellation, HttpClient? httpClientOverride, string language, long declaredSize,
        string hosting)
    {
        bool external = hosting.Length != 0;
        using var hosted = external && httpClientOverride is null ? HostedDownloads.CreateClient(hosting == "github") : null;
        var client = httpClientOverride ?? hosted ?? RepositoryDownloadRoutes.PackageClient(LauncherHttpAccess.Client);
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        idle.CancelAfter(TimeSpan.FromSeconds(30));
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        using var response = external
            ? await HostedDownloads.SendAsync(client, uri, hosting == "github", 0, idle.Token).ConfigureAwait(false)
            : await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, idle.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        long? contentLength = response.Content.Headers.ContentLength;
        if (response.StatusCode != System.Net.HttpStatusCode.OK)
            throw new InvalidDataException(Loc(language,
                "安装包下载未返回 HTTP 200。", "安裝包下載未傳回 HTTP 200。",
                "Package download did not return HTTP 200.", "パッケージのダウンロードで HTTP 200 が返されませんでした。"));
        InvalidDataException SizeMismatch() => new(Loc(language,
            "安装包大小不符。", "安裝包大小不符。", "Package size mismatch.", "パッケージのサイズが一致しません。"));
        if (declaredSize is <= 0 or > MaxPackageBytes || contentLength.HasValue && contentLength != declaredSize)
            throw SizeMismatch();

        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long total = 0;
        await using (var remote = await response.Content.ReadAsStreamAsync(idle.Token).ConfigureAwait(false))
        await using (var local = new FileStream(tempFile, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
        {
            using var body = new LauncherDownloadGate.Body(idle, TimeSpan.FromSeconds(30));
            byte[] buffer = new byte[81920];
            while (true)
            {
                // Probe at most one byte past the declared end, even without Content-Length.
                int count = (int)Math.Min(buffer.Length, declaredSize - total + 1);
                int read = await body.ReadAsync(remote, buffer.AsMemory(0, count)).ConfigureAwait(false);
                if (read == 0) break;
                total += read;
                if (total > declaredSize) throw SizeMismatch();
                sha.AppendData(buffer, 0, read);
                await local.WriteAsync(buffer.AsMemory(0, read), cancellation).ConfigureAwait(false);
                report(total, declaredSize);
            }
        }

        if (total != declaredSize) throw SizeMismatch();
        string actualHash = Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
        if (!string.Equals(actualHash, expectedSha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException(Loc(language,
                "安装包 SHA-256 校验失败，已中止导入。",
                "安裝包 SHA-256 校驗失敗，已中止匯入。",
                "Package SHA-256 verification failed; installation aborted.",
                "パッケージの SHA-256 検証に失敗したため中止しました。"));
        }

        return actualHash;
    }

    internal static string ResolveModDestination(string? repoId, string itemId)
    {
        if (!string.IsNullOrWhiteSpace(repoId))
        {
            var installed = LauncherInstalledBuilds.Load()
                .FirstOrDefault(b => string.Equals(b.Repo, repoId, StringComparison.OrdinalIgnoreCase) && Directory.Exists(b.Directory));
            if (installed is not null)
                return installed.Directory;
        }
        return Path.Combine(LauncherPaths.DownloadDir, "workshop-mods", LauncherPaths.SafeSegment(itemId));
    }

    // Count all members before creating files, including entries a particular layout will skip.
    private static ZipArchive OpenPackage(string path)
    {
        var stream = File.OpenRead(path);
        try
        {
            if (stream.Length > MaxPackageBytes) throw new InvalidDataException("ZIP exceeds 1 GiB.");
            var archive = new ZipArchive(stream, ZipArchiveMode.Read);
            long remaining = MaxExpandedBytes;
            foreach (var entry in archive.Entries)
            {
                if (entry.Length < 0 || entry.Length > remaining)
                    throw new InvalidDataException("Expanded ZIP exceeds 2 GiB.");
                remaining -= entry.Length;
            }
            return archive;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    // A false uncompressed length must never allow writing more than the checked budget.
    private static void ExtractChecked(ZipArchiveEntry entry, string destination)
    {
        using var input = entry.Open();
        using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        long remaining = entry.Length;
        byte[] buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(81920);
        try
        {
            int read;
            while ((read = input.Read(buffer)) > 0)
            {
                if (read > remaining) throw new InvalidDataException("ZIP entry exceeds declared length.");
                output.Write(buffer, 0, read);
                remaining -= read;
            }
            if (remaining != 0) throw new InvalidDataException("Truncated ZIP entry.");
        }
        finally { System.Buffers.ArrayPool<byte>.Shared.Return(buffer); }
    }

    internal static List<string> ExtractZipSafely(string zipPath, string destinationRoot)
    {
        var tracked = new List<string>();
        using var archive = OpenPackage(zipPath);
        foreach (var entry in archive.Entries)
        {
            if (string.IsNullOrEmpty(entry.Name))
                continue;
            string candidate = Path.Combine(destinationRoot, entry.FullName);
            if (!LauncherPaths.TryResolveInside(destinationRoot, candidate, out string resolved))
                throw new InvalidDataException($"压缩包包含非法路径：{entry.FullName}");
            string? dir = Path.GetDirectoryName(resolved);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            ExtractChecked(entry, resolved);
            string relative = Path.GetRelativePath(destinationRoot, resolved).Replace('\\', '/');
            tracked.Add(relative);
        }
        return tracked;
    }

    private static IEnumerable<(string FullPath, string DisplayRel)> CandidateFiles(string root, string rel)
    {
        if (LauncherPaths.TryResolveFileInside(root, rel, out string path)) yield return (path, rel);
        if (IsToggleablePlugin(rel) && LauncherPaths.TryResolveFileInside(root, rel + DisabledSuffix, out string disabled))
            yield return (disabled, rel + DisabledSuffix);
    }

    /// <summary>
    /// Probes actual OS file locks on every existing regular file in <paramref name="candidates"/>
    /// without modifying content or timestamps. Returns the first locked display path, or <c>null</c> if clear.
    /// </summary>
    internal static string? FindLockedFile(IEnumerable<(string FullPath, string DisplayPath)> candidates)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (fullPath, displayPath) in candidates)
        {
            if (string.IsNullOrWhiteSpace(fullPath) || !seen.Add(fullPath))
                continue;
            if (!File.Exists(fullPath))
                continue;
            try
            {
                var info = new FileInfo(fullPath);
                if (info.LinkTarget is not null)
                    continue;
                using var probe = new FileStream(fullPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException)
            {
                return string.IsNullOrWhiteSpace(displayPath) ? Path.GetFileName(fullPath) : displayPath;
            }
            catch (UnauthorizedAccessException)
            {
                try
                {
                    var attrs = File.GetAttributes(fullPath);
                    if ((attrs & FileAttributes.ReadOnly) != 0)
                    {
                        using var readProbe = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.None);
                        continue;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    return string.IsNullOrWhiteSpace(displayPath) ? Path.GetFileName(fullPath) : displayPath;
                }
                return string.IsNullOrWhiteSpace(displayPath) ? Path.GetFileName(fullPath) : displayPath;
            }
        }
        return null;
    }

    internal static string FormatFileLocked(string language, string repo, string lockedFile) => Loc(language,
        $"检测到文件「{lockedFile}」正被占用（{repo}），请先关闭游戏及相关后台进程后重试。已保留现有文件，未做任何修改。",
        $"偵測到檔案「{lockedFile}」正被佔用（{repo}），請先關閉遊戲及相關背景程序後重試。已保留現有檔案，未做任何修改。",
        $"File \"{lockedFile}\" is in use ({repo}). Close the game and related background processes, then retry. No files were changed.",
        $"ファイル「{lockedFile}」が使用中です（{repo}）。ゲームや関連プロセスを終了してから再試行してください。ファイルは変更していません。");

    private static WorkshopOperationResult? RemoveOwnedFiles(
        WorkshopInstalledRecord record, LauncherWorkshopRegistry registry, string language)
    {
        string recovery = PublicationDirectory(record.InstalledPath);
        if (Occupied(recovery)) return RecoveryBlocked(language, recovery);
        var records = registry.ReadInventory();
        var current = records.Where(r => LauncherWorkshopRegistry.MatchesModTarget(
            r, "mod", record.Id, record.TargetRepo, record.InstalledPath)).ToArray();
        if (current is not [var target] || !SameInstall(target, record) || ModInstallId(target) != ModInstallId(record))
            return RepairChanged(language);
        if ((target.PackComponents != null || target.PackLayout != null) && !ValidPackInventory(target))
            return RepairChanged(language);
        records.Remove(target);

        WorkshopOperationResult EntryConflict(string file) => new(false, Loc(language,
            $"入口文件已更改或移动，已保留安装记录。请检查后重试：{file}",
            $"入口檔案已變更或移動，已保留安裝記錄。請檢查後再試：{file}",
            $"The entry file changed or moved. The installation record was kept. Check the file and retry: {file}",
            $"起動ファイルが変更または移動されたため、インストール記録を保持しました。ファイルを確認して再試行してください：{file}"),
            target.InstalledPath, target);

        // Ownership is by physical path, including old ledgers whose root is the mods folder.
        var retained = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var other in records.Where(r => r.Kind == "mod" &&
            SharesDeploymentRoot(target, target.InstalledPath, r.InstalledPath)))
            foreach (string rel in other.Files)
                if (LauncherPaths.TryResolveInside(other.InstalledPath, rel, out string path))
                    retained.Add(path);

        var candidates = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string raw in target.Files)
        {
            string rel = raw.Replace('\\', '/');
            bool entry = IsToggleablePlugin(rel);
            if (!LocalModMigration.SafeRelative(rel) ||
                !LauncherPaths.TryResolveInside(target.InstalledPath, rel, out var slot))
            {
                if (entry) return EntryConflict(rel);
                continue;
            }
            if (retained.Contains(slot)) continue;
            bool disabled = target.DisabledFiles.Contains(rel + DisabledSuffix, StringComparer.OrdinalIgnoreCase);
            string actual = disabled ? rel + DisabledSuffix : rel;
            // An external toggle must not orphan a still-loadable plugin. Missing
            // entry files are treated as possible renames and keep the inventory.
            if (entry && (LauncherPaths.HasReparsePoint(target.InstalledPath, Path.GetDirectoryName(slot)!) ||
                Occupied(disabled ? slot : slot + DisabledSuffix)))
                return EntryConflict(disabled ? rel : rel + DisabledSuffix);
            if (LauncherPaths.TryResolveFileInside(target.InstalledPath, actual, out string path))
                candidates[path] = rel;
            else if (entry)
                // A missing entry may have been renamed or removed outside the launcher.
                // Keep the ledger so the user can repair or explicitly forget it.
                return EntryConflict(actual);
        }
        if (FindLockedFile(candidates.Select(p => (p.Key, p.Value))) is { } locked)
            return new(false, FormatFileLocked(language, target.TargetRepo, locked), target.InstalledPath, target, ProcessLocked: true);

        var keepConfigs = ModMenu.ModifiedConfigs(target);
        // Validate every entry before staging any file. Preserve edited configs and
        // resources as before, but never report a live replacement as uninstalled.
        var removable = new List<(string Path, string? MergedDigest)>();
        foreach (var (path, rel) in candidates)
        {
            bool entry = IsToggleablePlugin(rel);
            if (!entry && keepConfigs.Contains(rel)) continue;
            bool merged = OwnedUrsaMergedTable(target, rel);
            target.FileHashes.TryGetValue(rel, out var hash);
            if ((!merged && (ProtectedViseRecord(target) || hash != null) && !ViseFileMatches(target, rel, path)) ||
                (IsProxyRelativePath(rel, target.ProxyFiles) && !IsOwnedProxyFile(path, target.ProxyMarker, hash)))
            {
                if (entry) return EntryConflict(rel);
                continue;
            }
            removable.Add((path, merged ? ComputeFileSha256(path) : null));
        }
        string stage = Path.Combine(LauncherPaths.CacheDir, "workshop-staging", $"remove-{Guid.NewGuid():N}");
        var moved = new List<(string From, string To)>();
        Directory.CreateDirectory(stage);
        try
        {
            foreach (var (path, mergedDigest) in removable)
            {
                if (mergedDigest != null && !MatchesFile(target.InstalledPath, path, mergedDigest))
                    throw new IOException("Ursa table changed before removal.");
                string backup = Path.Combine(stage, $"prior-{moved.Count}");
                File.Move(path, backup);
                moved.Add((path, backup));
                if (mergedDigest != null && !MatchesFile(stage, backup, mergedDigest))
                    throw new IOException("Ursa table changed during removal.");
            }
            registry.Save(records);
        }
        catch
        {
            RollbackMoves(moved);
            if (moved.Any(pair => File.Exists(pair.To)))
            {
                LauncherLog.Write("workshop", $"Uninstall rollback incomplete, retained backup at {stage}");
                return new(false, IncompleteRollback(language, stage), target.InstalledPath, target);
            }
            else
                LauncherPaths.DeleteTree(stage);
            throw;
        }
        LauncherPaths.DeleteTree(stage);
        foreach (var (path, _) in moved) PruneEmptyParents(Path.GetDirectoryName(path), target.InstalledPath);
        return null;
    }

    private static void PruneEmptyParents(string? dir, string stopAtRoot)
    {
        while (!string.IsNullOrWhiteSpace(dir))
        {
            string full = Path.GetFullPath(dir);
            if (string.Equals(full.TrimEnd(Path.DirectorySeparatorChar), stopAtRoot.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
                break;
            if (!LauncherPaths.IsInside(stopAtRoot, full) || LauncherPaths.HasReparsePoint(stopAtRoot, full)) break;
            try { Directory.Delete(full, recursive: false); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { break; }
            dir = Path.GetDirectoryName(full);
        }
    }

    private static bool TryResolveExistingRelative(string rootFull, string rel, out string resolved)
    {
        resolved = string.Empty;
        if (string.IsNullOrWhiteSpace(rel))
            return false;
        string candidate = Path.Combine(rootFull, rel.Replace('/', Path.DirectorySeparatorChar));
        return LauncherPaths.TryResolveInside(rootFull, candidate, out resolved) && File.Exists(resolved);
    }

    /// <summary>禁用时重命名插件和 VISE 脚本，资源及配置文件保持原位。</summary>
    private static bool IsToggleablePlugin(string relativePath) =>
        !string.IsNullOrWhiteSpace(relativePath) &&
        (relativePath.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ||
         relativePath.EndsWith(".asi", StringComparison.OrdinalIgnoreCase) ||
         IsViseScript(WithoutVisePrefix(relativePath)));

    private static bool IsProxyRelativePath(string relativePath, IReadOnlyList<string> proxyFiles)
    {
        if (proxyFiles.Count == 0 || string.IsNullOrWhiteSpace(relativePath))
            return false;
        string norm = relativePath.Replace('\\', '/').TrimStart('/');
        // Proxy files live at the root of the repo build directory (not under mods/).
        if (norm.Contains('/'))
            return false;
        return proxyFiles.Any(p => string.Equals(p, norm, StringComparison.OrdinalIgnoreCase));
    }

    private static string? CheckRunningProcess(string? repoDir, string? expectedExeName, Func<string, string?>? customChecker)
    {
        if (string.IsNullOrWhiteSpace(repoDir))
            return null;
        return customChecker is not null
            ? customChecker(repoDir)
            : FindRunningProcessLockingRepo(repoDir, expectedExeName);
    }

    private static void RollbackMoves(List<(string From, string To)> moved)
    {
        for (int i = moved.Count - 1; i >= 0; i--)
        {
            try
            {
                if (File.Exists(moved[i].To) && !File.Exists(moved[i].From))
                    File.Move(moved[i].To, moved[i].From, overwrite: false);
            }
            catch
            {
                // Best-effort rollback.
            }
        }
    }

    internal static string ComputeFileSha256(string filePath)
    {
        using var stream = File.OpenRead(filePath);
        byte[] hash = SHA256.HashData(stream);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }
}
