using System.IO;
using LauncherVI.Engine;

namespace LauncherVI;

// Capture the user's selection before navigation or any async policy checks. A join
// must never turn into an install, a different port, or a custom executable launch.
internal sealed record MultiplayerLaunch(MultiplayerServer Server, string ExpectedExe,
    string Repo, string Version, string PortDir)
{
    internal bool Matches(string? selectedRepo, string selectedVersion, InstalledPort? current) =>
        Server.Compatible(Repo) && MultiplayerServer.IsValidAddress(Server.Address) &&
        (!Server.IsOfficial || Server.Listing?.IsUrsa == true) &&
        string.Equals(selectedRepo, Repo, StringComparison.OrdinalIgnoreCase) &&
        (selectedVersion.Length == 0 || LauncherRepositoryInstall.Same(selectedVersion, Version)) &&
        current is not null && string.Equals(current.Repo, Repo, StringComparison.OrdinalIgnoreCase) &&
        LauncherRepositoryInstall.Same(current.Version, Version) &&
        string.Equals(current.PortDir, PortDir, StringComparison.OrdinalIgnoreCase);

    internal bool MatchesExecutable(string exe) =>
        Path.IsPathFullyQualified(exe) && string.Equals(exe, ExpectedExe, StringComparison.OrdinalIgnoreCase);

    internal Task<bool> CheckFilesAsync(string exe, CancellationToken token) =>
        Task.Run(() => MatchesExecutable(exe) && MultiplayerEnvironment.Inspect(exe, Server.RequiresUrsa, token, Server.Listing?.Builds).IsReady,
            token);
}
