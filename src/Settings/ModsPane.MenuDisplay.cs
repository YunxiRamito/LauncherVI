using System.IO;
using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics.Imaging;

namespace LauncherVI;

public sealed partial class ModsPane
{
    // A resolved menu belongs to one installation. Never reuse a source across menus
    // or cache the brush, shape or dimensions chosen by an individual field.
    private readonly ConditionalWeakTable<ModMenu, Dictionary<string, Task<WriteableBitmap?>>> _menuImages = new();
    private readonly SemaphoreSlim _menuImageSlots = new(2, 2);

    private FrameworkElement CreateMenuDisplay(ModMenu menu, ModMenu.Field field, string label)
    {
        var text = new TextBlock
        {
            Text = label, TextWrapping = TextWrapping.Wrap,
            TextAlignment = field.Align switch
            {
                "center" => TextAlignment.Center,
                "end" => TextAlignment.End,
                _ => TextAlignment.Start,
            },
            Foreground = field.Style == "muted" ? _mutedBrush : _textBrush,
            FontSize = field.Style switch { "title" => 17, "muted" => 12, _ => 14 },
        };
        if (field.Style == "title") text.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
        if (field.Type != "image" || string.IsNullOrEmpty(field.Source)) return text;

        // A Viewbox fits the square into its actual grid cell, even when the column
        // becomes narrower than the requested size. The image shape is author-defined.
        double side = Math.Clamp(field.Size, 24, 256);
        double radius = field.Shape switch { "circle" => side / 2, "square" => 0, _ => Math.Min(12, side / 8) };
        var picture = new Microsoft.UI.Xaml.Shapes.Rectangle
        {
            Width = side, Height = side, RadiusX = radius, RadiusY = radius,
        };
        var view = new Viewbox
        {
            Child = picture, Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = field.Align switch
            {
                "center" => HorizontalAlignment.Center,
                "end" => HorizontalAlignment.Right,
                _ => HorizontalAlignment.Left,
            },
        };
        AutomationProperties.SetName(picture, label);
        text.Visibility = Visibility.Collapsed;
        var host = new Grid { Children = { view, text } };
        bool loading = false;
        string source = field.Source;
        host.Loaded += async (_, _) =>
        {
            if (loading || picture.Fill is not null || text.Visibility == Visibility.Visible) return;
            loading = true;
            try
            {
                var cache = _menuImages.GetValue(menu, static _ => new(StringComparer.Ordinal));
                if (!cache.TryGetValue(source, out var task))
                    cache[source] = task = ReadMenuBitmapAsync(menu, field);
                var bitmap = await task;
                if (!host.IsLoaded) return;
                if (bitmap is null)
                {
                    Fallback();
                    return;
                }
                picture.Fill = new ImageBrush
                {
                    ImageSource = bitmap, Stretch = Stretch.UniformToFill,
                    AlignmentX = AlignmentX.Center, AlignmentY = AlignmentY.Center,
                };
                if (new Windows.UI.ViewManagement.UISettings().AnimationsEnabled)
                {
                    var fade = new DoubleAnimation
                    {
                        From = 0, To = 1, Duration = TimeSpan.FromMilliseconds(160),
                        EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                        FillBehavior = FillBehavior.Stop,
                    };
                    Storyboard.SetTarget(fade, picture);
                    Storyboard.SetTargetProperty(fade, nameof(Opacity));
                    new Storyboard { Children = { fade } }.Begin();
                }
            }
            catch (Exception)
            {
                if (host.IsLoaded && picture.Fill is null) Fallback();
            }
            finally { loading = false; }
        };
        return host;

        void Fallback()
        {
            view.Visibility = Visibility.Collapsed;
            text.Visibility = Visibility.Visible;
        }
    }

    private async Task<WriteableBitmap?> ReadMenuBitmapAsync(ModMenu menu, ModMenu.Field field)
    {
        await _menuImageSlots.WaitAsync();
        try
        {
            using var bitmap = await Task.Run(async () =>
            {
                byte[]? bytes = menu.ReadImage(field);
                if (bytes is not { Length: > 0 and <= 2 * 1024 * 1024 }) return null;

                // Pin the codec to the actual signature. Windows may expose only the
                // first APNG frame, so the PNG signature check also rejects acTL.
                Guid codec;
                if (WorkshopPreview.MatchesType(".png", bytes)) codec = BitmapDecoder.PngDecoderId;
                else if (WorkshopPreview.MatchesType(".jpg", bytes)) codec = BitmapDecoder.JpegDecoderId;
                else return null;
                using var memory = new MemoryStream(bytes, writable: false);
                using var stream = memory.AsRandomAccessStream();
                var decoder = await BitmapDecoder.CreateAsync(codec, stream);
                if (decoder.DecoderInformation.CodecId != codec || decoder.FrameCount != 1 ||
                    decoder.PixelWidth is 0 or > 2048 || decoder.PixelHeight is 0 or > 2048)
                    return null;

                // Bound each cached image to 512 px on its longer side for high-DPI displays.
                double scale = Math.Min(1, 512d / Math.Max(decoder.PixelWidth, decoder.PixelHeight));
                var transform = new BitmapTransform
                {
                    ScaledWidth = Math.Max(1u, (uint)Math.Round(decoder.PixelWidth * scale)),
                    ScaledHeight = Math.Max(1u, (uint)Math.Round(decoder.PixelHeight * scale)),
                    InterpolationMode = BitmapInterpolationMode.Fant,
                };
                return await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
                    transform, ExifOrientationMode.RespectExifOrientation, ColorManagementMode.ColorManageToSRgb);
            });
            if (bitmap is null) return null;
            var image = new WriteableBitmap(bitmap.PixelWidth, bitmap.PixelHeight);
            bitmap.CopyToBuffer(image.PixelBuffer);
            image.Invalidate();
            return image;
        }
        catch (Exception)
        {
            // Optional art must never prevent the rest of the settings from opening.
            return null;
        }
        finally { _menuImageSlots.Release(); }
    }
}
