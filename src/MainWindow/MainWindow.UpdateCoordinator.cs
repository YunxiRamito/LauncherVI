using LauncherVI.Engine;
using LauncherVI.Updates;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private readonly StartupUpdateCheck _startupUpdate = new();
    private readonly UpdateNotesRequest _updateNotesRequest = new();

    private StartupUpdateCheck.State ReadUpdateState() => new(_availableUpdate, _closed || _exitRequested,
        EffectiveUpdateMode() == UpdateSettings.ModeManual, PreparationReady,
        GameOrLaunchActive, _preparingUpdate.Busy);

    private Task ScheduleStartupUpdateCheckAsync(TimeSpan delay) =>
        _modules.Update.RunAsync("startup-update", () => _startupUpdate.RunAsync(
            delay, _modules.Update.Token, LoadStagedUpdateOnStartupAsync, ReadUpdateState,
            interactive => CheckForUpdatesAsync(interactive), ResumeSilentUpdate, _startupUpdate.Defer));

    /// <summary>
    /// 检查只刷新原位状态。用户主动查看详情时才打开说明对话框。
    /// </summary>
    private async Task CheckForUpdatesAsync(bool interactive, bool verifyRequiredUpdate = false,
        CancellationToken cancellation = default)
    {
        if (cancellation.IsCancellationRequested || _modules.Update.Token.IsCancellationRequested) return;
        if (_startupUpdate.DeferDuringRestore(interactive)) return;
        var network = _network.NetworkToken;
        switch (UpdateDiscovery.Admit(interactive, verifyRequiredUpdate,
            _closed || _exitRequested || _backgroundDownload.Busy || _updateHandoffInProgress || _updateOperation.Busy,
            _requiredDialogId is not null, EffectiveUpdateMode() == UpdateSettings.ModeManual,
            network.IsCancellationRequested || _network.ManualOffline,
            _updateStartup.Configured))
        {
            case UpdateDiscovery.Admission.Skip:
                return;
            case UpdateDiscovery.Admission.Offline:
                PreferencesPane.ShowLauncherCheckHint(_text.Get("updateCheckOfflineHint"));
                return;
            case UpdateDiscovery.Admission.NotConfigured:
                PublishUpdateState(new UpdateUiSnapshot(UpdateUiActivity.NotConfigured));
                PreferencesPane.ShowLauncherCheckHint(_text.Get("updateNotConfiguredHint"));
                return;
        }

        var settings = _settingsSession.Current.Updates;
        var query = new UpdateDiscovery(!interactive && !verifyRequiredUpdate, settings.AutoProbeSource,
            settings.PreferredSource, RequiredReleaseFilter);
        if (verifyRequiredUpdate && query.RequiredRelease is null) return;
        UpdateCheck.State Read()
        {
            var live = _settingsSession.Current.Updates;
            return new(_closed || _exitRequested, _network.NetworkToken, EffectiveUpdateMode() == UpdateSettings.ModeManual,
                live.AutoProbeSource, live.PreferredSource, RequiredReleaseFilter, _availableUpdate,
                _verifiedUpdatePackage, _backgroundDownload.Busy);
        }

        await UpdateCheck.RunAsync(query, interactive, LauncherBuildInfo.Version, _updateOperation,
            _lastUpdateSnapshot.Activity, Read, CreateUpdateOperationClient,
            snapshot => _modules.Update.TryRun("update.publish", () => PublishUpdateState(snapshot)), Bind,
            error =>
            {
                LauncherLog.Write("update", $"检查更新失败：{error.GetType().Name}");
                if (!_closed && interactive)
                    ShowLauncherNotice("launcher.check", _text.Get("updates"), _text.Get("updateFailed"));
            }, () => _modules.Update.TryRun("update.resume", ResumeSilentUpdate),
            release => _ = _modules.Update.RunAsync("update.notes", () => CompleteUpdateNotesAsync(release, _modules.Update.Token)),
            _modules.Update.Token, cancellation, network);

        void Bind(UpdateCheck.Result result)
        {
            _updateSelection.Accept(result, ClearStagedUpdate, _updateNotesRequest);
            _availableUpdateNotes = null;
            _availableUpdateNotesFailed = false;
            _modules.Update.TryRun("update.source", () => DisplaySource(result));
        }

        void DisplaySource(UpdateCheck.Result result)
        {
            var (release, decision, _, _) = result;
            if (query.AutoProbe)
                LogUpdateProbeRanking(result.Probes, release?.FeedUri ?? result.ActiveFeed);
            else if (result.ActiveFeed is { } activeFeed)
                LauncherLog.Write("update", $"更新源（固定模式，未测速）：使用 {UpdateFeedClient.FormatSourceLabel(activeFeed)} ({activeFeed.Host})");

            _lastUpdateProbeResults = query.AutoProbe ? result.Probes : [];
            _activeUpdateSourceLabel = release is not null
                ? UpdateFeedClient.FormatSourceLabel(release.FeedUri)
                : result.ActiveFeed is { } verifiedFeed
                    ? UpdateFeedClient.FormatSourceLabel(verifiedFeed)
                    : result.Probes.FirstOrDefault(r => r.Reachable)?.SourceLabel;
            if (release is null)
            {
                LauncherLog.Write("update", $"检查更新：签名清单验签通过，本机 {LauncherBuildInfo.Version} 已是最新");
                return;
            }

            LauncherLog.Write("update", $"检查更新：发现新版本 {release.Version}（来源 {UpdateFeedClient.FormatSourceLabel(release.FeedUri)} / {release.FeedUri.Host}）");

            if (decision.ClearedVersion is { } cleared)
                LauncherLog.Write("update", $"发现更新版本 {release.Version}，已自动清除曾触发回退版本 {cleared} 的跳过状态");
            else if (decision.Blocked && !interactive)
                LauncherLog.Write("update", $"已跳过曾触发自动回退的版本 {release.Version}");
        }
    }

    private Task<UpdateNotesResult?> ReadUpdateNotesAsync(UpdateRelease release, CancellationToken cancellation) =>
        _updateNotesRequest.ReadAsync(cancellation, () => _network.NetworkToken,
            token => FetchUpdateNotesAsync(release.Version, release.FeedUri, token),
            () => !_closed && !_exitRequested && ReferenceEquals(release, _availableUpdate),
            error => LauncherLog.Write("update", $"读取版本说明失败：{error.GetType().Name}"));

    private async Task CompleteUpdateNotesAsync(UpdateRelease release, CancellationToken cancellation)
    {
        if (await ReadUpdateNotesAsync(release, cancellation) is not { } result ||
            _closed || _exitRequested || cancellation.IsCancellationRequested || !ReferenceEquals(release, _availableUpdate))
            return;
        _availableUpdateNotes = result.Notes;
        _availableUpdateNotesFailed = result.Failed;
        PublishUpdateState(_lastUpdateSnapshot);
    }

    // Only a prepared helper can promise automatic installation at exit.
    private UpdateUiSnapshot WithExitReadiness(UpdateUiSnapshot snapshot) =>
        snapshot.Activity is UpdateUiActivity.ReadyToInstall or UpdateUiActivity.Available
            && _availableUpdate is { } release
            ? snapshot with { Activity = ReadyForExit(release)
                ? UpdateUiActivity.ReadyToInstall : UpdateUiActivity.Available }
            : snapshot;

    private bool ReadyForExit(UpdateRelease release) => PreparationReady
        && EligibleForSilentUpdate(release) && _verifiedUpdatePackage?.Matches(release) == true;

    private bool EligibleForSilentUpdate(UpdateRelease release) =>
        _updateSelection.AllowsSilent(release, EffectiveUpdateMode() == UpdateSettings.ModeSilent,
            RequiredReleaseFilter is not null || RequiredUpdateBlocking, _settingsSession.Current.Updates.SkippedTag);

    private void ResumeSilentUpdate() =>
        _updateSelection.ResumeSilent(_startupUpdate,
            _closed || _exitRequested || _updateHandoffInProgress || _updateOperation.Busy || _backgroundDownload.Busy,
            GameOrLaunchActive, _preparingUpdate.Busy, PreparationReady, _network.ManualOffline, EligibleForSilentUpdate,
            package => _ = _modules.Update.RunAsync("update.prepare", () => PrepareSilentUpdateAsync(package)),
            release => _ = _modules.Update.RunAsync("update.download", () => StartBackgroundDownloadAsync(release)));
}
