using System.Globalization;
using System.IO;

namespace LauncherVI.Engine;

/// <summary>一份旧布局（按版本分）的缓存目录：<c>&lt;数据目录&gt;\ports\&lt;端口&gt;\&lt;版本&gt;\home\cache</c>。</summary>
internal sealed record VersionCacheDir(string PortName, string Version, string CacheDir, long Bytes)
{
    internal string SizeText => LauncherPaths.FormatBytes(Bytes);
}

/// <summary>保留下来的那一份，附一句"凭什么留"。</summary>
internal sealed record KeptVersionCache(string PortName, string Version, string CacheDir, string Reason);

/// <summary>
/// 清理计划：可删的、要留的、可省多少字节。<see cref="Scan"/> 只读不算删，
/// 删之前要把这份清单原样摆给用户看。
/// </summary>
internal sealed record CacheCleanupPlan(
    string PortsRoot,
    IReadOnlyList<VersionCacheDir> Removable,
    IReadOnlyList<KeptVersionCache> Kept,
    long RemovableBytes)
{
    internal int Count => Removable.Count;
    internal bool HasWork => Removable.Count > 0;
    internal string RemovableSizeText => LauncherPaths.FormatBytes(RemovableBytes);

    internal static CacheCleanupPlan Empty(string portsRoot) => new(portsRoot ?? string.Empty, [], [], 0);

    internal bool IsKept(string portName, string version) => Kept.Any(entry =>
        string.Equals(entry.PortName, portName, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(entry.Version, version, StringComparison.OrdinalIgnoreCase));
}

/// <summary>清理结果：删了几份、失败几份、真省了多少字节。</summary>
internal sealed record CacheCleanupOutcome(
    int Deleted,
    int Failed,
    long FreedBytes,
    IReadOnlyList<string> DeletedPaths,
    IReadOnlyList<string> FailedPaths)
{
    internal string FreedSizeText => LauncherPaths.FormatBytes(FreedBytes);
}

/// <summary>
/// 旧布局按版本分的着色器缓存（P1-3 之前是 <c>…\&lt;版本&gt;\home\cache</c>）
/// 的识别与清理。
///
/// <para>
/// 为什么现在能删了：缓存改成按端口共用以后（<c>…\&lt;端口&gt;\home\cache</c>），旧版本目录里的
/// 那一份再也不会被任何版本读到，只剩占地方。但删除仍然是**显式动作**：扫描只出清单，
/// 启动时只在日志里报一句「发现可清理的 N 份 / X」，绝不自动删。
/// </para>
/// <para>
/// 判定与保护都写死在这里，别在各处再抄一遍：
/// <list type="bullet">
/// <item>只认 <c>&lt;portsRoot&gt;\&lt;端口&gt;\&lt;版本&gt;\home\cache</c> 这个四级形状；
///       新布局（没有版本那一段）、别处的目录一律不算。</item>
/// <item>保留：<c>InstalledPort</c> / <c>launcher-builds.json</c> 里登记过的版本，以及该端口下
///       版本名最新的一份（用户最可能正在用它）。</item>
/// <item>只删 <c>home\cache</c> 这一棵：端口本体、<c>home</c> 下的其它东西、配置、存档一律不碰。</item>
/// <item>删之前逐条重新校验（还是那个形状、仍然不在保留名单里、不是指向别处的链接），
///       任何一条不成立就跳过并 warn。</item>
/// </list>
/// </para>
/// </summary>
internal static class LauncherDataCleanup
{
    /// <summary>版本目录下那一层固定叫 <c>home</c>，缓存再下一层叫 <c>cache</c>。</summary>
    internal const string HomeFolder = "home";
    internal const string CacheFolder = "cache";

    private static readonly StringComparer PathComparer = StringComparer.OrdinalIgnoreCase;
    private static int _startupHintClaimed;

    /// <summary>
    /// 判断一个路径是不是「旧布局的按版本缓存」：必须是 <c>&lt;portsRoot&gt;\&lt;端口&gt;\&lt;版本&gt;\home\cache</c>，
    /// 一级不多一级不少。形状不对就交回 false，调用方据此拒绝删除。
    /// </summary>
    internal static bool TryParseVersionCachePath(string? portsRoot, string? candidate,
        out string portName, out string version)
    {
        portName = string.Empty;
        version = string.Empty;
        if (string.IsNullOrWhiteSpace(portsRoot) || string.IsNullOrWhiteSpace(candidate))
            return false;

        string root;
        string full;
        try
        {
            root = Path.GetFullPath(portsRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            full = Path.GetFullPath(candidate).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }

        if (root.Length == 0 || !LauncherPaths.IsInside(root, full) || PathComparer.Equals(root, full))
            return false;

        string[] parts;
        try
        {
            parts = Path.GetRelativePath(root, full).Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                StringSplitOptions.None);
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException)
        {
            return false;
        }

        if (parts.Length != 4)
            return false;
        if (!PathComparer.Equals(parts[2], HomeFolder) || !PathComparer.Equals(parts[3], CacheFolder))
            return false;
        if (IsUnsafeSegment(parts[0]) || IsUnsafeSegment(parts[1]))
            return false;

        portName = parts[0];
        version = parts[1];
        return true;
    }

    private static bool IsUnsafeSegment(string segment) =>
        segment.Length == 0 || segment is "." or ".." || segment.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0;

    /// <summary>
    /// 扫一遍端口目录，给出"可删 / 保留"的清单（只读，不删任何东西）。
    /// <paramref name="keepVersions"/>：端口目录名 → 必须保留的版本集合（登记过的版本）。
    /// 无论传什么，最新版本名那一份都会被保留。
    /// </summary>
    internal static CacheCleanupPlan Scan(string? portsRoot,
        IReadOnlyDictionary<string, IReadOnlyCollection<string>>? keepVersions)
    {
        string root;
        try
        {
            root = string.IsNullOrWhiteSpace(portsRoot)
                ? string.Empty
                : Path.GetFullPath(portsRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return CacheCleanupPlan.Empty(portsRoot ?? string.Empty);
        }

        if (root.Length == 0 || !Directory.Exists(root))
            return CacheCleanupPlan.Empty(root);

        var removable = new List<VersionCacheDir>();
        var kept = new List<KeptVersionCache>();

        foreach (string portDir in SafeDirectories(root))
        {
            string portName = Path.GetFileName(portDir);
            if (IsUnsafeSegment(portName))
                continue;

            // 先把这个端口下"真的有 home\cache"的版本目录挑出来，再看哪个版本名最新。
            // 不能拿端口下随便一个文件夹当"版本"：<端口>\home、<端口>\payload 这类目录会让
            // "最新版本"算错，进而让某一份该留的缓存变成可删。
            var candidates = new List<(string Version, string CacheDir)>();
            foreach (string versionDir in SafeDirectories(portDir))
            {
                string version = Path.GetFileName(versionDir);
                if (IsUnsafeSegment(version))
                    continue;
                string candidate = Path.Combine(versionDir, HomeFolder, CacheFolder);
                if (!Directory.Exists(candidate))
                    continue;
                if (!TryParseVersionCachePath(root, candidate, out string parsedPort, out string parsedVersion))
                    continue;
                if (!PathComparer.Equals(parsedPort, portName) || !PathComparer.Equals(parsedVersion, version))
                    continue;
                candidates.Add((version, candidate));
            }

            if (candidates.Count == 0)
                continue;

            string newest = candidates
                .Select(entry => entry.Version)
                .OrderByDescending(name => name, PathComparer)
                .First();

            var registered = new HashSet<string>(PathComparer);
            if (keepVersions is not null && keepVersions.TryGetValue(portName, out var versions) && versions is not null)
                registered.UnionWith(versions.Where(value => !string.IsNullOrWhiteSpace(value)));

            foreach (var (version, cacheDir) in candidates)
            {
                if (registered.Contains(version) || PathComparer.Equals(version, newest))
                {
                    kept.Add(new KeptVersionCache(portName, version, cacheDir,
                        KeepReason(version, newest, registered)));
                    continue;
                }

                if (LauncherPaths.HasReparsePoint(root, cacheDir))
                {
                    kept.Add(new KeptVersionCache(portName, version, cacheDir, "指向别处的链接，不碰"));
                    continue;
                }

                removable.Add(new VersionCacheDir(portName, version, cacheDir, LauncherPaths.DirSize(cacheDir)));
            }
        }

        return new CacheCleanupPlan(root, removable, kept, removable.Sum(item => item.Bytes));
    }

    private static string KeepReason(string version, string newest, IReadOnlyCollection<string> registered)
    {
        bool isRegistered = registered.Contains(version);
        bool isNewest = PathComparer.Equals(version, newest);
        return (isRegistered, isNewest) switch
        {
            (true, true) => "当前登记版本 + 最新版本",
            (true, false) => "登记过的版本（launcher-builds.json / Installed）",
            (false, true) => "最新版本",
            _ => "保留",
        };
    }

    /// <summary>
    /// 按计划真删。每一条都**重新校验**一次形状与保留名单：计划可能是几十秒前算的，
    /// 期间用户可能又切了版本；不成立就跳过并 warn，不抛。
    /// </summary>
    internal static CacheCleanupOutcome Run(CacheCleanupPlan? plan)
    {
        if (plan is null)
            return new CacheCleanupOutcome(0, 0, 0, [], []);

        var deleted = new List<string>();
        var failed = new List<string>();
        long freed = 0;

        foreach (var item in plan.Removable)
        {
            if (!IsSafeToDelete(plan, item.CacheDir, item.PortName, item.Version, out string reason))
            {
                failed.Add(item.CacheDir);
                LauncherLog.Write("cleanup", $"跳过 {item.CacheDir}：{reason}");
                continue;
            }

            if (DownloadPackageCache.Overlaps(item.CacheDir))
            {
                failed.Add(item.CacheDir);
                continue;
            }
            long bytes = LauncherPaths.DirSize(item.CacheDir);
            try
            {
                var info = new DirectoryInfo(item.CacheDir);
                if (info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    throw new IOException("目标是指向别处的链接");
                // 只删 home\cache 这一棵：端口本体、home 下的其它内容、配置与存档都不在这条路径上。
                Directory.Delete(item.CacheDir, recursive: true);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException
                                              or System.Security.SecurityException or ArgumentException)
            {
                failed.Add(item.CacheDir);
                LauncherLog.Write("cleanup", $"删除失败 {item.CacheDir}：{error.Message}");
                continue;
            }

            freed += bytes;
            deleted.Add(item.CacheDir);
            LauncherLog.Write("cleanup",
                $"已删除旧版缓存 {item.CacheDir}（端口 {item.PortName} · 版本 {item.Version} · "
                + $"{LauncherPaths.FormatBytes(bytes)}）");
        }

        foreach (var entry in plan.Kept)
            LauncherLog.Write("cleanup", $"保留 {entry.CacheDir}（{entry.Reason}）");

        LauncherLog.Write("cleanup",
            $"旧版缓存清理：删除 {deleted.Count} 份（{LauncherPaths.FormatBytes(freed)}），"
            + $"保留 {plan.Kept.Count} 份，失败 {failed.Count} 份");

        return new CacheCleanupOutcome(deleted.Count, failed.Count, freed, deleted, failed);
    }

    /// <summary>一个路径现在还能不能删：形状、保留名单、是否链接、是否还是目录。</summary>
    internal static bool IsSafeToDelete(CacheCleanupPlan? plan, string? cacheDir, string portName, string version,
        out string reason)
    {
        reason = string.Empty;
        if (plan is null)
        {
            reason = "没有清理计划";
            return false;
        }
        if (!TryParseVersionCachePath(plan.PortsRoot, cacheDir, out string parsedPort, out string parsedVersion))
        {
            reason = "路径不是 <ports>\\<端口>\\<版本>\\home\\cache 这个形状";
            return false;
        }
        if (!PathComparer.Equals(parsedPort, portName) || !PathComparer.Equals(parsedVersion, version))
        {
            reason = "路径与计划里登记的不一致";
            return false;
        }
        if (plan.IsKept(parsedPort, parsedVersion))
        {
            reason = "这个版本要保留";
            return false;
        }
        if (plan.Removable.All(item => !PathComparer.Equals(item.CacheDir, cacheDir)))
        {
            reason = "不在本次计划的删除清单里";
            return false;
        }
        if (!Directory.Exists(cacheDir))
        {
            reason = "目录已经不存在";
            return false;
        }
        if (LauncherPaths.HasReparsePoint(plan.PortsRoot, cacheDir))
        {
            reason = "路径上有指向别处的链接";
            return false;
        }
        return true;
    }

    /// <summary>一行话说明这份计划（界面与日志共用）。</summary>
    internal static string Describe(CacheCleanupPlan? plan)
    {
        if (plan is null || !plan.HasWork)
            return "没有发现可清理的旧版缓存";
        return string.Create(CultureInfo.InvariantCulture,
            $"发现可清理的旧版缓存 {plan.Count} 份，可释放 {plan.RemovableSizeText}（保留 {plan.Kept.Count} 份）");
    }

    /// <summary>启动时写进日志的那一条：只报告，不删。</summary>
    internal static void LogHint(CacheCleanupPlan? plan)
    {
        if (plan is null || !plan.HasWork)
        {
            LauncherLog.Write("cleanup", "旧版缓存：没有发现可清理的按版本目录");
            return;
        }

        LauncherLog.Write("cleanup",
            $"发现可清理的旧版缓存 {plan.Count} 份 / {plan.RemovableSizeText}（{plan.PortsRoot}）；"
            + "不会自动删除，入口：设置 → 通用 → 旧版缓存 →「清理旧版缓存」");
        foreach (var item in plan.Removable.Take(8))
            LauncherLog.Write("cleanup", $"  可清理：{item.CacheDir}（{item.SizeText}）");
        if (plan.Count > 8)
            LauncherLog.Write("cleanup", $"  …… 另外还有 {plan.Count - 8} 份");
        foreach (var entry in plan.Kept)
            LauncherLog.Write("cleanup", $"  保留：{entry.CacheDir}（{entry.Reason}）");
    }

    /// <summary>
    /// 启动提示每个进程只报一次：设置页刷新、重复 Load 都不该把同一句话再写一遍。
    /// </summary>
    internal static bool ClaimStartupHint() => Interlocked.Exchange(ref _startupHintClaimed, 1) == 0;

    private static IEnumerable<string> SafeDirectories(string directory)
    {
        string[] children;
        try
        {
            children = Directory.GetDirectories(directory);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException
                                          or ArgumentException or NotSupportedException or PathTooLongException)
        {
            yield break;
        }

        foreach (string child in children)
        {
            bool isLink;
            try
            {
                isLink = new DirectoryInfo(child).Attributes.HasFlag(FileAttributes.ReparsePoint);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                continue;
            }
            if (!isLink)
                yield return child;
        }
    }
}
