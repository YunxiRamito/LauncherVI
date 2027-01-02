using System.IO;

namespace LauncherVI.Engine;

internal enum StorageKind { Repository, Shader, Download, CrashDump }

internal sealed record StorageEntry(StorageKind Kind, string Title, string Repo, string Version,
    string Path, IReadOnlyList<string> Directories, long Bytes, bool CanClean,
    bool IsCurrent = false, bool IsLatest = false, DateTime? ExpiresUtc = null)
{
    internal DateTime LastUsed { get; init; }
    internal int FileCount { get; init; }
    internal CrashDumpSource? DumpSource { get; init; }
    internal bool IsDirectory { get; init; }
    internal bool IsFreshDump { get; init; }
    internal IReadOnlyList<(string Id, string InstalledAt, string Name, string Hash)> Builds { get; init; } = [];
}

/// <summary>Read-only inventory. Rebuild authority from current settings and ledgers before each operation.
/// Repository removal remains the responsibility of the normal uninstall flow.</summary>
internal static class LauncherStorage
{
    private static readonly StringComparer Same = StringComparer.OrdinalIgnoreCase;

    private static bool Intersects(string a, string b) =>
        LauncherPaths.IsInside(a, b) || LauncherPaths.IsInside(b, a);

    private static bool Unavailable(Exception e) => e is IOException or UnauthorizedAccessException
        or ArgumentException or NotSupportedException or InvalidOperationException;

    private static string Full(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    internal static bool IsCurrent(LauncherSettings settings, string repo, string version) =>
        (settings.Installed.TryGetValue(repo, out var port) && Same.Equals(version, port.Version)) ||
        (Same.Equals(repo, settings.Ui.SelectedRepo) &&
            (string.IsNullOrWhiteSpace(settings.Ui.SelectedVersion) || Same.Equals(version, settings.Ui.SelectedVersion)));

    // A custom executable can point into an older build even when another repo is selected.
    // Protect the configured path and the target reached through a user-created directory alias.
    private static string[] LaunchTargets(LauncherSettings settings)
    {
        var paths = new HashSet<string>(Same);
        void Add(string path)
        {
            if (!Path.IsPathFullyQualified(path)) return;
            paths.Add(path);
            paths.Add(LauncherSaves.CanonicalPath(path));
        }
        Add(settings.GameDir);
        foreach (var installed in settings.Installed.Values) Add(installed.PortDir);
        string custom = settings.Ui.CustomRepositoryExecutable;
        if (Path.IsPathFullyQualified(custom))
        {
            Add(custom);
            if (File.Exists(custom) && (File.GetAttributes(custom) & FileAttributes.ReparsePoint) != 0 &&
                File.ResolveLinkTarget(custom, true) is { } target) Add(target.FullName);
        }
        return paths.ToArray();
    }

    internal static IReadOnlyList<StorageEntry> Scan(LauncherSettings settings, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var builds = LauncherInstalledBuilds.Load();
        var rows = Repositories(settings, builds, token).ToList();
        rows.AddRange(Shaders(settings, builds, token));
        var names = new Dictionary<string, string>(Same);
        foreach (var build in builds)
        {
            if (!string.IsNullOrEmpty(build.Sha256))
                names.TryAdd(build.Sha256, $"{build.Repo} · {build.Version} · {build.FileName}");
            if (build.Extras == null) continue;
            foreach (var (id, extra) in build.Extras)
                if (!string.IsNullOrEmpty(extra?.SourceSha256))
                    names.TryAdd(extra.SourceSha256, $"{build.Repo} · {id}");
        }
        foreach (var mod in LauncherWorkshopRegistry.Default().Load())
            if (!string.IsNullOrEmpty(mod.Sha256))
                names[mod.Sha256] = mod.EffectiveDisplayName;

        var recoverable = DownloadPackageCache.Recoverable();
        foreach (var file in DownloadPackageCache.Inventory())
        {
            token.ThrowIfCancellationRequested();
            string hash = Path.GetFileNameWithoutExtension(file.Path);
            string title = names.GetValueOrDefault(hash, hash[..12]);
            bool canClean = recoverable.Contains(hash);
            rows.Add(new(StorageKind.Download, title, "", "", file.Path, [], file.Bytes, canClean,
                ExpiresUtc: canClean && file.LastUsed < DateTime.MaxValue.AddDays(-30) ? file.LastUsed.AddDays(30) : null)
                { LastUsed = file.LastUsed });
        }

        var portExes = builds.Select(b => b.FileName);
        foreach (var dump in LauncherCrashDumpCleanup.Scan(
            LauncherPaths.DataDir, LauncherPaths.LogDir, LauncherCrashDumpCleanup.ResolveSystemCrashDumpsDir(),
            portExes, token: token))
        {
            token.ThrowIfCancellationRequested();
            rows.Add(new(StorageKind.CrashDump, dump.Title, "", "", dump.Path,
                dump.IsDirectory ? [dump.Path] : [], dump.Bytes, dump.CanClean)
            {
                LastUsed = dump.LastWriteUtc,
                FileCount = dump.FileCount,
                DumpSource = dump.Source,
                IsDirectory = dump.IsDirectory,
                IsFreshDump = dump.ProtectedFresh,
            });
        }
        return rows;
    }

    private static IEnumerable<StorageEntry> Repositories(LauncherSettings settings, IReadOnlyList<InstalledBuild> builds,
        CancellationToken token, StorageEntry? only = null)
    {
        // Include deployments with no catalog build for information only. Never infer ownership from disk.
        var launchTargets = LaunchTargets(settings);
        var records = builds.ToList();
        foreach (var (repo, port) in settings.Installed)
            if (!records.Any(b => Same.Equals(b.Repo, repo) && Same.Equals(b.Version, port.Version)
                && Same.Equals(b.Directory, port.PortDir)))
                records.Add(new() { Repo = repo, Version = port.Version, Directory = port.PortDir,
                    InstalledAt = port.DeployedAt, Source = "untracked" });

        var seen = new HashSet<string>(Same);
        foreach (var repo in records.GroupBy(b => b.Repo, Same))
        {
            token.ThrowIfCancellationRequested();
            if (only != null && !Same.Equals(repo.Key, only.Repo)) continue;
            var present = repo.Where(b => Path.IsPathFullyQualified(b.Directory) && Directory.Exists(b.Directory))
                .GroupBy(b => b.Version, Same).ToArray();
            if (present.Length == 0) continue;
            DateTimeOffset Installed(InstalledBuild b) =>
                DateTimeOffset.TryParse(b.InstalledAt, out var stamp) ? stamp : DateTimeOffset.MinValue;
            var last = present.Max(group => group.Max(Installed));
            var saves = LauncherSaves.ResolveSavesDirFor(settings, repo.Key);
            var resolvedSaves = LauncherSaves.CanonicalPath(saves);
            foreach (var group in present)
            {
                if (only != null && !Same.Equals(group.Key, only.Version)) continue;
                bool current = IsCurrent(settings, repo.Key, group.Key);
                bool latest = group.Max(Installed) == last;
                bool owned = !current && !latest && group.All(b => Installed(b) != DateTimeOffset.MinValue)
                    && records.Count(b => Same.Equals(repo.Key, b.Repo) && Same.Equals(group.Key, b.Version)) == group.Count();
                var dirs = new List<string>();
                long bytes = 0;
                int files = 0;
                foreach (var build in group)
                {
                    token.ThrowIfCancellationRequested();
                    try
                    {
                        var dir = Full(build.Directory);
                        if (!seen.Add(dir) || new DirectoryInfo(dir).Parent == null
                            || LauncherPaths.IsInside(dir, settings.GameDir)
                            || LauncherPaths.IsInside(dir, AppContext.BaseDirectory)
                            || LauncherPaths.IsInside(dir, saves)
                            || LauncherPaths.IsInside(dir, settings.EffectivePortsDir)
                            || LauncherPaths.IsInside(dir, LauncherPaths.DataDir)
                            || LauncherPaths.HasReparsePoint(Path.GetPathRoot(dir)!, dir)
                            || records.Any(other => other != build && Intersects(dir, other.Directory)))
                        {
                            owned = false;
                            continue;
                        }

                        // A stale or hand-written record must not turn an arbitrary folder into a scan root.
                        bool expected = Path.IsPathFullyQualified(settings.EffectivePortsDir)
                            && LauncherPaths.IsInside(settings.EffectivePortsDir, dir)
                            && Same.Equals(dir, Full(settings.RepoDirFor(build.Repo, build.Version, build.BuildId)));
                        bool hasExecutable = LauncherPaths.TryResolveFileInside(dir, build.FileName, out var exe);
                        if (!expected && !hasExecutable && !current)
                        {
                            owned = false;
                            continue;
                        }
                        dirs.Add(dir);
                        owned &= expected && hasExecutable && string.IsNullOrEmpty(build.Source) && !string.IsNullOrWhiteSpace(build.BuildId)
                            && !Intersects(dir, AppContext.BaseDirectory) && !Intersects(dir, LauncherPaths.SaveBackupDir)
                            && !launchTargets.Any(target => LauncherPaths.IsInside(dir, target))
                            && !Intersects(dir, saves) && !Intersects(dir, resolvedSaves)
                            && !Intersects(dir, settings.EffectiveShaderDir)
                            && !DownloadPackageCache.Overlaps(dir)
                            && build.SizeBytes > 0 && new FileInfo(exe).Length == build.SizeBytes;
                        var pending = new Stack<DirectoryInfo>();
                        pending.Push(new DirectoryInfo(dir));
                        while (pending.TryPop(out var folder))
                        {
                            foreach (var item in folder.EnumerateFileSystemInfos())
                            {
                                token.ThrowIfCancellationRequested();
                                if ((item.Attributes & FileAttributes.ReparsePoint) != 0) owned = false;
                                else if (item is DirectoryInfo subdir) pending.Push(subdir);
                                else if (item is FileInfo file) { bytes += file.Length; files++; }
                            }
                        }
                    }
                    catch (Exception e) when (Unavailable(e)) { owned = false; }
                }
                if (dirs.Count != 0)
                    yield return new(StorageKind.Repository, $"{repo.Key} · {group.Key}", repo.Key, group.Key,
                        dirs[0], dirs, bytes, owned, current, latest)
                    {
                        FileCount = files,
                        Builds = group.OrderBy(b => b.BuildId, Same)
                            .Select(b => (b.BuildId, b.InstalledAt, b.FileName, b.Sha256)).ToArray()
                    };
            }
        }
    }

    internal static bool CanUninstall(LauncherSettings settings, StorageEntry entry)
    {
        if (entry.Kind != StorageKind.Repository || !entry.CanClean) return false;
        var fresh = Repositories(settings, LauncherInstalledBuilds.Load(), default, entry).SingleOrDefault();
        return fresh is { CanClean: true } && fresh.Bytes == entry.Bytes && fresh.FileCount == entry.FileCount
            && fresh.Builds.SequenceEqual(entry.Builds)
            && fresh.Directories.ToHashSet(Same).SetEquals(entry.Directories);
    }

    private static string[] Protected(LauncherSettings settings, string repo) =>
        [LauncherPaths.DataDir, AppContext.BaseDirectory, settings.EffectivePortsDir,
            LauncherPaths.SaveBackupDir, LauncherSaves.ResolveSavesDirFor(settings, repo), .. LaunchTargets(settings)];

    private static IEnumerable<StorageEntry> Shaders(LauncherSettings settings, IReadOnlyList<InstalledBuild> builds,
        CancellationToken token, IReadOnlySet<string>? selected = null)
    {
        var caches = LauncherPrecompile.ManagedShaderCaches(settings, builds);
        foreach (var (path, repo, version) in caches)
        {
            token.ThrowIfCancellationRequested();
            if (selected != null && !selected.Contains(path)) continue;
            LauncherShaderCleanup.Result result;
            try
            {
                if (DownloadPackageCache.Overlaps(path) || Intersects(path, settings.EffectivePortsDir)
                    || Intersects(path, AppContext.BaseDirectory) || Intersects(path, LauncherPaths.SaveBackupDir)
                    || Intersects(path, LauncherSaves.CanonicalPath(LauncherSaves.ResolveSavesDirFor(settings, repo)))
                    || settings.Installed.Values.Any(port => Intersects(path, port.PortDir))
                    || builds.Any(build => Intersects(path, build.Directory))
                    || caches.Any(other => !Same.Equals(path, other.Path) && Intersects(path, other.Path)))
                    continue;
                result = LauncherShaderCleanup.PreviewClear(path, LauncherPipelineWarmup.IsLarpRepo(repo),
                    Protected(settings, repo));
            }
            catch (Exception e) when (Unavailable(e)) { continue; }
            if (result.Files > 0)
                yield return new(StorageKind.Shader, version.Length == 0 ? repo : $"{repo} · {version}",
                    repo, version, path, [path], result.Bytes, result.Failed == 0) { FileCount = result.Files };
        }
    }

    internal static (int Count, long Bytes, int Failed) Clean(LauncherSettings settings,
        IReadOnlyList<StorageEntry> selected, Func<Action<LauncherSettings>, bool> edit,
        CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var requested = selected.Where(e => e.CanClean && e.Kind != StorageKind.Repository)
            .DistinctBy(e => e.Path, Same).ToArray();
        var downloads = requested.Where(e => e.Kind == StorageKind.Download)
            .ToDictionary(e => e.Path, e => (e.Bytes, e.LastUsed), Same);
        var (count, bytes) = DownloadPackageCache.RemoveSelected(downloads, token);
        var dumps = requested.Where(e => e.Kind == StorageKind.CrashDump)
            .ToDictionary(e => e.Path, e => (e.Bytes, e.LastUsed, e.IsDirectory), Same);
        if (dumps.Count != 0)
        {
            var dumpBuilds = LauncherInstalledBuilds.Load();
            var (dumpDeleted, dumpBytes) = LauncherCrashDumpCleanup.DeleteSelected(
                dumps, LauncherPaths.DataDir, LauncherPaths.LogDir,
                LauncherCrashDumpCleanup.ResolveSystemCrashDumpsDir(),
                dumpBuilds.Select(b => b.FileName), token: token);
            count += dumpDeleted;
            bytes += dumpBytes;
        }
        var shaders = requested.Where(e => e.Kind == StorageKind.Shader).ToDictionary(e => e.Path, Same);
        if (shaders.Count != 0)
        {
            var builds = LauncherInstalledBuilds.Load();
            foreach (var cache in Shaders(settings, builds, token, shaders.Keys.ToHashSet(Same)))
            {
                var entry = shaders[cache.Path];
                if (!cache.CanClean || cache.Bytes != entry.Bytes || cache.FileCount != entry.FileCount
                    || !Same.Equals(cache.Repo, entry.Repo) || !Same.Equals(cache.Version, entry.Version)) continue;
                token.ThrowIfCancellationRequested();
                try
                {
                    var marks = settings.Precompile;
                    bool Affected(string key) =>
                        Same.Equals(cache.Path, Full(LauncherPrecompile.PortCacheDir(settings, key)));
                    var compiled = marks.Compiled.Where(p => Affected(p.Key)).ToArray();
                    var warmed = marks.PipelineWarm.Where(p => Affected(p.Key)).ToArray();
                    var result = LauncherShaderCleanup.Clear(cache.Path, LauncherPipelineWarmup.IsLarpRepo(cache.Repo),
                        Protected(settings, cache.Repo));
                    bytes += result.Bytes;
                    bool saved = compiled.Length + warmed.Length == 0 || edit(current =>
                    {
                        foreach (var pair in compiled)
                            RemoveMatching(current.Precompile.Compiled, pair);
                        foreach (var pair in warmed)
                            RemoveMatching(current.Precompile.PipelineWarm, pair);
                    });
                    if (saved &&
                        result.Failed == 0 && result.Files == cache.FileCount) count++;
                }
                catch (Exception e) when (Unavailable(e)) { }
            }
        }
        return (count, bytes, selected.Count - count);

        static void RemoveMatching<T>(IDictionary<string, T> values, KeyValuePair<string, T> pair) =>
            values.Remove(pair);
    }
}
