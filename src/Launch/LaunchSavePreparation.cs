using LauncherVI.Engine;

namespace LauncherVI;

internal readonly record struct LaunchSavePreparation(bool ProfileUnavailable, SaveOperationResult? Failure)
{
    internal bool CanSkip => Failure?.FailureOperation is "SaveConflict" or "SaveSourceMissing" or "SaveInvalid";

    // Preview gets an isolated plan. At launch, mutate only the plan passed to the game.
    internal static string? Route(int profile, Dictionary<string, string> environment, string executable)
    {
        if (profile == 0) return LauncherSaves.ResolveRuntimeSavesDir(environment, LauncherPaths.DataDir);
        string home = LauncherSaves.ProfileHome(LauncherSaves.ProfilesDir, profile);
        if (!LauncherSaves.RouteProfile(environment, home, LauncherVersionContract.PortEnvPrefix(executable)))
            return null;
        string runtime = LauncherSaves.ResolveRuntimeSavesDir(environment, LauncherPaths.DataDir);
        return StringComparer.OrdinalIgnoreCase.Equals(runtime, LauncherSaves.ProfileSaves(home)) ? runtime : null;
    }

    internal static LaunchSavePreparation Apply(LauncherSettings settings, string repo,
        Dictionary<string, string> environment, string executable, Func<bool> persist,
        Action<string> log, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string slot = LauncherSaves.ActiveSlotFor(settings, repo);
        int profile = settings.Saves.Profile;
        string? directory = Route(profile, environment, executable);
        if (directory is null) return new(true, null);

        token.ThrowIfCancellationRequested();
        // Choosing a slot is not consent to replace progress in another runtime directory.
        var pending = LauncherSaves.ApplyPendingSlot(settings, repo, directory, persist, createOnly: true);
        if (pending is { Ok: false }) return new(false, pending);
        if (pending is not null)
            log($"已从选中的来源同步存档：{slot} → {directory}");
        else if (profile == 0)
        {
            token.ThrowIfCancellationRequested();
            if (LauncherSaves.TryMigrateLegacySlot(settings, repo, directory, null))
                log($"已同步存档：{slot} → {directory}");
        }
        return default;
    }
}
