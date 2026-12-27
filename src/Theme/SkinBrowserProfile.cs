using System.IO;

namespace LauncherVI;

// Each WebView owns its own in-private profile. Keep a sibling lock outside Chromium's tree
// so a crash can be cleaned up on the next start without touching another live session.
internal sealed class SkinBrowserProfile : IDisposable
{
    private const string Suffix = ".vi-skin-lease";
    private static ReadOnlySpan<byte> Signature => "LauncherVI/SkinWebView/1"u8;
    private readonly string _root;
    private FileStream? _lease;
    internal string Folder { get; }

    internal SkinBrowserProfile(string root)
    {
        _root = Path.GetFullPath(root);
        if ((Directory.CreateDirectory(_root).Attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Invalid skin data directory.");
        Folder = Path.Combine(_root, Guid.NewGuid().ToString("N"));
        if (Directory.Exists(Folder)) throw new IOException("Profile already exists.");
        _lease = File.Open(Folder + Suffix, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            _lease.Write(Signature);
            _lease.Flush();
            if ((Directory.CreateDirectory(Folder).Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Invalid skin profile.");
        }
        catch
        {
            _lease.Dispose();
            throw;
        }
    }

    internal static void Collect(string root)
    {
        try
        {
            root = Path.GetFullPath(root);
            if (!Directory.Exists(root) || (File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0) return;
            foreach (string marker in Directory.EnumerateFiles(root, "*" + Suffix).Take(32))
                Reclaim(root, marker);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private static bool Reclaim(string root, string marker)
    {
        string folder = marker[..^Suffix.Length];
        if (Path.GetDirectoryName(folder) != root || !Guid.TryParseExact(Path.GetFileName(folder), "N", out _)) return true;
        try
        {
            if (!File.Exists(marker) || ((File.GetAttributes(root) | File.GetAttributes(marker)) & FileAttributes.ReparsePoint) != 0)
                return true;
            using (var lease = File.Open(marker, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                if (lease.Length != Signature.Length) return true;
                Span<byte> proof = stackalloc byte[Signature.Length];
                lease.ReadExactly(proof);
                if (!proof.SequenceEqual(Signature)) return true;
                if (Directory.Exists(folder))
                {
                    if ((File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0) return true;
                    Directory.Delete(folder, recursive: true);
                }
            }
            File.Delete(marker);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }

    public void Dispose()
    {
        var lease = Interlocked.Exchange(ref _lease, null);
        if (lease is null) return;
        lease.Dispose();
        string marker = Folder + Suffix;
        // The browser process may still hold files open for a short period after Close.
        _ = Task.Run(async () =>
        {
            for (int attempt = 0; attempt < 12; attempt++)
            {
                await Task.Delay(500).ConfigureAwait(false);
                if (Reclaim(_root, marker)) break;
            }
        });
    }
}
