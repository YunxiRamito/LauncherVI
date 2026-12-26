using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private void InitializeAvatarMenu()
    {
        UpdateAccountIdentityDescription(_account?.Nickname);
        RefreshAvatarAvailability();
        GreetingSignInItem.Text = _text.Get("accountMenuSignIn");
        GreetingAccountItem.Text = _text.Get("accountMenuOpen");
        GreetingPersonalCenterItem.Text = _text.Get("accountMenuPersonalCenter");
        GreetingSignOutItem.Text = _text.Get("accountMenuSignOut");
    }

    private void RefreshAvatarAvailability()
    {
        bool disabled = LauncherOnlineStatus.AccountsDisabled;
        GreetingSignInItem.IsEnabled = GreetingPersonalCenterItem.IsEnabled = !disabled;
        string label = _text.Get(disabled ? "accountIpDisabled" : "accountMenu");
        var badges = string.Join(" · ", _nicknameRankBadges.Select(badge => badge.Label));
        ToolTipService.SetToolTip(GreetingAvatarButton, badges.Length == 0 ? label : $"{label}\n{badges}");
        AutomationProperties.SetHelpText(GreetingAvatarButton, label);
    }

    private void GreetingAvatarMenu_Opening(object? sender, object args)
    {
        RefreshAvatarAvailability();
        bool signedIn = _account is not null;
        GreetingSignInItem.Visibility = signedIn ? Visibility.Collapsed : Visibility.Visible;
        GreetingAccountItem.Visibility = GreetingPersonalCenterItem.Visibility = GreetingSignOutItem.Visibility =
            signedIn ? Visibility.Visible : Visibility.Collapsed;
    }

    private void GreetingSignInItem_Click(object sender, RoutedEventArgs args)
    {
        OpenAccountAfterAvatarMenu(startSignIn: true);
    }

    private void GreetingAccountItem_Click(object sender, RoutedEventArgs args)
    {
        OpenAccountAfterAvatarMenu(startSignIn: false);
    }

    private void OpenAccountAfterAvatarMenu(bool startSignIn)
    {
        GreetingAvatarMenu.Hide();
        // Let the menu return focus before the settings pane takes keyboard ownership.
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_closed || PreferencesPane.IsOpen)
                return;
            OpenAccountSettings(GreetingAvatarButton);
            if (startSignIn && _account is null && _signIn is null)
                AccountActionRequested(this, EventArgs.Empty);
        });
    }

    private async void GreetingPersonalCenterItem_Click(object sender, RoutedEventArgs args)
    {
        GreetingAvatarMenu.Hide();
        await OpenPersonalCenterAsync();
    }

    private void GreetingSignOutItem_Click(object sender, RoutedEventArgs args)
    {
        GreetingAvatarMenu.Hide();
        if (_account is not null && _signIn is null)
            AccountActionRequested(sender, EventArgs.Empty);
    }
}
