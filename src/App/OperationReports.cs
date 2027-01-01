using System.IO;
using System.Net.Http;
using LauncherVI.Engine;

namespace LauncherVI;

internal sealed class OperationReports(ModuleLifetime lifetime, Func<LauncherSettings> settings,
    Func<RepositoryCatalog?> catalog, Func<HttpClient> createClient)
{
    // Use a separate, bounded queue so a broken download cannot evict a process crash.
    private readonly SemaphoreSlim FailureFlush = new(1, 1);
    private readonly object FailureWrite = new();
    private static string FailureQueue => Path.Combine(LauncherPaths.CrashQueueDir, "operations");

    internal void ReportLaunchFailure(string stage, string? detail = null, Exception? error = null,
        int? exitCode = null, string? repo = null, string? operation = null, double? elapsedSeconds = null,
        LauncherNativeFault? nativeExit = null, string? runVersion = null, RepositoryDownloadTrace? download = null)
    {
        try
        {
            var known = catalog()?.Repositories.FirstOrDefault(
                r => string.Equals(r.Repo, repo, StringComparison.OrdinalIgnoreCase));
            string? installed = known is null ? null : runVersion ?? settings().FindInstalled(known.Repo)?.Version;
            string locale = settings().Ui.Language ?? "";
            var context = download is null || known is null ? null : new CrashOperation(
                TargetVersion: download.TargetVersion, TargetBuild: download.TargetBuild, AssetId: download.AssetId,
                DownloadSource: download.CancelledFallbackByUser ? "cc" : download.Source,
                FallbackResult: download.Fallback, UserCancelled: download.CancelledFallbackByUser);
            var report = LauncherFailureReport.Create(stage, detail, error, exitCode, known?.Repo, operation, elapsedSeconds, installed, context);
            if (report is null || !report.ShouldQueue(Environment.TickCount64)) return;
            _ = lifetime.RunAsync("operation.write", () => Task.Run(async () =>
            {
                try
                {
                    var fault = stage == "launch-early-exit" && known is not null && nativeExit is { } identity
                        ? await identity.FindAsync().ConfigureAwait(false) : null;
                    lock (FailureWrite)
                        if (report.Write(LauncherBuildInfo.Version, FailureQueue, locale, fault) is null) return;
                    await FlushOperationReportsAsync(lifetime.Token).ConfigureAwait(false);
                }
                catch (Exception ex) { System.Diagnostics.Trace.TraceWarning("Operation receipt: " + ex.GetType().Name); }
            }));
        }
        catch (Exception ex) { System.Diagnostics.Trace.TraceWarning("Operation context: " + ex.GetType().Name); }
    }

    internal void FlushPending()
    {
        _ = lifetime.RunBackgroundAsync("crash-report", token => UpdateMaintenance.FlushPendingCrashReportsAsync(createClient, token));
        _ = lifetime.RunBackgroundAsync("operation-report", FlushOperationReportsAsync);
    }

    internal async Task FlushOperationReportsAsync(CancellationToken cancellation)
    {
        if (!Directory.Exists(FailureQueue) || !await FailureFlush.WaitAsync(0, cancellation).ConfigureAwait(false)) return;
        try
        {
            cancellation.ThrowIfCancellationRequested();
            using var http = createClient();
            await LauncherCrashReporter.FlushPendingReportsAsync([FailureQueue], null, http, cancellation)
                .ConfigureAwait(false);
        }
        finally { FailureFlush.Release(); }
    }
}
