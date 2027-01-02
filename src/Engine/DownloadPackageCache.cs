using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using System.Security.Cryptography;
using System.Text.Json;

namespace LauncherVI.Engine;

/// <summary>Shared immutable packages. Keys come from the trusted catalog or a verified local import.
/// Reads for display do not refresh retention. Only verified staging copies are handed to installers.</summary>
internal static class DownloadPackageCache
{
    private const long Limit = 1L << 30;
    private const long Target = 768L << 20;
    private static readonly SemaphoreSlim CleanupSignal = new(0, 1);
    private static int _cleanupStarted;
    private static FileStream? _exclusive, _shared;
    private static bool _trimPending;
    internal static Func<IEnumerable<string>>? ProtectedPackages { get; set; }
    internal static Func<bool>? AllowCleanup { get; set; }

    // Cached previews cannot establish that a package can still be downloaded.
    // A late response must not bring back entries removed by a newer catalog.
    private sealed class Catalog
    {
        private long _revision;
        private DateTime _validUntil;
        private HashSet<string> _hashes = new(StringComparer.OrdinalIgnoreCase);
        private static readonly HashSet<string> Empty = new();
        internal IReadOnlySet<string> Hashes => DateTime.UtcNow <= _validUntil ? _hashes : Empty;

        internal Action<IEnumerable<string>> Begin()
        {
            long request;
            lock (State) request = ++_revision;
            return hashes =>
            {
                var next = hashes.Where(Valid).ToHashSet(StringComparer.OrdinalIgnoreCase);
                lock (State)
                {
                    if (request != _revision) return;
                    bool changed = DateTime.UtcNow > _validUntil || !_hashes.SetEquals(next);
                    _validUntil = DateTime.UtcNow.AddHours(1);
                    if (!changed) return;
                    _hashes = next;
                }
                RequestCleanup();
            };
        }
    }

    private static readonly Catalog Workshop = new(), Repositories = new();
    internal static Action<IEnumerable<string>> BeginWorkshopCatalog() => Workshop.Begin();
    internal static Action<IEnumerable<string>> BeginRepositoryCatalog() => Repositories.Begin();
    internal static void SetWorkshopPackages(IEnumerable<string> hashes) => Workshop.Begin()(hashes);

    // An optional second copy should never consume the last space needed to install.
    internal static bool HasSpace(string destination, long bytes)
    {
        if (bytes <= 0) return true;
        try
        {
            string? parent = Path.GetDirectoryName(Path.GetFullPath(destination));
            while (parent != null && !Directory.Exists(parent)) parent = Path.GetDirectoryName(parent);
            if (parent == null) return false;
            if (OperatingSystem.IsWindows())
                return GetDiskFreeSpaceExW(NativePath(parent), out ulong available, IntPtr.Zero, IntPtr.Zero) && available >= (ulong)bytes;
            return new DriveInfo(Path.GetPathRoot(parent)!).AvailableFreeSpace >= bytes;
        }
        catch (Exception e) when (Optional(e)) { return false; }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool GetDiskFreeSpaceExW(string path, out ulong available, IntPtr total, IntPtr free);

    // Win32 calls do not inherit System.IO's long-path handling. Both callers
    // pass fully qualified, normalized paths, including redirected UNC roots.
    private static string NativePath(string path)
    {
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.StartsWith(@"\\.\", StringComparison.Ordinal))
            return path;
        return path.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + path[2..] : @"\\?\" + path;
    }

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
        lock (State)
        {
            _shared ??= OpenGuard(exclusive: false);
            _users++;
        }
        return new Scope();
    }

    // The coordination file lives with the data root, so moving the cache cannot
    // split a batch between two locks. Handles are released by the OS on exit.
    private static FileStream? OpenGuard(bool exclusive)
    {
        try
        {
            string root = LauncherPaths.DataDir;
            if (!Safe(root)) return null;
            Directory.CreateDirectory(root);
            string path = Path.Combine(root, ".download-cache.lock");
            if (new FileInfo(path).LinkTarget != null) return null;
            return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite,
                exclusive ? FileShare.None : FileShare.ReadWrite);
        }
        catch (Exception e) when (Optional(e)) { return null; }
    }

    private sealed class Scope : IDisposable
    {
        private bool _disposed;
        public void Dispose()
        {
            lock (State)
            {
                if (_disposed) return;
                _disposed = true;
                if (--_users != 0) return;
                _shared?.Dispose();
                _shared = null;
                if (_trimPending) RequestCleanup();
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
            int stripe = Convert.ToByte(digest[..2], 16) % Gates.Length;
            var gate = Gates[stripe];
            await gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                // Same stripe in all processes. Never wait on another transfer on the UI thread.
                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    lock (State) _shared ??= OpenGuard(exclusive: false);
                    var guard = OpenGuard(exclusive: false);
                    if (guard == null)
                    {
                        // A cross-process move can be in progress. Fall back to staging
                        // only if the data directory cannot be locked.
                        return new Lease(digest, gate, batch, null);
                    }
                    try
                    {
                        if (!OperatingSystem.IsMacOS()) guard.Lock(stripe, 1);
                        return new Lease(digest, gate, batch, guard);
                    }
                    catch (IOException ex) when ((ex.HResult & 0xffff) is 33 or 11)
                    {
                        guard.Dispose();
                        await Task.Delay(100, token).ConfigureAwait(false);
                    }
                    catch { guard.Dispose(); throw; }
                }
            }
            catch { gate.Release(); throw; }
        }
        catch { batch.Dispose(); throw; }
    }

    internal sealed class Lease(string digest, SemaphoreSlim gate, IDisposable batch, FileStream? guard) : IDisposable
    {
        public void Dispose() { guard?.Dispose(); gate.Release(); batch.Dispose(); }

        internal async Task<bool> RestoreAsync(string destination, long size, CancellationToken token,
            Action? validate = null, long maxBytes = 4L << 30, Action<long>? beforeCopy = null)
        {
            if (guard == null) return false;
            string temp = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                foreach (var file in Candidates(digest))
                {
                    token.ThrowIfCancellationRequested();
                    validate?.Invoke();
                    if (beforeCopy != null)
                    {
                        long length = new FileInfo(file).Length;
                        if (length > 0 && length <= maxBytes && (size <= 0 || length == size)) beforeCopy(length);
                    }
                    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                    if (!await CopyVerifiedAsync(file, temp, digest, size, maxBytes, token).ConfigureAwait(false))
                    {
                        Remove(temp);
                        RemovePackage(file);
                        continue;
                    }
                    token.ThrowIfCancellationRequested();
                    validate?.Invoke();
                    File.Move(temp, destination, true);
                    try { File.SetLastWriteTimeUtc(file, DateTime.UtcNow); } catch (Exception e) when (Optional(e)) { }
                    return true;
                }
            }
            catch (Exception e) when (Optional(e)) { }
            finally { Remove(temp); }
            return false;
        }

        internal async Task StoreAsync(string source, long size, CancellationToken token)
        {
            try
            {
                string root = Location;
                if (guard == null || !Owned(root) || Contains(digest, size)) return;
                var bytes = new FileInfo(source).Length;
                if (bytes > Limit || !HasSpace(Path.Combine(root, digest), bytes + (64L << 20))) return;
                Directory.CreateDirectory(root);
                if (!Owned(root)) return;
                if (await PublishAsync(source, root, digest, size, DateTime.UtcNow, token).ConfigureAwait(false))
                    RequestCleanup();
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
        if (selected.Count == 0) return default;
        var result = Reclaim(true, Limit, Target, DateTime.UtcNow, selected, token);
        return (result.Count, result.Bytes);
    }

    internal static (int Count, long Bytes, DateTime? EarliestExpiry) Measure()
    {
        int count = 0;
        long bytes = 0;
        DateTime? earliest = null;
        var available = Recoverable();
        foreach (var file in Packages())
        {
            bytes += file.Length;
            count++;
            if (!available.Contains(Path.GetFileNameWithoutExtension(file.Name))) continue;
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
            _exclusive = OpenGuard(exclusive: true);
            if (_exclusive == null) return false;
            _maintenance = new(TaskCreationOptions.RunContinuationsAsynchronously);
            return true;
        }
    }

    private static void ReleaseMaintenance()
    {
        lock (State)
        {
            _exclusive!.Dispose();
            _exclusive = null;
            _maintenance!.SetResult();
            _maintenance = null;
        }
    }

    private static void RequestCleanup()
    {
        if (Volatile.Read(ref _cleanupStarted) == 0) return;
        lock (State)
        {
            _trimPending = _users != 0;
            if (!_trimPending && CleanupSignal.CurrentCount == 0) CleanupSignal.Release();
        }
    }

    internal static void StartCleanup()
    {
        if (Interlocked.Exchange(ref _cleanupStarted, 1) != 0) return;
        _ = Task.Run(async () =>
        {
            while (true)
            {
                var result = Trim(Limit, Target);
                await CleanupSignal.WaitAsync(result.Completed ? TimeSpan.FromDays(1) : TimeSpan.FromSeconds(30))
                    .ConfigureAwait(false);
                // Coalesce catalog refreshes and a burst of component downloads.
                await Task.Delay(1000).ConfigureAwait(false);
            }
        });
    }

    internal readonly record struct CleanupResult(bool Completed, int Count, int Skipped, long Bytes);

    internal static CleanupResult CleanAll() => Reclaim(true, Limit, Target, DateTime.UtcNow);

    internal static CleanupResult Trim(long limitBytes, long targetBytes, DateTime? now = null) =>
        Reclaim(false, limitBytes, targetBytes, now ?? DateTime.UtcNow);

    internal static bool Clean(bool all = false, DateTime? now = null) =>
        Reclaim(all, Limit, Target, now ?? DateTime.UtcNow).Completed;

    internal static HashSet<string> Recoverable()
    {
        try
        {
            if (AllowCleanup?.Invoke() == false) return [];
            HashSet<string> available;
            lock (State)
            {
                available = new(Workshop.Hashes, StringComparer.OrdinalIgnoreCase);
                available.UnionWith(Repositories.Hashes);
            }
            if (available.Count != 0 && ProtectedPackages is { } protect) available.ExceptWith(protect());
            return available;
        }
        catch (Exception e) when (Optional(e) || e is InvalidDataException) { return []; }
    }

    private static CleanupResult Reclaim(bool all, long limit, long target, DateTime now,
        IReadOnlyDictionary<string, (long Bytes, DateTime LastUsed)>? selected = null,
        CancellationToken token = default)
    {
        if (!TryMaintain()) return default;
        int count = 0, skipped = 0;
        long bytes = 0;
        try
        {
            var available = Recoverable();
            var files = Inventory().OrderBy(p => p.LastUsed).ThenBy(p => p.Path, StringComparer.OrdinalIgnoreCase).ToArray();
            long remaining = files.Sum(p => p.Bytes);
            bool overBudget = remaining > limit;
            var cutoff = now.AddDays(-30);
            foreach (var file in files)
            {
                token.ThrowIfCancellationRequested();
                if (!all && file.LastUsed > cutoff && (!overBudget || remaining <= target)) break;
                if (selected != null && (!selected.TryGetValue(file.Path, out var expected) ||
                    expected != (file.Bytes, file.LastUsed))) continue;
                string digest = Path.GetFileNameWithoutExtension(file.Path);
                lock (State)
                {
                    if (_users != 0) return new(false, count, skipped, bytes);
                    if (!available.Contains(digest) ||
                        (!Workshop.Hashes.Contains(digest) && !Repositories.Hashes.Contains(digest)))
                    {
                        skipped++;
                        continue;
                    }
                }
                try
                {
                    if (AllowCleanup?.Invoke() == false || !TryDelete(file.Path, file.Bytes, file.LastUsed))
                    {
                        skipped++;
                        continue;
                    }
                    count++;
                    bytes += file.Bytes;
                    remaining -= file.Bytes;
                }
                catch (Exception e) when (Optional(e)) { skipped++; }
            }
            return new(true, count, skipped, bytes);
        }
        catch (Exception e) when (Optional(e) || e is InvalidDataException)
        {
            return new(false, count, skipped, bytes);
        }
        finally { ReleaseMaintenance(); }
    }

    // Delete the checked entry by handle. An open reader, a replaced file or a
    // second hard link must not be reported as space reclaimed. Keep sidecars.
    private static bool TryDelete(string path, long bytes, DateTime used)
    {
        string root = Path.GetDirectoryName(path)!;
        if (!Safe(root) || !LauncherPaths.TryResolveFileInside(root, path, out _)) return false;
        var file = new FileInfo(path);
        if (file.Length != bytes || LastUsed(file) != used) return false;
        if (!OperatingSystem.IsWindows())
        {
            using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None);
            File.Delete(path);
            return true;
        }
        const uint readAndDelete = 0x80010000, openExisting = 3, openReparsePoint = 0x00200000;
        using var handle = CreateFileW(NativePath(path), readAndDelete, FileShare.None, IntPtr.Zero, openExisting, openReparsePoint, IntPtr.Zero);
        if (handle.IsInvalid || !GetFileInformationByHandle(handle, out var info) || info.Links != 1 ||
            (File.GetAttributes(handle) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0 ||
            RandomAccess.GetLength(handle) != bytes || File.GetLastWriteTimeUtc(handle) != file.LastWriteTimeUtc) return false;
        byte delete = 1;
        return SetFileInformationByHandle(handle, 4, ref delete, sizeof(byte));
    }

    [StructLayout(LayoutKind.Explicit, Size = 52)]
    private struct FileLinks { [FieldOffset(40)] public uint Links; }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share, IntPtr security,
        uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileLinks info);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int kind, ref byte delete, uint size);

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
