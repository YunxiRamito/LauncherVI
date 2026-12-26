using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LauncherVI.Engine;

namespace LauncherVI;

internal static partial class WorkshopCompatibility
{
    private static WorkshopCompatibilityStore? _store;

    // Keep the signed revision floor out of the disposable package cache.
    private static WorkshopCompatibilityStore Store => LazyInitializer.EnsureInitialized(ref _store,
        () => new WorkshopCompatibilityStore(Path.Combine(LauncherPaths.DataDir, "workshop-compatibility-v1.json"),
            WorkshopCompatibilityManifest.PublicKeyPem, TimeProvider.System));

    internal static WorkshopCompatibilityEntry? Find(string id, string version, string sha256) =>
        Store.Find(id, version, sha256);

    internal static Task RefreshAsync(Func<TimeSpan, HttpClient> createClient, CancellationToken cancellation) =>
        Store.RefreshAsync(createClient, cancellation);
}

internal sealed class WorkshopCompatibilityStore(string file, string publicKey, TimeProvider clock)
{
    private static readonly Uri Endpoint = new("https://dl.ramirinko.top/workshop/compatibility/v1.json");
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(4);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _stateLock = new();
    private WorkshopCompatibilityManifest? _snapshot;
    private bool _loaded;
    private DateTimeOffset _nextRefresh;

    internal WorkshopCompatibilityEntry? Find(string id, string version, string sha256)
    {
        var snapshot = LoadOnce();
        if (snapshot is null || !snapshot.IsCurrent(clock.GetUtcNow())) return null;
        return snapshot.Entries.FirstOrDefault(entry => entry.Id == id && entry.Version == version &&
            string.Equals(entry.PackageSha256, sha256, StringComparison.OrdinalIgnoreCase));
    }

    private WorkshopCompatibilityManifest? LoadOnce()
    {
        lock (_stateLock)
        {
            if (!_loaded)
            {
                _snapshot = ReadDisk();
                _loaded = true;
            }
            return _snapshot;
        }
    }

    private WorkshopCompatibilityManifest? ReadDisk()
    {
        try
        {
            if (!File.Exists(file) || (File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0) return null;
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length is <= 0 or > WorkshopCompatibilityManifest.MaxEnvelopeBytes) return null;
            var bytes = new byte[stream.Length];
            stream.ReadExactly(bytes);
            return WorkshopCompatibilityManifest.VerifyStored(bytes, publicKey);
        }
        catch (Exception ex) when (Recoverable(ex)) { return null; }
    }

    internal async Task RefreshAsync(Func<TimeSpan, HttpClient> createClient, CancellationToken cancellation)
    {
        await _gate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            var now = clock.GetUtcNow();
            if (now < _nextRefresh) return;
            LoadOnce();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            timeout.CancelAfter(RequestTimeout);
            using var client = createClient(RequestTimeout);
            using var response = await client.GetAsync(Endpoint, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                .ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.OK ||
                response.Content.Headers.ContentLength is > WorkshopCompatibilityManifest.MaxEnvelopeBytes or 0)
                throw new InvalidDataException("Unexpected compatibility response.");

            // Enforce the same bound when a mirror streams without Content-Length.
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            var bytes = new byte[WorkshopCompatibilityManifest.MaxEnvelopeBytes + 1];
            int count = await stream.ReadAtLeastAsync(bytes, bytes.Length, throwOnEndOfStream: false,
                cancellationToken: timeout.Token).ConfigureAwait(false);
            byte[] envelope = bytes[..count];
            var next = WorkshopCompatibilityManifest.Verify(envelope, publicKey, clock.GetUtcNow());
            timeout.Token.ThrowIfCancellationRequested();
            Publish(next, envelope);
            _nextRefresh = clock.GetUtcNow().AddMinutes(15);
            if (_nextRefresh > next.ExpiresAt) _nextRefresh = next.ExpiresAt;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { throw; }
        catch (Exception ex) when (Recoverable(ex) || ex is HttpRequestException or OperationCanceledException)
        {
            cancellation.ThrowIfCancellationRequested();
            _nextRefresh = clock.GetUtcNow().AddMinutes(1);
            LauncherLog.Write("workshop", $"Compatibility refresh unavailable ({ex.GetType().Name}).");
        }
        finally { _gate.Release(); }
    }

    private void Publish(WorkshopCompatibilityManifest next, byte[] envelope)
    {
        string directory = Path.GetDirectoryName(file)!;
        Directory.CreateDirectory(directory);
        string temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        // Serialize commit across launcher instances. Recheck the signed disk revision
        // under the lock so a slower response can't replace a newer decision.
        using var writer = new FileStream(file + ".lock", FileMode.OpenOrCreate, FileAccess.Write,
            FileShare.None, 1, FileOptions.DeleteOnClose);
        var disk = ReadDisk();
        lock (_stateLock)
        {
            if (disk != null && (_snapshot == null || disk.Revision > _snapshot.Revision)) _snapshot = disk;
            if (_snapshot is { } old && (next.Revision < old.Revision ||
                next.Revision == old.Revision && next.PayloadDigest != old.PayloadDigest))
                throw new InvalidDataException("Rollback or conflicting compatibility revision.");
            if (disk?.PayloadDigest != next.PayloadDigest)
            {
                try
                {
                    using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        output.Write(envelope);
                        output.Flush(flushToDisk: true);
                    }
                    File.Move(temp, file, overwrite: true);
                }
                finally { File.Delete(temp); }
            }
            _snapshot = next;
            _loaded = true;
        }
    }

    private static bool Recoverable(Exception ex) => ex is IOException or UnauthorizedAccessException
        or InvalidDataException or CryptographicException or FormatException or JsonException
        or ArgumentException or InvalidOperationException or NotSupportedException;
}
