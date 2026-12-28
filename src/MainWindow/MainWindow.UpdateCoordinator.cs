using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using LauncherVI.Engine;
using LauncherVI.Updates;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private bool _manualCheckPending;

    private CancellationTokenSource? _automaticCheck;
    private CancellationTokenSource? _updateNotesRequest;
    private TaskCompletionSource? _startupCheckIdle;

    // Restore offline first. A cached release is not a fresh feed check, but a
    // prepared exit handoff takes priority over discovering its successor.
    private async Task ScheduleStartupUpdateCheckAsync(TimeSpan delay)
    {
        var token = _lifetime.Token;
        try
        {
            _loadingStagedUpdate = true;
            bool restored;
            try { restored = await LoadStagedUpdateOnStartupAsync(); }
            finally { _loadingStagedUpdate = false; }
            if (_closed || _exitRequested) return;
            var initial = _availableUpdate;
            if (_manualCheckPending)
            {
                _manualCheckPending = false;
                await CheckForUpdatesAsync(interactive: true);
                // An offline or failed manual check must not disarm a restored silent package.
                if (restored && ReferenceEquals(initial, _availableUpdate)) ResumeSilentUpdate();
                return;
            }
            if (EffectiveUpdateMode() == UpdateSettings.ModeManual) return;

            if (restored) ResumeSilentUpdate();
            await Task.Delay(delay, token);
            while (!_closed && !_exitRequested && EffectiveUpdateMode() != UpdateSettings.ModeManual
                && ReferenceEquals(initial, _availableUpdate) && _preparedUpdate is null)
            {
                if (!GameOrLaunchActive && _preparingUpdate is null)
                {
                    await CheckForUpdatesAsync(interactive: false);
                    return;
                }

                // Use existing launch/exit and preparation notifications, never a game-time timer.
                _startupCheckIdle = new(TaskCreationOptions.RunContinuationsAsynchronously);
                if (GameOrLaunchActive) _resumeSilentUpdate = true;
                await _startupCheckIdle.Task.WaitAsync(token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally { _startupCheckIdle = null; }
    }

    /// <summary>
    /// 检查只刷新原位状态。用户主动查看详情时才打开说明对话框。
    /// </summary>
    private async Task CheckForUpdatesAsync(bool interactive, bool verifyRequiredUpdate = false,
        CancellationToken cancellation = default)
    {
        if (_loadingStagedUpdate)
        {
            // The startup verifier owns the staged file. Coalesce clicks until it releases it.
            if (interactive) _manualCheckPending = true;
            return;
        }
        if (_closed || _exitRequested || _backgroundDownloadActive || _updateHandoffInProgress
            || (!verifyRequiredUpdate && _requiredDialogId is not null)
            || _updateAction is not null
            || (!interactive && !verifyRequiredUpdate && EffectiveUpdateMode() == UpdateSettings.ModeManual))
            return;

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

        using var action = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, cancellation);
        _updateAction = action;
        if (!interactive && !verifyRequiredUpdate) _automaticCheck = action;
        // Keep a verified package and its identity intact until a signed manifest supersedes it.
        UpdateUiActivity resultActivity = _lastUpdateSnapshot.Activity;
        UpdateRelease? discovered = null;
        PublishUpdateState(new UpdateUiSnapshot(UpdateUiActivity.Checking, IsWorking: true, SourceConfigured: true));
        try
        {
            var updateSettings = LauncherRuntime.Settings.Updates;
            bool autoProbe = updateSettings.AutoProbeSource;
            string preferredSource = updateSettings.PreferredSource;
            using var feed = CreateUpdateOperationClient();
            var accepted = RequiredReleaseFilter;
            if (verifyRequiredUpdate && accepted is null) return;
            UpdateRelease? release;
            using (var online = new OnlineOperation(OnlineFeature.Updates, action.Token))
            {
                release = await feed.CheckAsync(LauncherBuildInfo.Version, autoProbe, preferredSource, action.Token, accepted);
                online.Complete(true);
            }
            if (_closed || action.IsCancellationRequested || _exitRequested
                || (!interactive && !verifyRequiredUpdate && EffectiveUpdateMode() == UpdateSettings.ModeManual))
                return;

            // A newer advisory could have arrived during a routine check. Never disarm a verified fix
            // or queue an obsolete silent download because a mirror has not caught up.
            if (RequiredReleaseFilter is { } required && (release is null || !required(release.Version)))
            {
                resultActivity = _availableUpdate is null ? UpdateUiActivity.Failed : UpdateUiActivity.Available;
                return;
            }
            if (verifyRequiredUpdate && RequiredReleaseFilter is null) return;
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
            if (_verifiedUpdatePackage is { } previous && (release is null || !previous.Matches(release)))
                ClearStagedUpdate();
            _updateNotesRequest?.Cancel();
            _availableUpdate = release;
            _lastVerifiedManifest = null;
            _availableUpdateNotes = null;
            _availableUpdateNotesFailed = false;
            _updateBlockedByRollback = false;
            if (release is null)
            {
                resultActivity = UpdateUiActivity.UpToDate;
                LauncherLog.Write("update", $"检查更新：签名清单验签通过，本机 {LauncherBuildInfo.Version} 已是最新");
                return;
            }

            resultActivity = _verifiedUpdatePackage?.Matches(release) == true
                ? UpdateUiActivity.ReadyToInstall : UpdateUiActivity.Available;
            LauncherLog.Write("update", $"检查更新：发现新版本 {release.Version}（来源 {UpdateFeedClient.FormatSourceLabel(release.FeedUri)} / {release.FeedUri.Host}）");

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

            _lastVerifiedManifest = release;
            discovered = release;
        }
        catch (OperationCanceledException) when (action.IsCancellationRequested)
        {
        }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidOperationException
            or InvalidDataException or CryptographicException or JsonException or ArgumentException or OperationCanceledException)
        {
            LauncherLog.Write("update", $"检查更新失败：{error.Message}");
            resultActivity = !interactive && _verifiedUpdatePackage is { } fallback
                && _availableUpdate is { } current && fallback.Matches(current)
                ? UpdateUiActivity.Available : UpdateUiActivity.Failed;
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
                // Download checks the same single-operation guard. Release it before scheduling,
                // and never wait on optional release notes to advance the update.
                if (!_closed && !_exitRequested && discovered is not null && !action.IsCancellationRequested)
                {
                    ResumeSilentUpdate();
                    _ = CompleteUpdateNotesAsync(discovered, _lifetime.Token);
                }
            }
        }
    }

    private async Task CompleteUpdateNotesAsync(UpdateRelease release, CancellationToken cancellation)
    {
        using var request = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        _updateNotesRequest = request;
        UpdateNotesResult result;
        try
        {
            result = await FetchUpdateNotesAsync(release.Version, release.FeedUri, request.Token);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { return; }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidOperationException
            or InvalidDataException or JsonException or ArgumentException or OperationCanceledException)
        {
            LauncherLog.Write("update", $"读取版本说明失败：{error.Message}");
            result = new(null, true);
        }
        finally
        {
            if (ReferenceEquals(_updateNotesRequest, request)) _updateNotesRequest = null;
        }
        if (_closed || request.IsCancellationRequested || !ReferenceEquals(release, _availableUpdate))
            return;
        _availableUpdateNotes = result.Notes;
        _availableUpdateNotesFailed = result.Failed;
        PublishUpdateState(_lastUpdateSnapshot);
    }

    private bool ReadyForExit(UpdateRelease release) => _preparedUpdate is not null
        && EligibleForSilentUpdate(release) && _verifiedUpdatePackage?.Matches(release) == true;

    private bool EligibleForSilentUpdate(UpdateRelease release) =>
        RequiredReleaseFilter is null && !RequiredUpdateBlocking && EffectiveUpdateMode() == UpdateSettings.ModeSilent && !_updateBlockedByRollback
        && !string.Equals(LauncherRuntime.Settings.Updates.SkippedTag, release.Version, StringComparison.OrdinalIgnoreCase);

    private void ResumeSilentUpdate()
    {
        if (_startupCheckIdle is not null && !GameOrLaunchActive)
        {
            _resumeSilentUpdate = false;
            _startupCheckIdle.TrySetResult();
        }
        if (_closed || _exitRequested || _updateHandoffInProgress || _updateAction is not null || _backgroundDownloadActive || _loadingStagedUpdate
            || _availableUpdate is not { } release || !EligibleForSilentUpdate(release))
            return;

        if (GameOrLaunchActive)
        {
            _resumeSilentUpdate = true;
            return;
        }

        // If the previous preparation is still unwinding, its finally block will resume.
        if (_preparingUpdate is not null) return;
        _resumeSilentUpdate = false;
        if (_verifiedUpdatePackage is { } package && package.Matches(release))
        {
            if (_preparedUpdate is null)
                _ = PrepareSilentUpdateAsync(package);
            return;
        }
        if (!LauncherOnlineStatus.ManualOffline)
            _ = StartBackgroundDownloadAsync(release);
    }
}
