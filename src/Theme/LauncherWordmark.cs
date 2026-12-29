using System.IO;
using System.Numerics;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Svg;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.UI;

namespace LauncherVI;

// One temporary visual tree. Paths use the title font, with a continuous dim outline
// behind a shorter bright stroke. All per-frame work stays on the compositor.
internal sealed class LauncherWordmark : IDisposable
{
    private const string Letters = "LauncherVI";
    private const float Baseline = 82;
    private readonly FrameworkElement _host;
    private readonly ContainerVisual _mark;
    private readonly Compositor _compositor;
    private readonly Vector2 _center;
    private readonly Vector3 _drawScale;
    private readonly List<(CompositionColorGradientStop Stop, SolidColorBrush Source)> _fillColors = [];

    internal LauncherWordmark(FrameworkElement host, SolidColorBrush ink, SolidColorBrush accent, bool dark)
    {
        _host = host;
        _compositor = ElementCompositionPreview.GetElementVisual(host).Compositor;
        var device = CanvasDevice.GetSharedDevice();
        // CanvasTextLayout cannot resolve ms-appx font URIs in the unpackaged
        // launcher. The embedded outlines preserve Russo One's advances at 100 units/em.
        using var stream = typeof(LauncherWordmark).Assembly.GetManifestResourceStream("LauncherVI.Wordmark.svg")
            ?? throw new InvalidOperationException("Missing wordmark");
        using var reader = new StreamReader(stream);
        using var document = CanvasSvgDocument.LoadFromXml(device, reader.ReadToEnd());
        var size = new Vector2(615, 95);
        _center = size / 2;
        _mark = _compositor.CreateContainerVisual();
        _mark.Size = size;
        _mark.CenterPoint = new Vector3(_center, 0);
        _mark.Offset = new Vector3((float)host.ActualWidth / 2 - _center.X, (float)host.ActualHeight / 2 - _center.Y, 0);
        float scale = Math.Min((float)host.ActualWidth * .40f / size.X, (float)host.ActualHeight * .24f / size.Y);
        _mark.Scale = _drawScale = new Vector3(scale, scale, 1);

        var outlines = _compositor.CreateShapeVisual();
        var solids = _compositor.CreateShapeVisual();
        outlines.Size = solids.Size = size;
        _mark.Children.InsertAtTop(outlines);
        _mark.Children.InsertAtTop(solids);
        for (int i = 0; i < Letters.Length; i++)
        {
            using var element = document.FindElementById(Letters[i].ToString());
            using var data = (CanvasSvgPathAttribute)element.GetAttribute("d");
            using var glyph = data.CreatePathGeometry();
            var path = new CompositionPath(glyph);
            bool vi = Letters[i] is 'V' or 'I';
            var source = vi ? accent : ink;
            var color = source.Color;
            var light = LauncherPalette.Mix(color, dark || vi ? Microsoft.UI.Colors.White : accent.Color, vi ? .28 : .16);
            int start = 25 + 17 * i;
            var edge = _compositor.CreatePathGeometry(path);
            var head = _compositor.CreatePathGeometry(path);
            edge.TrimOffset = head.TrimOffset = vi ? 0 : i * .27f % 1;
            edge.TrimEnd = head.TrimEnd = 0;
            Stroke(outlines, edge, color, 1.55f, 162);
            Stroke(outlines, head, color, 20, dark ? 9 : 4);
            Stroke(outlines, head, color, 10, dark ? 24 : 10);
            Stroke(outlines, head, color, 5, dark ? 55 : 22);
            Stroke(outlines, head, light, 2.2f, 255);
            Scalar(edge, "TrimEnd", 0, 1, start, 470);
            Scalar(head, "TrimEnd", 0, 1, start, 470);
            Scalar(head, "TrimStart", 0, 1, start + 130, 470);

            var fill = _compositor.CreateSpriteShape(_compositor.CreatePathGeometry(path));
            fill.FillBrush = Sweep(source, light, 548 + (int)(glyph.ComputeBounds().X / size.X * 268), Letters[i] == 'V');
            solids.Shapes.Add(fill);
        }
        Scalar(outlines, "Opacity", 1, 0, 698, 208);
        Vector(_mark, "Scale", new Vector3(scale * 1.045f, scale * 1.045f, 1), _drawScale, 0, 830, .18f, .68f, .35f, 1);
        ElementCompositionPreview.SetElementChildVisual(host, _mark);
    }

    private void Stroke(ShapeVisual layer, CompositionGeometry path, Color color, float width, int alpha)
    {
        var stroke = _compositor.CreateSpriteShape(path);
        stroke.StrokeBrush = _compositor.CreateColorBrush(LauncherPalette.WithAlpha(color, (byte)alpha));
        stroke.StrokeThickness = width;
        stroke.StrokeStartCap = stroke.StrokeEndCap = CompositionStrokeCap.Round;
        stroke.StrokeLineJoin = CompositionStrokeLineJoin.Round;
        layer.Shapes.Add(stroke);
    }

    private CompositionBrush Sweep(SolidColorBrush source, Color light, int start, bool rising)
    {
        var brush = _compositor.CreateLinearGradientBrush();
        foreach (float offset in new[] { 0, .32f })
        {
            var stop = _compositor.CreateColorGradientStop(offset, source.Color);
            brush.ColorStops.Add(stop);
            _fillColors.Add((stop, source));
        }
        brush.ColorStops.Add(_compositor.CreateColorGradientStop(.50f, light));
        brush.ColorStops.Add(_compositor.CreateColorGradientStop(.68f, LauncherPalette.WithAlpha(light, 0)));
        brush.ColorStops.Add(_compositor.CreateColorGradientStop(1, LauncherPalette.WithAlpha(light, 0)));
        var direction = rising ? new Vector2(.72f, -.55f) : new Vector2(1, .18f);
        var origin = new Vector2(.5f) - direction * .5f;
        Slide("StartPoint", origin);
        Slide("EndPoint", origin + direction);
        return brush;

        void Slide(string property, Vector2 point)
        {
            var animation = _compositor.CreateVector2KeyFrameAnimation();
            animation.InsertKeyFrame(0, point - direction * 1.2f);
            animation.InsertKeyFrame(1, point + direction * 1.2f, _compositor.CreateLinearEasingFunction());
            Play(brush, property, animation, start, 125);
        }
    }

    internal void Dock(TextBlock title)
    {
        // A wallpaper may finish extracting its accent while the strokes are
        // playing. Blend to the actual title brushes during the flight.
        foreach (var (stop, source) in _fillColors)
        {
            if (stop.Color == source.Color) continue;
            var tint = _compositor.CreateColorKeyFrameAnimation();
            tint.InsertKeyFrame(0, stop.Color);
            tint.InsertKeyFrame(1, source.Color);
            Play(stop, "Color", tint, 0, 200);
        }

        // BrandFit can shrink the whole text on compact layouts. Measure before
        // the title row starts moving and align the baseline, not the outer box.
        var transform = title.TransformToVisual(_host);
        var bounds = transform.TransformBounds(new Rect(0, 0, title.ActualWidth, title.ActualHeight));
        float scale = (float)bounds.Width / _mark.Size.X;
        if (!(scale > 0) || !float.IsFinite(scale)) throw new InvalidOperationException("Title not arranged");
        var baseline = transform.TransformPoint(new Point(title.ActualWidth / 2, title.BaselineOffset));
        var end = new Vector3((float)baseline.X - _center.X,
            (float)baseline.Y - _center.Y + (_center.Y - Baseline) * scale, 0);
        Vector(_mark, "Scale", _drawScale, new Vector3(scale, scale, 1), 0, 430, .32f, .02f, .16f, 1);
        // Offset and scale have independent easing. A small vertical lead softens the diagonal.
        var start = _mark.Offset;
        Scalar(_mark, "Offset.X", start.X, end.X, 0, 430, .38f, .02f, .17f, 1);
        Scalar(_mark, "Offset.Y", start.Y, end.Y, 0, 430, .32f, .05f, .16f, 1);
    }

    private void Scalar(CompositionObject target, string property, float from, float to, int delay, int duration,
        float x1 = .34f, float y1 = .16f, float x2 = .52f, float y2 = 1)
    {
        var animation = _compositor.CreateScalarKeyFrameAnimation();
        animation.InsertKeyFrame(0, from);
        animation.InsertKeyFrame(1, to, _compositor.CreateCubicBezierEasingFunction(new(x1, y1), new(x2, y2)));
        Play(target, property, animation, delay, duration);
    }

    private void Vector(CompositionObject target, string property, Vector3 from, Vector3 to, int delay, int duration,
        float x1, float y1, float x2, float y2)
    {
        var animation = _compositor.CreateVector3KeyFrameAnimation();
        animation.InsertKeyFrame(0, from);
        animation.InsertKeyFrame(1, to, _compositor.CreateCubicBezierEasingFunction(new(x1, y1), new(x2, y2)));
        Play(target, property, animation, delay, duration);
    }

    private static void Play(CompositionObject target, string property, KeyFrameAnimation animation, int delay, int duration)
    {
        animation.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay;
        animation.DelayTime = TimeSpan.FromMilliseconds(delay);
        animation.Duration = TimeSpan.FromMilliseconds(duration);
        target.StartAnimation(property, animation);
    }

    public void Dispose()
    {
        try { ElementCompositionPreview.SetElementChildVisual(_host, null); }
        finally { _mark.Dispose(); }
    }
}
