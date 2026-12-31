using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private async Task SignInMultiplayerAsync(CancellationToken token)
    {
        if (_account is not null || _signIn is not null || LauncherOnlineStatus.AccountsDisabled)
        {
            MpError("login");
            return;
        }
        await _modules.Account.RunAsync("account.multiplayer", AccountActionAsync);
        token.ThrowIfCancellationRequested();
    }

    private async Task<bool> ShowAccessAsync(MultiplayerListing listing, CancellationToken token, bool joining = false)
    {
        token.ThrowIfCancellationRequested();
        if (LauncherAccountClient.CurrentAccessToken is null)
        {
            await SignInMultiplayerAsync(token);
            if (LauncherAccountClient.CurrentAccessToken is null) return false;
        }
        string accountToken = MultiplayerClient.AccountToken();
        var state = await MultiplayerClient.ApplicationAsync(listing, null, accountToken, token);
        token.ThrowIfCancellationRequested();
        if (joining && state.Status == "approved") return true;
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        string body = AccessBody(listing, state);
        bool apply = listing.AcceptApplications && state.CanApply(now);
        if (await MpDialogAsync("application", body, apply ? "apply" : null) != ContentDialogResult.Primary ||
            !apply || Root.XamlRoot is not { } root) return false;
        token.ThrowIfCancellationRequested();
        var theme = MpTheme;
        var content = new StackPanel { Spacing = 12 };
        content.Children.Add(LauncherDialog.Text(MpLocal(listing.Rules), theme));
        var answers = new List<TextBox>();
        foreach (string question in listing.Questions ?? [])
        {
            var field = new TextBox { Header = MultiplayerListing.SafeText(question), TextWrapping = TextWrapping.Wrap,
                MaxLength = 1000, AcceptsReturn = true, MinHeight = 64 };
            AutomationProperties.SetAutomationId(field, "MultiplayerAnswer" + answers.Count);
            content.Children.Add(field);
            answers.Add(field);
        }
        var agree = new CheckBox { Content = new TextBlock { Text = MpText("agree"), TextWrapping = TextWrapping.Wrap } };
        AutomationProperties.SetAutomationId(agree, "MultiplayerAcceptRules");
        AutomationProperties.SetName(agree, MpText("agree"));
        content.Children.Add(agree);
        var dialog = LauncherDialog.Create(root, theme, MpText("apply"), LauncherDialog.Scroll(content), primaryButtonText: MpText("submit"),
            closeButtonText: _text.Get("cancel"), defaultButton: ContentDialogButton.None, useNativeTitle: true);
        dialog.IsPrimaryButtonEnabled = false;
        void Update() => dialog.IsPrimaryButtonEnabled = agree.IsChecked == true &&
            answers.All(item => !string.IsNullOrWhiteSpace(item.Text));
        foreach (var field in answers) field.TextChanged += (_, _) => Update();
        agree.Checked += (_, _) => Update();
        agree.Unchecked += (_, _) => Update();
        if (await LauncherDialog.ShowSerializedAsync(dialog, "multiplayer") != ContentDialogResult.Primary ||
            agree.IsChecked != true) return false;
        token.ThrowIfCancellationRequested();
        var result = await MultiplayerClient.ApplicationAsync(listing, answers.Select(a => a.Text.Trim()).ToArray(),
            accountToken, token);
        token.ThrowIfCancellationRequested();
        await MpDialogAsync("application", AccessBody(listing, result));
        return false;
    }

    private string AccessBody(MultiplayerListing listing, MultiplayerApplication application)
    {
        var lines = new List<string> { MpLocal(listing.Name), MpText(application.Status) };
        if (!listing.AcceptApplications && application.CanApply(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()))
            lines.Add(MpText("applicationsClosed"));
        if (!string.IsNullOrWhiteSpace(application.Reason)) lines.Add(MultiplayerListing.SafeText(application.Reason));
        if (application.ReapplyAt is > 0 and < 253402300799999L && application.ReapplyAt.Value > DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
            lines.Add(MpText("reapply") + " " + DateTimeOffset.FromUnixTimeMilliseconds(application.ReapplyAt.Value).ToLocalTime().ToString("g"));
        if (application.ExpiresAt is > 0 and < 253402300799999L)
            lines.Add(MpText("expires") + " " + DateTimeOffset.FromUnixTimeMilliseconds(application.ExpiresAt.Value).ToLocalTime().ToString("g"));
        return string.Join("\n\n", lines);
    }
}
