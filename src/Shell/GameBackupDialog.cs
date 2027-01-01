using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace LauncherVI;

internal static class GameBackupDialog
{
    internal static ContentDialog Create(XamlRoot root, LauncherDialogTheme theme, LauncherText text, bool canRetry = true)
    {
        var dialog = LauncherDialog.Create(root, theme, text.Get("gameExitCloudFailedTitle"),
            LauncherDialog.Scroll(LauncherDialog.Text(text.Get(canRetry ? "gameExitCloudFailedBody" : "gameExitCloudUnavailable"), theme)),
            primaryButtonText: canRetry ? text.Get("gameExitCloudRetry") : null,
            secondaryButtonText: text.Get("gameExitAnyway"),
            closeButtonText: text.Get("gameExitReturn"), defaultButton: ContentDialogButton.Close);
        AutomationProperties.SetAutomationId(dialog, "GameExitCloudFailed");
        return dialog;
    }
}
