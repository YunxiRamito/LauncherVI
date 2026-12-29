using System.Net.Http;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;

namespace LauncherVI;

public sealed partial class WorkshopPane
{
    private readonly SemaphoreSlim _previewSlots = new(3);
    private readonly Dictionary<(string, Uri?, string), WriteableBitmap> _previewCache = [];

    internal void ClearPreviewCache() => _previewCache.Clear();

    private Border? AttachPreview(Grid layout, WorkshopItem item)
    {
        return AttachPreview(layout, item, WorkshopScrollViewer);
    }

    private Border? AttachPreview(Grid layout, WorkshopItem item, ScrollViewer viewport)
    {
        if (item.PreviewImage is null) return null;

        var frame = CreatePreview(item, viewport);
        layout.Children.Add(frame);
        frame.SizeChanged += (_, args) =>
        {
            if (args.NewSize.Width != args.PreviousSize.Width)
                frame.Height = args.NewSize.Width * 9 / 16;
        };
        return frame;
    }

    internal Border CreatePreview(WorkshopItem item, ScrollViewer viewport)
    {
        var frame = new Border
        {
            Background = _lineBrush, CornerRadius = new CornerRadius(6),
            Child = new FontIcon
            {
                Glyph = item.Kind == "theme" ? "\uE790" : "\uE74C",
                FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                FontSize = 32,
                Foreground = _mutedBrush,
            }
        };
        AutomationProperties.SetName(frame, item.LocalizedTitle(_language));
        frame.VerticalAlignment = VerticalAlignment.Center;
        Storyboard? motion = null;
        CancellationTokenSource? lifetime = null;
        bool started = false;

        async void LoadVisible()
        {
            if (started || !frame.IsLoaded || frame.ActualWidth <= 0 || frame.Child is null) return;
            try
            {
                double top = frame.TransformToVisual(viewport).TransformPoint(default).Y;
                if (top > viewport.ActualHeight + 200 || top + frame.ActualHeight < -200) return;
                started = true;
                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(_lifetime);
                lifetime = attempt;
                try
                {
                    var image = await PreviewBitmapAsync(item, attempt.Token);
                    if (image is null || attempt.IsCancellationRequested || !frame.IsLoaded) return;
                    frame.Child = null;
                    // Keep the original ImageBrush for the details dialog. Show logos and portrait
                    // screenshots in full on the card surface, without decoding a second background.
                    double aspect = (double)image.PixelWidth / image.PixelHeight;
                    frame.Background = new ImageBrush
                    {
                        ImageSource = image,
                        Stretch = aspect is < 1.5 or > 2.1 ? Stretch.Uniform : Stretch.UniformToFill
                    };
                    frame.Opacity = 1;
                    if (!CardMotionEnabled) return;
                    motion = new Storyboard();
                    var fade = new DoubleAnimation
                    {
                        From = 0, To = 1, Duration = TimeSpan.FromMilliseconds(170),
                        EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                    };
                    Storyboard.SetTarget(fade, frame);
                    Storyboard.SetTargetProperty(fade, nameof(Opacity));
                    motion.Children.Add(fade);
                    motion.Begin();
                }
                finally { if (lifetime == attempt) lifetime = null; }
            }
            catch (Exception error) when (error is OperationCanceledException or HttpRequestException or IOException or
                ArgumentException or System.Runtime.InteropServices.COMException or InvalidOperationException or NotSupportedException)
            {
                // Artwork is optional. Keep the normal text-only card and controls.
            }
        }
        frame.Loaded += (_, _) => LoadVisible();
        frame.EffectiveViewportChanged += (_, _) => LoadVisible();
        frame.SizeChanged += (_, args) =>
        {
            if (args.PreviousSize.Width == args.NewSize.Width) return;
            LoadVisible();
        };
        frame.Unloaded += (_, _) => { lifetime?.Cancel(); started = false; motion?.Stop(); };
        return frame;
    }

    private async Task<WriteableBitmap?> PreviewBitmapAsync(WorkshopItem item, CancellationToken token)
    {
        var key = (item.Id, item.PreviewImage, item.Version);
        if (_previewCache.TryGetValue(key, out var cached)) return cached;
        if (WorkshopOffline) return null;
        await _previewSlots.WaitAsync(token);
        try
        {
            if (_previewCache.TryGetValue(key, out cached)) return cached;
            if (WorkshopOffline) return null;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token, LauncherOnlineStatus.NetworkToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            var handler = LauncherConnectionHttp.CreateHandler(LauncherConnectionRuntime.Settings, LauncherNetworkScope.PublicWebsite);
            handler.AllowAutoRedirect = false;
            using var client = new HttpClient(OnlineOperation.Guard(handler)) { MaxResponseContentBufferSize = WorkshopPreview.MaxBytes };
            var bytes = await WorkshopPreview.FetchAsync(item, client, timeout.Token);
            if (bytes is null) return null;
            using var decoded = await WorkshopPreview.DecodeAsync(bytes, timeout.Token);
            if (decoded is null) return null;
            timeout.Token.ThrowIfCancellationRequested();
            var image = new WriteableBitmap(decoded.PixelWidth, decoded.PixelHeight);
            decoded.CopyToBuffer(image.PixelBuffer);
            image.Invalidate();
            if (_previewCache.Count >= 12) _previewCache.Remove(_previewCache.Keys.First());
            return _previewCache[key] = image;
        }
        finally { _previewSlots.Release(); }
    }
}
