using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.Graphics.Canvas;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Foundation;
using Lens = LauncherVI.SkinLiquidOptics.Lens;
using Surface = LauncherVI.SkinLiquidOptics.Surface;

namespace LauncherVI;

// The host opts in only stationary, native surfaces with transparency enabled.
// Replace the local brush, never the control template, its content or hit target.
internal sealed class SkinLiquidLens
{
    private static readonly ConditionalWeakTable<ImageBrush, AcrylicBrush> Sources = new();
    private static readonly ConditionalWeakTable<FrameworkElement, Artwork> Shared = new();

    internal static object Underlying(object value) =>
        value is ImageBrush image && Sources.TryGetValue(image, out var source) ? source : value;

    internal static void Attach(FrameworkElement element, FrameworkElement artworkHost,
        LauncherThemePack pack, bool dark, SkinLayoutScope scope, string page = "home")
    {
        DependencyProperty? property = element switch
        {
            Control => Control.BackgroundProperty,
            Border => Border.BackgroundProperty,
            Panel => Panel.BackgroundProperty,
            _ => null
        };
        var path = LauncherSkinPolicy.FindBackground(pack.Skin, page, dark);
        if (property is null || path is null ||
            Path.GetExtension(path).ToLowerInvariant() is not (".jpg" or ".jpeg" or ".png")) return;
        if (!Shared.TryGetValue(artworkHost, out var art) || !art.Matches(pack, path))
        {
            Shared.Remove(artworkHost);
            Shared.Add(artworkHost, art = new Artwork(pack, path));
        }
        var lens = new SkinLiquidLens(element, artworkHost, property, art);
        scope.OnReset(lens.Detach);
        lens.QueueLayout(null, EventArgs.Empty);
    }

    // Decode once per wallpaper and serialize GPU reads off the UI thread. The last
    // user retires the bitmap after any in-flight render, including on theme reset.
    private sealed class Artwork(LauncherThemePack pack, string path)
    {
        private readonly Lazy<Task<CanvasBitmap?>> _source = new(() =>
            SkinLiquidOptics.DecodeAsync(pack.RootPath, path));
        private readonly object _gate = new();
        private bool _retired;
        internal int Users;
        internal bool Matches(LauncherThemePack other, string file) => ReferenceEquals(pack, other) && path == file;

        internal async Task<Surface?> SampleAsync(Lens lens, CancellationToken cancellation)
        {
            Task<CanvasBitmap?> source;
            lock (_gate)
            {
                if (_retired || cancellation.IsCancellationRequested) return null;
                source = _source.Value;
            }
            var bitmap = await source.ConfigureAwait(false);
            lock (_gate)
            {
                if (_retired || bitmap is null || cancellation.IsCancellationRequested) return null;
                return SkinLiquidOptics.Render(bitmap, lens, pack.Skin?.ImageAspectRatio);
            }
        }

        internal async Task ReleaseAsync()
        {
            lock (_gate) _retired = true;
            if (!_source.IsValueCreated) return;
            try { (await _source.Value.ConfigureAwait(false))?.Dispose(); }
            catch (Exception) { /* A missing or unsupported device already fell back to acrylic. */ }
        }
    }

    private readonly FrameworkElement _element, _host;
    private readonly DependencyProperty _property;
    private readonly Artwork _art;
    private readonly DispatcherQueueTimer _delay;
    private readonly long _subscription;
    private readonly Dictionary<AcrylicBrush, ImageBrush> _states = new();
    private CancellationTokenSource? _pending;
    private Lens _bounds;
    private Surface? _surface;
    private ImageBrush? _applied;
    private bool _detached, _setting, _queued, _scheduled;

    private SkinLiquidLens(FrameworkElement element, FrameworkElement host, DependencyProperty property, Artwork art)
    {
        _element = element;
        _host = host;
        _property = property;
        _art = art;
        _delay = element.DispatcherQueue.CreateTimer();
        _delay.IsRepeating = false;
        _delay.Interval = TimeSpan.FromMilliseconds(105);
        _delay.Tick += UpdateLayout;
        _subscription = element.RegisterPropertyChangedCallback(property, BackgroundChanged);
        element.LayoutUpdated += QueueLayout;
        element.SizeChanged += Resizing;
        host.SizeChanged += Resizing;
        element.Unloaded += Unloaded;
        ++art.Users;
    }

    private Lens Measure()
    {
        if (!_element.IsLoaded || _element.Visibility != Visibility.Visible || _host.Visibility != Visibility.Visible ||
            _host.XamlRoot is not { } root || _element.XamlRoot != root ||
            _host.ActualWidth <= 0 || _host.ActualHeight <= 0) return default;
        var area = _element.TransformToVisual(_host).TransformBounds(
            new Rect(0, 0, _element.ActualWidth, _element.ActualHeight));
        float scale = (float)Math.Clamp(root.RasterizationScale, 1, 1.5);
        int w = (int)Math.Round(area.Width * scale), h = (int)Math.Round(area.Height * scale);
        if (w is < 8 or > 2048 || h is < 8 or > 1024 || w * h > 320_000) return default;
        double radius = _element switch
        {
            Control c => c.CornerRadius.TopLeft,
            Border b => b.CornerRadius.TopLeft,
            Grid g => g.CornerRadius.TopLeft,
            StackPanel p => p.CornerRadius.TopLeft,
            _ => 0
        };
        static float Snap(double value) => (float)Math.Round(value * 2) / 2;
        return new Lens(w, h, Snap(radius * scale * area.Width / _element.ActualWidth), scale, Snap(area.X), Snap(area.Y),
            Snap(_host.ActualWidth), Snap(_host.ActualHeight));
    }

    // LayoutUpdated is global. Coalesce it before making any WinRT/transform calls.
    // An actual resize also postpones the sample until the drag has settled.
    private void QueueLayout(object? sender, object args)
    {
        if (_scheduled || _detached) return;
        _scheduled = true;
        _delay.Start();
    }

    private void Resizing(object sender, SizeChangedEventArgs args)
    {
        if (_detached) return;
        _pending?.Cancel();
        if (_scheduled) _delay.Stop();
        _scheduled = true;
        _delay.Start();
    }

    private void UpdateLayout(DispatcherQueueTimer sender, object args)
    {
        _scheduled = false;
        if (_detached) return;
        try
        {
            var bounds = Measure();
            if (bounds == _bounds && (bounds == default || _surface is not null ||
                _pending is { IsCancellationRequested: false })) return;
            ResetSample();
            _bounds = bounds;
            if (bounds == default) Restore();
            else _ = RenderAsync(bounds);
        }
        catch (Exception) { Detach(); }
    }

    private void BackgroundChanged(DependencyObject sender, DependencyProperty property)
    {
        // Do not change a brush reentrantly while WinUI is applying a state.
        if (_setting || _detached || _queued) return;
        _queued = _element.DispatcherQueue.TryEnqueue(() =>
        {
            _queued = false;
            if (!_detached) Paint();
        });
    }

    private async Task RenderAsync(Lens bounds)
    {
        using var job = new CancellationTokenSource();
        _pending = job;
        try
        {
            var surface = await Task.Run(() => _art.SampleAsync(bounds, job.Token));
            if (job.IsCancellationRequested || _detached) return;
            if (surface is null) { Detach(); return; }
            _surface = surface;
            Paint();
        }
        catch (Exception) { if (!job.IsCancellationRequested) Detach(); }
        finally { if (ReferenceEquals(_pending, job)) _pending = null; }
    }

    private void Paint()
    {
        if (_surface is null) return;
        try
        {
            var value = _element.ReadLocalValue(_property);
            if (Underlying(value) is not AcrylicBrush source) return;
            if (!_states.TryGetValue(source, out var brush))
            {
                var bitmap = new WriteableBitmap(_bounds.Width, _bounds.Height);
                var pixels = SkinLiquidOptics.Tint(_surface, source.TintColor, source.TintOpacity);
                using (var buffer = bitmap.PixelBuffer.AsStream()) buffer.Write(pixels);
                bitmap.Invalidate();
                brush = new ImageBrush { ImageSource = bitmap, Stretch = Stretch.Fill, Opacity = source.Opacity };
                Sources.Add(brush, source);
                if (_states.Count == 6) _states.Clear();
                _states.Add(source, brush);
            }
            if (ReferenceEquals(value, brush)) return;
            _setting = true;
            _element.SetValue(_property, brush);
            _applied = brush;
        }
        catch (Exception) { Detach(); }
        finally { _setting = false; }
    }

    private void ResetSample()
    {
        _delay.Stop();
        _scheduled = false;
        _pending?.Cancel();
        _surface = null;
        _bounds = default;
        _states.Clear();
    }

    private void Restore()
    {
        if (_applied is { } current && ReferenceEquals(_element.ReadLocalValue(_property), current) &&
            Sources.TryGetValue(current, out var source)) _element.SetValue(_property, source);
        _applied = null;
    }

    private void Unloaded(object sender, RoutedEventArgs args)
    {
        ResetSample();
        Restore();
    }

    private void Detach()
    {
        if (_detached) return;
        _detached = true;
        ResetSample();
        _delay.Tick -= UpdateLayout;
        _element.LayoutUpdated -= QueueLayout;
        _element.SizeChanged -= Resizing;
        _host.SizeChanged -= Resizing;
        _element.Unloaded -= Unloaded;
        _element.UnregisterPropertyChangedCallback(_property, _subscription);
        if (--_art.Users == 0 && !_host.DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, Release)) Release();
        Restore();

        void Release()
        {
            if (_art.Users != 0) return;
            if (Shared.TryGetValue(_host, out var current) && ReferenceEquals(current, _art)) Shared.Remove(_host);
            _ = Task.Run(_art.ReleaseAsync);
        }
    }
}
