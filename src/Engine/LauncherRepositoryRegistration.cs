using System.IO;

namespace LauncherVI.Engine;

/// <summary>Commit the active port and its dependent flags without replacing unrelated settings.</summary>
internal sealed class LauncherRepositoryRegistration(
    Func<string, CancellationToken, Task<IDisposable>> acquireWriteLock,
    Func<LauncherSettings> readSettings,
    Func<(string Repo, string Version)[]> installedVersions,
    Func<Func<LauncherSettings, bool>, Action<LauncherSettings, LauncherSettings>, bool> tryCommit,
    Func<string, LauncherAdapter?> adapterFor,
    Func<LauncherSettings, string, InstalledBuild, LauncherAdapter?, InstalledPort> register)
{
    internal (string Repo, string Version)[] InstalledVersions() => installedVersions();
    internal bool CommitUpdateCheck(Func<LauncherSettings, bool> edit, Action<LauncherSettings, LauncherSettings> publish) =>
        tryCommit(edit, publish);

    internal LauncherSettings ReadSettings() => readSettings();

    internal Task<IDisposable> AcquireWriteLock(string repo, CancellationToken token) =>
        acquireWriteLock(repo, token);

    internal async Task<InstalledPort?> VerifyCurrentAsync(RepositoryCatalog? catalog,
        InstalledPort current, string repo, string version, CancellationToken cancellation)
    {
        using var write = await acquireWriteLock(repo, cancellation);
        var verified = await LauncherRepositoryInstall.FindVerifiedLocalAsync(catalog, readSettings(),
            repo, version, cancellation).ConfigureAwait(false);
        cancellation.ThrowIfCancellationRequested();
        if (verified is null) return null;
        return LauncherRepositoryInstall.Same(current.Version, verified.Version)
            && LauncherRepositoryInstall.Same(current.PortDir, verified.Directory)
            && LauncherRepositoryInstall.Same(current.Exe, verified.FileName)
            && LauncherRepositoryInstall.Same(current.Source, verified.Source)
            ? current : Commit(verified, resetShaders: false);
    }

    internal bool TryMarkCache(InstalledPort port, LauncherSettings settings, bool unsupported)
    {
        string repo = port.Repo;
        return tryCommit(draft =>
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
    internal InstalledPort Commit(InstalledBuild build, bool select = false, bool resetExtras = false,
        bool resetShaders = true, CancellationToken selectionCancellation = default,
        (string Repo, string Version)? expectedSelection = null)
    {
        if (string.IsNullOrWhiteSpace(build.Repo) || string.IsNullOrWhiteSpace(build.Version) ||
            !Path.IsPathFullyQualified(build.Directory))
            throw new IOException("仓库、版本或安装目录无效，无法完成登记");
        var adapter = adapterFor(build.Repo);
        InstalledPort? port = null;
        if (!tryCommit(draft =>
        {
            if (!LauncherRepositoryInstall.Same(build.Source, "adopt") &&
                !LauncherRepositoryInstall.Same(draft.RepoDirFor(build.Repo, build.Version, build.BuildId),
                    build.Directory)) return false;
            port = register(draft, build.Repo, build, adapter);
            if (resetShaders) draft.ForgetShaderCompiled(build.Repo);
            if (resetExtras)
            {
                var profile = new Dictionary<string, string>(draft.LaunchProfileFor(build.Repo), StringComparer.OrdinalIgnoreCase);
                if (RepositoryExtras.RemoveExtraStates(profile)) draft.SaveLaunchProfile(build.Repo, profile);
            }
            // A late cancellation may suppress selection, never registration. Use the same
            // decision for the persisted draft and its in-memory publication.
            select = select && !selectionCancellation.IsCancellationRequested;
            if (select && expectedSelection is { } expected)
            {
                var live = readSettings().Ui;
                select = expected == (draft.Ui.SelectedRepo, draft.Ui.SelectedVersion) &&
                    expected == (live.SelectedRepo, live.SelectedVersion);
            }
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
