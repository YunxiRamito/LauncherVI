namespace LauncherVI.Updates;

/// <summary>Only the original ZIP downloaded by UpdateFeedClient, never the helper's transaction copy.</summary>
public static class UpdatePackageCleanup
{
    // A configured staging root may be shared. Only the caller that just downloaded
    // a package knows which specific file it owns there.
    public static void Release(string stagingDirectory, string packagePath)
    {
        try
        {
            if (!Path.IsPathFullyQualified(stagingDirectory) || !Path.IsPathFullyQualified(packagePath)) return;
            string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(stagingDirectory));
            string path = Path.GetFullPath(packagePath);
            if (Path.GetFileName(root) != "staging" || !string.Equals(Path.GetDirectoryName(path), root, StringComparison.Ordinal))
                return;
            TryRemove(path, null);
        }
        catch (Exception error) when (CanSkip(error)) { }
    }

    /// <summary>Best-effort startup sweep of the launcher's default staging directory only.</summary>
    public static void CleanupExpired(string stagingDirectory, string? activePackage, CancellationToken cancellationToken = default)
    {
        try
        {
            if (!Path.IsPathFullyQualified(stagingDirectory)) return;
            string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(stagingDirectory));
            string suffix = Path.DirectorySeparatorChar + Path.Combine("Ramirinko",
                UpdateTrustConfiguration.Compiled.StagingProductDirectory, "Updates", "staging");
            if (!root.EndsWith(suffix, StringComparison.Ordinal) || !Directory.Exists(root)) return;
            UpdateInstallTransaction.EnsureNoReparsePoints(root);
            DateTime cutoff = DateTime.UtcNow.AddDays(-1);
            foreach (string path in Directory.EnumerateFiles(root, "*", SearchOption.TopDirectoryOnly))
            {
                if (cancellationToken.IsCancellationRequested) break;
                if (!string.Equals(path, activePackage, StringComparison.OrdinalIgnoreCase))
                    TryRemove(path, cutoff);
            }
        }
        catch (Exception error) when (CanSkip(error)) { }
    }

    private static void TryRemove(string path, DateTime? cutoff)
    {
        try
        {
            string name = Path.GetFileName(path);
            // A killed downloader can also leave <download>.zip.<guid>.partial.
            bool partial = name.EndsWith(".partial", StringComparison.Ordinal);
            if (cutoff.HasValue && partial)
            {
                const int suffix = 1 + 32 + 8;
                if (name.Length <= suffix || name[^suffix] != '.' || !IsUpdaterId(name.AsSpan(name.Length - suffix + 1, 32)))
                    return;
                name = name[..^suffix];
            }
            // A crash can also leave a patch, its partial download, or a ZIP being rebuilt.
            // Direct release remains limited to the exact completed package.
            if (cutoff.HasValue)
            {
                const string patch = ".delta", rebuild = ".rebuild";
                if (name.EndsWith(patch, StringComparison.Ordinal)) name = name[..^patch.Length];
                else if (!partial && name.EndsWith(rebuild, StringComparison.Ordinal)) name = name[..^rebuild.Length];
            }
            if (!IsDownloadName(name)) return;
            UpdateInstallTransaction.EnsureNoReparsePoints(path);
            // Exclude open readers/writers and keep the handle across the age check and deletion.
            using var file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Delete);
            if ((File.GetAttributes(file) & (FileAttributes.ReparsePoint | FileAttributes.Directory | FileAttributes.ReadOnly)) != 0 ||
                (cutoff is { } oldest && File.GetLastWriteTimeUtc(file) > oldest))
                return;
            File.Delete(path);
        }
        catch (Exception error) when (CanSkip(error)) { }
    }

    private static bool IsDownloadName(string name)
    {
        const string prefix = "-LauncherVI-";
        const string extension = ".zip";
        int start = 32 + prefix.Length;
        if (name.Length <= start + extension.Length || name.Length > start + 64 + extension.Length ||
            !name.AsSpan(32).StartsWith(prefix, StringComparison.Ordinal) || !name.EndsWith(extension, StringComparison.Ordinal) ||
            !IsUpdaterId(name.AsSpan(0, 32)))
            return false;
        // Use the signed feed's version grammar, including its legacy release labels.
        return UpdateVersion.IsValid(UpdateVersion.Comparable(name[start..^extension.Length]));
    }

    private static bool IsUpdaterId(ReadOnlySpan<char> value) =>
        Guid.TryParseExact(value, "N", out var id) && value.SequenceEqual(id.ToString("N"))
        && value[12] == '4' && value[16] is '8' or '9' or 'a' or 'b';

    private static bool CanSkip(Exception error) => error is IOException or UnauthorizedAccessException
        or ArgumentException or NotSupportedException or OverflowException or System.Security.SecurityException;
}
