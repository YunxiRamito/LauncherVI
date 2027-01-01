using System.Globalization;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace LauncherVI;

public sealed partial class MainWindow
{
    // This native system dialog stays outside page/skin controls. It offers neither postponement nor a skip tag.
    private async Task ShowRequiredUpdateAsync(LauncherNotice notice)
    {
        if (Root.XamlRoot is not { } root || !RequiredUpdateBlocking || _availableUpdate is not { } initial
            || _updateDialogOpen || _updateOperation.Busy) return;

        var theme = LauncherDialogTheme.FromPalette(GetShellPalette(), _appearance.WindowStyle == AppearanceWindowStyle.Windows11);
        // A queued or withdrawn advisory must not discard an unsaved layout. The modal owns input.
        if (SkinEditorOpen) CancelSkinGesture();
        var copy = notice.Localize(_text.Language);
        var body = new StackPanel { Spacing = 8 };
        string Versions(string version) => string.Format(CultureInfo.CurrentCulture,
            _text.Get("updateDialogVersionsFormat"), LauncherBuildInfo.DisplayVersion, version);
        var versions = LauncherDialog.Text(Versions(initial.Version), theme);
        body.Children.Add(versions);
        body.Children.Add(LauncherDialog.Text(_text.Get("launcherRequiredUpdateReason"), theme, fontSize: 14));
        body.Children.Add(LauncherDialog.Text(copy.Title, theme, fontSize: 16));
        body.Children.Add(LauncherDialog.Text(copy.Text, theme, fontSize: 14));
        var status = LauncherDialog.Text(string.Empty, theme);
        AutomationProperties.SetLiveSetting(status, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        var progress = new ProgressBar { Minimum = 0, Maximum = 100, Visibility = Visibility.Collapsed };
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(LauncherDialog.Scroll(body, maxHeight: 232));
        panel.Children.Add(progress);
        panel.Children.Add(status);
        var dialog = LauncherDialog.Create(root, theme, _text.Get("launcherRequiredUpdateTitle"), panel,
            primaryButtonText: _text.Get("updateDialogInstall"), secondaryButtonText: _text.Get("trayCloseExit"),
            defaultButton: ContentDialogButton.None);
        AutomationProperties.SetAutomationId(dialog, "LauncherRequiredUpdateDialog");
        AttachDialogBackSound(dialog);

        var session = new RequiredUpdateSession(_updateOperation, _modules.Update.Token,
            () => !_closed && !_exitRequested && RequiredUpdateBlocking && _notices.RequiredUpdate?.Id == notice.Id,
            () => _availableUpdate);
        void Withdraw()
        {
            session.Close();
            if (dialog.IsLoaded) dialog.Hide();
        }

        async Task InstallAsync()
        {
            await session.RunAsync(() =>
            {
                dialog.IsPrimaryButtonEnabled = false;
                dialog.SecondaryButtonText = _text.Get("updateDialogCancel");
                progress.Visibility = Visibility.Visible;
                progress.IsIndeterminate = true;
                status.Text = _text.Get("launcherRequiredUpdateChecking");
            }, ReadNoticesAsync, () => _network.ManualOffline,
                token => CheckForUpdatesAsync(interactive: false, verifyRequiredUpdate: true, cancellation: token),
                () => GameOrLaunchActive || _portOperation.IsBusy,
                (release, token, report, starting) =>
                {
                    versions.Text = Versions(release.Version);
                    return DownloadAndStartUpdateAsync(release, token, report, starting);
                }, percent =>
                {
                    progress.IsIndeterminate = false;
                    progress.Value = percent;
                    status.Text = string.Format(CultureInfo.CurrentCulture,
                        _text.Get("updateDialogDownloadingFormat"), percent);
                }, key => status.Text = key.Length == 0 ? string.Empty : _text.Get(key), () =>
                {
                    progress.Visibility = Visibility.Collapsed;
                    dialog.IsPrimaryButtonEnabled = true;
                    dialog.PrimaryButtonText = _text.Get("launcherRequiredUpdateRetry");
                    dialog.SecondaryButtonText = _text.Get("trayCloseExit");
                }, () =>
                {
                    try { dialog.Hide(); }
                    finally { CloseForUpdate(); }
                }, error => LauncherLog.Write("update", $"紧急更新未完成：{error.GetType().Name}"));
            if (!session.Active() && !_updateHandoffInProgress) Withdraw();
        }

        dialog.Opened += (_, _) => { if (!session.Active()) dialog.Hide(); };
        dialog.PrimaryButtonClick += (sender, args) =>
        {
            args.Cancel = true;
            _ = _modules.Update.RunAsync("required-update-install", () => InstallAsync());
        };
        dialog.SecondaryButtonClick += (_, args) =>
        {
            if (!session.Busy) return;
            args.Cancel = true;
            session.Cancel();
        };
        dialog.Closing += (_, args) =>
        {
            // Escape/back cannot enter the app or accidentally quit it. An explicit quit uses the normal exit path.
            if (session.Active() && !_updateHandoffInProgress && args.Result == ContentDialogResult.None)
            {
                args.Cancel = true;
                session.Cancel();
            }
        };

        _requiredDialogId = notice.Id;
        _withdrawRequiredDialog = Withdraw;
        _updateDialogOpen = true;
        try
        {
            CancelBackgroundDownload();
            InvalidatePreparedUpdate();
            var result = await LauncherDialog.TryShowSerializedAsync(dialog, "required-update",
                () => session.Active() && CanPresentNotice() && !_updateOperation.Busy);
            if (result == ContentDialogResult.Secondary && session.Active()) RequestExit(warnedAboutTasks: false);
        }
        finally
        {
            session.Close();
            _updateDialogOpen = false;
            _requiredDialogId = null;
            _withdrawRequiredDialog = null;
            _noticeDisplayAt = DateTimeOffset.UtcNow.AddSeconds(1);
            if (!_closed && !_exitRequested && !RequiredUpdateBlocking) ResumeSilentUpdate();
        }
    }
}
