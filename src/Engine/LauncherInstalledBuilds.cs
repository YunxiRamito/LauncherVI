using System.IO;
using System.Text.Json;

namespace LauncherVI.Engine;

/// <summary>One build of a repository version that was downloaded and verified.</summary>
internal sealed class InstalledBuild
{
    public string Repo { get; set; } = string.Empty;
    public string Version { get; set; } = string.Empty;
    public string BuildId { get; set; } = string.Empty;
    public string Directory { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;
    public long SizeBytes { get; set; }
    public string Sha256 { get; set; } = string.Empty;
    public string InstalledAt { get; set; } = string.Empty;
    public string Source { get; set; } = string.Empty;

    /// <summary>
    /// 该版本已落盘的 extras 文件清单（按 extra id 索引）。
    /// 同端口升级到新版本且在同一 NTFS 分卷内时，对同一内容归档（<c>SourceSha256</c>）的相同文件做硬链接复用，
    /// 避免数百个相同的着色器文件在每个版本目录里各占一份空间。
    /// </summary>
    public Dictionary<string, InstalledExtraManifest>? Extras { get; set; }
}

/// <summary>一条已落盘 extras 的文件清单，用来支持跨版本硬链接复用。</summary>
internal sealed class InstalledExtraManifest
{
    public string SourceSha256 { get; set; } = string.Empty;
    public string Target { get; set; } = string.Empty;
    public List<InstalledExtraFile> Files { get; set; } = [];
}

/// <summary>extras 落盘清单里的单个文件（相对 <see cref="InstalledExtraManifest.Target"/>）。</summary>
internal sealed class InstalledExtraFile
{
    public string RelativePath { get; set; } = string.Empty;
    public long SizeBytes { get; set; }
}

/// <summary>
/// Local record of downloaded repository builds, keyed by repo + version + build.
/// Kept apart from the adapter deploy store: these come from the site catalog and
/// each build has its own EXE, hash and directory, so a version switch never mixes
/// two builds.
/// </summary>
internal static class LauncherInstalledBuilds
{
    private static readonly object Gate = new();
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    internal static string StoreFile => Path.Combine(LauncherPaths.DataDir, "launcher-builds.json");
    internal const string PendingInstall = ".launchervi-install.pending";

    internal static bool HasPendingInstall(string directory)
    {
        try
        {
            _ = File.GetAttributes(Path.Combine(directory, PendingInstall));
            return true;
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return false; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return true; }
    }

    internal static IReadOnlyList<InstalledBuild> Load() => Load(forUpdate: false);

    // A partial inventory is never enough to prove ownership of a directory.
    internal static IReadOnlyList<InstalledBuild> ReadForRemoval()
    {
        var records = Load(forUpdate: true, requireComplete: true);
        if (records.Any(entry => !Path.IsPathFullyQualified(entry.Directory)))
            throw new IOException("存在无法确定归属的安装目录，已保留原登记。");
        return records;
    }

    // Keep both writes under the same gate as adoption. A failed settings save must
    // leave registration available for retry, even when the files are already gone.
    internal static T CommitRemoval<T>(Func<T> commit)
    {
        lock (Gate)
        {
            // Keep the exact original JSON, including fields added by newer launchers.
            // Relative paths prevent disk deletion, but users must still be able to unlist them.
            Load(forUpdate: true, requireComplete: true, out string? previous);
            try
            {
                return commit();
            }
            catch (Exception commitError)
            {
                try
                {
                    if (previous != null && (!File.Exists(StoreFile) || previous != File.ReadAllText(StoreFile)))
                        LauncherPaths.WriteAllTextAtomic(StoreFile, previous);
                }
                catch (Exception rollbackError) when (rollbackError is IOException or UnauthorizedAccessException)
                {
                    throw new IOException("无法恢复构建登记，请保留当前文件并检查数据目录。",
                        new AggregateException(commitError, rollbackError));
                }
                throw;
            }
        }
    }

    private static IReadOnlyList<InstalledBuild> Load(bool forUpdate, bool requireComplete = false) =>
        Load(forUpdate, requireComplete, out _);

    private static IReadOnlyList<InstalledBuild> Load(bool forUpdate, bool requireComplete, out string? original)
    {
        lock (Gate)
        {
            original = null;
            try
            {
                original = File.ReadAllText(StoreFile);
                var list = JsonSerializer.Deserialize<List<InstalledBuild>>(original, Options)
                    ?? throw new JsonException("Expected an installed-build array.");
                var valid = list.Where(entry => entry is not null && !string.IsNullOrEmpty(entry.Repo) &&
                    !string.IsNullOrEmpty(entry.Version) && !string.IsNullOrEmpty(entry.BuildId) &&
                    !string.IsNullOrEmpty(entry.Directory) && !string.IsNullOrEmpty(entry.FileName)).ToArray();
                if (requireComplete && valid.Length != list.Count)
                    throw new JsonException("Invalid build record during ownership transfer.");
                return valid;
            }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
            {
                return [];
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
            {
                LauncherLog.Write("repository", $"读取已部署构建记录失败：{error.Message}");
                // A failed read is not an empty index. Never replace it with just the new record.
                if (forUpdate)
                    throw new IOException("无法读取已部署构建记录，已保留原文件。", error);
                return [];
            }
        }
    }

    /// <summary>The recorded build, but only while its EXE is still there at the recorded size.</summary>
    internal static InstalledBuild? Find(string repo, string version, string buildId)
    {
        InstalledBuild? entry = Load().FirstOrDefault(item =>
            string.Equals(item.Repo, repo, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(item.Version, version, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(item.BuildId, buildId, StringComparison.OrdinalIgnoreCase));
        return Ready(entry);
    }

    // A replaced port may leave older records pointing at the same file. Choose the
    // current owner before testing its version, and only touch that owner's files.
    internal static InstalledBuild? FindCurrent(string repo, string version, string directory, string executable)
    {
        if (!Path.IsPathFullyQualified(directory)) return null;
        string target = NormalizeDir(directory);
        var owner = Load()
            .Where(item => string.Equals(item.Repo, repo, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(NormalizeDir(item.Directory), target, StringComparison.OrdinalIgnoreCase))
            .OrderBy(item => item.InstalledAt, StringComparer.OrdinalIgnoreCase).LastOrDefault();
        if (owner is null || !string.Equals(owner.Version, version, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(owner.FileName, executable, StringComparison.OrdinalIgnoreCase)) return null;
        return Ready(owner);
    }

    private static InstalledBuild? Ready(InstalledBuild? entry) =>
        entry is not null && IsPresent(entry) && !HasPendingInstall(entry.Directory) ? entry : null;

    private static bool IsPresent(InstalledBuild entry)
    {
        try
        {
            var file = new FileInfo(Path.Combine(entry.Directory, entry.FileName));
            return file.Exists && file.Length == entry.SizeBytes;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    internal static bool IsVersionInstalled(string repo, string version) =>
        Load().Any(item => string.Equals(item.Repo, repo, StringComparison.OrdinalIgnoreCase) &&
                           string.Equals(item.Version, version, StringComparison.OrdinalIgnoreCase) &&
                           IsPresent(item));

    // One snapshot per refresh, never shared across installs, removals or catalog requests.
    internal static ILookup<string, InstalledBuild> CapturePresentBuilds() =>
        Load(forUpdate: true).Where(IsPresent).ToLookup(item => item.Repo, StringComparer.OrdinalIgnoreCase);

    internal static Func<string, string, bool> CaptureInstalledVersions()
    {
        var byRepo = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in Load())
        {
            if (!IsPresent(entry)) continue;
            if (!byRepo.TryGetValue(entry.Repo, out var versions))
                byRepo[entry.Repo] = versions = new(StringComparer.OrdinalIgnoreCase);
            versions.Add(entry.Version);
        }
        return (repo, version) => byRepo.TryGetValue(repo, out var versions) && versions.Contains(version);
    }

    // 同一把锁覆盖两次保存与回滚，避免覆盖并发写入的其他构建。
    internal static bool TryRecordAdoption(InstalledBuild entry, Action saveInstallation)
    {
        lock (Gate)
        {
            var previous = Load(forUpdate: true).ToList();
            if (previous.Any(item => Same(item, entry) &&
                (!string.Equals(Path.TrimEndingDirectorySeparator(item.Directory), entry.Directory, StringComparison.OrdinalIgnoreCase)
                 || !string.Equals(item.FileName.Replace('\\', '/'), entry.FileName, StringComparison.OrdinalIgnoreCase))))
                return false;

            entry.Extras = previous.FirstOrDefault(item => Same(item, entry))?.Extras;
            bool existed = File.Exists(StoreFile);
            var updated = previous.Where(item => !Same(item, entry)).ToList();
            updated.Add(entry);
            Write(updated);
            try
            {
                saveInstallation();
                return true;
            }
            catch
            {
                if (existed)
                    Write(previous);
                else
                    File.Delete(StoreFile);
                throw;
            }
        }
    }

    // The receiver commits its ledger first. On interruption the exact same transfer can be retried.
    internal static void TransferExtras(Func<IReadOnlyList<InstalledBuild>, bool> transfer)
    {
        lock (Gate)
        {
            var builds = Load(forUpdate: true, requireComplete: true).ToList();
            if (transfer(builds))
                Write(builds);
        }
    }

    internal static InstalledBuild Record(InstalledBuild entry)
    {
        lock (Gate)
        {
            var list = Load(forUpdate: true).ToList();
            list.RemoveAll(item => Same(item, entry));
            list.Add(entry);
            Write(list);
            return entry;
        }
    }

    internal static bool Forget(string repo, string version, string buildId)
    {
        lock (Gate)
        {
            var list = Load(forUpdate: true).ToList();
            int removed = list.RemoveAll(item =>
                string.Equals(item.Repo, repo, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(item.Version, version, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(item.BuildId, buildId, StringComparison.OrdinalIgnoreCase));
            if (removed == 0)
                return false;
            Write(list);
            return true;
        }
    }

    /// <summary>原子移除指定仓库某一个小版本的全部构建记录，返回移除条数。</summary>
    internal static int ForgetVersion(string repo, string version)
    {
        if (string.IsNullOrWhiteSpace(repo) || string.IsNullOrWhiteSpace(version))
            return 0;

        lock (Gate)
        {
            var list = Load(forUpdate: true).ToList();
            int removed = list.RemoveAll(item =>
                string.Equals(item.Repo, repo, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(item.Version, version, StringComparison.OrdinalIgnoreCase));
            if (removed == 0)
                return 0;
            Write(list);
            return removed;
        }
    }

    /// <summary>原子移除指定仓库的全部版本构建记录，返回移除条数。</summary>
    internal static int ForgetRepository(string repo)
    {
        if (string.IsNullOrWhiteSpace(repo))
            return 0;

        lock (Gate)
        {
            var list = Load(forUpdate: true).ToList();
            int removed = list.RemoveAll(item =>
                string.Equals(item.Repo, repo, StringComparison.OrdinalIgnoreCase));
            if (removed == 0)
                return 0;
            Write(list);
            return removed;
        }
    }

    /// <summary>
    /// 把某版本刚落盘好的 extras 清单记进 <c>launcher-builds.json</c>。
    /// 同一版本可能有多个构建，只有目标目录所属的构建可以登记这份清单。
    /// </summary>
    internal static bool RecordExtraManifest(string repo, string version, string extraId, InstalledExtraManifest manifest)
    {
        if (repo.Length == 0 || version.Length == 0 || extraId.Length == 0 || manifest.Files.Count == 0)
            return false;

        lock (Gate)
        {
            var list = Load().ToList();
            bool updated = false;
            foreach (InstalledBuild item in list)
            {
                if (!string.Equals(item.Repo, repo, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(item.Version, version, StringComparison.OrdinalIgnoreCase))
                    continue;
                string root = NormalizeDir(item.Directory);
                string target = NormalizeDir(manifest.Target);
                if (root.Length == 0 || !string.Equals(root, target, StringComparison.OrdinalIgnoreCase) &&
                    !target.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) continue;
                item.Extras ??= new Dictionary<string, InstalledExtraManifest>(StringComparer.OrdinalIgnoreCase);
                item.Extras[extraId] = manifest;
                updated = true;
            }
            if (!updated)
                return false;
            try
            {
                Write(list);
                return true;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // Optional reuse metadata must not turn a successful extraction into a failure.
                return false;
            }
        }
    }

    /// <summary>
    /// 找已装版本里内容哈希一致、且不是当前 <paramref name="excludeTarget"/> 的 extras 清单，
    /// 供新版本解包时同分卷硬链接复用。同仓库优先，其余仓库（例如 larp 与 larp-amd 共用着色器）次之。
    /// </summary>
    internal static IReadOnlyList<InstalledExtraManifest> FindReusableExtraManifests(string repo, string extraId,
        string sourceSha256, string excludeTarget)
    {
        if (sourceSha256.Length == 0)
            return [];

        string excluded = NormalizeDir(excludeTarget);
        var sameRepo = new List<InstalledExtraManifest>();
        var otherRepo = new List<InstalledExtraManifest>();

        foreach (InstalledBuild item in Load())
        {
            if (item.Extras is null || item.Extras.Count == 0)
                continue;
            foreach (var (id, manifest) in item.Extras)
            {
                if (manifest?.Files is not { Count: > 0 } || string.IsNullOrEmpty(manifest.Target))
                    continue;
                if (!string.Equals(manifest.SourceSha256, sourceSha256, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (excluded.Length > 0 &&
                    string.Equals(NormalizeDir(manifest.Target), excluded, StringComparison.OrdinalIgnoreCase))
                    continue;

                bool matchesRepo = repo.Length > 0 &&
                                   string.Equals(item.Repo, repo, StringComparison.OrdinalIgnoreCase);
                if (matchesRepo && string.Equals(id, extraId, StringComparison.OrdinalIgnoreCase))
                    sameRepo.Add(manifest);
                else
                    otherRepo.Add(manifest);
            }
        }

        sameRepo.AddRange(otherRepo);
        return sameRepo;
    }

    private static string NormalizeDir(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return string.Empty;
        try
        {
            return Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
    }

    private static bool Same(InstalledBuild left, InstalledBuild right) =>
        string.Equals(left.Repo, right.Repo, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(left.Version, right.Version, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(left.BuildId, right.BuildId, StringComparison.OrdinalIgnoreCase);

    private static void Write(List<InstalledBuild> list)
    {
        try
        {
            LauncherPaths.WriteAllTextAtomic(StoreFile, JsonSerializer.Serialize(list, Options));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            LauncherLog.Write("repository", $"写入已部署构建记录失败：{error.Message}");
            throw;
        }
    }
}
