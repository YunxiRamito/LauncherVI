using LauncherVI.Engine;
using Microsoft.UI.Xaml.Controls;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private int _cloudPreferenceRevision;
    private bool _cloudSignInPending;
    private CancellationTokenSource? _exitBackup;

    private bool CloudSavesEnabled() => LauncherCloudSaveClient.Capture(_renewal.ForRequestAsync) is not null &&
        CloudSaveConsent.IsEnabled(_settingsSession.Current.Saves.CloudBackupOwner, LauncherAccountClient.CurrentSession.Uid);

    private void RefreshPickerCloud() => SavePickerPanel.SetCloud(CloudSavesEnabled(),
        !ShellMotion || _reduceMotion || _highContrast, _text.Get("savesCloudEnabled"), _text.Get("savesCloudEnabledHint"));

    private bool _pickerCloudBusy;

    private void TogglePickerCloud()
    {
        if (_closed || _pickerCloudBusy || _launchInFlight || GameSettingsSession.IsRunning || !SavePickerPanel.IsOpen) return;
        _ = _modules.Save.RunAsync("saves.preference", TogglePickerCloudAsync);
    }

    private async Task TogglePickerCloudAsync()
    {
        var token = _modules.Save.Token;
        if (_pickerCloudBusy || token.IsCancellationRequested || !SavePickerPanel.IsOpen) return;
        _pickerCloudBusy = true;
        try
        {
            bool enable = !CloudSavesEnabled();
            SavePickerPanel.SetCloudFeedback("");
            if (enable && LauncherCloudSaveClient.Capture(_renewal.ForRequestAsync) is null)
            {
                string? reason = LauncherOnlineStatus.AccountsDisabled ? "accountIpDisabled" :
                    LauncherOnlineStatus.ManualOffline || LauncherOnlineStatus.NetworkToken.IsCancellationRequested ? "contentCheckOffline" :
                    _cloudSignInPending || _signIn is not null ? "accountWaiting" : _account is not null ? "accountUnavailable" : null;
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
                bool Current() => !_closed && !token.IsCancellationRequested && SavePickerPanel.IsOpen &&
                    _account is null && _signIn is null && !GameSettingsSession.IsRunning && !_launchInFlight;
                if (await LauncherDialog.TryShowSerializedAsync(dialog, "saves", Current) != ContentDialogResult.Primary || !Current()) return;
                SavePickerPanel.SetCloudFeedback(_text.Get("accountWaiting"));
            }
            await SetCloudSavesAsync(enable, token);
            if (!_closed && SavePickerPanel.IsOpen && !token.IsCancellationRequested)
            {
                RefreshPickerCloud();
                SavePickerPanel.SetCloudFeedback(CloudSavesEnabled() == enable ? "" :
                    _text.Get(_account is null ? "accountUnavailable" : "savesCloudChoiceFailed"));
            }
        }
        finally { _pickerCloudBusy = false; }
    }

    private async Task SetCloudSavesAsync(bool enabled, CancellationToken token)
    {
        if (_closed || token.IsCancellationRequested || _cloudSignInPending) return;
        long? previous = _settingsSession.Current.Saves.CloudBackupOwner;
        if (enabled && LauncherCloudSaveClient.Capture(_renewal.ForRequestAsync) is null)
        {
            if (LauncherOnlineStatus.AccountsDisabled || LauncherOnlineStatus.ManualOffline ||
                _account is not null || _signIn is not null)
            {
                ShowLauncherNotice("saves.login", _text.Get("savesCloudTitle"), _text.Get(
                    LauncherOnlineStatus.AccountsDisabled ? "accountIpDisabled" : "accountUnavailable"));
                return;
            }
            _cloudSignInPending = true;
            try { await _modules.Account.RunAsync("account.cloud-login", () => SignInAccountAsync(token)); }
            finally { _cloudSignInPending = false; }
            if (_closed || token.IsCancellationRequested || _account is null ||
                _account.Uid != LauncherAccountClient.CurrentSession.Uid ||
                LauncherCloudSaveClient.Capture(_renewal.ForRequestAsync) is null) return;
        }
        long owner = enabled ? LauncherAccountClient.CurrentSession.Uid : 0;
        if (enabled && owner <= 0) return;
        if (CloudSaveConsent.Commit(_settingsSession, previous, owner))
        {
            _cloudPreferenceRevision++;
            _exitBackup?.Cancel();
        }
        else ShowLauncherNotice("saves.preference", _text.Get("savesCloudTitle"), _text.Get("savesCloudChoiceFailed"));
        PreferencesPane.RefreshCloudSaveAccess();
        if (SavePickerPanel.IsOpen) RefreshPickerCloud();
    }

    private async Task AskCloudSavesAsync(CancellationToken token)
    {
        if (!CloudSaveConsent.ShouldAsk(_settingsSession.Current.Saves.CloudBackupOwner) || Root.XamlRoot is not { } root) return;
        using var scope = EnterPreLaunchDialogScope();
        var client = LauncherCloudSaveClient.Capture(_renewal.ForRequestAsync);
        var theme = LauncherDialogTheme.FromPalette(GetShellPalette(), _appearance.WindowStyle == AppearanceWindowStyle.Windows11);
        var dialog = CloudSaveConsent.Create(root, theme, _text, client is not null);
        AttachDialogBackSound(dialog);
        var dispatcher = DispatcherQueue;
        using var registration = token.Register(() => dispatcher.TryEnqueue(() => { if (dialog.IsLoaded) dialog.Hide(); }));
        bool Current() => !_closed && !token.IsCancellationRequested &&
            CloudSaveConsent.ShouldAsk(_settingsSession.Current.Saves.CloudBackupOwner);
        var result = await LauncherDialog.TryShowSerializedAsync(dialog, "saves", Current);
        if (!Current()) return;
        if (result == ContentDialogResult.Secondary) await SetCloudSavesAsync(false, token);
        else if (result == ContentDialogResult.Primary && (client is null || client.IsCurrent))
            await SetCloudSavesAsync(true, token);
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
        LauncherOnlineStatus.Changed += Changed;
        try
        {
            return await LauncherDialog.TryShowSerializedAsync(dialog, "saves", current) == ContentDialogResult.Primary;
        }
        finally
        {
            LauncherOnlineStatus.Changed -= Changed;
            _checkCloudDialog = null;
        }
    }

    private async Task<(CloudBackupSession? Backup, bool Stop)> PrepareCloudSaveAsync(
        string repo, LaunchPlan plan, IDisposable operation, CancellationToken token)
    {
        CloudBackupSession? backup = null;
        bool stop = false;
        await _modules.Save.RunAsync("saves.prepare", async () =>
        {
            await AskCloudSavesAsync(token);
            if (token.IsCancellationRequested || !CloudSavesEnabled() ||
                LauncherCloudSaveClient.Capture(_renewal.ForRequestAsync) is not { } client) return;
            int revision = _cloudPreferenceRevision;
            bool Current() => !token.IsCancellationRequested && !Volatile.Read(ref _closed) &&
                revision == Volatile.Read(ref _cloudPreferenceRevision) && client.IsCurrent;
            async Task<bool> Confirm(CloudSaveConflict conflict)
            {
                bool CanShow() => Current() && LauncherOnlineStatus.Current.Mode != OnlineMode.Offline && CloudSavesEnabled();
                // Module isolation can absorb unexpected exceptions. Once confirmed,
                // require an explicit successful return before launching the game.
                stop = await ConfirmCloudSaveAsync(conflict, CanShow, token);
                return stop;
            }
            var result = await CloudSaveLaunch.PrepareAsync(new(_portOperation, _settingsSession.Read),
                operation, repo, plan, client, Current, Confirm, token);
            stop = result.Stop;
            if (stop || !Current()) return;
            if (result.Run is { } run) backup = new(run, client, revision);
            if (result.Notice is { } key)
                ShowLauncherNotice("saves.compare", _text.Get("savesCloudTitle"), _text.Get(key));
        });
        return (backup, stop);
    }

    private async Task BackupAfterGameAsync(CloudBackupSession backup, StarScoutReportHost? pairedScout)
    {
        using var work = CancellationTokenSource.CreateLinkedTokenSource(_modules.Save.Token);
        _exitBackup?.Cancel();
        _exitBackup = work;
        try
        {
            await backup.UploadLatestAsync(new(_portOperation, _settingsSession.Read),
                () => !_closed && backup.Revision == _cloudPreferenceRevision && CloudSavesEnabled(),
                () => _infoWindowClient.BeginCloudBackup(pairedScout), work.Token);
        }
        finally { if (ReferenceEquals(_exitBackup, work)) _exitBackup = null; }
    }
}
