using System.IO;

namespace LauncherVI.Engine;

internal static partial class LauncherPrecompile
{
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
        if (LauncherPortRegistry.IsEngineHook(repo))
            return string.Empty;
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

    /// <summary>所有端口共享的默认缓存根（仅在未选中具体仓库时兜底）。</summary>
    private static string SharedCacheDir => Path.Combine(LauncherPaths.DataDir, "shader-cache");

    /// <summary>缓存根：默认按仓库隔离、同仓库跨版本共用；开启版本隔离（<c>perPort</c>）时再按版本号细分。</summary>
    internal static string ResolveCacheDir(LauncherSettings settings) =>
        ResolveCacheDir(settings, settings.Ui.SelectedRepo);

    internal static string ResolveCacheDir(LauncherSettings settings, string repo) =>
        ResolveCacheDir(settings, repo, InstalledVersionOf(settings, repo));

    internal static string ResolveCacheDir(LauncherSettings settings, string repo, string version)
    {
        // EngineHook converts ~190 GB of game assets under <cacheDir>\enginehook\assets;
        // always share across EngineHook versions instead of duplicating per version.
        if (LauncherPortRegistry.IsEngineHook(repo))
            return HasUserCacheDir(settings)
                ? Path.Combine(settings.ShaderRoot, LauncherPaths.RepoSegment(repo))
                : PrivateCacheDir(repo);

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

        if (!HasUserCacheDir(settings))
            return version.Length > 0 ? VersionScopedCacheDir(settings, repo) : PrivateCacheDir(repo);

        string repoSegment = LauncherPaths.RepoSegment(repo.Length > 0 ? repo : "port");
        string versionSegment = LauncherPaths.RepoSegment(version.Length > 0 ? version : "unknown");
        return Path.Combine(settings.ShaderRoot, "per-version", repoSegment, versionSegment);
    }

    internal static string PortCacheDir(LauncherSettings settings, string repo)
        => ResolveCacheDir(settings, repo);
}
