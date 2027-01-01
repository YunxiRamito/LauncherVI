using LauncherVI.Engine;

namespace LauncherVI;

internal readonly record struct LaunchTarget(string Repo, string Version, string Directory, string Executable,
    string DeployedAt, string Commit)
{
    internal static LaunchTarget From(InstalledPort port) =>
        new(port.Repo, port.Version, port.PortDir, port.Exe, port.DeployedAt, port.BuildCommit);

    internal static Func<bool> Watch(InstalledPort port, Func<LauncherSettings> read)
    {
        var owner = read();
        var target = From(port);
        var registered = owner.FindInstalled(target.Repo);
        LaunchTarget? previous = registered == null ? null : From(registered);
        return () => ReferenceEquals(owner, read()) && target.Matches(port) &&
            (previous is { } original ? original.Matches(owner.FindInstalled(target.Repo))
                : owner.FindInstalled(target.Repo) == null);
    }

    internal bool Matches(InstalledPort? port) => port != null && this == From(port);
}
