using System.IO;
using static LauncherVI.Engine.LauncherPipelineWarmup;

namespace LauncherVI.Engine;

/// <summary>Manual cleanup never removes the cache root: it may be a user-selected shared folder.</summary>
internal static class LauncherShaderCleanup
{
    internal readonly record struct Result(long Bytes, int Files, int Failed);

    internal readonly record struct PruneResult(
        long TotalBeforeBytes,
        long RemainingBytes,
        int Files,
        long FreedBytes,
        int Failed);

    private readonly record struct PruneCandidate(string Path, string RootDir, long Size, DateTime LastWriteUtc);

    internal static bool IsBlobDirectoryName(string name) =>
        name.Equals(LarpBlobsDir, StringComparison.OrdinalIgnoreCase)
        || name.StartsWith(LarpBlobsDir + "-", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 判断 <c>blobs*</c> 目录里的文件是否为已编译管线缓存：
    /// 除常规 <c>.blob/.bin/.pso</c> 外，还识别 VODKA/larp 内容寻址的
    /// 无扩展名十六进制 blob（<c>blobs/&lt;2hex&gt;/&lt;30hex&gt;</c>）。
    /// </summary>
    internal static bool IsCompiledBlobFileName(string fileName, string? parentDirName, bool includeManifests)
    {
        if (IsLarpWarmManifestFile(fileName))
            return includeManifests;
        string ext = Path.GetExtension(fileName).ToLowerInvariant();
        if (ext is ".blob" or ".bin" or ".pso")
            return true;
        return ext.Length == 0
            && fileName.Length is >= 16 and <= 64
            && IsHexString(fileName)
            && parentDirName is { Length: 2 }
            && IsHexString(parentDirName);
    }

    private static bool IsHexString(ReadOnlySpan<char> value)
    {
        if (value.IsEmpty)
            return false;
        foreach (char c in value)
        {
            if (!Uri.IsHexDigit(c))
                return false;
        }
        return true;
    }

    internal static IEnumerable<(string Path, long Bytes)> MeasureRoots(IEnumerable<string> roots)
    {
        var set = roots.Where(Path.IsPathFullyQualified)
            .Select(path => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (string root in set)
        {
            if (LauncherPaths.HasReparsePoint(Path.GetPathRoot(root)!, root)) continue;
            yield return (root, LauncherPaths.DirSize(root, separateRoots: set));
        }
    }

    /// <param name="shouldStop">
    /// Polled while deleting: pruning a multi-GB cache can take a while, and the player may start
    /// the game halfway through. The caller returns true to stop early (files already deleted stay
    /// deleted; the result reports what actually happened).
    /// </param>
    internal static PruneResult PruneOldest(IEnumerable<string> cacheRoots, long maxBytes,
        IReadOnlyList<string>? protectedPaths = null, Func<bool>? shouldStop = null,
        bool preview = false, ISet<string>? affectedDirectories = null)
    {
        if (maxBytes <= 0 || cacheRoots is null)
            return default;

        protectedPaths ??= [];

        var seenRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var candidates = new List<PruneCandidate>();

        foreach (string rawDir in cacheRoots)
        {
            if (string.IsNullOrWhiteSpace(rawDir)
                || !Path.IsPathFullyQualified(rawDir)
                || rawDir.Split('/', '\\').Any(segment => segment is "." or ".."))
                continue;

            string root;
            try
            {
                root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rawDir));
            }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
            {
                continue;
            }

            if (!seenRoots.Add(root)
                || root.StartsWith(@"\\?\", StringComparison.Ordinal)
                || root.StartsWith(@"\\.\", StringComparison.Ordinal))
                continue;

            var folder = new DirectoryInfo(root);
            if (folder.Parent is null || !folder.Exists)
                continue;

            if (protectedPaths.Where(Path.IsPathFullyQualified).Any(path => LauncherPaths.IsInside(root, path)))
                continue;

            if (!AncestorsSafe(folder))
                continue;

            IEnumerable<FileSystemInfo> topEntries;
            try
            {
                topEntries = folder.EnumerateFileSystemInfos().ToArray();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (var entry in topEntries)
            {
                if (entry is not DirectoryInfo subdir)
                    continue;
                string name = entry.Name.ToLowerInvariant();
                if (name == "shaders" || IsBlobDirectoryName(name))
                {
                    CollectPruneCandidates(subdir, root, blobs: name != "shaders", seenFiles, candidates);
                }
                else if (name == "pipelines")
                {
                    try
                    {
                        if ((File.GetAttributes(subdir.FullName) & FileAttributes.ReparsePoint) != 0)
                            continue;
                        foreach (var nested in subdir.EnumerateDirectories())
                        {
                            if (IsBlobDirectoryName(nested.Name))
                                CollectPruneCandidates(nested, root, blobs: true, seenFiles, candidates);
                        }
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                    {
                    }
                }
            }
        }

        long totalBefore = 0;
        foreach (var item in candidates)
            totalBefore += item.Size;

        if (totalBefore <= maxBytes)
            return new PruneResult(totalBefore, totalBefore, 0, 0, 0);

        long targetBytes = maxBytes <= 10 ? maxBytes : (long)(maxBytes * 0.9);
        candidates.Sort((a, b) =>
        {
            int cmp = a.LastWriteUtc.CompareTo(b.LastWriteUtc);
            return cmp != 0 ? cmp : StringComparer.OrdinalIgnoreCase.Compare(a.Path, b.Path);
        });

        long remaining = totalBefore;
        long freed = 0;
        int files = 0;
        int failed = 0;
        var touchedDirs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        int sinceCheck = 0;
        foreach (var item in candidates)
        {
            if (remaining <= targetBytes)
                break;

            // 每删十几个文件复查一次：清理期间玩家可能已经点启动，游戏正在写缓存。
            if (shouldStop is not null && ++sinceCheck >= 16)
            {
                sinceCheck = 0;
                if (shouldStop())
                    break;
            }

            try
            {
                if ((File.GetAttributes(item.Path) & FileAttributes.ReparsePoint) != 0)
                    continue;
                if (!preview) File.Delete(item.Path);
                files++;
                freed += item.Size;
                remaining = Math.Max(0, remaining - item.Size);
                string? parent = Path.GetDirectoryName(item.Path);
                if (!string.IsNullOrEmpty(parent))
                {
                    affectedDirectories?.Add(parent);
                    if (!preview) touchedDirs[parent] = item.RootDir;
                }
            }
            catch (FileNotFoundException)
            {
                remaining = Math.Max(0, remaining - item.Size);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                failed++;
            }
        }

        // Best-effort cleanup of empty leaf directories inside shaders/ or blobs* without ever removing the cache root.
        foreach (var entry in touchedDirs.OrderByDescending(pair => pair.Key.Length))
        {
            string? current = entry.Key;
            string root = entry.Value;
            while (!string.IsNullOrEmpty(current)
                   && !string.Equals(current, root, StringComparison.OrdinalIgnoreCase)
                   && LauncherPaths.IsInside(root, current))
            {
                try
                {
                    if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                        break;
                    if (Directory.EnumerateFileSystemEntries(current).Any())
                        break;
                    Directory.Delete(current, recursive: false);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    break;
                }
                current = Path.GetDirectoryName(current);
            }
        }

        return new PruneResult(totalBefore, remaining, files, freed, failed);

        static bool AncestorsSafe(DirectoryInfo leaf)
        {
            for (DirectoryInfo? parent = leaf; parent is not null; parent = parent.Parent)
            {
                try
                {
                    if ((File.GetAttributes(parent.FullName) & FileAttributes.ReparsePoint) != 0)
                        return false;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    return false;
                }
            }
            return true;
        }

        static void CollectPruneCandidates(DirectoryInfo dir, string rootDir, bool blobs,
            HashSet<string> seenFiles, List<PruneCandidate> output)
        {
            try
            {
                if ((File.GetAttributes(dir.FullName) & FileAttributes.ReparsePoint) != 0)
                    return;
                foreach (var nested in dir.EnumerateFileSystemInfos())
                {
                    if (nested is DirectoryInfo subdir)
                    {
                        CollectPruneCandidates(subdir, rootDir, blobs, seenFiles, output);
                        continue;
                    }
                    if (nested is not FileInfo file)
                        continue;
                    if ((file.Attributes & FileAttributes.ReparsePoint) != 0)
                        continue;
                    string ext = file.Extension.ToLowerInvariant();
                    bool compiled = blobs
                        ? IsCompiledBlobFileName(file.Name, file.Directory?.Name, includeManifests: false)
                        : ext is ".dxil" or ".dxbc" or ".spv" or ".bin" or ".cache" or ".cso";
                    if (!compiled)
                        continue;
                    if (seenFiles.Add(file.FullName))
                        output.Add(new PruneCandidate(file.FullName, rootDir, file.Length, file.LastWriteTimeUtc));
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Skip unreadable cache directories without aborting pruning.
            }
        }
    }

    internal static Result Clear(string directory, bool larp, params string[] protectedPaths) =>
        ClearCore(directory, larp, protectedPaths, preview: false);

    internal static Result PreviewClear(string directory, bool larp, params string[] protectedPaths) =>
        ClearCore(directory, larp, protectedPaths, preview: true);

    private static Result ClearCore(string directory, bool larp, string[] protectedPaths, bool preview)
    {
        if (!Path.IsPathFullyQualified(directory) || directory.Split('/', '\\').Any(segment => segment is "." or ".."))
            throw new InvalidOperationException();
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        var folder = new DirectoryInfo(root);
        if (folder.Parent is null || root.StartsWith(@"\\?\", StringComparison.Ordinal) || root.StartsWith(@"\\.\", StringComparison.Ordinal))
            throw new InvalidOperationException();

        foreach (string path in protectedPaths.Where(Path.IsPathFullyQualified))
            if (LauncherPaths.IsInside(root, path))
                throw new InvalidOperationException();

        // Preflight every target before deleting anything. Never follow a junction or symlink.
        for (DirectoryInfo? parent = folder; parent is not null; parent = parent.Parent)
        {
            try { CheckLink(parent); }
            catch (DirectoryNotFoundException) { return default; }
            catch (FileNotFoundException) { return default; }
        }

        var targets = new List<FileSystemInfo>();
        foreach (var entry in folder.EnumerateFileSystemInfos())
        {
            string name = entry.Name.ToLowerInvariant();
            if (entry is DirectoryInfo subdir)
            {
                if (name == "shaders" || (larp && IsBlobDirectoryName(name)))
                    CollectCache(subdir, name != "shaders");
                else if (name == "pipelines")
                {
                    CheckLink(subdir);
                    foreach (var file in subdir.EnumerateFiles())
                    {
                        string lower = file.Name.ToLowerInvariant();
                        if (lower is LibraryFile or DoneFile || (larp && IsLarpWarmManifestFile(file.Name)))
                            AddFile(file);
                    }
                    if (larp)
                    {
                        foreach (var nestedDir in subdir.EnumerateDirectories())
                        {
                            if (IsBlobDirectoryName(nestedDir.Name))
                                CollectCache(nestedDir, blobs: true);
                        }
                    }
                }
            }
            else if (name is ShaderIncompleteMarker or PipelineIncompleteMarker || (larp && IsLarpWarmManifestFile(entry.Name)))
                AddFile(entry);
        }

        long bytes = 0;
        int files = 0, failed = 0;
        foreach (var target in targets)
        {
            try
            {
                long size = target is FileInfo file ? file.Length : 0;
                if (!preview) target.Delete(); // Children first; non-recursive deletion fails if new files appeared.
                if (target is FileInfo) { files++; bytes += size; }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { failed++; }
        }
        return new Result(bytes, files, failed);

        void AddFile(FileSystemInfo item)
        {
            CheckLink(item);
            targets.Add(item);
        }

        // A custom cache may also contain source files. Keep their parent directories intact.
        bool CollectCache(DirectoryInfo child, bool blobs)
        {
            CheckLink(child);
            bool removable = true;
            foreach (var nested in child.EnumerateFileSystemInfos())
            {
                if (nested is DirectoryInfo subdir)
                {
                    removable &= CollectCache(subdir, blobs);
                    continue;
                }
                string extension = nested.Extension.ToLowerInvariant();
                bool compiled = blobs
                    ? IsCompiledBlobFileName(nested.Name, child.Name, includeManifests: true)
                    : extension is ".dxil" or ".dxbc" or ".spv" or ".bin" or ".cache" or ".cso";
                if (compiled)
                    AddFile(nested);
                else
                    removable = false;
            }
            if (removable)
                targets.Add(child);
            return removable;
        }

        static void CheckLink(FileSystemInfo item)
        {
            if ((File.GetAttributes(item.FullName) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException();
        }
    }
}
