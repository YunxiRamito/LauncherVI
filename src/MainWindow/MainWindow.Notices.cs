using System.Globalization;
using System.IO;
using LauncherVI.Engine;
using LauncherVI.Updates;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Animation;

namespace LauncherVI;

public sealed partial class MainWindow
{
    // The notice feed is deliberately not cached on disk. Only locally acknowledged IDs survive a restart.
    private readonly NoticeSession _noticeSession = new(LauncherBuildInfo.Version, TimeProvider.System);
    private LauncherNotices _notices => _noticeSession.Feed;
    private readonly NoticeHistory _noticeHistory;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _noticeTimer;
    private DateTimeOffset _noticeDisplayAt;
    private readonly LaunchAdmission _admission = new();
    private Func<string, bool>? RequiredReleaseFilter =>
        CurrentNotice(_notices.RequiredUpdate) is { } notice ? notice.AcceptsRelease : null;
    private LauncherNotice? _barNotice;
    private Storyboard? _barMotion;
    private ContentDialog? _announcementDialog;
    private Action? _withdrawRequiredDialog;
    private string? _requiredDialogId;

    private LauncherNotice? CurrentNotice(LauncherNotice? notice) =>
        _noticeSession.Current(notice);

    // A notice can require an update but it cannot pick an installer, re-enable a rolled-back
    // release or promote an old staged download into a mandatory update.
    private bool RequiredUpdateBlocking => _noticeSession.Blocking(
        _updateSelection.ConfirmedVersion,
        _updateBlockedByRollback);

    private void InitializeLauncherNotices()
    {
        _ = _modules.Update.RunAsync("notice-history", async () =>
        {
            await _noticeHistory.LoadAsync(_modules.Update.Token);
            ProcessNotices();
        });
        LauncherAnnouncementBar.Closing += (sender, args) =>
        {
            if (args.Reason != InfoBarCloseReason.CloseButton || _barNotice is not { } notice) return;
            args.Cancel = true;
            AcknowledgeNotice(notice.Id);
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!_closed && _barNotice?.Id == notice.Id) SetAnnouncementBar(null);
            });
        };
        LauncherAnnouncementBar.SizeChanged += (_, _) => UpdateLayoutWidth(ScaledContent.Width);
        LauncherAnnouncementDetails.Click += (_, _) =>
        {
            if (_barNotice is { } notice && _announcementDialog is null && !RequiredUpdateBlocking)
                _ = _modules.Update.RunAsync("notice-details", () => ShowAnnouncementAsync(notice));
        };
        // Keep local expiry active on the slower game timer. ProcessNotices gates network work separately.
        var timer = _noticeTimer = DispatcherQueue.CreateTimer();
        timer.Interval = _onlineStatusTimer.Interval;
        void Tick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args) =>
            _modules.Update.TryRun("notice.tick", () =>
            {
                ProcessNotices();
#if MODULE_FAULT_TESTS
                LauncherLog.Write("modules", "notice.tick received");
#endif
            });
        timer.Tick += Tick;
        _modules.Update.OnClose("notice.timer", () =>
        {
            timer.Tick -= Tick;
            timer.Stop();
            _noticeTimer = null;
        });
        timer.Start();
        ProcessNotices();
    }

    private void ProcessNotices()
    {
        if (_closed || _exitRequested || _updateHandoffInProgress) return;
        if (_requiredDialogId is { } id && (id != _notices.RequiredUpdate?.Id || !RequiredUpdateBlocking))
            _withdrawRequiredDialog?.Invoke();
        if (_announcementDialog?.IsLoaded == true && CurrentNotice(_notices.Announcement) is null)
            _announcementDialog.Hide();
        if (_barNotice is not null && (CurrentNotice(_notices.Announcement)?.Id != _barNotice.Id || RequiredUpdateBlocking))
            SetAnnouncementBar(null);
        _ = _modules.Update.RunAsync("launcher-notices", () => _noticeSession.TickAsync(
            _network.ManualOffline, GameOrLaunchActive || _launchLoadingScreenOpen,
            _hiddenInTray || _startupHomePending || _themePlaybackHidesCaption || IsWindowMinimized(),
            _barNotice is not null || _announcementDialog is not null, _noticeHistory.Contains,
            CheckNoticePolicyAsync, PresentNotices, _modules.Update.Token));
    }

    // A launch from the tray can beat the first visible page. Share the in-flight check with the
    // periodic refresh and keep all native dialogs out of the network/verification path.
    private bool NoticesOnline() => !_closed && !_exitRequested && !_updateHandoffInProgress && !_network.ManualOffline;

    private Task CheckNoticePolicyAsync(bool refresh) =>
        _noticeSession.CheckAsync(refresh, ReadNoticesAsync,
            () => new(NoticesOnline() && !RequiredUpdateBlocking && _updateStartup.Configured,
                _backgroundDownload.Busy, _startupUpdate.Restoring || _updateOperation.Automatic,
                _updateOperation.Busy || _updateDialogOpen),
            () => CancelBackgroundDownload(), () => CheckForUpdatesAsync(interactive: false, verifyRequiredUpdate: true),
            _modules.Update.Token);

    private Task RefreshLaunchNoticesAsync() => NoticesOnline()
        ? CheckNoticePolicyAsync(_noticeSession.RefreshDue(false)) : Task.CompletedTask;

    private void PresentNotices()
    {
        if (_closed || _exitRequested || _updateHandoffInProgress || GameOrLaunchActive || _admission.Waiting ||
            _hiddenInTray || _startupHomePending || _themePlaybackHidesCaption || IsWindowMinimized() ||
            _launchLoadingScreenOpen) return;
        if (CurrentNotice(_notices.RequiredUpdate) is { } required)
        {
            if (RequiredUpdateBlocking)
            {
                SetAnnouncementBar(null);
                if (_announcementDialog?.IsLoaded == true) _announcementDialog.Hide();
                if (!_updateOperation.Busy && !_updateDialogOpen && CanPresentNotice())
                    _ = _modules.Update.RunAsync("required-update", () => ShowRequiredUpdateAsync(required));
                return;
            }
        }
        var announcement = CurrentNotice(_notices.Announcement);
        if (announcement is null || !_noticeHistory.Loaded || _noticeHistory.Contains(announcement.Id)) return;
        if (announcement.Kind == LauncherNoticeKind.Home)
            SetAnnouncementBar(announcement);
        else if (_visiblePage == ShellPage.Home && !MainInteractionBlocked && _announcementDialog is null
            && !_updateDialogOpen && CanPresentNotice())
            _ = _modules.Update.RunAsync("announcement", () => ShowAnnouncementAsync(announcement));
    }

    private bool CanPresentNotice(bool manual = false) =>
        !_closed && !_exitRequested && !_updateHandoffInProgress && !GameOrLaunchActive && !_hiddenInTray
        && !_startupHomePending && !_launchLoadingScreenOpen && !_themePlaybackHidesCaption && !IsWindowMinimized()
        && (manual || DateTimeOffset.UtcNow >= _noticeDisplayAt) && ShellOwnsShortcut(presentingNotice: true);

    private Task<bool> ReadNoticesAsync() => _noticeSession.ReadAsync(
        token => _fetchNotices(_network, token),
        NoticesOnline, (requiredChanged, announcementChanged) =>
        {
            if (requiredChanged) _updateSelection.WithdrawConfirmation();
            if (announcementChanged && _announcementDialog?.IsLoaded == true) _announcementDialog.Hide();
            if (_requiredDialogId != null && !RequiredUpdateBlocking) _withdrawRequiredDialog?.Invoke();
        }, error => LauncherLog.Write("notices", $"公告读取失败：{error.GetType().Name}"), _modules.Update.Token);

    private void AcknowledgeNotice(string id) =>
        _ = _modules.Update.RunAsync("notice-acknowledge", () => _noticeHistory.AcknowledgeAsync(id, _modules.Update.Token));

    private void LocalizeAnnouncementBar()
    {
        LauncherAnnouncementDetails.Content = _text.Get("launcherNoticeDetails");
        if (_barNotice is not { } notice) return;
        var copy = notice.Localize(_text.Language);
        var title = new StringInfo(copy.Title);
        LauncherAnnouncementBar.Title = title.LengthInTextElements <= 36 ? copy.Title : title.SubstringByTextElements(0, 35) + "…";
        LauncherAnnouncementBar.Message = copy.Title.Length + copy.Text.Length <= 38 && !copy.Text.Contains('\n')
            ? copy.Text : string.Empty;
        AutomationProperties.SetName(LauncherAnnouncementBar, copy.Title);
        ToolTipService.SetToolTip(LauncherAnnouncementBar, copy.Title);
    }

    private void SetAnnouncementBar(LauncherNotice? notice)
    {
        if (_barNotice?.Id == notice?.Id) return;
        _barNotice = notice;
        _barMotion?.Stop();
        _barMotion = null;
        bool show = notice is not null;
        LauncherAnnouncementBar.IsEnabled = show && !MainInteractionBlocked && _visiblePage == ShellPage.Home;
        if (show)
        {
            LocalizeAnnouncementBar();
            LauncherAnnouncementBar.Visibility = Visibility.Visible;
            LauncherAnnouncementBar.IsOpen = true;
        }
        void Finish()
        {
            LauncherAnnouncementBar.Opacity = 1;
            LauncherAnnouncementBar.IsOpen = show;
            LauncherAnnouncementBar.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            UpdateLayoutWidth(ScaledContent.Width);
            UpdateFocusTargets();
        }
        if (!ShellMotion || !LauncherAnnouncementBar.IsOpen) { Finish(); return; }
        var motion = _barMotion = new Storyboard();
        ShellTween(motion, LauncherAnnouncementBar, "Opacity", show ? 0 : 1, show ? 1 : 0, show ? 167 : 100);
        motion.Completed += (_, _) =>
        {
            if (!ReferenceEquals(_barMotion, motion)) return;
            _barMotion = null;
            motion.Stop();
            if (!_closed) Finish();
        };
        motion.Begin();
    }

    private async Task ShowAnnouncementAsync(LauncherNotice notice)
    {
        if (Root.XamlRoot is not { } root || _announcementDialog is not null) return;
        var copy = notice.Localize(_text.Language);
        var theme = LauncherDialogTheme.FromPalette(GetShellPalette(), _appearance.WindowStyle == AppearanceWindowStyle.Windows11);
        var body = new StackPanel { Spacing = 8 };
        body.Children.Add(LauncherDialog.Text(copy.Title, theme, fontSize: 16));
        body.Children.Add(LauncherDialog.Text(copy.Text, theme, fontSize: 14));
        var dialog = _announcementDialog = LauncherDialog.Create(root, theme, _text.Get("launcherNoticeTitle"),
            LauncherDialog.Scroll(body), closeButtonText: _text.Get("close"), defaultButton: ContentDialogButton.Close);
        AutomationProperties.SetAutomationId(dialog, "LauncherAnnouncementDialog");
        AttachDialogBackSound(dialog);
        // Mark only a successfully opened automatic popup. Opening the banner never dismisses it.
        if (notice.Kind == LauncherNoticeKind.Popup) dialog.Opened += (_, _) => AcknowledgeNotice(notice.Id);
        try
        {
            await LauncherDialog.TryShowSerializedAsync(dialog, "notices", () =>
                CanPresentNotice(manual: notice.Kind == LauncherNoticeKind.Home) && !RequiredUpdateBlocking && _visiblePage == ShellPage.Home
                && !MainInteractionBlocked && CurrentNotice(_notices.Announcement)?.Id == notice.Id);
        }
        finally
        {
            _announcementDialog = null;
            _noticeDisplayAt = DateTimeOffset.UtcNow.AddSeconds(3);
        }
    }
}
