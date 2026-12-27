using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Foundation;
using Windows.UI;
using static LauncherVI.LauncherPalette;
using static LauncherVI.RepositoryColors;

namespace LauncherVI;

// Share brushes within a window, never across WinUI dispatchers.
internal sealed class SunsetTheme(bool dark)
{
    internal bool IsDark { get; } = dark;
    internal SolidColorBrush? RailInk { get; } = dark ? null : new SolidColorBrush(Rgb(0x05172C));
    internal LinearGradientBrush Wordmark { get; } = Title(dark);
    internal LinearGradientBrush Heading { get; } = Title(dark, secondary: true);

    // Only load the illustrations for surfaces that have actually been opened.
    // The original opaque base remains visible while WinUI decodes the image.
    private ImageBrush? _chart, _shipyard, _beacon, _lantern;
    private LinearGradientBrush? _dockWash, _chartShade;
    internal SolidColorBrush CompassInk { get; } = new(Key(dark));
    internal ImageBrush Chart => _chart ??= Illustration("Chart");
    internal LinearGradientBrush ChartShade => _chartShade ??= new LinearGradientBrush
    {
        StartPoint = new Point(0, 0), EndPoint = new Point(0, 1),
        GradientStops =
        {
            new GradientStop { Offset = 0, Color = Upper(IsDark) },
            new GradientStop { Offset = .48, Color = WithAlpha(Rgb(IsDark ? 0x332142u : 0xDCE7FCu), 215) },
            new GradientStop { Offset = 1, Color = WithAlpha(Rgb(IsDark ? 0x332142u : 0xDCE7FCu), 0) }
        }
    };
    internal ImageBrush Shipyard => _shipyard ??= Illustration("Shipyard", AlignmentY.Top);
    internal ImageBrush Beacon => _beacon ??= Illustration("Beacon");
    internal ImageBrush Lantern => _lantern ??= Illustration("Lantern", AlignmentY.Bottom);
    internal LinearGradientBrush DockWash => _dockWash ??= new LinearGradientBrush
    {
        StartPoint = new Point(0, 0), EndPoint = new Point(0, 1),
        GradientStops =
        {
            new GradientStop { Offset = .08, Color = Upper(IsDark) },
            new GradientStop { Offset = .23, Color = Rgb(IsDark ? 0x502443u : 0xF6C9CFu) },
            new GradientStop { Offset = .36, Color = Rgb(IsDark ? 0x35203Fu : 0xFFDDC9u) },
            new GradientStop { Offset = 1, Color = Rgb(IsDark ? 0x1B1935u : 0xBFDDF5u) }
        }
    };

    private ImageBrush Illustration(string name, AlignmentY? anchor = null)
    {
        string variant = IsDark ? "Dusk" : "Dawn";
        return new ImageBrush
        {
            ImageSource = new BitmapImage(new Uri($"ms-appx:///Resources/Horizon/{name}{variant}.png")),
            Stretch = anchor.HasValue ? Stretch.Uniform : Stretch.Fill,
            AlignmentX = anchor == AlignmentY.Bottom ? AlignmentX.Right : AlignmentX.Center,
            AlignmentY = anchor ?? AlignmentY.Center
        };
    }

    internal static Color Key(bool dark) => Rgb(dark ? 0xFFDA98u : 0x073C61u);
    internal static Color Ground(bool dark) => Rgb(dark ? 0x201B36u : 0xE5EAF7u);
    internal static Color Surface(bool dark) => Rgb(dark ? 0x29213Du : 0xF3F7FEu);
    internal static Color Upper(bool dark) => Rgb(dark ? 0x241F49u : 0xBBDCF7u);
    internal static Color Lower(bool dark) => Rgb(dark ? 0x38213Eu : 0xFFDCC2u);

    private static LinearGradientBrush Title(bool dark, bool secondary = false)
    {
        var start = Rgb(dark ? 0xFFDCA7u : 0x123767u);
        var middle = Rgb(dark ? 0xF6A16Fu : 0x074D77u);
        var end = Rgb(dark ? 0xF083BDu : 0x105480u);
        var brush = new LinearGradientBrush
        {
            StartPoint = new Point(.488, .13), EndPoint = new Point(.512, .88)
        };
        void Add(double offset, Color color)
        {
            if (secondary)
            {
                var ink = Rgb(dark ? 0xFFF3E8u : 0x102F48u);
                color = ReadableAccent(Mix(color, ink, .22), Upper(dark), ink);
            }
            brush.GradientStops.Add(new GradientStop { Offset = offset, Color = color });
        }
        Add(0, start);
        Add(.49, middle);
        Add(1, end);
        return brush;
    }
}
