namespace LauncherVI;

// Older preferences contain only ProfileId. Resolve their previous provider
// before the installed list or active theme changes, then keep it on disk.
internal readonly record struct ThemeSoundSelection(string? ProfileId, string? PackId)
{
    internal const string BuiltInPackId = "@builtin"; // '@' is not a valid theme slug.
    internal string Key => string.IsNullOrEmpty(ProfileId) ? string.Empty : $"{PackId}/{ProfileId}";

    internal static ThemeSoundSelection From(LauncherThemePack pack, string profileId) =>
        new(profileId, ReferenceEquals(pack, LauncherThemeDefaults.BuiltInSounds) ||
            pack.Id == "vi-classic" && profileId == LauncherThemeDefaults.SoundProfileId ? BuiltInPackId : pack.Id);

    internal ThemeSoundSelection Pin(IReadOnlyList<LauncherThemePack> installed, LauncherThemePack? active)
    {
        if (string.IsNullOrEmpty(ProfileId) || PackId != null && LauncherThemePack.ClassicProfile(PackId) == null)
            return this;
        var source = LauncherThemeDefaults.ResolveSoundPack(installed, active, ProfileId, PackId);
        return source is null ? this : From(source, ProfileId);
    }

    internal ThemeSoundSelection Apply(LauncherThemePack? pack, bool useSounds) =>
        useSounds && pack?.ButtonSounds.FirstOrDefault() is { } sound ? From(pack, sound.ProfileId) : this;
}

internal static class LauncherThemeDefaults
{
    internal const string SoundProfileId = "gta-vi";

    // This audio-only source is never added to the installed list or used for scene playback.
    internal static LauncherThemePack BuiltInSounds { get; } = new(
        "launcher-ui", "GTA VI", "vi", null, null, LauncherThemeLoadingTextLayout.Vi, 0,
        null, null, [], [], [], [], [],
        new[] { "select", "selected", "progress", "back", "toggle" }.Select(action =>
            new LauncherThemeSound(SoundProfileId, "GTA VI UI sounds", action, action, action + ".mp3")),
        Path.Combine(AppContext.BaseDirectory, "assets", "sounds", SoundProfileId));

    internal static LauncherThemePack? ResolveSoundPack(IReadOnlyList<LauncherThemePack> installed,
        LauncherThemePack? active, string? profileId, string? packId = null)
    {
        if (string.IsNullOrEmpty(profileId))
            return null;
        bool Provides(LauncherThemePack pack) => pack.ButtonSounds.Any(s => s.ProfileId == profileId);
        if (packId == ThemeSoundSelection.BuiltInPackId)
            return Provides(BuiltInSounds) ? BuiltInSounds : null;
        if (LauncherThemePack.ClassicProfile(packId) != null)
        {
            // Migrate a profile pinned to the wrong old all-in-one pack, without redirecting
            // to a third-party provider that happens to use the same ID.
            if (profileId == SoundProfileId) return BuiltInSounds;
            return installed.FirstOrDefault(pack => pack.Id == packId && Provides(pack))
                ?? installed.FirstOrDefault(pack => LauncherThemePack.ClassicProfile(pack.Id) == profileId && Provides(pack));
        }
        if (packId is not null)
            return installed.FirstOrDefault(pack => pack.Id == packId && Provides(pack));
        if (active is not null && Provides(active))
            return active;
        return installed.FirstOrDefault(Provides) ?? (profileId == SoundProfileId ? BuiltInSounds : null);
    }

    internal static IEnumerable<(LauncherThemePack Pack, LauncherThemeSound Sound)> SoundOptions(
        IReadOnlyList<LauncherThemePack> installed, ThemeSoundSelection selected)
    {
        // The V editions and Online share the same recordings. Keep a selected provider
        // stable and show one choice per classic family. Custom packs stay independent.
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var pack in installed.Append(BuiltInSounds))
        {
            var family = LauncherThemePack.ClassicProfile(pack.Id);
            foreach (var sound in pack.ButtonSounds.DistinctBy(s => s.ProfileId))
            {
                if (family != null && (family == SoundProfileId || !seen.Add(family))) continue;
                var source = family == null ? pack : installed.FirstOrDefault(p => p.Id == selected.PackId &&
                    LauncherThemePack.ClassicProfile(p.Id) == family && p.ButtonSounds.Any(s => s.ProfileId == family)) ?? pack;
                yield return (source, sound);
            }
        }
    }

    internal static async Task InstallWelcomeThemeAsync(LauncherThemeCatalogClient client,
        LauncherThemePackStore store, LauncherThemeCatalogEntry entry, string cache,
        IProgress<LauncherThemeDownloadProgress>? progress, CancellationToken cancellation)
    {
        // Keep the workshop's cached archives separate. A concurrent import is never replaced.
        string staging = Path.Combine(cache, $"first-theme-{Guid.NewGuid():N}");
        string? archive = null;
        try
        {
            archive = await client.DownloadAsync(entry, staging, progress, cancellation).ConfigureAwait(false);
            await store.InstallArchiveAsync(archive, entry.Id, cancellation).ConfigureAwait(false);
            new LauncherThemeInstallRecords(Path.Combine(cache, "installed.json"))
                .Record(entry.Id, entry.Version, DateTimeOffset.UtcNow);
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

// One instance per download attempt. The client reports cumulative bytes for
// each pack, sometimes from parallel range workers and before hash validation.
internal sealed class WelcomeThemeDownloadProgress(IProgress<long> updates) : IProgress<LauncherThemeDownloadProgress>
{
    private readonly object _gate = new();
    private long _received;
    private long _itemReceived;

    internal void BeginItem()
    {
        lock (_gate)
            _itemReceived = 0;
    }

    public void Report(LauncherThemeDownloadProgress progress)
    {
        lock (_gate)
        {
            long current = Math.Clamp(progress.Received, 0, progress.Total);
            if (current <= _itemReceived)
                return;
            _received += current - _itemReceived;
            _itemReceived = current;
            updates.Report(_received);
        }
    }
}
