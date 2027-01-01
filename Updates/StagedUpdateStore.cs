using System.Security.Cryptography;
using System.Text.Json;

namespace LauncherVI.Updates;

/// <summary>The path and signed identity travel together, independently of any later feed check.</summary>
public sealed record VerifiedUpdatePackage(UpdateRelease Release, string FilePath)
{
    public bool Matches(UpdateRelease candidate)
    {
        if (!StringComparer.Ordinal.Equals(candidate.Channel, Release.Channel)
            || !StringComparer.Ordinal.Equals(candidate.Version, Release.Version)
            || !StringComparer.Ordinal.Equals(candidate.PackageFile, Release.PackageFile)
            || !StringComparer.Ordinal.Equals(candidate.Runtime, Release.Runtime)
            || !StringComparer.OrdinalIgnoreCase.Equals(candidate.Sha256, Release.Sha256)
            || candidate.SizeBytes != Release.SizeBytes)
            return false;

        try
        {
            var file = new FileInfo(FilePath);
            return file.Exists && file.Length == Release.SizeBytes && !file.Attributes.HasFlag(FileAttributes.ReparsePoint);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or System.Security.SecurityException)
        {
            return false;
        }
    }
}

public sealed record StagedUpdateRecord(
    int Schema,
    string TargetVersion,
    string FeedUri,
    string ManifestBase64,
    string PackageFile,
    string PackagePath,
    string Sha256,
    long SizeBytes,
    string Runtime,
    string StagedAtUtc);

/// <summary>
/// Persists metadata for a background-downloaded, signature-verified update package
/// waiting to be applied on a clean exit. A later launch only restores the staged state.
/// </summary>
public static class StagedUpdateStore
{
    private static readonly object Publication = new();
    public const string FileName = "staged-update.json";

    public static string GetMetadataPath(string stagingDirectory) =>
        Path.Combine(Path.TrimEndingDirectorySeparator(Path.GetFullPath(stagingDirectory)), FileName);

    public static bool CanApplyNow(string? installDirectory, string installedVersion, string targetVersion)
    {
        if (string.IsNullOrWhiteSpace(installDirectory) || UpdateReclamation.PendingExists(installDirectory))
            return false;
        if (!UpdateVersion.IsValid(installedVersion))
            return false;
        string comparable = UpdateVersion.Comparable(targetVersion);
        return UpdateVersion.IsValid(comparable) && UpdateVersion.Compare(comparable, installedVersion) > 0;
    }

    public static void Save(string stagingDirectory, UpdateRelease release, string packagePath)
    {
        ArgumentNullException.ThrowIfNull(release);
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(stagingDirectory));
        string fullPackage = Path.GetFullPath(packagePath);
        UpdateInstallTransaction.EnsureNoReparsePoints(root);
        UpdateInstallTransaction.EnsureNoReparsePoints(fullPackage);
        if (!string.Equals(Path.GetDirectoryName(fullPackage), root, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Staged package must reside directly inside the staging directory.");

        var record = new StagedUpdateRecord(
            Schema: 1,
            TargetVersion: UpdateVersion.Comparable(release.Version),
            FeedUri: release.FeedUri.AbsoluteUri,
            ManifestBase64: Convert.ToBase64String(release.ExportSignedManifest()),
            PackageFile: release.PackageFile,
            PackagePath: fullPackage,
            Sha256: release.Sha256.ToLowerInvariant(),
            SizeBytes: release.SizeBytes,
            Runtime: release.Runtime,
            StagedAtUtc: DateTimeOffset.UtcNow.ToString("O"));

        string path = GetMetadataPath(root);
        string tempPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(record);
        try
        {
            using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                stream.Write(json);
                stream.Flush(flushToDisk: true);
            }
            lock (Publication) File.Move(tempPath, path, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            throw;
        }
    }

    private static byte[]? ReadBoundedMetadata(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (file.Length is <= 0 or > 262_144) return null;
        byte[] bytes = new byte[(int)file.Length];
        file.ReadExactly(bytes);
        return bytes;
    }

    public static void Clear(string stagingDirectory, string? knownPackagePath = null) =>
        ClearCore(stagingDirectory, knownPackagePath, null, null);

    public static void ClearVerified(string stagingDirectory, VerifiedUpdatePackage package) =>
        ClearCore(stagingDirectory, package.FilePath, package.Release, null);

    private static void ClearCore(string directory, string? package, UpdateRelease? release, Func<byte[]?, bool>? matches)
    {
        try
        {
            string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
            string path = GetMetadataPath(root);
            lock (Publication)
            {
                if (File.Exists(path))
                {
                    UpdateInstallTransaction.EnsureNoReparsePoints(path);
                    var bytes = ReadBoundedMetadata(path);
                    if (matches != null && !matches(bytes)) return;
                    StagedUpdateRecord? record = null;
                    try { if (bytes != null) record = JsonSerializer.Deserialize<StagedUpdateRecord>(bytes); }
                    catch (JsonException) { }
                    if (package != null && matches == null &&
                        (record == null || !StringComparer.OrdinalIgnoreCase.Equals(record.PackagePath, package))) return;
                    if (release != null && (record?.TargetVersion != UpdateVersion.Comparable(release.Version) ||
                        !StringComparer.OrdinalIgnoreCase.Equals(record?.Sha256, release.Sha256))) return;
                    package ??= record?.PackagePath;
                    File.Delete(path);
                }
                else if (matches != null) return;
                if (!string.IsNullOrWhiteSpace(package)) UpdatePackageCleanup.Release(root, package);
            }
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException
            or ArgumentException or System.Security.SecurityException)
        {
            // Best-effort cleanup.
        }
    }

    /// <summary>
    /// Loads and re-validates a previously staged update package against the embedded trust profile,
    /// current launcher version, and on-disk package size &amp; SHA-256. Any invalid or obsolete record is cleared.
    /// </summary>
    public static bool TryLoadValid(
        string stagingDirectory,
        string installedVersion,
        out UpdateRelease? release,
        out string? packagePath,
        out string? reason,
        string? installedRuntime = null) =>
        TryLoadValid(stagingDirectory, installedVersion, out release, out packagePath, out reason, installedRuntime, default);

    public static bool TryLoadValid(string stagingDirectory, string installedVersion, out UpdateRelease? release,
        out string? packagePath, out string? reason, string? installedRuntime, CancellationToken cancellation)
    {
        using var client = new UpdateFeedClient();
        return TryLoadValid(client, stagingDirectory, installedVersion, out release, out packagePath,
            out reason, installedRuntime, cancellation);
    }

    internal static bool TryLoadValid(UpdateFeedClient client, string stagingDirectory, string installedVersion,
        out UpdateRelease? release, out string? packagePath, out string? reason,
        string? installedRuntime, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        release = null;
        packagePath = null;
        reason = null;

        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(stagingDirectory));
        string path = GetMetadataPath(root);
        if (!File.Exists(path))
            return false;

        byte[]? snapshot = null;
        bool read = false;
        bool Same(byte[]? bytes) => snapshot == null ? bytes == null :
            bytes != null && snapshot.AsSpan().SequenceEqual(bytes);
        void Discard(string? package = null)
        {
            cancellation.ThrowIfCancellationRequested();
            if (read) ClearCore(root, package, null, Same);
        }

        try
        {
            UpdateInstallTransaction.EnsureNoReparsePoints(root);
            UpdateInstallTransaction.EnsureNoReparsePoints(path);
            snapshot = ReadBoundedMetadata(path);
            read = true;
            if (snapshot is not { } metadata)
            {
                reason = "invalid-metadata-size";
                Discard();
                return false;
            }

            var record = JsonSerializer.Deserialize<StagedUpdateRecord>(metadata);
            if (record is null || record.Schema != 1
                || string.IsNullOrWhiteSpace(record.FeedUri)
                || string.IsNullOrWhiteSpace(record.ManifestBase64)
                || string.IsNullOrWhiteSpace(record.PackagePath))
            {
                reason = "invalid-metadata";
                Discard();
                return false;
            }

            string fullPackage = Path.GetFullPath(record.PackagePath);
            if (!string.Equals(Path.GetDirectoryName(fullPackage), root, StringComparison.OrdinalIgnoreCase)
                || !File.Exists(fullPackage))
            {
                reason = "missing-package";
                Discard(fullPackage);
                return false;
            }

            UpdateInstallTransaction.EnsureNoReparsePoints(fullPackage);
            if (!UpdateVersion.IsValid(installedVersion))
            {
                reason = "invalid-installed-version";
                return false;
            }

            if (!UpdateTrustConfiguration.Compiled.IsConfigured)
            {
                reason = "trust-not-configured";
                return false;
            }

            byte[] envelope = Convert.FromBase64String(record.ManifestBase64);
            var feedUri = new Uri(record.FeedUri, UriKind.Absolute);
            cancellation.ThrowIfCancellationRequested();
            UpdateRelease verified = client.VerifyConfiguredEnvelope(envelope, feedUri);
            string comparable = UpdateVersion.Comparable(verified.Version);
            if (!string.Equals(comparable, record.TargetVersion, StringComparison.Ordinal)
                || !string.Equals(verified.Runtime, record.Runtime, StringComparison.Ordinal)
                || !string.Equals(verified.PackageFile, record.PackageFile, StringComparison.Ordinal)
                || !string.Equals(verified.Sha256, record.Sha256, StringComparison.OrdinalIgnoreCase)
                || verified.SizeBytes != record.SizeBytes)
            {
                reason = "manifest-mismatch";
                Discard(fullPackage);
                return false;
            }

            if (UpdateVersion.Compare(comparable, installedVersion) <= 0)
            {
                reason = "already-up-to-date";
                Discard(fullPackage);
                return false;
            }

            if (installedRuntime is not null && !UpdateRuntimeIdentity.Matches(installedRuntime, verified.Runtime))
            {
                reason = "runtime-mismatch";
                Discard(fullPackage);
                return false;
            }

            var pkgInfo = new FileInfo(fullPackage);
            if (pkgInfo.Length != verified.SizeBytes)
            {
                reason = "package-size-mismatch";
                Discard(fullPackage);
                return false;
            }

            byte[] actualHash;
            using (var stream = new FileStream(fullPackage, FileMode.Open, FileAccess.Read, FileShare.Read))
                actualHash = SHA256.HashData(stream);
            if (!CryptographicOperations.FixedTimeEquals(actualHash, Convert.FromHexString(verified.Sha256)))
            {
                reason = "package-hash-mismatch";
                Discard(fullPackage);
                return false;
            }

            cancellation.ThrowIfCancellationRequested();
            if (!Same(ReadBoundedMetadata(path)))
            {
                reason = "staging-changed";
                return false;
            }
            release = verified;
            packagePath = fullPackage;
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException
            or InvalidOperationException or JsonException or FormatException or ArgumentException
            or CryptographicException or System.Security.SecurityException)
        {
            reason = error.GetType().Name;
            Discard();
            return false;
        }
    }
}
