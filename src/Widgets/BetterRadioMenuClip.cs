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

// Quick 2.4 expands one WebView2 for both the card and its menu. If its native
// outline fails, WinUI paints an opaque rectangle even with a transparent page.
internal sealed class BetterRadioMenuClip(FrameworkElement card, WebView2 web) : IDisposable
{
    private CompositionGeometricClip? _owned;
    private Rect? _menu;
    private Vector2 _radius;

    internal static BetterRadioMenuClip? Attach(IWidgetView view, FrameworkElement root)
    {
        var version = view.GetType().Assembly.GetName().Version;
        if (version is not { Major: 2, Minor: 4 } || FindBrowser(root) is not { } browser ||
            browser.DefaultBackgroundColor.A != 0)
            return null;

        var guard = new BetterRadioMenuClip(root, browser);
        browser.WebMessageReceived += guard.OnMessage;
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
            // The plugin handles the same message and resizes the browser. Check
            // once at the next frame, with the final bounds, before presenting it.
            if (_menu == null) CompositionTarget.Rendering += OnRendering;
            _menu = new Rect(x, y, w, h);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException or KeyNotFoundException) { }
    }

    private void OnRendering(object? sender, object args)
    {
        CompositionTarget.Rendering -= OnRendering;
        var menu = _menu;
        _menu = null;
        if (!web.IsLoaded || menu == null) return;
        try { Apply(menu.Value); }
        catch (Exception ex) { LauncherLog.Write("widgets", $"Menu clip unavailable: {ex.GetType().Name}"); }
    }

    private void Apply(Rect bounds)
    {
        var visual = ElementCompositionPreview.GetElementVisual(web);
        if (visual.Clip != null && !ReferenceEquals(visual.Clip, _owned)) return;
        if (bounds.Right > web.ActualWidth + 2 || bounds.Bottom > web.ActualHeight + 2) return;

        var origin = card.TransformToVisual(web).TransformPoint(default);
        var device = CanvasDevice.GetSharedDevice();
        using var body = CanvasGeometry.CreateRoundedRectangle(device, (float)origin.X, (float)origin.Y,
            (float)card.ActualWidth, (float)card.ActualHeight, _radius.X, _radius.Y);
        using var menu = CanvasGeometry.CreateRoundedRectangle(device, bounds, _radius.X, _radius.Y);
        using var outline = body.CombineWith(menu, Matrix3x2.Identity, CanvasGeometryCombine.Union);
        var geometry = visual.Compositor.CreatePathGeometry(new CompositionPath(outline));
        var clip = visual.Compositor.CreateGeometricClip(geometry);
        visual.Clip = clip;
        _owned = clip;
    }

    private void Clear()
    {
        if (_menu != null) CompositionTarget.Rendering -= OnRendering;
        _menu = null;
        if (_owned == null) return;
        var visual = ElementCompositionPreview.GetElementVisual(web);
        if (ReferenceEquals(visual.Clip, _owned)) visual.Clip = null;
        _owned = null;
    }

    public void Dispose()
    {
        web.WebMessageReceived -= OnMessage;
        Clear();
    }
}
