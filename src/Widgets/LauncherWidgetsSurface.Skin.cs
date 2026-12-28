using System.Runtime.CompilerServices;
using LauncherVI.Plugins;
using Colors = Microsoft.UI.Colors;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.Foundation;
using Color = Windows.UI.Color;

namespace LauncherVI;

internal sealed partial class LauncherWidgetsSurface
{
    private WidgetSkinPolicy _skinPolicy = new("native");
    private CardPaint? _podiumPaint;
    private readonly List<(TextBlock Label, string Tone)> _podiumLabels = [];
    private readonly List<Grid> _podiumRules = [];

    // A style change never requests data, rebuilds a plugin or touches widgets.json.
    // The host also calls this when an existing surface returns from another page.
    internal void SetSkinStyle(string style, ControlTemplate? bevel = null, ControlTemplate? flat = null,
        double? cornerRadius = null, FontFamily? widgetFont = null)
    {
        if (DispatcherQueue is { HasThreadAccess: false } queue)
        {
            queue.TryEnqueue(() => SetSkinStyle(style, bevel, flat, cornerRadius, widgetFont));
            return;
        }
        _skinPolicy = new(style, cornerRadius);
        _bevelButton = bevel;
        _flatButton = flat;
        _widgetFont = widgetFont;
        RefreshHomeSurfaces();
    }

    private readonly record struct CardTheme(
        WidgetSkinPolicy Policy, bool Dark, Color Surface, Color Text, Color Muted, Color Accent)
    {
        // The preview's ordinary labels keep their native resources. On unusual
        // palettes retreat toward the native surface until both inks are readable.
        internal Color Plate()
        {
            var paper = Dark ? Colors.Black : Colors.White;
            var ink = Dark ? Colors.White : Colors.Black;
            if (Policy.Style == "glass") return LauncherPalette.WithAlpha(Surface, 255);
            bool bevel = Policy.Style == "bevel";
            var neutral = LauncherPalette.Mix(paper, ink, bevel ? .14 : .035);
            var target = LauncherPalette.Mix(neutral, Surface, bevel ? .22 : .08);
            for (int step = 0; step < 10; step++)
            {
                var candidate = LauncherPalette.Mix(target, Surface, step / 10d);
                if (LauncherPalette.Contrast(Text, candidate) >= 4.5 &&
                    LauncherPalette.Contrast(Muted, candidate) >= 4.5) return candidate;
            }
            return LauncherPalette.WithAlpha(Surface, 255);
        }
    }

    private sealed class CardPaint
    {
        internal readonly CardTheme Theme;
        internal readonly SolidColorBrush Background, Text, Muted, Accent, Divider;
        internal readonly Brush Edge;
        private readonly AcrylicBrush? _glass;
        internal readonly Thickness Stroke;

        internal CardPaint(CardTheme theme)
        {
            Theme = theme;
            var plate = theme.Plate();
            var ink = LauncherPalette.Contrast(Colors.White, plate) > LauncherPalette.Contrast(Colors.Black, plate)
                ? Colors.White : Colors.Black;
            var text = LauncherPalette.ReadableAccent(theme.Text, plate, ink);
            var muted = LauncherPalette.ReadableAccent(theme.Muted, plate, text);
            var accent = LauncherPalette.ReadableAccent(theme.Accent, plate, text);
            Background = new SolidColorBrush(plate);
            Text = new SolidColorBrush(text);
            Muted = new SolidColorBrush(muted);
            Accent = new SolidColorBrush(accent);
            Divider = new SolidColorBrush(LauncherPalette.Mix(plate, text, .24));

            var stroke = theme.Policy.Stroke;
            Stroke = new Thickness(stroke.Left, stroke.Top, stroke.Right, stroke.Bottom);
            if (theme.Policy.Style == "glass")
            {
                _glass = SkinGlass.Brush(theme.Surface);
                Edge = new SolidColorBrush(LauncherPalette.WithAlpha(text, 55));
                return;
            }

            bool bevel = theme.Policy.Style == "bevel";
            // A hard split along the diagonal lights the top and left edges.
            // Flat uses the same stroke with a fixed 4-DIP accent on the left.
            var shade = bevel ? LauncherPalette.Mix(plate, Colors.Black, theme.Dark ? .7 : .42)
                : LauncherPalette.Mix(plate, text, .34);
            const double cut = .5;
            Edge = new LinearGradientBrush
            {
                MappingMode = bevel ? BrushMappingMode.RelativeToBoundingBox : BrushMappingMode.Absolute,
                StartPoint = new Point(0, 0), EndPoint = bevel ? new Point(1, 1) : new Point(8, 0),
                GradientStops =
                {
                    new GradientStop { Color = accent, Offset = 0 },
                    new GradientStop { Color = accent, Offset = cut },
                    new GradientStop { Color = shade, Offset = cut },
                    new GradientStop { Color = shade, Offset = 1 }
                }
            };
        }

        internal void Apply(Border card)
        {
            double radius = Theme.Policy.Radius(HomeCorners.Card);
            LauncherCornerStyle.SetSkinOverride(card, radius);
            card.CornerRadius = new CornerRadius(radius);
            card.Background = (Brush?)_glass ?? Background;
            card.BorderBrush = Edge;
            card.BorderThickness = Stroke;
        }
    }

    // Padding and stroke share the original footprint so a style switch cannot
    // push the card under the dock or change the drag ratios in compact mode.
    private void FitPodiumPadding()
    {
        var padding = (_podiumPaint?.Theme.Policy ?? default).Padding(cover: false, compact: _compactPodium);
        _playabilityCard.Padding = new Thickness(padding.Left, padding.Top, padding.Right, padding.Bottom);
    }

    private bool ApplyPodiumSkin()
    {
        if (!_skinPolicy.Active(_isHighContrast()))
        {
            if (_podiumPaint is null) return false;
            _podiumPaint = null;
            _playabilityCard.BackgroundTransition = null;
            _playabilityCard.BorderThickness = new Thickness(1);
            LauncherCornerStyle.SetSkinOverride(_playabilityCard, null);
            ApplyCardCorners(_playabilityCard);
        }
        else
        {
            Color Read(string key, Color fallback) => (_brush(key) as SolidColorBrush)?.Color ?? fallback;
            bool dark = _isDark();
            var ink = dark ? Colors.White : Colors.Black;
            var theme = new CardTheme(_skinPolicy, dark, Read(ThemeBrushKeys.Surface, dark ? Colors.Black : Colors.White),
                Read(ThemeBrushKeys.Text, ink), Read(ThemeBrushKeys.Muted, ink), Read(ThemeBrushKeys.Greeting, ink));
            if (_podiumPaint?.Theme == theme) return true;
            _podiumPaint = new CardPaint(theme);
            _playabilityCard.BackgroundTransition = _motionEnabled()
                ? new BrushTransition { Duration = TimeSpan.FromMilliseconds(120) } : null;
            _podiumPaint.Apply(_playabilityCard);
        }
        FitPodiumPadding();
        foreach (var (label, tone) in _podiumLabels) label.Foreground = PodiumBrush(tone);
        foreach (var row in _podiumRules) row.BorderBrush = PodiumBrush("line");
        return _podiumPaint is not null;
    }

    private Brush PodiumBrush(string tone) => _podiumPaint is not { } paint ? ResolveBrush(tone) : tone switch
    {
        "accent" => paint.Accent,
        "muted" => paint.Muted,
        "line" => paint.Divider,
        _ => paint.Text
    };

    private TextBlock PodiumText(string text, double size, string tone, Windows.UI.Text.FontWeight? weight = null)
    {
        var label = MakeText(text, size, tone, weight);
        if (_podiumPaint is not null) label.Foreground = PodiumBrush(tone);
        _podiumLabels.Add((label, tone));
        return label;
    }

    // The FPS preview belongs to the shell, not to a particular mounted surface.
    // Its own renderer supplies a new native background and FPS ink on each open.
    private sealed record PreviewEdge(Brush Stroke, Thickness Width, CornerRadius Radius);
    private static readonly ConditionalWeakTable<Border, PreviewEdge> PreviewEdges = new();

    internal static void SetPreviewSkinStyle(Border card, TextBlock rate, string style,
        LauncherPalette palette, bool highContrast, double? cornerRadius = null)
    {
        var policy = new WidgetSkinPolicy(style, cornerRadius);
        if (!policy.Active(highContrast))
        {
            if (!PreviewEdges.TryGetValue(card, out var original)) return;
            PreviewEdges.Remove(card);
            card.BorderBrush = original.Stroke;
            card.BorderThickness = original.Width;
            LauncherCornerStyle.SetSkinOverride(card, null);
            card.CornerRadius = original.Radius;
            LauncherCornerStyle.Sweep(card);
            return;
        }
        PreviewEdges.GetValue(card, current => new(current.BorderBrush, current.BorderThickness, current.CornerRadius));
        var accent = (rate.Foreground as SolidColorBrush)?.Color ?? palette.AccentStrong;
        var paint = new CardPaint(new(policy, palette.IsDark, palette.Surface, palette.Text, palette.Muted, accent));
        paint.Apply(card);
        rate.Foreground = paint.Accent;
    }
}
