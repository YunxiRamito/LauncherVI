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
    private readonly UpdateSelection _updateSelection = new();
    private UpdateRelease? _availableUpdate => _updateSelection.Release;
    private VerifiedUpdatePackage? _verifiedUpdatePackage => _updateSelection.Package;
    private readonly SilentPreparation<UpdateHelperLauncher.PreparedUpdate> _preparingUpdate = new();
    private bool _updateHandoffInProgress;
    private bool _closingForExplicitUpdate;
    private readonly UpdateOperation _backgroundDownload = new();
    // 上一次检查拿到的 release 日志（markdown 原文）：弹窗和设置页共用，不重复抓取。
    private string? _availableUpdateNotes;
    private bool _availableUpdateNotesFailed;
    private IReadOnlyList<UpdateFeedProbeResult>? _lastUpdateProbeResults;
    private string? _activeUpdateSourceLabel;
    private UpdateUiSnapshot _lastUpdateSnapshot = new(UpdateUiActivity.Idle);
    private readonly UpdateOperation _updateOperation = new();
    private bool _updateDialogOpen;
    private bool _updateBlockedByRollback => _updateSelection.Blocked;

    private void InitializeUpdateSupport()
    {
#if DEBUG
        // 只有 Debug 构建才有这个演示入口（见 MainWindow.UpdateDemo.cs）。
        _ = _modules.Update.RunAsync("update.demo", RunUpdateDialogDemoIfRequestedAsync);
#endif
        try
        {
            if (!_updateStartup.Configure(() => _verifiedUpdatePackage?.FilePath))
            {
                PublishUpdateState(new UpdateUiSnapshot(UpdateUiActivity.NotConfigured));
                return;
            }
            PublishUpdateState(new UpdateUiSnapshot(UpdateUiActivity.Idle, SourceConfigured: true));
            _settingsSession.Game.Changed += OnUpdateGameStateChanged;
            _ = _modules.Update.RunAsync("ScheduleStartupUpdateCheck", () => ScheduleStartupUpdateCheckAsync(TimeSpan.FromSeconds(8)));
        }
        catch (Exception error) when (error is InvalidDataException or InvalidOperationException or CryptographicException)
        {
            LauncherLog.Write("update", $"更新信任材料载入失败：{error.GetType().Name}");
            PublishUpdateState(new UpdateUiSnapshot(UpdateUiActivity.Failed));
        }
    }

    private string EffectiveUpdateMode() => _settingsSession.Current.Updates.EffectiveMode();

    private async Task<bool> LoadStagedUpdateOnStartupAsync()
    {
        bool Current() => !_closed && !_exitRequested && !_updateHandoffInProgress;
        var release = await _updateSelection.RestoreAsync(_staging.LoadAsync, Current, _modules.Update.Token);
        if (release is null) return false;
        _modules.Update.TryRun("update.restored", () =>
        {
            _activeUpdateSourceLabel = UpdateFeedClient.FormatSourceLabel(release.FeedUri);
            PublishUpdateState(new UpdateUiSnapshot(UpdateUiActivity.ReadyToInstall, release.Version,
                CanInstall: true, SourceConfigured: true));
        });
        return true;
    }

    private void ClearStagedUpdate() => _updateSelection.Clear(
        () => _modules.Update.Cleanup("update.invalidate", InvalidatePreparedUpdate), _staging.Clear);

    private void CancelBackgroundDownload() => _backgroundDownload.Stop();

    private bool GameOrLaunchActive =>
        _launchInFlight || _settingsSession.Game.IsRunning || AnyGameRunning;

    private void OnUpdateGameStateChanged() =>
        _startupUpdate.GameChanged(() => _settingsSession.Game.IsRunning,
            () => _closed || _exitRequested || _modules.Update.Token.IsCancellationRequested,
            _backgroundDownload, _preparingUpdate.Busy, _preparingUpdate.Cancel,
            action => DispatcherQueue.TryEnqueue(() => action()), ResumeSilentUpdate);

    private bool PreparationReady => _preparingUpdate.ReadyFor(_verifiedUpdatePackage);

    private void InvalidatePreparedUpdate()
    {
        try { _preparingUpdate.Invalidate(); }
        finally { _startupUpdate.Wake(); }
    }

    private async Task PrepareSilentUpdateAsync(VerifiedUpdatePackage package)
    {
        bool Current() => !_closed && !_exitRequested && ReferenceEquals(_verifiedUpdatePackage, package);
        try
        {
            await _preparingUpdate.PrepareAsync(package, LauncherBuildInfo.Version,
                _staging.EnsureUpdateDataOutsideInstallation, _modules.Update.Token,
                () => Current() && _availableUpdate is { } release && package.Matches(release)
                && EligibleForSilentUpdate(release), () =>
            {
                if (_lastUpdateSnapshot.Activity == UpdateUiActivity.Available)
                    PublishUpdateState(_lastUpdateSnapshot);
                LauncherLog.Write("update", $"更新 {package.Release.Version} 已完成交接准备，正常退出后应用。");
            }, () =>
            {
                if (!Current()) return;
                ClearStagedUpdate();
                LauncherLog.Warn("update", "暂存包校验失败，下次检查将重新下载：UpdatePackageChangedException");
            }, () =>
            {
                _startupUpdate.Wake();
                if (!_closed && _startupUpdate.ResumePending && !GameOrLaunchActive) ResumeSilentUpdate();
            });
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or InvalidDataException
            or UnauthorizedAccessException or SecurityException or Win32Exception or CryptographicException or ArgumentException)
        {
            LauncherLog.Warn("update", $"暂未完成更新交接准备，保留已下载的包：{error.GetType().Name}");
        }
    }

    private void TryLaunchStagedUpdateOnExit()
    {
        if (_availableUpdate is not { } release || _verifiedUpdatePackage is not { } package) return;
        UpdateExitState State() => new(_exitRequested, _closingForExplicitUpdate, _updateHandoffInProgress,
            _backgroundDownload.Busy, Environment.HasShutdownStarted, _updateStartup.Crashed,
            _updateOperation.Busy, GameOrLaunchActive);
        bool Current() => ReferenceEquals(release, _availableUpdate) && ReferenceEquals(package, _verifiedUpdatePackage)
            && EligibleForSilentUpdate(release);
        try
        {
            if (!_preparingUpdate.ApplyOnExit(_portOperation, release, package, LauncherBuildInfo.Version,
                State, Current, _staging.EnsureUpdateDataOutsideInstallation)) return;
            LauncherLog.Write("update", $"退出时已交接静默更新 {release.Version}，不会重新打开启动器。");
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or InvalidDataException
            or UnauthorizedAccessException or SecurityException or Win32Exception or ArgumentException)
        {
            LauncherLog.Warn("update", $"退出时未能交接更新，暂存包已保留：{error.GetType().Name}");
        }
    }

    private void StartPendingUpdatePromotionWatchdog() =>
        _ = _modules.Update.RunAsync("update.promotion", () =>
            _updateStartup.PromoteAsync(_modules.Plugin, () => _pluginHost?.CleanupLegacyDanmaku(),
                () => { if (_verifiedUpdatePackage is not null) ResumeSilentUpdate(); }));

    private void UpdateCheckRequested(object? sender, EventArgs args) =>
        _ = _modules.Update.RunAsync("update.check", () => CheckForUpdatesAsync(interactive: true));

    private bool UpdatePreferenceSaved(bool saved)
    {
        if (!saved)
        {
            PublishUpdateState(_lastUpdateSnapshot);
            string message = PreferencesPane.ShowUpdatePreferenceFailure(key => _text.Get(key));
            ShowLauncherNotice("launcher.preference", _text.Get("updates"), message);
        }
        return saved;
    }

    private async Task<string> TrackPackageDownloadAsync(UpdateFeedClient feed, UpdateRelease release,
        string staging, CancellationToken token, Action<int> progress, bool background)
    {
        var dispatcher = DispatcherQueue;
        var network = new UpdateNetworkSession(() => _network.NetworkToken);
        using var reports = new UpdateDownloadProgress(token, network, callback => dispatcher.TryEnqueue(() => callback()),
            percent =>
            {
                if (!_closed && !_exitRequested && !_updateHandoffInProgress && ReferenceEquals(release, _availableUpdate))
                    progress(percent);
            });
        return await new UpdatePackageTransfer(_updateCoordinator, _text.Get, network)
            .DownloadAsync(feed, release, staging, token, reports.Report, background);
    }

    private Task StartBackgroundDownloadAsync(UpdateRelease release)
    {
        bool Current() => !_closed && !_exitRequested && ReferenceEquals(_availableUpdate, release);
        bool Eligible() => !_updateOperation.Busy && !_network.ManualOffline &&
            !_updateHandoffInProgress && EligibleForSilentUpdate(release) && !GameOrLaunchActive;

        return BackgroundUpdate.RunAsync(_backgroundDownload, release, _modules.Update.Token, () => _network.NetworkToken, Current, Eligible,
            DownloadAsync, PublishUpdateState, Accept, DisplaySource,
            error => _modules.Update.Report("update.download.display", error),
            error => LauncherLog.Write("update", $"后台静默下载失败（回落为手动提示）：{error.GetType().Name}"),
            () =>
            {
                if (!_closed && !_exitRequested && (_startupUpdate.ResumePending || _verifiedUpdatePackage?.Matches(release) == true))
                    ResumeSilentUpdate();
            });

        async Task<BackgroundUpdate.Download> DownloadAsync(CancellationToken token, Action<int> progress)
        {
            EnsureUpdateRuntimeMatches(release);
            using var feed = CreateUpdateOperationClient();
            string staging = _staging.UpdateStagingDirectory();
            string package = await TrackPackageDownloadAsync(feed, release, staging, token, progress, background: true);
            return new(staging, package, feed.LastDownloadFeedUri);
        }

        void Accept(VerifiedUpdatePackage verified)
        {
            if (!_updateSelection.Accept(release, verified))
                throw new InvalidOperationException("Update selection changed during download.");
        }

        void DisplaySource(Uri? source)
        {
            if (source is { } dlFeed)
            {
                _activeUpdateSourceLabel = UpdateFeedClient.FormatSourceLabel(dlFeed);
                LauncherLog.Write("update", $"后台静默更新包已就绪：{release.Version}（来源 {_activeUpdateSourceLabel} / {dlFeed.Host}），正在准备退出时交接");
            }
            else
            {
                LauncherLog.Write("update", $"后台静默更新包已就绪：{release.Version}，正在准备退出时交接");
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
        string? notesOverride = null, bool notesFailedOverride = false, bool preview = false)
    {
        if (_closed || _updateDialogOpen || Root.XamlRoot is not { } xamlRoot)
            return;

        var displayed = preview ? null : _availableUpdate;
        if (!preview && (displayed is null || !string.Equals(displayed.Version, version, StringComparison.OrdinalIgnoreCase))) return;
        var session = new UpdateDialogSession<UpdateRelease>(displayed, () => _availableUpdate,
            () => !_closed && !_exitRequested && !action.IsCancellationRequested && (preview || _updateOperation.Owns(action)));
        if (!session.Current()) return;
        string notes = notesOverride ?? string.Empty;
        bool notesFailed = notesFailedOverride;
        if (notesOverride is null && !notesFailed && !_updateNotesRequest.Busy && displayed is { } currentRelease)
        {
            var fetched = await ReadUpdateNotesAsync(currentRelease, action.Token);
            if (!session.Current()) return;
            notes = fetched?.Notes ?? string.Empty;
            notesFailed = fetched?.Failed ?? false;
        }
        if (string.IsNullOrWhiteSpace(notes))
            notes = _text.Get(notesFailed ? "updateDialogNotesFailed" : "updateDialogNotesUnavailable");
        if (_closed || _exitRequested || action.IsCancellationRequested)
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

        bool isStagedReady = displayed is { } stagedCandidate
            && string.Equals(stagedCandidate.Version, version, StringComparison.OrdinalIgnoreCase)
            && ReadyForExit(stagedCandidate);
        var dialog = LauncherDialog.Create(xamlRoot, theme, _text.Get("updateDialogHeading"), content,
            primaryButtonText: _text.Get(isStagedReady ? "updateDialogRestartInstall" : "updateDialogInstall"),
            secondaryButtonText: _text.Get(isStagedReady ? "updateDialogApplyOnExit" : "updateDialogLater"),
            closeButtonText: _text.Get("updateDialogIgnore"),
            defaultButton: ContentDialogButton.Primary);
        // Esc / 「稍后」「忽略」「取消」都只是把这次更新提示推掉，算返回手势；
        // 「立即安装」是提交，不接音效。
        AttachDialogBackSound(dialog);

        var download = new UpdateOperation();

        void ShowIdleState()
        {
            if (_closed || _exitRequested || _updateHandoffInProgress) return;
            overlay.Visibility = Visibility.Collapsed;
            progressBar.IsIndeterminate = true;
            progressText.Text = string.Empty;
            dialog.PrimaryButtonText = _text.Get("updateDialogInstall");
            dialog.SecondaryButtonText = _text.Get("updateDialogLater");
            dialog.CloseButtonText = _text.Get("updateDialogIgnore");
            dialog.IsPrimaryButtonEnabled = true;
            dialog.IsSecondaryButtonEnabled = true;
        }

        async Task StartDownloadAsync(CancellationToken token)
        {
            if (session.Target is not { } release) return;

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

            void Report(int whole)
            {
                if (!session.Current() || !download.IsActive(token)) return;
                string caption = string.Format(CultureInfo.CurrentCulture,
                    _text.Get("updateDialogDownloadingFormat"), whole);
                progressBar.IsIndeterminate = false;
                progressBar.Value = whole;
                progressText.Text = caption;
                dialog.PrimaryButtonText = caption;
            }

            try
            {
                bool launched = await DownloadAndStartUpdateAsync(release, token, Report, () =>
                    {
                        progressText.Text = _text.Get("updateDialogStartingHelper");
                    }).ConfigureAwait(true);
                if (!launched)
                    return;
                _updateOperation.End(action);
            }
            catch (UpdateRuntimeChangedException error)
            {
                if (!session.Current() || !download.IsActive(token)) return;
                // 自更新 zip 不带运行时：这次发版的运行时和本机装的不一样，只能走安装包。
                LauncherLog.Write("update", $"更新需要重新安装（本机 {error.Installed} / 清单 {error.Required}）");
                ShowLauncherNotice("launcher.reinstall", _text.Get("updates"), _text.Get("updateRequiresReinstall"));
                return;
            }
            catch (OperationCanceledException)
            {
                // 用户点了取消：回到三个按钮，弹窗不关。
                return;
            }
            catch (Exception error) when (error is HttpRequestException or IOException or InvalidOperationException
                or InvalidDataException or System.Security.Cryptography.CryptographicException or JsonException
                or ArgumentException or UnauthorizedAccessException or SecurityException or Win32Exception)
            {
                if (!session.Current() || !download.IsActive(token)) return;
                LauncherLog.Write("update", $"更新下载失败：{error.GetType().Name}");
                ShowLauncherNotice("launcher.failure", _text.Get("updates"), UpdateFailureMessage(error));
                return;
            }
            try { dialog.Hide(); }
            finally { CloseForUpdate(); }
        }

        dialog.PrimaryButtonClick += (sender, args) =>
        {
            args.Cancel = true;
            _ = _modules.Update.RunAsync("update.install", () =>
                download.RunAsync(action.Token, StartDownloadAsync, ShowIdleState));
        };
        dialog.SecondaryButtonClick += (_, args) =>
        {
            if (download.Busy)
                args.Cancel = true;
        };
        dialog.CloseButtonClick += (_, args) =>
        {
            if (download.Busy)
            {
                args.Cancel = true;
                download.Cancel();
                return;
            }
            if (!UpdatePreferenceSaved(session.Ignore(() => _updateWrites.SkipVersion(version),
                CancelBackgroundDownload, ClearStagedUpdate))) args.Cancel = true;
        };
        dialog.Closing += (_, args) =>
        {
            if (!args.Cancel && !_updateHandoffInProgress) download.Stop();
        };

        _updateDialogOpen = true;
        try
        {
            await LauncherDialog.TryShowSerializedAsync(dialog, "update",
                session.Current);
        }
        catch (Exception error) when (error is System.Runtime.InteropServices.COMException
            or InvalidOperationException or UnauthorizedAccessException)
        {
            LauncherLog.Write("update", $"更新弹窗失败：{error.GetType().Name}");
            return;
        }
        finally
        {
            _updateDialogOpen = false;
            download.Stop();
            if (!_closed && !_exitRequested) LaunchButton.Focus(FocusState.Keyboard);
        }
    }



    /// <summary>
    /// 自更新 zip 不带运行时：下载之前先确认这台的运行时就是清单假设的那份。
    /// 对不上的话下面会抛 <see cref="UpdateRuntimeChangedException"/>，UI 提示走安装包。
    /// </summary>
    private static void EnsureUpdateRuntimeMatches(UpdateRelease release)
    {
        string installed = UpdateRuntimeIdentity.Capture(AppContext.BaseDirectory);
        if (!UpdateRuntimeIdentity.Matches(installed, release.Runtime) || !release.HasRequiredFonts(AppContext.BaseDirectory))
            throw new UpdateRuntimeChangedException(installed, release.Runtime);
    }

    /// <summary>取某个版本的 release notes 原文；取不到返回空结果（没有日志不该挡住更新）。</summary>
    private async Task<UpdateNotesResult> FetchUpdateNotesAsync(string version, Uri? feedUri, CancellationToken cancellation)
    {
        string repo = _settingsSession.Current.Updates.NotesRepo;
        return await UpdateNotesClient.FetchAsync(version, feedUri, repo, cancellation).ConfigureAwait(true);
    }

    private void UpdateInstallRequested(object? sender, EventArgs args)
    {
        if (_closed || _updateOperation.Busy || !_updateStartup.Configured || _availableUpdate is not { } release)
            return;
        _ = _modules.Update.RunAsync("update.install", () => InstallReleaseAsync(release));
    }

    private async Task InstallReleaseAsync(UpdateRelease release)
    {
        if (_closed || _exitRequested || _updateOperation.Busy || !_updateStartup.Configured || _startupUpdate.Restoring)
            return;
        if (GameOrLaunchActive || _portOperation.IsBusy)
        {
            ShowLauncherNotice("launcher.busy", _text.Get("updates"), _text.Get("shaderCleanupBusy"));
            return;
        }

        await UpdateInstall.RunExplicitAsync(_updateOperation, release, _modules.Update.Token,
            () => !_closed && !_exitRequested && ReferenceEquals(release, _availableUpdate),
            () => !string.Equals(_settingsSession.Current.Updates.SkippedTag, release.Version, StringComparison.OrdinalIgnoreCase)
                || UpdatePreferenceSaved(_updateWrites.SkipVersion(string.Empty)),
            () => _verifiedUpdatePackage?.Matches(release) == true,
            (token, progress, starting) => DownloadAndStartUpdateAsync(release, token, progress, starting),
            PublishUpdateState, ShowFailureAsync, CloseForUpdate);

        Task ShowFailureAsync(Exception error)
        {
            if (error is UpdateRuntimeChangedException runtime)
            {
                LauncherLog.Write("update", $"更新需要重新安装（本机 {runtime.Installed} / 清单 {runtime.Required}）");
                return ShowErrorDialogAsync(_text.Get("updates"), _text.Get("updateRequiresReinstall"));
            }
            return ShowErrorDialogAsync(_text.Get("updates"), UpdateFailureMessage(error));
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
        snapshot = WithExitReadiness(snapshot);
        _lastUpdateSnapshot = snapshot;
        RefreshTitleUpdates();
        string? notes = _availableUpdateNotes;
        var updateSettings = _settingsSession.Current.Updates;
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

    private UpdateFeedClient CreateUpdateOperationClient() =>
        new(_network.CreateHandler(LauncherNetworkScope.Download));

    private async Task<bool> DownloadAndStartUpdateAsync(UpdateRelease release, CancellationToken token,
        Action<int> progress, Action startingHelper)
    {
        bool Current() => !_closed && !_exitRequested && ReferenceEquals(release, _availableUpdate);
        var result = await UpdateInstall.SelectAsync(release, token, Current,
            () => GameOrLaunchActive || _portOperation.IsBusy, () => EnsureUpdateRuntimeMatches(release),
            CancelBackgroundDownload, () => _verifiedUpdatePackage, ClearStagedUpdate, () => _network.NetworkToken,
            _staging.UpdateStagingDirectory, DownloadAsync, InstallAsync);
        if (result == UpdateInstall.Result.Busy)
            ShowLauncherNotice("launcher.busy", _text.Get("updates"), _text.Get("shaderCleanupBusy"));
        else if (result == UpdateInstall.Result.Offline)
            ShowLauncherNotice("launcher.offline", _text.Get("updates"), _text.Get("contentCheckOffline"));
        return result == UpdateInstall.Result.Started;

        async Task<string> DownloadAsync(string staging)
        {
            using var feed = CreateUpdateOperationClient();
            var path = await TrackPackageDownloadAsync(feed, release, staging, token, progress, background: false);
            if (feed.LastDownloadFeedUri is { } dlFeed)
                LauncherLog.Write("update", $"更新包下载并验签通过：来源 {UpdateFeedClient.FormatSourceLabel(dlFeed)} ({dlFeed.Host})");
            return path;
        }

        Task<UpdateInstall.Result> InstallAsync(UpdateInstall.Selection selected)
        {
            var (staging, package, session, ownsSelection) = selected;
            if (session is null)
                LauncherLog.Write("update", $"复用已验签的后台暂存更新包：{release.Version}");
            var install = new UpdateInstall(_portOperation, ownsSelection, () => GameOrLaunchActive,
                active => _updateHandoffInProgress = active, startingHelper, session, () => _network.NetworkToken);
            return install.InstallAsync(release, staging, package, session is null, LauncherBuildInfo.Version,
                _staging.EnsureUpdateDataOutsideInstallation, token);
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
}
