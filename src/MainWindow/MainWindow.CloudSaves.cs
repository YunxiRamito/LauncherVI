using LauncherVI.Engine;
using Microsoft.UI.Xaml.Controls;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private readonly Func<LauncherCloudSaveClient?> _captureCloud;
    private readonly CloudSaveSession _cloud;

    private bool LocalOnlyPicker => LauncherSaves.IsCnf(SelectedRepository);

    private void RefreshPickerCloud() => SavePickerPanel.SetCloud(!LocalOnlyPicker && _cloud.Enabled(),
        !ShellMotion || _reduceMotion || _highContrast, _text.Get("savesCloudEnabled"), _text.Get("savesCloudEnabledHint"),
        available: !LocalOnlyPicker);

    private bool _pickerCloudBusy;

    private void TogglePickerCloud()
    {
        if (_closed || LocalOnlyPicker || _pickerCloudBusy || _launchInFlight || _settingsSession.Game.IsRunning || !SavePickerPanel.IsOpen) return;
        _ = _modules.Save.RunAsync("saves.preference", TogglePickerCloudAsync);
    }

    private async Task TogglePickerCloudAsync()
    {
        var token = _modules.Save.Token;
        if (_pickerCloudBusy || token.IsCancellationRequested || !SavePickerPanel.IsOpen || LocalOnlyPicker) return;
        _pickerCloudBusy = true;
        try
        {
            bool enable = !_cloud.Enabled();
            SavePickerPanel.SetCloudFeedback("");
            if (enable && _captureCloud() is null)
            {
                string? reason = _network.AccountsDisabled ? "accountIpDisabled" :
                    _network.ManualOffline || _network.NetworkToken.IsCancellationRequested ? "contentCheckOffline" :
                    _cloud.SigningIn || _signIn.Busy ? "accountWaiting" : _account is not null ? "accountUnavailable" : null;
                if (reason is not null)
                {
                    SavePickerPanel.SetCloudFeedback(_text.Get(reason));
                    return;
                }
                if (Root.XamlRoot is not { } root) return;
                var theme = LauncherDialogTheme.FromPalette(GetShellPalette(), _appearance.WindowStyle == AppearanceWindowStyle.Windows11);
                var dialog = LauncherDialog.Create(root, theme, _text.Get("savesCloudTitle"),
                    LauncherDialog.Scroll(LauncherDialog.Text(_text.Get("savesCloudAskBody"), theme)),
                    primaryButtonText: _text.Get("savesCloudSignInEnable"), closeButtonText: _text.Get("cancel"),
                    defaultButton: ContentDialogButton.Close);
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(dialog, "HomeSaveCloudConsent");
                AttachDialogBackSound(dialog);
                bool Current() => !_closed && !token.IsCancellationRequested && SavePickerPanel.IsOpen && !LocalOnlyPicker &&
                    _account is null && !_signIn.Busy && !_settingsSession.Game.IsRunning && !_launchInFlight;
                if (await LauncherDialog.TryShowSerializedAsync(dialog, "saves", Current, cancellation: token) != ContentDialogResult.Primary || !Current()) return;
                SavePickerPanel.SetCloudFeedback(_text.Get("accountWaiting"));
            }
            await _cloud.SetAsync(enable, token);
            if (!_closed && SavePickerPanel.IsOpen && !token.IsCancellationRequested && !LocalOnlyPicker)
            {
                RefreshPickerCloud();
                SavePickerPanel.SetCloudFeedback(_cloud.Enabled() == enable ? "" :
                    _text.Get(_account is null ? "accountUnavailable" : "savesCloudChoiceFailed"));
            }
        }
        finally { _pickerCloudBusy = false; }
    }

    private async Task<long?> CloudLoginAsync(CancellationToken token)
    {
        if (_network.AccountsDisabled || _network.ManualOffline || _account is not null || _signIn.Busy)
        {
            ShowLauncherNotice("saves.login", _text.Get("savesCloudTitle"), _text.Get(
                _network.AccountsDisabled ? "accountIpDisabled" : "accountUnavailable"));
            return null;
        }
        await _modules.Account.RunAsync("account.cloud-login", () => SignInAccountAsync(token));
        return _identity.DisplayedUid(_account);
    }

    private async Task AskCloudSavesAsync(CancellationToken token)
    {
        if (!_cloud.ShouldAsk || Root.XamlRoot is not { } root) return;
        using var scope = EnterPreLaunchDialogScope();
        var client = _captureCloud();
        var theme = LauncherDialogTheme.FromPalette(GetShellPalette(), _appearance.WindowStyle == AppearanceWindowStyle.Windows11);
        var dialog = CloudSaveConsent.Create(root, theme, _text, client is not null);
        AttachDialogBackSound(dialog);
        var dispatcher = DispatcherQueue;
        using var registration = token.Register(() => dispatcher.TryEnqueue(() => { if (dialog.IsLoaded) dialog.Hide(); }));
        bool Current() => !_closed && !token.IsCancellationRequested &&
            _cloud.ShouldAsk;
        var result = await LauncherDialog.TryShowSerializedAsync(dialog, "saves", Current);
        if (!Current()) return;
        if (result == ContentDialogResult.Secondary) await _cloud.SetAsync(false, token);
        else if (result == ContentDialogResult.Primary && (client is null || client.IsCurrent))
            await _cloud.SetAsync(true, token);
    }

    private Action? _checkCloudDialog;

    private async Task<bool> ConfirmCloudSaveAsync(CloudSaveConflict conflict, Func<bool> current, CancellationToken token)
    {
        if (!current() || Root.XamlRoot is not { } root) return false;
        using var scope = EnterPreLaunchDialogScope();
        var theme = LauncherDialogTheme.FromPalette(GetShellPalette(), _appearance.WindowStyle == AppearanceWindowStyle.Windows11);
        var dialog = CloudSaveConsent.CreateConflict(root, theme, _text, conflict);
        AttachDialogBackSound(dialog);
        var dispatcher = DispatcherQueue;
        void Check() { if (dialog.IsLoaded && !current()) dialog.Hide(); }
        void Changed() => dispatcher.TryEnqueue(Check);
        dialog.Opened += (_, _) => Check();
        using var registration = token.Register(Changed);
        _checkCloudDialog = Check;
        try
        {
            return await LauncherDialog.TryShowSerializedAsync(dialog, "saves", current) == ContentDialogResult.Primary;
        }
        finally
        {
            _checkCloudDialog = null;
        }
    }
}
