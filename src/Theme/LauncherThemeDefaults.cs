namespace LauncherVI;

internal static class LauncherThemeDefaults
{
    internal const string SoundProfileId = "gta-vi";
    internal const string ThemeId = "vi-classic";

    // This audio-only source is never added to the installed list or used for scene playback.
    internal static LauncherThemePack BuiltInSounds { get; } = new(
        "launcher-ui", "GTA VI", "vi", null, null, LauncherThemeLoadingTextLayout.Vi, 0,
        null, null, [], [], [], [], [],
        new[] { "select", "selected", "progress", "back", "toggle" }.Select(action =>
            new LauncherThemeSound(SoundProfileId, "GTA VI UI sounds", action, action, action + ".mp3")),
        Path.Combine(AppContext.BaseDirectory, "assets", "sounds", SoundProfileId));

    internal static LauncherThemePack? ResolveSoundPack(IReadOnlyList<LauncherThemePack> installed,
        LauncherThemePack? active, string? profileId)
    {
        if (string.IsNullOrEmpty(profileId))
            return null;
        bool Provides(LauncherThemePack pack) => pack.ButtonSounds.Any(s => s.ProfileId == profileId);
        if (active is not null && Provides(active))
            return active;
        return installed.FirstOrDefault(Provides) ?? (profileId == SoundProfileId ? BuiltInSounds : null);
    }

    internal static async Task InstallFirstThemeAsync(LauncherThemeCatalogClient client,
        LauncherThemePackStore store, string cache, IProgress<LauncherThemeDownloadProgress>? progress,
        CancellationToken cancellation)
    {
        var catalog = await client.FetchAsync(cancellation).ConfigureAwait(false);
        var entry = catalog.Packs.FirstOrDefault(pack => pack.Id == ThemeId && pack.GameVariant == "vi")
            ?? throw new LauncherThemeCatalogException("GTA VI is missing from the theme catalogue.");

        // Keep the workshop's cached archives separate. A concurrent import is never replaced.
        string staging = Path.Combine(cache, $"first-theme-{Guid.NewGuid():N}");
        string? archive = null;
        try
        {
            archive = await client.DownloadAsync(entry, staging, progress, cancellation).ConfigureAwait(false);
            await store.InstallArchiveAsync(archive, ThemeId, cancellation).ConfigureAwait(false);
            new LauncherThemeInstallRecords(Path.Combine(cache, "installed.json"))
                .Record(ThemeId, entry.Version, DateTimeOffset.UtcNow);
        }
        finally
        {
            try
            {
                if (archive is not null)
                    File.Delete(archive);
                if (Directory.Exists(staging))
                    Directory.Delete(staging);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }
}
