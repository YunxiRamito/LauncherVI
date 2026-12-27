using System.IO;
using System.Numerics;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Effects;
using Windows.Graphics.DirectX;
using Windows.Graphics.Imaging;
using Windows.UI;

namespace LauncherVI;

// Work exclusively with the selected theme's verified wallpaper. Never capture a
// window, XAML text, account details or an arbitrary compositor backdrop.
internal static class SkinLiquidOptics
{
    internal readonly record struct Lens(int Width, int Height, float Radius, float Scale,
        float Left, float Top, float HostWidth, float HostHeight);

    internal static async Task<CanvasBitmap?> DecodeAsync(string root, string path)
    {
        using var file = LauncherSkinValidation.OpenResource(root, path);
        using var stream = file.AsRandomAccessStream();
        var decoder = await BitmapDecoder.CreateAsync(stream);
        uint width = decoder.PixelWidth, height = decoder.PixelHeight;
        if (decoder.FrameCount != 1 || width is 0 or > 8192 || height is 0 or > 8192 ||
            (long)width * height > 32L * 1024 * 1024) return null;
        var device = CanvasDevice.GetSharedDevice();
        if (device.ForceSoftwareRenderer) return null;
        // Cap the shared GPU surface at about 16 MiB even for a 4K wallpaper.
        double scale = Math.Min(1, 2048d / Math.Max(width, height));
        var transform = new BitmapTransform
        {
            ScaledWidth = Math.Max(1u, (uint)Math.Round(width * scale)),
            ScaledHeight = Math.Max(1u, (uint)Math.Round(height * scale))
        };
        var pixels = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
            transform, ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.ColorManageToSRgb);
        return CanvasBitmap.CreateFromBytes(device, pixels.DetachPixelData(),
            (int)transform.ScaledWidth, (int)transform.ScaledHeight, DirectXPixelFormat.B8G8R8A8UIntNormalized);
    }

    internal sealed record Surface(byte[] Bgra, byte[] Rim);

    internal static Surface Render(CanvasBitmap photo, Lens lens, double? imageAspect)
    {
        var (width, height, _, scale, left, top, hostWidth, hostHeight) = lens;
        var size = photo.SizeInPixels;
        float aspect = (float)(imageAspect ?? size.Width / (double)size.Height);
        float w = Math.Max(hostWidth, hostHeight * aspect), h = w / aspect;
        // Match the host's centered UniformToFill crop before magnifying the centre
        // very slightly. Win2D evaluates the effect graph only over the target.
        var transform = Matrix3x2.CreateScale(w / size.Width, h / size.Height)
            * Matrix3x2.CreateTranslation((hostWidth - w) / 2 - left, (hostHeight - h) / 2 - top)
            * Matrix3x2.CreateScale(scale)
            * Matrix3x2.CreateScale(1.025f, new Vector2(width / 2f, height / 2f));
        float lip = Math.Min(9 * scale, Math.Min(width, height) * .19f);
        byte[] map = BuildMap(lens, lip);
        using var displacement = CanvasBitmap.CreateFromBytes(photo.Device, map, width, height,
            DirectXPixelFormat.B8G8R8A8UIntNormalized);
        using var crop = new Transform2DEffect { Source = photo, TransformMatrix = transform };
        using var blur = new GaussianBlurEffect
        {
            Source = crop, BlurAmount = 2.25f * scale, BorderMode = EffectBorderMode.Hard
        };
        using var color = new SaturationEffect { Source = blur, Saturation = 1.16f };
        using var bend = new DisplacementMapEffect
        {
            Source = color, Displacement = displacement, Amount = 3.2f * lip,
            XChannelSelect = EffectChannelSelect.Red, YChannelSelect = EffectChannelSelect.Green
        };
        using var surface = new CanvasRenderTarget(photo.Device, width, height, 96);
        using (var draw = surface.CreateDrawingSession())
        {
            draw.Clear(default(Color));
            draw.DrawImage(bend);
        }
        byte[] samples = surface.GetPixelBytes();
        // Preserve the blue channel of the displacement texture as signed rim light.
        // The bitmap's actual alpha is retained for transparent artwork.
        byte[] rim = new byte[width * height];
        for (int i = 0; i < rim.Length; ++i) rim[i] = map[4 * i];
        return new Surface(samples, rim);
    }

    // Signed distance to a rounded rectangle. Only the short curved lip bends
    // the image. A fixed upper-left light produces an asymmetric glint and a
    // softer return at the opposite edge instead of a white outline.
    private static byte[] BuildMap(Lens lens, float lip)
    {
        float halfW = lens.Width * .5f, halfH = lens.Height * .5f;
        float r = Math.Clamp(lens.Radius, 0, Math.Min(halfW, halfH));
        byte[] map = new byte[lens.Width * lens.Height * 4];
        for (int y = 0, i = 0; y < lens.Height; ++y)
        for (int x = 0; x < lens.Width; ++x, i += 4)
        {
            float dx = x + .5f - halfW, dy = y + .5f - halfH;
            float a = MathF.Abs(dx) - halfW + r, b = MathF.Abs(dy) - halfH + r;
            float u = Math.Max(0, a), v = Math.Max(0, b);
            float distance = MathF.Sqrt(u * u + v * v);
            float depth = r - distance - Math.Min(0, Math.Max(a, b));
            map[i] = map[i + 1] = map[i + 2] = 128;
            map[i + 3] = 255;
            if (depth >= lip) continue;

            float nx = MathF.CopySign(distance > 0 ? u / distance : a >= b ? 1 : 0, dx);
            float ny = MathF.CopySign(distance > 0 ? v / distance : a >= b ? 0 : 1, dy);
            float t = 1 - Math.Max(0, depth / lip);
            float bend = 124 * t * t;
            map[i + 2] = (byte)(128 - nx * bend);
            map[i + 1] = (byte)(128 - ny * bend);

            float light = -.52f * nx - .85f * ny;
            float rim = MathF.Pow(t, 5);
            float shine = Math.Max(light, -light * .52f);
            float highlight = (90 * shine + 12) * rim - (17 - 12 * light) * 4 * t * (1 - t);
            map[i] = (byte)(128 + highlight);
        }
        return map;
    }

    internal static byte[] Tint(Surface surface, Color tint, double opacity)
    {
        var samples = surface.Bgra;
        byte[] pixels = new byte[samples.Length];
        int a = Math.Clamp((int)Math.Round(opacity * 255), 0, 255);
        for (int i = 0; i < surface.Rim.Length; ++i)
        {
            int p = 4 * i, glow = surface.Rim[i] - 128;
            int alpha = a + (samples[p + 3] * (255 - a) + 127) / 255;
            pixels[p] = Channel(samples[p], tint.B, a, alpha, glow);
            pixels[p + 1] = Channel(samples[p + 1], tint.G, a, alpha, glow);
            pixels[p + 2] = Channel(samples[p + 2], tint.R, a, alpha, glow);
            pixels[p + 3] = (byte)alpha;
        }
        return pixels;

        static byte Channel(int sample, int tint, int a, int alpha, int shine)
        {
            int c = (sample * (255 - a) + tint * a + 127) / 255;
            return (byte)Math.Clamp(c + (shine > 0 ? alpha - c : c) * shine / 128, 0, alpha);
        }
    }
}
