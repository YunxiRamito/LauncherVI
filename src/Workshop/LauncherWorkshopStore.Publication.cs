using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LauncherVI.Engine;

namespace LauncherVI;

internal enum ModDeploymentStage { Staging, Validation, Publishing, Registration, Registered }
internal enum ModCompensation { None, Restored, Incomplete }
internal enum ModSnapshotState { NotRequested, Available, Unavailable }

internal sealed record ModDeploymentResult(
    ModDeploymentStage Stage,
    ModCompensation Compensation = ModCompensation.None,
    ModSnapshotState Snapshot = ModSnapshotState.NotRequested,
    string? RecoveryDirectory = null,
    bool ConfigurationWarning = false);

internal static partial class LauncherWorkshopStore
{
    // Keep network/cache leases outside the repository lock. Each operation owns
    // one package, including any supplemental downloads, until its last target.
    private sealed class PackageStage : IDisposable
    {
        // Keep the whole operation active between component downloads and until
        // publication or compensation has released its last staging file.
        private readonly IDisposable _batch = DownloadPackageCache.BeginBatch();
        private string? _root;
        internal string Root => _root ??= CreateStage();
        internal string Package => Path.Combine(Root, "package.zip");

        private FileStream? _reader;

        // Deny writes and replacement while waiting for the repository lock.
        internal void Pin() => _reader = File.OpenRead(Package);

        internal async Task<(bool Ok, string Error, string Sha256)> DownloadAsync(
            WorkshopItem item, Uri uri, IProgress<double>? progress, CancellationToken cancellation,
            HttpClient? client, string language)
        {
            try
            {
                var result = await DownloadItemAsync(item, uri, Package, progress, cancellation, client, language)
                    .ConfigureAwait(false);
                if (!result.Ok || item.Kind.Equals("plugin", StringComparison.OrdinalIgnoreCase)) return result;
                await AppendLeonidaSubAsync(item, Package, progress, cancellation, client, language).ConfigureAwait(false);
                Pin();
                return result;
            }
            catch (Exception error) when (item.Kind == "mod" &&
                error is IOException or InvalidDataException or UnauthorizedAccessException or HttpRequestException)
            {
                return (false, error.Message, "");
            }
        }

        internal static string FileName(WorkshopItem item, Uri uri)
        {
            string name = Path.GetFileName(uri.AbsolutePath);
            return item.PackageHosting.Length == 0 && !string.IsNullOrWhiteSpace(name) &&
                name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0
                ? name : LauncherPaths.SafeSegment(item.Id) + ".zip";
        }

        internal static string CreateStage()
        {
            string path = Path.Combine(LauncherPaths.CacheDir, "workshop-staging", Guid.NewGuid().ToString("N"));
            if (LauncherPaths.HasReparsePoint(LauncherPaths.DataDir, path) || Occupied(path))
                throw new IOException("Unsafe workshop staging directory.");
            return Directory.CreateDirectory(path).FullName;
        }

        public void Dispose()
        {
            try
            {
                _reader?.Dispose();
                if (_root != null) LauncherPaths.DeleteTree(_root);
            }
            finally { _batch.Dispose(); }
        }
    }

    private static string OperationBusy(string language) => Loc(language,
        "启动或安装操作正在进行，请稍后再试。", "啟動或安裝操作正在進行，請稍後再試。",
        "A launch or installation is in progress. Try again later.",
        "起動またはインストール中です。しばらくしてから再試行してください。");

    internal static bool CurrentDeploymentTarget(ModTargetBuild target)
    {
        if (target.IsCustom) return target == CustomModTarget();
        // Standalone destination resolvers have no selected build.
        if (target.Version.Length == 0 && target.BuildId.Length == 0 && target.FileName.Length == 0) return true;
        var live = LauncherInstalledBuilds.Find(target.Repo, target.Version, target.BuildId);
        return live != null && LauncherWorkshopRegistry.SameNormalizedPath(live.Directory, target.Directory) &&
            live.FileName.Equals(target.FileName, StringComparison.OrdinalIgnoreCase) &&
            LauncherPaths.TryResolveFileInside(live.Directory, live.FileName, out _);
    }

    // The outer operation spans network waits. Never infer lease ownership
    // from IsBusy, which may describe a different launch or update.
    private static Task<WorkshopOperationResult> PublishModAsync(ModTargetBuild target,
        CancellationToken cancellation, string language, Func<WorkshopOperationResult> publish) =>
        PublishModAsync(target, cancellation, language, _ => publish());

    private static async Task<WorkshopOperationResult> PublishModAsync(ModTargetBuild target,
        CancellationToken cancellation, string language, Func<bool, WorkshopOperationResult> publish,
        bool repoWriteHeld = false)
    {
        cancellation.ThrowIfCancellationRequested();
        try
        {
            var acquire = AcquireRepoWriteLock;
            using var lease = repoWriteHeld || acquire == null ? null :
                await acquire(target.Repo, cancellation).ConfigureAwait(false);
            cancellation.ThrowIfCancellationRequested();
            lock (LauncherWorkshopRegistry.MutationGate)
            {
                cancellation.ThrowIfCancellationRequested();
                if ((target.IsCustom || repoWriteHeld || acquire != null) && !CurrentDeploymentTarget(target))
                    return RepairChanged(language) with { Deployment = new(ModDeploymentStage.Validation) };
                var result = publish(repoWriteHeld || lease != null);
                return result.Deployment != null ? result : result with
                {
                    Deployment = new(result.Ok ? ModDeploymentStage.Registered : ModDeploymentStage.Validation)
                };
            }
        }
        catch (Exception error) when (InventoryError(error))
        {
            return new(false, error.Message) { Deployment = new(ModDeploymentStage.Validation) };
        }
    }

    private static string DeploymentWarning(string language, ModDeploymentResult result)
    {
        string warning = result.Snapshot == ModSnapshotState.Unavailable ? Loc(language,
            "本次更新没有可用的回滚点。", "本次更新沒有可用的回滾點。",
            "No rollback snapshot is available for this update.", "今回の更新には復元用のバックアップがありません。") : "";
        if (result.ConfigurationWarning)
            warning += " " + Loc(language, "部分个人配置未能应用。", "部分個人設定未能套用。",
                "Some personal settings could not be applied.", "一部の個人設定を適用できませんでした。");
        return warning.Trim();
    }

    // One outstanding publication per physical destination, including shared
    // AppDataMods roots. Cache eviction must never discard the only originals.
    private static string PublicationDirectory(string root)
    {
        string key = LauncherWorkshopRegistry.NormalizePath(root).ToUpperInvariant();
        return Path.Combine(LauncherPaths.DataDir, "workshop-recovery",
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))));
    }

    private sealed record OriginalFile(string Relative, string Digest);
    private sealed record PublicationPlan(int Schema, ModTargetBuild Target, string Root, string Id,
        string InventoryBefore, string RecordAfter, OriginalFile[] Originals, string[] Writes);

    private static string RecordDigest(WorkshopInstalledRecord record) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(record)));

    private static WorkshopOperationResult RecoveryBlocked(string language, string folder) =>
        new(false, IncompleteRollback(language, folder))
        {
            Deployment = new(ModDeploymentStage.Validation, ModCompensation.Incomplete, RecoveryDirectory: folder)
        };

    private static string CheckedSlot(string root, string relative)
    {
        if (string.IsNullOrEmpty(relative) || !LocalModMigration.SafeRelative(relative) ||
            !LauncherPaths.TryResolveInside(root, relative, out var path) ||
            LauncherPaths.HasReparsePoint(root, Path.GetDirectoryName(path)!) ||
            (Occupied(path) && !LauncherPaths.TryResolveFileInside(root, path, out _)))
            throw new InvalidDataException("Unsafe Mod publication path.");
        bool disabled = relative.EndsWith(DisabledSuffix, StringComparison.OrdinalIgnoreCase);
        string active = disabled ? relative[..^DisabledSuffix.Length] : relative;
        if (IsToggleablePlugin(active) && Occupied(disabled ? path[..^DisabledSuffix.Length] : path + DisabledSuffix))
            throw new InvalidDataException("Mod enabled/disabled conflict.");
        return path;
    }

    private static WorkshopOperationResult? RecoverPublication(string root, ModTargetBuild target,
        LauncherWorkshopRegistry registry, string language, bool allowRecovery)
    {
        string folder = PublicationDirectory(root);
        try
        {
            if (LauncherPaths.HasReparsePoint(LauncherPaths.DataDir, folder))
                return RecoveryBlocked(language, folder);
            if (!Occupied(folder)) return null;
            if (!allowRecovery || !Monitor.IsEntered(LauncherWorkshopRegistry.MutationGate) ||
                !LauncherPaths.TryResolveFileInside(folder, "publication.json", out string journal))
                return RecoveryBlocked(language, folder);

            using (var stream = File.Open(journal, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                if (stream.Length is 0 or > MaxJournalBytes ||
                    JsonSerializer.Deserialize<PublicationPlan>(stream) is not { Schema: 1 } plan ||
                    plan.Target != target || !LauncherWorkshopRegistry.SameNormalizedPath(plan.Root, root) ||
                    string.IsNullOrWhiteSpace(plan.Id) || plan.RecordAfter is not { Length: 64 } ||
                    plan.Originals == null || plan.Writes == null || (plan.Writes.Length == 0 && plan.Originals.Length == 0) ||
                    !ReconcilePublication(root, folder, registry, plan))
                    return RecoveryBlocked(language, folder);
            }

            // A previous process's journal never authorizes deletion, even of
            // its own purported backups. Retain the evidence outside the live key.
            Directory.Move(folder, folder + ".resolved-" + Guid.NewGuid().ToString("N"));
            return null;
        }
        catch (Exception error) when (InventoryError(error))
        {
            LauncherLog.Write("workshop", $"Unresolved Mod publication at {folder}: {error.Message}");
            return RecoveryBlocked(language, folder);
        }
    }

    private const int MaxJournalBytes = 16 * 1024 * 1024;

    private static bool ReconcilePublication(string root, string folder, LauncherWorkshopRegistry registry,
        PublicationPlan plan)
    {
        string stamp = registry.InventoryStamp();
        var records = registry.ReadInventory();
        var matches = records.Where(r => LauncherWorkshopRegistry.MatchesModTarget(
            r, "mod", plan.Id, plan.Target.Repo, root)).ToArray();
        if (matches.Length > 1) return false;
        var current = matches.SingleOrDefault();
        bool committed = current != null && RecordDigest(current) == plan.RecordAfter;
        if (!committed && stamp != plan.InventoryBefore) return false;
        if (current is { PackLayout: "ursa-v1" or "ursa-v2" } && !ValidPackInventory(current)) return false;

        // Derive the permitted restore locations and hashes independently from
        // the live inventory. A journal entry alone never establishes ownership.
        var registered = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var foreign = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var record in records.Where(r => r.Kind == "mod" &&
            SharesDeploymentRoot(current, root, r.InstalledPath)))
        {
            foreach (string rel in record.Files)
            {
                if (string.IsNullOrEmpty(rel) || !LocalModMigration.SafeRelative(rel) ||
                    !LauncherPaths.TryResolveInside(record.InstalledPath, rel, out var path)) return false;
                if (record != current)
                {
                    foreign.Add(path);
                    foreign.Add(path + DisabledSuffix);
                    continue;
                }
                string actual = LauncherModRollback.RecordedPath(record, rel);
                if (IsToggleablePlugin(rel) && (actual == rel) != record.Enabled) return false;
                if (!registered.TryAdd(actual == rel ? path : path + DisabledSuffix,
                    record.FileHashes.GetValueOrDefault(rel, ""))) return false;
            }
        }

        var writes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string relative in plan.Writes)
        {
            string path = CheckedSlot(root, relative);
            if (!writes.Add(path) || foreign.Contains(path)) return false;
            if (committed && (!registered.TryGetValue(path, out string? digest) ||
                !(OwnedUrsaMergedTable(current!, relative) ? File.Exists(path) : MatchesFile(root, path, digest))))
                return false;
        }

        var originals = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var restore = new List<(string Relative, string Backup, string Digest)>();
        for (int i = 0; i < plan.Originals.Length; i++)
        {
            var file = plan.Originals[i];
            if (file == null || file.Digest is not { Length: 64 }) return false;
            string path = CheckedSlot(root, file.Relative);
            if (!originals.Add(path) || foreign.Contains(path)) return false;
            if (committed)
            {
                if (!writes.Contains(path) && Occupied(path)) return false;
                continue;
            }

            if (!registered.TryGetValue(path, out string? digest)) return false;
            if (digest != file.Digest)
            {
                // Only an already-owned generated table can differ from the
                // original package. Still verify the exact transaction backup.
                if (current == null || !OwnedUrsaMergedTable(current, file.Relative) ||
                    !HostedDownloads.Digest(file.Digest)) return false;
                digest = file.Digest;
            }
            if (Occupied(path))
            {
                if (!MatchesFile(root, path, digest)) return false;
                continue;
            }
            string backup = Path.Combine(folder, $"prior-{i}");
            if (!MatchesFile(folder, backup, digest)) return false;
            restore.Add((file.Relative, backup, digest));
        }
        // Even identical unregistered bytes might have been placed by a user.
        if (!committed && writes.Any(path => !originals.Contains(path) && Occupied(path))) return false;
        if (registry.InventoryStamp() != stamp) return false;
        foreach (var file in restore)
        {
            string path = CheckedSlot(root, file.Relative);
            if (Occupied(path) || !MatchesFile(folder, file.Backup, file.Digest) ||
                registry.InventoryStamp() != stamp) return false;
            PublishCopy(file.Backup, path, file.Digest);
        }
        return registry.InventoryStamp() == stamp;
    }

    private static bool MatchesFile(string root, string path, string digest) =>
        LauncherPaths.TryResolveFileInside(root, path, out _) &&
        ComputeFileSha256(path).Equals(digest, StringComparison.OrdinalIgnoreCase);

    private static void PublishCopy(string source, string destination, string digest)
    {
        string parent = Path.GetDirectoryName(destination)!;
        string pending = Path.Combine(parent, $".vi-{Guid.NewGuid():N}.tmp");
        using var input = File.OpenRead(source);
        var output = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (output)
            {
                input.CopyTo(output);
                output.Flush(flushToDisk: true);
            }
            if (!MatchesFile(parent, pending, digest)) throw new InvalidDataException("Mod payload changed.");
            File.Move(pending, destination, overwrite: false);
        }
        catch
        {
            File.Delete(pending);
            throw;
        }
    }

    // The atomic ledger replacement is the commit point. Until then we own
    // only the files we created and the originals we moved out of the way.
    internal sealed class ModPublication(string root, string stage) : IDisposable
    {
        private readonly List<(string Original, string Backup, string Digest)> _backups = [];
        private readonly List<(string Path, string Hash)> _created = [];
        private readonly HashSet<string> _directories = new(StringComparer.OrdinalIgnoreCase);
        internal ModDeploymentStage Stage { get; private set; } = ModDeploymentStage.Validation;
        internal ModCompensation Compensation { get; private set; }

        private FileStream? _journal;
        private LauncherWorkshopRegistry? _registry;
        private string? _inventoryStamp;
        internal string RecoveryDirectory { get; } = PublicationDirectory(root);

        internal void Begin(LauncherWorkshopRegistry registry, string stamp, ModTargetBuild target,
            WorkshopInstalledRecord next, Dictionary<string, string> owned, string[] writes)
        {
            if (!Monitor.IsEntered(LauncherWorkshopRegistry.MutationGate) ||
                LauncherPaths.HasReparsePoint(LauncherPaths.DataDir, RecoveryDirectory) ||
                Occupied(RecoveryDirectory) || registry.InventoryStamp() != stamp)
                throw new IOException("Mod publication state changed.");

            var originals = owned.Select(pair => new OriginalFile(
                Path.GetRelativePath(root, pair.Key).Replace('\\', '/'), pair.Value)).ToArray();
            var plan = new PublicationPlan(1, target, root, next.Id, stamp, RecordDigest(next), originals, writes);
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(plan);
            // Removing the final optional component can retire files without writing any.
            if (bytes.Length > MaxJournalBytes || (writes.Length == 0 && (next.PackComponents == null || originals.Length == 0)))
                throw new InvalidDataException("Invalid Mod publication plan.");

            Stage = ModDeploymentStage.Publishing;
            foreach (string relative in writes)
            {
                string slot = CheckedSlot(root, relative);
                if (Occupied(slot) && !owned.ContainsKey(slot))
                    throw new IOException($"Mod destination changed: {relative}");
            }

            Directory.CreateDirectory(RecoveryDirectory);
            _journal = File.Open(Path.Combine(RecoveryDirectory, "publication.json"),
                FileMode.CreateNew, FileAccess.Write, FileShare.None);
            _registry = registry;
            _inventoryStamp = stamp;
            _journal.Write(bytes);
            _journal.Flush(flushToDisk: true);

            foreach (var file in originals)
            {
                string path = CheckedSlot(root, file.Relative);
                if (!MatchesFile(root, path, file.Digest))
                    throw new InvalidDataException("Mod file changed before backup.");
                string backup = Path.Combine(RecoveryDirectory, $"prior-{_backups.Count}");
                File.Move(path, backup);
                _backups.Add((path, backup, file.Digest));
                if (!MatchesFile(RecoveryDirectory, backup, file.Digest))
                    throw new InvalidDataException("Mod backup changed.");
            }
        }

        internal void Create(string source, string destination, string digest)
        {
            string parent = Path.GetDirectoryName(destination)!;
            if (LauncherPaths.HasReparsePoint(root, parent))
                throw new InvalidDataException("Mod destination changed during installation.");
            for (var dir = parent; dir != null && !Directory.Exists(dir); dir = Path.GetDirectoryName(dir))
                _directories.Add(dir);
            Directory.CreateDirectory(parent);
            PublishCopy(source, destination, digest);
            _created.Add((destination, digest));
        }

        internal void Register(LauncherWorkshopRegistry registry, List<WorkshopInstalledRecord> records,
            WorkshopInstalledRecord? previous, WorkshopInstalledRecord next)
        {
            Stage = ModDeploymentStage.Registration;
            if (_journal != null && (registry.InventoryStamp() != _inventoryStamp ||
                _created.Any(f => !MatchesFile(root, f.Path, f.Hash))))
                throw new IOException("Mod publication changed before registration.");
            if (previous != null) records.Remove(previous);
            records.Add(next);
            registry.Save(records);
            Stage = ModDeploymentStage.Registered;
        }

        internal void Prune()
        {
            foreach (var (original, _, _) in _backups)
                if (!File.Exists(original)) PruneEmptyParents(Path.GetDirectoryName(original), root);
        }

        internal void Finish()
        {
            try
            {
                if (Stage is ModDeploymentStage.Publishing or ModDeploymentStage.Registration)
                {
                    Compensation = ModCompensation.Incomplete;
                    if (_registry != null && _registry.InventoryStamp() != _inventoryStamp) return;
                    // Unlike restart recovery these paths come solely from successful
                    // operations in this process, never from a deserialized plan.
                    foreach (var (file, digest) in _created)
                    {
                        if (!Occupied(file)) continue;
                        if (!MatchesFile(root, file, digest)) return;
                        File.Delete(file);
                    }
                    foreach (string dir in _directories.OrderByDescending(d => d.Length))
                    {
                        if (!LauncherPaths.HasReparsePoint(root, dir) && Directory.Exists(dir) &&
                            !Directory.EnumerateFileSystemEntries(dir).Any())
                            Directory.Delete(dir, recursive: false);
                    }
                    foreach (var (original, backup, digest) in _backups)
                    {
                        string parent = Path.GetDirectoryName(original)!;
                        if (LauncherPaths.HasReparsePoint(root, parent) ||
                            !MatchesFile(RecoveryDirectory, backup, digest)) return;
                        Directory.CreateDirectory(parent);
                        File.Move(backup, original, overwrite: false);
                    }
                    Compensation = ModCompensation.Restored;
                }
                if (_journal != null)
                {
                    if (Stage == ModDeploymentStage.Registered)
                        foreach (var (_, backup, digest) in _backups)
                        {
                            if (!MatchesFile(RecoveryDirectory, backup, digest))
                                throw new IOException("Mod backup changed.");
                            File.Delete(backup);
                        }
                    _journal.Dispose();
                    File.Delete(Path.Combine(RecoveryDirectory, "publication.json"));
                    Directory.Delete(RecoveryDirectory, recursive: false);
                }
            }
            catch (Exception error) when (InventoryError(error))
            {
                LauncherLog.Write("workshop", $"Mod publication cleanup failed at {RecoveryDirectory}: {error.Message}");
            }
            finally
            {
                Dispose();
                if (Compensation == ModCompensation.Incomplete)
                    LauncherLog.Write("workshop", $"Mod rollback incomplete, retained backups at {RecoveryDirectory}");
                if (stage.Length > 0) LauncherPaths.DeleteTree(stage);
            }
        }

        public void Dispose() => _journal?.Dispose();
    }
}
