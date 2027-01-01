using LauncherVI.Engine;
using Microsoft.UI.Xaml.Controls;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private readonly Func<LauncherCloudSaveClient?> _captureCloud;
    private readonly CloudSaveSession _cloud;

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
