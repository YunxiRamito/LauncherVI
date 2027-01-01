namespace LauncherVI.Engine;

internal static class LauncherLog { internal static void Write(string category, string note) { } }
internal static class LauncherIntegrity { internal static bool IsLow => false; }
internal static class LauncherLocalRepository { internal const string Id = "local"; }
internal static class LauncherPortRegistry { internal static bool UsesLarpPipeline(string? repo) => false; }
internal static class LauncherSaves
{
    internal static string CanonicalPath(string path)
    {
        var dir = File.Exists(path) ? Path.GetDirectoryName(path)! : path;
        return Directory.Exists(dir) && Directory.ResolveLinkTarget(dir, true) is { } target
            ? Path.Combine(target.FullName, Path.GetRelativePath(dir, path)) : path;
    }
    internal static string ResolveSavesDirFor(LauncherSettings settings, string repo) => settings.Saves;
}

internal sealed class LauncherWorkshopRegistry
{
    internal static LauncherWorkshopRegistry Default() => new();
    internal (string Sha256, string EffectiveDisplayName)[] Load() => [(new string('a', 64), "My Mod")];
}

internal sealed class LauncherSettings(string root)
{
    public string GameDir => Path.Combine(root, "game");
    public string EffectivePortsDir => Path.Combine(GameDir, "repo");
    public string EffectiveShaderDir => ShaderRoot;
    public string ShaderRoot { get; set; } = Path.Combine(root, "game", "cache");
    public string Saves { get; set; } = Path.Combine(root, "saves");
    public (string SelectedRepo, string SelectedVersion, string CustomRepositoryExecutable) Ui = ("", "", "");
    public Dictionary<string, (string PortDir, string Version, string DeployedAt)> Installed = new();
    public (Dictionary<string, bool> Compiled, Dictionary<string, bool> PipelineWarm) Precompile = (new(), new());
    public string RepoDirFor(string repo, string version, string buildId) =>
        Path.Combine(EffectivePortsDir, LauncherPaths.RepoSegment(repo), LauncherPaths.SafeSegment(version),
            LauncherPaths.SafeSegment(buildId));
}

internal static class LauncherSettingsStore
{
    public static bool Saved;
    public static bool Save(LauncherSettings settings) => Saved = true;
}

internal static partial class LauncherPrecompile
{
    private static string SafeFullPath(string path) => Path.GetFullPath(path);
    private static bool HasUserCacheDir(LauncherSettings settings) => settings.ShaderRoot.Length > 0;
    private static string PrivateCacheDir(string repo) => Path.Combine(LauncherPaths.DataDir, "ports", repo, "home", "cache");
    private static string VersionScopedCacheDir(string repo, string version) =>
        Path.Combine(LauncherPaths.DataDir, "ports", repo, version, "home", "cache");
    internal static string PortCacheDir(LauncherSettings settings, string repo) =>
        Path.Combine(settings.ShaderRoot, LauncherPaths.RepoSegment(repo));
}
