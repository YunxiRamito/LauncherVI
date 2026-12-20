using System.IO;
using System.Security.Cryptography;
using LauncherVI.Engine;

namespace LauncherVI;

// The cache never supplies an install path. Each consumer owns a disposable, verified staging copy.
internal static class WorkshopPackageCache
{
    internal const long Budget = 4L << 30;
    private static readonly SemaphoreSlim[] Gates = Enumerable.Range(0, 32).Select(_ => new SemaphoreSlim(1)).ToArray();
    private static string Root => Path.Combine(LauncherPaths.CacheDir, "workshop-packages");

    private static bool Valid(string? hash) => hash is { Length: 64 } && hash.All(Uri.IsHexDigit);
    private static bool SafeRoot() => !LauncherPaths.HasReparsePoint(LauncherPaths.DataDir, Root);
    private static bool Optional(Exception e) => e is IOException or UnauthorizedAccessException or CryptographicException;
    private static void Remove(string path)
    {
        try { File.Delete(path); } catch (Exception e) when (Optional(e)) { }
    }

    internal static async Task<string> FetchAsync(string destination, string? hash, long size,
        Func<Task<string>> download, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (!Valid(hash)) return await download().ConfigureAwait(false);
        var digest = hash!.ToLowerInvariant();
        var gate = Gates[Convert.ToByte(digest[..2], 16) % Gates.Length];
        await gate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            string name = digest + ".bin";
            if (SafeRoot() && LauncherPaths.TryResolveFileInside(Root, name, out var cached))
            {
                try
                {
                    if (await CopyVerifiedAsync(cached, destination, digest, size, cancellation).ConfigureAwait(false))
                    {
                        try { File.SetLastWriteTimeUtc(cached, DateTime.UtcNow); } catch (Exception e) when (Optional(e)) { }
                        return digest;
                    }
                    Remove(cached);
                }
                catch (Exception e) when (Optional(e)) { }
            }
            cancellation.ThrowIfCancellationRequested();
            var actual = await download().ConfigureAwait(false);
            if (!digest.Equals(actual, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException();
            await RememberAsync(destination, digest, size, cancellation).ConfigureAwait(false);
            return actual;
        }
        finally { gate.Release(); }
    }

    internal static async Task RememberAsync(string source, string hash, long size, CancellationToken cancellation)
    {
        if (!Valid(hash) || !SafeRoot()) return;
        var path = Path.Combine(Root, hash.ToLowerInvariant() + ".bin");
        var part = path + "." + Guid.NewGuid().ToString("N") + ".part";
        try
        {
            Directory.CreateDirectory(Root);
            if (!SafeRoot() || File.Exists(path)) return;
            if (!await CopyVerifiedAsync(source, part, hash, size, cancellation).ConfigureAwait(false)) return;
            try { File.Move(part, path); }
            finally { Remove(part); }
            Trim(Budget);
        }
        catch (Exception e) when (Optional(e)) { } // Read-only cache / disk full must not block installation.
    }

    private static async Task<bool> CopyVerifiedAsync(string source, string destination, string hash,
        long size, CancellationToken cancellation)
    {
        await using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true);
        if (input.Length is <= 0 or > (1L << 30) || size > 0 && input.Length != size) return false;
        bool created = false, keep = false;
        try
        {
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
            {
                created = true;
                var buffer = new byte[81920];
                int n;
                while ((n = await input.ReadAsync(buffer, cancellation).ConfigureAwait(false)) > 0)
                {
                    sha.AppendData(buffer, 0, n);
                    await output.WriteAsync(buffer.AsMemory(0, n), cancellation).ConfigureAwait(false);
                }
                if (output.Length != input.Length) return false;
            }
            cancellation.ThrowIfCancellationRequested();
            keep = Convert.ToHexString(sha.GetHashAndReset()).Equals(hash, StringComparison.OrdinalIgnoreCase);
            return keep;
        }
        finally { if (created && !keep) Remove(destination); }
    }

    internal static void Trim(long budget)
    {
        if (!SafeRoot()) return;
        long used = 0;
        foreach (var file in new DirectoryInfo(Root).EnumerateFiles("*.bin")
            .Where(f => Valid(Path.GetFileNameWithoutExtension(f.Name)) && !f.Attributes.HasFlag(FileAttributes.ReparsePoint))
            .OrderByDescending(f => f.LastWriteTimeUtc))
        {
            used += file.Length;
            if (used > budget) Remove(file.FullName);
        }
    }
}
