using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

namespace LauncherVI.Engine;

/// <summary>Shared immutable packages. Keys come from the trusted catalog or a verified local import.
/// Reads for display do not refresh retention. Only verified staging copies are handed to installers.</summary>
internal static class DownloadPackageCache
{
    private static int _cleanupStarted;
    private const string Subfolder = "LauncherVI-Downloads";
    private const string Marker = ".launchervi-download-cache";
    private static string Anchor => Path.Combine(LauncherPaths.DataDir, "download-cache-root.txt");
    internal static string DefaultRoot => Path.Combine(LauncherPaths.CacheDir, "workshop-packages");
    private static readonly SemaphoreSlim[] Gates = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1)).ToArray();
    private static readonly object State = new();
    private static int _users;
    private static TaskCompletionSource? _maintenance;

    private static bool Valid(string? hash) => hash is { Length: 64 } && hash.All(char.IsAsciiHexDigit);
    private static bool Optional(Exception e) => e is IOException or UnauthorizedAccessException or
        CryptographicException or ArgumentException or NotSupportedException or JsonException;
    private static void Remove(string path)
    {
        try { File.Delete(path); } catch (Exception e) when (Optional(e)) { }
    }

    private static bool Safe(string root) =>
        Path.IsPathFullyQualified(root) && !LauncherPaths.HasReparsePoint(Path.GetPathRoot(root)!, root);

    private static bool Owned(string root) => Safe(root) &&
        (root.Equals(DefaultRoot, StringComparison.OrdinalIgnoreCase) ||
         (Path.GetFileName(root).Equals(Subfolder, StringComparison.OrdinalIgnoreCase) &&
          LauncherPaths.TryResolveFileInside(root, Marker, out _)));

    internal static string Location
    {
        get
        {
            try
            {
                if (LauncherPaths.TryResolveFileInside(LauncherPaths.DataDir, Anchor, out string file)
                    && new FileInfo(file).Length <= 8192)
                {
                    string path = File.ReadAllText(file).Trim();
                    if (Path.IsPathFullyQualified(path) && Path.GetFileName(path).Equals(Subfolder, StringComparison.OrdinalIgnoreCase))
                        return Path.GetFullPath(path);
                }
            }
            catch (Exception e) when (Optional(e)) { }
            return DefaultRoot;
        }
    }

    // Never let a port uninstall, shader purge, or cache move cross a package directory.
    private static bool Intersects(string a, string b) =>
        LauncherPaths.IsInside(a, b) || LauncherPaths.IsInside(b, a);

    internal static bool Overlaps(string path) =>
        Intersects(path, DefaultRoot) || Intersects(path, LauncherPaths.ExtrasCacheDir) || Intersects(path, Location);

    internal static bool CanChoose(string parent, params string[] protectedRoots)
    {
        try
        {
            if (!Path.IsPathFullyQualified(parent)) return false;
            var path = Path.Combine(Path.GetFullPath(parent), Subfolder);
            return !Overlaps(path) && !Intersects(path, LauncherPaths.DataDir)
                && !protectedRoots.Where(Path.IsPathFullyQualified).Any(root => Intersects(path, root));
        }
        catch (Exception e) when (Optional(e)) { return false; }
    }

    private static IEnumerable<(string Root, string Extension)> Roots()
    {
        var location = Location;
        if (Owned(location)) yield return (location, ".bin");
        if (!location.Equals(DefaultRoot, StringComparison.OrdinalIgnoreCase) && Safe(DefaultRoot))
            yield return (DefaultRoot, ".bin");
        if (Safe(LauncherPaths.ExtrasCacheDir)) yield return (LauncherPaths.ExtrasCacheDir, ".zip");
    }

    private static IEnumerable<string> Candidates(string digest)
    {
        foreach (var (root, ext) in Roots())
            if (LauncherPaths.TryResolveFileInside(root, digest + ext, out string file)) yield return file;
    }

    internal static bool Contains(string? sha256, long size = 0)
    {
        if (!Valid(sha256)) return false;
        try
        {
            return Candidates(sha256!.ToLowerInvariant()).Any(file =>
                new FileInfo(file).Length is > 0 and var length && (size <= 0 || size == length));
        }
        catch (Exception e) when (Optional(e)) { return false; }
    }

    // Batch scopes cover gaps between downloads. Per-digest leases serialize simultaneous requests,
    // including those made by different consumers, without blocking unrelated transfers on network IO.
    internal static IDisposable BeginBatch()
    {
        lock (State) _users++;
        return new Scope();
    }

    private sealed class Scope : IDisposable
    {
        private bool _disposed;
        public void Dispose()
        {
            lock (State)
            {
                if (!_disposed) _users--;
                _disposed = true;
            }
        }
    }

    internal static async Task<Lease?> AcquireAsync(string? hash, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!Valid(hash)) return null;
        string digest = hash!.ToLowerInvariant();
        var batch = BeginBatch();
        try
        {
            Task? waiting;
            lock (State) waiting = _maintenance?.Task;
            if (waiting != null) await waiting.WaitAsync(token).ConfigureAwait(false);
            var gate = Gates[Convert.ToByte(digest[..2], 16) % Gates.Length];
            await gate.WaitAsync(token).ConfigureAwait(false);
            return new Lease(digest, gate, batch);
        }
        catch { batch.Dispose(); throw; }
    }

    internal sealed class Lease(string digest, SemaphoreSlim gate, IDisposable batch) : IDisposable
    {
        public void Dispose() { gate.Release(); batch.Dispose(); }

        internal async Task<bool> RestoreAsync(string destination, long size, CancellationToken token,
            Action? validate = null, long maxBytes = 4L << 30, Func<Task>? beforePublish = null)
        {
            string temp = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
            bool publishing = false;
            try
            {
                foreach (var file in Candidates(digest))
                {
                    token.ThrowIfCancellationRequested();
                    validate?.Invoke();
                    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                    if (!await CopyVerifiedAsync(file, temp, digest, size, maxBytes, token).ConfigureAwait(false))
                    {
                        Remove(temp);
                        RemovePackage(file);
                        continue;
                    }
                    if (beforePublish is not null)
                    {
                        // A refused commit is not a cache miss. Do not retry over the network under a write lease.
                        publishing = true;
                        await beforePublish().ConfigureAwait(false);
                    }
                    token.ThrowIfCancellationRequested();
                    validate?.Invoke();
                    File.Move(temp, destination, true);
                    try { File.SetLastWriteTimeUtc(file, DateTime.UtcNow); } catch (Exception e) when (Optional(e)) { }
                    return true;
                }
            }
            catch (Exception e) when (!publishing && Optional(e)) { }
            finally { Remove(temp); }
            return false;
        }

        internal async Task StoreAsync(string source, long size, CancellationToken token)
        {
            try
            {
                string root = Location;
                if (!Owned(root) || Contains(digest, size)) return;
                Directory.CreateDirectory(root);
                if (!Owned(root)) return;
                await PublishAsync(source, root, digest, size, DateTime.UtcNow, token).ConfigureAwait(false);
            }
            catch (Exception e) when (Optional(e)) { } // Disk full or read-only cache must not block installation.
        }
    }

    private static async Task<bool> PublishAsync(string source, string root, string digest, long size,
        DateTime lastUse, CancellationToken token)
    {
        var path = Path.Combine(root, digest + ".bin");
        var part = path + "." + Guid.NewGuid().ToString("N") + ".part";
        try
        {
            if (!await CopyVerifiedAsync(source, part, digest, size, 4L << 30, token).ConfigureAwait(false)) return false;
            File.SetLastWriteTimeUtc(part, lastUse);
            File.Move(part, path);
            return true;
        }
        finally { Remove(part); }
    }

    private static async Task<bool> CopyVerifiedAsync(string source, string destination, string hash, long size,
        long maxBytes, CancellationToken cancellation)
    {
        await using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true);
        if (input.Length <= 0 || input.Length > maxBytes || size > 0 && input.Length != size) return false;
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true);
        var buffer = new byte[81920];
        int n;
        while ((n = await input.ReadAsync(buffer, cancellation).ConfigureAwait(false)) > 0)
        {
            sha.AppendData(buffer, 0, n);
            await output.WriteAsync(buffer.AsMemory(0, n), cancellation).ConfigureAwait(false);
        }
        cancellation.ThrowIfCancellationRequested();
        return output.Length == input.Length && Convert.ToHexString(sha.GetHashAndReset()).Equals(hash, StringComparison.OrdinalIgnoreCase);
    }

    private static void RemovePackage(string file)
    {
        File.Delete(file);
        if (file.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) &&
            LauncherPaths.TryResolveFileInside(LauncherPaths.ExtrasCacheDir, Path.ChangeExtension(file, ".json"), out string meta))
            Remove(meta);
    }

    private static DateTime LastUsed(FileInfo file)
    {
        // Before unified caching, extras recorded reuse in a JSON sidecar without touching the zip.
        DateTime stamp = file.LastWriteTimeUtc;
        if (file.Extension.Equals(".zip", StringComparison.OrdinalIgnoreCase) &&
            LauncherPaths.TryResolveFileInside(LauncherPaths.ExtrasCacheDir, Path.ChangeExtension(file.FullName, ".json"), out string meta))
        {
            try
            {
                if (new FileInfo(meta).Length <= 16384)
                {
                    using var json = JsonDocument.Parse(File.ReadAllBytes(meta));
                    if (json.RootElement.ValueKind == JsonValueKind.Object &&
                        json.RootElement.TryGetProperty("lastUsedAt", out var date) && date.ValueKind == JsonValueKind.String &&
                        date.TryGetDateTimeOffset(out var when) && when.UtcDateTime > stamp)
                        stamp = when.UtcDateTime;
                }
            }
            catch (Exception e) when (Optional(e)) { }
        }
        return stamp;
    }

    private static IEnumerable<FileInfo> Packages()
    {
        foreach (var (root, ext) in Roots())
        {
            if (!Directory.Exists(root)) continue;
            foreach (var file in new DirectoryInfo(root).EnumerateFiles("*" + ext))
            {
                if (Valid(Path.GetFileNameWithoutExtension(file.Name)) &&
                    LauncherPaths.TryResolveFileInside(root, file.Name, out _)) yield return file;
            }
        }
    }

    // Read-only inspection never renews the 30-day lease. Use the same whitelist as maintenance.
    internal static IEnumerable<(string Path, long Bytes, DateTime LastUsed)> Inventory()
    {
        foreach (var file in Packages())
            yield return (file.FullName, file.Length, LastUsed(file));
    }

    internal static (int Count, long Bytes) RemoveSelected(
        IReadOnlyDictionary<string, (long Bytes, DateTime LastUsed)> selected, CancellationToken token)
    {
        if (selected.Count == 0 || !TryMaintain()) return default;
        int count = 0;
        long bytes = 0;
        try
        {
            foreach (var file in Packages())
            {
                token.ThrowIfCancellationRequested();
                if (!selected.TryGetValue(file.FullName, out var expected)) continue;
                try
                {
                    file.Refresh();
                    if (!Safe(file.DirectoryName!) ||
                        !LauncherPaths.TryResolveFileInside(file.DirectoryName!, file.Name, out _) ||
                        file.Length != expected.Bytes || LastUsed(file) != expected.LastUsed) continue;
                    lock (State)
                    {
                        if (_users != 0) break;
                        RemovePackage(file.FullName);
                        count++;
                        bytes += expected.Bytes;
                    }
                }
                catch (Exception e) when (Optional(e)) { }
            }
        }
        catch (Exception e) when (Optional(e)) { }
        finally { ReleaseMaintenance(); }
        return (count, bytes);
    }

    internal static (int Count, long Bytes, DateTime? EarliestExpiry) Measure()
    {
        int count = 0;
        long bytes = 0;
        DateTime? earliest = null;
        foreach (var file in Packages())
        {
            bytes += file.Length;
            count++;
            var stamp = LastUsed(file);
            if (stamp < DateTime.MaxValue.AddDays(-30) && (!earliest.HasValue || stamp.AddDays(30) < earliest))
                earliest = stamp.AddDays(30);
        }
        return (count, bytes, earliest);
    }

    private static bool TryMaintain()
    {
        lock (State)
        {
            if (_users != 0 || _maintenance != null) return false;
            _maintenance = new(TaskCreationOptions.RunContinuationsAsynchronously);
            return true;
        }
    }

    private static void ReleaseMaintenance()
    {
        lock (State) { _maintenance!.SetResult(); _maintenance = null; }
    }

    internal static void StartCleanup()
    {
        if (Interlocked.Exchange(ref _cleanupStarted, 1) != 0) return;
        _ = Task.Run(async () =>
        {
            while (true)
            {
                bool completed = Clean();
                await Task.Delay(completed ? TimeSpan.FromDays(1) : TimeSpan.FromMinutes(30)).ConfigureAwait(false);
            }
        });
    }

    internal static bool Clean(bool all = false, DateTime? now = null)
    {
        if (!TryMaintain()) return false;
        try
        {
            bool success = true;
            var cutoff = (now ?? DateTime.UtcNow).AddDays(-30);
            foreach (var file in Packages())
            {
                lock (State) if (_users != 0) return false;
                try
                {
                    if (all || LastUsed(file) <= cutoff) RemovePackage(file.FullName);
                }
                catch (Exception e) when (Optional(e)) { success = false; }
            }
            return success;
        }
        catch (Exception e) when (Optional(e)) { return false; }
        finally { ReleaseMaintenance(); }
    }

    internal static async Task<bool> MoveAsync(string? parent)
    {
        if (!TryMaintain()) return false;
        try
        {
            string root = parent == null ? DefaultRoot : Path.Combine(Path.GetFullPath(parent), Subfolder);
            if (!Safe(root) || parent != null && !CanChoose(parent)) return false;
            // A disconnected drive must not trap the user on it. Resetting to default leaves it untouched.
            if (parent != null && !Owned(Location)) return false;
            Directory.CreateDirectory(root);
            if (!Safe(root)) return false;
            if (!Owned(root))
            {
                if (Directory.EnumerateFileSystemEntries(root).Any()) return false;
                using var marker = new FileStream(Path.Combine(root, Marker), FileMode.CreateNew, FileAccess.Write);
            }

            // Publish verified copies first. An interrupted move always leaves the old root usable.
            var originals = new List<string>();
            foreach (var file in Packages())
            {
                if (file.DirectoryName!.Equals(root, StringComparison.OrdinalIgnoreCase)) continue;
                string hash = Path.GetFileNameWithoutExtension(file.Name).ToLowerInvariant();
                string target = Path.Combine(root, hash + ".bin");
                var used = LastUsed(file);
                if (File.Exists(target))
                {
                    if (!LauncherPaths.TryResolveFileInside(root, target, out _)) return false;
                    using var stream = File.OpenRead(target);
                    if (!Convert.ToHexString(await SHA256.HashDataAsync(stream).ConfigureAwait(false))
                        .Equals(hash, StringComparison.OrdinalIgnoreCase)) return false;
                    stream.Close();
                    if (File.GetLastWriteTimeUtc(target) < used) File.SetLastWriteTimeUtc(target, used);
                }
                else if (!await PublishAsync(file.FullName, root, hash, file.Length, used, default).ConfigureAwait(false))
                    return false;
                originals.Add(file.FullName);
            }
            LauncherPaths.WriteAllTextAtomic(Anchor, parent == null ? "" : root);
            foreach (var file in originals)
            {
                try { RemovePackage(file); } catch (Exception e) when (Optional(e)) { }
            }
            return true;
        }
        catch (Exception e) when (Optional(e)) { return false; }
        finally { ReleaseMaintenance(); }
    }
}
