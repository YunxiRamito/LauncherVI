using System.IO;
using LauncherVI.Engine;

namespace LauncherVI;

internal sealed class PortUpdateBatch(OperationReports reports, LauncherPortOperation ports, LauncherUpdateCoordinator coordinator,
    LauncherJobManager jobs, LauncherRepositoryRegistration registration, Func<string, string> text,
    Action<string> log, Func<bool> current, Func<bool> available, Func<bool> automaticAllowed)
{
    internal readonly record struct Outcome(UpdateCheckResult? Result, string? Skipped, bool Busy = false);

    internal async Task<Outcome> ApplyAsync(IReadOnlyList<string> repos, UpdateCheckResult? pending,
        bool silent, CancellationToken cancellation, Action<int, int, string> report,
        Action<LauncherJob, string, ModMigrationSummary> migration,
        Func<LauncherJob, InstalledPort, string, CancellationToken, InstalledBuild, Task<bool>> extras)
    {
        cancellation.ThrowIfCancellationRequested();
        using var updateLease = ports.TryEnterUpdate();
        if (updateLease is null || !current() || !available())
        {
            return new(null, null, Busy: true);
        }

        // Snapshot all targets before the first await, including later rows of Apply All.
        var targets = PortUpdateOperations.Snapshot(repos, coordinator.IsRepoUpdating,
            repo => pending?.Updates.FirstOrDefault(item => LauncherRepositoryInstall.Same(item.Repo, repo))?.LatestVersion);
        if (targets.Length == 0) return default;
        string? skippedReason = null;
        int done = 0;
        using var cacheBatch = DownloadPackageCache.BeginBatch();

        var tasks = targets.Select(async target =>
        {
            var (repo, targetVersion) = target;
            string repoLabel = repo.Contains('/') ? repo.Split('/')[^1] : repo;
            using var taskHandle = coordinator.Track("repo", repoLabel, targetVersion ?? string.Empty, repo);
            using var downloadScope = taskHandle.BindDownload();
            taskHandle.ReportQueued(text("updatesQueued"));
            IDisposable? slot = null;
            LauncherJob? job = null;
            LauncherJobState state = LauncherJobState.Failed;
            PortUpdateResult? outcome = null;
            string? failure = null;
            var download = new RepositoryDownloadTrace(targetVersion);
            using var taskCts = CancellationTokenSource.CreateLinkedTokenSource(cancellation, taskHandle.Token);
            try
            {
                slot = await coordinator.AcquireSlotAsync(taskCts.Token).ConfigureAwait(true);
                taskCts.Token.ThrowIfCancellationRequested();
                if (!current() || !available() || (silent && !automaticAllowed()))
                {
                    taskHandle.Cancelled(text("consoleStateCancelled"));
                    return;
                }

                job = jobs.Start("update", repo, repo);
                taskHandle.ReportStatus(text("workshopDownloading"));
                var progress = new Progress<(long Received, long Total)>(p => taskHandle.ReportBytes(p.Received, p.Total));
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(taskCts.Token, job.Token);
                RepositoryUpgradeCleanup? previous = null;
                outcome = await LauncherUpdates.ApplyAsync(registration,
                    job, repo, targetVersion, linked.Token, download, deferMods: !silent,
                    reportMigration: summary => migration(job, repo, summary),
                    progress: progress,
                    beforeRegister: (settings, catalog, build) =>
                    {
                        try { previous = RepositoryUpgradeCleanup.Capture(settings, catalog, build); }
                        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                        {
                            job.Log("无法核实旧版本，已跳过清理提示。", "warn");
                        }
                    },
                    acquireWriteLock: () =>
                    {
                        taskHandle.ReportStatus(text("updatesInstalling"));
                        // The download is still private. Cancellation is safe until publication.
                        return coordinator.AcquireRepoWriteLockAsync(repo, linked.Token);
                    }).ConfigureAwait(true);

                // Component downloads acquire their own slots, even with a limit of one.
                slot?.Dispose();
                slot = null;
                linked.Token.ThrowIfCancellationRequested();
                if (!silent && outcome is { Port: { } port, Build: { } build }
                    && LauncherWorkshopRegistry.SameNormalizedPath(build.Directory, port.PortDir))
                {
                    if (!await extras(job, port, repo, linked.Token, build))
                    {
                        state = LauncherJobState.Cancelled;
                        taskHandle.Cancelled(text("consoleStateCancelled"));
                        return;
                    }
                }
                linked.Token.ThrowIfCancellationRequested();
                if (outcome.Ok)
                {
                    if (previous != null && current() && previous.IsCurrent(registration.ReadSettings()) &&
                        !registration.CommitUpdateCheck(draft =>
                        {
                            if (!previous.IsCurrent(draft)) return false;
                            var profile = new Dictionary<string, string>(draft.LaunchProfileFor(repo), StringComparer.OrdinalIgnoreCase)
                            {
                                [RepositoryExtras.PreviousBuildKey] = previous.Token,
                            };
                            draft.SaveLaunchProfile(repo, profile);
                            return true;
                        }, (live, draft) => live.SaveLaunchProfile(repo, draft.LaunchProfileFor(repo))))
                        job.Log("未能保存旧版本清理提示，已保留旧版。", "warn");
                    state = LauncherJobState.Done;
                    taskHandle.Complete(true, text("updatesDone"));
                }
                else
                {
                    failure = string.Format(text("portUpdateFailed"), outcome.Error ?? string.Empty);
                    taskHandle.Complete(false, outcome.Error ?? text("updatesActionFailed"));
                    if (outcome.Skipped)
                        Interlocked.CompareExchange(ref skippedReason, outcome.Error, null);
                    else if (current())
                        reports.ReportLaunchFailure("deploy-update", outcome.Error, repo: repo,
                            operation: silent ? "Automatic" : "Manual", elapsedSeconds: (DateTime.UtcNow - job.StartedAt).TotalSeconds, download: download);
                }
            }
            catch (OperationCanceledException) when (taskCts.IsCancellationRequested || cancellation.IsCancellationRequested || job?.Token.IsCancellationRequested == true)
            {
                state = LauncherJobState.Cancelled;
                taskHandle.Cancelled(text("consoleStateCancelled"));
            }
            catch (Exception error)
            {
                failure = error.Message;
                taskHandle.Complete(false, error.Message);
                if (current() && !cancellation.IsCancellationRequested && job?.Token.IsCancellationRequested != true)
                    reports.ReportLaunchFailure("deploy-update", error: error, repo: repo,
                        operation: error is OperationCanceledException ? "Timeout" : silent ? "Automatic" : "Manual",
                        elapsedSeconds: job is null ? 0 : (DateTime.UtcNow - job.StartedAt).TotalSeconds, download: download);
                log($"{repo} 更新失败：{error.Message}");
            }
            finally
            {
                try { job?.Finish(state, result: outcome?.Port, error: failure); }
                finally { slot?.Dispose(); }
                int finished = Interlocked.Increment(ref done);
                string note = string.Format(text("portUpdateWorking"), finished, targets.Length, repo);
                if (current() && !cancellation.IsCancellationRequested)
                    report(targets.Length, finished, note);
            }
        }).ToArray();

        await Task.WhenAll(tasks).ConfigureAwait(true);

        bool CanRefresh() => !cancellation.IsCancellationRequested && current() &&
            (!silent || (available() && automaticAllowed()));
        if (!CanRefresh()) return default;

        // Re-check so the list reflects what actually changed.
        var result = await LauncherUpdates.CheckAsync(registration, cancellation, log)
            .ConfigureAwait(true);
        return CanRefresh() ? new(result, skippedReason) : default;
    }
}
