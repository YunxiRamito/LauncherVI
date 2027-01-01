using System.IO;
using System.Net.Http;

namespace LauncherVI.Engine;

internal static class ContributorAvatar
{
    private const int ByteLimit = 512 * 1024;

    internal static int Pixels(double size, double pixelsPerDip) =>
        size * pixelsPerDip > 128 ? 256 : 128;

    private static bool SupportsSize(Uri uri) => uri.Scheme == Uri.UriSchemeHttps &&
        uri.IsDefaultPort && uri.Host.Equals("avatars.githubusercontent.com", StringComparison.OrdinalIgnoreCase);

    internal static Uri SizedUri(Uri uri, int pixels)
    {
        if (!SupportsSize(uri)) return uri;
        var fields = uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Where(field => !field.StartsWith("s=", StringComparison.OrdinalIgnoreCase) &&
                            !field.StartsWith("size=", StringComparison.OrdinalIgnoreCase));
        return new UriBuilder(uri) { Query = string.Join("&", fields.Append($"s={pixels}")) }.Uri;
    }

    internal static async Task<string> LoadAsync(HttpClient http, string url, string directory, string slug,
        int pixels, TimeSpan ttl, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)) return string.Empty;
        string legacy = Path.Combine(directory, slug + ".png");
        string PathFor(int size) => SupportsSize(uri) ? Path.Combine(directory, $"{slug}.{size}.png") : legacy;
        string path = PathFor(pixels);
        if (Usable(path, ttl)) return path;
        if (await DownloadAsync(http, SizedUri(uri, pixels), path, cancellation).ConfigureAwait(false)) return path;
        if (Usable(path)) return path;
        if (SupportsSize(uri) && pixels == 256)
            return await LoadAsync(http, url, directory, slug, 128, ttl, cancellation).ConfigureAwait(false);
        string other = PathFor(256);
        return Usable(other) ? other : Usable(legacy) ? legacy : string.Empty;
    }

    private static bool Usable(string path, TimeSpan? ttl = null)
    {
        try
        {
            var file = new FileInfo(path);
            return file is { Exists: true, Length: > 0 and <= ByteLimit } &&
                (ttl == null || DateTime.UtcNow - file.LastWriteTimeUtc < ttl.Value);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }

    private static async Task<bool> DownloadAsync(HttpClient http, Uri uri, string path, CancellationToken cancellation)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            timeout.CancelAfter(TimeSpan.FromSeconds(12));
            var token = timeout.Token;
            using var response = await http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, token)
                .ConfigureAwait(false);
            long? length = response.Content.Headers.ContentLength;
            if (!response.IsSuccessStatusCode || length is 0 or > ByteLimit) return false;
            if (response.Content.Headers.ContentType?.MediaType is string type &&
                !type.StartsWith("image/", StringComparison.OrdinalIgnoreCase) &&
                !type.Equals("application/octet-stream", StringComparison.OrdinalIgnoreCase)) return false;
            // Also bound chunked responses. One byte beyond the limit distinguishes overflow from EOF.
            int limit = (int)(length ?? ByteLimit);
            byte[] buffer = new byte[limit + 1];
            await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            int count = await stream.ReadAtLeastAsync(buffer, buffer.Length, false, token).ConfigureAwait(false);
            if (count == 0 || count > limit || (length.HasValue && count != length)) return false;

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                await using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                    4096, FileOptions.Asynchronous))
                    await file.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                File.Move(temp, path, overwrite: true);
                return true;
            }
            finally { File.Delete(temp); }
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested) { return false; }
        catch (Exception error) when (error is HttpRequestException or IOException or UnauthorizedAccessException
            or NotSupportedException or InvalidOperationException) { return false; }
    }
}
