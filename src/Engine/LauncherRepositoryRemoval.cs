using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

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
    IReadOnlyList<RefusedFolder> Refused)
{
    internal string? TargetVersion { get; init; }
    internal RemovalProtection? Protection { get; init; }
    internal IReadOnlyList<string> InstallFolders { get; init; } = [];
    internal IReadOnlyDictionary<string, RemovalDirectoryId?>? Identities { get; init; }
    internal string? BlockedReason { get; init; }
}

// UI provides the live deployment root and the configured save, backup and launch paths.
internal sealed record RemovalProtection(string DeployRoot, IReadOnlyList<string> ProtectedPaths);
internal readonly record struct RemovalDirectoryId(ulong Volume, ulong Low, ulong High);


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

/// <summary>一次卸载操作的影响范围：整仓卸载、仅删非当前版本、或删当前版本并自动回退到剩余最新已装版本。</summary>
internal enum RepositoryRemovalScope
{
    FullRepository,
    SingleVersionKeepCurrent,
    SingleVersionPromoteFallback,
}

/// <summary>纯数据的已装版本快照，用于无 UI 依赖的卸载规划、目录冲突保护与回退版本选择。</summary>
internal sealed record InstalledVersionSnapshot(
    string Version,
    string DisplayLabel,
    string BuiltAt,
    string InstalledAt,
    IReadOnlyList<string> BuildIds,
    IReadOnlyList<string> Directories,
    IReadOnlyList<string> ShaderDirectories,
    bool IsCurrent,
    bool FolderExists);

/// <summary>
/// 面向单版本 / 整仓卸载的完整规划：
/// <see cref="DiskPlan"/> 是实际要删除的安全目录；
/// <see cref="ProtectedSharedFolders"/> 记录因仍被其它保留版本使用而被保护跳过的目录；
/// <see cref="PromotedVersion"/> 在卸载当前版本且同仓仍有其它版本时指明新的当前版本。
/// </summary>
internal sealed record VersionRemovalPlan(
    string Repo,
    string? TargetVersion,
    RepositoryRemovalScope Scope,
    RepositoryRemovalPlan DiskPlan,
    IReadOnlyList<string> PlannedInstallFolders,
    IReadOnlyList<string> PlannedShaderFolders,
    IReadOnlyList<string> ProtectedSharedFolders,
    InstalledVersionSnapshot? PromotedVersion,
    bool RemovesShaderCache);

/// <summary>磁盘清理完成后提交登记变更的结果摘要。</summary>
internal sealed record RepositoryRegistryOutcome(
    RepositoryRemovalScope Scope,
    string? PromotedVersion,
    InstalledBuild? PromotedBuild,
    bool ClearedRepository,
    bool ForgotShaderCompiled,
    bool ClearedLaunchProfile,
    bool UpdatedSelectedVersion,
    string NextSelectedVersion);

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
    /// 规划单版本卸载或整仓卸载：
    /// <list type="bullet">
    /// <item>当 <paramref name="targetVersion"/> 为空，或移除后不再剩余任何已装版本时，走 <see cref="RepositoryRemovalScope.FullRepository"/>；</item>
    /// <item>卸载非当前版本时，仅删除该版本独占目录，保护仍被其它保留版本使用的目录，共享着色器缓存绝不触碰；</item>
    /// <item>卸载当前版本且仍有其它已装版本时，自动选出剩余最新已装版本作为回退目标（优先磁盘上实际存在的版本）。</item>
    /// </list>
    /// </summary>
    internal static VersionRemovalPlan PlanVersionRemoval(
        string repo,
        IReadOnlyList<InstalledVersionSnapshot> allVersions,
        string? targetVersion,
        IEnumerable<string> repoExtraInstallDirs,
        IEnumerable<string> repoLevelShaderDirs,
        bool perVersionShaderIsolation,
        bool deleteFiles,
        bool deleteShaders,
        string dataDir,
        string gameDir,
        RemovalProtection? protection = null)
    {
        var plan = PlanCore(repo, allVersions, targetVersion, repoExtraInstallDirs, repoLevelShaderDirs,
            perVersionShaderIsolation, deleteFiles, deleteShaders, dataDir, gameDir);
        if (!deleteFiles) return plan;

        var disk = plan.DiskPlan with
        {
            TargetVersion = plan.TargetVersion,
            Protection = protection,
            InstallFolders = plan.PlannedInstallFolders,
        };
        string? reason = Validate(disk, out var identities);
        // Only shared directories explicitly shown as retained may be skipped.
        reason ??= disk.Refused.FirstOrDefault(item =>
            !plan.ProtectedSharedFolders.Contains(item.Path, StringComparer.OrdinalIgnoreCase))?.Reason;
        if (reason is null)
            return plan with { DiskPlan = disk with { Identities = identities } };

        // Do not delete an unrelated subset after an ownership check failed.
        return plan with
        {
            DiskPlan = disk with { Folders = [], BlockedReason = reason,
                Refused = [.. disk.Refused, .. disk.Folders.Select(path => new RefusedFolder(path, reason))] },
            PlannedInstallFolders = [],
            PlannedShaderFolders = [],
            RemovesShaderCache = false,
        };
    }

    private static VersionRemovalPlan PlanCore(
        string repo, IReadOnlyList<InstalledVersionSnapshot> allVersions, string? targetVersion,
        IEnumerable<string> repoExtraInstallDirs, IEnumerable<string> repoLevelShaderDirs,
        bool perVersionShaderIsolation, bool deleteFiles, bool deleteShaders, string dataDir, string gameDir)
    {
        bool explicitFullRepo = string.IsNullOrWhiteSpace(targetVersion);
        InstalledVersionSnapshot? target = explicitFullRepo
            ? null
            : allVersions.FirstOrDefault(v => Same(v.Version, targetVersion!));
        var remaining = explicitFullRepo
            ? new List<InstalledVersionSnapshot>()
            : allVersions.Where(v => !Same(v.Version, targetVersion!)).ToList();

        bool effectiveDeleteShaders = deleteFiles && deleteShaders;
        var protectedShared = new List<string>();
        var extraRefused = new List<RefusedFolder>();

        if (explicitFullRepo || remaining.Count == 0)
        {
            var installCandidates = allVersions
                .SelectMany(v => v.Directories)
                .Concat(repoExtraInstallDirs);
            var shaderCandidates = allVersions
                .SelectMany(v => v.ShaderDirectories)
                .Concat(repoLevelShaderDirs);

            var installPreview = Plan(repo, installCandidates, [], deleteFiles: true, deleteShaders: false, dataDir, gameDir);
            var shaderPreview = Plan(repo, [], shaderCandidates, deleteFiles: false, deleteShaders: true, dataDir, gameDir);
            var diskPlan = Plan(repo, installCandidates, shaderCandidates, deleteFiles, effectiveDeleteShaders, dataDir, gameDir);

            return new VersionRemovalPlan(
                Repo: repo,
                TargetVersion: explicitFullRepo ? null : targetVersion,
                Scope: RepositoryRemovalScope.FullRepository,
                DiskPlan: diskPlan,
                PlannedInstallFolders: deleteFiles ? installPreview.Folders : [],
                PlannedShaderFolders: effectiveDeleteShaders ? shaderPreview.Folders : [],
                ProtectedSharedFolders: [],
                PromotedVersion: null,
                RemovesShaderCache: effectiveDeleteShaders && shaderPreview.Folders.Count > 0);
        }

        if (target is null)
        {
            return new VersionRemovalPlan(
                Repo: repo,
                TargetVersion: targetVersion,
                Scope: RepositoryRemovalScope.SingleVersionKeepCurrent,
                DiskPlan: new RepositoryRemovalPlan(repo, [], []),
                PlannedInstallFolders: [],
                PlannedShaderFolders: [],
                ProtectedSharedFolders: [],
                PromotedVersion: null,
                RemovesShaderCache: false);
        }

        var scope = target.IsCurrent
            ? RepositoryRemovalScope.SingleVersionPromoteFallback
            : RepositoryRemovalScope.SingleVersionKeepCurrent;
        var promoted = scope == RepositoryRemovalScope.SingleVersionPromoteFallback
            ? SelectFallbackCurrentVersion(remaining)
            : null;

        var keptInstallDirs = NormalizeValidFolders(remaining.SelectMany(v => v.Directories));
        var keptShaderDirs = NormalizeValidFolders(remaining.SelectMany(v => v.ShaderDirectories));
        var keptAllDirs = keptInstallDirs.Concat(keptShaderDirs).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        var safeInstallDirs = FilterProtectedFolders(target.Directories, keptAllDirs, protectedShared, extraRefused);
        // 仅在版本隔离（perPort）模式下清理该版本专属着色器目录；共享着色器缓存绝不随单版本删除。
        var safeShaderDirs = perVersionShaderIsolation
            ? FilterProtectedFolders(target.ShaderDirectories, keptAllDirs, protectedShared, extraRefused)
            : new List<string>();

        var singleInstallPreview = Plan(repo, safeInstallDirs, [], deleteFiles: true, deleteShaders: false, dataDir, gameDir);
        var singleShaderPreview = Plan(repo, [], safeShaderDirs, deleteFiles: false, deleteShaders: true, dataDir, gameDir);
        var rawDiskPlan = Plan(repo, safeInstallDirs, safeShaderDirs, deleteFiles, effectiveDeleteShaders, dataDir, gameDir);
        var mergedRefused = rawDiskPlan.Refused.Concat(extraRefused).ToList();
        var mergedDiskPlan = rawDiskPlan with { Refused = mergedRefused };

        return new VersionRemovalPlan(
            Repo: repo,
            TargetVersion: target.Version,
            Scope: scope,
            DiskPlan: mergedDiskPlan,
            PlannedInstallFolders: deleteFiles ? singleInstallPreview.Folders : [],
            PlannedShaderFolders: effectiveDeleteShaders ? singleShaderPreview.Folders : [],
            ProtectedSharedFolders: protectedShared,
            PromotedVersion: promoted,
            RemovesShaderCache: effectiveDeleteShaders && singleShaderPreview.Folders.Count > 0);
    }

    /// <summary>
    /// 磁盘文件确认删除成功（或“仅移出列表”）之后，原子提交 <see cref="LauncherInstalledBuilds"/> 与设置侧登记变更。
    /// 任何磁盘删除失败时调用方不得调用本方法。
    /// </summary>
    internal static RepositoryRegistryOutcome CommitRemoval(
        VersionRemovalPlan plan,
        string currentInstalledVersion,
        string selectedRepo,
        string selectedVersion,
        Action<InstalledBuild> setCurrentInstalledBuild,
        Action clearRepositoryRegistration,
        Action forgetShaderCompiled,
        Action<string> setSelectedVersion)
    {
        bool repoSelected = Same(selectedRepo, plan.Repo);

        if (plan.Scope == RepositoryRemovalScope.FullRepository)
        {
            LauncherInstalledBuilds.ForgetRepository(plan.Repo);
            clearRepositoryRegistration();
            forgetShaderCompiled();
            if (repoSelected)
                setSelectedVersion(string.Empty);
            return new RepositoryRegistryOutcome(
                Scope: RepositoryRemovalScope.FullRepository,
                PromotedVersion: null,
                PromotedBuild: null,
                ClearedRepository: true,
                ForgotShaderCompiled: true,
                ClearedLaunchProfile: true,
                UpdatedSelectedVersion: repoSelected,
                NextSelectedVersion: string.Empty);
        }

        if (!string.IsNullOrWhiteSpace(plan.TargetVersion))
            LauncherInstalledBuilds.ForgetVersion(plan.Repo, plan.TargetVersion);

        if (plan.Scope == RepositoryRemovalScope.SingleVersionKeepCurrent)
        {
            bool needSyncSelected = repoSelected
                && !string.IsNullOrWhiteSpace(plan.TargetVersion)
                && Same(selectedVersion, plan.TargetVersion)
                && !string.IsNullOrWhiteSpace(currentInstalledVersion);
            if (needSyncSelected)
                setSelectedVersion(currentInstalledVersion);

            return new RepositoryRegistryOutcome(
                Scope: RepositoryRemovalScope.SingleVersionKeepCurrent,
                PromotedVersion: null,
                PromotedBuild: null,
                ClearedRepository: false,
                ForgotShaderCompiled: false,
                ClearedLaunchProfile: false,
                UpdatedSelectedVersion: needSyncSelected,
                NextSelectedVersion: needSyncSelected ? currentInstalledVersion : selectedVersion);
        }

        // 卸载当前版本且同仓还有其它版本：从剩余记录中选取回退构建并提升为新的当前版本。
        var promotedBuild = PickPromotedBuild(plan.Repo, plan.PromotedVersion?.Version);
        if (promotedBuild is null)
        {
            // 极端竞态（所有剩余构建同时从 launcher-builds.json 消失）：安全退化为整仓清登记，避免悬挂引用。
            LauncherInstalledBuilds.ForgetRepository(plan.Repo);
            clearRepositoryRegistration();
            forgetShaderCompiled();
            if (repoSelected)
                setSelectedVersion(string.Empty);
            return new RepositoryRegistryOutcome(
                Scope: RepositoryRemovalScope.FullRepository,
                PromotedVersion: null,
                PromotedBuild: null,
                ClearedRepository: true,
                ForgotShaderCompiled: true,
                ClearedLaunchProfile: true,
                UpdatedSelectedVersion: repoSelected,
                NextSelectedVersion: string.Empty);
        }

        setCurrentInstalledBuild(promotedBuild);
        forgetShaderCompiled();
        if (repoSelected)
            setSelectedVersion(promotedBuild.Version);

        return new RepositoryRegistryOutcome(
            Scope: RepositoryRemovalScope.SingleVersionPromoteFallback,
            PromotedVersion: promotedBuild.Version,
            PromotedBuild: promotedBuild,
            ClearedRepository: false,
            ForgotShaderCompiled: true,
            ClearedLaunchProfile: false,
            UpdatedSelectedVersion: repoSelected,
            NextSelectedVersion: repoSelected ? promotedBuild.Version : selectedVersion);
    }

    /// <summary>负数表示 <paramref name="left"/> 比 <paramref name="right"/> 更新（排在前面）。</summary>
    internal static int CompareVersionRecency(InstalledVersionSnapshot left, InstalledVersionSnapshot right)
    {
        if (ReferenceEquals(left, right))
            return 0;

        bool leftLabelled = LauncherVersionNames.TryParseReleaseLabel(left.DisplayLabel, out long[] leftDigits);
        bool rightLabelled = LauncherVersionNames.TryParseReleaseLabel(right.DisplayLabel, out long[] rightDigits);
        if (leftLabelled && rightLabelled)
        {
            int byLabel = LauncherVersionNames.CompareReleaseDigits(leftDigits, rightDigits);
            if (byLabel != 0)
                return -byLabel;
        }

        DateTime leftBuilt = LauncherVersionNames.ParseTime(left.BuiltAt);
        DateTime rightBuilt = LauncherVersionNames.ParseTime(right.BuiltAt);
        if (leftBuilt != DateTime.MinValue && rightBuilt != DateTime.MinValue)
        {
            int byBuilt = rightBuilt.CompareTo(leftBuilt);
            if (byBuilt != 0)
                return byBuilt;
        }

        bool leftStamped = LauncherVersionNames.TryParse(left.Version, out var leftStamp);
        bool rightStamped = LauncherVersionNames.TryParse(right.Version, out var rightStamp);
        if (leftStamped && rightStamped)
        {
            int byDate = rightStamp.Date.CompareTo(leftStamp.Date);
            if (byDate != 0)
                return byDate;
            int byOrdinal = rightStamp.Ordinal.CompareTo(leftStamp.Ordinal);
            if (byOrdinal != 0)
                return byOrdinal;
        }

        DateTime leftEffective = leftBuilt != DateTime.MinValue
            ? leftBuilt
            : leftStamped ? leftStamp.Date : LauncherVersionNames.ParseTime(left.InstalledAt);
        DateTime rightEffective = rightBuilt != DateTime.MinValue
            ? rightBuilt
            : rightStamped ? rightStamp.Date : LauncherVersionNames.ParseTime(right.InstalledAt);
        int byEffective = rightEffective.CompareTo(leftEffective);
        if (byEffective != 0)
            return byEffective;

        int byInstalled = LauncherVersionNames.ParseTime(right.InstalledAt)
            .CompareTo(LauncherVersionNames.ParseTime(left.InstalledAt));
        if (byInstalled != 0)
            return byInstalled;

        return string.Compare(right.Version, left.Version, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>从剩余版本中挑选回退用的新当前版本：磁盘上实际存在的版本优先，其次按最新版本号/构建时间。</summary>
    internal static InstalledVersionSnapshot? SelectFallbackCurrentVersion(
        IEnumerable<InstalledVersionSnapshot> remainingVersions)
    {
        var list = remainingVersions.ToList();
        if (list.Count == 0)
            return null;

        list.Sort((left, right) =>
        {
            int byExists = (right.FolderExists ? 1 : 0) - (left.FolderExists ? 1 : 0);
            if (byExists != 0)
                return byExists;
            return CompareVersionRecency(left, right);
        });
        return list[0];
    }

    /// <summary>统计多个目录的总占用空间，自动去重并跳过被上级目录已覆盖的子目录，避免重复累加。</summary>
    internal static long SumNonOverlappingDirSizes(IEnumerable<string> directories, int maxEntries = 50_000) =>
        new DirectorySizeScan(default, maxEntries).Sum(directories);

    // One scan owns one cache. Reuse measurements across version rows and their
    // repository total, never across refreshes or installation changes.
    internal sealed class DirectorySizeScan(CancellationToken cancellation, int maxEntries = 50_000)
    {
        private readonly Dictionary<string, long> _bytes = new(StringComparer.OrdinalIgnoreCase);

        internal long Sum(IEnumerable<string> directories)
        {
            cancellation.ThrowIfCancellationRequested();
            var roots = new List<string>();
            long total = 0;
            foreach (string path in NormalizeValidFolders(directories).OrderBy(path => path.Length))
            {
                cancellation.ThrowIfCancellationRequested();
                if (roots.Any(parent => LauncherPaths.IsInside(parent, path))) continue;
                roots.Add(path);
                if (!_bytes.TryGetValue(path, out long bytes))
                    _bytes[path] = bytes = LauncherPaths.DirSize(path, maxEntries, cancellation: cancellation);
                total = checked(total + bytes);
            }
            return total;
        }
    }

    /// <summary>删掉着色器缓存目录后收掉空壳上级目录（停在对应缓存根，绝不越界）。</summary>
    internal static void PruneEmptyShaderParents(string folder, string dataDir, string shaderRoot, string effectiveShaderDir)
    {
        if (string.IsNullOrWhiteSpace(folder))
            return;
        string portsRoot = string.IsNullOrWhiteSpace(dataDir) ? string.Empty : Path.Combine(dataDir, "ports");
        if (portsRoot.Length > 0 && LauncherPaths.IsInside(portsRoot, folder))
        {
            PruneEmptyParents(folder, portsRoot);
            return;
        }
        if (!string.IsNullOrWhiteSpace(shaderRoot) && LauncherPaths.IsInside(shaderRoot, folder))
        {
            PruneEmptyParents(folder, shaderRoot);
            return;
        }
        if (!string.IsNullOrWhiteSpace(effectiveShaderDir) && LauncherPaths.IsInside(effectiveShaderDir, folder))
            PruneEmptyParents(folder, effectiveShaderDir);
    }

    private static InstalledBuild? PickPromotedBuild(string repo, string? preferredVersion)
    {
        var remainingBuilds = LauncherInstalledBuilds.Load()
            .Where(entry => Same(entry.Repo, repo))
            .ToList();
        if (remainingBuilds.Count == 0)
            return null;

        if (!string.IsNullOrWhiteSpace(preferredVersion))
        {
            var preferredBuilds = remainingBuilds
                .Where(entry => Same(entry.Version, preferredVersion))
                .ToList();
            var presentPreferred = preferredBuilds.FirstOrDefault(entry =>
                LauncherInstalledBuilds.Find(entry.Repo, entry.Version, entry.BuildId) is not null);
            if (presentPreferred is not null)
                return presentPreferred;
            if (preferredBuilds.Count > 0)
                return preferredBuilds[0];
        }

        // 若首选版本记录已丢失，按构建快照重新选最新的剩余构建（仍优先磁盘上存在的 EXE）。
        var presentFallback = remainingBuilds
            .Where(entry => LauncherInstalledBuilds.Find(entry.Repo, entry.Version, entry.BuildId) is not null)
            .ToList();
        var pool = presentFallback.Count > 0 ? presentFallback : remainingBuilds;
        return pool
            .OrderByDescending(entry => LauncherVersionNames.TryParse(entry.Version, out var stamp)
                ? (stamp.Date, stamp.Ordinal)
                : (LauncherVersionNames.ParseTime(entry.InstalledAt), 0))
            .ThenByDescending(entry => LauncherVersionNames.ParseTime(entry.InstalledAt))
            .FirstOrDefault();
    }

    private static List<string> NormalizeValidFolders(IEnumerable<string> rawFolders)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string raw in rawFolders)
        {
            if (string.IsNullOrWhiteSpace(raw) || !Path.IsPathFullyQualified(raw))
                continue;
            try
            {
                string full = Path.GetFullPath(raw).TrimEnd(Separators);
                if (full.Length > 0 && seen.Add(full))
                    result.Add(full);
            }
            catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
            {
                // Ignore malformed paths when building protection sets.
            }
        }
        return result;
    }

    private static List<string> FilterProtectedFolders(
        IEnumerable<string> candidates,
        IReadOnlyList<string> protectedRoots,
        List<string> protectedShared,
        List<RefusedFolder> refused)
    {
        var safe = new List<string>();
        var seenSafe = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenProtected = new HashSet<string>(protectedShared, StringComparer.OrdinalIgnoreCase);

        foreach (string raw in candidates)
        {
            if (string.IsNullOrWhiteSpace(raw))
                continue;

            string full;
            try
            {
                full = Path.IsPathFullyQualified(raw) ? Path.GetFullPath(raw) : raw;
            }
            catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
            {
                safe.Add(raw); // 让 Plan 统一产出「路径无效」的 Refused 记录
                continue;
            }

            if (Path.IsPathFullyQualified(full) &&
                protectedRoots.Any(kept => Overlaps(full, kept)))
            {
                if (seenProtected.Add(full))
                {
                    protectedShared.Add(full);
                    refused.Add(new RefusedFolder(full, "仍有其它已装版本正在使用该目录"));
                    LauncherLog.Write("repository", $"单版本卸载保护：跳过仍被其它已装版本使用的目录：{full}");
                }
                continue;
            }

            if (seenSafe.Add(full))
                safe.Add(full);
        }

        return safe;
    }

    private static bool Overlaps(string a, string b) =>
        LauncherPaths.IsInside(a, b) || LauncherPaths.IsInside(b, a);

    // Resolve aliases of protected roots too. The deletion side rejects links on the
    // path entirely, but a *different* repository can be registered through a junction.
    private static void Protect(HashSet<string> paths, string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        if (!Path.IsPathFullyQualified(path))
            throw new IOException("受保护目录不是绝对路径。");
        string full = Path.GetFullPath(path);
        if (!paths.Add(full)) return;
        string current = Path.GetPathRoot(full)!;
        foreach (string part in Path.GetRelativePath(current, full).Split(Separators, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            FileSystemInfo item = File.Exists(current) ? new FileInfo(current) : new DirectoryInfo(current);
            if (item.Exists && (item.Attributes & FileAttributes.ReparsePoint) != 0)
                current = item.ResolveLinkTarget(true)?.FullName ?? throw new IOException("无法确认受保护目录的实际路径。");
        }
        paths.Add(current);
    }

    private static string? Validate(RepositoryRemovalPlan plan, out Dictionary<string, RemovalDirectoryId?> identities)
    {
        identities = new(StringComparer.OrdinalIgnoreCase);
        if (plan.BlockedReason is not null || plan.Folders.Count == 0) return plan.BlockedReason;
        try
        {
            var protectedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var owned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            Protect(protectedPaths, LauncherPaths.SaveBackupDir);
            Protect(protectedPaths, AppContext.BaseDirectory);
            if (plan.Protection is { } protection)
                foreach (string path in protection.ProtectedPaths) Protect(protectedPaths, path);
            foreach (var entry in LauncherInstalledBuilds.ReadForRemoval())
            {
                if (!Same(entry.Repo, plan.Repo) || Same(entry.Source, "adopt")
                    || (plan.TargetVersion is { Length: > 0 } version && !Same(version, entry.Version)))
                {
                    Protect(protectedPaths, entry.Directory);
                    continue;
                }
                if (plan.Protection is not { } policy || !Path.IsPathFullyQualified(policy.DeployRoot)) continue;
                string expected = Path.Combine(policy.DeployRoot, LauncherPaths.RepoSegment(entry.Repo),
                    LauncherPaths.SafeSegment(entry.Version), LauncherPaths.SafeSegment(entry.BuildId));
                expected = Path.GetFullPath(expected);
                if (LauncherPaths.IsInside(policy.DeployRoot, expected)
                    && Same(Path.TrimEndingDirectorySeparator(Path.GetFullPath(entry.Directory)), expected))
                    owned.Add(expected);
            }
            if (plan.Protection is not null && plan.InstallFolders.Any(folder => !owned.Contains(Path.TrimEndingDirectorySeparator(folder))))
                return "无法确认安装目录归属。外部导入或已迁移的目录仅可移出列表。";

            foreach (string path in plan.Folders)
            {
                string refusal = SafetyRefusal(path, LauncherPaths.DataDir, string.Empty);
                if (refusal.Length != 0) return refusal;
                if (protectedPaths.Any(protectedPath => Overlaps(path, protectedPath)))
                    return $"与其它仓库、外部导入目录或受保护数据重叠，已阻止删除：{path}";
                var identity = DirectoryIdentity(path);
                if (plan.Identities is { } confirmed
                    && (!confirmed.TryGetValue(path, out var prior) || identity != prior))
                    return $"确认后目录已变化，已阻止删除：{path}";
                identities[path] = identity;
            }
            return null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return $"无法确认目录归属，已阻止删除：{error.Message}";
        }
    }

    // Compare volume + file ID, not just the path. A directory can be replaced
    // between displaying the confirmation dialog and executing its plan.
    private static RemovalDirectoryId? DirectoryIdentity(string path)
    {
        if (!OperatingSystem.IsWindows())
            return Directory.Exists(path) ? new(0, (ulong)Directory.GetCreationTimeUtc(path).Ticks, 0) : null;
        const uint openExisting = 3, backupSemantics = 0x02000000, openReparsePoint = 0x00200000;
        const int fileIdInfo = 18;
        using var handle = CreateFileW(path, 0, FileShare.ReadWrite | FileShare.Delete, IntPtr.Zero,
            openExisting, backupSemantics | openReparsePoint, IntPtr.Zero);
        if (handle.IsInvalid && Marshal.GetLastWin32Error() is 2 or 3) return null;
        if (handle.IsInvalid || !GetFileInformationByHandleEx(handle, fileIdInfo, out var id, 24))
            throw new IOException($"无法读取目录标识：{path}");
        return id;
    }

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share, IntPtr security,
        uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int infoClass,
        out RemovalDirectoryId id, uint size);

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

        if (LauncherPaths.HasReparsePoint(root, full))
            return "目录路径包含链接或连接点";
        if (Overlaps(full, LauncherPaths.SaveBackupDir) || Overlaps(full, AppContext.BaseDirectory))
            return "与存档备份或启动器安装目录重叠";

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
            if (LauncherPaths.IsInside(dataDir, full))
            {
                // Default layouts: <data>/<title>/saves and <data>/data/<title>/saves.
                var parts = Path.GetRelativePath(data, full).Split(Separators, StringSplitOptions.RemoveEmptyEntries);
                int title = parts.Length > 0 && Same(parts[0], "data") ? 1 : 0;
                if (parts.Length > title && parts[title].Length is >= 6 and <= 16 && parts[title].All(Uri.IsHexDigit)
                    && (parts.Length == title + 1 || Same(parts[title + 1], "saves")))
                    return "与游戏存档目录重叠";
            }
        }

        if (DownloadPackageCache.Overlaps(full))
            return "与下载缓存目录重叠";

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
        using var cacheBatch = DownloadPackageCache.BeginBatch();
        if (Validate(plan, out var initial) is { } refusal)
        {
            LauncherLog.Write("repository", $"卸载 {plan.Repo} 失败：{refusal}");
            return new RepositoryRemovalOutcome(false, refusal, [], plan.Folders);
        }
        if (plan.Identities is null) plan = plan with { Identities = initial };
        var deleted = new List<string>();
        var leftover = new List<string>();
        if (progress is null)
        {
            foreach (string folder in plan.Folders)
            {
                if (DownloadPackageCache.Overlaps(folder)) { leftover.Add(folder); continue; }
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
                if (DownloadPackageCache.Overlaps(folder)) { leftover.Add(folder); continue; }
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
            // Scanning may take long enough for another process to replace a directory.
            if (Validate(plan, out _) is { } changed)
                return new RepositoryRemovalOutcome(false, changed, [], plan.Folders);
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

            if (!Path.IsPathFullyQualified(raw))
            {
                refused.Add(new RefusedFolder(raw, "不是绝对路径"));
                continue;
            }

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
