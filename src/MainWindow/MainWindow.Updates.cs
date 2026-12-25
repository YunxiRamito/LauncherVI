using System.Globalization;
using Microsoft.UI.Xaml.Media;
using LauncherVI.Engine;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security;
using System.Security.Cryptography;
using System.Text.Json;
using LauncherVI.Updates;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private UpdateFeedClient? _updateFeed;
    private UpdateRelease? _availableUpdate;
    private volatile string? _verifiedUpdatePackage;
    private volatile bool _backgroundDownloadActive;
    private bool _closingForExplicitUpdate;
    private CancellationTokenSource? _backgroundDownloadCts;
    // 上一次检查拿到的 release 日志（markdown 原文）：弹窗和设置页共用，不重复抓取。
    private string? _availableUpdateNotes;
    private bool _availableUpdateNotesFailed;
    private IReadOnlyList<UpdateFeedProbeResult>? _lastUpdateProbeResults;
    private string? _activeUpdateSourceLabel;
    private UpdateUiSnapshot _lastUpdateSnapshot = new(UpdateUiActivity.Idle);
    private CancellationTokenSource? _updateAction;
    private bool _updateDialogOpen;
    private bool _updateBlockedByRollback;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _pendingUpdatePromotionTimer;
    private bool _pendingUpdatePromotionRetried;

    private void InitializeUpdateSupport()
    {
        _ = ReclaimPreviousUpdateFilesAsync(_lifetime.Token);
#if DEBUG
        // 只有 Debug 构建才有这个演示入口（见 MainWindow.UpdateDemo.cs）。
        _ = RunUpdateDialogDemoIfRequestedAsync();
#endif
        try
        {
            if (!UpdateTrustConfiguration.Compiled.IsConfigured)
            {
                LauncherLog.Write("update", "内置更新信任材料为空（IsConfigured=false），更新页按「未配置」处理");
                PublishUpdateState(new UpdateUiSnapshot(UpdateUiActivity.NotConfigured));
                return;
            }

            UpdateTrustConfiguration trust = UpdateTrustConfiguration.Compiled;
            LauncherLog.Write("update", $"更新信任材料已载入：channel={trust.Channel} feeds={trust.FeedUris.Count} [{string.Join(", ", trust.FeedUris.Select(uri => uri.Host))}]");
            _updateFeed = new UpdateFeedClient();
            PublishUpdateState(new UpdateUiSnapshot(UpdateUiActivity.Idle, SourceConfigured: true));
            if (EffectiveUpdateMode() != UpdateSettings.ModeManual)
                _ = ScheduleStartupUpdateCheckAsync();
            else
                _ = LoadStagedUpdateOnStartupAsync(applyAutomatically: false);
        }
        catch (Exception error) when (error is InvalidDataException or InvalidOperationException or CryptographicException)
        {
            LauncherLog.Write("update", $"更新信任材料载入失败：{error.Message}");
            PublishUpdateState(new UpdateUiSnapshot(UpdateUiActivity.Failed));
        }
    }

    /// <summary>
    /// 启动后优先复核已有暂存更新包；若处于静默更新模式且上次未正常退出替换，则直接兜底应用。
    /// 否则按更新方式决定是否静默检查（并在静默模式下自动后台下载）。
    /// </summary>
    private async Task ScheduleStartupUpdateCheckAsync()
    {
        try
        {
            bool appliedOrReady = await LoadStagedUpdateOnStartupAsync(
                applyAutomatically: EffectiveUpdateMode() == UpdateSettings.ModeSilent).ConfigureAwait(true);
            if (appliedOrReady || _closed)
                return;

            await Task.Delay(TimeSpan.FromSeconds(8), _lifetime.Token).ConfigureAwait(true);
            if (_closed || _updateAction is not null || _backgroundDownloadActive)
                return;
            if (EffectiveUpdateMode() == UpdateSettings.ModeManual)
                return;
            await CheckForUpdatesAsync(interactive: false).ConfigureAwait(true);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
    }

    private string EffectiveUpdateMode() => LauncherRuntime.Settings.Updates.EffectiveMode();

    private async Task<bool> LoadStagedUpdateOnStartupAsync(bool applyAutomatically)
    {
        if (_closed || !UpdateTrustConfiguration.Compiled.IsConfigured)
            return false;

        string? staging = HasCustomUpdateRoot() ? UpdateStagingDirectorySafe() : DefaultUpdateStagingDirectory();
        if (staging is null || !File.Exists(StagedUpdateStore.GetMetadataPath(staging)))
            return false;

        string? installDir = UpdateWatchdog.TryGetCurrentInstallDirectory();
        string? installedRuntime = null;
        try
        {
            if (installDir is not null)
                installedRuntime = await Task.Run(() => UpdateRuntimeIdentity.Capture(installDir), _lifetime.Token).ConfigureAwait(true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            return false;
        }

        var loaded = await Task.Run(() =>
        {
            bool ok = StagedUpdateStore.TryLoadValid(staging, LauncherBuildInfo.Version,
                out UpdateRelease? rel, out string? pkg, out string? why, installedRuntime);
            return (Ok: ok, Release: rel, Package: pkg, Reason: why);
        }, _lifetime.Token).ConfigureAwait(true);

        if (_closed)
            return false;

        if (!loaded.Ok || loaded.Release is null || loaded.Package is null)
        {
            if (loaded.Reason is not null)
                LauncherLog.Write("update", $"已清理失效的暂存更新包：{loaded.Reason}");
            return false;
        }

        UpdateRelease release = loaded.Release;
        string package = loaded.Package;
        bool skipped = string.Equals(LauncherRuntime.Settings.Updates.SkippedTag, release.Version, StringComparison.OrdinalIgnoreCase);
        bool blockedByRollback = false;
        if (installDir is not null)
        {
            RollbackStateRecord? rollbackState = UpdateWatchdog.TryReadRollbackState(installDir);
            blockedByRollback = UpdateWatchdog.ShouldSuppressAutoUpdate(rollbackState, release.Version, out bool clearRollback);
            if (clearRollback)
                UpdateWatchdog.TryClearRollbackState(installDir);
        }

        if (skipped || blockedByRollback)
        {
            LauncherLog.Write("update", $"暂存更新包 {release.Version} 命中跳过/回退保护，已忽略并清理");
            StagedUpdateStore.Clear(staging, package);
            return false;
        }

        _availableUpdate = release;
        _verifiedUpdatePackage = package;
        _activeUpdateSourceLabel = UpdateFeedClient.FormatSourceLabel(release.FeedUri);
        _updateBlockedByRollback = false;

        if (applyAutomatically && StagedUpdateStore.CanApplyNow(installDir, LauncherBuildInfo.Version, release.Version))
        {
            try
            {
                LauncherLog.Write("update", $"检测到未应用的已验签更新包 {release.Version}，正在启动兜底自动更新");
                EnsureUpdateDataOutsideInstallation();
                using var helper = await UpdateHelperLauncher.LaunchAsync(release, package, LauncherBuildInfo.Version,
                    _lifetime.Token, relaunchAfterUpdate: true).ConfigureAwait(true);
                StagedUpdateStore.Clear(staging, package);
                _verifiedUpdatePackage = null;
                CloseForUpdate();
                return true;
            }
            catch (Exception error) when (error is HttpRequestException or IOException or InvalidOperationException
                or InvalidDataException or CryptographicException or UnauthorizedAccessException or SecurityException
                or Win32Exception or OperationCanceledException)
            {
                LauncherLog.Warn("update", $"启动兜底更新失败，继续打开启动器：{error.Message}");
            }
        }

        PublishUpdateState(new UpdateUiSnapshot(UpdateUiActivity.ReadyToInstall, release.Version,
            CanInstall: true, SourceConfigured: true));
        return true;
    }

    private void ClearStagedUpdate()
    {
        string? pkg = _verifiedUpdatePackage;
        _verifiedUpdatePackage = null;
        string? staging = HasCustomUpdateRoot() ? UpdateStagingDirectorySafe() : DefaultUpdateStagingDirectory();
        if (staging is not null)
            StagedUpdateStore.Clear(staging, pkg);
    }

    private static string? UpdateStagingDirectorySafe()
    {
        try { return UpdateStagingDirectory(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or SecurityException)
        { return null; }
    }

    private void CancelBackgroundDownload()
    {
        _backgroundDownloadCts?.Cancel();
        _backgroundDownloadCts?.Dispose();
        _backgroundDownloadCts = null;
        _backgroundDownloadActive = false;
    }

    private void TryLaunchStagedUpdateOnExit()
    {
        if (_closingForExplicitUpdate || _backgroundDownloadActive)
            return;
        if (EffectiveUpdateMode() != UpdateSettings.ModeSilent || _updateBlockedByRollback)
            return;
        if (_availableUpdate is not { } release || _verifiedUpdatePackage is not { } package)
            return;
        if (string.Equals(LauncherRuntime.Settings.Updates.SkippedTag, release.Version, StringComparison.OrdinalIgnoreCase))
            return;
        if (Engine.LauncherProcess.IsRunningNoPump(_gameProcess))
            return;
        if (!File.Exists(package))
            return;

        try
        {
            string? installDir = UpdateWatchdog.TryGetCurrentInstallDirectory();
            if (!StagedUpdateStore.CanApplyNow(installDir, LauncherBuildInfo.Version, release.Version))
                return;

            EnsureUpdateDataOutsideInstallation();
            // Run on a thread-pool thread so we never deadlock on the UI SynchronizationContext during Closed.
            bool launched = Task.Run(async () =>
            {
                using var helper = await UpdateHelperLauncher.LaunchAsync(release, package, LauncherBuildInfo.Version,
                    CancellationToken.None, relaunchAfterUpdate: false).ConfigureAwait(false);
                return helper is not null;
            }).Wait(TimeSpan.FromSeconds(8));

            if (launched)
            {
                LauncherLog.Write("update", $"已在退出时启动静默更新 {release.Version}，下次启动将直接进入新版");
                ClearStagedUpdate();
            }
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or InvalidDataException
            or UnauthorizedAccessException or SecurityException or Win32Exception or AggregateException)
        {
            // Keep staged-update.json so the next launch can retry/fallback cleanly.
            LauncherLog.Warn("update", $"退出时静默更新未能启动，保留暂存包供下次启动兜底：{error.Message}");
        }
    }

    private async Task ReclaimPreviousUpdateFilesAsync(CancellationToken cancellationToken)
    {
        try
        {
            // Do not contend with the health handshake or make startup wait on disk I/O.
            await Task.Delay(TimeSpan.FromMinutes(1), cancellationToken).ConfigureAwait(false);
            UpdateHelperLauncher.CleanupPreviousRuns();
            if (!HasCustomUpdateRoot() && DefaultUpdateStagingDirectory() is { } staging)
                UpdatePackageCleanup.CleanupExpired(staging, _verifiedUpdatePackage, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
    }

    private void DisposeUpdateSupport()
    {
        if (_pendingUpdatePromotionTimer is not null)
        {
            _pendingUpdatePromotionTimer.Stop();
            _pendingUpdatePromotionTimer = null;
        }
        CancelBackgroundDownload();
        _updateAction?.Cancel();
        _updateAction?.Dispose();
        _updateAction = null;
        _updateFeed?.Dispose();
        _updateFeed = null;
    }

    /// <summary>
    /// 启动自更新稳定观察期计时器（默认 15 秒，可通过 <c>LAUNCHER_VI_PROMOTE_MS</c> 覆盖）：
    /// 若新版本在观察期内健康运行且未发生未处理异常，自动删除 <c>pending-update.json</c> 完成转正。
    /// </summary>
    private void StartPendingUpdatePromotionWatchdog(bool healthProbeActive)
    {
        string? installDir = UpdateWatchdog.TryGetCurrentInstallDirectory();
        if (installDir is null)
            return;

        if (!healthProbeActive && UpdateWatchdog.TryReadPendingUpdateForVersion(installDir, LauncherBuildInfo.Version) is null)
            return;

        TimeSpan delay = UpdateWatchdog.GetPromotionDelay();
        _pendingUpdatePromotionRetried = false;
        _pendingUpdatePromotionTimer?.Stop();
        var timer = DispatcherQueue.CreateTimer();
        timer.IsRepeating = false;
        timer.Interval = delay;
        timer.Tick += async (_, _) =>
        {
            if (_closed || App.HasUnhandledCrashOccurred)
                return;

            // A successful promotion may reclaim many files. Keep that I/O off the UI thread.
            try
            {
                bool promoted = await Task.Run(() => !App.HasUnhandledCrashOccurred &&
                    UpdateWatchdog.TryPromotePendingUpdate(installDir, LauncherBuildInfo.Version,
                        message => LauncherLog.Warn("update", message)));
                if (promoted)
                {
                    LauncherLog.Write("update", "新版本已稳定运行并通过启动观察期");
                    if (!_closed) _pluginHost?.CleanupLegacyDanmaku();
                    return;
                }
            }
            catch (Exception error)
            {
                LauncherLog.Warn("update", $"启动观察期转正失败：{error.GetType().Name}");
                return;
            }

            if (_closed || App.HasUnhandledCrashOccurred || timer != _pendingUpdatePromotionTimer)
                return;

            // 首次 --launchervi-health-v1 进程可能在 UpdateHelper 写完 pending-update.json 之前起表；
            // 若观察期极短（如冒烟测试）尚未见到文件，补等 500ms 再检查一次。
            if (healthProbeActive && !_pendingUpdatePromotionRetried)
            {
                _pendingUpdatePromotionRetried = true;
                timer.Interval = TimeSpan.FromMilliseconds(500);
                timer.Start();
            }
        };
        _pendingUpdatePromotionTimer = timer;
        timer.Start();
    }

    private async Task FlushPendingCrashReportsAsync()
    {
        string? installDir = UpdateWatchdog.TryGetCurrentInstallDirectory();
        string? runtimeCrashQueueDir = installDir is not null
            ? UpdateWatchdog.GetCrashQueueDirectory(installDir)
            : null;
        using var handler = LauncherConnectionHttp.CreateHandler(
            LauncherConnectionRuntime.Settings, LauncherNetworkScope.PublicWebsite);
        using var http = new HttpClient(OnlineOperation.Guard(handler)) { Timeout = Timeout.InfiniteTimeSpan };
        await LauncherCrashReporter.FlushPendingReportsAsync(runtimeCrashQueueDir, http, _lifetime.Token)
            .ConfigureAwait(false);
        await FlushOperationReportsAsync(_lifetime.Token).ConfigureAwait(false);
    }

    private async void UpdateCheckRequested(object? sender, EventArgs args) =>
        await CheckForUpdatesAsync(interactive: true).ConfigureAwait(true);

    private void UpdateModeChanged(object? sender, string mode)
    {
        string normalized = UpdateSettings.NormalizeMode(mode);
        var updates = LauncherRuntime.Settings.Updates;
        updates.Mode = normalized;
        updates.AutoCheck = normalized != UpdateSettings.ModeManual;
        LauncherRuntime.Save();
        LauncherLog.Write("update", $"更新方式已切换为：{normalized}");

        if (normalized != UpdateSettings.ModeSilent)
        {
            CancelBackgroundDownload();
            if (_lastUpdateSnapshot.Activity == UpdateUiActivity.Downloading && _lastUpdateSnapshot.BackgroundDownload && _availableUpdate is not null)
            {
                PublishUpdateState(new UpdateUiSnapshot(UpdateUiActivity.Available, _availableUpdate.Version,
                    CanInstall: true, SourceConfigured: UpdateTrustConfiguration.Compiled.IsConfigured));
                return;
            }
        }
        else if (_availableUpdate is { } release && !_backgroundDownloadActive && _verifiedUpdatePackage is null
                 && !_updateBlockedByRollback && !LauncherOnlineStatus.ManualOffline
                 && !string.Equals(updates.SkippedTag, release.Version, StringComparison.OrdinalIgnoreCase))
        {
            _ = StartBackgroundDownloadAsync(release);
            return;
        }

        PublishUpdateState(_lastUpdateSnapshot);
    }

    private void UpdateSourcePreferenceChanged(object? sender, (bool AutoProbe, string PreferredSource) pref)
    {
        var updates = LauncherRuntime.Settings.Updates;
        updates.AutoProbeSource = pref.AutoProbe;
        updates.PreferredSource = pref.PreferredSource ?? string.Empty;
        LauncherRuntime.Save();
        LauncherLog.Write("update", pref.AutoProbe
            ? "更新源设置：已开启自动测速选源"
            : $"更新源设置：已关闭自动测速，优先使用 {(string.IsNullOrEmpty(updates.PreferredSource) ? "默认顺序 (R2)" : updates.PreferredSource)}");
        PublishUpdateState(_lastUpdateSnapshot);
    }

    /// <summary>
    /// 手动检查直接展示版本说明，自动检查只更新标题栏提示。
    /// </summary>
    private async Task CheckForUpdatesAsync(bool interactive)
    {
        if (_closed || _updateAction is not null)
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

        using var action = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _updateAction = action;
        _availableUpdate = null;
        _updateBlockedByRollback = false;
        _availableUpdateNotes = null;
        _availableUpdateNotesFailed = false;
        // 只有成功检查且没有新版时才发布 UpToDate，取消则回到待检查状态。
        UpdateUiActivity resultActivity = UpdateUiActivity.Idle;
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
            if (_closed || action.IsCancellationRequested)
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
            _availableUpdate = release;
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
            else if (EffectiveUpdateMode() == UpdateSettings.ModeSilent && !_updateBlockedByRollback
                     && !string.Equals(LauncherRuntime.Settings.Updates.SkippedTag, release.Version, StringComparison.OrdinalIgnoreCase))
            {
                if (string.Equals(_verifiedUpdatePackage is not null ? _availableUpdate?.Version : null, release.Version, StringComparison.OrdinalIgnoreCase))
                {
                    resultActivity = UpdateUiActivity.ReadyToInstall;
                }
                else
                {
                    _ = StartBackgroundDownloadAsync(release);
                }
            }
        }
        catch (OperationCanceledException) when (action.IsCancellationRequested)
        {
        }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidOperationException
            or InvalidDataException or System.Security.Cryptography.CryptographicException or JsonException or ArgumentException)
        {
            LauncherLog.Write("update", $"检查更新失败：{error.Message}");
            resultActivity = UpdateUiActivity.Failed;
            if (!_closed && interactive)
                ShowLauncherNotice("launcher.check", _text.Get("updates"), _text.Get("updateFailed"));
        }
        finally
        {
            if (ReferenceEquals(_updateAction, action))
            {
                _updateAction = null;
                if (!_closed && !_backgroundDownloadActive)
                    PublishUpdateState(new UpdateUiSnapshot(resultActivity,
                        _availableUpdate?.Version, CanInstall: _availableUpdate is not null,
                        SourceConfigured: UpdateTrustConfiguration.Compiled.IsConfigured));
            }
        }
    }

    private async Task StartBackgroundDownloadAsync(UpdateRelease release)
    {
        if (_closed || _backgroundDownloadActive || _updateAction is not null || LauncherOnlineStatus.ManualOffline)
            return;
        if (EffectiveUpdateMode() != UpdateSettings.ModeSilent || _updateBlockedByRollback)
            return;
        if (string.Equals(LauncherRuntime.Settings.Updates.SkippedTag, release.Version, StringComparison.OrdinalIgnoreCase))
            return;

        CancelBackgroundDownload();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _backgroundDownloadCts = cts;
        _backgroundDownloadActive = true;
        PublishUpdateState(new UpdateUiSnapshot(UpdateUiActivity.Downloading, release.Version, 0,
            IsWorking: true, CanInstall: false, SourceConfigured: true, BackgroundDownload: true));

        try
        {
            EnsureUpdateRuntimeMatches(release);
            using var feed = CreateUpdateOperationClient();
            string staging = UpdateStagingDirectory();
            string package;
            int lastWhole = -1;
            using (var online = new OnlineOperation(OnlineFeature.Updates, cts.Token))
            {
                package = await feed.DownloadVerifiedAsync(release, staging, cts.Token, (received, total) =>
                {
                    if (_closed || cts.IsCancellationRequested || total <= 0)
                        return;
                    int whole = (int)Math.Clamp(received * 100d / total, 0, 100);
                    if (whole == lastWhole)
                        return;
                    lastWhole = whole;
                    DispatcherQueue.TryEnqueue(() =>
                    {
                        if (!_closed && !cts.IsCancellationRequested && _backgroundDownloadActive && ReferenceEquals(_backgroundDownloadCts, cts))
                        {
                            PublishUpdateState(new UpdateUiSnapshot(UpdateUiActivity.Downloading, release.Version, whole,
                                IsWorking: true, CanInstall: false, SourceConfigured: true, BackgroundDownload: true));
                        }
                    });
                });
                online.Complete(true);
            }

            if (_closed || cts.IsCancellationRequested)
            {
                UpdatePackageCleanup.Release(staging, package);
                return;
            }

            StagedUpdateStore.Save(staging, release, package);
            _availableUpdate = release;
            _verifiedUpdatePackage = package;
            if (feed.LastDownloadFeedUri is { } dlFeed)
            {
                _activeUpdateSourceLabel = UpdateFeedClient.FormatSourceLabel(dlFeed);
                LauncherLog.Write("update", $"后台静默更新包已就绪：{release.Version}（来源 {_activeUpdateSourceLabel} / {dlFeed.Host}），将在退出时自动更新");
            }
            else
            {
                LauncherLog.Write("update", $"后台静默更新包已就绪：{release.Version}，将在退出时自动更新");
            }
            _backgroundDownloadActive = false;
            PublishUpdateState(new UpdateUiSnapshot(UpdateUiActivity.ReadyToInstall, release.Version,
                CanInstall: true, SourceConfigured: true));
        }
        catch (OperationCanceledException)
        {
            if (!_closed && ReferenceEquals(_backgroundDownloadCts, cts) && _availableUpdate is not null)
            {
                PublishUpdateState(new UpdateUiSnapshot(UpdateUiActivity.Available, _availableUpdate.Version,
                    CanInstall: true, SourceConfigured: true));
            }
        }
        catch (Exception error) when (error is UpdateRuntimeChangedException or HttpRequestException or IOException
            or InvalidOperationException or InvalidDataException or CryptographicException or JsonException
            or ArgumentException or UnauthorizedAccessException or SecurityException)
        {
            LauncherLog.Write("update", $"后台静默下载失败（回落为手动提示）：{error.Message}");
            if (!_closed && ReferenceEquals(_backgroundDownloadCts, cts) && _availableUpdate is not null)
            {
                PublishUpdateState(new UpdateUiSnapshot(UpdateUiActivity.Available, _availableUpdate.Version,
                    CanInstall: true, SourceConfigured: true));
            }
        }
        finally
        {
            if (ReferenceEquals(_backgroundDownloadCts, cts))
            {
                _backgroundDownloadCts = null;
                _backgroundDownloadActive = false;
            }
        }
    }

    /// <summary>
    /// 发现新版本时的弹窗：大标题「更新」，第二行「当前版本 → 新版本」，
    /// 第三行只读富文本（Markdown 渲染，可滚动翻页），下面是
    /// 「立即安装 / 稍后 / 该版本不再提醒」。只有「该版本不再提醒」会写 SkippedTag。
    /// 点「立即安装」后弹窗不关闭：正文盖一层进度遮罩，主按钮变成「(33%) 正在下载」，
    /// 右侧只剩一个小的「取消」；取消后停止下载并恢复三个按钮。
    /// </summary>
    private async Task ShowUpdateDialogAsync(string version, CancellationTokenSource action,
        string? notesOverride = null, bool notesFailedOverride = false)
    {
        if (_closed || _updateDialogOpen || Root.XamlRoot is not { } xamlRoot)
            return;

        string notes = notesOverride ?? string.Empty;
        bool notesFailed = notesFailedOverride;
        if (notesOverride is null && !notesFailed && _availableUpdate is { } currentRelease)
        {
            UpdateNotesResult fetched = await FetchUpdateNotesAsync(version, currentRelease.FeedUri, action.Token).ConfigureAwait(true);
            notes = fetched.Notes ?? string.Empty;
            notesFailed = fetched.Failed;
        }
        if (string.IsNullOrWhiteSpace(notes))
            notes = _text.Get(notesFailed ? "updateDialogNotesFailed" : "updateDialogNotesUnavailable");
        if (_closed || action.IsCancellationRequested)
            return;

        var theme = LauncherDialogTheme.FromPalette(_palette,
            _appearance.WindowStyle == AppearanceWindowStyle.Windows11);

        var versionLine = new TextBlock
        {
            Text = string.Format(CultureInfo.CurrentCulture, _text.Get("updateDialogVersionsFormat"),
                LauncherBuildInfo.DisplayVersion, version),
            FontSize = 13,
            Margin = new Thickness(0, 0, 0, 8),
            Foreground = new SolidColorBrush(theme.Muted),
            TextWrapping = TextWrapping.Wrap,
        };

        ScrollViewer body = LauncherDialog.Scroll(
            LauncherDialog.Text(LauncherMarkdown.ToPlainText(notes), theme), maxHeight: 320);

        var progressText = new TextBlock
        {
            Text = string.Empty,
            FontSize = 13,
            HorizontalAlignment = HorizontalAlignment.Center,
            Foreground = new SolidColorBrush(theme.Text),
        };
        var progressBar = new ProgressBar { Minimum = 0, Maximum = 100, IsIndeterminate = true, Width = 220 };
        var progressStack = new StackPanel
        {
            Spacing = 10,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        progressStack.Children.Add(progressText);
        progressStack.Children.Add(progressBar);

        // 遮罩盖在日志正文上：半透明同色底 + 居中的进度，下载期间正文不再可读。
        var overlay = new Grid
        {
            Background = new SolidColorBrush(theme.Surface) { Opacity = 0.92 },
            Visibility = Visibility.Collapsed,
        };
        overlay.Children.Add(progressStack);

        var host = new Grid();
        host.Children.Add(body);
        host.Children.Add(overlay);

        var content = new StackPanel { Spacing = 4 };
        content.Children.Add(versionLine);
        content.Children.Add(host);

        bool isStagedReady = _verifiedUpdatePackage is not null
            && _availableUpdate is { } stagedCandidate
            && string.Equals(stagedCandidate.Version, version, StringComparison.OrdinalIgnoreCase);
        var dialog = LauncherDialog.Create(xamlRoot, theme, _text.Get("updateDialogHeading"), content,
            primaryButtonText: _text.Get(isStagedReady ? "updateDialogRestartInstall" : "updateDialogInstall"),
            secondaryButtonText: _text.Get(isStagedReady ? "updateDialogApplyOnExit" : "updateDialogLater"),
            closeButtonText: _text.Get("updateDialogIgnore"),
            defaultButton: ContentDialogButton.Primary);
        // Esc / 「稍后」「忽略」「取消」都只是把这次更新提示推掉，算返回手势；
        // 「立即安装」是提交，不接音效。
        AttachDialogBackSound(dialog);

        CancellationTokenSource? download = null;
        bool installing = false;

        void ShowIdleState()
        {
            installing = false;
            overlay.Visibility = Visibility.Collapsed;
            progressBar.IsIndeterminate = true;
            progressText.Text = string.Empty;
            dialog.PrimaryButtonText = _text.Get("updateDialogInstall");
            dialog.SecondaryButtonText = _text.Get("updateDialogLater");
            dialog.CloseButtonText = _text.Get("updateDialogIgnore");
            dialog.IsPrimaryButtonEnabled = true;
            dialog.IsSecondaryButtonEnabled = true;
        }

        async Task StartDownloadAsync()
        {
            if (installing || _availableUpdate is not { } release)
                return;

            installing = true;
            download = CancellationTokenSource.CreateLinkedTokenSource(action.Token);
            overlay.Visibility = Visibility.Visible;
            progressBar.IsIndeterminate = true;
            progressText.Text = string.Format(CultureInfo.CurrentCulture,
                _text.Get("updateDialogDownloadingFormat"), 0);
            dialog.PrimaryButtonText = string.Format(CultureInfo.CurrentCulture,
                _text.Get("updateDialogDownloadingFormat"), 0);
            dialog.SecondaryButtonText = string.Empty;
            dialog.CloseButtonText = _text.Get("updateDialogCancel");
            dialog.IsPrimaryButtonEnabled = false;
            dialog.IsSecondaryButtonEnabled = false;

            void Report(double percent)
            {
                if (_closed || !installing)
                    return;
                int whole = (int)Math.Clamp(percent, 0, 100);
                if (!DispatcherQueue.HasThreadAccess)
                {
                    DispatcherQueue.TryEnqueue(() => Report(whole));
                    return;
                }
                string caption = string.Format(CultureInfo.CurrentCulture,
                    _text.Get("updateDialogDownloadingFormat"), whole);
                progressBar.IsIndeterminate = false;
                progressBar.Value = whole;
                progressText.Text = caption;
                dialog.PrimaryButtonText = caption;
            }

            try
            {
                bool launched = await DownloadAndStartUpdateAsync(release, download.Token,
                    (received, total) =>
                    {
                        if (total > 0)
                            Report(received * 100d / total);
                    }, () =>
                    {
                        progressText.Text = _text.Get("updateDialogStartingHelper");
                        if (UpdateWatchdog.TryGetCurrentInstallDirectory() is { } installDirForDialog)
                            UpdateWatchdog.TryClearRollbackState(installDirForDialog);
                    }).ConfigureAwait(true);
                if (!launched)
                    return;
                download.Dispose();
                download = null;
                _updateAction = null;
                dialog.Hide();
                CloseForUpdate();
                return;
            }
            catch (UpdateRuntimeChangedException error)
            {
                // 自更新 zip 不带运行时：这次发版的运行时和本机装的不一样，只能走安装包。
                LauncherLog.Write("update", $"更新需要重新安装（本机 {error.Installed} / 清单 {error.Required}）");
                ShowLauncherNotice("launcher.reinstall", _text.Get("updates"), _text.Get("updateRequiresReinstall"));
            }
            catch (OperationCanceledException)
            {
                // 用户点了取消：回到三个按钮，弹窗不关。
            }
            catch (Exception error) when (error is HttpRequestException or IOException or InvalidOperationException
                or InvalidDataException or System.Security.Cryptography.CryptographicException or JsonException
                or ArgumentException or UnauthorizedAccessException or SecurityException or Win32Exception)
            {
                LauncherLog.Write("update", $"更新下载失败：{error.Message}");
                ShowLauncherNotice("launcher.failure", _text.Get("updates"), UpdateFailureMessage(error));
            }
            finally
            {
                download?.Dispose();
                download = null;
                ShowIdleState();
            }
        }

        dialog.PrimaryButtonClick += async (sender, args) =>
        {
            if (!installing)
            {
                args.Cancel = true;
                await StartDownloadAsync();
            }
        };
        dialog.SecondaryButtonClick += (_, args) =>
        {
            if (installing)
                args.Cancel = true;
        };
        dialog.CloseButtonClick += (_, args) =>
        {
            if (installing)
            {
                args.Cancel = true;
                download?.Cancel();
                return;
            }
            LauncherRuntime.Settings.Updates.SkippedTag = version;
            LauncherRuntime.Save();
            CancelBackgroundDownload();
            ClearStagedUpdate();
        };

        _updateDialogOpen = true;
        ContentDialogResult result;
        try
        {
            result = await LauncherDialog.ShowSerializedAsync(dialog, "update");
        }
        catch (Exception error) when (error is System.Runtime.InteropServices.COMException
            or InvalidOperationException or UnauthorizedAccessException)
        {
            LauncherLog.Write("update", $"更新弹窗失败：{error.Message}");
            return;
        }
        finally
        {
            _updateDialogOpen = false;
            download?.Dispose();
            download = null;
            LaunchButton.Focus(FocusState.Keyboard);
        }

        if (result == ContentDialogResult.Primary)
            LauncherRuntime.Settings.Updates.SkippedTag = string.Empty;
    }



    /// <summary>
    /// 自更新 zip 不带运行时：下载之前先确认这台的运行时就是清单假设的那份。
    /// 对不上的话下面会抛 <see cref="UpdateRuntimeChangedException"/>，UI 提示走安装包。
    /// </summary>
    private static void EnsureUpdateRuntimeMatches(UpdateRelease release)
    {
        string installed = UpdateRuntimeIdentity.Capture(AppContext.BaseDirectory);
        if (!UpdateRuntimeIdentity.Matches(installed, release.Runtime))
            throw new UpdateRuntimeChangedException(installed, release.Runtime);
    }

    /// <summary>取某个版本的 release notes 原文；取不到返回空结果（没有日志不该挡住更新）。</summary>
    private static async Task<UpdateNotesResult> FetchUpdateNotesAsync(string version, Uri? feedUri, CancellationToken cancellation)
    {
        string repo = LauncherRuntime.Settings.Updates.NotesRepo;
        return await UpdateNotesClient.FetchAsync(version, feedUri, repo, cancellation).ConfigureAwait(true);
    }

    private async void UpdateInstallRequested(object? sender, EventArgs args)
    {
        if (_closed || _updateAction is not null || _updateFeed is null || _availableUpdate is null)
            return;
        await InstallReleaseAsync(_availableUpdate).ConfigureAwait(true);
    }

    private async Task InstallReleaseAsync(UpdateRelease release)
    {
        if (_closed || _updateAction is not null || _updateFeed is null)
            return;

        // 用户主动安装（含面板里的「仍然安装」）：把「该版本不再提醒」与旧回退屏蔽状态一并清掉。
        if (string.Equals(LauncherRuntime.Settings.Updates.SkippedTag, release.Version, StringComparison.OrdinalIgnoreCase))
        {
            LauncherRuntime.Settings.Updates.SkippedTag = string.Empty;
            LauncherRuntime.Save();
        }
        if (UpdateWatchdog.TryGetCurrentInstallDirectory() is { } installDirForManual)
            UpdateWatchdog.TryClearRollbackState(installDirForManual);

        using var action = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _updateAction = action;
        bool installFailed = false;
        PublishUpdateState(new UpdateUiSnapshot(UpdateUiActivity.Downloading, release.Version,
            IsWorking: true, SourceConfigured: true));
        try
        {
            bool launched = await DownloadAndStartUpdateAsync(release, action.Token,
                (received, total) =>
                {
                    if (_closed || action.IsCancellationRequested || total <= 0)
                        return;
                    double percent = Math.Clamp(received * 100d / total, 0, 100);
                    PreferencesPane.DispatcherQueue.TryEnqueue(() =>
                    {
                        if (!_closed && !action.IsCancellationRequested && ReferenceEquals(_updateAction, action))
                            PublishUpdateState(new UpdateUiSnapshot(UpdateUiActivity.Downloading, release.Version,
                                percent, IsWorking: true, SourceConfigured: true));
                    });
                }, () => PublishUpdateState(new UpdateUiSnapshot(UpdateUiActivity.StartingHelper, release.Version,
                    IsWorking: true, SourceConfigured: true)));
            if (!launched)
                return;
            _updateAction = null;
            CloseForUpdate();
        }
        catch (UpdateRuntimeChangedException error)
        {
            if (!_closed)
            {
                installFailed = true;
                // 自更新 zip 不带运行时：这次发版的运行时和本机装的不一样，只能走安装包。
                LauncherLog.Write("update", $"更新需要重新安装（本机 {error.Installed} / 清单 {error.Required}）");
                PublishUpdateState(new UpdateUiSnapshot(UpdateUiActivity.Failed, release.Version,
                    CanInstall: true, SourceConfigured: true));
                await ShowErrorDialogAsync(_text.Get("updates"), _text.Get("updateRequiresReinstall"))
                    .ConfigureAwait(true);
            }
        }
        catch (OperationCanceledException) when (action.IsCancellationRequested)
        {
        }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidOperationException
            or InvalidDataException or System.Security.Cryptography.CryptographicException or JsonException
            or ArgumentException or UnauthorizedAccessException or SecurityException or Win32Exception)
        {
            if (!_closed)
            {
                installFailed = true;
                PublishUpdateState(new UpdateUiSnapshot(UpdateUiActivity.Failed, release.Version,
                    CanInstall: true, SourceConfigured: true));
                await ShowErrorDialogAsync(_text.Get("updates"), UpdateFailureMessage(error))
                    .ConfigureAwait(true);
            }
        }
        finally
        {
            if (ReferenceEquals(_updateAction, action))
                _updateAction = null;
            if (!_closed && _updateAction is null && _availableUpdate is not null)
                PublishUpdateState(new UpdateUiSnapshot(installFailed ? UpdateUiActivity.Failed : UpdateUiActivity.Available,
                    _availableUpdate.Version, CanInstall: true, SourceConfigured: true));
        }
    }

    private string UpdateFailureMessage(Exception error) => error is UpdateHelperPathTooLongException
        ? _text.Get("updateHelperPathTooLong")
        : _text.Get("updateFailed") + "\n" + error.Message;

    /// <summary>
    /// 快照发出去之前补两样只读上下文：release 日志与「该版本不再提醒」的版本号。
    /// 设置页的更新面板靠它们显示日志预览与「已忽略 + 仍然安装」。
    /// </summary>
    private void PublishUpdateState(UpdateUiSnapshot snapshot)
    {
        _lastUpdateSnapshot = snapshot;
        RefreshTitleUpdates();
        string? notes = _availableUpdateNotes;
        var updateSettings = LauncherRuntime.Settings.Updates;
        string? skipped = updateSettings.SkippedTag;
#if DEBUG
        notes = _demoUpdateNotes ?? notes;
        skipped = _demoSkippedTag ?? skipped;
#endif
        PreferencesPane.SetUpdateSnapshot(snapshot with
            {
                Notes = notes,
                NotesFailed = string.IsNullOrWhiteSpace(notes) && _availableUpdateNotesFailed,
                SkippedTag = skipped,
                ProbeResults = _lastUpdateProbeResults,
                ActiveSourceLabel = _activeUpdateSourceLabel,
                AutoProbeSource = updateSettings.AutoProbeSource,
                PreferredSource = updateSettings.PreferredSource,
                UpdateMode = EffectiveUpdateMode(),
            },
            key => _text.Get(key));
    }

    private static UpdateFeedClient CreateUpdateOperationClient() =>
        new(OnlineOperation.Guard(LauncherConnectionHttp.CreateHandler(LauncherConnectionRuntime.Settings, LauncherNetworkScope.Download)));

    private async Task<bool> DownloadAndStartUpdateAsync(UpdateRelease release, CancellationToken token,
        Action<long, long> progress, Action startingHelper)
    {
        EnsureUpdateRuntimeMatches(release);
        CancelBackgroundDownload();
        string staging = UpdateStagingDirectory();
        string? existingPackage = _verifiedUpdatePackage;
        bool reusedStaged = false;
        string package;
        if (!string.IsNullOrWhiteSpace(existingPackage)
            && _availableUpdate is { } stagedRel
            && string.Equals(stagedRel.Version, release.Version, StringComparison.OrdinalIgnoreCase)
            && File.Exists(existingPackage))
        {
            package = existingPackage;
            reusedStaged = true;
            LauncherLog.Write("update", $"复用已验签的后台暂存更新包：{release.Version}");
        }
        else
        {
            using var feed = CreateUpdateOperationClient();
            using (var online = new OnlineOperation(OnlineFeature.Updates, token))
            {
                package = await feed.DownloadVerifiedAsync(release, staging, token, progress);
                online.Complete(true);
            }
            if (feed.LastDownloadFeedUri is { } dlFeed)
                LauncherLog.Write("update", $"更新包下载并验签通过：来源 {UpdateFeedClient.FormatSourceLabel(dlFeed)} ({dlFeed.Host})");
        }
        _verifiedUpdatePackage = package;
        try
        {
            if (_closed || token.IsCancellationRequested)
                return false;
            EnsureUpdateDataOutsideInstallation();
            startingHelper();
            using var helper = await UpdateHelperLauncher.LaunchAsync(release, package, LauncherBuildInfo.Version, token, relaunchAfterUpdate: true);
            if (reusedStaged)
                StagedUpdateStore.Clear(staging, package);
            return true;
        }
        finally
        {
            // LaunchAsync copies into its own transaction before starting the helper.
            // Release only this attempt's download, even if staging or startup failed.
            if (reusedStaged)
                StagedUpdateStore.Clear(staging, package);
            else
                UpdatePackageCleanup.Release(staging, package);
            _verifiedUpdatePackage = null;
        }
    }

    private static void LogUpdateProbeRanking(IReadOnlyList<UpdateFeedProbeResult> results, Uri? chosenFeed)
    {
        if (results.Count == 0)
            return;
        string summary = string.Join(" · ", results.Select(r =>
            r.Reachable ? $"{r.SourceLabel} {r.LatencyMs}ms" : $"{r.SourceLabel} {r.Error ?? "不可达"}"));
        string chosen = chosenFeed is not null ? $" → 选用 {UpdateFeedClient.FormatSourceLabel(chosenFeed)}" : string.Empty;
        LauncherLog.Write("update", $"更新源延迟测速：{summary}{chosen}");
    }

    private static void EnsureUpdateDataOutsideInstallation()
    {
        LauncherPaths.EnsureDataOutsideInstallation(LauncherPaths.DataDir);
        var settings = LauncherRuntime.Settings;
        foreach (string path in new[] { settings.GameDir, settings.DeployRoot, settings.ShaderRoot, settings.Saves.Dir, settings.Saves.BackupDir }
                     .Concat(settings.Installed.Values.Select(port => port.PortDir)))
        {
            if (Path.IsPathFullyQualified(path))
                LauncherPaths.EnsureDataOutsideInstallation(path);
        }
    }

    private static bool HasCustomUpdateRoot() =>
        Environment.GetEnvironmentVariable("LAUNCHER_UPDATE_DATA_DIR") is { } root && Path.IsPathFullyQualified(root);

    private static string? DefaultUpdateStagingDirectory()
    {
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.IsPathFullyQualified(local) ? Path.Combine(local, "Ramirinko", "LauncherVI", "Updates", "staging") : null;
    }

    private static string UpdateStagingDirectory()
    {
        EnsureUpdateDataOutsideInstallation();
        string? configured = Environment.GetEnvironmentVariable("LAUNCHER_UPDATE_DATA_DIR");
        string staging = configured is not null && Path.IsPathFullyQualified(configured)
            ? Path.Combine(Path.GetFullPath(configured), "staging")
            : DefaultUpdateStagingDirectory() ?? throw new IOException("The local update staging directory is unavailable.");
        EnsureUpdatePath(staging);
        Directory.CreateDirectory(staging);
        EnsureUpdatePath(staging);
        return staging;
    }

    private static void EnsureUpdatePath(string path)
    {
        for (string? current = Path.GetFullPath(path); current is not null; current = Path.GetDirectoryName(current))
        {
            if (!Directory.Exists(current) && !File.Exists(current))
                continue;
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Update staging cannot use a reparse point.");
        }
    }

    internal static bool IsUpdateHealthProbeActive()
    {
        string[] arguments = Environment.GetCommandLineArgs();
        return arguments.Length > 1 && arguments[1] == "--launchervi-health-v1";
    }

    private async Task ReportUpdateHealthIfRequestedAsync()
    {
        string[] arguments = Environment.GetCommandLineArgs().Skip(1).ToArray();
        if (arguments.Length == 0 || arguments[0] != "--launchervi-health-v1")
            return;

        try
        {
            // 放到线程池执行：不占用也不等待 WinUI DispatcherQueue，避免启动阶段插件/主题渲染阻塞握手。
            bool ready = await Task.Run(
                () => UpdateHealthReporter.ReportIfRequestedAsync(arguments, _lifetime.Token),
                _lifetime.Token).ConfigureAwait(false);
            LauncherLog.Write("update", ready
                ? $"自更新健康检查握手完成（READY，version={arguments.ElementAtOrDefault(3) ?? "?"}）"
                : "自更新健康检查握手未收到 READY 确认");
            if (ready)
                App.RecoverWorkshop();
        }
        catch (Exception error) when (error is IOException or OperationCanceledException or TimeoutException or ArgumentException)
        {
            LauncherLog.Write("update", $"自更新健康检查握手失败：{error.GetType().Name}: {error.Message}");
            Trace.TraceError("Update health handshake failed: {0}", error.GetType().Name);
        }
    }
}
