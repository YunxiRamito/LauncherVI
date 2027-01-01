namespace LauncherVI;

// First run, direct installs and Mod prerequisites use the same verified transfer.
// Only an explicit update supplies the digest of a package the user saw.
internal static class ThemePackageInstall
{
    internal static async Task<LauncherThemePack> RunAsync(LauncherThemeCatalogClient client,
        LauncherThemePackStore store, LauncherThemeCatalogEntry entry, string cache,
        IProgress<LauncherThemeDownloadProgress>? progress, CancellationToken cancellation,
        Func<bool>? current = null, string? upgradeDigest = null)
    {
        var session = OnlineOperation.SessionToken;
        void CheckTarget()
        {
            cancellation.ThrowIfCancellationRequested();
            if (session.IsCancellationRequested || session != OnlineOperation.SessionToken ||
                !client.Owns(entry) || current?.Invoke() == false)
                throw new LauncherThemePackChangedException(entry.Id, cache);
        }

        CheckTarget();
        // Concurrent callers must not share a .part file, final archive or cleanup.
        string staging = Path.Combine(cache, $"theme-{Guid.NewGuid():N}");
        string? archive = null;
        try
        {
            archive = await Task.Run(() => client.DownloadAsync(entry, staging, progress, cancellation), cancellation);
            // Recheck the caller's snapshot on its own dispatcher before handing off disk work.
            CheckTarget();
            return await Task.Run(async () =>
            {
                var installed = upgradeDigest == null
                    ? await store.InstallArchiveAsync(archive, entry.Id, cancellation, entry.ThemeSchema, entry.Tags,
                        entry.MinLauncherVersion).ConfigureAwait(false)
                    : await store.UpgradeArchiveAsync(archive, entry.Id, cancellation, entry.ThemeSchema, entry.Tags,
                        entry.MinLauncherVersion, upgradeDigest).ConfigureAwait(false);
                new LauncherThemeInstallRecords(Path.Combine(cache, "installed.json"))
                    .Record(entry.Id, entry.Version, DateTimeOffset.UtcNow);
                return installed;
            }, cancellation).ConfigureAwait(false);
        }
        finally
        {
            try
            {
                if (archive != null) File.Delete(archive);
                if (Directory.Exists(staging)) Directory.Delete(staging);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }
}
