using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using LauncherVI.Engine;

namespace LauncherVI;

internal static partial class LauncherWorkshopStore
{
    private static readonly HashSet<string> PackDataExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".zft", ".zmt", ".zdr", ".ztd", ".zdd", ".zbn", ".zcd", ".ztx",
        ".ymap", ".ytyp", ".yft", ".ytd", ".ydr", ".ydd", ".ybn", ".meta",
        ".dat", ".json", ".xml", ".ini", ".cfg", ".toml", ".txt",
        ".png", ".jpg", ".jpeg", ".webp", ".dds", ".wav", ".ogg"
    };

    private static readonly string[] UrsaSharedBinaries = ["winmm.dll", "native/winmm.dll", "Ursa_卡密激活器.exe"];
    private static readonly string[] UrsaLegacyBinaries = [.. UrsaSharedBinaries, "plugins/ursa_core.asi"];
    private static readonly string[] UrsaIsolatedBinaries =
        [.. UrsaSharedBinaries, "mods/UrsaBootstrap.dll", "ursa_data/ursa_engine_v061.dll"];

    // Both generations use ursa-v1. Select one complete file contract from the
    // installed or incoming core, never from the contents of an individual ZIP.
    internal static bool IsolatedUrsaCore(string version) =>
        !string.IsNullOrEmpty(version) && LauncherVersionRequirement.Parse(version) >= new Version(0, 6, 1);

    private static string[] UrsaBinaries(bool isolated) => isolated ? UrsaIsolatedBinaries : UrsaLegacyBinaries;

    private static bool UrsaMergedTable(string path) =>
        path.Equals("ursa_data/vfs/stream/rvr_generated/lights_and_vehicleinfo.zmt", StringComparison.OrdinalIgnoreCase) ||
        path.Equals("ursa_data/vfs/platform/data/vehiclehandling.zmt", StringComparison.OrdinalIgnoreCase);

    // A bin-profile pack records paths from the build root. Another Mod may
    // already own the same physical file from a bin or bin/mods inventory.
    private static bool SharesDeploymentRoot(WorkshopInstalledRecord? target, string root, string otherRoot) =>
        LauncherWorkshopRegistry.MatchesBuildPath(otherRoot, root) ||
        (target is { Id: "community.ursa", PackLayout: "ursa-v1" or "ursa-v2", PackTargetPrefix: "bin" } &&
            LauncherWorkshopRegistry.MatchesBuildPath(otherRoot, Path.Combine(root, "bin")));

    // Call only after validating the installed inventory. An incoming manifest
    // cannot establish ownership of a pre-existing file, even at these two paths.
    private static bool OwnedUrsaMergedTable(WorkshopInstalledRecord record, string rel) =>
        record is { Id: "community.ursa", Kind: "mod", SourceType: "workshop",
            PackLayout: "ursa-v1" or "ursa-v2", PackComponents: [var core, ..] } &&
        (record.PackTargetPrefix == "bin"
            ? rel.StartsWith("bin/", StringComparison.OrdinalIgnoreCase) && UrsaMergedTable(rel[4..])
            : UrsaMergedTable(rel)) &&
        (record.PackLayout == "ursa-v2" || IsolatedUrsaCore(core.Version)) &&
        core.Files.Contains(rel, StringComparer.OrdinalIgnoreCase) &&
        HostedDownloads.Digest(record.FileHashes.GetValueOrDefault(rel));

    private static readonly string[] UrsaV2Binaries =
        ["winmm.dll", "mods/UrsaBootstrap.dll", "ursa_data/ursa_engine_v061.dll", "Ursa_卡密激活器.exe"];

    private static readonly HashSet<string> UrsaV2Data = new(StringComparer.OrdinalIgnoreCase)
    {
        ".zft", ".zmt", ".zdr", ".ztd", ".zdd", ".zbn", ".zcd", ".ztx", ".json", ".toml",
        ".ini", ".cfg", ".txt", ".png", ".jpg", ".jpeg", ".webp", ".dds", ".bin", ".wav",
        ".ogg", ".dat", ".xml"
    };

    // SixM belongs to multiplayer. The pack owns only the reviewed Ursa binaries.
    private static bool UrsaV2Allowed(string path, bool core, bool installed)
    {
        const StringComparison ignoreCase = StringComparison.OrdinalIgnoreCase;
        if (UrsaV2Binaries.Contains(path, StringComparer.OrdinalIgnoreCase) ||
            path == "安装与卡密激活说明.txt" || installed && path == "runtime/winmm.dll")
            return core;
        if (!path.StartsWith("ursa_data/", ignoreCase) ||
            path.StartsWith("ursa_data/backup_legacy/", ignoreCase) ||
            (!core && UrsaMergedTable(path))) return false;
        if (UrsaV2Data.Contains(Path.GetExtension(path))) return true;
        return core && (path.Equals("ursa_data/tools/apply_gpu_preset.ps1", ignoreCase) ||
            path.StartsWith("ursa_data/f8_zh/", ignoreCase) &&
            Path.GetExtension(path).ToLowerInvariant() is ".html" or ".js" or ".css");
    }

    // Called under the repository lease and inventory gate, after normal overwrite checks.
    // A loose legacy core is user data. Keep the backup even if later registration fails.
    private static string? QuarantineLegacyUrsa(string root, string? targetPrefix, HashSet<string> foreign)
    {
        string prefix = targetPrefix == "bin" ? "bin/" : "";
        var moves = new List<(string Source, string Backup)>();
        foreach (string folder in new[] { "plugins", "mods" })
        {
            string source = $"{prefix}{folder}/ursa_core.asi";
            string path = CheckedSlot(root, source);
            if (!Occupied(path)) continue;
            if (foreign.Contains(path)) return source;
            string backup = $"{prefix}ursa_data/backup_legacy/{folder}-{Guid.NewGuid():N}.asi.bak";
            if (Occupied(CheckedSlot(root, backup))) return backup;
            moves.Add((source, backup));
        }
        int moved = 0;
        try
        {
            foreach (var (source, backup) in moves)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(CheckedSlot(root, backup))!);
                File.Move(CheckedSlot(root, source), CheckedSlot(root, backup));
                moved++;
            }
        }
        catch
        {
            while (moved > 0)
            {
                var (source, backup) = moves[--moved];
                File.Move(CheckedSlot(root, backup), CheckedSlot(root, source));
            }
            throw;
        }
        return null;
    }

    private static WorkshopPackTarget? UrsaTargetProfile(WorkshopPack pack, ModTargetBuild target,
        string? root = null)
    {
        if (!pack.IsUrsa) return null;
        var profile = pack.Targets?.GetValueOrDefault(target.Repo) ?? WorkshopPack.DefaultTarget(pack.Layout, target.Repo);
        if (profile is null) return null;
        if (profile.Prefix == "bin" && !Directory.Exists(Path.Combine(root ?? target.Directory, "bin")))
            return null;
        return profile;
    }

    internal static bool SupportsUrsaPackTarget(WorkshopPack pack, ModTargetBuild target) =>
        UrsaTargetProfile(pack, target) is not null;

    private static string UrsaTargetPath(WorkshopPackTarget profile, string path) =>
        profile.Prefix.Length == 0 ? path : profile.Prefix + "/" + path;

    internal static string UrsaInstallDirectory(ModTargetBuild target) => target.Directory;

    internal static string UrsaInstallDirectory(WorkshopPack pack, ModTargetBuild target)
    {
        var profile = UrsaTargetProfile(pack, target);
        return profile?.Prefix == "bin" ? Path.Combine(target.Directory, "bin") : target.Directory;
    }

    private enum PackFileRole { Data, ModsCore, UrsaCore, UrsaData, UrsaV2Core, UrsaV2Data }

    // Use manifest order, never selection/download order. A required add-on is still data-only.
    private static PackFileRole PackRole(string layout, bool first, bool? required) => (layout, first, required) switch
    {
        ("mods-dir", true, true) => PackFileRole.ModsCore,
        ("ursa-v1", true, _) => PackFileRole.UrsaCore,
        ("ursa-v1", false, _) => PackFileRole.UrsaData,
        ("ursa-v2", true, _) => PackFileRole.UrsaV2Core,
        ("ursa-v2", false, _) => PackFileRole.UrsaV2Data,
        _ => PackFileRole.Data
    };

    private static bool PackPathAllowed(string path, PackFileRole role, bool isolatedUrsa, bool installed,
        string? targetPrefix = null)
    {
        if (!LocalModMigration.SafeRelative(path)) return false;
        if (targetPrefix == "bin")
        {
            if (!path.StartsWith("bin/", StringComparison.OrdinalIgnoreCase)) return false;
            path = path[4..];
        }
        if (role is PackFileRole.UrsaCore or PackFileRole.UrsaData or PackFileRole.UrsaV2Core or PackFileRole.UrsaV2Data)
        {
            // Never claim runtime state, including on a clean install or under another prefix.
            if (Path.GetFileName(path).ToLowerInvariant() is "ursa_seat.lic" or "ursa_garage_store.json" or
                "ursa_plate_seals.json" or "ui_settings.json" or "ursa_perf_mode.json") return false;
            if (role is PackFileRole.UrsaV2Core or PackFileRole.UrsaV2Data)
                return UrsaV2Allowed(path, role == PackFileRole.UrsaV2Core, installed);
            bool core = role == PackFileRole.UrsaCore;
            if (core && (UrsaBinaries(isolatedUrsa).Contains(path, StringComparer.OrdinalIgnoreCase) ||
                (!isolatedUrsa && path == "安装与卡密激活说明.txt") || (installed && path == "runtime/winmm.dll")))
                return true;
            if (isolatedUrsa)
                return (path.StartsWith("ursa_data/vfs/", StringComparison.OrdinalIgnoreCase) ||
                        path.StartsWith("ursa_data/4s/", StringComparison.OrdinalIgnoreCase)) &&
                    (core || !UrsaMergedTable(path)) &&
                    Path.GetExtension(path).ToLowerInvariant() is ".zft" or ".zdr" or ".zmt" or ".json" or ".png";
        }
        const string mods = "mods/";
        if (path.StartsWith(mods, StringComparison.OrdinalIgnoreCase))
        {
            string extension = Path.GetExtension(path);
            if (PackDataExtensions.Contains(extension)) return true;
            var leaf = path.AsSpan(mods.Length);
            // The existing toggle operation appends .disabled to this same name.
            return role == PackFileRole.ModsCore && extension.Equals(".dll", StringComparison.OrdinalIgnoreCase) &&
                leaf.Length > extension.Length && !leaf.Contains('/') && leaf.Length + DisabledSuffix.Length <= 255;
        }
        return false;
    }

    // Discovery and download preflight must agree on the existing ledger. Missing
    // payloads can be repaired, but a missing ownership record cannot be inferred.
    private static bool ValidPackInstallation(WorkshopItem item, WorkshopInstalledRecord record) =>
        item.Pack is { } pack && record.Id == item.Id && record.PackLayout == pack.Layout &&
        record.InstallLayout == item.InstallLayout && ValidPackInventory(record);

    // A partial or corrupt component ledger must never grant ownership of additional files.
    internal static bool ValidPackInventory(WorkshopInstalledRecord record)
    {
        if (record.PackComponents is not { Count: > 0 } components ||
            record.PackLayout is not ("mods-dir" or "ursa-v1" or "ursa-v2") ||
            (WorkshopPack.IsUrsaLayout(record.PackLayout) && record.Id != "community.ursa") ||
            record.PackTargetPrefix is not (null or "" or "bin") ||
            (record.PackLayout == "mods-dir" && !string.IsNullOrEmpty(record.PackTargetPrefix)) ||
            record.Files.Count != record.FileHashes.Count) return false;
        bool ursa = WorkshopPack.IsUrsaLayout(record.PackLayout);
        if (ursa && (components[0] is not { Version.Length: > 0 } core || core.Required == false ||
            LauncherVersionRequirement.Parse(core.Version) is null)) return false;
        bool isolatedUrsa = record.PackLayout == "ursa-v1" && IsolatedUrsaCore(components[0].Version);
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < components.Count; i++)
        {
            var part = components[i];
            if (part?.Files is not { Count: > 0 } || !ids.Add(part.Id)) return false;
            var role = PackRole(record.PackLayout, i == 0, part.Required);
            foreach (string rel in part.Files)
            {
                if (string.IsNullOrEmpty(rel) || !PackPathAllowed(rel, role, isolatedUrsa, installed: true, record.PackTargetPrefix) ||
                    !files.Add(rel) || record.FileHashes.GetValueOrDefault(rel) is not { Length: 64 })
                    return false;
            }
        }
        if (files.Count != record.Files.Count || !files.SetEquals(record.Files)) return false;
        if (ursa)
        {
            string prefix = record.PackTargetPrefix == "bin" ? "bin/" : "";
            bool v2 = record.PackLayout == "ursa-v2";
            var binaries = v2 ? UrsaV2Binaries : UrsaBinaries(isolatedUrsa);
            if (!binaries.All(name => components[0].Files.Contains(prefix + name, StringComparer.OrdinalIgnoreCase)) ||
                v2 && (components[0].Required != true || record.ProxyFiles is not [var proxy] ||
                    !string.Equals(proxy, prefix + "winmm.dll", StringComparison.OrdinalIgnoreCase))) return false;
        }
        else if (record.ProxyFiles is not { Count: 0 }) return false;
        // Enable also consumes DisabledFiles directly. A data-only pack owns no such slots.
        if (!files.Any(IsToggleablePlugin)) return record.DisabledFiles is { Count: 0 };

        // Older data-only packs have no required flag. A native core must have a complete
        // digest-bound component ledger and exactly the active/disabled slots it owns.
        if (record is not { Kind: "mod", SourceType: "workshop", InstallLayout: LauncherWorkshopCatalogParser.LayoutModsDir,
                DisabledFiles: { } disabled } ||
            string.IsNullOrWhiteSpace(components[0].Id) || !HostedDownloads.Digest(components[0].Sha256) ||
            !string.Equals(record.Sha256, PackDigest(record), StringComparison.OrdinalIgnoreCase)) return false;
        var remaining = new HashSet<string>(disabled, StringComparer.OrdinalIgnoreCase);
        if (remaining.Count != disabled.Count) return false;
        foreach (string rel in files.Where(IsToggleablePlugin))
            if (!HostedDownloads.Digest(record.FileHashes[rel]) ||
                (!record.Enabled && !remaining.Remove(rel + DisabledSuffix))) return false;
        return remaining.Count == 0;
    }

    internal static bool NeedsPackRepair(WorkshopInstalledRecord record, InstalledPackComponent component)
    {
        if (!record.Enabled || record.DisabledFiles.Count != 0 || component?.Files is not { Count: > 0 } files ||
            !Path.IsPathFullyQualified(record.InstalledPath) || !Directory.Exists(record.InstalledPath))
            return false;
        try
        {
            return files.Any(rel => !Occupied(CheckedSlot(record.InstalledPath,
                LauncherModRollback.RecordedPath(record, rel))));
        }
        catch (Exception error) when (InventoryError(error)) { return false; }
    }

    private sealed record StagedPartFile(string ComponentId, string Path, string Source, string Digest);

    // Hash the same read-locked archive that we extract. Archive names never become
    // paths in the staging area. Only paths approved for this component can reach publication.
    private static List<StagedPartFile> StagePack(WorkshopPack pack, WorkshopPackPlan plan,
        IReadOnlyDictionary<string, string> archives, string stage, CancellationToken cancellation)
    {
        var staged = new List<StagedPartFile>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool isolatedUrsa = pack.Layout == "ursa-v1" && IsolatedUrsaCore(pack.Components[0].Version);
        long remaining = 8L << 30;
        int remainingEntries = 16384;
        foreach (var part in plan.Downloads)
        {
            cancellation.ThrowIfCancellationRequested();
            if (!pack.Components.Contains(part) || !HostedDownloads.Digest(part.Sha256) ||
                !archives.TryGetValue(part.Id, out string? path))
                throw new InvalidDataException("Missing component archive.");
            using var archive = OpenPackage(path);
            if (new FileInfo(path).Length != part.SizeBytes ||
                !ComputeFileSha256(path).Equals(part.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Invalid component checksum.");
            var role = PackRole(pack.Layout, part == pack.Components[0], part.Required);
            int start = staged.Count;
            foreach (var entry in archive.Entries)
            {
                cancellation.ThrowIfCancellationRequested();
                string rel = entry.FullName.Replace('\\', '/');
                bool directory = rel.EndsWith('/');
                if (--remainingEntries < 0 || entry.Length > remaining ||
                    (pack.Layout == "ursa-v2" && entry.FullName.Contains('\\')) ||
                    ((entry.ExternalAttributes >> 16) & 0xf000) == 0xa000 ||
                    (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0 ||
                    (directory ? entry.Length != 0 || !LocalModMigration.SafeRelative(rel[..^1])
                        : !PackPathAllowed(rel, role, isolatedUrsa, installed: false) || !names.Add(rel)))
                    throw new InvalidDataException("Invalid component archive member.");
                if (directory) continue;
                remaining -= entry.Length;
                string file = Path.Combine(stage, $"part-{staged.Count}");
                ExtractChecked(entry, file);
                staged.Add(new(part.Id, rel, file, ComputeFileSha256(file)));
            }
            if (start == staged.Count || (role == PackFileRole.UrsaCore &&
                (!part.Required || !UrsaBinaries(isolatedUrsa).All(names.Contains))) ||
                (role == PackFileRole.UrsaV2Core && (!part.Required || !UrsaV2Binaries.All(names.Contains))))
                throw new InvalidDataException("Incomplete component.");
        }
        return staged;
    }

    private static string PackDigest(WorkshopInstalledRecord record) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(record.PackComponents)))
            .ToLowerInvariant();

    private static WorkshopInstalledRecord ClonePackRecord(WorkshopInstalledRecord previous)
    {
        var next = CloneRecord(previous);
        next.PluginRollbackHash = previous.PluginRollbackHash;
        next.InstalledAt = DateTimeOffset.UtcNow.ToString("O");
        return next;
    }

    // This entry accepts an installed snapshot and choices only. No catalog entry,
    // package URL or target version can participate in a local configuration change.
    internal static WorkshopOperationResult ConfigureInstalledPack(WorkshopInstalledRecord expected,
        ModTargetBuild target, IEnumerable<string> selected, IEnumerable<string> pinned, string language,
        CancellationToken cancellation, LauncherWorkshopRegistry? registry = null,
        Func<string, string?>? runningProcessChecker = null)
    {
        cancellation.ThrowIfCancellationRequested();
        if (!MatchesPackTarget(expected, target) || !LoadDeployedBuilds().Contains(target))
            return RepairChanged(language);
        WorkshopPackPlan plan;
        try { plan = WorkshopPackPlanner.PlanInstalled(expected, selected, pinned, language); }
        catch (InvalidOperationException error) { return new(false, error.Message); }

        using var operation = TryBeginModUpdate();
        if (operation == null) return new(false, OperationBusy(language));
        using var batch = DownloadPackageCache.BeginBatch();
        // Match ChangeMods: a synchronous caller cannot wait for a contended repo lease.
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        var pending = PublishModAsync(target, wait.Token, language, locked =>
            PublishPack(null, target, expected, plan, [], language, wait.Token,
                registry ?? LauncherWorkshopRegistry.Default(), runningProcessChecker, locked));
        if (!pending.IsCompleted) wait.Cancel();
        try { return pending.GetAwaiter().GetResult(); }
        catch (OperationCanceledException) when (wait.IsCancellationRequested && !cancellation.IsCancellationRequested)
        {
            return new(false, OperationBusy(language));
        }
    }

    internal static async Task<WorkshopOperationResult> ApplyPackAsync(WorkshopItem item,
        ModTargetBuild target, WorkshopInstalledRecord? previous, WorkshopPackPlan plan,
        IReadOnlyDictionary<string, string> archives, string language, CancellationToken cancellation,
        LauncherWorkshopRegistry? registry = null, Func<string, string?>? runningProcessChecker = null)
    {
        if (item is not { Kind: "mod", PackageMode: "mod-pack", Pack: { } pack } ||
            pack.Layout is not ("mods-dir" or "ursa-v1" or "ursa-v2") || pack.Components.Count == 0 ||
            (item.TargetRepos.Count > 0 && !item.TargetRepos.Contains(target.Repo, StringComparer.OrdinalIgnoreCase)) ||
            (pack.IsUrsa && (item.Id != "community.ursa" || pack.ActivationProvider != "ursa" ||
                UrsaTargetProfile(pack, target) is null)))
            return RepairChanged(language);

        using var stage = new PackageStage();
        try
        {
            var files = await Task.Run(() => StagePack(pack, plan, archives, stage.Root, cancellation),
                cancellation).ConfigureAwait(false);
            return await PublishModAsync(target, cancellation, language, locked =>
                PublishPack(item, target, previous, plan, files, language, cancellation,
                    registry ?? LauncherWorkshopRegistry.Default(), runningProcessChecker, locked)).ConfigureAwait(false);
        }
        catch (Exception ex) when (InventoryError(ex))
        {
            return new(false, Loc(language, "模组包文件校验失败，请检查组件内容。", "模組包檔案驗證失敗，請檢查元件內容。",
                "Pack verification failed. Check the component files.", "パックの検証に失敗しました。ファイルを確認してください。"))
                { Deployment = new(ModDeploymentStage.Staging) };
        }
    }

    private static WorkshopOperationResult PublishPack(WorkshopItem? item, ModTargetBuild target,
        WorkshopInstalledRecord? expected, WorkshopPackPlan plan, List<StagedPartFile> staged,
        string language, CancellationToken cancellation, LauncherWorkshopRegistry registry,
        Func<string, string?>? runningProcessChecker, bool locked)
    {
        string root = Path.GetFullPath(target.Directory);
        if (!Directory.Exists(root) || string.IsNullOrEmpty(target.FileName) || !CurrentDeploymentTarget(target) ||
            LauncherPaths.HasReparsePoint(root, root)) return RepairChanged(language);
        if (Occupied(Path.Combine(root, "game_scarlett_master.exe")) ||
            (Occupied(Path.Combine(root, "anim.rpf")) && Occupied(Path.Combine(root, "levels.rpf"))))
            return new(false, Loc(language, "请选择端口安装目录。不能将模组包安装到游戏原盘。",
                "請選擇連接埠安裝目錄。不能將模組包安裝到遊戲原盤。",
                "Choose a port installation folder. Packs cannot be installed in the original game folder.",
                "移植版のフォルダーを選択してください。ゲーム本体のフォルダーには導入できません。"));
        if (CheckRunningProcess(root, target.FileName, runningProcessChecker) is { Length: > 0 } running)
            return new(false, FormatProcessLocked(language, target.Repo, running), root, ProcessLocked: true);
        if (RecoverPublication(root, target, registry, language, locked) is { } recovery) return recovery;

        string stamp = registry.InventoryStamp();
        var records = registry.ReadInventory();
        var previous = records.SingleOrDefault(r => LauncherWorkshopRegistry.MatchesModTarget(
            r, "mod", item?.Id ?? expected!.Id, target.Repo, root));
        if ((expected == null) != (previous == null) || (previous != null &&
            (RecordDigest(previous) != RecordDigest(expected!) ||
             previous.TargetVersion != target.Version || previous.TargetBuildId != target.BuildId ||
             !LauncherWorkshopRegistry.SameNormalizedPath(root, previous.InstalledPath) || !ValidPackInventory(previous))))
            return RepairChanged(language);

        var comparer = StringComparer.OrdinalIgnoreCase;
        var foreign = new HashSet<string>(comparer);
        foreach (var other in records.Where(r => r != previous && r.Kind == "mod"))
            foreach (string rel in other.Files)
                if (LauncherPaths.TryResolveInside(other.InstalledPath, rel, out string path))
                    foreign.Add(path);
        var retained = plan.Retained.ToDictionary(c => c.Id, comparer);
        var refreshed = plan.Downloads.Select(c => c.Id).ToHashSet(comparer);
        if (refreshed.Overlaps(retained.Keys)) return RepairChanged(language);

        // Resolve bindings from the locked, installed record. An incoming declaration
        // must never grant an exemption for an existing file it now calls a setting.
        HashSet<string>? modifiedConfigs = null;
        bool KeepConfig(string rel) => previous is not null && !IsToggleablePlugin(rel) &&
            !rel.EndsWith(".vi-menu.json", StringComparison.OrdinalIgnoreCase) &&
            (modifiedConfigs ??= ModMenu.ModifiedConfigs(previous)).Contains(rel) &&
            HostedDownloads.Digest(previous.FileHashes.GetValueOrDefault(rel));

        if (item == null)
        {
            if (previous == null || !MatchesPackTarget(previous, target) || !LoadDeployedBuilds().Contains(target) ||
                !comparer.Equals(previous.Sha256, PackDigest(previous)) || plan.RepairOnly ||
                plan.Downloads.Count != 0 || staged.Count != 0) return RepairChanged(language);
            // Re-derive every retained field and removal from the locked ledger.
            var local = WorkshopPackPlanner.PlanInstalled(previous, retained.Keys, plan.Pinned, language);
            var configured = ClonePackRecord(previous);
            configured.PackComponents = [.. local.Retained];
            foreach (var removed in local.Removed)
                foreach (string rel in removed.Files) configured.FileHashes.Remove(rel);
            // A missing legacy car file must not prevent unpinning the old
            // installation. A preference change neither writes nor adopts files.
            bool preferencesOnly = previous.PackLayout == "ursa-v1" && local.Removed.Count == 0 &&
                !IsolatedUrsaCore(previous.PackComponents![0].Version);
            return CommitSelection(configured, preferencesOnly);
        }

        if (item.Pack is not { } pack || previous != null && (previous.PackLayout != pack.Layout ||
            (previous.PackTargetPrefix ?? "") != (UrsaTargetProfile(pack, target, root)?.Prefix ?? "")))
            return RepairChanged(language);
        if (MissingDependency(records, target, item.Id, item.EffectiveDependencies) is { } missing)
            return DependencyMissing(language, missing);
        bool ursa = pack.IsUrsa;
        WorkshopPackTarget? ursaProfile = ursa ? UrsaTargetProfile(pack, target, root) : null;
        if (ursa && ursaProfile is null) return RepairChanged(language);
        if (ursa && ursaProfile!.RuntimeProxy &&
            LauncherVersionRequirement.Parse(target.Version.TrimStart('v', 'V').Split('-', 2)[0]) is { } version &&
            version >= (LauncherVersionRequirement.Parse(ursaProfile.RuntimeProxyMinVersion) ?? new Version(0, 0)) &&
            (plan.RepairOnly
                ? previous?.Files.Contains(UrsaTargetPath(ursaProfile, "runtime/winmm.dll"), comparer) == true
                : Directory.Exists(Path.Combine(root, UrsaTargetPath(ursaProfile, "runtime")))) &&
            staged.SingleOrDefault(f => comparer.Equals(f.Path, "winmm.dll")) is { } proxy)
            staged.Add(proxy with { Path = "runtime/winmm.dll" });
        if (ursa && ursaProfile!.Prefix.Length > 0)
            staged = staged.Select(file => file with { Path = UrsaTargetPath(ursaProfile, file.Path) }).ToList();

        WorkshopOperationResult Conflict(string rel) => new(false, Loc(language,
            $"请检查已有、缺失或修改过的组件文件：{rel}", $"請檢查已有、遺失或修改過的元件檔案：{rel}",
            $"Check the existing, missing or modified component file: {rel}", $"既存、欠落または変更済みのファイルを確認してください：{rel}"));
        if (plan.RepairOnly)
        {
            if (previous == null || !previous.Enabled || previous.DisabledFiles.Count != 0 ||
                !MatchesPackTarget(previous, target) || plan.Removed.Count > 0)
                return RepairChanged(language);

            // Recheck ownership and every staged digest under the publication lock.
            // Existing siblings never enter either the backup list or the write set.
            var requested = plan.Downloads.ToDictionary(c => c.Id, comparer);
            var files = staged.ToDictionary(f => f.Path, comparer);
            var missingFiles = new List<StagedPartFile>();
            var modifiedFiles = new List<string>();
            foreach (var part in previous.PackComponents!)
            {
                if (!requested.Remove(part.Id, out var source)) continue;
                if (!comparer.Equals(part.Sha256, source.Sha256)) return RepairChanged(language);
                int start = missingFiles.Count;
                foreach (string rel in part.Files)
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (!files.Remove(rel, out var file) || !comparer.Equals(file.ComponentId, part.Id) ||
                        !comparer.Equals(file.Digest, previous.FileHashes[rel])) return RepairChanged(language);
                    string path = CheckedSlot(root, LauncherModRollback.RecordedPath(previous, rel));
                    if (foreign.Contains(Path.GetFullPath(Path.Combine(root, rel)))) return Conflict(rel);
                    if (!Occupied(path)) missingFiles.Add(file);
                    else if (!OwnedUrsaMergedTable(previous, rel) && !MatchesFile(root, path, file.Digest))
                        modifiedFiles.Add(rel);
                }
                if (missingFiles.Count == start) return RepairChanged(language);
            }
            if (requested.Count > 0 || files.Count > 0 || missingFiles.Count == 0) return RepairChanged(language);

            // A player can edit an INI before its first upgrade records PlayerConfigs.
            // Only after checking the entire installed component can its missing menu be
            // read from staging. Never use it in place of a damaged on-disk declaration.
            if (modifiedFiles.Count > 0)
            {
                Stream? OpenMissingMenu(string rel) =>
                    missingFiles.FirstOrDefault(entry => comparer.Equals(entry.Path, rel)) is { } menu &&
                    !Occupied(CheckedSlot(root, rel)) ? File.OpenRead(menu.Source) : null;
                modifiedConfigs = ModMenu.ModifiedConfigs(previous, OpenMissingMenu);
                foreach (string rel in modifiedFiles)
                    if (!KeepConfig(rel)) return Conflict(rel);
            }

            // A distinct record digest lets recovery tell a committed repair from
            // an interrupted one without adopting any newer catalog metadata.
            return Commit(ClonePackRecord(previous), missingFiles, new(comparer));
        }

        var next = new WorkshopInstalledRecord
        {
            Id = item.Id, Kind = "mod", Version = plan.KeepInstalled && previous != null ? previous.Version : item.Version,
            DisplayName = item.LocalizedTitle(language),
            TargetRepo = target.Repo, TargetVersion = target.Version, TargetBuildId = target.BuildId,
            InstalledPath = root, InstalledAt = DateTimeOffset.UtcNow.ToString("O"),
            InstallId = previous?.InstallId ?? Guid.NewGuid().ToString("N"),
            Enabled = previous?.Enabled ?? true, Dependencies = [.. item.EffectiveDependencies],
            PackLayout = pack.Layout, PackComponents = [], ProxyFiles = ursa
                ? [UrsaTargetPath(ursaProfile!, "winmm.dll")] : [],
            PackTargetPrefix = ursa ? ursaProfile!.Prefix : null
        };
        // Keep retired components, too. A missing catalog entry never authorizes removal.
        var catalog = pack.Components.ToDictionary(c => c.Id, comparer);
        foreach (var id in catalog.Keys.Union(retained.Keys, comparer))
        {
            bool pinned = plan.Pinned.Contains(id);
            if (retained.TryGetValue(id, out var kept))
            {
                var prior = previous?.PackComponents?.SingleOrDefault(c => comparer.Equals(c.Id, id));
                if (prior == null || !comparer.Equals(kept.Sha256, prior.Sha256)) return RepairChanged(language);
                bool? required = catalog.TryGetValue(id, out var verified) && comparer.Equals(verified.Sha256, prior.Sha256)
                    ? verified.Required : prior.Required;
                next.PackComponents.Add(kept with { Pinned = pinned, Files = prior.Files, Required = required });
                foreach (string rel in prior.Files) next.FileHashes.Add(rel, previous!.FileHashes[rel]);
                continue;
            }
            var component = catalog[id];
            if (refreshed.Contains(component.Id))
            {
                var added = staged.Where(f => comparer.Equals(f.ComponentId, component.Id)).ToList();
                next.PackComponents.Add(new(component.Id, component.Version, component.Sha256, pinned,
                    added.Select(f => f.Path).ToList(), component.MinCoreVersion, [.. component.Requires],
                    Required: component.Required));
                foreach (var file in added) next.FileHashes.Add(file.Path, file.Digest);
            }
            else if (component.Required) return RepairChanged(language);
        }
        // Configuration may add an option, but cannot replace installed archives.
        // Only the repair branch may stage an already installed archive.
        if (previous?.PackComponents?.Any(part => refreshed.Contains(part.Id) &&
            (plan.KeepInstalled || comparer.Equals(catalog[part.Id].Sha256, part.Sha256))) == true)
            return RepairChanged(language);
        return CommitSelection(next);

        WorkshopOperationResult CommitSelection(WorkshopInstalledRecord candidate, bool preferencesOnly = false)
        {
            candidate.Files = [.. candidate.FileHashes.Keys];
            if (!candidate.Enabled)
                candidate.DisabledFiles = candidate.Files.Where(IsToggleablePlugin).Select(p => p + DisabledSuffix).ToList();
            candidate.Sha256 = PackDigest(candidate);
            if (!ValidPackInventory(candidate)) return RepairChanged(language);

            var owned = new Dictionary<string, string>(comparer);
            foreach (var part in previous?.PackComponents ?? [])
            {
                bool keep = retained.ContainsKey(part.Id);
                if (!keep && !refreshed.Contains(part.Id) && !plan.Removed.Any(c => comparer.Equals(c.Id, part.Id)))
                    return RepairChanged(language);
                foreach (string rel in part.Files)
                {
                    cancellation.ThrowIfCancellationRequested();
                    string path = CheckedSlot(root, LauncherModRollback.RecordedPath(previous!, rel));
                    if (foreign.Contains(Path.GetFullPath(Path.Combine(root, rel)))) return Conflict(rel);
                    if (keep)
                    {
                        // Do not hash, overwrite or re-adopt a locally edited retained component.
                        if (!File.Exists(path) && (!preferencesOnly || Occupied(path))) return Conflict(rel);
                        continue;
                    }
                    if (!Occupied(path))
                    {
                        if (item == null) return Conflict(rel);
                        continue;
                    }
                    if (KeepConfig(rel)) continue;
                    string digest = previous!.FileHashes[rel];
                    // The engine merges extra vehicles into these two tables. Bind
                    // the transaction to the observed bytes so rollback restores
                    // the player's exact pre-update tables, not the ZIP defaults.
                    if (OwnedUrsaMergedTable(previous, rel)) digest = ComputeFileSha256(path);
                    else if (!MatchesFile(root, path, digest)) return Conflict(rel);
                    owned.Add(path, digest);
                }
            }
            var writes = new List<StagedPartFile>();
            foreach (var file in staged)
            {
                string path = CheckedSlot(root, LauncherModRollback.RecordedPath(candidate, file.Path));
                if (foreign.Contains(Path.GetFullPath(Path.Combine(root, file.Path)))) return Conflict(file.Path);
                if (KeepConfig(file.Path))
                {
                    if (!File.Exists(path)) return Conflict(file.Path);
                    continue;
                }
                if (Occupied(path) && !owned.ContainsKey(path)) return Conflict(file.Path);
                writes.Add(file);
            }
            // Keep the next archive's default digest, never the player's current bytes.
            // A retired setting stays on disk but no longer belongs to this pack.
            var playerConfigs = candidate.Files.Where(KeepConfig).ToList();
            candidate.PlayerConfigs = playerConfigs.Count == 0 ? null : playerConfigs;
            return Commit(candidate, writes, owned);
        }

        WorkshopOperationResult Commit(WorkshopInstalledRecord record, List<StagedPartFile> changes,
            Dictionary<string, string> originals)
        {
            cancellation.ThrowIfCancellationRequested();
            if (!CurrentDeploymentTarget(target) || registry.InventoryStamp() != stamp) return RepairChanged(language);
            if (record.Enabled && record.PackLayout == "mods-dir" && LoaderConflict(root, changes.Select(f => f.Path)))
                return new(false, LoaderConflictMessage(language));
            if (item != null && record.PackLayout == "ursa-v2" && changes.Count > 0 &&
                QuarantineLegacyUrsa(root, record.PackTargetPrefix, foreign) is { } blocked)
                return Conflict(blocked);
            var publication = new ModPublication(root, "");
            try
            {
                string[] writes = changes.Select(f => LauncherModRollback.RecordedPath(record, f.Path)).ToArray();
                if (originals.Count > 0 || writes.Length > 0)
                    publication.Begin(registry, stamp, target, record, originals, writes);
                for (int i = 0; i < writes.Length; i++)
                    publication.Create(changes[i].Source, CheckedSlot(root, writes[i]), changes[i].Digest);
                publication.Register(registry, records, previous, record);
                publication.Prune();
                return new(true, Loc(language, "模组包组件已保存。", "模組包元件已儲存。",
                    "Pack components saved.", "パックの構成を保存しました。"), root, record)
                    {
                        Deployment = new(ModDeploymentStage.Registered),
                        DownloadedComponentCount = plan.RepairOnly ? 0 : plan.Downloads.Count
                    };
            }
            catch (Exception ex) when (InventoryError(ex))
            {
                LauncherLog.Write("workshop", $"Pack publication failed at {publication.Stage} ({ex.GetType().Name}).");
            }
            finally { publication.Finish(); }
            bool incomplete = publication.Compensation == ModCompensation.Incomplete;
            return new(false, incomplete ? IncompleteRollback(language, publication.RecoveryDirectory) :
                Loc(language, "无法保存组件，请检查磁盘空间和文件占用。", "無法儲存元件，請檢查磁碟空間和檔案佔用。",
                    "Could not save components. Check disk space and file locks.", "保存できません。空き容量とファイルの使用状況を確認してください。"))
                { Deployment = new(publication.Stage, publication.Compensation,
                    RecoveryDirectory: incomplete ? publication.RecoveryDirectory : null) };
        }
    }
}
