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
    private readonly Dictionary<(Uri, string), WriteableBitmap> _previewCache = [];

    private Action<bool> AttachPreview(StackPanel root, WorkshopItem item, Button toggle, bool expanded)
    {
        var frame = new Border
        {
            Visibility = Visibility.Collapsed,
            HorizontalAlignment = HorizontalAlignment.Left,
            CornerRadius = new CornerRadius(6),
        };
        AutomationProperties.SetName(frame, item.LocalizedTitle(_language));
        root.Children.Add(frame);
        Storyboard? motion = null;
        CancellationTokenSource? lifetime = null;
        bool started = false;

        void Resize(bool animate, bool appear = false)
        {
            if (frame.Background is null || root.ActualWidth <= 0) return;
            double width = Math.Min(root.ActualWidth, expanded ? 768 : 256);
            double from = appear ? width * .96 : frame.ActualWidth;
            motion?.Stop();
            frame.Visibility = toggle.Visibility = Visibility.Visible;
            frame.Width = width;
            frame.Height = width * 9 / 16;
            if (!animate || !_animateDetails || from <= 0) return;
            motion = new Storyboard();
            Animate(nameof(Width), from, width);
            Animate(nameof(Height), from * 9 / 16, frame.Height);
            if (appear) Animate(nameof(Opacity), 0, 1);
            motion.Begin();

            void Animate(string property, double begin, double end)
            {
                var step = new DoubleAnimation
                {
                    From = begin, To = end, EnableDependentAnimation = true,
                    Duration = TimeSpan.FromMilliseconds(expanded || appear ? 190 : 140),
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                };
                Storyboard.SetTarget(step, frame);
                Storyboard.SetTargetProperty(step, property);
                motion.Children.Add(step);
            }
        }

        async void LoadVisible()
        {
            if (started || !root.IsLoaded || root.ActualWidth <= 0 || frame.Background is not null) return;
            try
            {
                double top = root.TransformToVisual(WorkshopScrollViewer).TransformPoint(default).Y;
                if (top > WorkshopScrollViewer.ActualHeight + 200 || top + root.ActualHeight < -200) return;
                started = true;
                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(_lifetime);
                lifetime = attempt;
                try
                {
                    var image = await PreviewBitmapAsync(item, attempt.Token);
                    if (image is null || attempt.IsCancellationRequested || !root.IsLoaded) return;
                    frame.Background = new ImageBrush { ImageSource = image, Stretch = Stretch.Uniform };
                    Resize(true, appear: true);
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
        root.EffectiveViewportChanged += (_, _) => LoadVisible();
        root.SizeChanged += (_, args) =>
        {
            if (args.PreviousSize.Width == args.NewSize.Width) return;
            Resize(false);
            LoadVisible();
        };
        root.Unloaded += (_, _) => { lifetime?.Cancel(); started = false; motion?.Stop(); };
        return open => { expanded = open; Resize(true); };
    }

    private async Task<WriteableBitmap?> PreviewBitmapAsync(WorkshopItem item, CancellationToken token)
    {
        var key = (item.PreviewImage!, item.Version);
        if (_previewCache.TryGetValue(key, out var cached)) return cached;
        if (LauncherOnlineStatus.ManualOffline) return null;
        await _previewSlots.WaitAsync(token);
        try
        {
            if (_previewCache.TryGetValue(key, out cached)) return cached;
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
