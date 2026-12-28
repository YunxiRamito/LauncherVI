using System.Numerics;
using System.Text.Json;
using LauncherVI.Plugins;
using LauncherVI.Engine;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Geometry;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Microsoft.Web.WebView2.Core;
using Windows.Foundation;

namespace LauncherVI;

// Quick 2.4 expands one WebView2 for both the card and its menu. Its browser clip
// can be replaced during resize, so constrain the parent independently while open.
internal sealed class BetterRadioMenuClip(FrameworkElement card, WebView2 web, Border edge) : IDisposable
{
    private CompositionGeometricClip? _owned;
    private Rect? _menu;
    private Vector2 _radius;
    private bool _queued;

    // Rounding the parent would clip both the web menu and its hit-test region.
    internal static Grid CreateFrame(FrameworkElement root, Brush surface, Brush stroke,
        Action<Border> applyCorners, out Border outline)
    {
        var fill = new Border { Background = surface, IsHitTestVisible = false };
        outline = new Border { BorderThickness = new Thickness(1), BorderBrush = stroke, IsHitTestVisible = false };
        applyCorners(fill);
        applyCorners(outline);
        return new Grid { Children = { fill, root, outline } };
    }

    internal static BetterRadioMenuClip? Attach(IWidgetView view, FrameworkElement root, Border outline)
    {
        var version = view.GetType().Assembly.GetName().Version;
        if (version is not { Major: 2, Minor: 4 } || FindBrowser(root) is not { } browser ||
            browser.DefaultBackgroundColor.A != 0)
            return null;

        var guard = new BetterRadioMenuClip(root, browser, outline);
        browser.WebMessageReceived += guard.OnMessage;
        browser.SizeChanged += guard.OnSizeChanged;
        browser.Unloaded += guard.OnUnloaded;
        return guard;
    }

    private static WebView2? FindBrowser(DependencyObject node)
    {
        if (node is WebView2 browser) return browser;
        int count = VisualTreeHelper.GetChildrenCount(node);
        for (int i = 0; i < count; i++)
            if (FindBrowser(VisualTreeHelper.GetChild(node, i)) is { } child) return child;
        return null;
    }

    private void OnMessage(WebView2 sender, CoreWebView2WebMessageReceivedEventArgs args)
    {
        try
        {
            var json = args.WebMessageAsJson;
            if (json.Length > 1024) return;
            using var message = JsonDocument.Parse(json);
            var data = message.RootElement;
            if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty("type", out var type) ||
                type.ValueKind != JsonValueKind.String) return;
            if (type.ValueEquals("flyout"))
            {
                if (ElementCompositionPreview.GetElementVisual(web).Clip is CompositionGeometricClip
                    { Geometry: CompositionRoundedRectangleGeometry body })
                    _radius = body.CornerRadius;
                Clear();
                return;
            }
            if (!type.ValueEquals("menuRect")) return;

            int x = data.GetProperty("x").GetInt32(), y = data.GetProperty("y").GetInt32();
            int w = data.GetProperty("w").GetInt32(), h = data.GetProperty("h").GetInt32();
            if (x < 0 || y < 0 || w <= 0 || h <= 0) return;
            // Never draw the card's bottom edge across the expanded menu.
            edge.Visibility = Visibility.Collapsed;
            _menu = new Rect(x, y, w, h);
            Schedule();
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException or KeyNotFoundException) { }
    }

    private void OnSizeChanged(object sender, SizeChangedEventArgs args) => Schedule();
    private void OnUnloaded(object sender, RoutedEventArgs args) => Clear();

    private void Schedule()
    {
        if (_queued || _menu == null) return;
        _queued = true;
        CompositionTarget.Rendering += OnRendering;
    }

    private void OnRendering(object? sender, object args)
    {
        CompositionTarget.Rendering -= OnRendering;
        _queued = false;
        if (!web.IsLoaded || _menu is not { } menu) return;
        try { Apply(menu); }
        catch (Exception ex) { LauncherLog.Write("widgets", $"Menu clip unavailable: {ex.GetType().Name}"); }
    }

    private void Apply(Rect bounds)
    {
        var visual = ElementCompositionPreview.GetElementVisual(card);
        if (visual.Clip != null && !ReferenceEquals(visual.Clip, _owned)) return;
        if (bounds.Right > web.ActualWidth + 2 || bounds.Bottom > web.ActualHeight + 2 ||
            card.ActualWidth <= 0 || card.ActualHeight <= 0) return;

        var menuBounds = web.TransformToVisual(card).TransformBounds(bounds);
        // Quick's pixel skin has an outer stroke. Glass uses a tighter radius on the menu.
        bool pixel = _radius == Vector2.Zero;
        float menuRadius = Math.Min(_radius.X, 22);
        if (pixel)
            menuBounds = new Rect(menuBounds.X - 2, menuBounds.Y - 2, menuBounds.Width + 4, menuBounds.Height + 6);
        var device = CanvasDevice.GetSharedDevice();
        using var body = CanvasGeometry.CreateRoundedRectangle(device, pixel ? -3 : 0, pixel ? -3 : 0,
            (float)card.ActualWidth + (pixel ? 6 : 0), (float)card.ActualHeight + (pixel ? 8 : 0), _radius.X, _radius.Y);
        using var menu = CanvasGeometry.CreateRoundedRectangle(device, menuBounds, menuRadius, menuRadius);
        using var outline = body.CombineWith(menu, Matrix3x2.Identity, CanvasGeometryCombine.Union);
        var geometry = visual.Compositor.CreatePathGeometry(new CompositionPath(outline));
        var clip = visual.Compositor.CreateGeometricClip(geometry);
        visual.Clip = clip;
        _owned = clip;
    }

    private void Clear()
    {
        if (_queued) CompositionTarget.Rendering -= OnRendering;
        _queued = false;
        edge.Visibility = Visibility.Visible;
        _menu = null;
        if (_owned == null) return;
        var visual = ElementCompositionPreview.GetElementVisual(card);
        if (ReferenceEquals(visual.Clip, _owned)) visual.Clip = null;
        _owned = null;
    }

    public void Dispose()
    {
        web.WebMessageReceived -= OnMessage;
        web.SizeChanged -= OnSizeChanged;
        web.Unloaded -= OnUnloaded;
        Clear();
    }
}
