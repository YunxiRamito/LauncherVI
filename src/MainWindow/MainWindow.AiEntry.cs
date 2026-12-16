using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private void UpdateAiEntrySweep()
    {
        bool busy = AiChatDrawer.IsBusy;
        bool animate = !_reduceMotion && !_highContrast && _appearance.MotionEffects == AppearanceMotionEffects.Full;
        var ink = (SolidColorBrush)Root.Resources["BadgeLabelBrush"];
        string status = busy ? _text.Get("aiWorking") : string.Empty;
        foreach (var (button, star) in new[] { (AiTitleButton, TitleStar), (AiAssistantButton, DockStar) })
        {
            AutomationProperties.SetItemStatus(button, status);
            ToolTipService.SetToolTip(button, (_text.Get("aiAssistantButton") + " " + status).TrimEnd());
            star.ShowState(ink, busy, animate && !_closed && button.Visibility == Visibility.Visible,
                AiChatDrawer.LastReplySucceeded);
        }
    }
}
