using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI;
using Windows.UI.ViewManagement;

namespace LauncherVI;

/// <summary>Whale assistant action shared by the log, diagnostics and graphics dialogs.</summary>
public sealed class AskAiButton : Button
{
    private readonly AiActivityStar _star = new() { Width = 16, Height = 16, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _caption = new() { FontSize = 14, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center,
        TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center };
    private readonly SolidColorBrush _ink = new();
    private readonly SolidColorBrush _hover = new(), _pressed = new(), _edge = new();
    private bool _motion, _contrast;

    public AskAiButton()
    {
        MinHeight = 32;
        MinWidth = 0;
        Padding = new Thickness(10, 4, 10, 4);
        BorderThickness = new Thickness(1);
        HorizontalAlignment = HorizontalAlignment.Left;
        VerticalContentAlignment = VerticalAlignment.Center;
        var row = new Grid { ColumnSpacing = 7 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition());
        Grid.SetColumn(_caption, 1);
        row.Children.Add(_star);
        row.Children.Add(_caption);
        Content = row;
        // Keep the existing automation id for keyboard/UI automation clients.
        AutomationProperties.SetAutomationId(this, "AskAiShimmerButton");
        Loaded += (_, _) => UpdateStar();
        IsEnabledChanged += (_, _) => UpdateStar();
    }

    internal void SetLabel(string label, string description)
    {
        _caption.Text = label;
        AutomationProperties.SetName(this, label);
        AutomationProperties.SetHelpText(this, description);
        ToolTipService.SetToolTip(this, description);
    }

    internal static AskAiButton ForDialog(LauncherText text, LauncherDialogTheme theme, bool reduceMotion, bool graphics = false)
    {
        var button = new AskAiButton();
        button.SetLabel(text.Get("aiAskWhale"), text.Get(graphics ? "aiAskGraphicsHint" : "aiAskErrorHint"));
        button.ApplyPalette(theme, new AccessibilitySettings().HighContrast);
        button.SetMotion(!reduceMotion);
        return button;
    }

    internal void ApplyPalette(LauncherDialogTheme theme, bool highContrast)
    {
        LauncherCornerStyle.Apply(this, CornerRadiusProperty, new CornerRadius(4), theme.Rounded);
        _contrast = highContrast;
        if (highContrast)
        {
            _ink.Color = theme.Text;
            ClearValue(BackgroundProperty);
            ClearValue(BorderBrushProperty);
            ClearValue(ForegroundProperty);
            ClearValue(FocusVisualPrimaryBrushProperty);
            foreach (var key in StateBrushes.Keys)
                if (Resources.ContainsKey(key)) Resources.Remove(key);
        }
        else
        {
            // The native template owns focus, disabled states and transitions.
            // Keep the theme brushes alive across live palette changes.
            var accent = LauncherPalette.ReadableAccent(theme.Accent, theme.Surface, theme.Text);
            var fill = LauncherPalette.Mix(accent, theme.Surface, .12);
            bool darkInk = LauncherPalette.Contrast(fill, Colors.Black) >= LauncherPalette.Contrast(fill, Colors.White);
            var ink = darkInk ? Colors.Black : Colors.White;
            var lift = darkInk ? Colors.White : Colors.Black;
            _ink.Color = LauncherPalette.ReadableAccent(LauncherPalette.Mix(ink, fill, .12), fill, ink);
            _hover.Color = LauncherPalette.Mix(fill, lift, .12);
            _pressed.Color = LauncherPalette.Mix(fill, lift, .22);
            _edge.Color = accent;
            Background = new SolidColorBrush(fill);
            BorderBrush = _edge;
            Foreground = _ink;
            FocusVisualPrimaryBrush = new SolidColorBrush(theme.Text);
            foreach (var (key, brush) in StateBrushes) Resources[key] = brush;
        }
        UpdateStar();
    }

    private Dictionary<string, SolidColorBrush> StateBrushes => new()
    {
        ["ButtonBackgroundPointerOver"] = _hover, ["ButtonBackgroundPressed"] = _pressed,
        ["ButtonBorderBrushPointerOver"] = _edge, ["ButtonBorderBrushPressed"] = _edge,
        ["ButtonForegroundPointerOver"] = _ink, ["ButtonForegroundPressed"] = _ink
    };

    internal void SetMotion(bool enabled)
    {
        _motion = enabled && new UISettings().AnimationsEnabled;
        UpdateStar();
    }

    private void UpdateStar()
    {
        _star.Opacity = IsEnabled ? 1 : .45;
        _star.ShowState(_ink, busy: false, animate: IsLoaded && IsEnabled && _motion && !_contrast, succeeded: false);
    }
}
