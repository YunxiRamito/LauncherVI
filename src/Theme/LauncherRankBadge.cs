using Microsoft.UI;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;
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

// A real WinUI label with local XAML brush animations. No WebView, HTML or
// executable style is received from the account service.
public sealed class LauncherRankBadge : UserControl
{
    private readonly TextBlock _text = CreateText();
    private readonly TextBlock _textShadow = CreateText();
    private readonly Border _frame = new() { CornerRadius = new CornerRadius(3), BorderThickness = new Thickness(1) };
    private readonly Grid _foilHost = new() { IsHitTestVisible = false };
    private Storyboard? _motion;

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
        Loaded += (_, _) => _motion?.Begin();
        Unloaded += (_, _) => _motion?.Stop();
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
        // 自己登记圆角设计值，别指望外面 Sweep 来登记：DataContext 什么时候落到这颗控件上不确定，
        // 顺序一反过来，构造函数里的 3 就成了"设计值"，Win10 方角档切回来时弹幕那枚会弹回大圆角。
        LauncherCornerStyle.Apply(_frame, Border.CornerRadiusProperty, new CornerRadius(frameRadius));
    }

    private void ApplyData()
    {
        _motion?.Stop();
        _motion = null;
        _foilHost.Children.Clear();
        var data = DataContext as LauncherRankBadgeData;
        ApplySize(data?.FontSize ?? 12);
        _text.Text = _textShadow.Text = data?.Label ?? string.Empty;
        AutomationProperties.SetName(this, _text.Text);
        if (data is { HighContrast: false } && Get(data.Id, data.ColorId) is { } style)
        {
            ApplyFoil(data, style);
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
        if (IsLoaded) _motion?.Begin();
    }

    // Move only brush coordinates. No child composition visual or animated parent opacity.
    private void ApplyFoil(LauncherRankBadgeData data, Foil style)
    {
        bool gold = data.Id == "vice-city";
        var drift = new TranslateTransform { X = -0.7 };
        var fill = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0.25), EndPoint = new Point(2.4, 0.75),
            RelativeTransform = drift,
        };
        var offsets = Offsets(data.Id);
        for (int i = 0; i < style.Stops.Length; i++)
            fill.GradientStops.Add(new GradientStop { Offset = offsets[i], Color = Rgb(style.Stops[i]) });
        _frame.Background = fill;
        if (!data.ReduceMotion)
        {
            _motion = new Storyboard();
            Animate(drift, 0, -1.4, gold ? 5 : 4, reverse: true);
        }

        if (data.Id == "star-scout")
        {
            AddGlint(0.14, 0.28, Argb(0xF5FFFFFF));
            AddGlint(0.78, 0.66, Argb(0xE0FFF4FF));
        }
        if (gold && _motion is not null)
        {
            var sweep = new TranslateTransform { X = -1 };
            var shine = new LinearGradientBrush
            {
                StartPoint = new Point(0, 0.35), EndPoint = new Point(1, 0.65),
                RelativeTransform = sweep,
            };
            shine.GradientStops.Add(new GradientStop { Offset = 0.32, Color = Colors.Transparent });
            shine.GradientStops.Add(new GradientStop { Offset = 0.5, Color = Argb(0xA1FFF8DA) });
            shine.GradientStops.Add(new GradientStop { Offset = 0.68, Color = Colors.Transparent });
            _foilHost.Children.Add(new Border { Background = shine, CornerRadius = _frame.CornerRadius });
            Animate(sweep, -1, 1, 3.8, reverse: false);
        }
    }

    private void AddGlint(double x, double y, Color color)
    {
        var center = new Point(x, y);
        var brush = new RadialGradientBrush
        {
            Center = center, GradientOrigin = center, RadiusX = 0.05, RadiusY = 0.10,
        };
        brush.GradientStops.Add(new GradientStop { Offset = 0, Color = color });
        brush.GradientStops.Add(new GradientStop { Offset = 1, Color = Colors.Transparent });
        _foilHost.Children.Add(new Border { Background = brush });
    }

    private void Animate(TranslateTransform target, double from, double to, double seconds, bool reverse)
    {
        var animation = new DoubleAnimation
        {
            From = from, To = to, Duration = TimeSpan.FromSeconds(seconds),
            AutoReverse = reverse, RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
            EnableDependentAnimation = true,
        };
        Storyboard.SetTarget(animation, target);
        Storyboard.SetTargetProperty(animation, nameof(TranslateTransform.X));
        _motion!.Children.Add(animation);
    }
}
