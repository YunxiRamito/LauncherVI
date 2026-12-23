using System.Collections.Concurrent;
using System.IO;
using System.Net.Http;

namespace LauncherVI.Plugins;

/// <summary>Shared image loader for avatar and badge nodes. Never accepts roots from a manifest.</summary>
internal static class UiAvatarSource
{
    private const int MaxAvatarCacheEntries = 64;
    private const int MaxRemoteAvatarBytes = 2 * 1024 * 1024;
    private const int MaxLocalAvatarBytes = 4 * 1024 * 1024;

    private static readonly string[] AllowedAvatarExtensions = [".png", ".jpg", ".jpeg", ".webp", ".bmp", ".gif"];
    private static readonly HttpClient SharedAvatarHttp = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
    });
    private static readonly ConcurrentDictionary<string, byte[]> AvatarCache = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, Lazy<Task<byte[]?>>> InFlightAvatars = new(StringComparer.Ordinal);
    private static readonly ConcurrentQueue<string> AvatarCacheOrder = new();

    internal static Task<byte[]?> FetchAsync(string source, string pluginDirectory, Func<HttpClient>? createHttpClient)
    {
        if (!IsAllowedAvatarUrl(source, out Uri? uri) || uri is null)
        {
            if (!Path.IsPathFullyQualified(source))
                return Task.FromResult<byte[]?>(null);
            // Directory traversal, timestamp checks and file reads all stay off the UI thread.
            return Task.Run(() => ReadLocal(source, pluginDirectory,
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)));
        }

        string urlKey = uri.AbsoluteUri;
        if (AvatarCache.TryGetValue(urlKey, out byte[]? cachedRemote))
            return Task.FromResult<byte[]?>(cachedRemote);

        // Lazy ensures removal also works for synchronously completed/failed requests.
        return InFlightAvatars.GetOrAdd(urlKey, _ => new Lazy<Task<byte[]?>>(
            () => DownloadAvatarAsync(uri, urlKey, createHttpClient))).Value;
    }

    private static async Task<byte[]?> DownloadAvatarAsync(Uri uri, string cacheKey, Func<HttpClient>? createHttpClient)
    {
        try
        {
            using var owned = createHttpClient?.Invoke();
            HttpClient client = owned ?? SharedAvatarHttp;
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            for (int redirects = 0; redirects <= 4; redirects++)
            {
                using var response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cts.Token)
                    .ConfigureAwait(false);
                if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308)
                {
                    if (response.Headers.Location is not { } location ||
                        !Uri.TryCreate(uri, location, out var next) ||
                        !IsAllowedAvatarUrl(next.AbsoluteUri, out _))
                        return null;
                    uri = next;
                    continue;
                }

                if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength is > MaxRemoteAvatarBytes)
                    return null;
                using var network = await response.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false);
                using var buffer = new MemoryStream();
                byte[] chunk = new byte[8192];
                int read;
                while ((read = await network.ReadAsync(chunk, cts.Token).ConfigureAwait(false)) > 0)
                {
                    if (buffer.Length + read > MaxRemoteAvatarBytes)
                        return null;
                    buffer.Write(chunk, 0, read);
                }
                if (buffer.Length == 0)
                    return null;
                byte[] data = buffer.ToArray();
                CacheAvatarBytes(cacheKey, data);
                return data;
            }
            return null;
        }
        catch
        {
            return null;
        }
        finally
        {
            InFlightAvatars.TryRemove(cacheKey, out _);
        }
    }

    private static void CacheAvatarBytes(string key, byte[] bytes)
    {
        if (AvatarCache.TryAdd(key, bytes))
        {
            AvatarCacheOrder.Enqueue(key);
            while (AvatarCache.Count > MaxAvatarCacheEntries && AvatarCacheOrder.TryDequeue(out string? oldest))
                AvatarCache.TryRemove(oldest, out _);
        }
        else
        {
            AvatarCache[key] = bytes;
        }
    }

    /// <summary>Validates that an avatar HTTPS URL points to an allowlisted host only.</summary>
    public static bool IsAllowedAvatarUrl(string? source, out Uri? uri)
    {
        uri = null;
        if (string.IsNullOrWhiteSpace(source))
            return false;
        if (!Uri.TryCreate(source.Trim(), UriKind.Absolute, out Uri? parsed))
            return false;
        if (!string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            return false;
        if (!string.IsNullOrEmpty(parsed.UserInfo) || !parsed.IsDefaultPort)
            return false;

        string host = parsed.IdnHost.TrimEnd('.');
        if (!IsAllowedAvatarHost(host))
            return false;

        uri = parsed;
        return true;
    }

    private static bool IsAllowedAvatarHost(string host)
    {
        if (string.IsNullOrEmpty(host))
            return false;
        if (string.Equals(host, "dl.ramirinko.top", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(host, "vi.ramirinko.top", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(host, "music.126.net", StringComparison.OrdinalIgnoreCase))
            return true;

        if (!host.EndsWith(".music.126.net", StringComparison.OrdinalIgnoreCase))
            return false;

        string prefix = host[..^".music.126.net".Length];
        if (prefix.Length == 0 || prefix.StartsWith('.') || prefix.EndsWith('.') || prefix.Contains("..", StringComparison.Ordinal))
            return false;

        foreach (char c in prefix)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c == '-' || c == '.'))
                return false;
        }
        return true;
    }

    internal static byte[]? ReadLocal(string source, string pluginDirectory, string localAppData)
    {
        try
        {
            if (!Path.IsPathFullyQualified(source))
                return null;
            string path = Path.GetFullPath(source);
            string? drive = Path.GetPathRoot(path);
            if (string.IsNullOrEmpty(drive) || drive.StartsWith('\\') ||
                path.AsSpan(drive.Length).Contains(':') ||
                !AllowedAvatarExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase))
                return null;

            static bool Under(string file, string root) =>
                !string.IsNullOrWhiteSpace(root) && Path.IsPathFullyQualified(root) &&
                file.StartsWith(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar,
                    StringComparison.OrdinalIgnoreCase);

            if (!Under(path, pluginDirectory) && !Under(path, localAppData))
                return null;

            // Walk from the volume root down, before touching the target or following a junction.
            string current = drive;
            foreach (string part in path[drive.Length..].Split(Path.DirectorySeparatorChar))
            {
                if (part.Length == 0 || part.EndsWith('.') || part.EndsWith(' '))
                    return null;
                current = Path.Combine(current, part);
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    return null;
            }

            using var stream = File.OpenRead(path);
            long length = stream.Length;
            if (length is <= 0 or > MaxLocalAvatarBytes)
                return null;
            string key = $"file:{path}|{File.GetLastWriteTimeUtc(stream.SafeFileHandle).Ticks}|{length}";
            if (AvatarCache.TryGetValue(key, out var cached))
                return cached;
            byte[] data = new byte[length];
            stream.ReadExactly(data);
            CacheAvatarBytes(key, data);
            return data;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }
}
