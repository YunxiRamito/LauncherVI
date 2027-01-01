using System.IO;
using Microsoft.UI.Xaml.Media.Imaging;

namespace LauncherVI;

internal static class MultiplayerArtwork
{
    // Enter on the UI thread. The bitmap never receives a remote URI or a file path.
    internal static async Task<BitmapImage?> LoadAsync(MultiplayerListing listing, bool icon, CancellationToken token,
        int maxIconWidth = 1024)
    {
        token.ThrowIfCancellationRequested();
        var source = icon ? listing.IconUri : listing.CoverUri;
        if (source is null) return null;
        bool cacheOnly = false;
#if DEBUG
        // Isolated snapshots may seed a verified cover in their own cache. Never fetch fixture URLs.
        cacheOnly = LauncherSingleInstance.NotificationProbe;
        if (cacheOnly && (icon || !listing.IsUrsa))
        {
            var resource = source.AbsolutePath switch
            {
                "/preview/garage.webp" => "Multiplayer/garage.webp",
                "/preview/harbor.png" => "Horizon/Compass.png",
                "/preview/harbor-cover.png" => "Horizon/BeaconDusk.png",
                "/preview/sunset.png" => "Horizon/BeaconDawn.png",
                _ => null
            };
            if (resource is null) return null;
            var example = new BitmapImage { DecodePixelWidth = icon ? maxIconWidth : 0 };
            example.UriSource = new Uri("ms-appx:///Resources/" + resource);
            return example;
        }
#endif
        return await LoadImageAsync(source, token, icon ? maxIconWidth : 2560, icon ? null : listing.CoverHash, cacheOnly);
    }

    // Notice URLs carry no digest. Never put them in the persistent cover cache.
    internal static async Task<BitmapImage?> LoadNoticeAsync(Uri? source, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (source is null || !MultiplayerMedia.TrustedArtwork(source)) return null;
#if DEBUG
        if (LauncherSingleInstance.NotificationProbe)
            return source.AbsolutePath == "/preview/garage.webp"
                ? new BitmapImage(new Uri("ms-appx:///Resources/Multiplayer/garage.webp"))
                : null;
#endif
        return await LoadImageAsync(source, token, 1280, null, false);
    }

    private static async Task<BitmapImage?> LoadImageAsync(Uri source, CancellationToken token, int maxWidth,
        string? digest, bool cacheOnly)
    {
        try
        {
            byte[] bytes = await MultiplayerMediaClient.FetchAsync(source, false, token, digest, cacheOnly);
            using var memory = new MemoryStream(bytes, writable: false);
            using var stream = memory.AsRandomAccessStream();
            int width = await MultiplayerPreview.InspectPosterAsync(stream, token);
            var image = new BitmapImage { DecodePixelWidth = Math.Min(width, maxWidth) };
            await image.SetSourceAsync(stream).AsTask(token);
            token.ThrowIfCancellationRequested();
            return image.PixelWidth > 0 && image.PixelHeight > 0 ? image : null;
        }
        catch (Exception error) when (MultiplayerPreview.Recoverable(error))
        {
            token.ThrowIfCancellationRequested();
            return null;
        }
    }
}
