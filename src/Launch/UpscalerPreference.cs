using LauncherVI.Engine;

namespace LauncherVI;

internal static class UpscalerPreference
{
    internal static Func<bool> Capture(WindowSettings access, Rdna4UpscalerCrashFix fix)
    {
        var owner = access.Current;
        var repo = fix.Repo.Trim();
        const string key = LauncherLarpLaunch.DisableUpscalerProfileKey;
        bool profile = fix.Profile?.FindOption(key) != null;
        (string?, bool) State(LauncherSettings settings) =>
            (settings.LaunchProfileFor(repo).GetValueOrDefault(key),
             settings.Launch.Rdna4DisableUpscalerRepos.Contains(repo));
        var expected = State(owner);
        bool Apply(LauncherSettings settings) => LauncherLarpLaunch.EnableUpscalerOffWorkaround(
            settings.Ui.LaunchProfiles, settings.Launch.Rdna4DisableUpscalerRepos, repo, fix.Profile);

        return () => access.TryCommit(draft =>
            ReferenceEquals(owner, access.Current) && State(owner) == expected && State(draft) == expected &&
            (profile || expected.Item2 || draft.Launch.Rdna4DisableUpscalerRepos.Count < 128) && Apply(draft),
            (live, _) => Apply(live));
    }
}
