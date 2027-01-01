using System.Net.Http;

namespace LauncherVI;

// Optional local covers captured from the same layered scenes as the player.
// Never show another version's scene when a catalog entry changes.
internal static class LauncherThemePreview
{
    private const string Prefix = "LauncherVI.ThemePreview.";
    private static readonly System.Reflection.Assembly Assembly = typeof(LauncherThemePreview).Assembly;
    internal static Stream? Open(string id, string version) =>
        Assembly.GetManifestResourceStream(Prefix + id + "." + version + ".jpg");
}

// One cache per picker. Keep the slot until the UI has finished decoding.
internal sealed class WelcomeThemePreviews(Func<HttpClient> client)
{
    private const int ImageLimit = 2 * 1024 * 1024;
    private readonly SemaphoreSlim _slots = new(3);
    private readonly Dictionary<string, byte[]> _cache = new(StringComparer.Ordinal);
    private int _cachedBytes;

    internal async Task ShowAsync(string id, string version, string? address, Func<Stream, Task> show,
        CancellationToken token)
    {
        await _slots.WaitAsync(token);
        try
        {
            token.ThrowIfCancellationRequested();
            using var cover = LauncherThemePreview.Open(id, version);
            if (cover != null)
            {
                await show(cover);
                return;
            }
            if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) ||
                uri.Scheme != Uri.UriSchemeHttps || uri.UserInfo.Length != 0) return;
            byte[]? bytes;
            lock (_cache) _cache.TryGetValue(address, out bytes);
            if (bytes == null)
            {
                bytes = await DownloadAsync(uri, token);
                if (bytes == null) return;
                lock (_cache)
                {
                    token.ThrowIfCancellationRequested();
                    if (_cachedBytes + bytes.Length <= 4 * ImageLimit && _cache.TryAdd(address, bytes))
                        _cachedBytes += bytes.Length;
                }
            }
            token.ThrowIfCancellationRequested();
            using var stream = new MemoryStream(bytes, writable: false);
            await show(stream);
        }
        finally { _slots.Release(); }
    }

    private async Task<byte[]?> DownloadAsync(Uri uri, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(12));
        using var response = await client().GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var final = response.RequestMessage?.RequestUri;
        if (final == null || final.Scheme != uri.Scheme || final.Authority != uri.Authority ||
            final.UserInfo.Length != 0 || response.Content.Headers.ContentLength > ImageLimit) return null;
        using var input = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[16384];
        int read;
        while ((read = await input.ReadAsync(chunk.AsMemory(), timeout.Token).ConfigureAwait(false)) != 0)
        {
            if (buffer.Length + read > ImageLimit) return null;
            buffer.Write(chunk, 0, read);
        }
        timeout.Token.ThrowIfCancellationRequested();
        return buffer.ToArray();
    }
}
