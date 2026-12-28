using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private void SettingsPageShortcut_Click(object sender, RoutedEventArgs args)
    {
        if (sender is not Button button || button.Tag is not string category ||
            PreferencesPane.IsOpen || _launchLoadingScreenOpen)
            return;

        RepositoryPickerPanel.Dismiss();
        SetMainInteractive(false);
        PreferencesPane.Open(button, _reduceMotion, _text.Get, category);
    }
}
