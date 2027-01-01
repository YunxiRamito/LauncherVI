using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using Windows.Graphics.Imaging;

namespace LauncherVI;

internal static class WorkshopPreview
{
    internal const int MaxBytes = 4 * 1024 * 1024;

    internal sealed record Artwork(byte[] Bytes, EntityTagHeaderValue? ETag, DateTimeOffset? Modified)
    {
        internal byte[] Digest { get; } = SHA256.HashData(Bytes);
    }

    internal static async Task<Artwork?> FetchAsync(WorkshopItem item, HttpClient client, CancellationToken token,
        Artwork? cached = null)
    {
        if (item.PreviewImage is not { } url ||
            LauncherWorkshopCatalogParser.PreviewUri(url.OriginalString, item.Kind == "theme") is null) return null;
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (cached?.ETag is { } tag) request.Headers.IfNoneMatch.Add(tag);
        else request.Headers.IfModifiedSince = cached?.Modified;
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        if (response.RequestMessage?.RequestUri != url) return null;
        if (response.StatusCode == HttpStatusCode.NotModified &&
            (request.Headers.IfNoneMatch.Count > 0 || request.Headers.IfModifiedSince.HasValue) &&
            (cached?.ETag is null || response.Headers.ETag is null || response.Headers.ETag.Tag == cached.ETag.Tag))
            return cached;
        if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentLength > MaxBytes) return null;
        // Chunked and decompressed transfers may not advertise their actual size.
        using var content = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var output = new MemoryStream();
        byte[] buffer = new byte[32 * 1024];
        while (true)
        {
            int available = Math.Min(buffer.Length, MaxBytes + 1 - (int)output.Length);
            int count = await content.ReadAsync(buffer.AsMemory(0, available), token).ConfigureAwait(false);
            if (count == 0) break;
            if (output.Length + count > MaxBytes) return null;
            output.Write(buffer, 0, count);
        }
        return MatchesType(url.AbsolutePath, output.GetBuffer().AsSpan(0, (int)output.Length))
            ? new Artwork(output.ToArray(), response.Headers.ETag, response.Content.Headers.LastModified) : null;
    }

    internal static async Task<SoftwareBitmap?> DecodeAsync(byte[] bytes, CancellationToken token)
    {
        if (bytes.Length is 0 or > MaxBytes) return null;
        using var memory = new MemoryStream(bytes, writable: false);
        using var stream = memory.AsRandomAccessStream();
        var decoder = await BitmapDecoder.CreateAsync(stream);
        if (decoder.FrameCount != 1 || decoder.PixelWidth is 0 or > 8192 || decoder.PixelHeight is 0 or > 8192 ||
            (long)decoder.PixelWidth * decoder.PixelHeight > 16_777_216) return null;
        token.ThrowIfCancellationRequested();
        double scale = Math.Min(1, Math.Min(960d / decoder.PixelWidth, 540d / decoder.PixelHeight));
        var transform = new BitmapTransform
        {
            ScaledWidth = Math.Max(1u, (uint)Math.Round(decoder.PixelWidth * scale)),
            ScaledHeight = Math.Max(1u, (uint)Math.Round(decoder.PixelHeight * scale)),
            InterpolationMode = BitmapInterpolationMode.Fant,
        };
        return await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
            transform, ExifOrientationMode.RespectExifOrientation, ColorManagementMode.ColorManageToSRgb);
    }

    internal static bool MatchesType(string path, ReadOnlySpan<byte> bytes) =>
        Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".jpg" or ".jpeg" => bytes.StartsWith((ReadOnlySpan<byte>)[0xff, 0xd8, 0xff]),
            ".png" => bytes.StartsWith((ReadOnlySpan<byte>)[0x89, 0x50, 0x4e, 0x47, 13, 10, 26, 10]) && bytes.IndexOf("acTL"u8) < 0,
            ".webp" => bytes.Length > 12 && bytes.StartsWith("RIFF"u8) && bytes[8..].StartsWith("WEBP"u8)
                && bytes.IndexOf("ANIM"u8) < 0,
            _ => false,
        };
}
