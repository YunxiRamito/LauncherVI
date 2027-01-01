using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace LauncherVI;

public sealed partial class TaskCenterView : UserControl
{
    public TaskCenterView() => InitializeComponent();

    internal void Connect(bool reduceMotion, MenuFlyout speeds, Action openLog, Action manageUpdates)
    {
        if (!reduceMotion) LauncherButtonMotion.AttachFade(EmptyState, milliseconds: 160);
        LimitAction.Flyout = speeds;
        ConsoleAction.Click += (_, _) => openLog();
        UpdatesAction.Click += (_, _) => manageUpdates();
    }

    internal void AddSection(StackPanel section) => Sections.Children.Add(section);
    internal void ScrollToTop() => TaskScroll.ChangeView(null, 0, null, true);
    internal void ShowEmpty(bool empty) => EmptyState.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;

    internal void Localize(LauncherText text)
    {
        TitleLabel.Text = text.Get("taskCenterTitle");
        EmptyLabel.Text = text.Get("taskCenterEmpty");
        ConsoleLabel.Text = text.Get("consoleHeading");
        UpdatesLabel.Text = text.Get("taskCenterUpdates");
        AutomationProperties.SetName(ConsoleAction, ConsoleLabel.Text);
        AutomationProperties.SetName(UpdatesAction, UpdatesLabel.Text);
        ToolTipService.SetToolTip(LimitAction, text.Get("taskCenterLimitHint"));
    }

    internal void SetLimit(LauncherText text, string speed)
    {
        LimitLabel.Text = speed;
        AutomationProperties.SetName(LimitAction, string.Format(text.Get("taskCenterLimit"), speed));
    }

    internal void ApplyPalette(LauncherDialogTheme theme, bool highContrast)
    {
        LauncherCornerStyle.Sweep(Surface, theme.Rounded);
        Illustration.Visibility = highContrast ? Visibility.Collapsed : Visibility.Visible;
        if (highContrast)
        {
            ConsoleAction.ClearValue(Control.ForegroundProperty);
            EmptyLabel.ClearValue(TextBlock.ForegroundProperty);
            Footer.ClearValue(Grid.BackgroundProperty);
            Footer.ClearValue(Grid.BorderBrushProperty);
            return;
        }

        var accent = new SolidColorBrush(theme.Accent);
        ConsoleAction.Foreground = Sparkles.Stroke = accent;
        EmptyLabel.Foreground = new SolidColorBrush(LauncherPalette.Mix(theme.Muted, theme.Text, .45));
        Footer.BorderBrush = new SolidColorBrush(theme.Line);
        Footer.Background = new SolidColorBrush(LauncherPalette.WithAlpha(Microsoft.UI.Colors.Black, theme.IsDark ? (byte)25 : (byte)6));
        var outline = new SolidColorBrush(LauncherPalette.Mix(theme.Muted, theme.ControlAccent, .28));
        ShadowOval.Fill = new SolidColorBrush(Microsoft.UI.Colors.Black);
        TrayBack.Fill = new SolidColorBrush(theme.Surface);
        TrayBack.Stroke = TrayFront.Stroke = outline;
        RearSheet.Fill = new SolidColorBrush(LauncherPalette.Mix(theme.Surface, theme.ControlAccent, .52));
        PaperStart.Color = LauncherPalette.Mix(theme.ControlAccent, Microsoft.UI.Colors.White, .2);
        PaperEnd.Color = LauncherPalette.Mix(theme.ControlAccent, Microsoft.UI.Colors.HotPink, .4);
        CheckMark.Stroke = new SolidColorBrush(theme.OnAccent);
        TrayFront.Fill = new SolidColorBrush(LauncherPalette.Mix(theme.Surface, theme.Muted, .34));
    }
}
