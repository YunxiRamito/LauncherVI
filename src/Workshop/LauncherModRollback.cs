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

    [JsonPropertyName("createdAt")]
    public string CreatedAt { get; set; } = string.Empty;

    [JsonPropertyName("previousRecord")]
    public WorkshopInstalledRecord? PreviousRecord { get; set; }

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

    internal static bool CaptureBeforeUpdate(WorkshopInstalledRecord installed, string nextVersion)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(installed.Id) ||
                string.IsNullOrWhiteSpace(installed.InstalledPath) ||
                installed.Files.Count == 0 ||
                !Directory.Exists(installed.InstalledPath))
                return false;

            string key = ComputeKey(installed.Id, installed.TargetRepo, installed.InstalledPath);
            string dir = SnapshotDirFor(key);
            string tempDir = dir + ".tmp-" + Guid.NewGuid().ToString("N")[..8];
            string filesDir = Path.Combine(tempDir, FilesFolderName);
            Directory.CreateDirectory(filesDir);

            var backedUp = new List<string>(installed.Files.Count);
            foreach (string rel in installed.Files)
            {
                if (!LauncherPaths.TryResolveInside(installed.InstalledPath, rel, out string source))
                    continue;
                string actualSource = source;
                if (!File.Exists(actualSource))
                {
                    string disabled = source + LauncherWorkshopStore.DisabledSuffix;
                    if (File.Exists(disabled))
                        actualSource = disabled;
                    else
                        continue;
                }
                if ((File.GetAttributes(actualSource) & FileAttributes.ReparsePoint) != 0)
                    continue;
                string targetRel = Path.GetRelativePath(installed.InstalledPath, actualSource);
                if (!LauncherPaths.TryResolveInside(filesDir, targetRel, out string dest))
                    continue;
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                File.Copy(actualSource, dest, overwrite: true);
                backedUp.Add(targetRel);
            }

            if (backedUp.Count == 0)
            {
                TryDeleteDirectory(tempDir);
                return false;
            }

            var snapshot = new ModRollbackSnapshot
            {
                Key = key,
                ModId = installed.Id,
                TargetRepo = installed.TargetRepo,
                InstalledPath = installed.InstalledPath,
                PreviousVersion = installed.Version,
                UpdatedToVersion = nextVersion,
                CreatedAt = DateTime.UtcNow.ToString("o"),
                PreviousRecord = installed,
                BackedUpFiles = backedUp,
            };
            File.WriteAllText(Path.Combine(tempDir, SnapshotFileName),
                JsonSerializer.Serialize(snapshot, JsonOptions), Encoding.UTF8);

            TryDeleteDirectory(dir);
            Directory.CreateDirectory(RootDir);
            Directory.Move(tempDir, dir);
            LauncherLog.Write("workshop", $"已为 {installed.Id} 备份旧版本 {installed.Version}（{backedUp.Count} 个文件）");
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or JsonException)
        {
            LauncherLog.Write("workshop", $"备份旧版本失败（不影响更新）：{error.Message}");
            return false;
        }
    }

    internal static ModRollbackSnapshot? FindSnapshot(WorkshopInstalledRecord current)
    {
        try
        {
            string key = ComputeKey(current.Id, current.TargetRepo, current.InstalledPath);
            string jsonPath = Path.Combine(SnapshotDirFor(key), SnapshotFileName);
            if (!File.Exists(jsonPath))
                return null;
            var snapshot = JsonSerializer.Deserialize<ModRollbackSnapshot>(File.ReadAllText(jsonPath, Encoding.UTF8));
            if (snapshot is null || snapshot.PreviousRecord is null || snapshot.BackedUpFiles.Count == 0)
                return null;
            if (string.Equals(snapshot.PreviousVersion, current.Version, StringComparison.OrdinalIgnoreCase))
                return null;
            return snapshot;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    internal static async Task<ModRollbackResult> RollbackAsync(WorkshopInstalledRecord current,
        CancellationToken cancellation = default)
    {
        var snapshot = FindSnapshot(current);
        if (snapshot is null || snapshot.PreviousRecord is not { } previous)
            return new ModRollbackResult(false, "未找到可用的历史版本备份。");

        string dir = SnapshotDirFor(snapshot.Key);
        string filesDir = Path.Combine(dir, FilesFolderName);
        if (!Directory.Exists(filesDir))
            return new ModRollbackResult(false, "备份文件已缺失。");

        using var writeLock = LauncherWorkshopStore.AcquireRepoWriteLock is null
            ? null
            : await LauncherWorkshopStore.AcquireRepoWriteLock(current.TargetRepo, cancellation).ConfigureAwait(false);

        try
        {
            return await Task.Run(() =>
            {
                // Remove files owned exclusively by the current (problematic) version.
                foreach (string rel in current.Files)
                {
                    if (!LauncherPaths.TryResolveInside(current.InstalledPath, rel, out string target))
                        continue;
                    if (File.Exists(target)) File.Delete(target);
                    string disabled = target + LauncherWorkshopStore.DisabledSuffix;
                    if (File.Exists(disabled)) File.Delete(disabled);
                }

                // Restore backed-up files from the previous version.
                foreach (string rel in snapshot.BackedUpFiles)
                {
                    if (!LauncherPaths.TryResolveInside(filesDir, rel, out string source) || !File.Exists(source))
                        continue;
                    if (!LauncherPaths.TryResolveInside(current.InstalledPath, rel, out string dest))
                        continue;
                    Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                    File.Copy(source, dest, overwrite: true);
                }

                // Restore previous ledger record in place of the current one.
                var registry = LauncherWorkshopRegistry.Default();
                lock (LauncherWorkshopRegistry.MutationGate)
                {
                    var all = registry.Load().ToList();
                    all.RemoveAll(r =>
                        r.Id.Equals(current.Id, StringComparison.OrdinalIgnoreCase) &&
                        LauncherWorkshopRegistry.SameNormalizedPath(r.InstalledPath, current.InstalledPath) &&
                        string.Equals(r.TargetRepo, current.TargetRepo, StringComparison.OrdinalIgnoreCase));
                    all.Add(previous);
                    registry.Save(all);
                }

                // Record the rolled-back version so update checks skip it until a newer release ships.
                string skippedVersion = snapshot.UpdatedToVersion.Length > 0 ? snapshot.UpdatedToVersion : current.Version;
                if (!string.IsNullOrWhiteSpace(skippedVersion))
                {
                    LauncherRuntime.Settings.Updates.SkippedModVersions[current.Id] = skippedVersion;
                    LauncherRuntime.Save();
                }

                TryDeleteDirectory(dir);
                LauncherLog.Write("workshop", $"已回滚 {current.Id}：{current.Version} → {snapshot.PreviousVersion}，并跳过版本 {skippedVersion}");
                return new ModRollbackResult(true, string.Empty, snapshot.PreviousVersion, skippedVersion);
            }, cancellation).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            LauncherLog.Write("workshop", $"回滚 {current.Id} 失败：{error.Message}");
            return new ModRollbackResult(false, error.Message);
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
        }
    }
}
