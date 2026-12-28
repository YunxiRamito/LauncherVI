using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using LauncherVI.Engine;
using LauncherVI.Updates;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private bool _loadingStagedUpdate;
    private bool _manualCheckPending;
    private CancellationTokenSource? _startupHandoff;
    private CancellationTokenSource? _automaticCheck;

    private bool EligibleForSilentUpdate(UpdateRelease release) =>
        EffectiveUpdateMode() == UpdateSettings.ModeSilent && !_updateBlockedByRollback
        && !string.Equals(LauncherRuntime.Settings.Updates.SkippedTag, release.Version, StringComparison.OrdinalIgnoreCase);

    private bool ReadyForExit(UpdateRelease release) =>
        EligibleForSilentUpdate(release) && _verifiedUpdatePackage?.Matches(release) == true;

    private UpdateUiSnapshot WithExitReadiness(UpdateUiSnapshot snapshot)
    {
        if (snapshot.Activity is UpdateUiActivity.Available or UpdateUiActivity.ReadyToInstall
            && _availableUpdate is { } release)
            return snapshot with { Activity = ReadyForExit(release)
                ? UpdateUiActivity.ReadyToInstall : UpdateUiActivity.Available };
        return snapshot;
    }

    private void RefreshUpdateMode()
    {
        string normalized = EffectiveUpdateMode();
        if (normalized == UpdateSettings.ModeManual) _automaticCheck?.Cancel();
        if (normalized != UpdateSettings.ModeSilent)
        {
            _startupHandoff?.Cancel();
            CancelBackgroundDownload();
            if (_lastUpdateSnapshot.Activity == UpdateUiActivity.Downloading && _lastUpdateSnapshot.BackgroundDownload && _availableUpdate is not null)
            {
                PublishUpdateState(new UpdateUiSnapshot(UpdateUiActivity.Available, _availableUpdate.Version,
                    CanInstall: true, SourceConfigured: UpdateTrustConfiguration.Compiled.IsConfigured));
                return;
            }
        }
        else if (!_loadingStagedUpdate && _updateAction is null && !_backgroundDownloadActive
                 && !LauncherOnlineStatus.ManualOffline && _availableUpdate is { } release
                 && EligibleForSilentUpdate(release) && _verifiedUpdatePackage?.Matches(release) != true)
        {
            if (_verifiedUpdatePackage is not null) ClearStagedUpdate();
            _ = StartBackgroundDownloadAsync(release);
            return;
        }

        PublishUpdateState(_lastUpdateSnapshot);
    }

    /// <summary>
    /// 启动后优先复核已有暂存更新包；若处于静默更新模式且上次未正常退出替换，则直接兜底应用。
    /// 否则按更新方式决定是否静默检查（并在静默模式下自动后台下载）。
    /// </summary>
    private async Task ScheduleStartupUpdateCheckAsync(TimeSpan delay)
    {
        try
        {
            bool startedSilent = EffectiveUpdateMode() == UpdateSettings.ModeSilent;
            _loadingStagedUpdate = true;
            bool restored;
            try
            {
                restored = await LoadStagedUpdateOnStartupAsync().ConfigureAwait(true);
                if (_closed || _closingForExplicitUpdate) return;
                if (restored && _verifiedUpdatePackage is { } package)
                {
                    // Verification yields to the UI. Honor a newer user choice before restarting.
                    if (startedSilent && !_manualCheckPending && ReadyForExit(package.Release))
                    {
                        using var handoff = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
                        _startupHandoff = handoff;
                        try { await TryApplyRestoredUpdateAsync(package, handoff.Token); }
                        finally { _startupHandoff = null; }
                    }
                    if (!_closed && !_closingForExplicitUpdate)
                        PublishUpdateState(new UpdateUiSnapshot(UpdateUiActivity.Available, package.Release.Version,
                            CanInstall: true, SourceConfigured: true));
                }
            }
            finally { _loadingStagedUpdate = false; }
            if (_closed || _closingForExplicitUpdate) return;
            if (_manualCheckPending)
            {
                _manualCheckPending = false;
                await CheckForUpdatesAsync(interactive: true);
                return;
            }
            if (restored || EffectiveUpdateMode() == UpdateSettings.ModeManual)
                return;

            await Task.Delay(delay, _lifetime.Token).ConfigureAwait(true);
            if (_closed || _updateAction is not null || _backgroundDownloadActive)
                return;
            if (EffectiveUpdateMode() == UpdateSettings.ModeManual)
                return;
            await CheckForUpdatesAsync(interactive: false).ConfigureAwait(true);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
    }

    /// <summary>
    /// 手动检查直接展示版本说明，自动检查只更新标题栏提示。
    /// </summary>
    private async Task CheckForUpdatesAsync(bool interactive)
    {
        if (_closed || _closingForExplicitUpdate || _backgroundDownloadActive || _updateAction is not null
            || (!interactive && EffectiveUpdateMode() == UpdateSettings.ModeManual))
            return;
        if (_loadingStagedUpdate)
        {
            // The startup verifier owns the staged file. Coalesce clicks until it releases it.
            if (interactive)
            {
                _manualCheckPending = true;
                _startupHandoff?.Cancel();
            }
            return;
        }
        if (LauncherOnlineStatus.ManualOffline)
        {
            if (interactive)
                PreferencesPane.ShowLauncherCheckHint(_text.Get("updateCheckOfflineHint"));
            return;
        }

        if (_updateFeed is null || !UpdateTrustConfiguration.Compiled.IsConfigured)
        {
            if (interactive)
            {
                PublishUpdateState(new UpdateUiSnapshot(UpdateUiActivity.NotConfigured));
                PreferencesPane.ShowLauncherCheckHint(_text.Get("updateNotConfiguredHint"));
            }
            return;
        }

        using var action = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _updateAction = action;
        if (!interactive) _automaticCheck = action;
        UpdateRelease? pendingDownload = null;
        UpdateUiActivity resultActivity = _lastUpdateSnapshot.Activity;
        PublishUpdateState(new UpdateUiSnapshot(UpdateUiActivity.Checking, IsWorking: true, SourceConfigured: true));
        try
        {
            var updateSettings = LauncherRuntime.Settings.Updates;
            bool autoProbe = updateSettings.AutoProbeSource;
            string preferredSource = updateSettings.PreferredSource;
            using var feed = CreateUpdateOperationClient();
            UpdateRelease? release;
            using (var online = new OnlineOperation(OnlineFeature.Updates, action.Token))
            {
                release = await feed.CheckAsync(LauncherBuildInfo.Version, autoProbe, preferredSource, action.Token);
                online.Complete(true);
            }
            if (_closed || action.IsCancellationRequested
                || (!interactive && EffectiveUpdateMode() == UpdateSettings.ModeManual))
                return;

            if (autoProbe)
                LogUpdateProbeRanking(feed.LastProbeResults, release?.FeedUri ?? feed.LastActiveFeedUri);
            else if (feed.LastActiveFeedUri is { } activeFeed)
                LauncherLog.Write("update", $"更新源（固定模式，未测速）：使用 {UpdateFeedClient.FormatSourceLabel(activeFeed)} ({activeFeed.Host})");

            _lastUpdateProbeResults = autoProbe ? feed.LastProbeResults : [];
            _activeUpdateSourceLabel = release is not null
                ? UpdateFeedClient.FormatSourceLabel(release.FeedUri)
                : feed.LastActiveFeedUri is { } verifiedFeed
                    ? UpdateFeedClient.FormatSourceLabel(verifiedFeed)
                    : feed.LastProbeResults.FirstOrDefault(r => r.Reachable)?.SourceLabel;
            // Only a verified feed response may supersede the last usable package.
            if (_verifiedUpdatePackage is { } previous && (release is null || !previous.Matches(release)))
                ClearStagedUpdate();
            _availableUpdate = release;
            _updateBlockedByRollback = false;
            _availableUpdateNotes = null;
            _availableUpdateNotesFailed = false;
            if (release is null)
            {
                resultActivity = UpdateUiActivity.UpToDate;
                LauncherLog.Write("update", $"检查更新：签名清单验签通过，本机 {LauncherBuildInfo.Version} 已是最新");
                return;
            }

            resultActivity = UpdateUiActivity.Available;
            LauncherLog.Write("update", $"检查更新：发现新版本 {release.Version}（选用最快源 {UpdateFeedClient.FormatSourceLabel(release.FeedUri)} / {release.FeedUri.Host}）");

            if (UpdateWatchdog.TryGetCurrentInstallDirectory() is { } installDir)
            {
                RollbackStateRecord? rollbackState = UpdateWatchdog.TryReadRollbackState(installDir);
                _updateBlockedByRollback = UpdateWatchdog.ShouldSuppressAutoUpdate(rollbackState, release.Version, out bool shouldClearRollbackState);
                if (shouldClearRollbackState)
                {
                    UpdateWatchdog.TryClearRollbackState(installDir);
                    LauncherLog.Write("update", $"发现更新版本 {release.Version}，已自动清除曾触发回退版本 {rollbackState!.BlockedVersion} 的跳过状态");
                }
                else if (_updateBlockedByRollback && !interactive)
                {
                    LauncherLog.Write("update", $"已跳过曾触发自动回退的版本 {release.Version}");
                }
            }

            // 日志只抓一次：设置页的预览和弹窗的富文本都用这一份。
            UpdateNotesResult notesResult = await FetchUpdateNotesAsync(release.Version, release.FeedUri, action.Token).ConfigureAwait(true);
            _availableUpdateNotes = notesResult.Notes;
            _availableUpdateNotesFailed = notesResult.Failed;
            if (_closed || action.IsCancellationRequested)
                return;

            if (interactive)
                await ShowUpdateDialogAsync(release.Version, action, _availableUpdateNotes, _availableUpdateNotesFailed).ConfigureAwait(true);
            else if (EligibleForSilentUpdate(release) && _verifiedUpdatePackage?.Matches(release) != true)
                pendingDownload = release;
        }
        catch (OperationCanceledException) when (action.IsCancellationRequested)
        {
        }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidOperationException
            or InvalidDataException or CryptographicException or JsonException or ArgumentException or OperationCanceledException)
        {
            LauncherLog.Write("update", $"检查更新失败：{error.Message}");
            resultActivity = UpdateUiActivity.Failed;
            if (!_closed && interactive)
                ShowLauncherNotice("launcher.check", _text.Get("updates"), _text.Get("updateFailed"));
        }
        finally
        {
            if (ReferenceEquals(_automaticCheck, action)) _automaticCheck = null;
            if (ReferenceEquals(_updateAction, action))
            {
                _updateAction = null;
                if (!_closed && !_backgroundDownloadActive)
                    PublishUpdateState(new UpdateUiSnapshot(resultActivity,
                        _availableUpdate?.Version, CanInstall: _availableUpdate is not null,
                        SourceConfigured: UpdateTrustConfiguration.Compiled.IsConfigured));
                // Download shares the operation guard with discovery. Release it before starting.
                if (!_closed && !action.IsCancellationRequested && pendingDownload is not null
                    && ReferenceEquals(_availableUpdate, pendingDownload))
                    _ = StartBackgroundDownloadAsync(pendingDownload);
            }
        }
    }

}
