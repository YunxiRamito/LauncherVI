using System.IO;

namespace LauncherVI.Engine;

/// <summary>Commit the active port and its dependent flags without replacing unrelated settings.</summary>
internal static class LauncherRepositoryRegistration
{
    internal static async Task<InstalledPort?> VerifyCurrentAsync(RepositoryCatalog? catalog,
        InstalledPort current, string repo, string version, CancellationToken cancellation)
    {
        using var write = await LauncherRuntime.UpdateCoordinator.AcquireRepoWriteLockAsync(repo, cancellation);
        var verified = await LauncherRepositoryInstall.FindVerifiedLocalAsync(catalog, LauncherRuntime.Settings,
            repo, version, cancellation).ConfigureAwait(false);
        cancellation.ThrowIfCancellationRequested();
        if (verified is null) return null;
        return LauncherRepositoryInstall.Same(current.Version, verified.Version)
            && LauncherRepositoryInstall.Same(current.PortDir, verified.Directory)
            && LauncherRepositoryInstall.Same(current.Exe, verified.FileName)
            && LauncherRepositoryInstall.Same(current.Source, verified.Source)
            ? current : Commit(verified, resetShaders: false);
    }

    internal static bool TryMarkCache(InstalledPort port, LauncherSettings settings, bool unsupported)
    {
        string repo = port.Repo;
        return LauncherSettingsStore.TryCommit(draft =>
        {
            if (draft.FindInstalled(repo) is not { } current || current.Version != port.Version ||
                current.PortDir != port.PortDir || draft.EffectiveShaderDir != settings.EffectiveShaderDir ||
                draft.Precompile.CacheMode != settings.Precompile.CacheMode) return false;
            if (unsupported) draft.MarkPrecompileUnsupported(repo, port.Version);
            else draft.MarkShaderCompiled(repo, port.Version);
            return true;
        }, (live, draft) =>
        {
            if (unsupported) live.Precompile.Unsupported[repo] = draft.Precompile.Unsupported[repo];
            else live.Precompile.Compiled[repo] = draft.Precompile.Compiled[repo];
        });
    }

    // Callers hold the repository write lease. Adopted executables were verified
    // in place by FindVerifiedLocalAsync and need never move into the deployment root.
    internal static InstalledPort Commit(InstalledBuild build, bool select = false, bool resetExtras = false,
        bool resetShaders = true, CancellationToken selectionCancellation = default)
    {
        if (string.IsNullOrWhiteSpace(build.Repo) || string.IsNullOrWhiteSpace(build.Version) ||
            !Path.IsPathFullyQualified(build.Directory))
            throw new IOException("仓库、版本或安装目录无效，无法完成登记");
        var adapter = LauncherRuntime.AdapterFor(build.Repo);
        InstalledPort? port = null;
        if (!LauncherSettingsStore.TryCommit(draft =>
        {
            if (!LauncherRepositoryInstall.Same(build.Source, "adopt") &&
                !LauncherRepositoryInstall.Same(draft.RepoDirFor(build.Repo, build.Version, build.BuildId),
                    build.Directory)) return false;
            port = LauncherRuntime.RegisterInstalledPort(draft, build.Repo, build, adapter);
            if (resetShaders) draft.ForgetShaderCompiled(build.Repo);
            if (resetExtras)
            {
                var profile = new Dictionary<string, string>(draft.LaunchProfileFor(build.Repo), StringComparer.OrdinalIgnoreCase);
                if (RepositoryExtras.RemoveExtraStates(profile)) draft.SaveLaunchProfile(build.Repo, profile);
            }
            // A late cancellation may suppress selection, never registration. Use the same
            // decision for the persisted draft and its in-memory publication.
            select = select && !selectionCancellation.IsCancellationRequested;
            if (select)
            {
                draft.Ui.SelectedRepo = build.Repo;
                draft.Ui.SelectedVersion = build.Version;
            }
            return true;
        }, (live, draft) =>
        {
            live.Installed[build.Repo] = draft.Installed[build.Repo];
            if (resetShaders) live.ForgetShaderCompiled(build.Repo);
            if (resetExtras) live.SaveLaunchProfile(build.Repo, draft.LaunchProfileFor(build.Repo));
            if (select)
            {
                live.Ui.SelectedRepo = draft.Ui.SelectedRepo;
                live.Ui.SelectedVersion = draft.Ui.SelectedVersion;
            }
        }))
            throw new IOException("请重新加载设置并重试登记");
        return port!;
    }
}
