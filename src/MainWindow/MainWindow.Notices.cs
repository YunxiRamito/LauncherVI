using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Security;
using System.Text.Json;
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
    private LauncherNotices _notices = new(null, null);
    private readonly List<string> _acknowledgedNotices = [];
    private bool _noticeHistoryLoaded;
    private bool _noticeTickBusy;
    private DateTimeOffset _noticeRefreshAt, _noticeVerifyAt, _noticeDisplayAt;
    private Task<bool>? _noticeRead;
    private Task? _noticePolicyCheck;
    private bool _waitingForNoticePolicy;
    private Func<string, bool>? RequiredReleaseFilter =>
        CurrentNotice(_notices.RequiredUpdate) is { } notice ? notice.AcceptsRelease : null;
    private UpdateRelease? _lastVerifiedManifest;
    private LauncherNotice? _barNotice;
    private Storyboard? _barMotion;
    private ContentDialog? _announcementDialog;
    private Action? _withdrawRequiredDialog;
    private string? _requiredDialogId;

    private static string NoticeHistoryPath => Path.Combine(LauncherPaths.DataDir, "launcher-notices.seen");

    private LauncherNotice? CurrentNotice(LauncherNotice? notice) =>
        notice?.AppliesTo(LauncherBuildInfo.Version, DateTimeOffset.UtcNow) == true ? notice : null;

    // A notice can require an update but it cannot pick an installer, re-enable a rolled-back
    // release or promote an old staged download into a mandatory update.
    private bool RequiredUpdateBlocking => _notices.RequiresUpdate(LauncherBuildInfo.Version,
        ReferenceEquals(_lastVerifiedManifest, _availableUpdate) ? _availableUpdate?.Version : null,
        _updateBlockedByRollback, DateTimeOffset.UtcNow);

    private void InitializeLauncherNotices()
    {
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
                _ = StartupStepAsync("notice-details", ShowAnnouncementAsync(notice));
        };
        // Reuse the shell's existing tick, already suspended by disposal. Usually only the deadline is checked.
        _onlineStatusTimer.Tick += (_, _) =>
        {
            if (!GameSettingsSession.IsRunning) ProcessNotices();
        };
        ProcessNotices();
    }

    private void ProcessNotices()
    {
        if (_closed || _exitRequested || _updateHandoffInProgress) return;
        var now = DateTimeOffset.UtcNow;
        if (_requiredDialogId is { } id && (id != _notices.RequiredUpdate?.Id || !RequiredUpdateBlocking))
            _withdrawRequiredDialog?.Invoke();
        if (_announcementDialog?.IsLoaded == true && CurrentNotice(_notices.Announcement) is null)
            _announcementDialog.Hide();
        if (_barNotice is not null && (CurrentNotice(_notices.Announcement)?.Id != _barNotice.Id || RequiredUpdateBlocking))
            SetAnnouncementBar(null);
        if (_noticeTickBusy) return;
        if (LauncherOnlineStatus.ManualOffline) _noticeRefreshAt = DateTimeOffset.MinValue;
        bool refresh = now >= _noticeRefreshAt && !LauncherOnlineStatus.ManualOffline;
        if (!refresh && _notices.RequiredUpdate is null &&
            (_notices.Announcement is null || _barNotice is not null || _announcementDialog is not null ||
                _acknowledgedNotices.Contains(_notices.Announcement.Id))) return;
        if (GameOrLaunchActive || _launchLoadingScreenOpen ||
            (!refresh && (_hiddenInTray || _startupHomePending || _themePlaybackHidesCaption || IsWindowMinimized())))
            return;

        _noticeTickBusy = true;
        _ = StartupStepAsync("launcher-notices", AdvanceNoticesAsync(refresh));
    }

    // A launch from the tray can beat the first visible page. Share the in-flight check with the
    // periodic refresh and keep all native dialogs out of the network/verification path.
    private Task CheckNoticePolicyAsync(bool refresh) =>
        _noticePolicyCheck is { IsCompleted: false } pending ? pending :
        _noticePolicyCheck = CheckNoticePolicyCoreAsync(refresh);

    private async Task CheckNoticePolicyCoreAsync(bool refresh)
    {
        if (refresh) await ReadNoticesAsync();
        if (_closed || _exitRequested || _updateHandoffInProgress || LauncherOnlineStatus.ManualOffline ||
            RequiredReleaseFilter is null || RequiredUpdateBlocking || _updateFeed is null ||
            DateTimeOffset.UtcNow < _noticeVerifyAt) return;

        // A startup check or a prior silent download might already own the update coordinator.
        // Let the normal check settle before deciding if a filtered pass is still needed.
        if (_backgroundDownloadActive && !RequiredUpdateBlocking) CancelBackgroundDownload();
        for (var i = 0; i < 40 && (_loadingStagedUpdate || _automaticCheck is not null || _backgroundDownloadActive); i++)
        {
            if (_closed || _exitRequested || RequiredUpdateBlocking || RequiredReleaseFilter is null) return;
            await Task.Delay(50);
        }
        if (_closed || _exitRequested || _loadingStagedUpdate || _updateAction is not null ||
            _backgroundDownloadActive || _updateDialogOpen || RequiredUpdateBlocking || RequiredReleaseFilter is null) return;
        _noticeVerifyAt = DateTimeOffset.UtcNow.AddMinutes(2);
        await CheckForUpdatesAsync(interactive: false, verifyRequiredUpdate: true);
    }

    private async Task<bool> LaunchAllowedByNoticesAsync()
    {
        if (_waitingForNoticePolicy || RequiredUpdateBlocking) return false;
        if (LauncherOnlineStatus.ManualOffline) return true;
        var now = DateTimeOffset.UtcNow;
        bool refresh = now >= _noticeRefreshAt;
        if (!refresh && _noticePolicyCheck is not { IsCompleted: false } &&
            (RequiredReleaseFilter is null || now < _noticeVerifyAt)) return true;
        _waitingForNoticePolicy = true;
        try
        {
            var check = CheckNoticePolicyAsync(refresh);
            // Do not turn a slow or offline website into an indefinite game-launch gate.
            await check.WaitAsync(TimeSpan.FromSeconds(3), _lifetime.Token);
        }
        catch (TimeoutException) { /* The shared task still owns the eventual result. */ }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { return false; }
        finally { _waitingForNoticePolicy = false; }
        if (RequiredUpdateBlocking) ProcessNotices();
        return !RequiredUpdateBlocking;
    }

    private async Task AdvanceNoticesAsync(bool refresh)
    {
        try
        {
            await CheckNoticePolicyAsync(refresh);
            if (_closed || _exitRequested || _updateHandoffInProgress || GameOrLaunchActive || _waitingForNoticePolicy ||
                _hiddenInTray || _startupHomePending || _themePlaybackHidesCaption || IsWindowMinimized() ||
                _launchLoadingScreenOpen) return;
            if (CurrentNotice(_notices.RequiredUpdate) is { } required)
            {
                if (RequiredUpdateBlocking)
                {
                    SetAnnouncementBar(null);
                    if (_announcementDialog?.IsLoaded == true) _announcementDialog.Hide();
                    if (_updateAction is null && !_updateDialogOpen && CanPresentNotice())
                        _ = StartupStepAsync("required-update", ShowRequiredUpdateAsync(required));
                    return;
                }
            }
            var announcement = CurrentNotice(_notices.Announcement);
            if (announcement is null || IsNoticeAcknowledged(announcement.Id)) return;
            if (announcement.Kind == LauncherNoticeKind.Home)
                SetAnnouncementBar(announcement);
            else if (_visiblePage == ShellPage.Home && !MainInteractionBlocked && _announcementDialog is null
                && !_updateDialogOpen && CanPresentNotice())
                _ = StartupStepAsync("announcement", ShowAnnouncementAsync(announcement));
        }
        finally { _noticeTickBusy = false; }
    }

    private bool CanPresentNotice(bool manual = false) =>
        !_closed && !_exitRequested && !_updateHandoffInProgress && !GameOrLaunchActive && !_hiddenInTray
        && !_startupHomePending && !_launchLoadingScreenOpen && !_themePlaybackHidesCaption && !IsWindowMinimized()
        && (manual || DateTimeOffset.UtcNow >= _noticeDisplayAt) && ShellOwnsShortcut(presentingNotice: true);

    private Task<bool> ReadNoticesAsync() =>
        _noticeRead is { IsCompleted: false } pending ? pending : _noticeRead = ReadNoticesCoreAsync();

    private async Task<bool> ReadNoticesCoreAsync()
    {
        if (_closed || _exitRequested || LauncherOnlineStatus.ManualOffline) return false;
        _noticeRefreshAt = DateTimeOffset.UtcNow.AddMinutes(2);
        try
        {
            // This public GET carries no identity. The shared handler opts out of cookies and redirects.
            var handler = LauncherConnectionHttp.CreateHandler(LauncherConnectionRuntime.Settings, LauncherNetworkScope.PublicWebsite);
            var feed = await LauncherNotices.FetchAsync(OnlineOperation.Guard(handler), _lifetime.Token);
            if (_closed || _exitRequested || LauncherOnlineStatus.ManualOffline) return false;

            bool previouslyBlocking = RequiredUpdateBlocking;
            if (_notices.RequiredUpdate?.Id != feed.RequiredUpdate?.Id)
            {
                _lastVerifiedManifest = null;
                _noticeVerifyAt = DateTimeOffset.MinValue;
            }
            if (_notices.Announcement?.Id != feed.Announcement?.Id && _announcementDialog?.IsLoaded == true)
                _announcementDialog.Hide();
            _notices = feed;
            if (previouslyBlocking && !RequiredUpdateBlocking)
                _withdrawRequiredDialog?.Invoke();
            _noticeRefreshAt = DateTimeOffset.UtcNow.AddMinutes(CurrentNotice(feed.RequiredUpdate) is null ? 10 : 1);
            return true;
        }
        catch (Exception error) when (error is HttpRequestException or IOException or JsonException or OperationCanceledException
            or InvalidDataException or InvalidOperationException or ArgumentException)
        {
            // A transient failure cannot invent or revoke a mandate. UTC expiry is checked even while offline.
            if (!_closed) LauncherLog.Write("notices", $"公告读取失败：{error.GetType().Name}");
            return false;
        }
    }

    private bool IsNoticeAcknowledged(string id)
    {
        if (!_noticeHistoryLoaded)
        {
            _noticeHistoryLoaded = true;
            try
            {
                var file = new FileInfo(NoticeHistoryPath);
                if (file is { Exists: true, Length: <= 16 * 1024 } && !file.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    _acknowledgedNotices.AddRange(File.ReadLines(file.FullName).Where(LauncherNotices.ValidId).TakeLast(128));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException)
            { LauncherLog.Write("notices", $"公告已读记录不可用：{error.GetType().Name}"); }
        }
        return _acknowledgedNotices.Contains(id);
    }

    private void AcknowledgeNotice(string id)
    {
        if (IsNoticeAcknowledged(id)) return;
        _acknowledgedNotices.Add(id);
        if (_acknowledgedNotices.Count > 128) _acknowledgedNotices.RemoveAt(0);
        try { LauncherPaths.WriteAllTextAtomic(NoticeHistoryPath, string.Join('\n', _acknowledgedNotices)); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException)
        { LauncherLog.Write("notices", $"公告已读记录未保存：{error.GetType().Name}"); }
    }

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
