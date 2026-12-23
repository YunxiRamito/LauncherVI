using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace LauncherVI.Updates;

internal sealed class UpdateHelperStaging
{
    internal const string ManifestFileName = "LauncherVI.UpdateHelper.files";
    internal const string HelperExecutableFileName = "LauncherVI.UpdateHelper.exe";
    internal const string ActiveLockFileName = ".active.lock";
    internal const long FreeSpaceReserveBytes = 1024 * 1024;
    private const int ErrorAlreadyExists = 183;
    private const int ErrorFilenameTooLong = 206;
    private const int MaxManifestEntries = 16_384;
    private const long MaxPayloadBytes = 8L * 1024 * 1024 * 1024;

    private UpdateHelperStaging(string directoryPath, IReadOnlyList<PayloadFile> files, long totalBytes)
    {
        DirectoryPath = directoryPath;
        HelperExecutablePath = Path.Combine(directoryPath, HelperExecutableFileName);
        Files = files.Select(file => file.RelativePath).ToArray();
        TotalBytes = totalBytes;
    }

    internal string DirectoryPath { get; }
    internal string HelperExecutablePath { get; }
    internal IReadOnlyList<string> Files { get; }
    internal long TotalBytes { get; }

    internal static string GetRuntimeRoot(string installDirectory)
    {
        string install = Path.TrimEndingDirectorySeparator(Path.GetFullPath(installDirectory));
        string parent = Directory.GetParent(install)?.FullName
            ?? throw new InvalidOperationException("The installation directory cannot be a volume root.");
        return Path.Combine(parent, ".launchervi-update-runtime");
    }

    internal static async Task<UpdateHelperStaging> CreateAsync(string installDirectory, string stagingParent,
        long additionalRequiredBytes = 0, CancellationToken cancellationToken = default)
    {
        if (additionalRequiredBytes < 0) throw new ArgumentOutOfRangeException(nameof(additionalRequiredBytes));
        string install = Path.TrimEndingDirectorySeparator(Path.GetFullPath(installDirectory));
        string parent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(stagingParent));
        EnsureNoReparsePoints(install);
        EnsureNoReparsePoints(parent);
        Directory.CreateDirectory(parent);
        EnsureNoReparsePoints(parent);

        string manifestPath = Path.Combine(install, ManifestFileName);
        EnsureNoReparsePoints(manifestPath);
        IReadOnlyList<PayloadFile> files = await ReadManifestAsync(install, manifestPath, cancellationToken);
        long totalBytes = files.Sum(file => file.Length);
        EnsureAvailableSpace(parent, checked(totalBytes + additionalRequiredBytes + FreeSpaceReserveBytes));

        string staging = CreateUniqueDirectory(parent, "helper-");
        try
        {
            CreateActiveLockFile(staging).Dispose();
            foreach (PayloadFile file in files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string destination = Path.Combine(staging, file.RelativePath.Replace('/', Path.DirectorySeparatorChar));
                string destinationDirectory = Path.GetDirectoryName(destination)!;
                Directory.CreateDirectory(destinationDirectory);
                EnsureNoReparsePoints(destinationDirectory);
                await CopyFileAsync(file.SourcePath, destination, cancellationToken);
            }

            EnsureNoReparsePoints(Path.Combine(staging, HelperExecutableFileName));
            return new UpdateHelperStaging(staging, files, totalBytes);
        }
        catch
        {
            TryDeleteManagedSlot(parent, staging, "helper-");
            throw;
        }
    }

    /// <summary>
    /// Synchronous staging path safe for unhandled crash handlers (no async SynchronizationContext hops).
    /// </summary>
    internal static UpdateHelperStaging CreateSync(string installDirectory, string stagingParent, long additionalRequiredBytes = 0)
    {
        if (additionalRequiredBytes < 0) throw new ArgumentOutOfRangeException(nameof(additionalRequiredBytes));
        string install = Path.TrimEndingDirectorySeparator(Path.GetFullPath(installDirectory));
        string parent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(stagingParent));
        EnsureNoReparsePoints(install);
        EnsureNoReparsePoints(parent);
        Directory.CreateDirectory(parent);
        EnsureNoReparsePoints(parent);

        string manifestPath = Path.Combine(install, ManifestFileName);
        EnsureNoReparsePoints(manifestPath);
        IReadOnlyList<PayloadFile> files = ReadManifestSync(install, manifestPath);
        long totalBytes = files.Sum(file => file.Length);
        EnsureAvailableSpace(parent, checked(totalBytes + additionalRequiredBytes + FreeSpaceReserveBytes));

        string staging = CreateUniqueDirectory(parent, "helper-");
        try
        {
            CreateActiveLockFile(staging).Dispose();
            foreach (PayloadFile file in files)
            {
                string destination = Path.Combine(staging, file.RelativePath.Replace('/', Path.DirectorySeparatorChar));
                string destinationDirectory = Path.GetDirectoryName(destination)!;
                Directory.CreateDirectory(destinationDirectory);
                EnsureNoReparsePoints(destinationDirectory);
                File.Copy(file.SourcePath, destination, overwrite: false);
            }

            EnsureNoReparsePoints(Path.Combine(staging, HelperExecutableFileName));
            return new UpdateHelperStaging(staging, files, totalBytes);
        }
        catch
        {
            TryDeleteManagedSlot(parent, staging, "helper-");
            throw;
        }
    }

    internal static FileStream OpenActiveLock(string directoryPath)
    {
        string path = Path.Combine(Path.TrimEndingDirectorySeparator(Path.GetFullPath(directoryPath)), ActiveLockFileName);
        EnsureNoReparsePoints(path);
        return new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.WriteThrough);
    }

    internal static FileStream CreateActiveLockFile(string directoryPath)
    {
        string path = Path.Combine(Path.TrimEndingDirectorySeparator(Path.GetFullPath(directoryPath)), ActiveLockFileName);
        EnsureNoReparsePoints(path);
        return new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.WriteThrough);
    }

    internal static string CreateUniqueDirectory(string parentDirectory, string prefix)
    {
        string parent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(parentDirectory));
        if (prefix.Length == 0 || prefix.Any(ch => ch is '\0' or '\\' or '/'))
            throw new ArgumentException("The directory prefix is invalid.", nameof(prefix));
        Directory.CreateDirectory(parent);
        EnsureNoReparsePoints(parent);

        for (int attempt = 0; attempt != 8; attempt++)
        {
            string candidate = Path.Combine(parent, prefix + Guid.NewGuid().ToString("N"));
            if (CreateDirectoryNew(candidate))
            {
                EnsureNoReparsePoints(candidate);
                return candidate;
            }
        }

        throw new IOException("Could not allocate a new update directory.");
    }

    internal static void EnsureSameVolume(string firstPath, string secondPath)
    {
        string firstRoot = Path.GetPathRoot(Path.GetFullPath(firstPath)) ?? throw new IOException("The first update path has no volume root.");
        string secondRoot = Path.GetPathRoot(Path.GetFullPath(secondPath)) ?? throw new IOException("The second update path has no volume root.");
        if (!StringComparer.OrdinalIgnoreCase.Equals(firstRoot, secondRoot))
            throw new IOException("Update staging and transaction paths must use the same volume.");
    }

    internal static void EnsureAvailableSpace(string path, long requiredBytes)
    {
        if (requiredBytes < 0) throw new ArgumentOutOfRangeException(nameof(requiredBytes));
        string fullPath = Path.GetFullPath(path);
        string volume = Path.GetPathRoot(fullPath) ?? throw new IOException("The update path has no volume root.");
        try
        {
            long available = new DriveInfo(volume).AvailableFreeSpace;
            if (available < requiredBytes)
                throw new IOException($"Insufficient free space for the update staging area; required {requiredBytes} bytes, available {available} bytes.");
        }
        catch (ArgumentException error)
        {
            throw new IOException("Could not determine free space for the update staging area.", error);
        }
    }

    internal static void TryCleanupStale(string parentDirectory, string prefix, TimeSpan minimumAge)
    {
        try
        {
            CleanupStale(parentDirectory, prefix, minimumAge);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or DirectoryNotFoundException
            or ArgumentException or InvalidDataException or InvalidOperationException or System.Security.SecurityException)
        {
            // Stale slot cleanup is best effort and must never abort an active update or rollback.
        }
    }

    internal static void CleanupStale(string parentDirectory, string prefix, TimeSpan minimumAge)
    {
        if (minimumAge < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(minimumAge));
        string parent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(parentDirectory));
        ValidateManagedParent(parent);
        if (!Directory.Exists(parent)) return;
        DateTime cutoff = DateTime.UtcNow - minimumAge;
        foreach (string directory in Directory.EnumerateDirectories(parent, prefix + "*", SearchOption.TopDirectoryOnly))
        {
            try
            {
                ValidateManagedSlotLocation(parent, directory, prefix);
                if (Directory.GetLastWriteTimeUtc(directory) > cutoff) continue;
                string marker = Path.Combine(directory, ActiveLockFileName);
                if (!File.Exists(marker))
                {
                    // A slot older than minimumAge without an active marker cannot be a live slot still being created;
                    // reclaim it as an orphan left behind by an interrupted cleanup or failed directory deletion.
                    TryDeleteOrphanedSlot(parent, directory, prefix);
                    continue;
                }
                EnsureNoReparsePoints(marker);
                bool unlocked;
                using (FileStream? active = TryOpenExclusive(marker))
                    unlocked = active is not null;
                if (!unlocked) continue;
                bool deleted = TryDeleteManagedSlot(parent, directory, prefix);
                if (deleted && (Directory.Exists(directory) || File.Exists(marker)))
                    throw new InvalidOperationException("Update cleanup reported success while the slot or marker still exists.");
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or DirectoryNotFoundException
                or InvalidDataException or InvalidOperationException)
            {
                // Another updater may still be creating or removing this slot, or a single corrupt slot was encountered.
            }
        }
    }

    internal static void CleanupAfterUse(string parentDirectory, string path, string prefix)
        => TryDeleteManagedSlot(parentDirectory, path, prefix);

    internal static bool TryDeleteManagedSlot(string parentDirectory, string path, string prefix)
    {
        try
        {
            string parent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(parentDirectory));
            string fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            ValidateManagedParent(parent);
            ValidateManagedSlot(parent, fullPath, prefix);
            if (!Directory.Exists(fullPath)) return true;
            EnsureNoReparseTree(fullPath);
            if (!DeleteManagedContents(fullPath)) return false;
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or DirectoryNotFoundException)
        {
            return !Directory.Exists(path);
        }
    }

    private static bool TryDeleteOrphanedSlot(string parentDirectory, string path, string prefix)
    {
        try
        {
            string parent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(parentDirectory));
            string fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            ValidateManagedParent(parent);
            ValidateManagedSlotLocation(parent, fullPath, prefix);
            if (!Directory.Exists(fullPath)) return true;
            if (File.Exists(Path.Combine(fullPath, ActiveLockFileName))) return false;
            EnsureNoReparseTree(fullPath);
            return DeleteManagedContents(fullPath);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or DirectoryNotFoundException)
        {
            return !Directory.Exists(path);
        }
    }

    private static void ValidateManagedParent(string parent)
    {
        EnsureNoReparsePoints(parent);
        string name = Path.GetFileName(parent);
        if (name is not ("staging" or "transactions"))
            throw new InvalidDataException("The update cleanup parent is not an approved directory.");
        string runtimeRoot = Directory.GetParent(parent)?.FullName
            ?? throw new InvalidDataException("The update cleanup parent has no runtime root.");
        if (Path.GetFileName(runtimeRoot) != ".launchervi-update-runtime")
            throw new InvalidDataException("The update cleanup parent is not under the approved runtime root.");
    }

    private static void ValidateManagedSlotLocation(string parent, string path, string prefix)
    {
        if (prefix is not ("helper-" or "tx-"))
            throw new ArgumentException("The update slot prefix is not approved.", nameof(prefix));
        string fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        string expectedParent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(parent));
        string parentPrefix = expectedParent + Path.DirectorySeparatorChar;
        if (!fullPath.StartsWith(parentPrefix, StringComparison.OrdinalIgnoreCase)
            || Path.GetDirectoryName(fullPath) is not { } actualParent
            || !StringComparer.OrdinalIgnoreCase.Equals(Path.TrimEndingDirectorySeparator(actualParent), expectedParent)
            || !System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileName(fullPath),
                $"\\A{System.Text.RegularExpressions.Regex.Escape(prefix)}[0-9a-f]{{32}}\\z",
                System.Text.RegularExpressions.RegexOptions.CultureInvariant | System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            throw new InvalidDataException("The update cleanup slot is not an approved GUID directory.");
        EnsureNoReparsePoints(fullPath);
    }

    private static void ValidateManagedSlot(string parent, string path, string prefix)
    {
        ValidateManagedSlotLocation(parent, path, prefix);
        string fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        string marker = Path.Combine(fullPath, ActiveLockFileName);
        if (!File.Exists(marker)) throw new InvalidDataException("The update cleanup slot has no active marker.");
        EnsureNoReparsePoints(marker);
    }

    private static bool DeleteManagedContents(string slot)
    {
        string marker = Path.Combine(slot, ActiveLockFileName);
        var directories = new List<string>();
        try
        {
            foreach (string entry in Directory.EnumerateFileSystemEntries(slot, "*", SearchOption.AllDirectories))
            {
                if (StringComparer.OrdinalIgnoreCase.Equals(entry, marker)) continue;
                if (Directory.Exists(entry)) directories.Add(entry);
                else File.Delete(entry);
            }
            directories.Sort((left, right) => right.Length.CompareTo(left.Length));
            foreach (string directory in directories) Directory.Delete(directory, recursive: false);
            bool hadMarker = File.Exists(marker);
            if (hadMarker) File.Delete(marker);
            try
            {
                Directory.Delete(slot, recursive: false);
            }
            catch (DirectoryNotFoundException)
            {
                return true;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                if (hadMarker)
                {
                    // Restore the marker so a transient directory lock never leaves an unmarked poison slot.
                    try
                    {
                        using var restored = new FileStream(marker, FileMode.CreateNew, FileAccess.ReadWrite,
                            FileShare.None, 1, FileOptions.WriteThrough);
                    }
                    catch (Exception restoreError) when (restoreError is IOException or UnauthorizedAccessException or DirectoryNotFoundException)
                    {
                        // Orphan cleanup in CleanupStale will still reclaim the slot on the next run.
                    }
                }
                return false;
            }
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or DirectoryNotFoundException)
        {
            // Keep the marker when any payload or child directory is still locked.
            return false;
        }
    }
    internal static void EnsureNoReparseTree(string root)
    {
        EnsureNoReparsePoints(root);
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count != 0)
        {
            string directory = pending.Pop();
            foreach (string entry in Directory.EnumerateFileSystemEntries(directory, "*", SearchOption.TopDirectoryOnly))
            {
                FileAttributes attributes = File.GetAttributes(entry);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Update cleanup refuses to recurse through a reparse point.");
                if ((attributes & FileAttributes.Directory) != 0) pending.Push(entry);
            }
        }
    }

    private static async Task<IReadOnlyList<PayloadFile>> ReadManifestAsync(string install, string manifestPath,
        CancellationToken cancellationToken)
    {
        var result = new List<PayloadFile>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using var input = new FileStream(manifestPath, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.Asynchronous);
        using var reader = new StreamReader(input, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true),
            detectEncodingFromByteOrderMarks: true);
        while (await reader.ReadLineAsync(cancellationToken) is { } line)
        {
            if (line.Length == 0) throw new InvalidDataException("The helper file manifest contains an empty entry.");
            string relativePath = ValidateRelativePath(line);
            if (!seen.Add(relativePath)) throw new InvalidDataException("The helper file manifest contains a duplicate entry.");
            string sourcePath = Path.GetFullPath(Path.Combine(install, relativePath.Replace('/', Path.DirectorySeparatorChar)));
            string installPrefix = install + Path.DirectorySeparatorChar;
            if (!sourcePath.StartsWith(installPrefix, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The helper file manifest escapes the installation directory.");
            EnsureNoReparsePoints(sourcePath);
            FileInfo info = new(sourcePath);
            if (!info.Exists || (info.Attributes & FileAttributes.Directory) != 0)
                throw new FileNotFoundException("A helper file listed in the publish manifest is missing.", sourcePath);
            if (info.Length > MaxPayloadBytes) throw new InvalidDataException("A helper file is too large.");
            result.Add(new PayloadFile(relativePath, sourcePath, info.Length));
            if (result.Count > MaxManifestEntries) throw new InvalidDataException("The helper file manifest has too many entries.");
        }

        string[] required = [
            HelperExecutableFileName,
            "LauncherVI.UpdateHelper.dll",
            "LauncherVI.UpdateHelper.deps.json",
            "LauncherVI.UpdateHelper.runtimeconfig.json",
        ];
        foreach (string name in required)
            if (!seen.Contains(name)) throw new InvalidDataException($"The helper file manifest is missing '{name}'.");
        if (result.Count == 0) throw new InvalidDataException("The helper file manifest is empty.");
        return result;
    }

    private static IReadOnlyList<PayloadFile> ReadManifestSync(string install, string manifestPath)
    {
        var result = new List<PayloadFile>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var input = new FileStream(manifestPath, FileMode.Open, FileAccess.Read, FileShare.Read, 4096);
        using var reader = new StreamReader(input, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true),
            detectEncodingFromByteOrderMarks: true);
        while (reader.ReadLine() is { } line)
        {
            if (line.Length == 0) throw new InvalidDataException("The helper file manifest contains an empty entry.");
            string relativePath = ValidateRelativePath(line);
            if (!seen.Add(relativePath)) throw new InvalidDataException("The helper file manifest contains a duplicate entry.");
            string sourcePath = Path.GetFullPath(Path.Combine(install, relativePath.Replace('/', Path.DirectorySeparatorChar)));
            string installPrefix = install + Path.DirectorySeparatorChar;
            if (!sourcePath.StartsWith(installPrefix, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The helper file manifest escapes the installation directory.");
            EnsureNoReparsePoints(sourcePath);
            FileInfo info = new(sourcePath);
            if (!info.Exists || (info.Attributes & FileAttributes.Directory) != 0)
                throw new FileNotFoundException("A helper file listed in the publish manifest is missing.", sourcePath);
            if (info.Length > MaxPayloadBytes) throw new InvalidDataException("A helper file is too large.");
            result.Add(new PayloadFile(relativePath, sourcePath, info.Length));
            if (result.Count > MaxManifestEntries) throw new InvalidDataException("The helper file manifest has too many entries.");
        }

        string[] required = [
            HelperExecutableFileName,
            "LauncherVI.UpdateHelper.dll",
            "LauncherVI.UpdateHelper.deps.json",
            "LauncherVI.UpdateHelper.runtimeconfig.json",
        ];
        foreach (string name in required)
            if (!seen.Contains(name)) throw new InvalidDataException($"The helper file manifest is missing '{name}'.");
        if (result.Count == 0) throw new InvalidDataException("The helper file manifest is empty.");
        return result;
    }

    private static string ValidateRelativePath(string value)
    {
        if (value.Length > 1024 || Path.IsPathRooted(value) || value.StartsWith('/') || value.StartsWith('\\')
            || value.Contains(':') || value.Contains('\0'))
            throw new InvalidDataException("The helper file manifest contains an unsafe path.");
        string normalized = value.Replace('\\', '/');
        string[] segments = normalized.Split('/');
        if (segments.Any(segment => segment.Length == 0 || segment is "." or ".." || segment.EndsWith('.') || segment.EndsWith(' ')
            || segment.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
            || System.Text.RegularExpressions.Regex.IsMatch(segment,
                @"\A(?:CON|PRN|AUX|NUL|COM[1-9¹²³]|LPT[1-9¹²³])(?:[.]|\z)",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase)))
            throw new InvalidDataException("The helper file manifest contains an unsafe path.");
        return normalized;
    }

    private static async Task CopyFileAsync(string sourcePath, string destinationPath, CancellationToken cancellationToken)
    {
        await using FileStream source = new(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, 131072, FileOptions.Asynchronous | FileOptions.SequentialScan);
        await using FileStream destination = new(destinationPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 131072, FileOptions.Asynchronous | FileOptions.WriteThrough);
        byte[] buffer = new byte[131072];
        long copied = 0;
        int read;
        while ((read = await source.ReadAsync(buffer, cancellationToken)) != 0)
        {
            await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            copied = checked(copied + read);
        }
        await destination.FlushAsync(cancellationToken);
        if (copied != source.Length) throw new IOException("A helper file changed while it was being staged.");
    }

    private static FileStream? TryOpenExclusive(string path)
    {
        try { return new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Delete); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    private static bool CreateDirectoryNew(string path)
    {
        if (CreateDirectoryW(path, IntPtr.Zero)) return true;
        int error = Marshal.GetLastWin32Error();
        if (error == ErrorAlreadyExists) return false;
        throw StagingDirectoryError(error);
    }

    internal static Exception StagingDirectoryError(int error)
    {
        var cause = new Win32Exception(error, "Could not create the update staging directory.");
        return error == ErrorFilenameTooLong
            ? new UpdateHelperPathTooLongException(cause,
                $"Windows could not create the update staging directory at its current path (Win32 {error}).")
            : cause;
    }

    private sealed record PayloadFile(string RelativePath, string SourcePath, long Length);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateDirectoryW(string path, IntPtr securityAttributes);

    private static void EnsureNoReparsePoints(string path) => UpdateInstallTransaction.EnsureNoReparsePoints(path);
}
