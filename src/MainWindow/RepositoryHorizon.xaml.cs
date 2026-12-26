using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Coast = LauncherVI.RepositoryColors.Coast;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.UI;

namespace LauncherVI;

/// <summary>Two reusable layers. Only opacity and transform values animate.</summary>
public sealed partial class RepositoryHorizon : UserControl
{
    public RepositoryHorizon()
    {
        InitializeComponent();
        SizeChanged += (_, _) => CorrectDiscAspect();
    }

    private double _size = 1;
    private double _elevation;
    private void CorrectDiscAspect()
    {
        // The skyline fills any window. Keep the sun or moon circular.
        if (ActualWidth <= 0 || ActualHeight <= 0) return;
        double ratio = ActualHeight / ActualWidth * (1440d / 840);
        DiscAspect.ScaleY = _size / Math.Max(1, ratio);
        DiscAspect.ScaleX = DiscAspect.ScaleY * ratio;
    }

    private void SelectScene(Coast scene)
    {
        static Visibility Show(bool show) => show ? Visibility.Visible : Visibility.Collapsed;
        bool city = scene is Coast.Causeway or Coast.Harbor or Coast.Boulevard;
        Skyline.Visibility = Show(city);
        Hills.Visibility = Show(!city);
        Stars.Visibility = Summit.Visibility = Show(scene == Coast.Night);
        Birds.Visibility = Show(scene != Coast.Night);
        Clouds.Opacity = scene == Coast.Night ? .32 : 1;
        Causeway.Visibility = Palms.Visibility = Show(scene == Coast.Causeway);
        Beacon.Visibility = Flotilla.Visibility = Show(scene == Coast.Keys);
        Boulevard.Visibility = Show(scene == Coast.Boulevard);
        Forest.Visibility = Tram.Visibility = Show(scene == Coast.Ridge);
        Marina.Visibility = Show(scene == Coast.Harbor);
        Summits.Visibility = Show(scene != Coast.Keys);
    }

    private bool _compact;
    private bool _browsing;

    internal void SetCompact(bool compact, bool browsing = false)
    {
        if (_compact == compact && _browsing == browsing) return;
        _compact = compact;
        _browsing = browsing;
        SetShade();
    }

    private void SetShade()
    {
        if (InkShade.Fill is not LinearGradientBrush ink || DockShade.Fill is not LinearGradientBrush dock) return;
        ink.GradientStops[1].Offset = _browsing ? .43 : .20;
        ink.GradientStops[2].Offset = _browsing ? .57 : .40;
        ink.GradientStops[3].Offset = _browsing ? .78 : .63;
        dock.GradientStops[2].Offset = _compact ? .38 : .51;
        dock.GradientStops[3].Offset = _compact ? .60 : .74;
    }

    internal void Animate(Action<Microsoft.UI.Xaml.DependencyObject, string, double, double, int> change, int direction)
    {
        change(SunDrift, "Y", _elevation + 26, _elevation, 620);
        change(AirDrift, "X", -20 * direction, 0, 570);
        change(CityDrift, "X", 31 * direction, 0, 490);
        change(BridgeDrift, "X", 52 * direction, 0, 540);
        change(PalmDrift, "X", 87 * direction, 0, 595);
        change(Glints, "Opacity", .04, .73, 550);
    }

    internal void PaintCity(AppearanceTheme theme)
    {
        // One scene for the launcher, its welcome page and its picker. Repository
        // selection and changes to the Windows theme do not select another city.
        const string repository = "";
        var (sky, light, glow) = RepositoryColors.For(repository);
        var a = RepositoryColors.Rgb(sky);
        var b = RepositoryColors.Rgb(light);
        var c = RepositoryColors.Rgb(glow);
        bool dark = theme != AppearanceTheme.Light;
        var ink = RepositoryColors.Rgb(dark ? 0x16121Au : 0xF8F5F8u);
        var white = Microsoft.UI.Colors.White;
        static Color Mix(Color l, Color r, double amount) => LauncherPalette.Mix(l, r, amount);
        static Color Fade(Color value, byte opacity) => LauncherPalette.WithAlpha(value, opacity);
        static SolidColorBrush Solid(Brush? old, Color value)
        {
            if (old is not SolidColorBrush brush) return new SolidColorBrush(value);
            brush.Color = value;
            return brush;
        }

        var style = RepositoryColors.Style(repository);
        var scene = style?.Scene ?? Coast.Causeway;
        SelectScene(scene);
        _size = style?.DiscSize ?? 1;
        _elevation = style?.Elevation ?? 0;
        SunDrift.Y = _elevation;
        CorrectDiscAspect();
        bool night = scene == Coast.Night;
        var deep = Mix(Color.FromArgb(255, 12, 14, 30), a, .32);
        var dusk = Mix(a, b, dark ? .55 : .72);
        var low = Mix(b, c, .76);
        var sun = Mix(c, white, night ? .92 : .84);
        if (night)
        {
            dusk = Mix(dusk, deep, .51);
            low = Mix(a, c, .53);
        }
        var shadow = Mix(ink, a, dark ? .11 : .07);
        Field.Background = Ramp(Field.Background, .45, 0, .52, .68, (0, Mix(a, ink, dark ? .55 : .74)),
            (.38, Mix(dusk, dark ? a : white, dark ? .34 : .43)), (.74, Mix(low, b, .34)), (1, Mix(c, white, .51)));
        int offset = style?.Sun ?? 0;
        SunDrift.X = SeaDrift.X = offset;
        if (Halo.Fill is not RadialGradientBrush halo)
        {
            halo = new RadialGradientBrush();
            foreach (double t in new[] { 0d, .36, .72, 1 })
                halo.GradientStops.Add(new GradientStop { Offset = t });
            Halo.Fill = halo;
        }
        halo.GradientStops[0].Color = sun;
        halo.GradientStops[1].Color = Fade(c, night ? (byte)98 : (byte)208);
        halo.GradientStops[2].Color = Fade(low, 76);
        halo.GradientStops[3].Color = Fade(b, 0);
        Disc.Fill = Ramp(Disc.Fill, 0, 0, 0, 1, (0, sun), (.65, Mix(c, white, night ? .78 : .52)), (1, night ? Mix(c, white, .44) : c));
        Clouds.Fill = Solid(Clouds.Fill, Fade(sun, 82));
        Birds.Fill = Solid(Birds.Fill, Fade(deep, 188));
        var silhouette = Mix(deep, a, .17);
        var nightInk = Mix(deep, a, dark ? .1 : .48);
        if (Skyline.Visibility == Visibility.Visible)
        {
            Far.Fill = Solid(Far.Fill, Mix(dusk, low, .42));
            City.Fill = Ramp(City.Fill, .5, 0, .5, 1, (0, Mix(deep, a, .64)), (1, Mix(deep, dusk, .63)));
            Faces.Fill = Solid(Faces.Fill, Fade(low, 92));
            Ribs.Fill = Solid(Ribs.Fill, Fade(deep, 110));
            WindowsLit.Fill = Solid(WindowsLit.Fill, Fade(sun, 186));
            Island.Fill = Solid(Island.Fill, Mix(deep, dusk, .32));
            ShoreLights.Fill = Solid(ShoreLights.Fill, sun);
        }
        else
        {
            Summits.Fill = Solid(Summits.Fill, Mix(dusk, low, .51));
            Slopes.Fill = Ramp(Slopes.Fill, 0, 0, 0, 1, (0, Mix(dusk, a, .32)), (1, Mix(dusk, low, .38)));
            Foothills.Fill = Solid(Foothills.Fill, Mix(deep, dusk, .68));
            Headlands.Fill = Village.Fill = Solid(Headlands.Fill, Mix(deep, dusk, .32));
            Lanterns.Fill = Solid(Lanterns.Fill, sun);
        }
        switch (scene)
        {
            case Coast.Causeway:
                Deck.Fill = Cables.Stroke = Solid(Deck.Fill, silhouette);
                Lamps.Fill = Solid(Lamps.Fill, sun);
                Palms.Fill = Solid(Palms.Fill, nightInk);
                break;
            case Coast.Keys:
                Lighthouse.Fill = Boats.Fill = Solid(Lighthouse.Fill, silhouette);
                Bands.Fill = Solid(Bands.Fill, Mix(c, white, .48));
                Jibs.Fill = Ramp(Jibs.Fill, 0, 0, .8, .9, (0, sun), (1, Mix(dusk, a, .62)));
                break;
            case Coast.Harbor:
                Yachts.Fill = Solid(Yachts.Fill, silhouette);
                Sails.Fill = Ramp(Sails.Fill, .8, 0, .2, .95, (0, sun), (.56, Mix(c, white, .25)), (1, Mix(a, dusk, .7)));
                break;
            case Coast.Night:
                Stars.Fill = Solid(Stars.Fill, Fade(sun, 213));
                Pagoda.Fill = Solid(Pagoda.Fill, Mix(deep, a, .29));
                Pines.Fill = Solid(Pines.Fill, nightInk);
                PagodaLights.Fill = Solid(PagodaLights.Fill, Mix(c, white, .32));
                break;
            case Coast.Boulevard:
                Hotel.Fill = Ramp(Hotel.Fill, .1, 0, 1, .2, (0, Mix(a, dusk, .28)), (1, silhouette));
                Pier.Fill = Solid(Pier.Fill, nightInk);
                StripLights.Fill = Solid(StripLights.Fill, Mix(c, white, .57));
                break;
            case Coast.Ridge:
                Cabins.Fill = Lines.Stroke = Forest.Fill = Solid(Cabins.Fill, nightInk);
                Panes.Fill = Solid(Panes.Fill, Mix(c, white, .25));
                break;
        }
        Bay.Fill = Ramp(Bay.Fill, .52, 0, .5, 1, (0, Mix(dusk, c, .28)), (.25, Mix(dusk, a, .36)), (1, deep));
        Waves.Fill = Solid(Waves.Fill, Fade(deep, 86));
        Glints.Fill = Solid(Glints.Fill, sun);
        Glints.Opacity = .73;
        InkShade.Fill = Ramp(InkShade.Fill, 0, .5, 1, .5, (0, Fade(shadow, 254)), (.2, Fade(shadow, 241)),
            (.40, Fade(shadow, 183)), (.63, Fade(shadow, 0)), (1, Fade(shadow, 0)));
        DockShade.Fill = Ramp(DockShade.Fill, 0, 0, 0, 1, (0, Fade(shadow, 239)), (.19, Fade(shadow, 38)),
            (.51, Fade(shadow, 0)), (.74, Fade(shadow, dark ? (byte)132 : (byte)194)),
            (.88, Fade(shadow, 226)), (1, Fade(shadow, 253)));
        SetShade();
    }

    private static LinearGradientBrush Ramp(Brush? existing, double x, double y, double u, double v, params (double Offset, Color Color)[] stops)
    {
        // Each named path owns one fixed ramp. Reuse the native brush and stops
        // when this side of the crossfade is painted again.
        if (existing is LinearGradientBrush cached && cached.GradientStops.Count == stops.Length)
        {
            for (int i = 0; i < stops.Length; i++)
                cached.GradientStops[i].Color = stops[i].Color;
            return cached;
        }
        var brush = new LinearGradientBrush { StartPoint = new Point(x, y), EndPoint = new Point(u, v) };
        foreach (var stop in stops)
            brush.GradientStops.Add(new GradientStop { Offset = stop.Offset, Color = stop.Color });
        return brush;
    }
}
