using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using LauncherVI.Engine;

namespace LauncherVI;

internal sealed class ModRollbackSnapshot
{
    [JsonPropertyName("key")]
    public string Key { get; set; } = string.Empty;

    [JsonPropertyName("modId")]
    public string ModId { get; set; } = string.Empty;

    [JsonPropertyName("targetRepo")]
    public string TargetRepo { get; set; } = string.Empty;

    [JsonPropertyName("installedPath")]
    public string InstalledPath { get; set; } = string.Empty;

    [JsonPropertyName("previousVersion")]
    public string PreviousVersion { get; set; } = string.Empty;

    [JsonPropertyName("updatedToVersion")]
    public string UpdatedToVersion { get; set; } = string.Empty;

    [JsonPropertyName("updatedLayout")]
    public string? UpdatedLayout { get; set; }

    [JsonPropertyName("updatedSha256")]
    public string? UpdatedSha256 { get; set; }

    [JsonPropertyName("updatedInstallId")]
    public string? UpdatedInstallId { get; set; }

    [JsonPropertyName("updatedAt")]
    public string? UpdatedAt { get; set; }

    [JsonPropertyName("createdAt")]
    public string CreatedAt { get; set; } = string.Empty;

    [JsonPropertyName("previousRecord")]
    public WorkshopInstalledRecord? PreviousRecord { get; set; }

    [JsonPropertyName("hashes")]
    public Dictionary<string, string> Hashes { get; set; } = [];

    [JsonPropertyName("backedUpFiles")]
    public List<string> BackedUpFiles { get; set; } = [];
}

internal sealed record ModRollbackResult(
    bool Ok,
    string Message,
    string? RestoredVersion = null,
    string? SkippedVersion = null);

/// <summary>
/// Keeps the single most recent pre-update snapshot per mod installation so a broken
/// update can be rolled back cleanly without losing user configs.
/// </summary>
internal static class LauncherModRollback
{
    private const string SnapshotFileName = "snapshot.json";
    private const string FilesFolderName = "files";
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    internal static string RootDir => Path.Combine(LauncherPaths.CacheDir, "mod-rollback");

    internal static string ComputeKey(string modId, string targetRepo, string installedPath)
    {
        string raw = $"{modId.Trim().ToLowerInvariant()}|{targetRepo.Trim().ToLowerInvariant()}|{LauncherWorkshopRegistry.NormalizePath(installedPath)}";
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(raw));
        return Convert.ToHexString(hash)[..16].ToLowerInvariant();
    }

    internal static string SnapshotDirFor(string key) => Path.Combine(RootDir, key);

    private static bool StorageSafe(string path) =>
        !LauncherPaths.HasReparsePoint(LauncherPaths.DataDir, path);

    private static bool SnapshotError(Exception error) =>
        error is IOException or UnauthorizedAccessException or ArgumentException or JsonException
            or InvalidDataException or NotSupportedException or InvalidOperationException;

    internal static bool CaptureBeforeUpdate(WorkshopInstalledRecord installed, string nextVersion)
    {
        using var pending = Prepare(installed, nextVersion, null);
        return pending?.Publish() == true;
    }

    internal static PendingSnapshot? CaptureBeforeUpdate(WorkshopInstalledRecord installed, WorkshopInstalledRecord next)
    {
        if (next is not { Kind: "mod", SourceType: "workshop" } ||
            !string.Equals(installed.Id, next.Id, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(installed.TargetRepo, next.TargetRepo, StringComparison.OrdinalIgnoreCase) ||
            installed.TargetVersion != next.TargetVersion || installed.TargetBuildId != next.TargetBuildId ||
            !LauncherWorkshopRegistry.SameNormalizedPath(installed.InstalledPath, next.InstalledPath) ||
            !SupportedTransition(installed, next)) return null;
        return Prepare(installed, next.Version, next);
    }

    private static bool SupportedTransition(WorkshopInstalledRecord previous, WorkshopInstalledRecord next)
    {
        if (previous.InstallLayout == next.InstallLayout) return true;
        // A layout change is not generally reversible. Restrict it to the pinned
        // v8 package and the exact legacy tree the installer can retire.
        return LauncherWorkshopStore.IsMisplacedPandaMart(previous) &&
            previous.Files.All(f => f.StartsWith("mods/", StringComparison.OrdinalIgnoreCase)) &&
            next is { Id: "PandaMart", Version: "8", InstallLayout: LauncherWorkshopCatalogParser.LayoutVisePlugins } &&
            string.Equals(next.Sha256, LauncherWorkshopCatalogParser.PandaMartV8Hash, StringComparison.OrdinalIgnoreCase);
    }

    internal sealed class PendingSnapshot(string staged, string destination, string manifest,
        IReadOnlyDictionary<string, string> hashes) : IDisposable
    {
        private readonly string _displaced = staged + ".old";
        private bool _attempted;
        private bool _reserved;
        private bool _published;

        // Complete the fallible moves before touching the installation. The mutation
        // gate excludes readers until registration commits or Dispose restores the old point.
        internal bool Reserve()
        {
            if (_attempted) return _reserved;
            _attempted = true;
            try
            {
                if (!StorageSafe(destination) || !StorageSafe(staged) ||
                    !LauncherPaths.TryResolveFileInside(staged, SnapshotFileName, out var metadata) ||
                    File.ReadAllText(metadata, Encoding.UTF8) != manifest) return false;
                string files = Path.Combine(staged, FilesFolderName);
                if (!StorageSafe(files)) return false;
                foreach (var (name, hash) in hashes)
                    if (!LauncherPaths.TryResolveFileInside(files, name, out var backup) ||
                        !string.Equals(LauncherWorkshopStore.ComputeFileSha256(backup), hash, StringComparison.OrdinalIgnoreCase))
                        return false;

                if (Directory.Exists(destination)) Directory.Move(destination, _displaced);
                Directory.Move(staged, destination);
                _reserved = true;
                return true;
            }
            catch (Exception error) when (SnapshotError(error))
            {
                LauncherLog.Write("workshop", $"Snapshot publication failed: {error.Message}");
                RestorePrevious();
                return false;
            }
        }

        internal bool Publish()
        {
            if (!Reserve()) return false;
            _published = true;
            TryDeleteDirectory(_displaced);
            return true;
        }

        private void RestorePrevious()
        {
            try
            {
                if (_reserved) Directory.Move(destination, staged);
                if (Directory.Exists(_displaced)) Directory.Move(_displaced, destination);
            }
            catch (Exception restore) when (SnapshotError(restore))
            {
                LauncherLog.Write("workshop", $"Could not restore snapshot from {_displaced}: {restore.Message}");
            }
        }

        public void Dispose()
        {
            if (_reserved && !_published) RestorePrevious();
            TryDeleteDirectory(staged);
        }
    }

    private static PendingSnapshot? Prepare(WorkshopInstalledRecord installed, string nextVersion, WorkshopInstalledRecord? next)
    {
        string? tempDir = null;
        try
        {
            if (installed is not { Kind: "mod", SourceType: "workshop", Files.Count: > 0 } ||
                string.IsNullOrWhiteSpace(installed.Id) || !Directory.Exists(installed.InstalledPath) ||
                !StorageSafe(RootDir) || LauncherWorkshopStore.GetModHealth(installed) != ModHealth.Ready)
                return null;

            string key = ComputeKey(installed.Id, installed.TargetRepo, installed.InstalledPath);
            string dir = SnapshotDirFor(key);
            if (!StorageSafe(dir)) return null;
            tempDir = dir + ".tmp-" + Guid.NewGuid().ToString("N");
            string filesDir = Path.Combine(tempDir, FilesFolderName);
            Directory.CreateDirectory(filesDir);
            var snapshot = new ModRollbackSnapshot
            {
                Key = key,
                ModId = installed.Id,
                TargetRepo = installed.TargetRepo,
                InstalledPath = installed.InstalledPath,
                PreviousVersion = installed.Version,
                UpdatedToVersion = nextVersion,
                UpdatedLayout = next?.InstallLayout,
                UpdatedSha256 = next?.Sha256,
                UpdatedInstallId = next?.InstallId,
                UpdatedAt = next?.InstalledAt,
                CreatedAt = DateTime.UtcNow.ToString("o"),
                PreviousRecord = installed,
            };
            foreach (string rel in installed.Files)
            {
                string actual = RecordedPath(installed, rel);
                if (!LauncherPaths.TryResolveFileInside(installed.InstalledPath, actual, out var source) ||
                    !LauncherPaths.TryResolveInside(filesDir, actual, out var dest))
                    return null;
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                File.Copy(source, dest, overwrite: false);
                // Reserve verifies the finished copy against the ledger. Configs may
                // contain player edits, so remember their actual contents instead.
                string? digest = IsConfig(rel) ? LauncherWorkshopStore.ComputeFileSha256(dest) :
                    installed.FileHashes.GetValueOrDefault(rel);
                if (string.IsNullOrEmpty(digest)) return null;
                snapshot.BackedUpFiles.Add(actual);
                snapshot.Hashes.Add(actual, digest);
            }

            string manifest = JsonSerializer.Serialize(snapshot, JsonOptions);
            File.WriteAllText(Path.Combine(tempDir, SnapshotFileName), manifest, Encoding.UTF8);
            var pending = new PendingSnapshot(tempDir, dir, manifest, snapshot.Hashes);
            tempDir = null;
            return pending;
        }
        catch (Exception error) when (SnapshotError(error))
        {
            LauncherLog.Write("workshop", $"备份旧版本失败：{error.Message}");
            return null;
        }
        finally
        {
            if (tempDir != null) TryDeleteDirectory(tempDir);
        }
    }

    internal static bool IsConfig(string rel) =>
        Path.GetExtension(rel).ToLowerInvariant() is ".ini" or ".txt" or ".json" or ".toml" or ".cfg" or ".xml" or ".yaml" or ".yml";

    internal static string RecordedPath(WorkshopInstalledRecord record, string rel) =>
        record.DisabledFiles.Contains(rel + LauncherWorkshopStore.DisabledSuffix, StringComparer.OrdinalIgnoreCase)
            ? rel + LauncherWorkshopStore.DisabledSuffix : rel;

    internal static ModRollbackSnapshot? FindSnapshot(WorkshopInstalledRecord current)
    {
        lock (LauncherWorkshopRegistry.MutationGate)
            return ReadSnapshot(current);
    }

    private static ModRollbackSnapshot? ReadSnapshot(WorkshopInstalledRecord current)
    {
        try
        {
            if (current is not { Kind: "mod", SourceType: "workshop" }) return null;
            string key = ComputeKey(current.Id, current.TargetRepo, current.InstalledPath);
            string dir = SnapshotDirFor(key);
            if (!StorageSafe(dir) || !LauncherPaths.TryResolveFileInside(dir, SnapshotFileName, out string jsonPath))
                return null;
            var snapshot = JsonSerializer.Deserialize<ModRollbackSnapshot>(File.ReadAllText(jsonPath, Encoding.UTF8));
            if (snapshot?.PreviousRecord is not { Kind: "mod", SourceType: "workshop", Files.Count: > 0,
                    DisabledFiles: not null, FileHashes: not null, ProxyFiles: not null } previous ||
                snapshot.Key != key || snapshot.BackedUpFiles?.Count != previous.Files.Count ||
                snapshot.Hashes?.Count != previous.Files.Count || snapshot.UpdatedToVersion != current.Version ||
                previous.Version != snapshot.PreviousVersion ||
                !string.Equals(previous.Id, current.Id, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(previous.TargetRepo, current.TargetRepo, StringComparison.OrdinalIgnoreCase) ||
                !LauncherWorkshopRegistry.SameNormalizedPath(previous.InstalledPath, current.InstalledPath) ||
                previous.TargetVersion != current.TargetVersion || previous.TargetBuildId != current.TargetBuildId ||
                (snapshot.UpdatedLayout == null
                    ? previous.Version == current.Version || previous.InstallLayout != current.InstallLayout
                    : snapshot.UpdatedLayout != current.InstallLayout || snapshot.UpdatedSha256 != current.Sha256 ||
                      snapshot.UpdatedAt != current.InstalledAt || snapshot.UpdatedInstallId != current.InstallId ||
                      !SupportedTransition(previous, current)))
                return null;
            return snapshot;
        }
        catch (Exception error) when (SnapshotError(error)) { return null; }
    }

    internal static async Task<ModRollbackResult> RollbackAsync(WorkshopInstalledRecord current,
        Func<string, CancellationToken, Task<IDisposable>> acquire,
        Func<string, string, bool> skip, CancellationToken cancellation = default)
    {
        try
        {
            cancellation.ThrowIfCancellationRequested();
            using var writeLock = await acquire(current.TargetRepo, cancellation).ConfigureAwait(false)
                ?? throw new InvalidOperationException("仓库写锁不可用。");
            return await Task.Run(() =>
            {
                using var batch = DownloadPackageCache.BeginBatch();
                if (LauncherWorkshopStore.FindRunningProcessLockingRepo(current.InstalledPath) != null)
                    return new ModRollbackResult(false, "请先关闭游戏。");
                lock (LauncherWorkshopRegistry.MutationGate)
                {
                    var snapshot = FindSnapshot(current);
                    if (snapshot?.PreviousRecord is not { } previous)
                        return new ModRollbackResult(false, "未找到可用的历史版本备份。");

                    string dir = SnapshotDirFor(ComputeKey(current.Id, current.TargetRepo, current.InstalledPath));
                    string filesDir = Path.Combine(dir, FilesFolderName);
                    if (!StorageSafe(filesDir) || !Directory.Exists(filesDir))
                        return new ModRollbackResult(false, "备份文件已缺失。");

                    LauncherWorkshopStore.RestoreModSnapshot(current, previous, filesDir, snapshot.Hashes, cancellation);
                    TryDeleteDirectory(dir);
                    // The files are already restored. A preference failure cannot undo the rollback.
                    bool skipped;
                    try { skipped = skip(current.Id, current.Version); }
                    catch (Exception) { skipped = false; }
                    return new ModRollbackResult(true, string.Empty, previous.Version, skipped ? current.Version : null);
                }
            }, cancellation).ConfigureAwait(false);
        }
        catch (Exception error) when (SnapshotError(error))
        {
            LauncherLog.Write("workshop", $"回滚 {current.Id} 失败：{error.Message}");
            return new ModRollbackResult(false, error.Message);
        }
    }

    internal static void TryDeleteDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}

internal static partial class LauncherWorkshopStore
{
    // Called under the same repository and ledger locks used for deployment.
    internal static void RestoreModSnapshot(WorkshopInstalledRecord expected, WorkshopInstalledRecord previous,
        string filesDir, Dictionary<string, string> hashes, CancellationToken cancellation)
    {
        var registry = LauncherWorkshopRegistry.Default();
        var records = registry.ReadInventory();
        var matches = records.Where(r => LauncherWorkshopRegistry.MatchesModTarget(
            r, "mod", expected.Id, expected.TargetRepo, expected.InstalledPath)).ToArray();
        if (matches is not [var current] || !SameInstall(current, expected) ||
            !IsCurrentCustomRecord(current) || !IsCurrentCustomRecord(previous) ||
            ModInstallId(current) != ModInstallId(expected) || current.SourceType != "workshop" ||
            GetModHealth(current) != ModHealth.Ready)
            throw new InvalidDataException("安装状态已改变，请刷新后重试。");

        records.Remove(current);
        string root = current.InstalledPath;
        var retained = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var other in records.Where(r => r.Kind == "mod"))
            foreach (string rel in other.Files)
                if (LauncherPaths.TryResolveInside(other.InstalledPath, rel, out var path))
                    retained.Add(path);

        var keep = ModMenu.ModifiedConfigs(current);
        var owned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string rel in current.Files)
        {
            cancellation.ThrowIfCancellationRequested();
            string actual = LauncherModRollback.RecordedPath(current, rel);
            if (!LauncherPaths.TryResolveFileInside(root, actual, out string path) ||
                retained.Contains(Path.Combine(root, rel)))
                throw new InvalidDataException($"文件归属已改变：{rel}");
            if (keep.Contains(rel)) continue;
            if (!ViseFileMatches(current, rel, path))
            {
                if (!LauncherModRollback.IsConfig(rel)) throw new InvalidDataException($"文件已修改：{rel}");
                keep.Add(rel);
                continue;
            }
            owned.Add(path);
        }

        var restore = new List<(string Source, string Target, string Digest)>();
        var planned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var disabled = new List<string>();
        foreach (string rel in previous.Files)
        {
            cancellation.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(rel) || !LocalModMigration.SafeRelative(rel) ||
                rel.EndsWith(DisabledSuffix, StringComparison.OrdinalIgnoreCase) ||
                !LauncherPaths.TryResolveInside(root, rel, out string path) || !planned.Add(path) ||
                LauncherPaths.HasReparsePoint(root, Path.GetDirectoryName(path)!) || retained.Contains(path))
                throw new InvalidDataException("备份目录或文件归属已改变。");
            string backup = LauncherModRollback.RecordedPath(previous, rel);
            if (!hashes.TryGetValue(backup, out var hash) ||
                !LauncherPaths.TryResolveFileInside(filesDir, backup, out var source) ||
                !string.Equals(ComputeFileSha256(source), hash, StringComparison.OrdinalIgnoreCase) ||
                (!LauncherModRollback.IsConfig(rel) && !string.Equals(previous.FileHashes.GetValueOrDefault(rel),
                    hash, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException($"备份文件缺失或已修改：{rel}");
            // PandaMart migration leaves the customized legacy INI in place.
            // Reuse only the exact saved bytes, without moving either user copy.
            if (previous.InstallLayout != current.InstallLayout &&
                rel.Equals("mods/plugins/pandamart.ini", StringComparison.OrdinalIgnoreCase) &&
                LauncherPaths.TryResolveFileInside(root, rel, out var existing) &&
                string.Equals(ComputeFileSha256(existing), hash, StringComparison.OrdinalIgnoreCase))
                keep.Add(rel);
            if (keep.Contains(rel)) continue;
            if ((Occupied(path) && !owned.Contains(path)) || (IsToggleablePlugin(rel) &&
                Occupied(path + DisabledSuffix) && !owned.Contains(path + DisabledSuffix)))
                throw new InvalidDataException($"目标文件已存在：{rel}");
            if (!current.Enabled && IsToggleablePlugin(rel))
            {
                path += DisabledSuffix;
                disabled.Add(rel + DisabledSuffix);
            }
            restore.Add((source, path, hash));
        }

        previous.Enabled = current.Enabled;
        previous.DisabledFiles = disabled;
        previous.PlayerConfigs = previous.Files.Where(keep.Contains).ToList();
        records.Add(previous);
        string stage = Path.Combine(root, ".vi-rollback-" + Guid.NewGuid().ToString("N"));
        var moved = new List<(string From, string To)>();
        var created = new List<string>();
        Directory.CreateDirectory(stage);
        try
        {
            foreach (var path in owned)
            {
                cancellation.ThrowIfCancellationRequested();
                string backup = Path.Combine(stage, moved.Count.ToString());
                File.Move(path, backup);
                moved.Add((path, backup));
            }
            foreach (var (source, target, digest) in restore)
            {
                cancellation.ThrowIfCancellationRequested();
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                using (var input = File.OpenRead(source))
                using (var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    created.Add(target);
                    input.CopyTo(output);
                }
                if (!string.Equals(ComputeFileSha256(target), digest, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("恢复的文件与备份不一致。");
            }
            cancellation.ThrowIfCancellationRequested();
            registry.Save(records);
        }
        catch
        {
            foreach (var path in created)
                try { File.Delete(path); }
                catch (Exception e) when (InventoryError(e)) { }
            RollbackMoves(moved);
            if (moved.Any(pair => File.Exists(pair.To)))
                throw new IOException($"回滚未完成，已保留原文件：{stage}");
            LauncherModRollback.TryDeleteDirectory(stage);
            throw;
        }
        LauncherModRollback.TryDeleteDirectory(stage);
    }
}
