using System.IO;
using System.Net.Http;
using System.Security.Cryptography;

namespace LauncherVI;

internal static class MultiplayerMediaClient
{
    internal static async Task<byte[]> FetchAsync(Uri uri, bool video, CancellationToken token, string? sha256 = null,
        bool cacheOnly = false)
    {
        token.ThrowIfCancellationRequested();
        if (!MultiplayerMedia.Trusted(uri) && !(video ? MultiplayerMedia.TrustedVideo(uri) : MultiplayerMedia.TrustedArtwork(uri)))
            throw new InvalidDataException();
        int limit = (video ? 48 : 6) * 1024 * 1024;
        string? path = null;
        if (!string.IsNullOrEmpty(sha256))
        {
            if (sha256.Length != 64 || !sha256.All(Uri.IsHexDigit)) throw new InvalidDataException();
            path = Path.Combine(Engine.LauncherPaths.CacheDir, "multiplayer-media",
                sha256.ToLowerInvariant() + (video ? ".mp4" : ".img"));
            // A warm cache can complete synchronously. Keep hashing and disk I/O off the UI thread.
            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            if (ReadCache(path, limit, video, sha256, token) is { } cached) return cached;
        }
        token.ThrowIfCancellationRequested();
        if (cacheOnly) throw new InvalidDataException();
        // Use the cookie-free client with redirects disabled. The decoder only receives bytes.
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(video ? 15 : 6));
        byte[] bytes = await LauncherData.RequestAsync(request, limit, timeout.Token)
            .ConfigureAwait(false);
        timeout.Token.ThrowIfCancellationRequested();
        if (bytes.Length > limit || !ContainsPreview(bytes, video) ||
            (path is not null && !Matches(bytes, sha256!))) throw new InvalidDataException();
        if (path is not null) WriteCache(path, bytes, token);
        token.ThrowIfCancellationRequested();
        return bytes;
    }

    private static bool Matches(byte[] bytes, string hash) =>
        Convert.ToHexString(SHA256.HashData(bytes)).Equals(hash, StringComparison.OrdinalIgnoreCase);

    private static bool Linked(string path) => (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

    private static byte[]? ReadCache(string path, int limit, bool video, string hash, CancellationToken token)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            if (!File.Exists(path) || Linked(Path.GetDirectoryName(path)!) || Linked(path)) return null;
            using var file = File.OpenRead(path);
            if (file.Length < 12 || file.Length > limit) return null;
            var bytes = new byte[(int)file.Length];
            file.ReadExactly(bytes);
            if (!ContainsPreview(bytes, video) || !Matches(bytes, hash)) return null;
            token.ThrowIfCancellationRequested();
            return bytes;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    private static void WriteCache(string path, byte[] bytes, CancellationToken token)
    {
        string directory = Path.GetDirectoryName(path)!;
        string tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            token.ThrowIfCancellationRequested();
            Directory.CreateDirectory(directory);
            if (Linked(directory) || File.Exists(path) && Linked(path)) return;
            using (var file = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                file.Write(bytes);
            token.ThrowIfCancellationRequested();
            File.Move(tmp, path, overwrite: true);
            // Limit only our own content-addressed files. Leave other cache users untouched.
            long total = bytes.Length;
            foreach (var entry in new DirectoryInfo(directory).EnumerateFiles()
                .Where(f => f.FullName != path && f.Name.Length == 68 && f.Extension is ".img" or ".mp4" &&
                    f.Name.Take(64).All(Uri.IsHexDigit) && !f.Attributes.HasFlag(FileAttributes.ReparsePoint))
                .OrderByDescending(f => f.LastWriteTimeUtc))
            {
                if ((total += entry.Length) > 192L * 1024 * 1024) entry.Delete();
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* Cache is optional. */ }
        finally
        {
            try { if (File.Exists(tmp) && !Linked(directory)) File.Delete(tmp); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    private static bool ContainsPreview(ReadOnlySpan<byte> bytes, bool video)
    {
        if (bytes.Length < 12) return false;
        bool isoMedia = bytes[4..8].SequenceEqual("ftyp"u8);
        bool avif = isoMedia && bytes[8..12].SequenceEqual("avif"u8);
        if (video) return isoMedia && !avif;
        if (avif) return true;
        return bytes.StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }) ||
            bytes.StartsWith(new byte[] { 255, 216, 255 }) ||
            (bytes.StartsWith("RIFF"u8) && bytes[8..12].SequenceEqual("WEBP"u8));
    }
}
