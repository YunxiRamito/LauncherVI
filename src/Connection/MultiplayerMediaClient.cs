using System.IO;
using System.Net.Http;

namespace LauncherVI;

internal static class MultiplayerMediaClient
{
    internal static async Task<byte[]> FetchAsync(Uri uri, bool video, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!MultiplayerMedia.Trusted(uri)) throw new InvalidDataException();
        // Use the cookie-free client with redirects disabled. The decoder only receives bytes.
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(video ? 15 : 6));
        byte[] bytes = await LauncherData.RequestAsync(request, (video ? 48 : 6) * 1024 * 1024, timeout.Token)
            .ConfigureAwait(false);
        timeout.Token.ThrowIfCancellationRequested();
        if (!ContainsPreview(bytes, video)) throw new InvalidDataException();
        return bytes;
    }

    private static bool ContainsPreview(ReadOnlySpan<byte> bytes, bool video)
    {
        if (bytes.Length < 12) return false;
        if (video) return bytes[4..8].SequenceEqual("ftyp"u8);
        return bytes.StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }) ||
            bytes.StartsWith(new byte[] { 255, 216, 255 }) ||
            (bytes.StartsWith("RIFF"u8) && bytes[8..12].SequenceEqual("WEBP"u8));
    }
}
