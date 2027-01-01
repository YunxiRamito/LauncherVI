using System.Diagnostics;
using System.IO;
using System.Numerics;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Brushes;
using Microsoft.Graphics.Canvas.Geometry;
using Microsoft.Graphics.Canvas.UI;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Windows.Foundation;
using Windows.UI;

namespace LauncherVI;

internal sealed class MultiplayerPoster : IDisposable
{
    internal CanvasControl Surface { get; } = new() { IsHitTestVisible = false };
    private readonly ModuleLifetime _theme;
    private readonly TaskCompletionSource _firstPaint = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal Task FirstPaint => _firstPaint.Task;
    private Artwork? _art;
    private int _generation;
    private bool _closed;
    private PosterFrame _frame;
    private float _titleHeight;
    private CanvasBitmap? _officialBackground;
    private float _backgroundOpacity;
    private long _backgroundStart;
    internal void SetTitleHeight(float height)
    {
        if (_closed || _titleHeight == height) return;
        _titleHeight = height;
        Surface.Invalidate();
    }

    internal bool Ready => _art is not null;
    private static Color Ink(byte a = 255) => Color.FromArgb(a, 29, 16, 49);

    internal MultiplayerPoster(ModuleLifetime theme)
    {
        _theme = theme;
        Surface.ClearColor = Ink();
        Surface.CreateResources += Create;
        Surface.Draw += Draw;
    }

    internal void Present(PosterFrame frame)
    {
        if (_closed || _frame == frame) return;
        _frame = frame;
        if (frame.Official <= 0 && _officialBackground is not null) DropOfficialBackground();
        Surface.Invalidate();
    }

    internal async Task SetOfficialBackgroundAsync(byte[] bytes, bool animate, CancellationToken token)
    {
        await FirstPaint.WaitAsync(token);
        if (_closed || _art is null) return;
        int generation = _generation;
        using var memory = new MemoryStream(bytes, writable: false);
        using var stream = memory.AsRandomAccessStream();
        await MultiplayerPreview.InspectPosterAsync(stream, token);
        token.ThrowIfCancellationRequested();
        if (_closed || generation != _generation) return;
        var bitmap = await CanvasBitmap.LoadAsync(Surface.Device, stream, 96).AsTask(token);
        if (_closed || generation != _generation || token.IsCancellationRequested)
        {
            bitmap.Dispose();
            return;
        }
        DropOfficialBackground();
        _officialBackground = bitmap;
        _backgroundOpacity = animate ? 0 : 1;
        if (animate)
        {
            _backgroundStart = Stopwatch.GetTimestamp();
            Microsoft.UI.Xaml.Media.CompositionTarget.Rendering += FadeBackground;
        }
        Surface.Invalidate();
    }

    private void FadeBackground(object? sender, object e)
    {
        if (_closed || _officialBackground is null) return;
        float elapsed = (float)Stopwatch.GetElapsedTime(_backgroundStart).TotalMilliseconds;
        _backgroundOpacity = PosterFrame.Ramp(0, 420, elapsed);
        if (_backgroundOpacity >= 1) FinishBackgroundFade();
        Surface.Invalidate();
    }

    internal void FinishBackgroundFade()
    {
        if (_backgroundStart == 0) return;
        _theme.Cleanup("multiplayer.background.stop", () =>
            Microsoft.UI.Xaml.Media.CompositionTarget.Rendering -= FadeBackground);
        _backgroundStart = 0;
        _backgroundOpacity = 1;
        if (!_closed) Surface.Invalidate();
    }

    internal void DropOfficialBackground()
    {
        FinishBackgroundFade();
        var previous = _officialBackground;
        _officialBackground = null;
        if (previous is not null) _theme.Cleanup("multiplayer.background.release", previous.Dispose);
        if (!_closed) Surface.Invalidate();
    }

    private void Create(CanvasControl canvas, CanvasCreateResourcesEventArgs args)
    {
        if (_closed) return;
        DropOfficialBackground();
        // Geometry and brushes from an old device cannot survive a failed reload.
        _art?.Dispose();
        _art = null;
        args.TrackAsyncAction(LoadAsync(canvas, ++_generation).AsAsyncAction());
    }

    private async Task LoadAsync(CanvasControl canvas, int generation)
    {
        var device = canvas.Device;
        Artwork? next = new(_theme);
        async Task Load(string name, Action<CanvasBitmap> set)
        {
            var image = await CanvasBitmap.LoadAsync(device,
                Path.Combine(AppContext.BaseDirectory, "Resources", "Multiplayer", name), 96);
            set(next.Keep(image));
        }
        try
        {
            // Decode independent sheets together. Load registers each completed
            // bitmap with this generation, including when a sibling fails.
            await Task.WhenAll(
                Load("Coast.png", b => next.Coast = b), Load("Coupe.png", b => next.DuskSky = b),
                Load("Lettering.png", b => next.Letters = b), Load("Shorelines.png", b => next.Shores = b),
                Load("Vignettes.png", b => next.Vignettes = b), Load("Bayside.png", b => next.Bayside = b),
                Load("Motel.png", b => next.Motel = b), Load("Promenade.png", b => next.Promenade = b));
            if (_closed || generation != _generation) return;
            next.Prepare(device);
            _art?.Dispose();
            _art = next;
            next = null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
            or InvalidOperationException or System.Runtime.InteropServices.COMException or OperationCanceledException)
        {
            // A missing illustration must not block repository or server selection.
            if (!_closed && generation == _generation)
            {
                _theme.Report("multiplayer.poster.load", ex);
                _firstPaint.TrySetResult();
            }
        }
        finally { next?.Dispose(); }
    }

    // The two posters are fixed at 1600 x 900. Place each cutout once,
    // then reveal it by clipping, with no per-panel transition tracks.
    private sealed record Panel(CanvasBitmap Sheet, Rect Source, CanvasGeometry Mask, Rect Bounds,
        float FocusX, float FocusY)
    {
        internal Matrix3x2 Placement { get; init; } = Matrix3x2.Identity;
        internal bool Square { get; init; }

        internal Panel Place(float x, float y, float width, float height, bool square = false) => this with
        {
            Square = square,
            Placement = Matrix3x2.CreateTranslation(-(float)Bounds.X, -(float)Bounds.Y)
                * Matrix3x2.CreateScale(width / (float)Bounds.Width, height / (float)Bounds.Height)
                * Matrix3x2.CreateTranslation(x, y)
        };
    }

    // Geometry and brushes live with the CanvasDevice. Drawing a new frame changes
    // brush endpoints and masks without decoding or recolouring any bitmap on the CPU.
    private sealed class Artwork(ModuleLifetime theme) : IDisposable
    {
        private readonly List<IDisposable> _resources = [];
        internal CanvasBitmap Coast = null!, DuskSky = null!, Letters = null!, Shores = null!,
            Vignettes = null!, Bayside = null!, Motel = null!, Promenade = null!;
        internal CanvasGeometry VFace = null!, IFace = null!;
        internal Panel[] Sunset = [], Bay = [];
        internal CanvasLinearGradientBrush TitleShade = null!, LaunchShade = null!;
        internal CanvasLinearGradientBrush Wipe = null!, DuskTint = null!, BayTint = null!;
        internal CanvasLinearGradientBrush ChoiceFade = null!, DockFade = null!, AccountFade = null!,
            ListFade = null!;

        internal T Keep<T>(T asset) where T : IDisposable
        {
            _resources.Add(asset);
            return asset;
        }

        internal void Prepare(CanvasDevice device)
        {
            CanvasGeometry Shape(params Vector2[] points) => Keep(CanvasGeometry.CreatePolygon(device, points));
            CanvasLinearGradientBrush Brush(params (float Position, Color Color)[] stops) =>
                Keep(new CanvasLinearGradientBrush(device, stops.Select(s =>
                    new CanvasGradientStop { Position = s.Position, Color = s.Color }).ToArray()));
            static Color Shadow(byte alpha) => Color.FromArgb(alpha, 21, 15, 43);
            // Both fills use the same slender paths. A separate keyline keeps
            // the border width constant as the divider crosses either letter.
            VFace = Shape(new(25,16), new(94,16), new(168,186), new(234,16), new(PosterFrame.VRight,16),
                new(187,292), new(149,292));
            IFace = Shape(new(PosterFrame.ILeft,16), new(193,16), new(193,47), new(148,47), new(148,262), new(193,262),
                new(193,292), new(PosterFrame.ILeft,292), new(PosterFrame.ILeft,262), new(68,262), new(68,47), new(PosterFrame.ILeft,47));
            Panel Cut(CanvasBitmap sheet, Rect source, float x, float y, params Vector2[] corners)
            {
                var mask = Shape(corners);
                return new(sheet, source, mask, mask.ComputeBounds(), x, y);
            }
            // The sheets have a two-texel guard inside each painting, so cubic
            // filtering cannot bring a neighbouring panel through its edge.
            static Rect Accent(int x, int y) => new(2 + 768 * x, 2 + 512 * y, 764, 508);
            static Rect Day(int x, int y) => new(3 + 512 * x, 3 + 512 * y, 506, 506);
            // The station occupies the lower square. The upper left uses only
            // the clouds from the coastal plate, clear of the palms and horizon.
            var station = Cut(Coast, new(2,2,401,298), .42f, .76f,
                new(548,605),new(1200,563),new(1154,909),new(514,909))
                .Place(-21,551,362,362, square: true);
            Sunset =
            [
                Cut(Vignettes, Accent(0,1), .58f, .4f, new(-10,470),new(896,445),new(873,915),new(-10,915))
                    .Place(-10,318,980,678),
                // The rest of the dusk panorama starts beyond the choice divider, including hover.
                Cut(Coast, new(666,311,416,402), .26f, .61f, new(897,-10),new(1370,-10),new(1290,916),new(852,916)),
                Cut(DuskSky, new(316,5,940,495), .78f, .4f, new(-10,-10),new(499,-10),new(445,525),new(-10,569))
                    .Place(-10,-10,327,441),
                Cut(Motel, new(2,64,1532,958), .52f, .58f, new(600,-10),new(1164,-10),new(1129,319),new(558,401))
                    .Place(420,-62,502,554),
                Cut(Coast, new(449,2,184,477), .46f, .27f, new(481,-10),new(699,-10),new(623,631),new(408,658))
                    .Place(207,-10,336,474),
                Cut(Shores, new(2,2,557,1398), .55f, .46f, new(1230,-12),new(1612,-12),new(1612,912),new(1138,912)),
                Cut(Coast, new(390,1048,386,134), .4f, .5f, new(968,-12),new(1339,-12),new(1296,223),new(923,267)),
                Cut(DuskSky, new(947,323,586,467), .65f, .56f, new(900,645),new(1239,579),new(1212,917),new(856,917)),
                // Keep the hotel and the marina above the station throughout the wipe.
                station,
                Cut(Vignettes, Accent(0,0), .62f, .3f, new(323,445),new(672,474),new(578,856),new(272,920))
                    .Place(-67,314,409,321),
                Cut(Vignettes, Accent(1,0), .48f, .84f, new(646,353),new(1042,289),new(1012,606),new(584,630))
                    .Place(211,322,388,299)
            ];
            // No sunset strip from the old mixed sheet appears on the bay side.
            Bay =
            [
                Cut(Shores, new(563,2,557,1398), .52f, .46f, new(-12,-12),new(457,-12),new(386,914),new(-12,914)),
                Cut(Bayside, Day(2,1), .5f, .56f, new(343,466),new(799,440),new(758,914),new(290,914)),
                Cut(Coast, new(601,1209,482,233), .185f, .43f, new(1192,483),new(1610,469),new(1610,915),new(1127,915)),
                Cut(Promenade, new(2,2,Promenade.Size.Width-4,Promenade.Size.Height-4), .6f, .9f,
                    new(769,515),new(1221,501),new(1190,916),new(711,916)),
                Cut(Coast, new(3,726,375,309), .65f, .67f, new(334,-11),new(807,-11),new(766,379),new(291,426)),
                Cut(Coast, new(401,727,404,279), .54f, .28f, new(769,-11),new(1431,-11),new(1369,394),new(718,437)),
                Cut(Bayside, new(515,210,506,299), .5f, .2f, new(801,379),new(1413,315),new(1368,552),new(764,613)),
                Cut(Coast, new(867,726,216,435), .99f, .32f, new(1324,-11),new(1611,-11),new(1611,534),new(1255,577)),
                Cut(Bayside, Day(0,0), .55f, .49f, new(330,395),new(673,356),new(639,643),new(302,686)),
                Cut(Bayside, Day(2,0), .49f, .41f, new(665,-12),new(955,-12),new(903,363),new(615,398)),
                Cut(Bayside, Day(1,1), .51f, .21f, new(620,349),new(841,369),new(794,648),new(581,634)),
                Cut(Vignettes, Accent(1,1), .5f, .09f, new(-11,-11),new(426,-11),new(396,255),new(-11,311))
            ];
            TitleShade = Brush((0, Shadow(168)), (.32f, Shadow(143)), (.7f, Shadow(38)), (1, Shadow(0)));
            LaunchShade = Brush((0, Shadow(0)), (.42f, Shadow(132)), (.73f, Shadow(192)), (1, Shadow(230)));
            Wipe = Brush((0, Ink()), (1, Ink(0)));
            DuskTint = Brush((0, Color.FromArgb(189,255,146,111)), (.45f, Color.FromArgb(160,255,177,105)),
                (1, Color.FromArgb(163,255,89,123)));
            BayTint = Brush((0, Color.FromArgb(150,145,207,198)), (.44f, Color.FromArgb(112,172,216,206)),
                (1, Color.FromArgb(135,115,133,178)));
            DuskTint.EndPoint = BayTint.EndPoint = new(0, 302);
            ChoiceFade = Brush((0, Shadow(0)), (.42f, Shadow(12)), (.74f, Shadow(139)), (1, Shadow(246)));
            DockFade = Brush((0, Shadow(0)), (.48f, Shadow(98)), (1, Shadow(246)));
            AccountFade = Brush((0, Shadow(0)), (.48f, Shadow(151)), (1, Shadow(228)));
            ListFade = Brush((0, Shadow(0)), (.25f, Shadow(65)), (.55f, Shadow(220)), (1, Shadow(246)));
        }

        public void Dispose()
        {
            foreach (var resource in _resources) theme.Cleanup("multiplayer.artwork.release", resource.Dispose);
            _resources.Clear();
        }
    }

    private void Draw(CanvasControl canvas, CanvasDrawEventArgs args)
    {
        float w = (float)canvas.ActualWidth, h = (float)canvas.ActualHeight;
        if (w <= 0 || h <= 0 || _art is not { } art || _closed) return;
        var ds = args.DrawingSession;
        var f = _frame;
        float title = Math.Min(_titleHeight, h * .35f);
        float body = h - title;
        float u = PosterFrame.Unit(w, body);
        float line = w * f.Split;
        var layout = Matrix3x2.CreateScale(w / 1600f, h / 900f);
        // Only the visible interval changes. Frame progress never enters the panel layout.
        Reveal(ds, art, art.Sunset, layout, 0, line, h, (byte)(72 * f.Right + 40 * f.Explore));
        Reveal(ds, art, art.Bay, layout, line, w, h, (byte)(72 * f.Left + 25 * f.Official));

        // The custom artwork is part of the dusk side only. The original
        // typography, readability gradients and the divider stay above it.
        float alpha = _backgroundOpacity * PosterFrame.Ramp(.65f, 1, f.Official);
        if (alpha > 0 && _officialBackground is { } background)
        {
            var size = background.Size;
            double scale = Math.Max(w / size.Width, h / size.Height);
            double sw = w / scale, sh = h / scale;
            var crop = new Rect((size.Width - sw) / 2, (size.Height - sh) / 2, sw, sh);
            using var clip = ds.CreateLayer(alpha, new Rect(0, 0, line, h));
            ds.DrawImage(background, new Rect(0, 0, w, h), crop, 1, CanvasImageInterpolation.HighQualityCubic);
        }

        Gradient(ds, art.LaunchShade, w, h, new(0, h * .52f), new(-h * .072f, h * .85f), f.Official);

        Gradient(ds, art.ChoiceFade, w, h, new(0, h * .73f), new(0, h), 1 - f.Official - f.Explore);
        Gradient(ds, art.DockFade, w, h, new(0, h * .8f), new(0, h), f.Official);
        Gradient(ds, art.AccountFade, w, h, new(.76f * w, .74f * h), new(.8f * w, .972f * h), f.Official);
        Gradient(ds, art.ListFade, w, h, new(w * (w < 840 ? .23f : .32f), 0),
            new(w * (w < 840 ? .45f : .55f), 0), f.Explore);

        if (f.DividerOpacity > 0)
        {
            float thickness = Math.Max(2, 3 * u);
            ds.FillRectangle(line - thickness / 2, title * .88f, thickness, h - title * .88f,
                Color.FromArgb((byte)(255 * f.DividerOpacity), 255, 243, 222));
        }
        if (title > 0)
            Gradient(ds, art.TitleShade, w, h, new(0, 0), new(0, title * 1.94f), 1);
        float mark = f.Mark * w, letter = u * f.LetterScale;
        float y = title + body * .49f - body * .055f * PosterFrame.Ramp(1.93f, 2.4f, w / h);
        Letter(ds, art, false, mark, y, letter, line, f.Left);
        Letter(ds, art, true, mark, y, letter, line, f.Right);
        // Loading textures is not enough: keep the current page until Win2D
        // has submitted a full-size poster, including its title and letters.
        _firstPaint.TrySetResult();
    }

    private static void Reveal(CanvasDrawingSession ds, Artwork art, Panel[] panels, Matrix3x2 layout,
        float left, float right, float height, byte dim)
    {
        if (right <= left) return;
        var visible = new Rect(left, 0, right - left, height);
        using var clip = ds.CreateLayer(1, visible);
        foreach (var cell in panels)
        {
            var transform = cell.Placement * (cell.Square ? Matrix3x2.CreateScale(layout.M22) : layout);
            if ((cell.Bounds.Right + 5) * transform.M11 + transform.M31 < left ||
                (cell.Bounds.Left - 5) * transform.M11 + transform.M31 > right) continue;
            Paint(ds, art, cell, transform);
        }
        if (dim > 0) ds.FillRectangle(visible, Ink(dim));
    }

    private static void Paint(CanvasDrawingSession ds, Artwork art, Panel panel, Matrix3x2 transform)
    {
        var bounds = panel.Bounds;
        var target = new Rect(bounds.X * transform.M11 + transform.M31, bounds.Y * transform.M22 + transform.M32,
            bounds.Width * transform.M11, bounds.Height * transform.M22);
        var source = panel.Source;
        double zoom = Math.Max(target.Width / source.Width, target.Height / source.Height);
        double sw = target.Width / zoom, sh = target.Height / zoom;
        var crop = new Rect(source.X + (source.Width - sw) * panel.FocusX,
            source.Y + (source.Height - sh) * panel.FocusY, sw, sh);
        using (ds.CreateLayer(1, panel.Mask, transform))
        {
            ds.DrawImage(panel.Sheet, target, crop, 1, CanvasImageInterpolation.HighQualityCubic);
            if (panel.Sheet == art.Bayside) ds.FillRectangle(target, Color.FromArgb(37, 77, 135, 167));
        }
        ds.Transform = transform;
        ds.DrawGeometry(panel.Mask, Ink(), 9);
        ds.Transform = Matrix3x2.Identity;
    }

    private static void Letter(CanvasDrawingSession ds, Artwork art, bool isI, float mark,
        float y, float scale, float divider, float lift)
    {
        float x = mark + (isI ? PosterFrame.IOrigin : PosterFrame.VOrigin) * scale;
        var source = isI ? new Rect(864, 338, 222, 316) : new Rect(540, 338, 316, 315);
        ds.Transform = Matrix3x2.CreateScale(scale) *
            Matrix3x2.CreateTranslation(x, y - (154 + 9 * lift) * scale);
        var shape = isI ? art.IFace : art.VFace;
        ds.DrawGeometry(shape, Ink(), 2 * PosterFrame.Stroke);
        ds.DrawGeometry(shape, Color.FromArgb(255, 255, 240, 210), 6);
        using (ds.CreateLayer(1, shape))
        {
            ds.DrawImage(art.Letters, new Rect(0, 0, source.Width, source.Height), source, 1,
                CanvasImageInterpolation.HighQualityCubic);
            if (lift > 0) ds.FillRectangle(0, 0, 316, 316, Color.FromArgb((byte)(18 * lift), 255, 235, 190));
        }

        // Track the actual divider in the moving letter's own coordinate system.
        // Only the ink inside its border changes, including when reversing mid-wipe.
        float cut = (divider - x) / scale;
        if (isI ? cut > 0 : cut < source.Width)
        {
            float feather = isI ? 16 : -16;
            art.Wipe.StartPoint = new(cut - feather, 0);
            art.Wipe.EndPoint = new(cut + feather, 0);
            using var fill = ds.CreateLayer(art.Wipe, shape);
            var image = isI ? new Rect(49, 525, 228, 342) : new Rect(551, 725, 281, 281);
            var face = isI ? new Rect(10, 4, 198, 297) : new Rect(0, 0, 312, 312);
            ds.DrawImage(isI ? art.Shores : art.Coast, face, image, 1, CanvasImageInterpolation.HighQualityCubic);
            ds.FillRectangle(0, 0, 316, 316, isI ? art.DuskTint : art.BayTint);
        }
        ds.Transform = Matrix3x2.Identity;
    }

    private static void Gradient(CanvasDrawingSession ds, CanvasLinearGradientBrush brush,
        float width, float height, Vector2 start, Vector2 end, float alpha)
    {
        if (alpha <= 0) return;
        brush.StartPoint = start;
        brush.EndPoint = end;
        brush.Opacity = Math.Min(1, alpha);
        ds.FillRectangle(0, 0, width, height, brush);
    }

    public void Dispose()
    {
        if (_closed) return;
        _closed = true;
        _firstPaint.TrySetResult();
        ++_generation;
        DropOfficialBackground();
        _theme.Cleanup("multiplayer.poster.draw", () => Surface.Draw -= Draw);
        _theme.Cleanup("multiplayer.poster.resources", () => Surface.CreateResources -= Create);
        _theme.Cleanup("multiplayer.poster.detach", Surface.RemoveFromVisualTree);
        _art?.Dispose();
        _art = null;
    }
}
