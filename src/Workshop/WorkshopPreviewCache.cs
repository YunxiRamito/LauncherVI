using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using LauncherVI.Engine;
using Windows.Graphics.Imaging;
using Artwork = LauncherVI.WorkshopPreview.Artwork;

namespace LauncherVI;

internal sealed class WorkshopPreviewCache(string directory)
{
    private const long Budget = 128L * 1024 * 1024;
    internal const int ValidationLimit = 128;
    private readonly SemaphoreSlim[] _gates = Enumerable.Range(0, 32).Select(_ => new SemaphoreSlim(1)).ToArray();
    private readonly Dictionary<Uri, (string Version, string Updated, byte[] Digest, long At)> _checked = new();

    // Galleries share the atomic disk format, never mutable process-wide state.
    internal WorkshopPreviewCache() : this(Path.Combine(LauncherPaths.CacheDir, "workshop-previews")) { }

    // Only the publisher's previews/<sha256> convention pins the image. Package
    // hashes and versions can stay unchanged when just the artwork is replaced.
    internal static string? ImageHash(Uri url)
    {
        string name = Path.GetFileNameWithoutExtension(url.AbsolutePath);
        return HostedDownloads.Digest(name) && url.Segments is [.., "previews/", _] ? name.ToUpperInvariant() : null;
    }

    private bool IsCurrent(WorkshopItem item, byte[] digest)
    {
        lock (_checked)
            return _checked.TryGetValue(item.PreviewImage!, out var check) && check.Digest.AsSpan().SequenceEqual(digest) &&
                check.Version == item.Version && check.Updated == item.UpdatedAt &&
                Environment.TickCount64 - check.At < TimeSpan.FromMinutes(10).TotalMilliseconds;
    }

    private void Remember(WorkshopItem item, byte[] digest)
    {
        var url = item.PreviewImage!;
        lock (_checked)
        {
            if (_checked.Count >= ValidationLimit && !_checked.ContainsKey(url))
                _checked.Remove(_checked.MinBy(pair => pair.Value.At).Key);
            _checked[url] = (item.Version, item.UpdatedAt, digest, Environment.TickCount64);
        }
    }

    internal Task<SoftwareBitmap?> LoadAsync(WorkshopItem item, HttpClient? client, CancellationToken token) =>
        Task.Run(async () =>
        {
            if (item.PreviewImage is not { } url ||
                LauncherWorkshopCatalogParser.PreviewUri(url.OriginalString, item.Kind == "theme") is null) return null;
            string? expected = ImageHash(url);
            string key = expected ?? Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(url.AbsoluteUri)));
            string file = Path.Combine(directory, key + ".preview");
            var gate = _gates[(uint)key.GetHashCode() % _gates.Length];
            await gate.WaitAsync(token);
            try
            {
                var cached = Read(file, url, expected);
                if (client == null || (cached != null && (expected != null || IsCurrent(item, cached.Digest))))
                    return cached == null ? null : await WorkshopPreview.DecodeAsync(cached.Bytes, token);

                var artwork = await WorkshopPreview.FetchAsync(item, client, token, cached);
                if (artwork == null || (expected != null && Convert.ToHexString(artwork.Digest) != expected)) return null;
                var decoded = await WorkshopPreview.DecodeAsync(artwork.Bytes, token);
                if (decoded == null) return null;
                try
                {
                    token.ThrowIfCancellationRequested();
                    if (!ReferenceEquals(artwork, cached)) Store(file, artwork);
                    if (expected == null) Remember(item, artwork.Digest);
                    return decoded;
                }
                catch
                {
                    decoded.Dispose();
                    throw;
                }
            }
            finally { gate.Release(); }
        }, token);

    private bool SafeDirectory() => !LauncherPaths.HasReparsePoint(Path.GetPathRoot(directory)!, directory);

    private Artwork? Read(string file, Uri url, string? expected)
    {
        try
        {
            if (!SafeDirectory() || !LauncherPaths.TryResolveFileInside(directory, file, out _)) return null;
            using var stream = File.OpenRead(file);
            if (stream.Length > WorkshopPreview.MaxBytes + 1024) return null;
            using var reader = new BinaryReader(stream);
            byte[] digest = reader.ReadBytes(32);
            long ticks = reader.ReadInt64();
            string tag = reader.ReadString();
            EntityTagHeaderValue? etag = null;
            if (tag.Length > 0 && (!EntityTagHeaderValue.TryParse(tag, out etag) || etag.Tag == "*")) return null;
            byte[] bytes = reader.ReadBytes((int)(stream.Length - stream.Position));
            if (bytes.Length > WorkshopPreview.MaxBytes || !WorkshopPreview.MatchesType(url.AbsolutePath, bytes) ||
                (expected != null && Convert.ToHexString(digest) != expected)) return null;
            var artwork = new Artwork(bytes, etag, ticks == 0 ? null : new DateTimeOffset(ticks, TimeSpan.Zero));
            return artwork.Digest.AsSpan().SequenceEqual(digest) ? artwork : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or FormatException)
        {
            return null;
        }
    }

    private void Store(string file, Artwork artwork)
    {
        // Keep the validator and bytes in one atomic replacement, including across processes.
        try
        {
            if (!SafeDirectory()) return;
            var root = Directory.CreateDirectory(directory);
            string temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var writer = new BinaryWriter(File.Open(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None)))
                {
                    writer.Write(artwork.Digest);
                    writer.Write(artwork.Modified?.UtcTicks ?? 0);
                    writer.Write(artwork.ETag?.ToString() ?? "");
                    writer.Write(artwork.Bytes);
                }
                File.Move(temp, file, overwrite: true);
            }
            finally { File.Delete(temp); }

            long total = 0;
            foreach (var entry in root.EnumerateFiles("*.preview").OrderByDescending(f => f.LastWriteTimeUtc))
            {
                if (!HostedDownloads.Digest(Path.GetFileNameWithoutExtension(entry.Name)) ||
                    entry.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                total += entry.Length;
                if (total > Budget) entry.Delete();
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // A read-only or full cache must not hide a valid download.
        }
    }
}
