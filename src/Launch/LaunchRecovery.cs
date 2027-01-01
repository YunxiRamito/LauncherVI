using LauncherVI.Engine;

namespace LauncherVI;

internal sealed class LaunchRecovery(Func<ModTargetBuild, KnownGoodRun.Mod[]?> readMods)
{
    internal Task<bool> CanCompareAsync(string? repo, CancellationToken token) =>
        string.IsNullOrEmpty(repo) || repo == LauncherLocalRepository.Id
            ? Task.FromResult(false)
            : KnownGoodRun.ProbeAsync(() => KnownGoodRun.Exists(LauncherPaths.DataDir, repo), token);

    internal async Task<RecoveryReview?> ReviewAsync(LauncherSettings settings, InstalledPort installed,
        Func<InstalledPort, PortLaunchProfile?> resolve, Func<bool> current, CancellationToken token)
    {
        string repo = installed.Repo;
        var prior = await Task.Run(() => KnownGoodRun.Read(LauncherPaths.DataDir, repo), token).WaitAsync(token);
        if (prior is null || !current()) return null;
        var profile = resolve(installed);
        var now = await CaptureAsync(settings, installed, profile).WaitAsync(token);
        if (!current()) return null;
        return RecoveryReview.Compare(prior, now ?? throw new InvalidOperationException(), profile, installed.PortDir);
    }

    internal async Task<KnownGoodRun?> CaptureAsync(LauncherSettings settings, InstalledPort installed,
        PortLaunchProfile? profile)
    {
        try
        {
            // Copy the fields owned by the UI before starting any background work.
            var started = DateTimeOffset.UtcNow;
            var build = new ModTargetBuild(installed.Repo, installed.Version, "", installed.PortDir);
            var classic = LaunchTrial.ReadClassic(settings.EffectiveParamsFor(build.Repo));
            var choices = new Dictionary<string, string>(settings.PortProfileValuesFor(build.Repo),
                StringComparer.OrdinalIgnoreCase);
            return await Task.Run(() =>
            {
                var graphics = profile is null ? classic : LaunchTrial.ReadPicture(profile, choices, build.Directory);
                return new KnownGoodRun(build.Repo, build.Version, profile?.Id ?? LaunchTrial.Classic,
                    graphics, readMods(build), started, 0);
            }).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            // Recovery is advisory. Failure must not interfere with starting the game.
            LauncherLog.Write("launch", $"Recovery capture skipped ({e.GetType().Name})");
            return null;
        }
    }

    internal static async Task CompleteAsync(Task<KnownGoodRun?>? capture, int code, double? seconds,
        bool forced, bool safe)
    {
        if (!KnownGoodRun.Qualifies(capture != null, code, seconds, forced, safe)) return;
        try
        {
            if (await capture!.ConfigureAwait(false) is { } candidate)
                await Task.Run(() => (candidate with { Seconds = (int)seconds!.Value }).Save(LauncherPaths.DataDir))
                    .ConfigureAwait(false);
        }
        catch (Exception e)
        {
            LauncherLog.Write("launch", $"Recovery write skipped ({e.GetType().Name})");
        }
    }
}
