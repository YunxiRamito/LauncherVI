using System.Collections.Concurrent;
using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace LauncherVI;

internal enum LauncherThemeLoadingTextLayout
{
    Iv,
    V,
    Vi
}

internal sealed record LauncherThemeSound(
    string ProfileId,
    string ProfileLabel,
    string Id,
    string Label,
    string RelativePath);

internal sealed class LauncherThemePack
{
    internal string ManifestDigest { get; init; } = string.Empty;
    // Original classic archives bundled every game's UI sounds. Keep their manifests and
    // inventories intact for verification and export, but expose only the matching family.
    internal static string? ClassicProfile(string? id) => id switch
    {
        "iv-classic" => "gta-iv",
        "v-classic" or "v-legacy-classic" or "v-new-classic" or "ol-classic" => "gta-v",
        "vi-classic" => "gta-vi",
        _ => null,
    };
    public string Id { get; }
    public string DisplayName { get; }
    public string GameVariant { get; }
    public string? DanmakuColorId { get; }
    public string? DanmakuAccent { get; }
    public LauncherThemeLoadingTextLayout LoadingTextLayout { get; }
    public int FrameDurationMilliseconds { get; }
    public string? LauncherIntroVideo { get; }
    public string? GameLaunchLoopVideo { get; }
    public string? LauncherIntroAudio { get; }
    public IReadOnlyList<string> GameLaunchAudioTracks { get; }
    public IReadOnlyList<string> LauncherIntroFrames { get; }
    public IReadOnlyList<string> OptionalFiles { get; }
    public IReadOnlyList<string> GameLaunchIntroFrames { get; }
    public IReadOnlyList<string> GameLaunchLoopFrames { get; }
    public IReadOnlyList<LauncherThemeSound> ButtonSounds { get; }
    public string RootPath { get; }
    public LauncherSkin? Skin { get; }
    public int SchemaVersion => Skin is null ? 1 : 2;
    public string MinLauncherVersion { get; }
    public bool HasAnimations => LauncherIntroVideo != null || GameLaunchLoopVideo != null ||
        LauncherIntroFrames.Count > 0 || GameLaunchIntroFrames.Count > 0 || GameLaunchLoopFrames.Count > 0 ||
        Skin is { } skin && (skin.Animations.Values.Any(preset => preset != "none") || skin.Backgrounds.Values.Any(path =>
            skin.AnimatedWebP.Contains(path) ||
            Path.GetExtension(path).ToLowerInvariant() is ".gif" or ".mp4" or ".webm" or ".htm" or ".html"));
    public bool HasSounds => ButtonSounds.Count > 0 || LauncherIntroAudio != null || GameLaunchAudioTracks.Count > 0;
    public bool SupportsViScaleformScenes => GameVariant == "vi" &&
        File.Exists(Path.Combine(RootPath, "media", "scenes-v2", "index.json"));
    public bool SupportsLayeredScenePlayback => GameVariant switch
    {
        "iv" => File.Exists(Path.Combine(RootPath, "media", "timeline.json")),
        "v" or "v-legacy" => File.Exists(Path.Combine(RootPath, "media", "startup-scenes.json")),
        "v-new" or "ol" => File.Exists(Path.Combine(RootPath, "media", "timeline.json")),
        _ => SupportsViScaleformScenes
    };

    internal LauncherThemePack(
        string id,
        string displayName,
        string gameVariant,
        string? danmakuColorId,
        string? danmakuAccent,
        LauncherThemeLoadingTextLayout loadingTextLayout,
        int frameDurationMilliseconds,
        string? launcherIntroVideo,
        string? launcherIntroAudio,
        IEnumerable<string> gameLaunchAudioTracks,
        IEnumerable<string> launcherIntroFrames,
        IEnumerable<string> optionalFiles,
        IEnumerable<string> gameLaunchIntroFrames,
        IEnumerable<string> gameLaunchLoopFrames,
        IEnumerable<LauncherThemeSound> buttonSounds,
        string rootPath,
        string? gameLaunchLoopVideo = null,
        LauncherSkin? skin = null,
        string minLauncherVersion = "")
    {
        Id = id;
        DisplayName = displayName;
        GameVariant = gameVariant;
        DanmakuColorId = danmakuColorId;
        DanmakuAccent = danmakuAccent;
        LoadingTextLayout = loadingTextLayout;
        FrameDurationMilliseconds = frameDurationMilliseconds;
        LauncherIntroVideo = launcherIntroVideo;
        GameLaunchLoopVideo = gameLaunchLoopVideo;
        LauncherIntroAudio = launcherIntroAudio;
        GameLaunchAudioTracks = Array.AsReadOnly(gameLaunchAudioTracks.ToArray());
        LauncherIntroFrames = Array.AsReadOnly(launcherIntroFrames.ToArray());
        OptionalFiles = Array.AsReadOnly(optionalFiles.ToArray());
        GameLaunchIntroFrames = Array.AsReadOnly(gameLaunchIntroFrames.ToArray());
        GameLaunchLoopFrames = Array.AsReadOnly(gameLaunchLoopFrames.ToArray());
        var family = ClassicProfile(id);
        Skin = skin;
        MinLauncherVersion = minLauncherVersion;
        ButtonSounds = Array.AsReadOnly(buttonSounds.Where(s => family == null || s.ProfileId == family ||
            (skin is not null && s.ProfileId == "skin")).ToArray());
        RootPath = rootPath;
    }
}

/// <summary>JSON model for the root theme.json file. Runtime validation is performed after deserialization.</summary>
internal sealed class LauncherThemeManifest
{
    [JsonPropertyName("schemaVersion")]
    public int SchemaVersion { get; init; }
    [JsonPropertyName("minLauncherVersion")]
    public string? MinLauncherVersion { get; init; }
    [JsonPropertyName("skin")]
    public LauncherSkin? Skin { get; init; }
    [JsonPropertyName("id")]
    public string? Id { get; init; }
    [JsonPropertyName("displayName")]
    public string? DisplayName { get; init; }
    [JsonPropertyName("gameVariant")]
    public string? GameVariant { get; init; }
    [JsonPropertyName("danmakuColorId")]
    public string? DanmakuColorId { get; init; }
    [JsonPropertyName("danmakuAccent")]
    public string? DanmakuAccent { get; init; }
    [JsonPropertyName("frameDurationMilliseconds")]
    public int? FrameDurationMilliseconds { get; init; }
    [JsonPropertyName("loadingTextLayout")]
    public string? LoadingTextLayout { get; init; }
    [JsonPropertyName("launcherIntroVideo")]
    public string? LauncherIntroVideo { get; init; }
    [JsonPropertyName("gameLaunchLoopVideo")]
    public string? GameLaunchLoopVideo { get; init; }
    [JsonPropertyName("launcherIntroAudio")]
    public string? LauncherIntroAudio { get; init; }
    [JsonPropertyName("gameLaunchAudioTracks")]
    public List<string?>? GameLaunchAudioTracks { get; init; }
    [JsonPropertyName("launcherIntroFrames")]
    public List<string?>? LauncherIntroFrames { get; init; }
    // Optional source assets are preserved as inert package files; importing never executes them.
    [JsonPropertyName("optionalFiles")]
    public List<string?>? OptionalFiles { get; init; }
    [JsonPropertyName("gameLaunchIntroFrames")]
    public List<string?>? GameLaunchIntroFrames { get; init; }
    [JsonPropertyName("gameLaunchLoopFrames")]
    public List<string?>? GameLaunchLoopFrames { get; init; }
    [JsonPropertyName("buttonSounds")]
    public List<LauncherThemeSoundManifest?>? ButtonSounds { get; init; }
}

internal sealed class LauncherThemeSoundManifest
{
    [JsonPropertyName("profileId")]
    public string? ProfileId { get; init; }
    [JsonPropertyName("profileLabel")]
    public string? ProfileLabel { get; init; }
    [JsonPropertyName("id")]
    public string? Id { get; init; }
    [JsonPropertyName("label")]
    public string? Label { get; init; }
    [JsonPropertyName("file")]
    public string? File { get; init; }
}

internal class LauncherThemePackStoreException : Exception
{
    internal LauncherThemePackStoreException(string message, string? sourcePath = null, Exception? innerException = null)
        : base(message, innerException)
    {
        SourcePath = sourcePath;
    }

    internal string? SourcePath { get; }
}

internal sealed class LauncherThemePackValidationException : LauncherThemePackStoreException
{
    internal LauncherThemePackValidationException(string message, string? sourcePath = null, Exception? innerException = null)
        : base(message, sourcePath, innerException)
    {
    }
}

// Metadata only. A newer version's settings, markup and assets must never reach a renderer.
internal sealed record LauncherThemePackIncompatibility(string Id, string DisplayName, string MinLauncherVersion, string ManifestDigest = "", bool UnsupportedFormat = false);

internal sealed class LauncherThemePackVersionException : LauncherThemePackStoreException
{
    internal LauncherThemePackVersionException(string id, string name, string minimum, string sourcePath, string digest, bool unsupportedFormat = false)
        : base(unsupportedFormat ? "Unsupported installed skin format." : LauncherVersionRequirement.Label(minimum, "en"), sourcePath)
    {
        Requirement = new(id, name, minimum, digest, unsupportedFormat);
    }

    internal LauncherThemePackIncompatibility Requirement { get; }
    internal string Id => Requirement.Id;
    internal string MinLauncherVersion => Requirement.MinLauncherVersion;
}

internal sealed class LauncherThemePackAlreadyInstalledException : LauncherThemePackStoreException
{
    internal LauncherThemePackAlreadyInstalledException(string id, string destinationPath)
        : base($"Theme '{id}' is already installed; existing themes are never overwritten.", destinationPath)
    {
        Id = id;
    }

    internal string Id { get; }
}

internal sealed class LauncherThemePackChangedException : LauncherThemePackStoreException
{
    internal LauncherThemePackChangedException(string id, string destinationPath, Exception? innerException = null)
        : base($"Theme '{id}' changed or was removed before the update could be applied.", destinationPath, innerException)
    {
        Id = id;
    }

    internal string Id { get; }
}

internal sealed class LauncherThemePackRestoreException : LauncherThemePackStoreException
{
    internal LauncherThemePackRestoreException(string backupPath, Exception swapError, Exception restoreError)
        : base($"The previous theme could not be restored. Its backup is at {backupPath}",
            backupPath, new AggregateException(swapError, restoreError))
    {
    }
}

internal sealed class LauncherThemePackSpaceException : IOException
{
    internal LauncherThemePackSpaceException(string message, string? path = null, Exception? innerException = null)
        : base(message, innerException)
    {
        StorePath = path;
    }

    internal string? StorePath { get; }
}

/// <summary>Reads installed theme packs and explicitly installs validated .vitheme packages (ZIP containers).</summary>
/// <remarks>
/// LAUNCHER_THEME_DIR must be an absolute path when set. Otherwise the root is
/// %LOCALAPPDATA%\Ramirinko\LauncherVI\Themes. Reading never creates the store.
/// </remarks>
internal sealed class LauncherThemePackStore
{
    private const string ManifestFileName = "theme.json";
    private const int MaxArchiveEntryCount = 4096;
    private const int MaxFileCount = 2048;
    private const int MaxPathLength = 1024;
    private const int MaxPathSegmentLength = 255;
    private const int MaxFramesPerSequence = 4096;
    private const int MaxButtonSounds = 128;
    private const int MaxManifestBytes = 1024 * 1024;
    private const long MaxArchiveBytes = LauncherThemeCatalog.MaxPackBytes;
    internal const long MaxSingleFileBytes = 64L * 1024 * 1024;
    internal const long MaxExpandedBytes = MaxArchiveBytes * 2;
    // New archives (including legacy imports) always pass the smaller extraction limit first.
    // A previously installed schema-1 directory may still contain up to the old 2 GiB budget.
    private const long LegacyInstalledBytes = 2L * 1024 * 1024 * 1024;
    private const int MinFrameDurationMilliseconds = 16;
    private const int MaxFrameDurationMilliseconds = 10_000;
    private const string StagingPrefix = ".staging-";
    private const string BackupStagingPrefix = ".staging-backup-";
    private const string StagingOwner = ".launcher-owner";
    private const string StagingPayload = "pack";

    private static readonly ConcurrentDictionary<string, SemaphoreSlim> StoreGates =
        new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, object> StoreLocks =
        new(StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> SupportedGameVariants = new(StringComparer.Ordinal)
    {
        "iv", "v", "v-legacy", "v-new", "ol", "vi", "minecraft"
    };

    private static readonly JsonSerializerOptions ManifestJsonOptions = new()
    {
        PropertyNameCaseInsensitive = false,
        AllowTrailingCommas = false,
        ReadCommentHandling = JsonCommentHandling.Disallow,
        MaxDepth = 32,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    private readonly string _rootPath;
    private readonly Version? _currentLauncherVersion;
    private SemaphoreSlim WriteGate => StoreGates.GetOrAdd(_rootPath, static _ => new SemaphoreSlim(1, 1));
    private object SyncRoot => StoreLocks.GetOrAdd(_rootPath, static _ => new object());

    internal LauncherThemePackStore() => _rootPath = ResolveRootPath();

    // Explicit target for the isolated author validator and version-transition tests.
    internal LauncherThemePackStore(Version currentLauncherVersion) : this() =>
        _currentLauncherVersion = currentLauncherVersion;

    // UI callers must distinguish an unreadable store from a genuinely empty one.
    // An incomplete snapshot must never drive an install, uninstall or record pruning.
    internal bool TryLoadInstalled(out IReadOnlyList<LauncherThemePack> packs) => TryLoadInstalled(out packs, out _);

    internal bool TryLoadInstalled(out IReadOnlyList<LauncherThemePack> packs,
        out IReadOnlyList<LauncherThemePackIncompatibility> incompatible)
    {
        try
        {
            packs = LoadInstalled(out incompatible);
            return true;
        }
        catch (Exception error) when (IsStoreReadError(error))
        {
            packs = Array.Empty<LauncherThemePack>();
            incompatible = [];
            return false;
        }
    }

    /// <summary>
    /// Loads immediate child theme directories in ID order. Returns an empty list if the root does not exist.
    /// A malformed child fails the call with LauncherThemePackValidationException; filesystem access errors
    /// propagate as I/O exceptions.
    /// </summary>
    internal IReadOnlyList<LauncherThemePack> LoadInstalled() => LoadInstalled(out _);

    private IReadOnlyList<LauncherThemePack> LoadInstalled(out IReadOnlyList<LauncherThemePackIncompatibility> incompatible)
    {
        lock (SyncRoot)
        {
            incompatible = [];
            if (!TryGetAttributes(_rootPath, out var rootAttributes))
                return Array.Empty<LauncherThemePack>();

            EnsureOrdinaryDirectory(_rootPath, rootAttributes, "The theme store root must be a normal directory.");
            RecoverInterruptedOperations();
            var packs = new List<LauncherThemePack>();
            var blocked = new List<LauncherThemePackIncompatibility>();
            foreach (var entryPath in Directory.EnumerateFileSystemEntries(_rootPath))
            {
                var directoryName = Path.GetFileName(entryPath);
                // Another process may have just released and removed its staging lease.
                if (!TryGetAttributes(entryPath, out var attributes))
                {
                    if (IsStagingDirectoryName(directoryName)) continue;
                    throw new DirectoryNotFoundException(entryPath);
                }
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    throw Validation("Reparse points and symbolic links are not allowed in the theme store.", entryPath);
                if ((attributes & FileAttributes.Directory) == 0)
                    throw Validation("The theme store may contain only theme directories.", entryPath);

                if (IsStagingDirectoryName(directoryName))
                    continue;
                try
                {
                    packs.Add(LoadPackFromDirectory(entryPath, expectedDirectoryId: directoryName));
                }
                catch (LauncherThemePackVersionException error)
                {
                    blocked.Add(error.Requirement);
                }
            }

            blocked.Sort(static (left, right) => StringComparer.Ordinal.Compare(left.Id, right.Id));
            incompatible = blocked.AsReadOnly();
            packs.Sort(static (left, right) => StringComparer.Ordinal.Compare(left.Id, right.Id));
            return Array.AsReadOnly(packs.ToArray());
        }
    }

    /// <summary>Removes the exact installed directory for a validated theme ID.</summary>
    /// <returns>True when a theme directory was removed; false when the store or exact ID directory is absent.</returns>
    /// <exception cref="ArgumentException">The ID is not a lowercase ASCII slug.</exception>
    /// <exception cref="LauncherThemePackStoreException">The target is not a normal directory or contains a reparse point.</exception>
    /// <exception cref="IOException">A filesystem operation failed.</exception>
    /// <exception cref="UnauthorizedAccessException">The store or package cannot be accessed.</exception>
    internal bool Uninstall(string id, LauncherThemePackIncompatibility? confirmedIncompatible = null, LauncherThemePack? confirmed = null)
        => UninstallCore(id, confirmedIncompatible, confirmed, default);

    internal Task<bool> UninstallAsync(LauncherThemePack confirmed, CancellationToken token) =>
        UninstallAsync(confirmed.Id, null, confirmed, token);

    internal Task<bool> UninstallAsync(string id, LauncherThemePackIncompatibility? confirmedIncompatible,
        LauncherThemePack? confirmed, CancellationToken token) =>
        Task.Run(() => UninstallCore(id, confirmedIncompatible, confirmed, token), token);

    private bool UninstallCore(string id, LauncherThemePackIncompatibility? confirmedIncompatible,
        LauncherThemePack? confirmed, CancellationToken token)
    {
        if (!IsAsciiSlug(id, maxLength: 64))
            throw new ArgumentException("The theme ID must be a lowercase ASCII slug.", nameof(id));
        lock (SyncRoot)
        {
            token.ThrowIfCancellationRequested();
            if (!TryGetAttributes(_rootPath, out var rootAttributes))
                return false;
            EnsureOrdinaryDirectory(_rootPath, rootAttributes, "The theme store root must be a normal directory.");

            var targetPath = Directory.EnumerateFileSystemEntries(_rootPath)
                .FirstOrDefault(path => string.Equals(Path.GetFileName(path), id, StringComparison.Ordinal));
            if (targetPath is null)
                return false;

            targetPath = Path.GetFullPath(targetPath);
            if (!string.Equals(Path.GetDirectoryName(targetPath), _rootPath, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(Path.GetFileName(targetPath), id, StringComparison.Ordinal))
            {
                throw new LauncherThemePackStoreException("The uninstall target is not the exact theme ID directory.", targetPath);
            }

            var targetAttributes = File.GetAttributes(targetPath);
            if ((targetAttributes & FileAttributes.ReparsePoint) != 0)
                throw Validation("A theme directory containing a reparse point cannot be uninstalled.", targetPath);
            if ((targetAttributes & FileAttributes.Directory) == 0)
                throw new LauncherThemePackStoreException("The uninstall target is not a directory.", targetPath);

            // A confirmation only applies to the exact incompatible theme shown in the dialog.
            // Re-read under the store lock, including when the theme has since become compatible.
            try
            {
                var current = ReadManifest(GetContainedPath(targetPath, ManifestFileName), id, expectedMinLauncherVersion: null);
                if (confirmedIncompatible != null || (confirmed != null &&
                    (confirmed.Id != id || confirmed.ManifestDigest != current.Digest)))
                    throw new LauncherThemePackStoreException("The theme changed after uninstall confirmation.", targetPath);
            }
            catch (LauncherThemePackVersionException error) when (error.Requirement == confirmedIncompatible)
            {
                // Only a matching, explicit confirmation bypasses the version guard.
            }
            EnsureNoReparsePointsRecursively(targetPath);
            token.ThrowIfCancellationRequested();
            RemoveVerifiedBackups(id);
            // Move the intact package out of the live namespace before deleting any file.
            // Files still in use by a decoder can be reclaimed on the next inventory read.
            var lease = CreateStagingLease();
            string wrapper = Path.GetDirectoryName(lease.Name)!;
            try
            {
                token.ThrowIfCancellationRequested();
                Directory.Move(targetPath, Path.Combine(wrapper, StagingPayload));
                return true;
            }
            finally
            {
                lease.Dispose();
                TryReclaimExtraction(wrapper);
            }
        }
    }

    /// <summary>
    /// Validates and installs one .vitheme package (ZIP container) through a unique staging directory below the store root.
    /// The validated directory is moved to the manifest ID path without overwriting an existing theme.
    /// </summary>
    /// <exception cref="ArgumentException">The archive path is empty or not absolute.</exception>
    /// <exception cref="FileNotFoundException">The archive does not exist.</exception>
    /// <exception cref="OperationCanceledException">Cancellation was requested; staging is cleaned up.</exception>
    /// <exception cref="LauncherThemePackAlreadyInstalledException">The manifest ID is already installed.</exception>
    /// <exception cref="LauncherThemePackValidationException">The archive, manifest, or resources are invalid.</exception>
    /// <exception cref="IOException">An archive or filesystem I/O operation failed.</exception>
    /// <exception cref="UnauthorizedAccessException">The archive or store cannot be accessed.</exception>
    internal async Task<LauncherThemePack> InstallArchiveAsync(
        string archivePath,
        CancellationToken cancellationToken = default)
        => await RunExclusiveInstallAsync(archivePath, expectedId: null, replaceExisting: false, cancellationToken,
            expectedSchema: null, expectedTags: null, expectedMinLauncherVersion: null)
            .ConfigureAwait(false);

    /// <summary>
    /// Installs a new theme from a catalogue entry. The archive manifest ID must equal
    /// <paramref name="expectedId"/>; an existing theme with that ID is still never overwritten.
    /// </summary>
    internal async Task<LauncherThemePack> InstallArchiveAsync(
        string archivePath,
        string expectedId,
        CancellationToken cancellationToken = default,
        int? expectedSchema = null,
        IReadOnlyCollection<string>? expectedTags = null,
        string? expectedMinLauncherVersion = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedId);
        if (!IsAsciiSlug(expectedId, maxLength: 64))
            throw new ArgumentException("The theme ID must be a lowercase ASCII slug.", nameof(expectedId));
        return await RunExclusiveInstallAsync(archivePath, expectedId, replaceExisting: false, cancellationToken,
            expectedSchema, expectedTags, expectedMinLauncherVersion)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Validates and installs an update for one installed theme. The archive manifest ID must
    /// equal <paramref name="expectedId"/>. The previous theme directory is kept until the new
    /// package is staged and fully validated, then the two directories are exchanged; validation,
    /// cancellation or swap failures restore the previous theme. With an expected installed
    /// digest, the target must still be the installation confirmed before the download.
    /// </summary>
    internal async Task<LauncherThemePack> UpgradeArchiveAsync(
        string archivePath,
        string expectedId,
        CancellationToken cancellationToken = default,
        int? expectedSchema = null,
        IReadOnlyCollection<string>? expectedTags = null,
        string? expectedMinLauncherVersion = null,
        string? expectedInstalledDigest = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedId);
        if (!IsAsciiSlug(expectedId, maxLength: 64))
            throw new ArgumentException("The theme ID must be a lowercase ASCII slug.", nameof(expectedId));
        return await RunExclusiveInstallAsync(archivePath, expectedId, replaceExisting: true, cancellationToken,
            expectedSchema, expectedTags, expectedMinLauncherVersion, expectedInstalledDigest)
            .ConfigureAwait(false);
    }

    private async Task<LauncherThemePack> RunExclusiveInstallAsync(
        string archivePath,
        string? expectedId,
        bool replaceExisting,
        CancellationToken cancellationToken,
        int? expectedSchema,
        IReadOnlyCollection<string>? expectedTags,
        string? expectedMinLauncherVersion,
        string? expectedInstalledDigest = null)
    {
        var gate = WriteGate;
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await InstallArchiveCoreAsync(archivePath, expectedId, replaceExisting, cancellationToken,
                expectedSchema, expectedTags, expectedMinLauncherVersion, expectedInstalledDigest)
                .ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<LauncherThemePack> InstallArchiveCoreAsync(
        string archivePath,
        string? expectedId,
        bool replaceExisting,
        CancellationToken cancellationToken,
        int? expectedSchema,
        IReadOnlyCollection<string>? expectedTags,
        string? expectedMinLauncherVersion,
        string? expectedInstalledDigest)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(archivePath);
        cancellationToken.ThrowIfCancellationRequested();

        if (!Path.IsPathFullyQualified(archivePath))
            throw new ArgumentException("The archive path must be absolute.", nameof(archivePath));
        var fullArchivePath = Path.GetFullPath(archivePath);
        var archiveAttributes = File.GetAttributes(fullArchivePath);
        if ((archiveAttributes & FileAttributes.Directory) != 0)
            throw new ArgumentException("The archive path must point to a file.", nameof(archivePath));
        if ((archiveAttributes & FileAttributes.ReparsePoint) != 0)
            throw Validation("Symbolic-link or reparse-point archives are not accepted.", fullArchivePath);
        if (!string.Equals(Path.GetExtension(fullArchivePath), ".vitheme", StringComparison.OrdinalIgnoreCase))
            throw Validation("Theme packages must use the .vitheme extension (ZIP format).", fullArchivePath);

        ValidateArchiveSize(new FileInfo(fullArchivePath).Length, fullArchivePath);

        lock (SyncRoot)
            RecoverInterruptedOperations();
        FileStream? stagingLease = null;
        try
        {
            await using var archiveStream = new FileStream(
                fullArchivePath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
            ValidateArchiveSize(archiveStream.Length, fullArchivePath);
            using var archive = new ZipArchive(archiveStream, ZipArchiveMode.Read, leaveOpen: false);
            var entries = PreflightArchive(archive, fullArchivePath);
            cancellationToken.ThrowIfCancellationRequested();

            EnsureAvailableSpace(entries, _rootPath);
            stagingLease = CreateStagingLease();
            var stagingPath = Path.Combine(Path.GetDirectoryName(stagingLease.Name)!, StagingPayload);
            Directory.CreateDirectory(stagingPath);
            EnsureOrdinaryDirectory(stagingPath, File.GetAttributes(stagingPath), "Expected a normal staging directory.");
            await ExtractArchiveAsync(entries, stagingPath, cancellationToken).ConfigureAwait(false);

            var stagedPack = LoadPackFromDirectory(stagingPath, expectedDirectoryId: null, expectedMinLauncherVersion);
            if (expectedSchema.HasValue && stagedPack.SchemaVersion != expectedSchema.Value)
                throw Validation("The theme archive schema does not match its catalogue entry.", stagingPath);
            if (expectedTags is not null)
            {
                foreach (var tag in expectedTags)
                {
                    bool supported = tag switch
                    {
                        "animation" => stagedPack.HasAnimations,
                        "sound" => stagedPack.HasSounds,
                        "dualMode" => stagedPack.Skin?.Appearance.SupportsDualMode == true,
                        _ => true // Ignore unrelated catalogue metadata.
                    };
                    if (!supported)
                        throw Validation($"The theme lacks the advertised '{tag}' feature.", stagingPath);
                }
            }
            if (expectedId is not null && !string.Equals(stagedPack.Id, expectedId, StringComparison.Ordinal))
            {
                throw Validation(
                    $"Theme manifest ID '{stagedPack.Id}' does not match the theme being updated ('{expectedId}').",
                    stagingPath);
            }
            cancellationToken.ThrowIfCancellationRequested();
            var destinationPath = Path.Combine(_rootPath, stagedPack.Id);
            lock (SyncRoot)
            {
                if (replaceExisting && PathEntryExists(destinationPath))
                {
                    // The UI's installed list may predate the download. Never discard an unrelated
                    // directory or user files added since the theme was last loaded.
                    LauncherThemePack installed;
                    try { installed = LoadPackFromDirectory(destinationPath, expectedDirectoryId: stagedPack.Id); }
                    catch (Exception error) when (expectedInstalledDigest != null && error is
                        LauncherThemePackValidationException or LauncherThemePackVersionException or
                        FileNotFoundException or DirectoryNotFoundException)
                    {
                        throw new LauncherThemePackChangedException(stagedPack.Id, destinationPath, error);
                    }
                    if (expectedInstalledDigest != null && installed.ManifestDigest != expectedInstalledDigest)
                        throw new LauncherThemePackChangedException(stagedPack.Id, destinationPath);
                    // A legacy feed can still serve this ID if the V2 feed goes offline or
                    // a different download finishes first. Keep manual local restores available.
                    if (expectedSchema.HasValue && stagedPack.SchemaVersion < installed.SchemaVersion)
                        throw Validation("A catalogue update cannot downgrade the installed theme schema.", stagingPath);
                    var backupPath = CreateReservedStagingPath(backup: true);
                    ReplaceDirectoryWithStaging(stagingPath, destinationPath, backupPath, Directory.Move, cancellationToken);
                    // A failed restore must leave the backup available for recovery.
                    TryDeleteStagingDirectory(backupPath);
                }
                else
                {
                    if (expectedInstalledDigest != null)
                        throw new LauncherThemePackChangedException(stagedPack.Id, destinationPath);
                    MoveStagingDirectory(stagingPath, destinationPath, stagedPack.Id, cancellationToken);
                }
            }
            return CopyWithRootPath(stagedPack, destinationPath);
        }
        catch (IOException error) when (IsDiskFull(error))
        {
            throw CreateSpaceException(_rootPath, error);
        }
        catch (NotSupportedException error)
        {
            throw Validation("The .vitheme package uses an unsupported ZIP feature or compression method.", fullArchivePath, error);
        }
        catch (InvalidDataException error)
        {
            throw Validation("The .vitheme package is malformed or contains invalid ZIP-compressed data.", fullArchivePath, error);
        }
        finally
        {
            if (stagingLease is not null)
            {
                lock (SyncRoot)
                {
                    string wrapper = Path.GetDirectoryName(stagingLease.Name)!;
                    stagingLease.Dispose();
                    TryReclaimExtraction(wrapper);
                }
            }
        }
    }

    /// <summary>
    /// Moves an already validated staging directory into place, replacing an existing theme
    /// directory through a same-volume backup. If the swap fails, the previous directory is
    /// moved back; a failed restore preserves the backup and reports its location.
    /// </summary>
    internal static void ReplaceDirectoryWithStaging(
        string stagingPath,
        string destinationPath,
        string backupPath,
        Action<string, string> move,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(move);
        MoveDirectoryWithRetry(destinationPath, backupPath, move, cancellationToken);
        try
        {
            MoveDirectoryWithRetry(stagingPath, destinationPath, move, cancellationToken);
        }
        catch (Exception swapError)
        {
            try
            {
                // Once the old directory has moved, cancellation must never stop its restoration.
                MoveDirectoryWithRetry(backupPath, destinationPath, move, CancellationToken.None);
            }
            catch (Exception restoreError) when (restoreError is IOException or UnauthorizedAccessException)
            {
                throw new LauncherThemePackRestoreException(backupPath, swapError, restoreError);
            }
            throw;
        }
    }

    private static string ResolveRootPath()
    {
        var configuredRoot = Environment.GetEnvironmentVariable("LAUNCHER_THEME_DIR");
        if (configuredRoot is not null)
        {
            if (string.IsNullOrWhiteSpace(configuredRoot) || !Path.IsPathFullyQualified(configuredRoot))
                throw new ArgumentException("LAUNCHER_THEME_DIR must contain an absolute path.", "LAUNCHER_THEME_DIR");
            return NormalizeDirectoryPath(configuredRoot);
        }

#if LAUNCHER_PREVIEW
        return NormalizeDirectoryPath(Path.Combine(global::LauncherVI.Engine.LauncherPaths.DataDir, "Themes"));
#else
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(localAppData) || !Path.IsPathFullyQualified(localAppData))
            throw new InvalidOperationException("The local application data directory is unavailable.");
        return NormalizeDirectoryPath(Path.Combine(localAppData, "Ramirinko", "LauncherVI", "Themes"));
#endif
    }

    private static string NormalizeDirectoryPath(string path)
    {
        var fullPath = Path.GetFullPath(path);
        var pathRoot = Path.GetPathRoot(fullPath) ?? string.Empty;
        while (fullPath.Length > pathRoot.Length && Path.EndsInDirectorySeparator(fullPath))
            fullPath = fullPath[..^1];
        return fullPath;
    }
    private void EnsureStoreRootForInstall()
    {
        if (TryGetAttributes(_rootPath, out var attributes))
        {
            EnsureOrdinaryDirectory(_rootPath, attributes, "The theme store root must be a normal directory.");
            return;
        }

        Directory.CreateDirectory(_rootPath);
        attributes = File.GetAttributes(_rootPath);
        EnsureOrdinaryDirectory(_rootPath, attributes, "The theme store root must be a normal directory.");
    }

    private static void EnsureAvailableSpace(IReadOnlyList<ValidatedArchiveEntry> entries, string storePath)
    {
        long requiredBytes = 0;
        foreach (var entry in entries)
        {
            if (!entry.IsDirectory)
                requiredBytes = checked(requiredBytes + entry.Entry.Length);
        }

        try
        {
            var volumeRoot = Path.GetPathRoot(Path.GetFullPath(storePath));
            if (string.IsNullOrEmpty(volumeRoot))
                return;

            var drive = new DriveInfo(volumeRoot);
            if (drive.IsReady)
                EnsureRequiredSpace(requiredBytes, drive.AvailableFreeSpace, storePath);
        }
        catch (LauncherThemePackSpaceException)
        {
            throw;
        }
        catch (IOException)
        {
            // Capacity is advisory; classify disk-full failures from actual writes below.
        }
        catch (UnauthorizedAccessException)
        {
            // Continue when volume capacity cannot be queried.
        }
        catch (ArgumentException)
        {
            // Continue when the path does not identify a queryable volume.
        }
        catch (NotSupportedException)
        {
            // Continue on filesystems without DriveInfo support.
        }
    }

    internal static void EnsureRequiredSpace(long requiredBytes, long availableBytes, string storePath)
    {
        if (availableBytes < requiredBytes)
        {
            throw new LauncherThemePackSpaceException(
                $"The theme package requires {requiredBytes} bytes, but the destination volume has {availableBytes} bytes available.",
                storePath);
        }
    }

    internal static bool IsDiskFull(IOException error) => error.HResult is unchecked((int)0x80070070) or unchecked((int)0x80070027);

    private static LauncherThemePackSpaceException CreateSpaceException(string storePath, IOException error) =>
        new("The theme store volume ran out of space while installing this package.", storePath, error);

    private void MoveStagingDirectory(
        string stagingPath,
        string destinationPath,
        string themeId,
        CancellationToken cancellationToken)
    {
        const int maxAttempts = 3;
        for (var attempt = 1; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (PathEntryExists(destinationPath))
                throw new LauncherThemePackAlreadyInstalledException(themeId, destinationPath);

            try
            {
                Directory.Move(stagingPath, destinationPath);
                return;
            }
            catch (IOException error) when (IsTransientMoveFailure(error) && attempt < maxAttempts)
            {
                cancellationToken.WaitHandle.WaitOne(100 * attempt);
            }
        }
    }

    internal static bool IsTransientMoveFailure(IOException error) =>
        error.HResult is unchecked((int)0x80070005) or unchecked((int)0x80070020);

    // The lease lives outside the ZIP extraction tree. Only the pack directory is
    // published, so neither a ZIP entry nor the installed theme can supply a lease.
    internal FileStream CreateStagingLease()
    {
        EnsureStoreRootForInstall();
        var path = CreateReservedStagingPath();
        Directory.CreateDirectory(path);
        var attributes = File.GetAttributes(path);
        EnsureOrdinaryDirectory(path, attributes, "The staging path must be a normal directory.");
        var lease = new FileStream(Path.Combine(path, StagingOwner), FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            lease.Write(StagingProof(path));
            lease.Flush(flushToDisk: true);
            return lease;
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    private static byte[] StagingProof(string path) =>
        System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
            "LauncherVI.ThemeExtraction.v1\n" + Path.GetFullPath(path).ToUpperInvariant()));

    private void TryReclaimExtraction(string path)
    {
        try
        {
            string name = Path.GetFileName(path);
            if (!string.Equals(Path.GetDirectoryName(path), _rootPath, StringComparison.OrdinalIgnoreCase) ||
                !IsStagingDirectoryName(name) || name.StartsWith(BackupStagingPrefix, StringComparison.Ordinal))
                return;
            EnsureOrdinaryDirectory(_rootPath, File.GetAttributes(_rootPath), "Expected an ordinary store.");
            EnsureOrdinaryDirectory(path, File.GetAttributes(path), "Expected an ordinary staging directory.");
            string owner = Path.Combine(path, StagingOwner);
            if (!TryGetAttributes(owner, out var attributes) ||
                (attributes & (FileAttributes.Directory | FileAttributes.Device | FileAttributes.ReparsePoint)) != 0)
                return;
            using (var lease = new FileStream(owner, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                var proof = StagingProof(path);
                if (lease.Length != proof.Length) return;
                Span<byte> actual = stackalloc byte[proof.Length];
                lease.ReadExactly(actual);
                if (!actual.SequenceEqual(proof)) return;
                if (Directory.EnumerateFileSystemEntries(path)
                    .Any(entry => Path.GetFileName(entry) is not (StagingOwner or StagingPayload)))
                    return;

                string payload = Path.Combine(path, StagingPayload);
                if (TryGetAttributes(payload, out var payloadAttributes))
                {
                    EnsureOrdinaryDirectory(payload, payloadAttributes, "Expected an ordinary staging payload.");
                    EnsureNoReparsePointsRecursively(payload);
                    DeleteDirectoryTreeRejectingReparsePoints(payload);
                }
            }
            File.Delete(owner);
            Directory.Delete(path);
        }
        catch (Exception error) when (IsStoreReadError(error))
        {
            // An active lease or a blocked payload keeps its proof for the next load.
        }
    }

    private string CreateReservedStagingPath(bool backup = false)
    {
        for (var attempt = 0; attempt < 4; attempt++)
        {
            var path = Path.Combine(_rootPath, (backup ? BackupStagingPrefix : StagingPrefix) +
                Guid.NewGuid().ToString("N"));
            if (PathEntryExists(path))
                continue;
            return path;
        }

        throw new IOException("Could not allocate a unique theme staging directory.");
    }

    private static void MoveDirectoryWithRetry(
        string sourcePath,
        string destinationPath,
        Action<string, string> move,
        CancellationToken cancellationToken)
    {
        const int maxAttempts = 3;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                move(sourcePath, destinationPath);
                return;
            }
            catch (IOException error) when (IsTransientMoveFailure(error) && attempt < maxAttempts)
            {
                cancellationToken.WaitHandle.WaitOne(100 * attempt);
            }
        }
    }

    internal static void ValidateArchiveSize(long length, string archivePath)
    {
        if (length <= 0 || length > MaxArchiveBytes)
            throw Validation($"The archive must contain between 1 and {MaxArchiveBytes} bytes.", archivePath);
    }

    private static IReadOnlyList<ValidatedArchiveEntry> PreflightArchive(ZipArchive archive, string archivePath)
    {
        if (archive.Entries.Count == 0 || archive.Entries.Count > MaxArchiveEntryCount)
            throw Validation($"The archive must contain between 1 and {MaxArchiveEntryCount} entries.", archivePath);

        var result = new List<ValidatedArchiveEntry>(archive.Entries.Count);
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var filePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var fileCount = 0;
        long expandedBytes = 0;
        var hasRootManifest = false;

        foreach (var entry in archive.Entries)
        {
            if (!TryNormalizeArchiveEntryPath(entry.FullName, out var relativePath, out var isDirectory))
                throw Validation($"Unsafe or unsupported archive path '{entry.FullName}'.", archivePath);
            ValidateRelativePath(relativePath, archivePath);
            if (!seenPaths.Add(relativePath))
                throw Validation($"The archive contains duplicate or case-colliding path '{relativePath}'.", archivePath);

            ValidateArchiveEntryType(entry, isDirectory, archivePath);
            if (isDirectory)
            {
                if (entry.Length != 0)
                    throw Validation($"Directory entry '{relativePath}' contains data.", archivePath);
                result.Add(new(entry, relativePath, IsDirectory: true));
                continue;
            }

            fileCount++;
            if (fileCount > MaxFileCount)
                throw Validation($"The archive exceeds the {MaxFileCount} file limit.", archivePath);
            if (entry.Length <= 0)
                throw Validation($"File '{relativePath}' is empty.", archivePath);

            var maxLength = relativePath == ManifestFileName ? MaxManifestBytes : MaxSingleFileBytes;
            if (entry.Length > maxLength)
                throw Validation($"File '{relativePath}' exceeds its {maxLength} byte limit.", archivePath);
            try
            {
                expandedBytes = checked(expandedBytes + entry.Length);
            }
            catch (OverflowException error)
            {
                throw Validation("The archive's expanded size overflows the supported limit.", archivePath, error);
            }
            if (expandedBytes > MaxExpandedBytes)
                throw Validation($"The archive exceeds the {MaxExpandedBytes} byte total expanded-size limit.", archivePath);

            if (relativePath == ManifestFileName)
                hasRootManifest = true;
            filePaths.Add(relativePath);
            result.Add(new(entry, relativePath, IsDirectory: false));
        }

        if (!hasRootManifest)
            throw Validation("The archive must contain a root-level theme.json file.", archivePath);

        foreach (var entry in result)
        {
            var separator = entry.RelativePath.IndexOf('/');
            while (separator >= 0)
            {
                var parent = entry.RelativePath[..separator];
                if (filePaths.Contains(parent))
                    throw Validation($"File path '{parent}' is also used as a directory.", archivePath);
                // A ZIP can omit directory records. Count the parent folders extraction
                // would create before writing any data, just as the installed inventory does.
                if (seenPaths.Add(parent) && seenPaths.Count > MaxArchiveEntryCount)
                    throw Validation($"The theme exceeds the {MaxArchiveEntryCount} filesystem-entry limit.", archivePath);
                separator = entry.RelativePath.IndexOf('/', separator + 1);
            }
        }

        return result.AsReadOnly();
    }

    private static bool TryNormalizeArchiveEntryPath(string archivePath, out string relativePath, out bool isDirectory)
    {
        relativePath = string.Empty;
        isDirectory = false;
        if (string.IsNullOrEmpty(archivePath) || archivePath.Contains('\\'))
            return false;

        isDirectory = archivePath.EndsWith("/", StringComparison.Ordinal);
        var candidate = isDirectory ? archivePath[..^1] : archivePath;
        if (candidate.Length == 0 || candidate.EndsWith("/", StringComparison.Ordinal))
            return false;

        relativePath = candidate;
        return true;
    }

    private static void ValidateArchiveEntryType(ZipArchiveEntry entry, bool isDirectory, string archivePath)
    {
        var attributes = unchecked((uint)entry.ExternalAttributes);
        if ((attributes & (uint)FileAttributes.ReparsePoint) != 0)
            throw Validation($"Reparse-point entry '{entry.FullName}' is not allowed.", archivePath);

        var unixType = (attributes >> 16) & 0xF000;
        if (unixType == 0xA000)
            throw Validation($"Symbolic-link entry '{entry.FullName}' is not allowed.", archivePath);
        if (unixType is not (0 or 0x4000 or 0x8000))
            throw Validation($"Special filesystem entry '{entry.FullName}' is not allowed.", archivePath);
        if ((unixType == 0x4000 && !isDirectory) || (unixType == 0x8000 && isDirectory))
            throw Validation($"Entry type does not match archive path '{entry.FullName}'.", archivePath);
        if ((attributes & (uint)FileAttributes.Directory) != 0 && !isDirectory)
            throw Validation($"Directory attributes do not match archive path '{entry.FullName}'.", archivePath);
    }

#if MODULE_FAULT_TESTS
    internal Func<CancellationToken, Task>? AfterFirstWrite { get; set; }
#endif
    private async Task ExtractArchiveAsync(
        IReadOnlyList<ValidatedArchiveEntry> entries,
        string stagingPath,
        CancellationToken cancellationToken)
    {
        long extractedBytes = 0;
        foreach (var item in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var destinationPath = GetContainedPath(stagingPath, item.RelativePath);
            if (item.IsDirectory)
            {
                Directory.CreateDirectory(destinationPath);
                continue;
            }

            var parentDirectory = Path.GetDirectoryName(destinationPath)
                ?? throw Validation($"Invalid destination for '{item.RelativePath}'.", item.RelativePath);
            Directory.CreateDirectory(parentDirectory);

            await using var input = item.Entry.Open();
            await using var output = new FileStream(
                destinationPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);
            var buffer = new byte[81920];
            var maxFileBytes = item.RelativePath == ManifestFileName ? MaxManifestBytes : MaxSingleFileBytes;
            long fileBytes = 0;
            while (true)
            {
                var read = await input.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                    break;

                fileBytes += read;
                extractedBytes += read;
                if (fileBytes > item.Entry.Length || fileBytes > maxFileBytes || extractedBytes > MaxExpandedBytes)
                    throw Validation("The archive expanded beyond its declared size limits.", item.RelativePath);
                await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
#if MODULE_FAULT_TESTS
                if (extractedBytes == read && AfterFirstWrite is { } pause)
                    await pause(cancellationToken).ConfigureAwait(false);
#endif
            }

            if (fileBytes != item.Entry.Length)
                throw Validation($"Extracted length does not match the archive directory for '{item.RelativePath}'.", item.RelativePath);
        }
    }

    private (string Minimum, bool Raised) ResolveMinimum(JsonElement root, string manifestPath, string digest, string? expectedDirectoryId,
        string? expectedMinLauncherVersion)
    {
        string embedded = LauncherVersionRequirement.Read(root);
        Version? embeddedVersion = LauncherVersionRequirement.Parse(embedded);
        if (embedded.Length != 0 && embeddedVersion == null && expectedDirectoryId == null)
            throw Validation("Invalid minLauncherVersion in theme.json.", manifestPath);

        string catalogue = LauncherVersionRequirement.NormalizeMinimum(expectedMinLauncherVersion ?? "");
        Version? advertised = LauncherVersionRequirement.Parse(catalogue);
        if (catalogue.Length != 0 && (advertised == null || embeddedVersion != null && advertised < embeddedVersion))
            throw Validation("Invalid catalogue minimum or lower than the package requirement.", manifestPath);

        bool raised = advertised != null && (embeddedVersion == null || advertised > embeddedVersion);
        string minimum = raised ? catalogue : embedded;
        if (!LauncherVersionRequirement.Allows(minimum, _currentLauncherVersion))
        {
            throw UnavailableTheme(root, manifestPath, digest, expectedDirectoryId,
                embeddedVersion == null && embedded.Length > 0 ? "?" : minimum);
        }

        return (minimum, raised);
    }

    private static LauncherThemePackVersionException UnavailableTheme(JsonElement root, string manifestPath,
        string digest, string? expectedDirectoryId, string minimum, bool unsupportedFormat = false)
    {
        // Check the header before deserialising any newer schema, XML, scripts or media. A
        // downgraded launcher can still identify the unavailable package without loading it.
        if (!root.TryGetProperty("id", out var property) || property.ValueKind != JsonValueKind.String ||
            property.GetString() is not { } id || !IsAsciiSlug(id, 64) || IsReservedWindowsDeviceName(id) ||
            expectedDirectoryId != null && expectedDirectoryId != id)
            throw Validation("Invalid or mismatched theme ID.", manifestPath);
        string name = root.TryGetProperty("displayName", out var display) && display.ValueKind == JsonValueKind.String &&
            display.GetString() is { } label && IsDisplayText(label, 128) ? label : id;
        return new LauncherThemePackVersionException(id, name, minimum, manifestPath, digest, unsupportedFormat);
    }

    // A higher catalogue minimum must survive offline restarts, downgrades and re-export.
    // Write only to the newly extracted staging copy, preserving the downloaded archive.
    private static byte[] PersistCatalogueMinimum(JsonElement root, string manifestPath, string minimum)
    {
        using var output = new MemoryStream();
        using (var writer = new Utf8JsonWriter(output))
        {
            writer.WriteStartObject();
            foreach (var property in root.EnumerateObject())
            {
                if (property.NameEquals("minLauncherVersion")) continue;
                writer.WritePropertyName(property.Name);
                writer.WriteRawValue(property.Value.GetRawText(), skipInputValidation: true);
            }
            writer.WriteString("minLauncherVersion", minimum);
            writer.WriteEndObject();
        }
        if (output.Length > MaxManifestBytes)
            throw Validation("The installed theme manifest would exceed the size limit.", manifestPath);
        var bytes = output.ToArray();
        File.WriteAllBytes(manifestPath, bytes);
        return bytes;
    }

    private (LauncherThemeManifest Manifest, string Minimum, string Digest) ReadManifest(string manifestPath,
        string? expectedDirectoryId, string? expectedMinLauncherVersion)
    {
        if (!TryGetAttributes(manifestPath, out var attributes) ||
            (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw Validation("The theme package needs a regular root theme.json file.", manifestPath);

        try
        {
            byte[] manifestBytes;
            using (var stream = File.OpenRead(manifestPath))
            {
                if (stream.Length <= 0 || stream.Length > MaxManifestBytes)
                    throw Validation($"theme.json must be between 1 and {MaxManifestBytes} bytes.", manifestPath);
                manifestBytes = new byte[checked((int)stream.Length)];
                stream.ReadExactly(manifestBytes);
            }
            using var document = JsonDocument.Parse(manifestBytes, new JsonDocumentOptions { MaxDepth = 32 });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw Validation("theme.json must contain a JSON object.", manifestPath);
            ValidateObjectProperties(root, manifestPath);
            static string Digest(byte[] bytes) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
            string digest = Digest(manifestBytes);
            var (minimum, raised) = ResolveMinimum(root, manifestPath, digest, expectedDirectoryId, expectedMinLauncherVersion);
            LauncherThemeManifest manifest;
            try
            {
                manifest = root.Deserialize<LauncherThemeManifest>(ManifestJsonOptions)
                    ?? throw Validation("theme.json must contain a JSON object.", manifestPath);
            }
            catch (JsonException) when (expectedDirectoryId != null &&
                root.TryGetProperty("skin", out var skin) && skin.ValueKind == JsonValueKind.Object &&
                root.TryGetProperty("schemaVersion", out var schema) && schema.ValueKind == JsonValueKind.Number &&
                schema.TryGetInt32(out int version) && version == 2)
            {
                // A child name can produce either dot or bracket notation in JsonException.Path.
                // Recheck every other field, even those after the first error, on a temporary copy.
                var envelope = JsonObject.Create(root)!;
                envelope.Remove("skin");
                _ = envelope.Deserialize<LauncherThemeManifest>(ManifestJsonOptions);
                throw UnavailableTheme(root, manifestPath, digest, expectedDirectoryId, minimum, unsupportedFormat: true);
            }
            if (expectedDirectoryId != null && manifest.Id != expectedDirectoryId)
                throw Validation("The installed directory name must exactly match the manifest ID.", manifestPath);
            if (raised)
                digest = Digest(PersistCatalogueMinimum(root, manifestPath, minimum));
            return (manifest, minimum, digest);
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException)
        {
            throw Validation("theme.json is not valid supported JSON.", manifestPath, error);
        }
    }

    private LauncherThemePack LoadPackFromDirectory(string packageRoot, string? expectedDirectoryId,
        string? expectedMinLauncherVersion = null)
    {
        var rootAttributes = File.GetAttributes(packageRoot);
        EnsureOrdinaryDirectory(packageRoot, rootAttributes, "A theme package root must be a normal directory.");

        var manifestPath = GetContainedPath(packageRoot, ManifestFileName);
        var (manifest, minimum, digest) = ReadManifest(manifestPath, expectedDirectoryId, expectedMinLauncherVersion);
        var inventory = ReadDirectoryInventory(packageRoot);
        if (!inventory.Files.Contains(ManifestFileName))
            throw Validation("The theme package is missing its root theme.json file.", packageRoot);
        var sizeLimit = manifest.SchemaVersion == 1 ? LegacyInstalledBytes : MaxExpandedBytes;
        if (inventory.Bytes > sizeLimit)
            throw Validation($"The installed theme exceeds the {sizeLimit} byte total size limit.", packageRoot);
        var validated = ValidateManifest(manifest, packageRoot, manifestPath);

        var skin = manifest.SchemaVersion == 2 ? manifest.Skin ?? new LauncherSkin() : null;
        var referencedFiles = new HashSet<string>(skin is null ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
        {
            ManifestFileName
        };
        foreach (var frame in validated.LauncherIntroFrames)
            referencedFiles.Add(frame);
        foreach (var frame in validated.GameLaunchIntroFrames)
            referencedFiles.Add(frame);
        foreach (var frame in validated.GameLaunchLoopFrames)
            referencedFiles.Add(frame);
        foreach (var sound in validated.ButtonSounds)
            referencedFiles.Add(sound.RelativePath);
        if (validated.LauncherIntroVideo is { } video && !referencedFiles.Add(video))
            throw Validation($"launcherIntroVideo entry '{video}' is already referenced by another playback field.", manifestPath);
        if (validated.GameLaunchLoopVideo is { } loopVideo && !referencedFiles.Add(loopVideo))
            throw Validation($"gameLaunchLoopVideo entry '{loopVideo}' is already referenced by another playback field.", manifestPath);
        if (validated.LauncherIntroAudio is { } introAudio && !referencedFiles.Add(introAudio))
            throw Validation($"launcherIntroAudio entry '{introAudio}' is already referenced by another playback field.", manifestPath);
        foreach (var track in validated.GameLaunchAudioTracks)
        {
            if (!referencedFiles.Add(track))
                throw Validation($"gameLaunchAudioTracks entry '{track}' is already referenced by another playback or sound field.", manifestPath);
        }
        foreach (var optionalFile in validated.OptionalFiles)
        {
            if (!referencedFiles.Add(optionalFile))
                throw Validation($"optionalFiles entry '{optionalFile}' is already referenced by a playback or sound field.", manifestPath);
        }

        if (skin is not null)
        {
            // Existing intro and loading media can travel with a skin. Only skin.assets and
            // declared background files are candidates for the isolated web resource host.
            LauncherSkinValidation.Validate(skin, packageRoot, inventory.Files, referencedFiles,
                validated.OptionalFiles, validated.HasLegacyContent);
        }

        foreach (var referencedFile in referencedFiles)
        {
            if (!inventory.Files.Contains(referencedFile))
                throw Validation($"Referenced resource '{referencedFile}' is missing.", packageRoot);
        }
        foreach (var file in inventory.Files)
        {
            if (!referencedFiles.Contains(file))
                throw Validation($"Unreferenced file '{file}' is not allowed in a theme package.", packageRoot);
        }

        if (validated.LauncherIntroVideo is not null)
            ValidateVideoExtension(validated.LauncherIntroVideo, packageRoot);
        foreach (var frame in validated.LauncherIntroFrames
                     .Concat(validated.GameLaunchIntroFrames)
                     .Concat(validated.GameLaunchLoopFrames))
        {
            ValidateImageExtension(frame, packageRoot);
        }
        foreach (var sound in validated.ButtonSounds)
        {
            // Legacy buttonSounds remain limited to WAV and MP3. Skin event sounds have
            // already been checked (including M4A) before merging the two profiles below.
            ValidateSoundFile(GetContainedPath(packageRoot, sound.RelativePath), sound.RelativePath);
        }

        IEnumerable<LauncherThemeSound> sounds = validated.ButtonSounds;
        if (skin is not null && skin.Sounds.Count > 0)
        {
            if (validated.ButtonSounds.Any(sound => sound.ProfileId == "skin"))
                throw Validation("buttonSounds must not override the skin sound profile.", manifestPath);
            sounds = skin.Sounds.Select(pair => new LauncherThemeSound(
                "skin", validated.DisplayName, pair.Key, pair.Key, pair.Value)).Concat(sounds);
        }

        return new LauncherThemePack(
            validated.Id, GetThemeDisplayName(validated), validated.GameVariant, validated.DanmakuColorId,
            validated.DanmakuAccent, validated.LoadingTextLayout, validated.FrameDurationMilliseconds,
            validated.LauncherIntroVideo, validated.LauncherIntroAudio, validated.GameLaunchAudioTracks,
            validated.LauncherIntroFrames, validated.OptionalFiles,
            validated.GameLaunchIntroFrames, validated.GameLaunchLoopFrames, sounds,
            Path.GetFullPath(packageRoot), validated.GameLaunchLoopVideo, skin, minimum) { ManifestDigest = digest };
    }

    // Keep installed stock packs and their saved IDs usable without rewriting their manifests.
    private static string GetThemeDisplayName(ValidatedManifest pack) =>
        (pack.Id, pack.GameVariant, pack.DisplayName) switch
        {
            ("iv-classic", "iv", "GTA IV Classic") => "GTA IV",
            ("ol-classic", "ol", "GTA Online Classic") => "GTA Online",
            ("v-classic", "v", "GTA V Classic") => "GTA V",
            ("v-new-classic", "v-new", "GTA V New Classic") => "GTA V Enhanced",
            ("vi-classic", "vi", "GTA VI Classic") => "GTA VI",
            ("v-legacy-classic", "v-legacy", "GTA V Legacy Classic") => "GTA V Legacy",
            _ => pack.DisplayName
        };

    private static ValidatedManifest ValidateManifest(
        LauncherThemeManifest manifest,
        string packageRoot,
        string manifestPath)
    {
        if (manifest.SchemaVersion is not (1 or 2))
            throw Validation("schemaVersion must be 1 or 2.", manifestPath);
        bool isSkin = manifest.SchemaVersion == 2;
        if (!isSkin && manifest.Skin is not null)
            throw Validation("skin requires schemaVersion 2.", manifestPath);
        if (!IsAsciiSlug(manifest.Id, maxLength: 64) || IsReservedWindowsDeviceName(manifest.Id!))
            throw Validation("id must be a lowercase ASCII slug containing letters, digits, and single hyphens.", manifestPath);
        if (!IsDisplayText(manifest.DisplayName, maxLength: 128))
            throw Validation("displayName must be non-empty, at most 128 characters, and contain no control characters.", manifestPath);
        var gameVariant = isSkin ? manifest.GameVariant ?? "custom" : manifest.GameVariant;
        if (gameVariant is null || (!SupportedGameVariants.Contains(gameVariant) && !(isSkin && gameVariant == "custom")))
            throw Validation("Unsupported gameVariant.", manifestPath);
        if (manifest.DanmakuColorId is not null && !IsAsciiSlug(manifest.DanmakuColorId, maxLength: 64))
            throw Validation("danmakuColorId, when present, must be a lowercase ASCII slug.", manifestPath);
        if (manifest.DanmakuAccent is not null && !LauncherSkinColors.IsRgbHexColor(manifest.DanmakuAccent))
            throw Validation("danmakuAccent, when present, must use the #RRGGBB format.", manifestPath);
        var frameDuration = manifest.FrameDurationMilliseconds ?? (isSkin ? 100 : 0);
        if (frameDuration is < MinFrameDurationMilliseconds or > MaxFrameDurationMilliseconds)
            throw Validation($"frameDurationMilliseconds must be between {MinFrameDurationMilliseconds} and {MaxFrameDurationMilliseconds}.", manifestPath);

        var loadingTextLayout = manifest.LoadingTextLayout switch
        {
            "IV" => LauncherThemeLoadingTextLayout.Iv,
            "V" => LauncherThemeLoadingTextLayout.V,
            "VI" => LauncherThemeLoadingTextLayout.Vi,
            null when isSkin => LauncherThemeLoadingTextLayout.Vi,
            _ => throw Validation("loadingTextLayout must be IV, V, or VI.", manifestPath)
        };

        var optionalFiles = ValidateOptionalFiles(manifest.OptionalFiles, packageRoot, manifestPath);
        bool hasViScaleformScenes = gameVariant == "vi" &&
            File.Exists(Path.Combine(packageRoot, "media", "scenes-v2", "index.json"));
        string? sceneManifestPath = null;
        bool hasLayeredScenePlayback = hasViScaleformScenes;
        if (!hasLayeredScenePlayback && TryGetLayeredSceneManifest(gameVariant, out sceneManifestPath))
            hasLayeredScenePlayback = File.Exists(Path.Combine(packageRoot, sceneManifestPath!.Replace('/', Path.DirectorySeparatorChar)));
        if (hasViScaleformScenes)
            ValidateViScaleformPackage(packageRoot, optionalFiles, manifestPath);
        else if (hasLayeredScenePlayback)
        {
            ValidateLayeredScenePackage(optionalFiles, sceneManifestPath!, manifestPath);
            if (gameVariant is "iv" or "v" or "v-legacy")
                ValidateLayeredSceneAssetDirectory(optionalFiles, gameVariant, manifestPath);
        }

        var launcherFrames = ValidateFrameList(manifest.LauncherIntroFrames ?? new List<string?>(), "launcherIntroFrames", packageRoot, allowEmpty: true);
        var launcherIntroVideo = ValidateOptionalVideoPath(manifest.LauncherIntroVideo, packageRoot, manifestPath);
        var gameLaunchLoopVideo = ValidateOptionalVideoPath(manifest.GameLaunchLoopVideo, packageRoot, manifestPath, "gameLaunchLoopVideo");
        var launcherIntroAudio = ValidateAudioPath(manifest.LauncherIntroAudio, packageRoot, manifestPath);
        if (launcherIntroVideo is not null && launcherIntroAudio is not null)
            throw Validation("launcherIntroAudio cannot be combined with launcherIntroVideo (which carries its own audio).", manifestPath);
        var gameLaunchAudioTracks = ValidateAudioTracks(manifest.GameLaunchAudioTracks, packageRoot, manifestPath);

        // Before these fields existed, the stock layered packs listed their media as optional files.
        // Promote only known paths from an already validated inventory, without rewriting installed packs.
        if (hasLayeredScenePlayback)
        {
            var legacyFiles = new HashSet<string>(optionalFiles, StringComparer.OrdinalIgnoreCase);
            var promotedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string? Promote(string? relativePath)
            {
                if (relativePath is null || !legacyFiles.Contains(relativePath))
                    return null;
                promotedFiles.Add(relativePath);
                return relativePath;
            }

            if (launcherIntroVideo is null && launcherIntroAudio is null && launcherFrames.Count == 0)
            {
                launcherIntroVideo = Promote(gameVariant switch
                {
                    "v" or "v-legacy" or "v-new" or "ol" => "media/intro-rockstar.mp4",
                    "vi" => "media/intro-boot.mp4",
                    _ => null
                });
                if (gameVariant == "iv")
                    launcherIntroAudio = Promote("media/audio/logos.mp3");
            }
            if (manifest.GameLaunchAudioTracks is null)
            {
                string[] defaults = gameVariant switch
                {
                    "iv" => ["media/audio/loading.mp3"],
                    "vi" => ["media/bgm-a.opus", "media/bgm-b.opus", "media/bgm-c.opus", "media/bgm-d.opus"],
                    _ => ["media/td-loading-music.mp3"]
                };
                gameLaunchAudioTracks = defaults.Select(Promote).OfType<string>().ToArray();
            }
            if (promotedFiles.Count != 0)
                optionalFiles = Array.AsReadOnly(optionalFiles.Where(path => !promotedFiles.Contains(path)).ToArray());
        }

        if (!isSkin && launcherFrames.Count == 0 && launcherIntroVideo is null && gameLaunchLoopVideo is null && !hasLayeredScenePlayback)
            throw Validation("A launcher intro video, launcher intro frames, or a supported layered scene timeline must be provided.", manifestPath);
        var gameIntroFrames = ValidateFrameList(manifest.GameLaunchIntroFrames ?? new List<string?>(), "gameLaunchIntroFrames", packageRoot, allowEmpty: true);
        var gameLoopFrames = ValidateFrameList(manifest.GameLaunchLoopFrames ?? new List<string?>(), "gameLaunchLoopFrames", packageRoot,
            allowEmpty: isSkin || hasLayeredScenePlayback || gameLaunchLoopVideo is not null);
        if (!isSkin && gameLoopFrames.Count == 0 && !hasLayeredScenePlayback && gameLaunchLoopVideo is null)
            throw Validation("gameLaunchLoopFrames must contain at least one frame unless the theme includes a loading video or supported layered scene timeline.", manifestPath);
        var buttonSounds = ValidateSounds(isSkin ? manifest.ButtonSounds ?? [] : manifest.ButtonSounds, packageRoot, manifestPath);

        return new ValidatedManifest(
            manifest.Id!, manifest.DisplayName!, gameVariant, manifest.DanmakuColorId,
            manifest.DanmakuAccent, loadingTextLayout, frameDuration,
            launcherIntroVideo, launcherIntroAudio, gameLaunchAudioTracks, launcherFrames, optionalFiles,
            gameIntroFrames, gameLoopFrames, buttonSounds, gameLaunchLoopVideo,
            hasLayeredScenePlayback || launcherIntroVideo != null || gameLaunchLoopVideo != null ||
            launcherFrames.Count != 0 || gameLoopFrames.Count != 0 || gameIntroFrames.Count != 0 || buttonSounds.Count != 0);
    }

    private static bool TryGetLayeredSceneManifest(string gameVariant, out string? relativePath)
    {
        relativePath = gameVariant switch
        {
            "iv" or "v-new" or "ol" => "media/timeline.json",
            "v" or "v-legacy" => "media/startup-scenes.json",
            _ => null
        };
        return relativePath is not null;
    }

    private static void ValidateLayeredScenePackage(
        IReadOnlyList<string> optionalFiles,
        string relativePath,
        string manifestPath)
    {
        if (!optionalFiles.Contains(relativePath, StringComparer.Ordinal))
            throw Validation($"optionalFiles must include '{relativePath}'.", manifestPath);
    }

    private static void ValidateLayeredSceneAssetDirectory(
        IReadOnlyList<string> optionalFiles,
        string gameVariant,
        string manifestPath)
    {
        string[] assetPrefixes = gameVariant == "iv" ? ["textures/", "media/textures/"] :
            ["media/story-scenes/", "media/images/", "images/"];
        if (!optionalFiles.Any(path => assetPrefixes.Any(prefix => path.StartsWith(prefix, StringComparison.Ordinal)) &&
            (path.EndsWith(".webp", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".png", StringComparison.OrdinalIgnoreCase))))
        {
            throw Validation($"optionalFiles must include layered scene image assets below '{string.Join(" or ", assetPrefixes)}'.", manifestPath);
        }
    }

    private static void ValidateViScaleformPackage(
        string packageRoot,
        IReadOnlyList<string> optionalFiles,
        string manifestPath)
    {
        const string sceneDirectory = "media/scenes-v2";
        const string indexRelativePath = sceneDirectory + "/index.json";
        if (!optionalFiles.Contains(indexRelativePath, StringComparer.Ordinal))
            throw Validation($"optionalFiles must include '{indexRelativePath}'.", manifestPath);

        JsonDocument index;
        try
        {
            var indexBytes = File.ReadAllBytes(GetContainedPath(packageRoot, indexRelativePath));
            if (indexBytes.Length > MaxManifestBytes)
                throw Validation("The VI Scaleform scene index is too large.", indexRelativePath);
            ValidateNoDuplicateJsonProperties(indexBytes, indexRelativePath);
            index = JsonDocument.Parse(indexBytes, new JsonDocumentOptions { MaxDepth = 64 });
        }
        catch (JsonException error)
        {
            throw Validation("The VI Scaleform scene index is not valid supported JSON.", indexRelativePath, error);
        }

        using (index)
        {
            if (index.RootElement.ValueKind != JsonValueKind.Array)
                throw Validation("The VI Scaleform scene index must be an array.", indexRelativePath);

            var sceneIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var scene in index.RootElement.EnumerateArray())
            {
                if (scene.ValueKind != JsonValueKind.Object ||
                    !scene.TryGetProperty("refs", out var refs) || refs.ValueKind != JsonValueKind.Object ||
                    !refs.TryGetProperty("id", out var idElement) ||
                    idElement.ValueKind != JsonValueKind.String)
                {
                    throw Validation("Each VI Scaleform scene index entry must provide refs.id.", indexRelativePath);
                }

                string id = idElement.GetString()!;
                if (id is not ("00" or "01" or "02" or "03" or "04" or "05" or "06" or "07" or "08" or "09" or
                    "10" or "11" or "12" or "13" or "14" or "15" or "16" or "17" or "18" or "19" or
                    "20" or "21" or "22" or "23" or "24" or "25" or "26" or "27" or "28" or "29" or
                    "30" or "31" or "32" or "33" or "34" or "35" or "36") || !sceneIds.Add(id))
                {
                    throw Validation($"VI Scaleform scene ID '{id}' is unsupported or duplicated.", indexRelativePath);
                }

                if (!scene.TryGetProperty("count", out var count) || count.ValueKind != JsonValueKind.Number ||
                    !count.TryGetInt32(out int frameCount) || frameCount is < 1 or > 10_000 ||
                    !scene.TryGetProperty("fps", out var fps) || fps.ValueKind != JsonValueKind.Number ||
                    !fps.TryGetDouble(out double frameRate) || !double.IsFinite(frameRate) || frameRate is <= 0 or > 240)
                {
                    throw Validation($"VI Scaleform scene '{id}' has invalid frame timing.", indexRelativePath);
                }

                string sceneRelativePath = $"{sceneDirectory}/{id}.json";
                if (!optionalFiles.Contains(sceneRelativePath, StringComparer.Ordinal))
                    throw Validation($"optionalFiles must include '{sceneRelativePath}'.", manifestPath);

                ValidateViScaleformScene(packageRoot, optionalFiles, sceneRelativePath, id);
            }

            if (sceneIds.Count != 37 || Enumerable.Range(0, 37).Any(sceneNumber =>
                !sceneIds.Contains(sceneNumber.ToString("D2", System.Globalization.CultureInfo.InvariantCulture))))
            {
                throw Validation("The VI Scaleform index must contain scenes 00 through 36; playback skips scene 01 and loops 02 through 36.", indexRelativePath);
            }
        }
    }

    private static void ValidateViScaleformScene(
        string packageRoot,
        IReadOnlyList<string> optionalFiles,
        string sceneRelativePath,
        string expectedId)
    {
        try
        {
            var sceneBytes = File.ReadAllBytes(GetContainedPath(packageRoot, sceneRelativePath));
            if (sceneBytes.Length > MaxManifestBytes)
                throw Validation($"VI Scaleform scene '{expectedId}' is too large.", sceneRelativePath);
            ValidateNoDuplicateJsonProperties(sceneBytes, sceneRelativePath);
            using var scene = JsonDocument.Parse(sceneBytes, new JsonDocumentOptions { MaxDepth = 64 });
            var root = scene.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("refs", out var refs) || refs.ValueKind != JsonValueKind.Object ||
                !refs.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String || id.GetString() != expectedId ||
                !root.TryGetProperty("objects", out var objects) || objects.ValueKind != JsonValueKind.Object)
            {
                throw Validation($"VI Scaleform scene '{expectedId}' has an invalid object table.", sceneRelativePath);
            }

            foreach (var item in objects.EnumerateObject())
            {
                if (item.Value.ValueKind != JsonValueKind.Object || !item.Value.TryGetProperty("kind", out var kind) ||
                    kind.ValueKind != JsonValueKind.String)
                {
                    throw Validation($"VI Scaleform object '{item.Name}' has an invalid kind.", sceneRelativePath);
                }
                if (kind.GetString() != "image")
                    continue;
                if (!item.Value.TryGetProperty("url", out var urlElement) || urlElement.ValueKind != JsonValueKind.String)
                    throw Validation($"VI Scaleform image '{item.Name}' has no local URL.", sceneRelativePath);

                string url = urlElement.GetString()!;
                ValidateRelativePath(url, sceneRelativePath);
                if (!string.Equals(Path.GetExtension(url), ".webp", StringComparison.OrdinalIgnoreCase))
                    throw Validation($"VI Scaleform image '{url}' must use WebP.", sceneRelativePath);
                string imagePath = $"media/scenes-v2/{url}";
                if (!optionalFiles.Contains(imagePath, StringComparer.Ordinal))
                    throw Validation($"optionalFiles must include '{imagePath}'.", sceneRelativePath);
            }
        }
        catch (JsonException error)
        {
            throw Validation($"VI Scaleform scene '{expectedId}' is not valid supported JSON.", sceneRelativePath, error);
        }
    }

    private static IReadOnlyList<string> ValidateFrameList(
        List<string?>? frames,
        string propertyName,
        string packageRoot,
        bool allowEmpty)
    {
        if (frames is null)
            throw Validation($"{propertyName} is required and must be an array.", packageRoot);
        if (frames.Count > MaxFramesPerSequence)
            throw Validation($"{propertyName} exceeds the {MaxFramesPerSequence} frame limit.", packageRoot);
        if (!allowEmpty && frames.Count == 0)
            throw Validation($"{propertyName} must contain at least one frame.", packageRoot);

        var result = new List<string>(frames.Count);
        foreach (var frame in frames)
        {
            if (string.IsNullOrEmpty(frame))
                throw Validation($"{propertyName} cannot contain empty paths.", packageRoot);
            ValidateRelativePath(frame, packageRoot);
            if (frame == ManifestFileName)
                throw Validation($"{propertyName} cannot reference theme.json.", packageRoot);
            result.Add(frame);
        }

        return Array.AsReadOnly(result.ToArray());
    }

    private static IReadOnlyList<string> ValidateOptionalFiles(
        List<string?>? optionalFiles,
        string packageRoot,
        string manifestPath)
    {
        if (optionalFiles is null)
            return Array.Empty<string>();
        if (optionalFiles.Count > MaxFileCount)
            throw Validation($"optionalFiles exceeds the {MaxFileCount} file limit.", manifestPath);

        var result = new List<string>(optionalFiles.Count);
        var seenFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in optionalFiles)
        {
            if (string.IsNullOrEmpty(file))
                throw Validation("optionalFiles cannot contain empty paths.", manifestPath);
            ValidateRelativePath(file, packageRoot);
            if (file == ManifestFileName)
                throw Validation("optionalFiles cannot reference theme.json.", manifestPath);
            if (!seenFiles.Add(file))
                throw Validation($"Duplicate optionalFiles entry '{file}'.", manifestPath);
            result.Add(file);
        }

        return Array.AsReadOnly(result.ToArray());
    }

    private static IReadOnlyList<LauncherThemeSound> ValidateSounds(
        List<LauncherThemeSoundManifest?>? sounds,
        string packageRoot,
        string manifestPath)
    {
        if (sounds is null)
            throw Validation("buttonSounds is required and must be an array.", manifestPath);
        if (sounds.Count > MaxButtonSounds)
            throw Validation($"buttonSounds exceeds the {MaxButtonSounds} sound limit.", manifestPath);

        var result = new List<LauncherThemeSound>(sounds.Count);
        var soundKeys = new HashSet<(string ProfileId, string Id)>();
        var profileLabels = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var sound in sounds)
        {
            if (sound is null || !IsAsciiSlug(sound.ProfileId, maxLength: 64))
                throw Validation("Each button sound must have a valid lowercase ASCII profileId.", manifestPath);
            if (!IsDisplayText(sound.ProfileLabel, maxLength: 128))
                throw Validation($"Button sound profile '{sound.ProfileId}' must have a non-empty profileLabel of at most 128 characters.", manifestPath);
            if (!IsAsciiSlug(sound.Id, maxLength: 64))
                throw Validation("Each button sound must have a valid lowercase ASCII id.", manifestPath);
            if (!soundKeys.Add((sound.ProfileId!, sound.Id!)))
                throw Validation($"Duplicate button sound id '{sound.Id}' in profile '{sound.ProfileId}'.", manifestPath);
            if (profileLabels.TryGetValue(sound.ProfileId!, out var existingProfileLabel) &&
                !string.Equals(existingProfileLabel, sound.ProfileLabel, StringComparison.Ordinal))
            {
                throw Validation($"All button sounds in profile '{sound.ProfileId}' must use the same profileLabel.", manifestPath);
            }
            profileLabels[sound.ProfileId!] = sound.ProfileLabel!;
            if (!IsDisplayText(sound.Label, maxLength: 128))
                throw Validation($"Button sound '{sound.Id}' must have a non-empty label of at most 128 characters.", manifestPath);
            if (string.IsNullOrEmpty(sound.File))
                throw Validation($"Button sound '{sound.Id}' is missing its file path.", manifestPath);

            ValidateRelativePath(sound.File, packageRoot);
            if (sound.File == ManifestFileName)
                throw Validation($"Button sound '{sound.Id}' cannot reference theme.json.", manifestPath);
            if (!IsSoundExtension(sound.File))
                throw Validation($"Button sound '{sound.Id}' must use the .wav or .mp3 extension.", manifestPath);
            result.Add(new LauncherThemeSound(
                sound.ProfileId!, sound.ProfileLabel!, sound.Id!, sound.Label!, sound.File));
        }

        return Array.AsReadOnly(result.ToArray());
    }

    private static FileInventory ReadDirectoryInventory(string packageRoot)
    {
        var files = new HashSet<string>(StringComparer.Ordinal);
        var allPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pendingDirectories = new Stack<string>();
        pendingDirectories.Push(packageRoot);
        var entryCount = 0;
        long totalFileBytes = 0;

        while (pendingDirectories.Count > 0)
        {
            var directory = pendingDirectories.Pop();
            foreach (var entryPath in Directory.EnumerateFileSystemEntries(directory))
            {
                entryCount++;
                if (entryCount > MaxArchiveEntryCount)
                    throw Validation($"The installed theme exceeds the {MaxArchiveEntryCount} filesystem-entry limit.", packageRoot);

                var attributes = File.GetAttributes(entryPath);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    throw Validation("Reparse points and symbolic links are not allowed in a theme package.", entryPath);

                var relativePath = Path.GetRelativePath(packageRoot, entryPath)
                    .Replace(Path.DirectorySeparatorChar, '/');
                ValidateRelativePath(relativePath, entryPath);
                if (!allPaths.Add(relativePath))
                    throw Validation($"The theme contains duplicate or case-colliding path '{relativePath}'.", entryPath);

                if ((attributes & FileAttributes.Directory) != 0)
                {
                    pendingDirectories.Push(entryPath);
                    continue;
                }

                files.Add(relativePath);
                if (files.Count > MaxFileCount)
                    throw Validation($"The installed theme exceeds the {MaxFileCount} file limit.", packageRoot);
                var length = new FileInfo(entryPath).Length;
                if (length <= 0)
                    throw Validation($"Theme file '{relativePath}' is empty.", entryPath);
                if (length > MaxSingleFileBytes)
                    throw Validation($"Theme file '{relativePath}' exceeds the {MaxSingleFileBytes} byte limit.", entryPath);
                try
                {
                    totalFileBytes = checked(totalFileBytes + length);
                }
                catch (OverflowException error)
                {
                    throw Validation("The installed theme's total size overflows the supported limit.", packageRoot, error);
                }
                if (totalFileBytes > LegacyInstalledBytes)
                    throw Validation("The installed theme exceeds the legacy total size limit.", packageRoot);
            }
        }

        return new FileInventory(files, totalFileBytes);
    }

    private static void ValidateNoDuplicateJsonProperties(byte[] utf8Json, string manifestPath)
    {
        try
        {
            using var document = JsonDocument.Parse(utf8Json, new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
                MaxDepth = 32
            });
            ValidateObjectProperties(document.RootElement, manifestPath);
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException)
        {
            throw Validation("theme.json is not valid supported JSON.", manifestPath, error);
        }
    }

    private static void ValidateObjectProperties(JsonElement element, string manifestPath)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject())
            {
                if (!names.Add(property.Name))
                    throw Validation($"theme.json contains duplicate property '{property.Name}'.", manifestPath);
                ValidateObjectProperties(property.Value, manifestPath);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
                ValidateObjectProperties(item, manifestPath);
        }
        else if (element.ValueKind == JsonValueKind.String)
        {
            // JsonDocument defers validation of escaped UTF-16 until strings are decoded.
            _ = element.GetString();
        }
    }

    private static void ValidateImageExtension(string relativePath, string sourcePath)
    {
        var extension = Path.GetExtension(relativePath);
        if (!string.Equals(extension, ".png", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(extension, ".jpg", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(extension, ".jpeg", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(extension, ".webp", StringComparison.OrdinalIgnoreCase))
        {
            throw Validation($"Frame '{relativePath}' must use png, jpg, jpeg, or webp.", sourcePath);
        }
    }

    private static string? ValidateOptionalVideoPath(string? relativePath, string packageRoot, string manifestPath,
        string propertyName = "launcherIntroVideo")
    {
        if (relativePath is null)
            return null;
        ValidateRelativePath(relativePath, packageRoot);
        if (relativePath == ManifestFileName)
            throw Validation($"{propertyName} cannot reference theme.json.", manifestPath);
        // The WebView resolves this path as a URL. Reject escapes and fragments rather
        // than allowing a filename to address a different resource after URL parsing.
        if (propertyName == "gameLaunchLoopVideo" && relativePath.IndexOfAny(['%', '#']) >= 0)
            throw Validation("gameLaunchLoopVideo must not contain URL escapes or fragments.", manifestPath);
        ValidateVideoExtension(relativePath, manifestPath);
        return relativePath;
    }

    private static string? ValidateAudioPath(string? relativePath, string packageRoot, string manifestPath)
    {
        if (relativePath is null)
            return null;
        ValidateRelativePath(relativePath, packageRoot);
        if (Path.GetExtension(relativePath).ToLowerInvariant() is not (".mp3" or ".opus" or ".m4a"))
            throw Validation($"Theme audio '{relativePath}' must use the .mp3, .opus, or .m4a extension.", manifestPath);
        return relativePath;
    }

    private static IReadOnlyList<string> ValidateAudioTracks(List<string?>? tracks, string packageRoot, string manifestPath)
    {
        if (tracks is null)
            return Array.Empty<string>();
        if (tracks.Count > 16)
            throw Validation("gameLaunchAudioTracks must contain no more than 16 tracks.", manifestPath);
        return tracks.Select(track => ValidateAudioPath(track, packageRoot, manifestPath) ??
            throw Validation("gameLaunchAudioTracks cannot contain empty paths.", manifestPath)).ToArray();
    }

    private static void ValidateVideoExtension(string relativePath, string sourcePath)
    {
        if (!string.Equals(Path.GetExtension(relativePath), ".mp4", StringComparison.OrdinalIgnoreCase))
            throw Validation($"Theme video '{relativePath}' must use the .mp4 extension.", sourcePath);
    }

    /// <summary>按钮音效支持的扩展名。</summary>
    private static bool IsSoundExtension(string relativePath) =>
        Path.GetExtension(relativePath).ToLowerInvariant() is ".wav" or ".mp3";

    /// <summary>按钮音效的实际内容检查：wav 看 RIFF/WAVE 头，mp3 看 ID3 或帧同步。</summary>
    private static void ValidateSoundFile(string fullPath, string relativePath)
    {
        if (!IsSoundExtension(relativePath))
            throw Validation($"Button sound '{relativePath}' must use the .wav or .mp3 extension.", fullPath);

        using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        Span<byte> header = stackalloc byte[12];
        int read = stream.Read(header);
        bool wave = read >= 12 &&
            (header[..4].SequenceEqual("RIFF"u8) || header[..4].SequenceEqual("RF64"u8)) &&
            header[8..12].SequenceEqual("WAVE"u8);
        if (wave)
            return;
        bool mp3 = read >= 3 && header[..3].SequenceEqual("ID3"u8)
            || read >= 2 && header[0] == 0xFF && (header[1] & 0xE0) == 0xE0;
        if (!mp3)
            throw Validation($"Button sound '{relativePath}' is neither a WAVE file nor an MP3 stream.", fullPath);
    }
    private static void ValidateWaveFile(string fullPath, string relativePath)
    {
        using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        Span<byte> header = stackalloc byte[12];
        var read = stream.Read(header);
        var riffOrRf64 = read >= header.Length &&
            (header[..4].SequenceEqual("RIFF"u8) || header[..4].SequenceEqual("RF64"u8));
        if (!riffOrRf64 || !header[8..12].SequenceEqual("WAVE"u8))
            throw Validation($"Button sound '{relativePath}' is not a RIFF/RF64 WAVE file.", fullPath);
    }

    internal static void ValidateRelativePath(string relativePath, string sourcePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath) || relativePath.Length > MaxPathLength ||
            relativePath.Contains('\\') || relativePath.StartsWith("/", StringComparison.Ordinal) ||
            Path.IsPathRooted(relativePath) || relativePath.Contains(':'))
        {
            throw Validation($"Resource path '{relativePath}' must be a safe relative path using '/' separators.", sourcePath);
        }

        foreach (var segment in relativePath.Split('/'))
        {
            if (segment.Length == 0 || segment.Length > MaxPathSegmentLength || segment is "." or ".." ||
                segment.EndsWith(' ') || segment.EndsWith('.') || IsReservedWindowsDeviceName(segment))
            {
                throw Validation($"Resource path '{relativePath}' contains an unsafe path segment.", sourcePath);
            }

            foreach (var character in segment)
            {
                // The full path check already handles ':', backslashes and rooted paths.
                if (char.IsControl(character) || character is '<' or '>' or '"' or '|' or '?' or '*')
                {
                    throw Validation($"Resource path '{relativePath}' contains an invalid filename character.", sourcePath);
                }
            }
        }
    }

    internal static string GetContainedPath(string rootPath, string relativePath)
    {
        var fullRoot = Path.GetFullPath(rootPath);
        var rootWithSeparator = Path.EndsInDirectorySeparator(fullRoot)
            ? fullRoot
            : fullRoot + Path.DirectorySeparatorChar;
        var destinationPath = Path.GetFullPath(Path.Combine(
            fullRoot,
            relativePath.Replace('/', Path.DirectorySeparatorChar)));

        if (!destinationPath.StartsWith(rootWithSeparator, StringComparison.OrdinalIgnoreCase))
            throw Validation($"Resource path '{relativePath}' escapes its package directory.", rootPath);
        return destinationPath;
    }

    private static bool IsReservedWindowsDeviceName(string segment)
    {
        int dot = segment.IndexOf('.');
        var baseName = (dot < 0 ? segment : segment[..dot]).TrimEnd(' ');
        if (baseName.Equals("CON", StringComparison.OrdinalIgnoreCase) ||
            baseName.Equals("PRN", StringComparison.OrdinalIgnoreCase) ||
            baseName.Equals("AUX", StringComparison.OrdinalIgnoreCase) ||
            baseName.Equals("NUL", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return baseName.Length == 4 &&
               (baseName.StartsWith("COM", StringComparison.OrdinalIgnoreCase) ||
                baseName.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)) &&
               baseName[3] is >= '1' and <= '9' or '¹' or '²' or '³';
    }

    private static bool IsAsciiSlug(string? value, int maxLength)
    {
        if (string.IsNullOrEmpty(value) || value.Length > maxLength || value[0] == '-' || value[^1] == '-')
            return false;

        var previousWasHyphen = false;
        foreach (var character in value)
        {
            var isHyphen = character == '-';
            var isAsciiLowerOrDigit = character is >= 'a' and <= 'z' or >= '0' and <= '9';
            if ((!isHyphen && !isAsciiLowerOrDigit) || (isHyphen && previousWasHyphen))
                return false;
            previousWasHyphen = isHyphen;
        }
        return true;
    }

    private static bool IsDisplayText(string? value, int maxLength) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= maxLength && !value.Any(char.IsControl);

    private static LauncherThemePack CopyWithRootPath(LauncherThemePack pack, string rootPath) => new(
        pack.Id,
        pack.DisplayName,
        pack.GameVariant,
        pack.DanmakuColorId,
        pack.DanmakuAccent,
        pack.LoadingTextLayout,
        pack.FrameDurationMilliseconds,
        pack.LauncherIntroVideo,
        pack.LauncherIntroAudio,
        pack.GameLaunchAudioTracks,
        pack.LauncherIntroFrames,
        pack.OptionalFiles,
        pack.GameLaunchIntroFrames,
        pack.GameLaunchLoopFrames,
        pack.ButtonSounds,
        Path.GetFullPath(rootPath),
        pack.GameLaunchLoopVideo,
        pack.Skin,
        pack.MinLauncherVersion) { ManifestDigest = pack.ManifestDigest };

    private static bool TryGetAttributes(string path, out FileAttributes attributes)
    {
        try
        {
            attributes = File.GetAttributes(path);
            return true;
        }
        catch (FileNotFoundException)
        {
            attributes = default;
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            attributes = default;
            return false;
        }
    }

    private static bool PathEntryExists(string path) => TryGetAttributes(path, out _);

    private static void EnsureOrdinaryDirectory(string path, FileAttributes attributes, string message)
    {
        if ((attributes & FileAttributes.Directory) == 0 || (attributes & FileAttributes.ReparsePoint) != 0)
            throw new LauncherThemePackStoreException(message, path);
    }

    private static bool IsStagingDirectoryName(string name)
    {
        string suffix;
        if (name.StartsWith(BackupStagingPrefix, StringComparison.Ordinal))
            suffix = name[BackupStagingPrefix.Length..];
        else if (name.StartsWith(StagingPrefix, StringComparison.Ordinal))
            suffix = name[StagingPrefix.Length..];
        else
            return false;
        if (suffix.Length != 32)
            return false;
        foreach (var character in suffix)
        {
            if (character is not (>= '0' and <= '9') and not (>= 'a' and <= 'f'))
                return false;
        }
        return true;
    }

    private sealed record StagingCandidate(string Path, string Id);

    private static bool IsStoreReadError(Exception error) =>
        error is LauncherThemePackStoreException or IOException or UnauthorizedAccessException
            or ArgumentException or InvalidDataException or NotSupportedException or System.Security.SecurityException;

    private List<StagingCandidate> ScanInterruptedStaging()
    {
        var result = new List<StagingCandidate>();
        foreach (var path in Directory.EnumerateFileSystemEntries(_rootPath))
        {
            string name = Path.GetFileName(path);
            if (!name.StartsWith(BackupStagingPrefix, StringComparison.Ordinal) ||
                !IsStagingDirectoryName(name))
                continue;
            FileAttributes attributes;
            try
            {
                attributes = File.GetAttributes(path);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                continue;
            }
            if ((attributes & FileAttributes.ReparsePoint) != 0 || (attributes & FileAttributes.Directory) == 0)
                continue;
            try
            {
                var pack = LoadPackFromDirectory(path, expectedDirectoryId: null);
                result.Add(new StagingCandidate(path, pack.Id));
            }
            catch (Exception error) when (IsStoreReadError(error))
            {
                // Insufficient evidence that this reserved folder belongs to an
                // interrupted operation; never guess-delete it.
            }
        }
        return result;
    }

    /// <summary>
    /// Reclaims abandoned extractions separately from exchange backups. A validated
    /// backup returns to a missing destination; a validated live theme makes its backup
    /// redundant. Ordinary staging directories are never promoted or deleted by name,
    /// and every ambiguous or damaged case is left untouched.
    /// </summary>
    private void RecoverInterruptedOperations()
    {
        if (!TryGetAttributes(_rootPath, out var rootAttributes))
            return;
        EnsureOrdinaryDirectory(_rootPath, rootAttributes, "The theme store root must be a normal directory.");
        foreach (var path in Directory.EnumerateDirectories(_rootPath, StagingPrefix + "*"))
            TryReclaimExtraction(path);
        var staged = ScanInterruptedStaging();
        if (staged.Count == 0)
            return;

        foreach (var group in staged.GroupBy(item => item.Id, StringComparer.Ordinal))
        {
            if (group.Count() != 1) continue;
            var candidate = group.First();
            string destination = Path.Combine(_rootPath, candidate.Id);
            try
            {
                if (!PathEntryExists(destination))
                {
                    Directory.Move(candidate.Path, destination);
                    continue;
                }
                _ = LoadPackFromDirectory(destination, expectedDirectoryId: candidate.Id);
                TryDeleteStagingDirectory(candidate.Path);
            }
            catch (Exception error) when (IsStoreReadError(error))
            {
                // Retry on the next load. A damaged destination must never cost the user their backup.
            }
        }
    }

    /// <summary>Removes only validated exchange backups for the theme being uninstalled.</summary>
    private void RemoveVerifiedBackups(string id)
    {
        foreach (var candidate in ScanInterruptedStaging()
                     .Where(item => string.Equals(item.Id, id, StringComparison.Ordinal)))
        {
            DeleteDirectoryTreeWithoutFollowingReparsePoints(candidate.Path);
        }
    }

    private void TryDeleteStagingDirectory(string stagingPath)
    {
        try
        {
            var fullStagingPath = Path.GetFullPath(stagingPath);
            if (!string.Equals(Path.GetDirectoryName(fullStagingPath), _rootPath, StringComparison.OrdinalIgnoreCase) ||
                !IsStagingDirectoryName(Path.GetFileName(fullStagingPath)) ||
                !PathEntryExists(fullStagingPath))
            {
                return;
            }
            DeleteDirectoryTreeWithoutFollowingReparsePoints(fullStagingPath);
        }
        catch (IOException)
        {
            // Preserve the original install/validation/cancellation exception if cleanup cannot finish.
        }
        catch (UnauthorizedAccessException)
        {
            // A stale staging folder can be removed on a later run; do not mask the original failure.
        }
    }

    private static void EnsureNoReparsePointsRecursively(string rootPath)
    {
        var pendingDirectories = new Stack<string>();
        pendingDirectories.Push(rootPath);
        while (pendingDirectories.Count > 0)
        {
            foreach (var entryPath in Directory.EnumerateFileSystemEntries(pendingDirectories.Pop()))
            {
                var attributes = File.GetAttributes(entryPath);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    throw Validation("A theme containing a reparse point cannot be uninstalled.", entryPath);
                if ((attributes & FileAttributes.Device) != 0)
                    throw new LauncherThemePackStoreException("A theme contains an unsupported filesystem entry.", entryPath);
                if ((attributes & FileAttributes.Directory) != 0)
                    pendingDirectories.Push(entryPath);
            }
        }
    }

    private static void DeleteDirectoryTreeRejectingReparsePoints(string path)
    {
        var attributes = File.GetAttributes(path);
        if ((attributes & FileAttributes.ReparsePoint) != 0)
            throw Validation("A theme containing a reparse point cannot be uninstalled.", path);
        if ((attributes & FileAttributes.Directory) == 0)
            throw new LauncherThemePackStoreException("The uninstall target is not a directory.", path);

        foreach (var childPath in Directory.EnumerateFileSystemEntries(path))
        {
            var childAttributes = File.GetAttributes(childPath);
            if ((childAttributes & FileAttributes.ReparsePoint) != 0)
                throw Validation("A theme containing a reparse point cannot be uninstalled.", childPath);
            if ((childAttributes & FileAttributes.Directory) != 0)
                DeleteDirectoryTreeRejectingReparsePoints(childPath);
            else
                File.Delete(childPath);
        }
        Directory.Delete(path);
    }
    private static void DeleteDirectoryTreeWithoutFollowingReparsePoints(string path)
    {
        var attributes = File.GetAttributes(path);
        if ((attributes & FileAttributes.ReparsePoint) != 0)
        {
            if ((attributes & FileAttributes.Directory) != 0)
                Directory.Delete(path);
            else
                File.Delete(path);
            return;
        }
        if ((attributes & FileAttributes.Directory) == 0)
        {
            File.Delete(path);
            return;
        }

        foreach (var childPath in Directory.EnumerateFileSystemEntries(path))
            DeleteDirectoryTreeWithoutFollowingReparsePoints(childPath);
        Directory.Delete(path);
    }

    private static LauncherThemePackValidationException Validation(
        string message,
        string? sourcePath = null,
        Exception? innerException = null) => new(message, sourcePath, innerException);

    private sealed record ValidatedArchiveEntry(ZipArchiveEntry Entry, string RelativePath, bool IsDirectory);
    private sealed record FileInventory(HashSet<string> Files, long Bytes);
    private sealed record ValidatedManifest(
        string Id,
        string DisplayName,
        string GameVariant,
        string? DanmakuColorId,
        string? DanmakuAccent,
        LauncherThemeLoadingTextLayout LoadingTextLayout,
        int FrameDurationMilliseconds,
        string? LauncherIntroVideo,
        string? LauncherIntroAudio,
        IReadOnlyList<string> GameLaunchAudioTracks,
        IReadOnlyList<string> LauncherIntroFrames,
        IReadOnlyList<string> OptionalFiles,
        IReadOnlyList<string> GameLaunchIntroFrames,
        IReadOnlyList<string> GameLaunchLoopFrames,
        IReadOnlyList<LauncherThemeSound> ButtonSounds,
        string? GameLaunchLoopVideo,
        bool HasLegacyContent);
}
