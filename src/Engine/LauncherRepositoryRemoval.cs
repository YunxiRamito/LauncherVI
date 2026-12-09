using System.IO;

namespace LauncherVI.Engine;

/// <summary>被跳过的目录：路径 + 不删的理由（写日志，别让"没删"变成静默行为）。</summary>
internal sealed record RefusedFolder(string Path, string Reason);

/// <summary>
/// 一次卸载要动的目录：<see cref="Folders"/> 已经按"深的先删"排好，
/// <see cref="Refused"/> 是判定为不安全、永远不会碰的路径。
/// </summary>
internal sealed record RepositoryRemovalPlan(
    string Repo,
    IReadOnlyList<string> Folders,
    IReadOnlyList<RefusedFolder> Refused);

/// <summary>执行结果：<see cref="Leftover"/> 非空说明有目录没删掉，调用方不能清登记。</summary>
internal sealed record RepositoryRemovalOutcome(
    bool Ok,
    string Error,
    IReadOnlyList<string> Deleted,
    IReadOnlyList<string> Leftover);

/// <summary>卸载期间的实时进度：已处理条目数、总条目数、当前目录名、是否处于不确定扫描阶段。</summary>
internal sealed record RepositoryRemovalProgress(
    int CompletedItems,
    int TotalItems,
    string CurrentFolder,
    bool Indeterminate);

/// <summary>
/// 卸载一个本地仓库时的"删什么"判定与执行。
/// <para>
/// 这里只碰文件系统：注册表条目（Installed / LaunchProfiles / Precompile.Compiled）由调用方
/// 在文件删干净之后才清。顺序是刻意的——文件删不掉时留着登记，用户能重试，
/// 也不会出现"列表里没有、磁盘上还在、启动按钮却以为没装"的三方不一致。
/// </para>
/// </summary>
internal static class LauncherRepositoryRemoval
{
    private static readonly char[] Separators = [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar];

    /// <summary>
    /// 汇总要删的目录：安装目录跟 <paramref name="deleteFiles"/>，着色器缓存跟
    /// <paramref name="deleteShaders"/>（两者互相独立，删缓存不影响安装目录）。
    /// </summary>
    internal static RepositoryRemovalPlan Plan(
        string repo,
        IEnumerable<string> installDirs,
        IEnumerable<string> shaderDirs,
        bool deleteFiles,
        bool deleteShaders,
        string dataDir,
        string gameDir)
    {
        var folders = new List<string>();
        var refused = new List<RefusedFolder>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (deleteFiles)
            Collect(installDirs, dataDir, gameDir, folders, refused, seen);
        if (deleteShaders)
            Collect(shaderDirs, dataDir, gameDir, folders, refused, seen);

        // 深的先删：同一次卸载里既可能给出版本目录，也可能给出仓库根目录。
        folders.Sort((left, right) => right.Length.CompareTo(left.Length));
        return new RepositoryRemovalPlan(repo, folders, refused);
    }

    /// <summary>
    /// 这个目录能不能直接删：必须是绝对路径、不能是盘根、不能与数据目录互相包含、
    /// 不能是游戏目录本身或它的上级。返回空串表示可以删，否则是拒绝理由。
    /// </summary>
    internal static string SafetyRefusal(string folder, string dataDir, string gameDir)
    {
        if (string.IsNullOrWhiteSpace(folder))
            return "空路径";
        if (!Path.IsPathFullyQualified(folder))
            return "不是绝对路径";

        string full;
        try
        {
            full = Path.GetFullPath(folder);
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return "路径无效";
        }

        string root = Path.GetPathRoot(full) ?? string.Empty;
        if (root.Length > 0 && Same(full.TrimEnd(Separators), root.TrimEnd(Separators)))
            return "盘符根目录";

        if (!string.IsNullOrWhiteSpace(dataDir))
        {
            // 数据目录本身、它的上级、以及它的直系子目录（settings.json / logs / cache 根）都不动；
            // 更深的路径才是缓存与导出目录 —— 卸载着色器缓存正好要删 cache/per-port/<仓库> 这种。
            string data = dataDir.TrimEnd(Separators);
            if (Same(full.TrimEnd(Separators), data))
                return "是启动器数据目录本身";
            if (LauncherPaths.IsInside(full, dataDir))
                return "是启动器数据目录的上级";
            if (LauncherPaths.IsInside(dataDir, full) && IsDirectChild(data, full))
                return "是启动器数据目录的直系子目录";
        }

        if (!string.IsNullOrWhiteSpace(gameDir) && LauncherPaths.IsInside(full, gameDir))
            return "是游戏目录本身或它的上级";

        return string.Empty;
    }

    /// <summary>
    /// 按计划删目录。<see cref="LauncherPaths.DeleteTree"/> 是尽力而为的（不抛异常），
    /// 所以这里必须自己看结果：删不掉就报失败，调用方据此保留登记。
    /// 传入 <paramref name="progress"/> 时先统计文件与子目录再逐项删除，以便界面实时展示进度。
    /// </summary>
    internal static RepositoryRemovalOutcome Execute(RepositoryRemovalPlan plan,
        Action<RepositoryRemovalProgress>? progress = null)
    {
        var deleted = new List<string>();
        var leftover = new List<string>();
        if (progress is null)
        {
            foreach (string folder in plan.Folders)
            {
                if (!Directory.Exists(folder))
                {
                    deleted.Add(folder);
                    continue;
                }

                LauncherPaths.DeleteTree(folder);
                if (Directory.Exists(folder))
                    leftover.Add(folder);
                else
                    deleted.Add(folder);
            }
        }
        else
        {
            progress(new RepositoryRemovalProgress(0, 0, string.Empty, Indeterminate: true));
            var folderEntries = new List<(string Folder, string Label, bool Exists, bool Reparse, List<string> Files, List<string> Dirs)>(plan.Folders.Count);
            int totalItems = 0;
            foreach (string folder in plan.Folders)
            {
                string label = Path.GetFileName(folder.TrimEnd(Separators));
                if (label.Length == 0)
                    label = folder;

                if (!Directory.Exists(folder))
                {
                    folderEntries.Add((folder, label, Exists: false, Reparse: false, [], []));
                    totalItems += 1;
                    continue;
                }

                bool reparse = false;
                try
                {
                    reparse = new DirectoryInfo(folder).Attributes.HasFlag(FileAttributes.ReparsePoint);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
                {
                    _ = ex;
                    reparse = false;
                }

                if (reparse)
                {
                    folderEntries.Add((folder, label, Exists: true, Reparse: true, [], []));
                    totalItems += 1;
                    continue;
                }

                var (files, dirs) = CollectEntriesSafe(folder);
                folderEntries.Add((folder, label, Exists: true, Reparse: false, files, dirs));
                totalItems += Math.Max(1, files.Count + dirs.Count + 1);
            }

            int completed = 0;
            long lastReportTick = Environment.TickCount64;
            void Report(string label, bool force = false)
            {
                long now = Environment.TickCount64;
                if (!force && now - lastReportTick < 40)
                    return;
                lastReportTick = now;
                progress(new RepositoryRemovalProgress(completed, Math.Max(1, totalItems), label, Indeterminate: false));
            }

            Report(folderEntries.FirstOrDefault().Label ?? string.Empty, force: true);
            foreach (var entry in folderEntries)
            {
                if (!entry.Exists || entry.Reparse)
                {
                    if (entry.Exists)
                        LauncherPaths.DeleteTree(entry.Folder);
                    completed += 1;
                    Report(entry.Label, force: true);
                    if (Directory.Exists(entry.Folder))
                        leftover.Add(entry.Folder);
                    else
                        deleted.Add(entry.Folder);
                    continue;
                }

                foreach (string file in entry.Files)
                {
                    TryDeleteFile(file);
                    completed += 1;
                    Report(entry.Label);
                }

                for (int i = entry.Dirs.Count - 1; i >= 0; i--)
                {
                    TryDeleteEmptyDir(entry.Dirs[i]);
                    completed += 1;
                    Report(entry.Label);
                }

                if (Directory.Exists(entry.Folder))
                    LauncherPaths.DeleteTree(entry.Folder);
                completed += 1;
                Report(entry.Label, force: true);

                if (Directory.Exists(entry.Folder))
                    leftover.Add(entry.Folder);
                else
                    deleted.Add(entry.Folder);
            }
        }

        if (leftover.Count == 0)
            return new RepositoryRemovalOutcome(true, string.Empty, deleted, leftover);

        string error = $"目录删不掉（可能仍被占用）：{leftover[0]}";
        LauncherLog.Write("repository", $"卸载 {plan.Repo} 时{error}");
        return new RepositoryRemovalOutcome(false, error, deleted, leftover);
    }

    private static (List<string> Files, List<string> Dirs) CollectEntriesSafe(string root)
    {
        var files = new List<string>();
        var dirs = new List<string>();
        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            string current = stack.Pop();
            try
            {
                var info = new DirectoryInfo(current);
                foreach (var file in info.EnumerateFiles())
                    files.Add(file.FullName);
                foreach (var child in info.EnumerateDirectories())
                {
                    dirs.Add(child.FullName);
                    if (!child.Attributes.HasFlag(FileAttributes.ReparsePoint))
                        stack.Push(child.FullName);
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
            {
                // Keep walking remaining entries; DeleteTree handles any stragglers.
            }
        }
        return (files, dirs);
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // Fallback DeleteTree handles remaining entries and leftover check catches real locks.
        }
    }

    private static void TryDeleteEmptyDir(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: false);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // Fallback DeleteTree handles remaining entries and leftover check catches real locks.
        }
    }

    /// <summary>
    /// 删完之后顺手收掉空掉的上级目录（只到 <paramref name="stopAt"/> 为止），
    /// 免得重装时 version/ 和仓库目录还留着一串空壳。
    /// </summary>
    internal static void PruneEmptyParents(string folder, string stopAt)
    {
        if (string.IsNullOrWhiteSpace(folder) || string.IsNullOrWhiteSpace(stopAt))
            return;

        string stop;
        string? current;
        try
        {
            stop = Path.GetFullPath(stopAt);
            current = Path.GetDirectoryName(Path.GetFullPath(folder));
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return;
        }

        while (current is not null && !Same(current, stop) && LauncherPaths.IsInside(stop, current))
        {
            if (!Directory.Exists(current))
            {
                current = Path.GetDirectoryName(current);
                continue;
            }
            try
            {
                if (Directory.EnumerateFileSystemEntries(current).Any())
                    return;
                Directory.Delete(current);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return;
            }
            current = Path.GetDirectoryName(current);
        }
    }

    private static void Collect(IEnumerable<string> candidates, string dataDir, string gameDir,
        List<string> folders, List<RefusedFolder> refused, HashSet<string> seen)
    {
        foreach (string raw in candidates)
        {
            if (string.IsNullOrWhiteSpace(raw))
                continue;

            string full;
            try
            {
                full = Path.GetFullPath(raw);
            }
            catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
            {
                refused.Add(new RefusedFolder(raw, "路径无效"));
                continue;
            }

            string refusal = SafetyRefusal(full, dataDir, gameDir);
            if (refusal.Length > 0)
            {
                refused.Add(new RefusedFolder(full, refusal));
                LauncherLog.Write("repository", $"卸载时跳过目录（{refusal}）：{full}");
                continue;
            }

            if (seen.Add(full))
                folders.Add(full);
        }
    }

    private static bool Same(string left, string right) =>
        string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    /// <summary><paramref name="child"/> 是不是 <paramref name="parent"/> 的直系子目录（只隔一层）。</summary>
    private static bool IsDirectChild(string parent, string child)
    {
        string? directory = Path.GetDirectoryName(child.TrimEnd(Separators));
        return directory is not null && Same(directory.TrimEnd(Separators), parent);
    }
}
