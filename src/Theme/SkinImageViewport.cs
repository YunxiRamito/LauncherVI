using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Foundation;

namespace LauncherVI;

internal sealed record SkinArtworkPreview(BitmapImage Image, double? AspectRatio = null);

/// <summary>Cover a viewport using the author's display aspect, without modifying the stored pixels.
/// A square texture can, for example, represent a 16:9 frame. Screenshots already have display dimensions.</summary>
internal sealed class SkinImageViewport : Panel
{
    private readonly Image _image;
    private readonly RectangleGeometry _clip = new();
    private double? _ratio;

    internal SkinImageViewport(Image image)
    {
        IsHitTestVisible = false;
        Clip = _clip;
        _image = image;
        Children.Add(image);
    }

    internal void SetAspectRatio(double? ratio)
    {
        if (_ratio == ratio) return;
        _ratio = ratio;
        _image.Stretch = ratio is null ? Stretch.UniformToFill : Stretch.Fill;
        InvalidateArrange();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        _image.Measure(availableSize);
        // Never ask the host window to grow to the natural dimensions of a background.
        return default;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var viewport = new Rect(0, 0, finalSize.Width, finalSize.Height);
        _clip.Rect = viewport;
        if (_ratio is double ratio && finalSize.Width > 0 && finalSize.Height > 0)
        {
            var width = Math.Max(finalSize.Width, finalSize.Height * ratio);
            var height = Math.Max(finalSize.Height, finalSize.Width / ratio);
            viewport = new Rect((finalSize.Width - width) / 2, (finalSize.Height - height) / 2, width, height);
        }
        _image.Arrange(viewport);
        return finalSize;
    }
}
