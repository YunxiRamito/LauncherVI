using System.IO;

namespace LauncherVI.Engine;

internal static class ManagedExtraRequest
{
    internal static ManagedExtraPlan? Select(string? repo, string customId, string? savedRepo,
        string? pickerRepo, string? build, string? catalogHash, string? sourceOverride,
        Func<string, InstalledPort?> installedFor, Func<string, string, RepositoryVersion?> versionFor,
        Func<InstalledPort, RepositoryVersion, VersionContractContext> context)
    {
        if (repo is not { Length: > 0 } || repo == customId || repo != savedRepo || repo != pickerRepo ||
            catalogHash is not { Length: 64 } || !string.IsNullOrWhiteSpace(sourceOverride) ||
            installedFor(repo) is not { } installed || installed.Repo != repo || installed.Version != build ||
            versionFor(repo, installed.Version) is not { Retired: false } version) return null;

        return ManagedExtraInstaller.Plan(installed, version, context(installed, version), "mingw-runtime");
    }

    internal static async Task<string> RunAsync(LauncherPortOperation ports, string repo, string build,
        string extraId, Func<bool> busy, Func<bool> active, Func<ManagedExtraPlan?> selected,
        Func<(string Root, string? File)> location, Func<Task<(string? Directory, string? File)>> verify,
        Func<ManagedExtraPlan, Func<bool>, CancellationToken, Task<bool>> confirm,
        Func<ManagedExtraPlan, Func<ManagedExtraPlan?>, CancellationToken, Task<ManagedExtraResult>> install,
        Action<ManagedExtraPlan> remember, Action quota, CancellationToken token)
    {
        if (token.IsCancellationRequested || !active()) return "cancelled";
        using var operation = ports.TryEnter();
        if (operation is null || busy()) return "busy";
        var plan = selected();
        if (plan is null || (plan.Repo, plan.Version, plan.ExtraId) != (repo, build, extraId))
            return "target_changed";

        ManagedExtraPlan? Current() => !token.IsCancellationRequested && active() ? selected() : null;
        bool Matches() => Current()?.Identity == plan.Identity;
        var (root, file) = location();
        if (file is null || !LauncherPaths.TryResolveFileInside(root, Path.Combine(plan.Target, file),
            out string executable)) return "target_changed";

        // Keep the executable pinned through verification, user approval and rollback.
        using var pin = File.OpenRead(executable);
        var local = await verify();
        if (token.IsCancellationRequested || !active()) return "cancelled";
        if (!string.Equals(local.Directory, plan.Target, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(local.File, file, StringComparison.OrdinalIgnoreCase) || !Matches())
            return "target_changed";
        if (!await confirm(plan, Matches, token) || token.IsCancellationRequested || !active()) return "cancelled";
        if (!Matches()) return "target_changed";

        var result = await install(plan, Current, token);
        if (result == ManagedExtraResult.Changed) return "target_changed";
        if (result == ManagedExtraResult.MirrorQuota && Matches()) quota();
        if (result is ManagedExtraResult.MirrorQuota or ManagedExtraResult.Failed) return "install_failed";
        try { if (Matches()) remember(plan); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            LauncherLog.Write("ai", "install_extra: state_save_failed");
        }
        return result == ManagedExtraResult.AlreadyInstalled ? "unchanged" : "completed";
    }
}
