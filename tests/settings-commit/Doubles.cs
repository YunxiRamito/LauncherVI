namespace LauncherVI.Engine;

internal static class LauncherPaths
{
    internal static string DataDir => Environment.GetEnvironmentVariable("GTAVI_TMP")
        ?? throw new InvalidOperationException("Run inside workspace.ps1");
    internal static string SettingsFile => Path.Combine(DataDir, "settings.json");
    internal static bool Denied;
    internal static bool DenyDirectory;
    internal static Action? BeforeReplace;
    internal static void WriteAllTextAtomic(string path, string text)
    {
        if (DenyDirectory || (Denied && path == SettingsFile)) throw new UnauthorizedAccessException();
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, text);
            BeforeReplace?.Invoke();
            File.Move(temporary, path, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }
    internal static string RepoSegment(string value) => value;
    internal static string SafeSegment(string value) => value;
    internal static void ReplaceDirectory(string from, string to, Action register) => throw new NotSupportedException();
}

internal static class LauncherLog { internal static void Write(string category, string message) { } }
internal static class LauncherPrecompile
{
    internal static void LogOldCacheHint(LauncherSettings settings) { }
    internal static string PortCacheDir(LauncherSettings settings, string repo) => throw new NotSupportedException();
    internal static void ClearCache(LauncherSettings settings, string repo) => throw new NotSupportedException();
}
internal static class LauncherPortRegistry { internal static bool UsesLarpPipeline(string? repo) => false; }
internal static class LauncherLocalRepository
{
    internal const string Id = "local";
    internal static string[] NormalizeArguments(string[] args) => args;
}
internal static class LauncherScan { internal const string GameExeName = "game.exe"; }
internal static class LauncherText { internal static string NormalizeLanguage(string language) => language; }
internal static class GithubApi { internal static bool IsValidRepo(string? repo) => true; }
internal enum LauncherNetworkScope { Download }
internal enum LauncherProxyMode { Disabled, Custom }
internal sealed class LauncherConnectionRuntime
{
    internal static LauncherConnectionRuntime Settings { get; } = new();
    internal (LauncherProxyMode, Uri?) ProxyFor(LauncherNetworkScope scope) => (LauncherProxyMode.Disabled, null);
}
internal sealed class AdapterLaunch;
internal sealed class AdapterPreload;
internal sealed class LauncherAdapter;
internal sealed record AdapterAsset(long Size);
internal sealed record AdapterRelease(string Tag, string PublishedAt, List<AdapterAsset> Assets);
internal static class LauncherDeploy
{
    internal static AdapterRelease? PickRelease(IReadOnlyList<AdapterRelease> items) => items.FirstOrDefault();
    internal static AdapterAsset? PickAsset(List<AdapterAsset> items, LauncherAdapter adapter) => items.FirstOrDefault();
}
internal sealed record InstalledBuild
{
    public string Repo { get; init; } = "";
    public string Version { get; init; } = "";
    public string BuildId { get; init; } = "";
    public string Source { get; init; } = "repository";
    public string FileName => "game.exe";
    public string Directory => LauncherSettingsStore.Current.RepoDirFor(Repo, Version, BuildId);
}
internal static class LauncherInstalledBuilds
{
    internal static InstalledBuild[] Load() => [];
    internal static InstalledBuild? Find(string repo, string version, string buildId) => null;
}
internal sealed record GpuAdapter;
internal static class LauncherGpuInventory { internal static GpuAdapter[] Detect() => []; }
internal sealed record RepositoryAsset(string FileName, int SizeBytes, bool IsUsable);
internal sealed record RepositoryBuild(string Id, List<string> Vendors, RepositoryAsset Asset);
internal sealed record RepositoryVersion(string Name, string DisplayName, string BuiltAt, List<RepositoryBuild> Builds,
    bool Retired = false, bool IsLauncherCompatible = true);
internal sealed record RepositoryRecord(string Repo, List<RepositoryVersion> Versions);
internal sealed record RepositoryCatalog(List<RepositoryRecord> Repositories);
internal static class RepositoryBuildMatcher
{
    internal static bool MatchesSelectedVendors(RepositoryBuild build, IReadOnlyList<string> vendors) => true;
    internal static IEnumerable<RepositoryVersion> FilterCompatibleVersions(List<RepositoryVersion> versions,
        IReadOnlyList<GpuAdapter> adapters) => versions;
}
internal static class LauncherVersionOrder
{
    internal static IComparer<RepositoryVersion> NewestFirst => Comparer<RepositoryVersion>.Create(CompareNewestFirst);
    internal static int CompareNewestFirst(RepositoryVersion a, RepositoryVersion b) => string.CompareOrdinal(b.Name, a.Name);
}
internal sealed class LauncherJob { internal void Log(string message, string level = "") { } }
internal sealed class RepositoryDownloadTrace;
internal sealed class ModMigrationSummary;
internal static class RepositoryMigration
{
    internal static ModMigrationSummary MigrateDefaultMods(InstalledBuild build, string? lastUsed,
        IReadOnlySet<string>? excluded, IReadOnlySet<string>? chosen) => new();
}
internal enum RepositoryInstallFailure { None, MirrorQuota }
internal sealed record Installation(InstalledBuild Build, bool Ok = true, string Message = "",
    RepositoryInstallFailure Failure = RepositoryInstallFailure.None, ModMigrationSummary? Migration = null);
internal sealed class DeployOutcome
{
    public InstalledPort? Port { get; init; }
    public string? Error { get; init; }
    public bool Skipped { get; init; }
}
internal static class LauncherHttpAccess { internal static object Client => new(); }
internal static class LauncherAccountClient { internal static string? CurrentAccessToken => null; }
internal sealed class RepositoryDownloader
{
    internal RepositoryDownloader(object client) { }
    internal static TaskCompletionSource<RepositoryCatalog> Fetch = new();
    internal Task<RepositoryCatalog> FetchCatalogAsync(CancellationToken cancellation, bool allowOffline) => Fetch.Task;
}
internal static class LauncherRepositoryInstall
{
    internal static InstalledBuild? Verified;
    internal static Task<InstalledBuild?> FindVerifiedLocalAsync(RepositoryCatalog? catalog, LauncherSettings settings,
        string repo, string version, CancellationToken cancellation)
    {
        if (!HoldingLease) throw new Exception("verification outside lease");
        return Task.FromResult(Verified);
    }
    internal static TaskCompletionSource<Installation> Install = new();
    internal static bool Same(string a, string b) => a == b;
    internal static (RepositoryBuild?, string) PickBuild(RepositoryVersion version) => (version.Builds.FirstOrDefault(), "");
    internal static bool HoldingLease;
    internal static int Registrations;
    internal static async Task<Installation> InstallAsync(Func<LauncherSettings> readSettings,
        Func<string, CancellationToken, Task<IDisposable>> acquireRepoLock, RepositoryCatalog catalog, LauncherSettings settings,
        RepositoryDownloader downloader, string repo, string versionName, string? accessToken,
        IProgress<(long, long)>? progress, CancellationToken cancellation, RepositoryDownloadTrace? trace,
        bool deferMods, Func<Task<IDisposable>>? acquireWriteLock, Action<InstalledBuild> commitSettings,
        Func<InstalledBuild, string?, IReadOnlySet<string>?, IReadOnlySet<string>?, ModMigrationSummary> migrate)
    {
        var result = await Install.Task;
        HoldingLease = true;
        try
        {
            commitSettings(result.Build);
            return result;
        }
        catch (IOException error) { return result with { Ok = false, Message = error.Message }; }
        finally { HoldingLease = false; }
    }
}
internal static class RepositoryExtras
{
    internal const string StateKeyPrefix = "extra.";
    internal static bool RemoveExtraStates(Dictionary<string, string> profile) => throw new NotSupportedException();
}
internal sealed class Coordinator
{
    private sealed class Lease : IDisposable
    {
        public void Dispose() => LauncherRepositoryInstall.HoldingLease = false;
    }
    internal Task<IDisposable> AcquireRepoWriteLockAsync(string repo, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (LauncherRepositoryInstall.HoldingLease) throw new Exception("recursive lease");
        LauncherRepositoryInstall.HoldingLease = true;
        return Task.FromResult<IDisposable>(new Lease());
    }
}
internal static class LauncherRuntime
{
    internal static Coordinator UpdateCoordinator => new();
    internal static LauncherSettings Settings => LauncherSettingsStore.Current;
    internal static LauncherAdapter? AdapterFor(string repo) => null;
    internal static InstalledPort RegisterInstalledPort(LauncherSettings settings, string repo,
        InstalledBuild build, LauncherAdapter? adapter)
    {
        if (!LauncherRepositoryInstall.HoldingLease) throw new Exception("registration outside lease");
        LauncherRepositoryInstall.Registrations++;
        return settings.Installed[repo] = new InstalledPort { Repo = repo, Version = build.Version,
            Source = build.Source, Exe = build.FileName, PortDir = build.Directory };
    }
}
