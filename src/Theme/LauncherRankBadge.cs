using System.Numerics;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Windows.UI;
using Windows.UI.ViewManagement;
using static LauncherVI.LauncherRankBadgeStyles;

namespace LauncherVI;

internal sealed record LauncherRankBadgeData(string Id, string Label, string? ColorId, bool HighContrast, bool ReduceMotion,
    double FontSize = 12)
{
    internal static LauncherRankBadgeData[] Create(IEnumerable<string> ranks, Func<string, string> text,
        string? colorId, bool highContrast, bool reduceMotion) => ranks
        .Distinct(StringComparer.Ordinal)
        .Where(LauncherPreferenceLabels.IsTitle)
        .Select(id => new LauncherRankBadgeData(id, text(LauncherPreferenceLabels.Title(id)),
            id == "sponsor" ? colorId : null, highContrast, reduceMotion))
        .ToArray();
}

// A real WinUI label with compositor-only decoration. No WebView, HTML or
// executable style is received from the account service.
public sealed class LauncherRankBadge : UserControl
{
    private readonly Grid _foilHost = new() { IsHitTestVisible = false };
    private readonly TextBlock _text = CreateText();
    private readonly TextBlock _textShadow = CreateText();
    private readonly Border _frame = new() { CornerRadius = new CornerRadius(3), BorderThickness = new Thickness(1) };
    // 薄膜层的裁剪半径比外框小 1 DIP（CSS 的 inset 描边），要跟着字号一起缩，所以不是常量。
    private float _innerRadius = 2;
    private Foil? _style;
    private ContainerVisual? _layers;
    private RectangleClip? _clip;
    private CompositionLinearGradientBrush? _drift;
    private CompositionLinearGradientBrush? _sweep;
    private CompositionLinearGradientBrush? _rim;
    private CompositionRadialGradientBrush? _firstGlint;
    private CompositionRadialGradientBrush? _secondGlint;

    public LauncherRankBadge()
    {
        HorizontalAlignment = HorizontalAlignment.Left;
        VerticalAlignment = VerticalAlignment.Center;
        IsTabStop = false;
        _textShadow.RenderTransform = new TranslateTransform { Y = 1 };
        AutomationProperties.SetAccessibilityView(_textShadow, AccessibilityView.Raw);
        var surface = new Grid();
        surface.Children.Add(_foilHost);
        surface.Children.Add(_textShadow);
        surface.Children.Add(_text);
        _frame.Child = surface;
        Content = _frame;
        DataContextChanged += (_, _) => ApplyData();
        Loaded += (_, _) => UpdateFoilGeometry();
        Unloaded += (_, _) => DetachFoil();
        _foilHost.SizeChanged += (_, _) => UpdateFoilGeometry();
    }

    private static TextBlock CreateText() => new()
    {
        Margin = new Thickness(3, 1, 3, 1), HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center, FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.Bold,
        LineHeight = 15, LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
        TextWrapping = TextWrapping.NoWrap,
    };

    /// <summary>
    /// 尺寸全部按字号算，比例照抄官网 <c>.danmaku-rank</c>（padding <c>.15em .22em</c>、
    /// <c>line-height 1.1</c>、<c>border-radius .28em</c>）：字号 12 → 主界面那枚，
    /// 字号 9.7 → 弹幕头行那枚（总高 ~15.5 DIP，低于 18 DIP 的头像）。
    /// </summary>
    private void ApplySize(double requested)
    {
        double fontSize = Math.Clamp(requested > 0 ? requested : 12, 8, 16);
        double padX = Math.Round(fontSize * 0.28, 1);
        double padY = Math.Round(fontSize * 0.11, 1);
        double lineHeight = Math.Round(fontSize * 1.16, 1);
        double frameRadius = Math.Round(Math.Clamp(fontSize * 0.28, 2, 3.5), 1);

        _text.FontSize = _textShadow.FontSize = fontSize;
        _text.LineHeight = _textShadow.LineHeight = lineHeight;
        _text.Margin = _textShadow.Margin = new Thickness(padX, padY, padX, padY);
        _innerRadius = (float)Math.Max(1, frameRadius - 1);
        // 自己登记圆角设计值，别指望外面 Sweep 来登记：DataContext 什么时候落到这颗控件上不确定，
        // 顺序一反过来，构造函数里的 3 就成了"设计值"，Win10 方角档切回来时弹幕那枚会弹回大圆角。
        LauncherCornerStyle.Apply(_frame, Border.CornerRadiusProperty, new CornerRadius(frameRadius));
    }

    private void ApplyData()
    {
        DetachFoil();
        var data = DataContext as LauncherRankBadgeData;
        ApplySize(data?.FontSize ?? 12);
        _style = data is null || data.HighContrast ? null : Get(data.Id, data.ColorId);
        _text.Text = _textShadow.Text = data?.Label ?? string.Empty;
        AutomationProperties.SetName(this, _text.Text);
        if (_style is { } style)
        {
            _frame.Background = new SolidColorBrush(style.Base);
            _frame.BorderBrush = new SolidColorBrush(style.Stroke);
            _text.Foreground = new SolidColorBrush(style.Text);
            _textShadow.Foreground = new SolidColorBrush(style.TextShadow);
            _textShadow.Visibility = Visibility.Visible;
        }
        else
        {
            var system = new UISettings();
            _frame.Background = new SolidColorBrush(system.GetColorValue(UIColorType.Background));
            _frame.BorderBrush = _text.Foreground = new SolidColorBrush(system.GetColorValue(UIColorType.Foreground));
            _textShadow.Visibility = Visibility.Collapsed;
        }
        UpdateFoilGeometry();
    }

    private void AttachFoil(Foil style, string rank, bool reduceMotion)
    {
        var compositor = ElementCompositionPreview.GetElementVisual(_foilHost).Compositor;
        _layers = compositor.CreateContainerVisual();
        _clip = compositor.CreateRectangleClip();
        _clip.TopLeftRadius = _clip.TopRightRadius = _clip.BottomLeftRadius = _clip.BottomRightRadius = new Vector2(_innerRadius);
        _layers.Clip = _clip;

        // Background size is 240% wide. Only the metallic layer drifts; the
        // diagonally repeated grain and the two star points stay stationary.
        var offsets = Offsets(rank);
        _drift = Gradient(compositor);
        for (int index = 0; index < style.Stops.Length; index++)
            AddStop(_drift, offsets[index], Rgb(style.Stops[index]));
        AddLayer(_drift);

        var grain = Gradient(compositor);
        SetAngle(grain, 115, 0, 0, 3);
        grain.ExtendMode = CompositionGradientExtendMode.Wrap;
        AddStop(grain, 0, style.Grain);
        AddStop(grain, .333f, style.Grain);
        AddStop(grain, .334f, Colors.Transparent);
        AddStop(grain, 1, Colors.Transparent);
        AddLayer(grain);

        if (rank == "star-scout")
        {
            _firstGlint = AddGlint(1.5f, 1f, Argb(0xF5FFFFFF));
            _secondGlint = AddGlint(1.35f, .8f, Argb(0xE0FFF4FF));
        }
        else if (rank == "vice-city")
        {
            _sweep = Gradient(compositor);
            AddStop(_sweep, .42f, Colors.Transparent);
            AddStop(_sweep, .46f, Argb(0x1FFFFFFF));
            AddStop(_sweep, .50f, Argb(0xE0FFF8DA));
            AddStop(_sweep, .54f, Argb(0x2EFFFFFF));
            AddStop(_sweep, .58f, Colors.Transparent);
            AddLayer(_sweep, reduceMotion ? .18f : .72f);
        }

        _rim = Gradient(compositor);
        AddStop(_rim, 0, style.Top);
        AddStop(_rim, 1, style.Bottom);
        ElementCompositionPreview.SetElementChildVisual(_foilHost, _layers);
    }

    private void UpdateFoilGeometry()
    {
        if (!IsLoaded || _style is not { } style || DataContext is not LauncherRankBadgeData data ||
            _foilHost.ActualWidth <= 1 || _foilHost.ActualHeight <= 2)
            return;

        if (_layers is null)
            AttachFoil(style, data.Id, data.ReduceMotion);

        float width = (float)_foilHost.ActualWidth, height = (float)_foilHost.ActualHeight;
        _layers!.Size = new Vector2(width, height);
        _clip!.Right = width;
        _clip.Bottom = height;
        var compositor = _layers.Compositor;
        bool viceCity = data.Id == "vice-city";
        SetAngle(_drift!, 115, 2.4f * width, height);
        _drift!.StopAnimation("Offset");
        _drift.Offset = new Vector2(data.ReduceMotion ? -.7f * width : 0, 0);
        if (!data.ReduceMotion)
        {
            var drift = compositor.CreateVector2KeyFrameAnimation();
            drift.Duration = TimeSpan.FromSeconds(viceCity ? 5 : 4);
            drift.Direction = Microsoft.UI.Composition.AnimationDirection.Alternate;
            drift.IterationBehavior = AnimationIterationBehavior.Forever;
            var easing = viceCity ? GoldEase(compositor) : compositor.CreateCubicBezierEasingFunction(new(.42f, 0), new(.58f, 1));
            drift.InsertKeyFrame(0, Vector2.Zero);
            drift.InsertKeyFrame(1, new Vector2(-1.4f * width, 0), easing);
            _drift.StartAnimation("Offset", drift);
        }

        if (_firstGlint is not null && _secondGlint is not null)
        {
            _firstGlint.EllipseCenter = new(.14f * width, .28f * height);
            _secondGlint.EllipseCenter = new(.78f * width, .66f * height);
        }
        if (_sweep is not null)
        {
            SetAngle(_sweep, 105, 2.2f * width, 1.9f * height, left: -.6f * width, top: -.45f * height);
            _sweep.StopAnimation("Offset");
            var left = new Vector2(-1.76f * width, 0);
            var right = -left;
            _sweep.Offset = data.ReduceMotion ? Vector2.Zero : left;
            if (!data.ReduceMotion)
            {
                var sweep = compositor.CreateVector2KeyFrameAnimation();
                sweep.Duration = TimeSpan.FromSeconds(3.8);
                sweep.IterationBehavior = AnimationIterationBehavior.Forever;
                sweep.InsertKeyFrame(0, left);
                sweep.InsertKeyFrame(.18f, left);
                sweep.InsertKeyFrame(.72f, right, GoldEase(compositor));
                sweep.InsertKeyFrame(1, right);
                _sweep.StartAnimation("Offset", sweep);
            }
        }

        _rim!.StartPoint = Vector2.Zero;
        _rim.EndPoint = new Vector2(0, height);
        var stops = _rim.ColorStops;
        // A one-DIP inner highlight/shadow after the outline, like the CSS inset strokes.
        if (stops.Count == 2)
        {
            stops.Insert(1, compositor.CreateColorGradientStop(.06f, Colors.Transparent));
            stops.Insert(2, compositor.CreateColorGradientStop(.94f, Colors.Transparent));
            AddLayer(_rim);
        }
        stops[1].Offset = 1 / height;
        stops[2].Offset = 1 - 1 / height;
    }

    private void AddLayer(CompositionBrush brush, float opacity = 1)
    {
        var layer = _layers!.Compositor.CreateSpriteVisual();
        layer.RelativeSizeAdjustment = Vector2.One;
        layer.Brush = brush;
        layer.Opacity = opacity;
        _layers.Children.InsertAtTop(layer);
    }

    private CompositionRadialGradientBrush AddGlint(float radius, float brightRadius, Color tint)
    {
        var brush = _layers!.Compositor.CreateRadialGradientBrush();
        brush.MappingMode = CompositionMappingMode.Absolute;
        brush.EllipseRadius = new Vector2(radius);
        AddStop(brush, 0, tint);
        AddStop(brush, brightRadius / radius, tint);
        AddStop(brush, 1, Colors.Transparent);
        AddLayer(brush);
        return brush;
    }

    private static CompositionLinearGradientBrush Gradient(Compositor compositor)
    {
        var brush = compositor.CreateLinearGradientBrush();
        brush.MappingMode = CompositionMappingMode.Absolute;
        return brush;
    }

    private static void AddStop(CompositionGradientBrush brush, float offset, Color color) =>
        brush.ColorStops.Add(brush.Compositor.CreateColorGradientStop(offset, color));

    private static void SetAngle(CompositionLinearGradientBrush brush, double degrees,
        float width, float height, float length = 0, float left = 0, float top = 0)
    {
        double radians = degrees * Math.PI / 180;
        var direction = new Vector2((float)Math.Sin(radians), (float)-Math.Cos(radians));
        float halfLength = (length > 0 ? length : Math.Abs(width * direction.X) + Math.Abs(height * direction.Y)) / 2;
        var center = new Vector2(left + width / 2, top + height / 2);
        brush.StartPoint = center - halfLength * direction;
        brush.EndPoint = center + halfLength * direction;
    }

    private static CubicBezierEasingFunction GoldEase(Compositor compositor) =>
        compositor.CreateCubicBezierEasingFunction(new(.22f, 1), new(.36f, 1));

    private void DetachFoil()
    {
        if (_layers is null) return;
        _drift?.StopAnimation("Offset");
        _sweep?.StopAnimation("Offset");
        ElementCompositionPreview.SetElementChildVisual(_foilHost, null);
        _layers = null;
        _clip = null;
        _drift = _sweep = _rim = null;
        _firstGlint = _secondGlint = null;
    }
}
