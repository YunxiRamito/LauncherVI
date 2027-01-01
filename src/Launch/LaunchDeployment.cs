using System.IO;
using System.Net.Http;
using LauncherVI.Engine;

namespace LauncherVI;

internal sealed record LaunchDeployment(RepositoryInstallResult Result, InstalledPort? Registered,
    bool Local, bool Cancelled)
{
    internal static async Task<LaunchDeployment?> InstallAsync(LauncherJob job, string repo, string wanted,
        LauncherSettings settings, (string Repo, string Version) selection, WindowSettings settingsSession, RepositoryAccess repositories,
        LauncherUpdateCoordinator updateCoordinator, LauncherText text, RepositoryDownloadTrace download,
        RepositoryProgress progress, Func<string?> accessToken, Func<IDisposable> beginBatch,
        Action<string> onDownload, Func<Exception, Task> catalogFailure, Action<Exception> timeout,
        CancellationToken token, bool select, Func<bool> current)
    {
        var downloader = new RepositoryDownloader(LauncherHttpAccess.Client);
        RepositoryInstallResult result;
        bool deploymentCancelled = false;
        InstalledBuild? local;
        InstalledPort? registered = null;
        LaunchTarget? RegisteredTarget(LauncherSettings state) =>
            state.FindInstalled(repo) is { } port ? LaunchTarget.From(port) : null;
        var priorTarget = RegisteredTarget(settings);
        // PublishAsync calls this under the repository lease and again just before moving files.
        // The worker can check the registration snapshot, but must never read the window.
        LauncherSettings ReadForPublication()
        {
            var live = settingsSession.Current;
            if (!select && (!ReferenceEquals(settings, live) || RegisteredTarget(live) != priorTarget))
                throw new LaunchSupersededException(token);
            return live;
        }
        void Register(InstalledBuild build, CancellationToken selectionToken) =>
            registered = repositories.Registration.Commit(build, select: select, resetExtras: true,
                selectionCancellation: selectionToken, expectedSelection: selection);
        using (await updateCoordinator.AcquireRepoWriteLockAsync(repo, token))
        {
            local = await LauncherRepositoryInstall.FindVerifiedLocalAsync(repositories.Current, ReadForPublication(),
                repo, wanted, token).ConfigureAwait(true);
            token.ThrowIfCancellationRequested();
            if (!select && !current()) return null;
            if (local is not null)
            {
                if (!select) ReadForPublication();
                Register(local, token);
            }
        }
        if (local is not null)
            result = new RepositoryInstallResult(RepositoryInstallFailure.None, string.Empty, local)
                { Stage = RepositoryInstallStage.SettingsRegistered };
        else
        {
            using var unifiedDeployBatch = beginBatch();
            RepositoryCatalog catalog;
            try
            {
                var prior = repositories.Current;
                catalog = await downloader.FetchCatalogAsync(token, allowOffline: false).ConfigureAwait(true);
                token.ThrowIfCancellationRequested();
                if (!select && !current()) return null;
                repositories.Catalog.TryPublish(prior, catalog);
            }
            catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException
                                              or TaskCanceledException or UnauthorizedAccessException)
            {
                token.ThrowIfCancellationRequested();
                await catalogFailure(error);
                return null;
            }
            string repoLabel = repo.Contains('/') ? repo.Split('/')[^1] : repo;
            using var coordTask = updateCoordinator.Track("repo", repoLabel, wanted ?? string.Empty, repo,
                isUpdate: false, parent: token);
            onDownload(coordTask.Id);
            using var downloadScope = coordTask.BindDownload();
            coordTask.ReportStatus(text.Get("workshopDownloading"));
            using var coordCts = CancellationTokenSource.CreateLinkedTokenSource(token, coordTask.Token);
            var ui = select ? null : TaskScheduler.FromCurrentSynchronizationContext();
            async Task<IDisposable> AcquireForPublicationAsync()
            {
                coordTask.ReportStatus(text.Get("updatesInstalling"));
                var lease = await updateCoordinator.AcquireRepoWriteLockAsync(repo, coordCts.Token).ConfigureAwait(false);
                try
                {
                    if (ui != null && !await Task.Factory.StartNew(current, coordCts.Token,
                        TaskCreationOptions.None, ui).ConfigureAwait(false))
                        throw new LaunchSupersededException(token);
                    return lease;
                }
                catch { lease.Dispose(); throw; }
            }
            var combinedProgress = new Progress<(long Received, long Total)>(p =>
            {
                coordTask.ReportBytes(p.Received, p.Total);
                progress.Report(p);
            });
            try
            {
                result = await LauncherRepositoryInstall
                    .InstallAsync(ReadForPublication, updateCoordinator.AcquireRepoWriteLockAsync,
                        catalog, settings, downloader, repo, wanted, accessToken(),
                        combinedProgress, coordCts.Token, download, deferMods: true,
                        acquireWriteLock: AcquireForPublicationAsync, commitSettings: build => Register(build, coordCts.Token))
                    .ConfigureAwait(true);
                coordTask.Complete(result.Ok, result.Ok ? text.Get("updatesDone") : result.Message);
                deploymentCancelled = coordTask.Token.IsCancellationRequested;
            }
            catch (OperationCanceledException error) when (error is LaunchSupersededException ||
                coordTask.Token.IsCancellationRequested && !token.IsCancellationRequested)
            {
                coordTask.Cancelled(text.Get("consoleStateCancelled"));
                job.Finish(LauncherJobState.Cancelled);
                return null;
            }
            catch (OperationCanceledException error) when (!token.IsCancellationRequested)
            {
                coordTask.Complete(false, error.Message);
                // Preserve the in-flight trace before outer job cleanup loses the asset and route.
                timeout(error);
                throw;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                coordTask.Cancelled(text.Get("consoleStateCancelled"));
                throw;
            }
            catch (Exception error)
            {
                coordTask.Complete(false, error.Message);
                throw;
            }
        }
        return new(result, registered, local is not null, deploymentCancelled);
    }
}
