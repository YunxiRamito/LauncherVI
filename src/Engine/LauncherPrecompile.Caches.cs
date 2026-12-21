using System.IO;

namespace LauncherVI.Engine;

internal static partial class LauncherPrecompile
{
    /// <summary>收集启动器管理的全部着色器缓存根目录（供超限自动清理旧着色器使用，已去重且仅返回存在的目录）。</summary>
    internal static IReadOnlyList<string> ManagedShaderCacheRoots(LauncherSettings settings)
        => ManagedShaderCaches(settings).Select(item => item.Path).ToArray();

    internal static IReadOnlyList<(string Path, string Repo, string Version)> ManagedShaderCaches(
        LauncherSettings settings, IReadOnlyList<InstalledBuild>? builds = null)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var roots = new List<(string, string, string)>();

        void AddIfExists(string? dir, string repo, string version = "")
        {
            string full = SafeFullPath(dir ?? string.Empty).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (full.Length > 0 && Directory.Exists(full) && seen.Add(full))
                roots.Add((full, repo, version));
        }

        // 自定义根可能由多个应用共用。只从安装记录推导目录，不能靠目录结构猜归属。
        bool custom = HasUserCacheDir(settings);
        void AddRegistered(string repo, string version)
        {
            if (string.IsNullOrWhiteSpace(repo) || repo == LauncherLocalRepository.Id)
                return;
            string name = LauncherPaths.RepoSegment(repo);
            if (name.EndsWith('.') || name.Equals("per-version", StringComparison.OrdinalIgnoreCase))
                return;
            AddIfExists(PrivateCacheDir(repo), repo);
            if (custom)
                AddIfExists(Path.Combine(settings.ShaderRoot, name), repo);

            if (string.IsNullOrWhiteSpace(version))
                return;
            string tag = LauncherPaths.RepoSegment(version);
            if (tag.EndsWith('.'))
                return;
            AddIfExists(VersionScopedCacheDir(repo, version), repo, version);
            if (custom)
                AddIfExists(Path.Combine(settings.ShaderRoot, "per-version", name, tag), repo, version);
        }

        foreach (var (repo, port) in settings.Installed)
            AddRegistered(repo, port.Version);
        foreach (var build in builds ?? LauncherInstalledBuilds.Load())
            AddRegistered(build.Repo, build.Version);

        return roots;
    }
}
