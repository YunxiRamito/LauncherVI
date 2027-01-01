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
        try
        {
            byte[] bytes = await MultiplayerMediaClient.FetchAsync(source, false, token, icon ? null : listing.CoverHash, cacheOnly);
            using var memory = new MemoryStream(bytes, writable: false);
            using var stream = memory.AsRandomAccessStream();
            int width = await MultiplayerPreview.InspectPosterAsync(stream, token);
            var image = new BitmapImage { DecodePixelWidth = icon ? Math.Min(width, maxIconWidth) : width };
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
