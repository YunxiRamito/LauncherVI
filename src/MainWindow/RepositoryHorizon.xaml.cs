using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.UI;
using static LauncherVI.LauncherPalette;
using static LauncherVI.RepositoryColors;

namespace LauncherVI;

/// <summary>One shared panorama. Blur is baked into the artwork, never computed on resize.</summary>
public sealed partial class RepositoryHorizon : UserControl
{
    private double _discScale = 1;
    private bool _compact;
    private bool _browsing;
    private bool _rail;
    private bool? _darkShell;
    private bool _sunrise;

    public RepositoryHorizon()
    {
        InitializeComponent();
        SizeChanged += (_, _) => CorrectDiscAspect();
    }

    private void CorrectDiscAspect()
    {
        if (ActualWidth <= 0 || ActualHeight <= 0) return;
        double ratio = ActualHeight / ActualWidth * (1440d / 840);
        DiscAspect.ScaleY = _discScale / Math.Max(1, ratio);
        DiscAspect.ScaleX = DiscAspect.ScaleY * ratio;
    }

    internal void SetShadeLayout(bool compact, bool browsing, bool rail)
    {
        if (_compact == compact && _browsing == browsing && _rail == rail) return;
        _compact = compact;
        _browsing = browsing;
        _rail = rail;
        SetShade();
    }

    private void SetShade()
    {
        if (InkShade.Fill is not LinearGradientBrush ink || DockShade.Fill is not LinearGradientBrush dock) return;
        // Shade the windows behind the optional 80 DIP rail without dimming the rest of the bay.
        if (_darkShell == true)
        {
            var stops = ink.GradientStops;
            stops[0].Color = WithAlpha(stops[0].Color, _rail ? (byte)239 : (byte)198);
            stops[1].Color = WithAlpha(stops[1].Color, _rail ? (byte)164 : (byte)139);
        }
        else if (!_sunrise)
        {
            ink.GradientStops[0].Color = WithAlpha(ink.GradientStops[0].Color, _rail ? (byte)218 : (byte)161);
        }
        ink.GradientStops[1].Offset = _browsing ? .43 : .20;
        ink.GradientStops[2].Offset = _browsing ? .57 : .40;
        ink.GradientStops[3].Offset = _browsing ? .78 : .63;
        dock.GradientStops[2].Offset = _compact ? .38 : .51;
        dock.GradientStops[3].Offset = _compact ? .60 : .74;
    }

    // Position a soft wash over the bright areas crossed by longer wordmarks.
    // The launcher already measured the glyphs. No additional layout pass.
    internal void SetWordmark(double right, double centerY, double height)
    {
        if (WordmarkShade.Fill is not RadialGradientBrush brush) return;
        double opacity = _darkShell == false ? .84 : Math.Clamp((right - .34) / .13, 0, 1);
        WordmarkShade.Opacity = opacity;
        if (opacity == 0) return;
        double left = _darkShell == false ? .02 : .28;
        double centerX = (left + right) / 2;
        brush.Center = brush.GradientOrigin = new Point(centerX, Math.Clamp(centerY, .12, .88));
        brush.RadiusX = Math.Max(.22, (right - centerX) * (_darkShell == false ? 1.53 : 1.84));
        brush.RadiusY = Math.Clamp(height * 1.34, .15, .40);
    }

    internal void Animate(Action<DependencyObject, string, double, double, int> change, int direction)
    {
        // A short parallax settle, without replacing or fading the whole scene.
        change(SunDrift, "Y", SunDrift.Y + 4, SunDrift.Y, 450);
        change(AirDrift, "X", -5 * direction, 0, 460);
        change(CityDrift, "X", 5 * direction, 0, 390);
        change(BridgeDrift, "X", 9 * direction, 0, 420);
        change(PalmDrift, "X", 16 * direction, 0, 460);
    }

    internal void PaintCity(AppearanceTheme theme, bool darkShell)
    {
        // Only a manual Light selection changes the scene to morning. On a light
        // Windows desktop, System keeps the evening lights and lifts the sky and
        // water beneath dark labels instead of drawing a white sheet over the city.
        bool sunrise = theme == AppearanceTheme.Light;
        if (_darkShell == darkShell && _sunrise == sunrise) return;
        _darkShell = darkShell;
        _sunrise = sunrise;
        bool dark = !sunrise;
        bool lightDusk = dark && !darkShell;
        // Low morning sun skims the bridge. At dusk the city lights take over.
        _discScale = dark ? .81 : .73;
        SunDrift.Y = dark ? 21 : 70;
        Morning.Visibility = Inlet.Visibility = FirstLight.Visibility = dark ? Visibility.Collapsed : Visibility.Visible;
        CorrectDiscAspect();
        CityAtNight.Visibility = NightTide.Visibility = dark ? Visibility.Visible : Visibility.Collapsed;
        DuskInlet.Visibility = QuayLights.Visibility = CityAtNight.Visibility;
        Offshore.Visibility = InletFog.Visibility = PierMist.Visibility = CityAtNight.Visibility;
        static Color Fade(Color value, byte opacity) => WithAlpha(value, opacity);

        var zenith = Rgb(dark ? 0x292858u : 0x275485u);
        var blush = Rgb(dark ? 0xF2605Bu : 0xFF9785u);
        var honey = Rgb(dark ? 0xFFAD4Du : 0xFFCE68u);
        var water = Rgb(dark ? 0xED5691u : 0x6AB0CCu);
        var white = Microsoft.UI.Colors.White;
        var deep = dark ? Mix(Rgb(0x0C0E1E), zenith, .32) : Rgb(0x285684);
        var dusk = dark ? Mix(Mix(zenith, water, .71), deep, .46) : Rgb(0xDD86A1);
        var low = Mix(blush, honey, dark ? .34 : .47);
        var sun = Mix(honey, white, dark ? .38 : .75);
        var shadow = Rgb(dark ? 0x1B1935u : 0xBCDFFBu);
        Field.Background = lightDusk
            ? Ramp(.45, 0, .52, .66, (0, Rgb(0x9CBDE8)), (.29, Rgb(0xC7ACD7)),
                (.56, Rgb(0xEB8796)), (.76, low), (1, Mix(low, honey, .65)))
            : dark
            ? Ramp(.45, 0, .52, .66, (0, Rgb(0x241F49)), (.29, Rgb(0x67315D)),
                (.56, Rgb(0xC6446C)), (.76, low), (1, Mix(low, honey, .65)))
            : Ramp(.48, 0, .51, .63, (0, Rgb(0x749DDC)), (.29, Rgb(0x83C6F3)),
                (.49, Rgb(0xB7CEF4)), (.68, Rgb(0xFDA3AA)), (.82, Rgb(0xFFBE88)), (1, Rgb(0xFFE8A7)));
        Halo.Fill = dark
            ? Radiance((0, sun), (.26, Fade(honey, 189)), (.53, Fade(low, 116)), (.82, Fade(blush, 42)), (1, Fade(blush, 0)))
            : Radiance((0, sun), (.28, Fade(honey, 235)), (.56, Fade(low, 163)), (.87, Fade(blush, 52)), (1, Fade(blush, 0)));
        // Separate the pale solar core from the orange air around it.
        Disc.Fill = dark
            ? Radiance((0, Rgb(0xFFFACE)), (.50, Rgb(0xFFF0AC)), (.74, Rgb(0xFFDA7B)),
                (.78, Fade(honey, 157)), (1, Fade(honey, 0)))
            : Radiance((0, Mix(honey, white, .76)), (.62, sun),
                (.76, Fade(Mix(honey, white, .58), 229)), (.78, Fade(honey, 143)), (1, Fade(honey, 0)));
        Disc.Opacity = dark ? .96 : 1;
        Afterglow.Opacity = dark ? .47 : .75;
        Reflection.Opacity = dark ? .84 : .95;
        SunWash.Opacity = dark ? .66 : .84;
        SunRays.Opacity = dark ? .64 : .73;
        Afterglow.Fill = Radiance((0, Fade(sun, 226)), (.33, Fade(honey, 150)), (.68, Fade(blush, 57)), (1, Fade(blush, 0)));
        Reflection.Fill = dark
            ? Radiance((0, Fade(sun, 174)), (.28, Fade(honey, 124)), (.66, Fade(low, 60)), (1, Fade(low, 0)))
            : Radiance((0, Fade(honey, 152)), (.51, Fade(low, 99)), (1, Fade(low, 0)));
        Clouds.Foreground = new SolidColorBrush(Fade(Mix(sun, blush, .58), 142));
        if (!dark)
        {
            Inlet.Foreground = new SolidColorBrush(Fade(Rgb(0x22487B), 185));
            Morning.Foreground = new SolidColorBrush(Fade(Rgb(0xFFF0D3), 170));
            FirstLight.Foreground = new SolidColorBrush(Fade(sun, 197));
        }
        Birds.Fill = new SolidColorBrush(Fade(deep, 154));
        var silhouette = Mix(deep, zenith, .17);
        Distance.Foreground = new SolidColorBrush(Fade(Mix(deep, zenith, .23), 186));
        // Architecture is present on both banks, even when the lights go out.
        Towers.Foreground = new SolidColorBrush(Mix(deep, zenith, dark ? .11 : .26));
        Towers.Opacity = dark ? .77 : .69;
        if (dark)
        {
            DuskInlet.Foreground = new SolidColorBrush(Fade(deep, 225));
            WindowBloom.Foreground = new SolidColorBrush(Mix(blush, sun, .67));
            NeonTrim.Foreground = new SolidColorBrush(Mix(Rgb(0x55DEFF), zenith, .13));
            NeonTrim.Opacity = .68;
            WindowsLit.Foreground = new SolidColorBrush(Mix(honey, white, .58));
            QuayLights.Foreground = new SolidColorBrush(Mix(honey, white, .40));
            NightTide.Foreground = new SolidColorBrush(Mix(honey, white, .28));
        }
        Shore.Foreground = new SolidColorBrush(dark ? Mix(honey, white, .46) : sun);
        Landmark.Foreground = new SolidColorBrush(Fade(silhouette, 229));
        SceneryLight.Foreground = new SolidColorBrush(dark ? Mix(honey, white, .63) : Fade(Mix(sun, honey, .35), 236));
        ForegroundDetail.Foreground = new SolidColorBrush(Mix(Rgb(0x0B0D1C), zenith, dark ? .08 : .24));
        ForegroundDetail.Opacity = dark ? .93 : .87;
        FrondRim.Foreground = new SolidColorBrush(sun);
        FrondRim.Opacity = dark ? .38 : .35;
        SunRays.Foreground = new SolidColorBrush(Fade(Mix(sun, honey, .51), 188));
        Tide.Foreground = new SolidColorBrush(Fade(silhouette, dark ? (byte)214 : (byte)156));
        SunWash.Fill = Radiance((0, Fade(sun, 165)), (.35, Fade(honey, 116)), (1, Fade(blush, 0)));
        Bay.Fill = lightDusk
            ? Ramp(.5, 0, .5, 1, (0, Fade(dusk, 0)), (.085, Rgb(0xAC6788)), (.30, Rgb(0x745988)),
                (.66, Rgb(0x7C94BD)), (1, Rgb(0xA6D1EB)))
            : dark
            ? Ramp(.5, 0, .5, 1, (0, Fade(dusk, 0)), (.085, Mix(dusk, blush, .24)), (.35, Mix(deep, dusk, .43)), (.70, deep), (1, deep))
            : Ramp(.5, 0, .5, 1, (0, Fade(dusk, 0)), (.085, Rgb(0xDFB7B5)), (.25, Rgb(0x9BADD7)),
                (.49, water), (1, Rgb(0x4479B2)));
        Glints.Foreground = new SolidColorBrush(dark ? Mix(honey, white, .38) : sun);
        Glints.Opacity = dark ? .90 : .73;
        if (lightDusk)
        {
            var violet = Rgb(0xDACDEF);
            var blue = Rgb(0xBFDFF8);
            InkShade.Fill = Ramp(0, .5, 1, .5, (0, Fade(blue, 161)), (.20, Fade(violet, 128)),
                (.40, Fade(violet, 58)), (.63, Fade(violet, 0)), (1, Fade(violet, 0)));
            DockShade.Fill = Ramp(0, 0, 0, 1, (0, Fade(blue, 183)), (.18, Fade(blue, 62)),
                (.51, Fade(violet, 0)), (.74, Fade(violet, 109)), (.88, Fade(blue, 185)), (1, Fade(blue, 228)));
        }
        else if (dark)
        {
            // Keep the foreground wash fading across the inlet. The wordmark has its own shade.
            InkShade.Fill = Ramp(0, .5, 1, .5, (0, Fade(shadow, 198)), (.2, Fade(shadow, 139)),
                (.40, Fade(shadow, 108)), (.63, Fade(shadow, 0)), (1, Fade(shadow, 0)));
            DockShade.Fill = Ramp(0, 0, 0, 1, (0, Fade(shadow, 239)), (.18, Fade(shadow, 26)),
                (.51, Fade(shadow, 0)), (.74, Fade(shadow, 82)), (.88, Fade(shadow, 206)), (1, Fade(shadow, 251)));
        }
        else
        {
            // Keep the morning shoreline visible through the navigation and dock.
            var blue = Rgb(0xC0E0F5);
            InkShade.Fill = Ramp(0, .5, 1, .5, (0, Fade(shadow, 98)), (.2, Fade(shadow, 84)),
                (.40, Fade(shadow, 52)), (.63, Fade(shadow, 0)), (1, Fade(shadow, 0)));
            DockShade.Fill = Ramp(0, 0, 0, 1, (0, Fade(blue, 96)), (.18, Fade(blue, 51)),
                (.51, Fade(blue, 0)), (.74, Fade(blue, 24)), (.88, Fade(blue, 167)), (1, Fade(blue, 201)));
        }
        var haze = darkShell ? shadow : Rgb(0xF3DDCE);
        WordmarkShade.Fill = Radiance((0, Fade(haze, 230)), (.56, Fade(haze, 214)),
            (.73, Fade(haze, darkShell ? (byte)148 : (byte)171)), (.91, Fade(haze, 36)), (1, Fade(haze, 0)));
        SetShade();
    }

    private static RadialGradientBrush Radiance(params (double Offset, Color Color)[] stops)
    {
        var brush = new RadialGradientBrush();
        foreach (var stop in stops)
            brush.GradientStops.Add(new GradientStop { Offset = stop.Offset, Color = stop.Color });
        return brush;
    }

    private static LinearGradientBrush Ramp(double x, double y, double u, double v, params (double Offset, Color Color)[] stops)
    {
        var brush = new LinearGradientBrush { StartPoint = new Point(x, y), EndPoint = new Point(u, v) };
        foreach (var stop in stops)
            brush.GradientStops.Add(new GradientStop { Offset = stop.Offset, Color = stop.Color });
        return brush;
    }
}
