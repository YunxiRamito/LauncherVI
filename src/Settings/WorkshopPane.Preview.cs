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

    private Border? AttachPreview(StackPanel root, Grid layout, WorkshopItem item)
    {
        if (item.PreviewImage is null) return null;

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
        Grid.SetRow(frame, 0);
        layout.Children.Add(frame);
        Storyboard? motion = null;
        CancellationTokenSource? lifetime = null;
        bool started = false;

        frame.SizeChanged += (_, args) =>
        {
            if (args.NewSize.Width != args.PreviousSize.Width)
                frame.Height = args.NewSize.Width * 9 / 16;
        };

        async void LoadVisible()
        {
            if (started || !root.IsLoaded || root.ActualWidth <= 0 || frame.Child is null) return;
            try
            {
                double top = layout.TransformToVisual(WorkshopScrollViewer).TransformPoint(default).Y;
                if (top > WorkshopScrollViewer.ActualHeight + 200 || top + layout.ActualHeight < -200) return;
                started = true;
                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(_lifetime);
                lifetime = attempt;
                try
                {
                    var image = await PreviewBitmapAsync(item, attempt.Token);
                    if (image is null || attempt.IsCancellationRequested || !root.IsLoaded) return;
                    frame.Child = null;
                    frame.Background = new ImageBrush { ImageSource = image, Stretch = Stretch.UniformToFill };
                    frame.Opacity = 1;
                    if (!_animateDetails) return;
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
        root.Loaded += (_, _) => LoadVisible();
        layout.EffectiveViewportChanged += (_, _) => LoadVisible();
        root.SizeChanged += (_, args) =>
        {
            if (args.PreviousSize.Width == args.NewSize.Width) return;
            LoadVisible();
        };
        root.Unloaded += (_, _) => { lifetime?.Cancel(); started = false; motion?.Stop(); };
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
