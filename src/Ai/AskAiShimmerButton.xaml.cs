using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.Foundation;
using Windows.UI.ViewManagement;

namespace LauncherVI;

/// <summary>
/// Reusable WinUI 3 shimmering "询问 AI" button with the exact dual-sparkle SVG icon.
/// Starts the diagonal shimmer sweep on <c>Loaded</c> and stops cleanly on <c>Unloaded</c>
/// (respecting Windows <see cref="UISettings.AnimationsEnabled"/>).
/// </summary>
public sealed partial class AskAiShimmerButton : UserControl
{
    private Storyboard? _shimmerStoryboard;

    public event RoutedEventHandler? Click;

    public string Label
    {
        get => LabelText.Text;
        set
        {
            LabelText.Text = string.IsNullOrWhiteSpace(value) ? "询问 AI" : value;
            AutomationProperties.SetName(InnerButton, LabelText.Text);
        }
    }

    public AskAiShimmerButton()
    {
        InitializeComponent();
        AutomationProperties.SetName(InnerButton, "询问 AI");
    }

    internal void ApplyCornerStyle(bool rounded)
    {
        var r = new CornerRadius(rounded ? 7 : 0);
        InnerButton.CornerRadius = r;
        ShimmerClipHost.CornerRadius = r;
    }

    private void InnerButton_Click(object sender, RoutedEventArgs e) =>
        Click?.Invoke(this, e);

    private void ShimmerClipHost_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        ShimmerClipRect.Rect = new Rect(0, 0, Math.Max(0, e.NewSize.Width), Math.Max(0, e.NewSize.Height));
    }

    private void Control_Loaded(object sender, RoutedEventArgs e)
    {
        StartShimmer();
    }

    private void Control_Unloaded(object sender, RoutedEventArgs e)
    {
        StopShimmer();
    }

    private void StartShimmer()
    {
        StopShimmer();
        try
        {
            var uiSettings = new UISettings();
            if (!uiSettings.AnimationsEnabled)
            {
                ShimmerBar.Visibility = Visibility.Collapsed;
                return;
            }
        }
        catch
        {
            // Continue with animation if UISettings query is unavailable.
        }

        ShimmerBar.Visibility = Visibility.Visible;
        var anim = new DoubleAnimation
        {
            From = -70,
            To = 220,
            Duration = TimeSpan.FromMilliseconds(1600),
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
        };
        Storyboard.SetTarget(anim, ShimmerTranslate);
        Storyboard.SetTargetProperty(anim, "X");

        var sb = new Storyboard
        {
            Duration = TimeSpan.FromMilliseconds(3400),
            RepeatBehavior = RepeatBehavior.Forever
        };
        sb.Children.Add(anim);
        _shimmerStoryboard = sb;
        sb.Begin();
    }

    private void StopShimmer()
    {
        if (_shimmerStoryboard is not null)
        {
            _shimmerStoryboard.Stop();
            _shimmerStoryboard = null;
        }
    }
}
