namespace LauncherVI;

// Older preferences contain only ProfileId. Resolve their previous provider
// before the installed list or active theme changes, then keep it on disk.
internal readonly record struct ThemeSoundSelection(string? ProfileId, string? PackId)
{
    internal const string BuiltInPackId = "@builtin"; // Reserved: '@' is not valid in installed theme IDs.
    internal string Key => string.IsNullOrEmpty(ProfileId) ? string.Empty : $"{PackId}/{ProfileId}";

    internal static ThemeSoundSelection From(LauncherThemePack pack, string profileId) =>
        new(profileId, pack.Id);

    internal ThemeSoundSelection Pin(IReadOnlyList<LauncherThemePack> installed, LauncherThemePack? active)
    {
        if (PackId is null && ProfileId == LauncherThemeDefaults.SoundProfileId)
            return new(ProfileId, BuiltInPackId);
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

    // The installation changes only between runs. Avoid probing five files on each
    // keypress; the player still validates the requested path before opening it.
    private static readonly Lazy<LauncherThemePack?> BuiltIn = new(() => LoadBuiltInSounds(AppContext.BaseDirectory));
    internal static bool HasBuiltInSounds() => BuiltIn.Value is not null;

    internal static LauncherThemePack? LoadBuiltInSounds(string applicationRoot)
    {
        var sounds = new List<LauncherThemeSound>();
        try
        {
            foreach (var action in new[] { "select", "selected", "progress", "back", "toggle" })
            {
                string path = $"assets/sounds/{SoundProfileId}/{action}.mp3";
                LauncherSkinValidation.ResolveResourcePath(applicationRoot, path);
                sounds.Add(new(SoundProfileId, "GTA VI UI sounds", action, action, path));
            }
        }
        catch (Exception error) when (error is LauncherThemePackStoreException or InvalidDataException or
            IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException or NotSupportedException)
        {
            return null;
        }
        return new(ThemeSoundSelection.BuiltInPackId, "Launcher VI", "vi", null, null,
            LauncherThemeLoadingTextLayout.Vi, 0, null, null, [], [], [], [], [], sounds, applicationRoot);
    }

    internal static LauncherThemePack? ResolveSoundPack(IReadOnlyList<LauncherThemePack> installed,
        LauncherThemePack? active, string? profileId, string? packId = null)
    {
        if (string.IsNullOrEmpty(profileId)) return null;
        if (packId == ThemeSoundSelection.BuiltInPackId || (packId is null && profileId == SoundProfileId))
            return profileId == SoundProfileId ? BuiltIn.Value : null;
        bool Provides(LauncherThemePack pack) => pack.ButtonSounds.Any(s => s.ProfileId == profileId);
        if (profileId != "skin" && LauncherThemePack.ClassicProfile(packId) != null)
        {
            // Migrate a profile pinned to the wrong old all-in-one pack, without redirecting
            // to a third-party provider that happens to use the same ID.
            return installed.FirstOrDefault(pack => pack.Id == packId && Provides(pack))
                ?? installed.FirstOrDefault(pack => LauncherThemePack.ClassicProfile(pack.Id) == profileId && Provides(pack));
        }
        if (packId is not null)
            return installed.FirstOrDefault(pack => pack.Id == packId && Provides(pack));
        return installed.FirstOrDefault(pack => pack.Id == active?.Id && Provides(pack))
            ?? installed.FirstOrDefault(Provides);
    }

    internal static (LauncherThemePack? Pack, string? Profile) EffectiveSound(
        IReadOnlyList<LauncherThemePack> installed, LauncherThemePack? active, string mode, ThemeSoundSelection manual)
    {
        if (mode == "manual")
            return (ResolveSoundPack(installed, active, manual.ProfileId, manual.PackId), manual.ProfileId);
        if (mode != "theme") return default;
        if (active is null || active.ButtonSounds.Count == 0)
            return BuiltIn.Value is { } source ? (source, SoundProfileId) : default;
        var profile = active.ButtonSounds.FirstOrDefault(sound => sound.ProfileId == "skin") ?? active.ButtonSounds[0];
        return (active, profile.ProfileId);
    }

    internal static IEnumerable<(LauncherThemePack Pack, LauncherThemeSound Sound)> SoundOptions(
        IReadOnlyList<LauncherThemePack> installed, ThemeSoundSelection selected)
    {
        if (BuiltIn.Value is { } builtIn) yield return (builtIn, builtIn.ButtonSounds[0]);

        // The V editions and Online share the same recordings. Keep a selected provider
        // stable and show one choice per classic family. Custom packs stay independent.
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var pack in installed)
        {
            var family = LauncherThemePack.ClassicProfile(pack.Id);
            foreach (var sound in pack.ButtonSounds.DistinctBy(s => s.ProfileId))
            {
                // A V2 skin profile is unique to its package, even when the ID also
                // names a classic edition with a shared legacy sound library.
                bool shared = family is not null && sound.ProfileId == family;
                if (shared && !seen.Add(family!)) continue;
                var source = !shared ? pack : installed.FirstOrDefault(p => p.Id == selected.PackId &&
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
            await store.InstallArchiveAsync(archive, entry.Id, cancellation, entry.ThemeSchema, entry.Tags,
                entry.MinLauncherVersion).ConfigureAwait(false);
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

internal sealed class WelcomeThemeSource(Func<System.Net.Http.HttpClient> client, Func<string> cache)
{
    internal WelcomeThemePreviews Previews() => new(client);
    internal LauncherThemeCatalogClient Catalog() => new(client());
    internal WelcomeThemeBatch Downloads(LauncherThemePackStore store, IReadOnlyList<LauncherThemeCatalogEntry> selection) =>
        new(Catalog(), store, cache(), selection);
}

internal sealed class WelcomeThemeBatch(LauncherThemeCatalogClient client, LauncherThemePackStore store,
    string cache, IReadOnlyList<LauncherThemeCatalogEntry> selection)
{
    internal IReadOnlyList<LauncherThemeCatalogEntry> Pending { get; private set; } = selection.ToArray();

    private bool _running;

    internal async Task<string?> RunAsync(string? applyId, Func<Task<bool>> download,
        Func<Task<bool>> refresh, Func<string, Task<bool>> confirmRetry, Func<string, bool> installed,
        Func<bool> current)
    {
        if (_running || !current()) return null;
        _running = true;
        try
        {
            while (Pending.Count > 0)
            {
                bool completed = await download();
                // A cancelled batch may still have installed earlier items.
                if (!current() || !await refresh() || !current() || !completed) return null;
                if (Pending.Count == 0) break;
                bool retry = await confirmRetry(string.Join(", ", Pending.Select(item => item.DisplayName)));
                if (!current()) return null;
                if (!retry) break;
            }
            return applyId is not null && installed(applyId) ? applyId : null;
        }
        finally { _running = false; }
    }

    internal async Task<bool> DownloadAsync(IProgress<long> bytes, Action<int, string> show,
        Action<string, Exception> report, CancellationToken token)
    {
        var failed = new List<LauncherThemeCatalogEntry>();
        var progress = new WelcomeThemeDownloadProgress(bytes);
        for (int i = 0; i < Pending.Count; i++)
        {
            if (token.IsCancellationRequested) return false;
            var entry = Pending[i];
            progress.BeginItem();
            show(i + 1, entry.DisplayName);
            try
            {
                await LauncherThemeDefaults.InstallWelcomeThemeAsync(client, store, entry, cache, progress, token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return false; }
            catch (Exception error) when (ThemeCatalogSession.IsStoreError(error) || error is InvalidDataException or
                InvalidOperationException or LauncherThemeCatalogException or LauncherThemeDownloadException)
            {
                failed.Add(entry);
                report(entry.Id, error);
            }
        }
        if (token.IsCancellationRequested) return false;
        Pending = failed;
        return true;
    }
}
