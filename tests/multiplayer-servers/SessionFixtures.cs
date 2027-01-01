// No network, installed game, account database, running process or real settings are used.
namespace LauncherVI.Engine
{
    internal static class LauncherHttpAccess
    {
        internal static HttpClient PackageClient => throw new InvalidOperationException("Unexpected download");
    }

    internal static class LauncherPaths
    {
        internal static string DataDir { get; set; } = "";
        internal static void WriteAllTextAtomic(string path, string json) => File.WriteAllText(path, json);
    }

    internal sealed record InstalledPort(string Repo, string Version, string PortDir, string Exe,
        string DeployedAt = "today", string BuildCommit = "build");

    internal sealed class LauncherSettings
    {
        internal required InstalledPort Port { get; set; }
        internal InstalledPort? FindInstalled(string repo) => repo == Port.Repo ? Port : null;
        internal LauncherSettings WithIsolatedParameters(string repo) => this;
    }

    internal static class LauncherRepositoryInstall
    {
        internal static bool Same(string left, string right) => left == right;
    }

    internal static class LauncherLaunch
    {
        internal static InstalledPort? PlanFor(object? contract, LauncherSettings owner, InstalledPort installed,
            object? adapter, object? catalog, bool preview, out string? error)
        {
            error = null;
            return installed;
        }
    }

    internal sealed class LauncherUpdateCoordinator
    {
        internal Task<IDisposable> AcquireRepoWriteLockAsync(string repo, CancellationToken token) =>
            Task.FromResult<IDisposable>(new MemoryStream());
    }
}

namespace LauncherVI
{
    using LauncherVI.Engine;

    internal sealed class ModuleLifetime
    {
        internal CancellationToken Token => default;
        internal Task Latest { get; private set; } = Task.CompletedTask;
        internal Task RunAsync(string name, Func<Task> work) => Latest = work();
        internal Task CancelOwnedAsync(string name, ref CancellationTokenSource? source)
        {
            var previous = source;
            source = null;
            previous?.Cancel();
            previous?.Dispose();
            return Task.CompletedTask;
        }
    }

    internal sealed class WindowNetwork
    {
        internal bool ManualOffline { get; set; }
        internal CancellationToken NetworkToken { get; set; }
    }

    internal sealed record WindowSettings(Func<LauncherSettings> Read)
    {
        internal LauncherSettings Current => Read();
    }

    internal sealed record RepositoryAccess
    {
        internal RepositoryAccess? Current => null;
        internal RepositoryAccess Find(string repo) => this;
        internal RepositoryAccess[] Versions => [];
        internal string Name => "";
        internal object? AdapterFor(string repo) => null;
    }

    internal static class LaunchRequest
    {
        internal static string? Deployment(InstalledPort port, string wanted) =>
            wanted.Length == 0 || port.Version == wanted ? null : "switch";
    }

    internal enum MultiplayerEnvironmentIssue
    {
        None, GameMissing, SixMMissing, BuildMismatch, LegacyConflict, SixMInvalid, Inaccessible, ExtraMods
    }

    internal sealed record MultiplayerEnvironmentResult(MultiplayerEnvironmentIssue Issue, int? Build = null)
    {
        internal bool IsReady => Issue == MultiplayerEnvironmentIssue.None;
    }

    internal static class MultiplayerEnvironment
    {
        internal static Func<bool, bool, MultiplayerEnvironmentResult>? OnInspect { get; set; }
        internal static MultiplayerEnvironmentResult Observed { get; set; } = new(MultiplayerEnvironmentIssue.None, 214);
        internal static MultiplayerEnvironmentResult Inspect(string exe, bool ursa, CancellationToken token, int[]? allowed,
            bool fairPlay = false)
        {
            token.ThrowIfCancellationRequested();
            return OnInspect?.Invoke(ursa, fairPlay) ?? Observed;
        }
    }
}
