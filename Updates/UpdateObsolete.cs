using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace LauncherVI.Updates;

// Only a reviewed artifact in the promoted application's embedded catalog can be
// retired. No path or digest is taken from pending-update.json or the network.
internal static class UpdateObsolete
{
    internal sealed record Artifact(string Version, long Size, string Sha256);
    internal sealed record Entry(string Path, Artifact[] Artifacts);

    internal static Entry[] ReadCatalog()
    {
        using var stream = typeof(UpdateObsolete).Assembly.GetManifestResourceStream("LauncherVI.Updates.ObsoleteFiles.json")
            ?? throw new InvalidDataException("Missing retired-file catalog.");
        return JsonSerializer.Deserialize<Entry[]>(stream, new JsonSerializerOptions(JsonSerializerDefaults.Web))
            ?? throw new InvalidDataException("Invalid retired-file catalog.");
    }

    internal static void AfterPromotion(string install, string currentVersion, Action<string>? log)
    {
        if (!OperatingSystem.IsWindows() || UpdateVersion.Compare(UpdateVersion.Comparable(currentVersion), "2.0.2.0") <= 0)
            return;
        Entry[] entries;
        try { entries = ReadCatalog(); }
        catch (Exception e) when (e is IOException or InvalidDataException or JsonException)
        {
            log?.Invoke("Skipped retired files because the embedded catalog could not be read.");
            return;
        }
        foreach (Entry entry in entries)
        {
            try { Retire(install, entry); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException
                or System.Security.SecurityException or CryptographicException)
            {
                log?.Invoke($"Kept retired application file '{entry.Path}' ({e.GetType().Name}).");
            }
        }
    }

    internal static void Retire(string install, Entry entry)
    {
        if (!OperatingSystem.IsWindows()) return;
        string relative = UpdateInstallTransaction.OverlayJournal.ValidateSafeRelativePath(entry.Path);
        string file = Path.GetFullPath(Path.Combine(install, relative));
        if (!File.Exists(file)) return;
        UpdateInstallTransaction.EnsureNoReparsePoints(file);

        // Hold the same exclusive handle from the first read through disposition.
        // A competing writer, a link, or a redirected ancestor must never turn a
        // successful digest check into a path-based deletion of a different file.
        const uint readAndDelete = 0x80010000, openExisting = 3, openReparsePoint = 0x00200000;
        using var handle = CreateFileW(file, readAndDelete, FileShare.None, IntPtr.Zero, openExisting,
            openReparsePoint, IntPtr.Zero);
        if (handle.IsInvalid || (File.GetAttributes(handle) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            return;
        string expected = @"\\?\" + file;
        char[] buffer = new char[expected.Length + 1];
        if (GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Length, 0) != expected.Length ||
            !expected.AsSpan().Equals(buffer.AsSpan(0, expected.Length), StringComparison.OrdinalIgnoreCase))
            return;

        using var input = new FileStream(handle, FileAccess.Read);
        if (!entry.Artifacts.Any(a => a.Size == input.Length)) return;
        string sha = Convert.ToHexString(SHA256.HashData(input));
        if (!entry.Artifacts.Any(a => a.Size == input.Length && a.Sha256 == sha)) return;
        const int fileDispositionInfo = 4;
        byte delete = 1;
        if (!SetFileInformationByHandle(handle, fileDispositionInfo, ref delete, sizeof(byte)))
            throw new IOException("The operating system declined retired-file cleanup.");
    }

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share, IntPtr security,
        uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, [Out] char[] buffer, uint length, uint flags);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle file, int infoClass, ref byte delete, uint size);
}
