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
            || _updateDialogOpen || _updateAction is not null) return;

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

        bool withdrawn = false, retry = false;
        CancellationTokenSource? installing = null;
        bool Active() => !withdrawn && !_closed && !_exitRequested && RequiredUpdateBlocking
            && _notices.RequiredUpdate?.Id == notice.Id;
        void Withdraw()
        {
            if (withdrawn) return;
            withdrawn = true;
            installing?.Cancel();
            if (dialog.IsLoaded) dialog.Hide();
        }

        async Task InstallAsync()
        {
            if (!Active() || installing is not null || _updateAction is not null) return;
            using var action = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            installing = action;
            dialog.IsPrimaryButtonEnabled = false;
            dialog.SecondaryButtonText = _text.Get("updateDialogCancel");
            progress.Visibility = Visibility.Visible;
            progress.IsIndeterminate = true;
            status.Text = _text.Get("launcherRequiredUpdateChecking");
            try
            {
                // A revoked policy closes the dialog. A network failure does not authorize a downgrade,
                // and an already signed, staged fix is still installable without reconnecting.
                await ReadNoticesAsync().WaitAsync(action.Token);
                if (!Active() || action.IsCancellationRequested) return;
                if (retry && !LauncherOnlineStatus.ManualOffline)
                    await CheckForUpdatesAsync(interactive: false, verifyRequiredUpdate: true, cancellation: action.Token);
                if (!Active() || action.IsCancellationRequested || _availableUpdate is not { } release) return;
                if (_updateAction is not null || GameOrLaunchActive || LauncherRuntime.PortOperation.IsBusy)
                {
                    status.Text = _text.Get("shaderCleanupBusy");
                    return;
                }

                _updateAction = action;
                versions.Text = Versions(release.Version);
                int last = -1;
                bool launched = await DownloadAndStartUpdateAsync(release, action.Token, (received, total) =>
                {
                    if (total <= 0 || action.IsCancellationRequested) return;
                    int percent = (int)Math.Clamp(received * 100d / total, 0, 100);
                    if (Interlocked.Exchange(ref last, percent) == percent) return;
                    DispatcherQueue.TryEnqueue(() =>
                    {
                        if (!ReferenceEquals(installing, action) || !Active() || _updateHandoffInProgress) return;
                        progress.IsIndeterminate = false;
                        progress.Value = percent;
                        status.Text = string.Format(CultureInfo.CurrentCulture,
                            _text.Get("updateDialogDownloadingFormat"), percent);
                    });
                }, () =>
                {
                    // Preparing the verified package may take longer than the advisory's remaining lifetime.
                    if (!Active()) action.Cancel();
                    action.Token.ThrowIfCancellationRequested();
                    status.Text = _text.Get("updateDialogStartingHelper");
                });
                if (!launched)
                {
                    if (Active()) status.Text = _text.Get("updateFailed");
                    return;
                }
                _updateAction = null;
                dialog.Hide();
                CloseForUpdate();
            }
            catch (OperationCanceledException) when (action.IsCancellationRequested)
            {
                if (Active()) status.Text = string.Empty;
            }
            catch (Updates.UpdateRuntimeChangedException)
            {
                if (Active()) status.Text = _text.Get("updateRequiresReinstall");
            }
            catch (Exception error)
            {
                if (Active())
                {
                    status.Text = _text.Get(error is Updates.UpdateHelperPathTooLongException
                        ? "updateHelperPathTooLong" : "updateFailed");
                    LauncherLog.Write("update", $"紧急更新未完成：{error.GetType().Name}");
                }
            }
            finally
            {
                if (ReferenceEquals(_updateAction, action)) _updateAction = null;
                installing = null;
                if (!Active())
                    Withdraw();
                else if (!_updateHandoffInProgress)
                {
                    retry = true;
                    progress.Visibility = Visibility.Collapsed;
                    dialog.IsPrimaryButtonEnabled = true;
                    dialog.PrimaryButtonText = _text.Get("launcherRequiredUpdateRetry");
                    dialog.SecondaryButtonText = _text.Get("trayCloseExit");
                }
            }
        }

        dialog.Opened += (_, _) => { if (!Active()) dialog.Hide(); };
        dialog.PrimaryButtonClick += (sender, args) =>
        {
            args.Cancel = true;
            _ = StartupStepAsync("required-update-install", InstallAsync());
        };
        dialog.SecondaryButtonClick += (_, args) =>
        {
            if (installing is null) return;
            args.Cancel = true;
            installing.Cancel();
        };
        dialog.Closing += (_, args) =>
        {
            // Escape/back cannot enter the app or accidentally quit it. An explicit quit uses the normal exit path.
            if (Active() && !_updateHandoffInProgress && args.Result == ContentDialogResult.None)
            {
                args.Cancel = true;
                installing?.Cancel();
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
                () => Active() && CanPresentNotice() && _updateAction is null);
            if (result == ContentDialogResult.Secondary && Active()) RequestExit(warnedAboutTasks: false);
        }
        finally
        {
            _updateDialogOpen = false;
            _requiredDialogId = null;
            _withdrawRequiredDialog = null;
            _noticeDisplayAt = DateTimeOffset.UtcNow.AddSeconds(1);
            if (!_closed && !_exitRequested && !RequiredUpdateBlocking) ResumeSilentUpdate();
        }
    }
}
