using System.Net.Http;
using LauncherVI.Engine;
using LauncherVI.Updates;

namespace LauncherVI;

internal static class UpdateMaintenance
{
    internal static bool ConfigureFeed()
    {
        var trust = UpdateTrustConfiguration.Compiled;
        if (!trust.IsConfigured)
        {
            LauncherLog.Write("update", "内置更新信任材料为空（IsConfigured=false），更新页按「未配置」处理");
            return false;
        }
        LauncherLog.Write("update", $"更新信任材料已载入：channel={trust.Channel} feeds={trust.FeedUris.Count} [{string.Join(", ", trust.FeedUris.Select(uri => uri.Host))}]");
        return true;
    }

    internal static async Task<bool> PromoteAsync(bool healthProbe, Func<bool> crashed, CancellationToken token)
    {
        string? install = UpdateWatchdog.TryGetCurrentInstallDirectory();
        if (install is null || (!healthProbe &&
            UpdateWatchdog.TryReadPendingUpdateForVersion(install, LauncherBuildInfo.Version) is null))
            return false;

        await Task.Delay(UpdateWatchdog.GetPromotionDelay(), token).ConfigureAwait(false);
        if (!await UpdatePromotion.TryAsync(healthProbe, crashed, () =>
            UpdateWatchdog.TryPromotePendingUpdate(install, LauncherBuildInfo.Version,
                message => LauncherLog.Warn("update", message)), token).ConfigureAwait(false)) return false;
        LauncherLog.Write("update", "新版本已稳定运行并通过启动观察期");
        return true;
    }

    internal static async Task ReclaimAsync(Func<string?> currentPackage, CancellationToken cancellationToken)
    {
        try
        {
            // Do not contend with the health handshake or make startup wait on disk I/O.
            await Task.Delay(TimeSpan.FromMinutes(1), cancellationToken).ConfigureAwait(false);
            UpdateHelperLauncher.CleanupPreviousRuns();
            if (!UpdateStaging.HasCustomUpdateRoot() && UpdateStaging.DefaultUpdateStagingDirectory() is { } staging)
                UpdatePackageCleanup.CleanupExpired(staging, currentPackage(), cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
    }

    internal static async Task FlushPendingCrashReportsAsync(Func<HttpClient> createClient, CancellationToken token)
    {
        string? installDir = UpdateWatchdog.TryGetCurrentInstallDirectory();
        string? runtimeCrashQueueDir = installDir is not null
            ? UpdateWatchdog.GetCrashQueueDirectory(installDir)
            : null;
        token.ThrowIfCancellationRequested();
        using var http = createClient();
        await LauncherCrashReporter.FlushPendingReportsAsync(runtimeCrashQueueDir, http, token)
            .ConfigureAwait(false);
    }

}
