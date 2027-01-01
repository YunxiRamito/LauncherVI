using LauncherVI.Engine;

namespace LauncherVI;

internal sealed record RecoveryReview(KnownGoodRun Prior, KnownGoodRun Now, List<RecoveryReview.Change> Changes,
    LaunchTrial? Trial)
{
    internal sealed record Change(string Key, PortProfileOption? Option, string? Before, string? After, bool Usable);

    internal static RecoveryReview Compare(KnownGoodRun prior, KnownGoodRun now, PortLaunchProfile? profile, string directory)
    {
        var changes = new List<Change>();
        var compatible = new Dictionary<string, string>();
        foreach (var key in prior.Graphics.Keys.Union(now.Graphics.Keys).Order(StringComparer.Ordinal))
        {
            var before = prior.Graphics.GetValueOrDefault(key);
            var after = now.Graphics.GetValueOrDefault(key);
            if (before == after) continue;
            var option = profile?.AllOptions().FirstOrDefault(o => o.Key == key);
            bool usable = prior.Repo == now.Repo && prior.Profile == now.Profile &&
                now.Profile == (profile?.Id ?? LaunchTrial.Classic) && before is not null && (profile is null
                ? LaunchTrial.ValidClassic(key, before)
                : option is not null && LaunchTrial.CanApply(profile, option, before));
            if (usable) compatible[key] = before!;
            changes.Add(new(key, option, before, after, usable));
        }
        return new(prior, now, changes, compatible.Count == 0 ? null :
            new LaunchTrial(now.Repo, now.Version, now.Profile, compatible) { ExpectedDirectory = directory });
    }
}

internal sealed record RecoveryTarget(string Repo, string Version, string Directory)
{
    internal bool Matches(InstalledPort? port) => port != null &&
        (Repo, Version, Directory) == (port.Repo, port.Version, port.PortDir);
}
