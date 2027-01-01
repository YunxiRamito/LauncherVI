using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private async Task SignInMultiplayerAsync(CancellationToken token)
    {
        if (_account is not null || _signIn.Busy || _signIn.Restoring || _network.AccountsDisabled || _network.ManualOffline)
        {
            MpError("login");
            return;
        }
        using var request = CancellationTokenSource.CreateLinkedTokenSource(token, _modules.Account.Token);
        await _modules.Account.RunAsync("account.multiplayer", () => SignInAccountAsync(request.Token));
        token.ThrowIfCancellationRequested();
    }

    private async Task<bool> ShowMultiplayerStatusAsync(MultiplayerListing listing,
        MultiplayerApplication state, bool apply, Func<bool> current, CancellationToken token) =>
        await MpDialogAsync("application", AccessBody(listing, state), apply ? "apply" : null,
            current: current, cancellation: token) == ContentDialogResult.Primary;

    private async Task<string[]?> AskMultiplayerAnswersAsync(MultiplayerListing listing, Func<bool> current,
        CancellationToken token)
    {
        if (!current() || Root.XamlRoot is not { } root) return null;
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
        if (await LauncherDialog.TryShowSerializedAsync(dialog, "multiplayer", current, token) != ContentDialogResult.Primary ||
            agree.IsChecked != true || !current()) return null;
        return answers.Select(a => a.Text.Trim()).ToArray();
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
