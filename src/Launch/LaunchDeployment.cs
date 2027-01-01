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
        CancellationToken token)
    {
        var downloader = new RepositoryDownloader(LauncherHttpAccess.Client);
        RepositoryInstallResult result;
        bool deploymentCancelled = false;
        InstalledBuild? local;
        InstalledPort? registered = null;
        void Register(InstalledBuild build, CancellationToken selectionToken) =>
            registered = repositories.Registration.Commit(build, select: true, resetExtras: true,
                selectionCancellation: selectionToken, expectedSelection: selection);
        using (await updateCoordinator.AcquireRepoWriteLockAsync(repo, token))
        {
            local = await LauncherRepositoryInstall.FindVerifiedLocalAsync(repositories.Current, settingsSession.Current,
                repo, wanted, token).ConfigureAwait(true);
            token.ThrowIfCancellationRequested();
            if (local is not null) Register(local, token);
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
            var combinedProgress = new Progress<(long Received, long Total)>(p =>
            {
                coordTask.ReportBytes(p.Received, p.Total);
                progress.Report(p);
            });
            try
            {
                result = await LauncherRepositoryInstall
                    .InstallAsync(settingsSession.Read, updateCoordinator.AcquireRepoWriteLockAsync,
                        catalog, settings, downloader, repo, wanted, accessToken(),
                        combinedProgress, coordCts.Token, download, deferMods: true,
                        acquireWriteLock: () =>
                        {
                            coordTask.ReportStatus(text.Get("updatesInstalling"));
                            return updateCoordinator.AcquireRepoWriteLockAsync(repo, coordCts.Token);
                        }, commitSettings: build => Register(build, coordCts.Token))
                    .ConfigureAwait(true);
                coordTask.Complete(result.Ok, result.Ok ? text.Get("updatesDone") : result.Message);
                deploymentCancelled = coordTask.Token.IsCancellationRequested;
            }
            catch (OperationCanceledException) when (coordTask.Token.IsCancellationRequested && !token.IsCancellationRequested)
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
