using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;

namespace LauncherVI.Engine;

/// <summary>预编译进度的一段：Percent 来自控制台回执，Current / Total 是那条回执里的计数。</summary>
internal readonly record struct PrecompileProgress(double Percent, int Current, int Total, string Note, int Shaders = 0,
    int Pipelines = 0, int PipelineTotal = 0, int? MinutesLeft = null);

/// <summary>
/// Precompile engine (shader / pipeline warm-up) with a cache folder the launch
/// step reuses. Ports without a precompile step report that instead of failing.
/// </summary>
internal static class LauncherPrecompile
{
    private static readonly Regex Placeholder = new(@"\{([a-zA-Z0-9_]+)\}", RegexOptions.Compiled);
    private static readonly Regex SinglePlaceholder = new(@"^\{[a-zA-Z0-9_]+\}$", RegexOptions.Compiled);
    private static readonly Regex FlagPrefix = new(@"^--?[a-zA-Z]", RegexOptions.Compiled);
    /// <summary>端口的"我一条管线都不认识"回执：<c>0 pipelines known, 0 to warm, …</c>。</summary>
    private static readonly Regex ZeroKnownPipelines = new(@"^\s*0\s+pipelines\s+known\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly HashSet<string> SingleValueFlags = new(StringComparer.Ordinal)
    {
        "--jobs", "--threads", "--console", "--mode",
    };

    /// <summary>
    /// 端口把"我知道哪些管线"记在 &lt;缓存根&gt;\pipelines\known-pipelines.bin 里，
    /// <c>N pipelines known</c> 里的 N 就是从这个文件读出来的。
    /// 索引和翻译产物必须在同一个缓存根里：指到一个新目录时端口读不到索引，就报
    /// <c>0 pipelines known</c> —— 那不是"没东西可热"，是"账本不在这个目录"。
    /// </summary>
    private const string PipelineIndexFile = "known-pipelines.bin";

    /// <summary>用户在设置里显式指定了「着色器位置」吗？没指定时缓存目录归启动器自己管。</summary>
    internal static bool HasUserCacheDir(LauncherSettings settings) => !string.IsNullOrWhiteSpace(settings.ShaderRoot);

    internal static string InstalledVersionOf(LauncherSettings settings, string repo) =>
        repo.Length > 0 && settings.Installed.TryGetValue(repo, out InstalledPort? port) ? port.Version : string.Empty;

    /// <summary>
    /// 我们自己的缓存根：<c>&lt;数据目录&gt;\ports\&lt;端口&gt;\home\cache</c>。
    /// <para>
    /// 刻意不去用端口的全局默认目录（<c>%LOCALAPPDATA%\darner\cache</c>）：那份是"这台机器上所有
    /// 启动器共用的一份缓存"，别的启动器在里面留没留索引、什么时候清掉，都不该左右我们的预热结果，
    /// 我们往里写东西也不该污染它。索引、翻译产物、端口的台账全部收在这一个目录里，
    /// 索引与产物天然同处，换谁都拆不开。
    /// </para>
    /// <para>
    /// 版本隔离打开时使用 <c>…\&lt;版本&gt;\home\cache</c>，关闭时使用共享缓存根。
    /// </para>
    /// <para>
    /// 旧布局的目录不会被自动搬走、也不会被自动删：只在日志里说明"从 A 变成 B"，去留交给用户。
    /// 要清的时候有入口：设置 → 通用 → 旧版缓存（<see cref="OldCacheCleanupPlan"/>），
    /// 那是用户显式点的，且只删 <c>&lt;版本&gt;\home\cache</c> 这一棵，登记版本与最新版本一律保留。
    /// </para>
    /// <para>
    /// <c>perPort</c> 是旧配置值，现作为“版本隔离”开关的开启状态保留，以兼容已有设置文件。
    /// </para>
    /// </summary>
    internal static string PrivateCacheDir(string repo) => Path.Combine(PortDataRoot(repo), "home", "cache");

    /// <summary>端口在数据目录里的文件夹名（带端口 slug）。目录扫描与路径拼装共用这一处。</summary>
    internal static string PortFolder(string? repo)
    {
        string cleaned = (repo ?? string.Empty).Trim();
        return LauncherPaths.Slugify(cleaned.Length > 0 ? cleaned.Replace('/', '-').Replace('\\', '-') : "port");
    }

    /// <summary>端口的私有数据根：<c>&lt;数据目录&gt;\ports\&lt;端口&gt;</c>（同一端口的各版本共用）。</summary>
    private static string PortDataRoot(string repo) =>
        Path.Combine(LauncherPaths.DataDir, "ports", PortFolder(repo));

    /// <summary>按版本隔离时的指定版本私有缓存根（<c>…\ports\&lt;端口&gt;\&lt;版本&gt;\home\cache</c>）。</summary>
    internal static string VersionScopedCacheDir(string repo, string version)
    {
        if (string.IsNullOrWhiteSpace(repo) || string.IsNullOrWhiteSpace(version))
            return string.Empty;
        return Path.Combine(PortDataRoot(repo), LauncherPaths.RepoSegment(version), "home", "cache");
    }

    /// <summary>旧布局里"当前安装版本"的缓存根（<c>…\&lt;版本&gt;\home\cache</c>）；没装过就是空串。</summary>
    internal static string VersionScopedCacheDir(LauncherSettings settings, string repo) =>
        VersionScopedCacheDir(repo, InstalledVersionOf(settings, repo));

    /// <summary>版本隔离（<c>perPort</c>）模式下指定版本的专属着色器缓存目录；共享模式下返回空串。</summary>
    internal static string VersionIsolatedCacheDir(LauncherSettings settings, string repo, string version)
    {
        if (settings.Precompile.CacheMode != "perPort"
            || string.IsNullOrWhiteSpace(repo)
            || string.IsNullOrWhiteSpace(version))
            return string.Empty;

        if (!HasUserCacheDir(settings))
            return VersionScopedCacheDir(repo, version);

        string repoSegment = LauncherPaths.RepoSegment(repo);
        string versionSegment = LauncherPaths.RepoSegment(version);
        return Path.Combine(settings.ShaderRoot, "per-version", repoSegment, versionSegment);
    }

    /// <summary>
    /// 旧布局：按版本分的缓存根（<c>&lt;数据目录&gt;\ports\&lt;端口&gt;\&lt;版本&gt;\home\cache</c>
    /// 以及 <c>&lt;着色器位置&gt;\per-version\&lt;仓库&gt;\&lt;版本&gt;</c>）。
    /// 只用来解释"缓存目录从哪变到了哪"，<b>绝不删</b> —— 用户可能还要手动把里面的产物搬过来。
    /// </summary>
    internal static IEnumerable<string> VersionScopedCacheDirs(LauncherSettings settings, string repo)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (HasUserCacheDir(settings) && !string.IsNullOrWhiteSpace(repo))
        {
            string installedIso = SafeFullPath(VersionIsolatedCacheDir(settings, repo, InstalledVersionOf(settings, repo)));
            if (installedIso.Length > 0 && Directory.Exists(installedIso) && seen.Add(installedIso))
                yield return installedIso;

            string perVerRepo = Path.Combine(settings.ShaderRoot, "per-version", LauncherPaths.RepoSegment(repo));
            List<string> customVersions = [];
            try
            {
                if (Directory.Exists(perVerRepo))
                    customVersions = Directory.EnumerateDirectories(perVerRepo).OrderByDescending(p => p, StringComparer.OrdinalIgnoreCase).ToList();
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }

            foreach (string dir in customVersions)
            {
                string full = SafeFullPath(dir);
                if (full.Length > 0 && seen.Add(full))
                    yield return full;
            }
        }

        string root = PortDataRoot(repo);
        List<string> children;
        try
        {
            if (!Directory.Exists(root))
                yield break;
            children = Directory.EnumerateDirectories(root).ToList();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            yield break;
        }

        // 当前安装版本那一个优先：升级之后它才是"上一版的缓存"。
        string installed = SafeFullPath(VersionScopedCacheDir(settings, repo));
        if (installed.Length > 0 && Directory.Exists(installed) && seen.Add(installed))
            yield return installed;

        foreach (string child in children.OrderByDescending(path => path, StringComparer.OrdinalIgnoreCase))
        {
            string candidate = Path.Combine(child, "home", "cache");
            if (!Directory.Exists(candidate))
                continue;
            string full = SafeFullPath(candidate);
            if (full.Length > 0 && seen.Add(full))
                yield return candidate;
        }
    }

    /// <summary>所有端口共享的默认缓存根（仅在未选中具体仓库时兜底）。</summary>
    private static string SharedCacheDir => Path.Combine(LauncherPaths.DataDir, "shader-cache");

    /// <summary>缓存根：默认按仓库隔离、同仓库跨版本共用；开启版本隔离（<c>perPort</c>）时再按版本号细分。</summary>
    internal static string ResolveCacheDir(LauncherSettings settings) =>
        ResolveCacheDir(settings, settings.Ui.SelectedRepo);

    internal static string ResolveCacheDir(LauncherSettings settings, string repo)
    {
        if (settings.Precompile.CacheMode != "perPort")
        {
            if (!string.IsNullOrWhiteSpace(repo))
            {
                if (!HasUserCacheDir(settings))
                    return PrivateCacheDir(repo);
                return Path.Combine(settings.ShaderRoot, LauncherPaths.RepoSegment(repo));
            }
            return HasUserCacheDir(settings) ? settings.ShaderRoot : SharedCacheDir;
        }

        string version = InstalledVersionOf(settings, repo);
        if (!HasUserCacheDir(settings))
            return version.Length > 0 ? VersionScopedCacheDir(settings, repo) : PrivateCacheDir(repo);

        string repoSegment = LauncherPaths.RepoSegment(repo.Length > 0 ? repo : "port");
        string versionSegment = LauncherPaths.RepoSegment(version.Length > 0 ? version : "unknown");
        return Path.Combine(settings.ShaderRoot, "per-version", repoSegment, versionSegment);
    }

    internal static string PortCacheDir(LauncherSettings settings, string repo)
        => ResolveCacheDir(settings, repo);

    /// <summary>收集启动器管理的全部着色器缓存根目录（供超限自动清理旧着色器使用，已去重且仅返回存在的目录）。</summary>
    internal static IReadOnlyList<string> ManagedShaderCacheRoots(LauncherSettings settings)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var roots = new List<string>();

        void AddIfExists(string? dir)
        {
            string full = SafeFullPath(dir ?? string.Empty).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (full.Length > 0 && Directory.Exists(full) && seen.Add(full))
                roots.Add(full);
        }

        AddIfExists(SharedCacheDir);

        string defaultPortsDir = LauncherPaths.DefaultPortsDir;
        if (Directory.Exists(defaultPortsDir))
        {
            try
            {
                foreach (string portDir in Directory.EnumerateDirectories(defaultPortsDir))
                {
                    AddIfExists(Path.Combine(portDir, "home", "cache"));
                    try
                    {
                        foreach (string child in Directory.EnumerateDirectories(portDir))
                        {
                            string name = Path.GetFileName(child);
                            if (string.Equals(name, "home", StringComparison.OrdinalIgnoreCase))
                                continue;
                            AddIfExists(Path.Combine(child, "home", "cache"));
                        }
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }

        if (HasUserCacheDir(settings) && Directory.Exists(settings.ShaderRoot))
        {
            AddIfExists(settings.ShaderRoot);
            try
            {
                foreach (string sub in Directory.EnumerateDirectories(settings.ShaderRoot))
                {
                    string name = Path.GetFileName(sub);
                    if (string.Equals(name, "per-version", StringComparison.OrdinalIgnoreCase))
                    {
                        try
                        {
                            foreach (string repoDir in Directory.EnumerateDirectories(sub))
                            {
                                try
                                {
                                    foreach (string verDir in Directory.EnumerateDirectories(repoDir))
                                        AddIfExists(verDir);
                                }
                                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                            }
                        }
                        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                    }
                    else if (!string.Equals(name, "shaders", StringComparison.OrdinalIgnoreCase)
                             && !string.Equals(name, "pipelines", StringComparison.OrdinalIgnoreCase)
                             && !LauncherShaderCleanup.IsBlobDirectoryName(name))
                    {
                        AddIfExists(sub);
                    }
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }

        foreach (string repo in settings.Installed.Keys)
        {
            if (!string.IsNullOrWhiteSpace(repo) && repo != LauncherLocalRepository.Id)
                AddIfExists(PortCacheDir(settings, repo));
        }
        if (!string.IsNullOrWhiteSpace(settings.Ui.SelectedRepo) && settings.Ui.SelectedRepo != LauncherLocalRepository.Id)
            AddIfExists(PortCacheDir(settings, settings.Ui.SelectedRepo));

        return roots;
    }

    /// <summary>当设置中启用了“缓存过大时自动清理旧着色器”且总占用超过上限时，按最久未修改优先清理旧着色器。</summary>
    /// <param name="shouldStop">清理途中复查：返回 true 立刻停手（例如玩家这时点了启动）。</param>
    internal static LauncherShaderCleanup.PruneResult PruneOldShadersIfOverLimit(
        LauncherSettings settings, Func<bool>? shouldStop = null, params string[] protectedPaths)
    {
        if (!settings.Precompile.AutoPruneCache)
            return default;
        int limitGb = Math.Clamp(settings.Precompile.AutoPruneMaxGb <= 0 ? 10 : settings.Precompile.AutoPruneMaxGb, 1, 200);
        long maxBytes = limitGb * 1024L * 1024L * 1024L;
        return LauncherShaderCleanup.PruneOldest(ManagedShaderCacheRoots(settings), maxBytes, protectedPaths, shouldStop);
    }

    // ---------------------------------------------------------------- 旧版缓存清理（P1-3 之前按版本分的目录）

    /// <summary>
    /// 清理计划用的"必须保留"版本表：端口文件夹名 → 版本集合。
    /// 来源两处：<c>launcher-builds.json</c>（下载/安装登记）与 <c>settings.json</c> 的
    /// <c>Installed</c>（当前部署的版本）。两处都要认，否则只登记了其中一处的版本会被误删。
    /// </summary>
    internal static Dictionary<string, IReadOnlyCollection<string>> OldCacheKeepVersions(LauncherSettings settings)
    {
        var keeps = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);

        void Keep(string? repo, string? version)
        {
            if (string.IsNullOrWhiteSpace(repo) || string.IsNullOrWhiteSpace(version))
                return;
            string key = PortFolder(repo);
            if (!keeps.TryGetValue(key, out HashSet<string>? set))
                keeps[key] = set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            set.Add(version.Trim());
        }

        foreach (var (repo, port) in settings.Installed)
            Keep(repo, port?.Version);
        foreach (var build in LauncherInstalledBuilds.Load())
            Keep(build.Repo, build.Version);

        return keeps.ToDictionary(entry => entry.Key,
            entry => (IReadOnlyCollection<string>)entry.Value, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>旧布局按版本分的缓存清理计划（只读：枚举 + 量大小，不删任何东西）。</summary>
    internal static CacheCleanupPlan OldCacheCleanupPlan(LauncherSettings settings) =>
        LauncherDataCleanup.Scan(LauncherPaths.DefaultPortsDir, OldCacheKeepVersions(settings));

    /// <summary>按计划真删（用户点「清理旧版缓存」之后）；逐条写日志，失败只 warn。</summary>
    internal static CacheCleanupOutcome CleanOldCache(LauncherSettings settings) =>
        LauncherDataCleanup.Run(OldCacheCleanupPlan(settings));

    /// <summary>
    /// 启动时在日志里报一句「发现可清理的旧缓存 N 份 / X」——**只报不删**。
    /// 量目录大小是真 IO，放到后台线程，不挡启动。
    /// </summary>
    internal static void LogOldCacheHint(LauncherSettings settings)
    {
        if (!LauncherDataCleanup.ClaimStartupHint())
            return;
        _ = Task.Run(() =>
        {
            try
            {
                LauncherDataCleanup.LogHint(OldCacheCleanupPlan(settings));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // 目录读不了就少一句提示，绝不影响启动。
            }
        });
    }

    // ---------------------------------------------------------------- 缓存目录预检

    /// <summary>缓存预检失败发生在哪一步：建目录，还是往目录里写文件。</summary>
    internal enum CacheProbeStep
    {
        None = 0,
        Create = 1,
        Write = 2,
    }

    /// <summary>
    /// 缓存放得下吗：<paramref name="Dir"/> 是完整路径（报错要原样给用户），
    /// <paramref name="Step"/> 说清失败在创建还是写入，<paramref name="Error"/> 是原始异常文本。
    /// </summary>
    internal readonly record struct CacheProbeResult(bool Ok, string Dir, CacheProbeStep Step, string Error)
    {
        internal static CacheProbeResult Success(string dir) => new(true, dir, CacheProbeStep.None, string.Empty);
    }

    /// <summary>
    /// 启动前把缓存目录建出来、再真的写一个文件进去（写完删掉）。
    /// <para>
    /// 为什么必须先试写：端口要到自己的启动链路里才创建这个目录，写不了的时候报的是
    /// <c>Access to the path '…\home\cache' is denied.</c> —— 既看不出是哪个目录（路径太长被日志截断），
    /// 也看不出是创建失败还是写入失败，用户只能猜（issue #39 / #43）。
    /// </para>
    /// <para>失败只回报，不抛：要不要拦住启动由调用方决定。</para>
    /// </summary>
    internal static CacheProbeResult EnsureCacheWritable(string cacheDir)
    {
        string full = SafeFullPath(cacheDir);
        if (full.Length == 0)
            return new CacheProbeResult(false, cacheDir, CacheProbeStep.Create, "缓存路径无效（无法规范化）");

        try
        {
            Directory.CreateDirectory(full);
        }
        catch (Exception error) when (IsCacheProbeFailure(error))
        {
            return new CacheProbeResult(false, full, CacheProbeStep.Create, error.Message);
        }

        if (!Directory.Exists(full))
            return new CacheProbeResult(false, full, CacheProbeStep.Create, "创建后目录仍不存在");

        string probe = Path.Combine(full, $".launchervi-write-probe-{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                byte[] payload = System.Text.Encoding.UTF8.GetBytes("launcher vi cache probe");
                stream.Write(payload, 0, payload.Length);
                stream.Flush(true);
            }
        }
        catch (Exception error) when (IsCacheProbeFailure(error))
        {
            return new CacheProbeResult(false, full, CacheProbeStep.Write, error.Message);
        }
        finally
        {
            try
            {
                if (File.Exists(probe))
                    File.Delete(probe);
            }
            catch (Exception error) when (IsCacheProbeFailure(error))
            {
                // 试写文件删不掉只是留一个 0 字节垃圾，不影响结论。
            }
        }

        return CacheProbeResult.Success(full);
    }

    private static bool IsCacheProbeFailure(Exception error) =>
        error is IOException or UnauthorizedAccessException or System.Security.SecurityException
            or NotSupportedException or ArgumentException;

    /// <summary>端口索引文件的完整路径；没有缓存根时返回空串。</summary>
    internal static string PipelineIndexPath(string cacheDir) =>
        cacheDir.Length == 0 ? string.Empty : Path.Combine(cacheDir, "pipelines", PipelineIndexFile);

    /// <summary>索引文件的字节数；-1 表示不存在（端口读不到它就会报 0 pipelines known）。</summary>
    internal static long PipelineIndexBytes(string cacheDir, bool isLarp = false)
    {
        if (isLarp)
        {
            var stamp = LauncherPipelineWarmup.IndexStamp.Read(cacheDir, isLarp: true);
            return stamp.Exists ? stamp.Size : -1;
        }
        string path = PipelineIndexPath(cacheDir);
        if (path.Length == 0)
            return -1;
        try
        {
            var file = new FileInfo(path);
            return file.Exists ? file.Length : -1;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
                                          or NotSupportedException or PathTooLongException)
        {
            return -1;
        }
    }

    /// <summary>一行话说明"这次缓存里有没有索引"，现场看日志就能判断有没有又分流了。</summary>
    internal static string DescribePipelineIndex(string cacheDir, bool isLarp = false)
    {
        long bytes = PipelineIndexBytes(cacheDir, isLarp);
        if (isLarp)
        {
            return bytes >= 0
                ? $"管线清单（{LauncherPipelineWarmup.LarpDrawnPipelinesFile} / {LauncherPipelineWarmup.LarpCreatedPipelinesFile}）{bytes.ToString("N0", CultureInfo.InvariantCulture)} 字节"
                : $"尚无 {LauncherPipelineWarmup.LarpDrawnPipelinesFile} / {LauncherPipelineWarmup.LarpCreatedPipelinesFile}，首次游玩或预置种子后会生成管线清单";
        }
        return bytes >= 0
            ? $"管线索引 {PipelineIndexFile} {bytes.ToString("N0", CultureInfo.InvariantCulture)} 字节"
            : $"没有 {PipelineIndexFile}，端口读不到索引会报 0 pipelines known";
    }

    /// <summary>这个目录里有没有真正的翻译产物（<c>shaders\</c> 下有没有文件）。</summary>
    internal static bool HasTranslations(string cacheDir)
    {
        try
        {
            string shaders = Path.Combine(cacheDir, "shaders");
            return Directory.Exists(shaders) && Directory.EnumerateFileSystemEntries(shaders).Any();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
                                          or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    /// <summary>我们以前把端口的缓存指过去、现在不再使用的目录（只用来解释，绝不去删）。</summary>
    internal static IEnumerable<string> LegacyCacheDirs(LauncherSettings settings, string repo)
    {
        if (string.IsNullOrWhiteSpace(settings.GameDir))
            yield break;
        yield return Path.Combine(settings.GameDir, "cache");
        if (repo.Length > 0)
            yield return Path.Combine(settings.GameDir, "cache", "per-port",
                LauncherPaths.Slugify(repo.Replace('/', '-').Replace('\\', '-')));
    }

    /// <summary>
    /// 本次缓存选择的说明文字（LauncherJob.Log 按换行拆成多条）。
    /// <para>
    /// 两件事要说清楚：<br/>
    /// 1. 当前目录没有索引时，说明旧目录是否还有翻译产物。<br/>
    /// 2. 缓存目录在版本隔离和共享之间切换时，给出"从 A 变为 B"的原样路径，
    ///    并明确旧目录没删。用户可能想自己搬运已翻译的着色器。
    /// </para>
    /// </summary>
    internal static string DescribeCacheChoice(LauncherSettings settings, string cacheDir, string repo)
    {
        var lines = new List<string>();
        bool isLarp = LauncherPipelineWarmup.IsLarpRepo(repo);
        long bytes = PipelineIndexBytes(cacheDir, isLarp);
        lines.Add(bytes >= 0
            ? $"缓存：{cacheDir}（{DescribePipelineIndex(cacheDir, isLarp)}，直接续用）"
            : $"缓存：{cacheDir}（{DescribePipelineIndex(cacheDir, isLarp)}）");

        if (isLarp && !string.IsNullOrWhiteSpace(cacheDir))
            lines.Add(LauncherPipelineWarmup.DescribeCreatedFiles(cacheDir));
        string normalized = SafeFullPath(cacheDir);
        if (bytes < 0)
        {
            foreach (string legacy in LegacyCacheDirs(settings, repo))
            {
                string candidate = SafeFullPath(legacy);
                if (candidate.Length == 0 || string.Equals(candidate, normalized, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!HasTranslations(candidate))
                    continue;
                lines.Add($"旧缓存 {candidate} 里有翻译产物，已保留。本次使用 {cacheDir}，可能需要重新翻译着色器。");
            }
        }

        // 只报一条（当前安装版本优先），旧目录一律不删。
        foreach (string versioned in VersionScopedCacheDirs(settings, repo))
        {
            string candidate = SafeFullPath(versioned);
            if (candidate.Length == 0 || string.Equals(candidate, normalized, StringComparison.OrdinalIgnoreCase))
                continue;
            string layout = settings.Precompile.CacheMode == "perPort" ? "版本隔离" : "同仓库共用";
            lines.Add($"缓存目录从 {candidate} 变为 {cacheDir}：当前设置为{layout}，"
                      + "旧目录原样保留（没有删除），需要的话可以手动把里面的产物搬过来");
            break;
        }
        return string.Join("\n", lines);
    }

    private static string SafeFullPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return string.Empty;
        try
        {
            return Path.GetFullPath(path);
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return string.Empty;
        }
    }

    /// <summary>端口的 HOME 旋钮名（<c>DARNER_HOME</c> 之类），逻辑在契约展开器那边共用。</summary>
    internal static string HomeEnvKey(string portExe) => LauncherVersionContract.HomeEnvKey(portExe);

    internal static (bool Supported, string Reason) Support(LauncherAdapter adapter)
    {
        var preload = adapter.Preload;
        if (preload is null)
            return (false, "该仓库没有提供预编译/着色器预热命令");
        if (preload.Exe.Length == 0)
            return (false, "该仓库没有预编译程序");
        return (true, string.Empty);
    }

    /// <summary>Build the precompile argv + environment without running it.</summary>
    internal static PrecompilePlan BuildPlan(LauncherAdapter adapter, LauncherSettings settings, InstalledPort? installed,
        string gameExe, string cacheDir)
    {
        var (supported, reason) = Support(adapter);
        if (!supported)
            throw new InvalidOperationException(reason);

        var preload = adapter.Preload!;
        string portDir = installed?.PortDir ?? string.Empty;
        if (portDir.Length == 0 || !LauncherPaths.TryResolveFileInside(portDir, preload.Exe, out string exe))
            throw new InvalidOperationException("预编译程序必须是已部署目录内的可执行文件");
        string target = cacheDir.Length > 0 ? cacheDir : PortCacheDir(settings, adapter.Repo);

        int jobCount = settings.Precompile.Jobs;
        var context = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["gameDir"] = settings.GameDir,
            ["gameExe"] = gameExe,
            ["portDir"] = portDir,
            ["cacheDir"] = target,
            ["dataDir"] = LauncherPaths.DataDir,
            ["repo"] = adapter.Repo,
            // 0 means "let the port decide": --jobs 0 is rejected outright, so an
            // unset count must expand to nothing and take its flag with it.
            ["jobs"] = jobCount > 0 ? jobCount.ToString(CultureInfo.InvariantCulture) : string.Empty,
            ["mode"] = settings.Precompile.Mode,
        };

        string Expand(string value) =>
            Placeholder.Replace(value, match => context.TryGetValue(match.Groups[1].Value, out var found) ? found : string.Empty);

        var args = new List<string>();
        foreach (var item in preload.ArgsTemplate)
        {
            string template = item.Literal ?? string.Empty;
            if (template.Length == 0)
                continue;
            string filled = Expand(template);
            if (filled.Length > 0)
            {
                args.Add(filled);
                continue;
            }
            // A placeholder that resolved to nothing must not leave its flag behind:
            // "--jobs" with no value makes clap exit with code 2.
            if (SinglePlaceholder.IsMatch(template) && args.Count > 0 && FlagPrefix.IsMatch(args[^1]))
                args.RemoveAt(args.Count - 1);
        }

        if (context["jobs"].Length > 0 && preload.SupportsJobs && !args.Contains("--jobs"))
            args.AddRange(["--jobs", context["jobs"]]);

        if (preload.SupportsMode)
        {
            if (context["mode"] == "used" && !args.Contains("--used"))
                args.Add("--used");
            else if (context["mode"] == "all" && !args.Contains("--all"))
                args.Add("--all");
        }

        foreach (string extra in settings.Precompile.ExtraArgs)
        {
            string filled = Expand(extra);
            if (filled.Length > 0)
                args.Add(filled);
        }

        // Extra args are appended blindly, so typing "--jobs 8" there would
        // resurrect the duplicate this function exists to avoid.
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var deduped = new List<string>(args.Count);
        for (int index = 0; index < args.Count; index += 1)
        {
            string arg = args[index];
            if (SingleValueFlags.Contains(arg))
            {
                if (!seen.Add(arg))
                {
                    if (index + 1 < args.Count && !args[index + 1].StartsWith('-'))
                        index += 1;
                    continue;
                }
            }
            deduped.Add(arg);
        }

        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in preload.Env)
            env[key] = Expand(value);
        var cacheKeys = preload.CacheEnvKeys.Count > 0 ? preload.CacheEnvKeys : ["VICTORY_CACHE_DIR"];
        foreach (string key in cacheKeys)
            env[key] = target;

        // HOME 只用来钉死"端口的数据与设置文件归谁"，缓存根仍走上面的键：
        // 把 HOME 指到缓存根里会连存档一起搬走，这里刻意不这么做。
        string homeKey = HomeEnvKey(exe);
        if (!env.ContainsKey(homeKey))
            env[homeKey] = LauncherPaths.DataDir;

        return new PrecompilePlan
        {
            Exe = exe,
            Args = deduped,
            Env = env,
            Workdir = portDir,
            CacheDir = target,
            Notes = preload.Notes.Length > 0
                ? preload.Notes + "\n" + DescribeCacheChoice(settings, target, adapter.Repo)
                : DescribeCacheChoice(settings, target, adapter.Repo),
        };
    }

    // 解析逻辑在 LauncherPrecompileParsing（纯函数，可独立测试）；这里保留同名入口给既有调用方。
    internal static (double Percent, string Note)? ParseProgress(string text) => LauncherPrecompileParsing.ParseProgress(text);

    internal static (int Done, int Total, int Percent, int? MinutesLeft)? ParsePipelines(string text) =>
        LauncherPrecompileParsing.ParsePipelines(text);

    internal static int? ParseShaderCount(string text) => LauncherPrecompileParsing.ParseShaderCount(text);

    internal static (int Current, int Total)? ParseCounts(string text) => LauncherPrecompileParsing.ParseCounts(text);

    /// <summary>
    /// 「进程根本没起来」的那两个退出码，翻成一句能照做的中文。
    /// <para>
    /// <c>0xC0000135</c> = STATUS_DLL_NOT_FOUND（缺依赖 DLL；现场是 Darner 的预编译 exe 缺
    /// <c>libstdc++-6.dll</c>），<c>0xC000007B</c> = STATUS_INVALID_IMAGE_FORMAT（无效映像，
    /// 多半 32/64 位搞错或缺 DLL）。这两种退出码说明进程连 main 都没进，跟端口自己的逻辑无关；
    /// 日志里只留一个 <c>-1073741515</c> 的话，用户只会以为端口坏了。
    /// </para>
    /// 不适用时返回空串，调用方沿用原来的「预编译进程退出（代码 N）」。
    /// 启动那条路（游戏进程退出）的表在 <see cref="LauncherLaunch.DescribeExitCode"/>，措辞各按各的主语。
    /// </summary>
    internal static string DescribeRuntimeDependencyHint(int exitCode) =>
        LauncherPrecompileParsing.DescribeExitFailure(exitCode);

    internal static string DescribeExitFailure(int exitCode, IReadOnlyList<string>? outputLines = null) =>
        LauncherPrecompileParsing.DescribeExitFailure(exitCode, outputLines);

    internal readonly record struct PrecompileRunResult(
        bool Ok,
        string Error,
        string CacheDir,
        int? ExitCode,
        Exception? Cause = null,
        string? FailureOperation = null);

    /// <summary>Run the precompile step for one deployed port.</summary>
    internal static async Task<PrecompileRunResult> RunAsync(LauncherJob job,
        LauncherAdapter adapter,
        LauncherSettings settings, InstalledPort installed, string gameExe, CancellationToken cancellation,
        IProgress<PrecompileProgress>? progress = null, bool showConsole = false)
    {
        PrecompilePlan plan;
        try
        {
            plan = BuildPlan(adapter, settings, installed, gameExe, PortCacheDir(settings, adapter.Repo));
        }
        catch (InvalidOperationException error)
        {
            return new PrecompileRunResult(false, error.Message, string.Empty, null, Cause: error);
        }

        return await RunPlanAsync(job, plan, cancellation, progress, showConsole).ConfigureAwait(false);
    }

    /// <summary>最近一趟 larp 预编译是否收到了 <c>pipelines: preload done, leaving</c> / <c>host pipelines: all made</c>。</summary>
    internal static bool LastLarpPreloadCompleted { get; private set; }

    /// <summary>最近一趟 VODKA <c>prepare-shaders</c> 的完成汇总（着色器数、缓存命中与预热管线数）。</summary>
    internal static (int Done, int Total, int Cached, int Translated, int Pipelines, int Skipped, bool HasBreakdown)?
        LastVodkaPrepared { get; private set; }

    /// <summary>
    /// 按已展开好的契约计划运行预编译。version.json 路径先把占位符展开成
    /// <see cref="PrecompilePlan"/> 再走这里，进度解析与日志行为与适配器路径完全一致。
    /// </summary>
    internal static async Task<PrecompileRunResult> RunPlanAsync(LauncherJob job,
        PrecompilePlan plan, CancellationToken cancellation, IProgress<PrecompileProgress>? progress = null,
        bool showConsole = false)
    {
        if (!File.Exists(plan.Exe))
            return new PrecompileRunResult(false, $"预编译程序不存在：{plan.Exe}", plan.CacheDir, null,
                FailureOperation: "Missing");

        LauncherPaths.EnsureDir(plan.CacheDir);
        bool isLarp = LauncherPipelineWarmup.IsLarpRepo(job.Repo)
            || LauncherLarpLaunch.IsPackage(plan.Exe) || plan.Env.ContainsKey("LARP_PRELOAD");
        // 开局先把"这次用的是哪个缓存、里面有没有索引"写进日志：下次现场只要看一眼这两行，
        // 就知道是端口真的没东西可热，还是我们把索引和产物又拆到了两个目录。
        bool hadPipelineIndex = PipelineIndexBytes(plan.CacheDir, isLarp) >= 0;
        LauncherSettings.SkipNextWarmAttemptCredit = false;
        LastLarpPreloadCompleted = false;
        LastVodkaPrepared = null;
        job.Log($"预编译：{plan.Exe}");
        job.Log($"参数：{LauncherLaunch.DescribeArgv(plan.Args)}");
        job.Log($"缓存目录：{plan.CacheDir}（{DescribePipelineIndex(plan.CacheDir, isLarp)}）");
        if (plan.Notes.Length > 0)
            job.Log(plan.Notes);
        job.SetProgress(2, "预编译着色器与管线", Path.GetFileName(plan.Exe));

        // 日志模式：输出仍然重定向（进度解析靠它），同时每行转发一份到镜像控制台窗口。
        using var mirror = showConsole
            ? LauncherConsoleMirror.Start(Path.GetFileName(plan.Exe))
            : null;
        if (mirror is not null)
            job.Log("日志模式：预编译输出同时显示在命令行窗口中");
        var startInfo = LauncherProcess.StartInfo(plan.Exe, plan.Args, plan.Workdir, plan.Env);
        using var process = new System.Diagnostics.Process { StartInfo = startInfo, EnableRaisingEvents = true };
        job.Attach(process);
        if (mirror is not null)
        {
            // 控制台只是观察窗口，不是这次编译的生命线（P1-4）：窗口被关、宿主退出、管道断开
            // 都只停镜像，编译继续跑完。以前这里接的是 KillTree —— 用户顺手关掉日志窗口，
            // 20–30 分钟的着色器翻译就白做了，症状和「控制台宿一起不来就杀游戏」一模一样。
            // 真要中止只有两条路：启动器里点「取消/强行停止」（job 取消 → Attach 的进程树被带走），
            // 或关闭启动器主窗口。
            mirror.ConsoleClosed += () =>
                job.Log("控制台已关闭，编译继续，日志继续写入文件");
        }

        double lastPercent = 0;
        int lines = 0;
        int larpPipelinePeak = 0;
        bool sawZeroKnown = false;
        bool sawLarpPreloadDone = false;
        (int Done, int Total, int Cached, int Translated, int Pipelines, int Skipped, bool HasBreakdown)? vodkaPreparedResult = null;
        var errorLines = new List<string>();
        var startedAt = DateTime.UtcNow;

        void OnLine(string? raw)
        {
            if (raw is null)
                return;
            string text = raw.TrimEnd();
            if (text.Length == 0)
                return;
            mirror?.Write(text);
            job.Log(text, "debug");
            lines += 1;
            // 端口认不出任何管线时的回执。配合"开局有没有索引"就能区分两种 0：
            // 目录里压根没有索引（我们的锅，环境问题）vs 有索引但一条也没匹配上（端口自己的事）。
            if (ZeroKnownPipelines.IsMatch(text))
                sawZeroKnown = true;
            if (isLarp && LauncherPrecompileParsing.IsLarpPreloadComplete(text))
                sawLarpPreloadDone = true;
            if (LauncherPrecompileParsing.ParseVodkaPrepared(text) is { } vodkaPrepared)
            {
                vodkaPreparedResult = vodkaPrepared;
                string summary = vodkaPrepared.HasBreakdown
                    ? $"VODKA 着色器预翻译汇总：{vodkaPrepared.Done}/{vodkaPrepared.Total} 着色器（缓存命中 {vodkaPrepared.Cached}，新翻译 {vodkaPrepared.Translated}，校验管线 {vodkaPrepared.Pipelines}，跳过 {vodkaPrepared.Skipped}）"
                    : $"VODKA 着色器预翻译汇总：{vodkaPrepared.Done}/{vodkaPrepared.Total} 着色器";
                job.Log(summary, "info");
            }

            // clap writes its complaints as "error: ..." lines; surfacing them
            // beats a bare exit code the user cannot act on.
            if (Regex.IsMatch(text, "^(error|warning):", RegexOptions.IgnoreCase)
                || text.Contains("no replacement shaders", StringComparison.OrdinalIgnoreCase)
                || text.Contains("replacement shaders' folder", StringComparison.OrdinalIgnoreCase)
                || text.Contains("LARP_GAME_DIR is not set", StringComparison.OrdinalIgnoreCase)
                || text.Contains("--prepare-mode", StringComparison.OrdinalIgnoreCase)
                || text.Contains("unrecognized subcommand", StringComparison.OrdinalIgnoreCase))
            {
                errorLines.Add(text.Trim());
                if (errorLines.Count > 6)
                    errorLines.RemoveAt(0);
            }

            if (isLarp && LauncherPrecompileParsing.ParseLarpQueued(text) is { Queued: > 0 } larpQueued)
            {
                larpPipelinePeak = Math.Max(larpPipelinePeak, larpQueued.Queued);
                string note = $"0/{larpPipelinePeak}（0%）";
                job.SetProgress(Math.Min(92, Math.Max(4, 4 + lastPercent / 100 * 88)), "预编译着色器与管线", note);
                progress?.Report(new PrecompileProgress(lastPercent, 0, 0, note, 0, 0, larpPipelinePeak, null));
                return;
            }

            if (isLarp && LauncherPrecompileParsing.ParseLarpBeingMade(text) is { } larpRemaining)
            {
                larpPipelinePeak = Math.Max(larpPipelinePeak, larpRemaining);
                if (larpPipelinePeak > 0)
                {
                    int done = Math.Max(0, larpPipelinePeak - larpRemaining);
                    double pct = Math.Clamp(done * 100.0 / larpPipelinePeak, 0, 100);
                    lastPercent = Math.Max(lastPercent, pct);
                    string note = $"{done}/{larpPipelinePeak}（{Math.Round(pct)}%）";
                    job.SetProgress(Math.Min(92, 4 + lastPercent / 100 * 88), "预编译着色器与管线", note);
                    progress?.Report(new PrecompileProgress(lastPercent, 0, 0, note, 0, done, larpPipelinePeak, null));
                    return;
                }
            }

            // 管线阶段要单独判一次：它的回执是 `1,400 of 74,416 pipelines (1 %) about 85 min left`，
            // ParseProgress 里没有能匹配它的形状，会返回 null。如果只在 ParseProgress 成功的分支里
            // 才去解析管线，这条线就永远走不到 —— 界面上「管线预热」的进度会一直不动。
            var pipelineProgress = ParsePipelines(text);
            if (pipelineProgress is { } pipelinesInfo)
            {
                lastPercent = Math.Max(lastPercent, pipelinesInfo.Percent);
                string note = pipelinesInfo.MinutesLeft is { } minutes
                    ? $"{pipelinesInfo.Done}/{pipelinesInfo.Total}（约剩 {minutes} 分钟）"
                    : $"{pipelinesInfo.Done}/{pipelinesInfo.Total}（{pipelinesInfo.Percent}%）";
                job.SetProgress(Math.Min(92, 4 + lastPercent / 100 * 88), "预编译着色器与管线", note);
                progress?.Report(new PrecompileProgress(lastPercent, 0, 0, note, 0,
                    pipelinesInfo.Done, pipelinesInfo.Total, pipelinesInfo.MinutesLeft));
                return;
            }

            var parsed = ParseProgress(text);
            if (parsed is { } progressInfo)
            {
                // Ports reprint older counters; the bar must never move backwards.
                lastPercent = Math.Max(lastPercent, progressInfo.Percent);
                job.SetProgress(Math.Min(92, 4 + lastPercent / 100 * 88), "预编译着色器与管线", progressInfo.Note);
                var counts = ParseCounts(text);
                // Darner 每几千个着色器才打一行 "N shaders in the cache"，这行比 file X of Y 更能说明在动。
                progress?.Report(new PrecompileProgress(lastPercent, counts?.Current ?? 0, counts?.Total ?? 0,
                    progressInfo.Note, ParseShaderCount(text) ?? 0, 0, 0, null));
                return;
            }

            double elapsed = (DateTime.UtcNow - startedAt).TotalSeconds;
            lastPercent = Math.Max(lastPercent, Ramp2(elapsed) * 100);
            job.SetProgress(Math.Min(92, Math.Max(4 + lines * 0.4, 4 + lastPercent / 100 * 88)),
                "预编译着色器与管线", text.Length > 120 ? text[..120] : text);
            progress?.Report(new PrecompileProgress(lastPercent, 0, 0, text));
        }

        // 日志模式把同一份输出也发给镜像窗口；重定向本身一直是开着的。
        process.OutputDataReceived += (_, args) => OnLine(args.Data);
        process.ErrorDataReceived += (_, args) => OnLine(args.Data);

        try
        {
            process.Start();
            // 立刻关掉 stdin：端口看到 EOF 就会走非交互分支，不会卡在提问上。
            try { process.StandardInput.Close(); } catch (InvalidOperationException) { }
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            await LauncherProcess.WaitForExitOffThreadAsync(process, cancellation).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            LauncherJob.KillTree(process);
            return new PrecompileRunResult(false, "已取消", plan.CacheDir, null);
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return new PrecompileRunResult(false, $"无法启动预编译程序：{error.Message}", plan.CacheDir, null,
                Cause: error);
        }
        finally
        {
            job.Detach(process);
        }

        if (process.ExitCode != 0)
        {
            string detail = errorLines.Count > 0 ? $"：{errorLines[^1]}" : string.Empty;
            // 0xC0000135 / 0xC000007B 缺运行库，或退出码 1 + no recorded pipeline catalog，翻译成人话。
            string hint = DescribeExitFailure(process.ExitCode, errorLines);
            if (hint.Length > 0)
            {
                job.Log(hint, "warn");
                return new PrecompileRunResult(false, $"{hint}（退出码 {process.ExitCode}）{detail}", plan.CacheDir, process.ExitCode);
            }
            return new PrecompileRunResult(false, $"预编译进程退出（代码 {process.ExitCode}）{detail}", plan.CacheDir, process.ExitCode);
        }

        LastLarpPreloadCompleted = sawLarpPreloadDone;
        LastVodkaPrepared = vodkaPreparedResult;

        // 开局没有索引 + 端口报 0 pipelines known（或 larp 尚无管线清单且未产出 blob/清单）=
        // 这一趟根本没看见"账本"，不该消耗「管线预热 2 次尝试」的额度。
        if (isLarp)
        {
            bool produced = LauncherPipelineWarmup.OutputLarp(plan.CacheDir, startedAt).Produced;
            LauncherSettings.SkipNextWarmAttemptCredit = !hadPipelineIndex && !produced;
            if (LauncherSettings.SkipNextWarmAttemptCredit)
                job.Log($"缓存目录里尚无 {LauncherPipelineWarmup.LarpDrawnPipelinesFile} / {LauncherPipelineWarmup.LarpCreatedPipelinesFile}，"
                        + "本次空跑不计入管线预热尝试次数", "warn");
        }
        else
        {
            LauncherSettings.SkipNextWarmAttemptCredit = !hadPipelineIndex && sawZeroKnown;
            if (LauncherSettings.SkipNextWarmAttemptCredit)
                job.Log($"缓存目录里本来就没有 {PipelineIndexFile}，端口报 0 pipelines known；"
                        + "这次算环境问题，不计入管线预热尝试次数", "warn");
        }

        job.SetProgress(100, "预编译完成", plan.CacheDir);
        job.Log("预编译完成，缓存已就绪");
        return new PrecompileRunResult(true, string.Empty, plan.CacheDir, process.ExitCode);
    }

    private static double Ramp2(double elapsedSeconds) => 1 - Math.Exp(-elapsedSeconds / 180);

    /// <summary>
    /// 端口的管线预热候选目录（只认端口自己的私有缓存根，不再扫描别处启动器留下的台账）。
    /// </summary>
    internal static IEnumerable<string> PipelineWarmupDirs(LauncherSettings settings, string repo)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string candidate = settings.PipelineWarmupDir(repo);
        string full = SafeFullPath(candidate);
        if (full.Length > 0 && seen.Add(full))
            yield return full;
    }

    /// <summary>检查端口在磁盘上是否实际产出了可复用的管线缓存（白名单判据）。</summary>
    internal static LauncherPipelineWarmup.WarmOutput PipelineWarmupOutput(LauncherSettings settings, string repo,
        DateTime? sinceUtc = null) =>
        LauncherPipelineWarmup.Output(PipelineWarmupDirs(settings, repo), sinceUtc, LauncherPipelineWarmup.IsLarpRepo(repo));

    internal readonly record struct PrecompileCompletionResult(
        bool PipelineWarmed,
        int Attempt,
        string Evidence,
        string CacheDir);

    /// <summary>
    /// 统一收口一次成功完成的预编译（启动前自动预编译与设置页手动预编译共用）：
    /// 清除未完成标记、登记着色器已编译、按真实磁盘产物核验管线预热状态（不把 VODKA
    /// <c>prepare-shaders</c> 的占位驱动校验误标为管线已预热），并为非 larp 端口写入预热标记。
    /// </summary>
    internal static PrecompileCompletionResult RecordCompletion(
        LauncherSettings settings,
        InstalledPort installed,
        string cacheDir,
        DateTime stageStartedAt,
        Action<string, string>? log = null)
    {
        string repo = installed.Repo;
        string effectiveCacheDir = !string.IsNullOrWhiteSpace(cacheDir)
            ? cacheDir
            : PortCacheDir(settings, repo);

        LauncherPipelineWarmup.ClearIncomplete(effectiveCacheDir);
        settings.MarkShaderCompiled(repo, installed.Version);
        settings.Stats.LastPrecompileAt = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);

        int attempt = settings.RecordPipelineWarmAttempt(repo, installed.Version);
        bool isLarpRepo = LauncherPipelineWarmup.IsLarpRepo(repo);
        var produced = PipelineWarmupOutput(settings, repo, stageStartedAt);
        // larp 全部管线已命中旧缓存 blob 时不会重写磁盘文件，只要本次确切收到 preload done 回执且已有缓存产出即算完成。
        if (!produced.Produced && isLarpRepo && LastLarpPreloadCompleted)
            produced = PipelineWarmupOutput(settings, repo, null);

        if (produced.Produced)
        {
            settings.MarkPipelineWarmed(repo, installed.Version);
            log?.Invoke($"管线预热产出：{produced.Evidence}（{produced.Dir}）", "info");
        }
        else if (LastVodkaPrepared is { Done: > 0 } vodkaPrepared)
        {
            // VODKA `prepare-shaders` 只翻译着色器到 shaders/ 并用占位 PSO 过驱动校验，不写游戏运行期所需的
            // pipelines/blobs/；绝不误标为管线已预热，避免玩家以为已编完进游戏却再次重编 6 万条管线。
            string detail = vodkaPrepared.HasBreakdown
                ? $"着色器预翻译完成：{vodkaPrepared.Done}/{vodkaPrepared.Total}（缓存 {vodkaPrepared.Cached}，新译 {vodkaPrepared.Translated}，校验管线 {vodkaPrepared.Pipelines}）；进游戏首启仍会按实际场景编译图形管线"
                : $"着色器预翻译完成：{vodkaPrepared.Done}/{vodkaPrepared.Total}（本次未生成运行期管线缓存）";
            log?.Invoke(detail, "info");
        }
        else
        {
            var index = settings.CurrentPipelineIndex(repo);
            string indexName = isLarpRepo
                ? $"{LauncherPipelineWarmup.LarpDrawnPipelinesFile} / {LauncherPipelineWarmup.LarpCreatedPipelinesFile}"
                : LauncherPipelineWarmup.IndexFile;
            log?.Invoke(index.Exists
                ? isLarpRepo
                    ? $"管线预热没有留下新产物：本次没有写出 {LauncherPipelineWarmup.LarpWarmManifestFile} / warm-manifest-v2 或新的 {LauncherPipelineWarmup.LarpBlobsDir} 缓存"
                    : $"管线预热没有留下产物：本次没有写出 {LauncherPipelineWarmup.LibraryFile}，"
                      + $"{LauncherPipelineWarmup.DoneFile} 也是空的"
                : $"管线预热产出：0 条（缓存目录里没有 {indexName}，端口读不到已知管线）", "info");
            log?.Invoke(attempt >= LauncherSettings.PipelineWarmAttemptLimit
                ? $"管线预热未产出，已达尝试上限（{attempt}/{LauncherSettings.PipelineWarmAttemptLimit}）；"
                  + "再玩一局、索引变了会再补一次"
                : $"管线预热未产出，已记录第 {attempt}/{LauncherSettings.PipelineWarmAttemptLimit} 次尝试；"
                  + "玩过一局、端口写下索引后，下次启动会再补一次",
                "warn");
        }

        if (!isLarpRepo)
            WriteWarmupMarker(installed);

        return new PrecompileCompletionResult(produced.Produced, attempt, produced.Evidence, effectiveCacheDir);
    }

    /// <summary>
    /// 端口（Darner / Yukibare）用 <c>%DARNER_HOME%\warmed\&lt;blake3(exe)[:16]&gt;</c> 判断"这个 exe 已经预热过"；
    /// 我们的预编译已经把它该做的事做完了，替它写好标记，启动时它就不再跑一遍、也不再弹
    /// <c>DarnerPreload</c> 窗口。写失败只是回到"端口自己再预热一次"，不影响启动。
    /// </summary>
    internal static void WriteWarmupMarker(InstalledPort installed)
    {
        try
        {
            string exe = Path.Combine(installed.PortDir, installed.Exe);
            if (!File.Exists(exe))
                return;
            string warmed = Path.Combine(LauncherPaths.DataDir, "warmed");
            Directory.CreateDirectory(warmed);
            string mark = Path.Combine(warmed, LauncherBlake3.FilePrefix16(exe));
            if (!File.Exists(mark))
                File.WriteAllText(mark, "warmed by Launcher VI after its own precompile\r\n");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
                                          or NotSupportedException)
        {
            LauncherLog.Write("launch", $"写入预热标记失败：{error.Message}");
        }
    }

    /// <summary>Remove a port's shader cache (used when the port version changes).</summary>
    internal static void ClearCache(LauncherSettings settings, string repo)
    {
        string dir = PortCacheDir(settings, repo);
        if (!Path.IsPathFullyQualified(dir))
            return;

        // Only ever delete inside the data dir or inside a cache dir the user chose.
        bool insideData = LauncherPaths.IsInside(LauncherPaths.DataDir, dir);
        bool insideCustom = settings.ShaderRoot.Length > 0 &&
                            Path.IsPathFullyQualified(settings.ShaderRoot) &&
                            LauncherPaths.IsInside(settings.ShaderRoot, dir);
        if (!insideData && !insideCustom)
            return;
        if (string.Equals(Path.GetFullPath(dir), Path.GetFullPath(LauncherPaths.DataDir), StringComparison.OrdinalIgnoreCase))
            return;

        LauncherPaths.DeleteTree(dir);
    }
}
