using System.IO;
using System.Net.Http;
using System.Text.Json;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace LauncherVI;

/// <summary>
/// Port update lifecycle: the automatic check that runs shortly after startup,
/// the periodic recheck driven by the settings interval, the manual check, and
/// applying one or all pending updates.
///
/// Mirrors the source launcher's cloud-control behaviour: adopted (locally built
/// or hand-copied) ports are never part of cloud updates, and silent update only
/// redeploys in the background without stealing focus or interrupting the user.
/// </summary>
public sealed partial class MainWindow
{
    private const int PortUpdateStartupDelayMs = 4000;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _portUpdateTimer;
    private CancellationTokenSource? _portUpdateAction;
    private bool _portUpdateRunning;

    private void InitializePortUpdates()
    {
        PreferencesPane.PortUpdateCheckRequested += PortUpdateCheckRequested;
        PreferencesPane.PortUpdateApplyAllRequested += PortUpdateApplyAllRequested;
        PreferencesPane.PortUpdateApplyRequested += PortUpdateApplyOne;
        PreferencesPane.PortAutoCheckChanged += PortAutoCheckChanged;
        PreferencesPane.PortAutoApplyChanged += PortAutoApplyChanged;
        PreferencesPane.PortIntervalChanged += PortIntervalChanged;

        RefreshPortUpdatePanel();
        ArmPortUpdateTimer();

        // The first automatic check waits so startup never competes with network I/O.
        if (LauncherRuntime.Settings.Updates.AutoCheck && LauncherUpdates.ShouldCheck(LauncherRuntime.Settings))
        {
            _ = Task.Delay(PortUpdateStartupDelayMs, _lifetime.Token).ContinueWith(_ =>
            {
                if (_closed)
                    return;
                DispatcherQueue.TryEnqueue(() => _ = RunPortUpdateCheckAsync(automatic: true));
            }, TaskContinuationOptions.OnlyOnRanToCompletion);
        }
    }

    private void DisposePortUpdates()
    {
        if (_portUpdateTimer is not null)
        {
            _portUpdateTimer.Stop();
            _portUpdateTimer = null;
        }
        _portUpdateAction?.Cancel();
        _portUpdateAction?.Dispose();
        _portUpdateAction = null;
    }

    /// <summary>Re-arm the periodic timer whenever the interval or the switch changes.</summary>
    private void ArmPortUpdateTimer()
    {
        _portUpdateTimer?.Stop();
        _portUpdateTimer = null;

        var settings = LauncherRuntime.Settings.Updates;
        if (!settings.AutoCheck)
            return;

        int minutes = Math.Max(5, settings.IntervalMinutes > 0 ? settings.IntervalMinutes : 60);
        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromMinutes(minutes);
        timer.IsRepeating = true;
        timer.Tick += (_, _) =>
        {
            if (_closed || _portUpdateRunning || !LauncherUpdates.ShouldCheck(LauncherRuntime.Settings))
                return;
            _ = RunPortUpdateCheckAsync(automatic: true);
        };
        timer.Start();
        _portUpdateTimer = timer;
    }

    private void RefreshPortUpdatePanel()
    {
        var settings = LauncherRuntime.Settings.Updates;
        PreferencesPane.SetPortUpdateState(settings.LastResult, settings, _portUpdateRunning, null, null);
        UpdatePortUpdateChip(settings.LastResult);
    }

    private void PortUpdateCheckRequested(object? sender, EventArgs args) => _ = RunPortUpdateCheckAsync(automatic: false);

    private async Task RunPortUpdateCheckAsync(bool automatic)
    {
        if (_closed || _portUpdateRunning)
            return;

        _portUpdateRunning = true;
        using var action = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _portUpdateAction = action;
        try
        {
            if (!automatic)
                PreferencesPane.SetPortUpdateState(LauncherRuntime.Settings.Updates.LastResult,
                    LauncherRuntime.Settings.Updates, true, _text.Get("portUpdateChecking"), null);

            bool includeSourceBuilds = !automatic || LauncherRuntime.Settings.Build.AutoUpdate;
            var result = await LauncherUpdates.CheckAsync(action.Token, LogPortUpdate, includeSourceBuilds)
                .ConfigureAwait(true);
            if (_closed || action.IsCancellationRequested)
                return;

            UpdatePortUpdateChip(result);
            RefreshPortUpdateNotice(result);

            // Silent update: redeploy immediately, in the background, without focus changes.
            if (LauncherRuntime.Settings.Updates.AutoApply && result.Updates.Count > 0)
                await ApplyPortUpdatesCoreAsync(result.Updates.Select(update => update.Repo).ToList(), silent: true,
                    cancellation: action.Token, checkedResult: result).ConfigureAwait(true);
        }
        catch (OperationCanceledException) when (action.IsCancellationRequested)
        {
        }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException
                                          or ArgumentException or JsonException or InvalidOperationException
                                          or UnauthorizedAccessException or OperationCanceledException)
        {
            LogPortUpdate($"检查失败：{error.Message}");
            if (!automatic && !_closed)
                ShowLauncherNotice("ports.check", _text.Get("portUpdateList"), string.Format(_text.Get("portUpdateFailed"), error.Message));
        }
        finally
        {
            if (ReferenceEquals(_portUpdateAction, action))
                _portUpdateAction = null;
            _portUpdateRunning = false;
            if (!_closed)
                RefreshPortUpdatePanel();
        }
    }

    private void RefreshPortUpdateNotice(UpdateCheckResult result, bool pendingOnly = false)
    {
        const string id = "ports.available";
        var unnotified = LauncherUpdates.FilterUnnotifiedUpdates(
            result.Updates, LauncherRuntime.Settings.Updates.NotifiedRepoVersions);
        if (pendingOnly || unnotified.Count == 0)
        {
            // After installation only refresh an already deferred notice, never create a second one.
            if (!_infoWindowClient.ClearPendingSnapshot(id) || unnotified.Count == 0) return;
        }
        var summary = new UpdateCheckResult { Updates = unnotified };
        _infoWindowClient.Enqueue(id, _text.Get("portUpdateList"), summary.FormatSummary(_text.Get), () =>
        {
            if (LauncherUpdates.MarkUpdatesNotified(LauncherRuntime.Settings.Updates.NotifiedRepoVersions, unnotified))
                LauncherRuntime.Save();
        });
    }

    private void PortUpdateApplyAllRequested(object? sender, EventArgs args)
    {
        var pending = LauncherRuntime.Settings.Updates.LastResult?.Updates.Select(update => update.Repo).ToList()
                      ?? [];
        if (pending.Count == 0)
            return;
        _ = ApplyPortUpdatesAsync(pending, silent: false);
    }

    private void PortUpdateApplyOne(string repo) => _ = ApplyPortUpdatesAsync([repo], silent: false);

    /// <summary>Redeploy the given ports from their newest release, one at a time.</summary>
    private async Task ApplyPortUpdatesAsync(IReadOnlyList<string> repos, bool silent)
    {
        if (_closed || _portUpdateRunning || repos.Count == 0)
            return;

        _portUpdateRunning = true;
        using var action = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _portUpdateAction = action;
        try
        {
            await ApplyPortUpdatesCoreAsync(repos, silent, action.Token).ConfigureAwait(true);
        }
        catch (OperationCanceledException) when (action.IsCancellationRequested)
        {
        }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException
                                          or ArgumentException or JsonException or InvalidOperationException
                                          or UnauthorizedAccessException or OperationCanceledException)
        {
            LogPortUpdate($"更新失败：{error.Message}");
            if (!silent && !_closed)
                ShowLauncherNotice("ports.failure", _text.Get("portUpdateList"), string.Format(_text.Get("portUpdateFailed"), error.Message));
        }
        finally
        {
            if (ReferenceEquals(_portUpdateAction, action))
                _portUpdateAction = null;
            _portUpdateRunning = false;
            if (!_closed)
                RefreshPortUpdatePanel();
        }
    }

    private async Task ApplyPortUpdatesCoreAsync(IReadOnlyList<string> repos, bool silent, CancellationToken cancellation,
        UpdateCheckResult? checkedResult = null)
    {
        cancellation.ThrowIfCancellationRequested();
        // Snapshot all targets before the first await, including later rows of Apply All.
        var pending = (checkedResult ?? LauncherRuntime.Settings.Updates.LastResult)?.Updates;
        var targets = repos.Select(repo => (Repo: repo, Version:
            pending?.FirstOrDefault(item => LauncherRepositoryInstall.Same(item.Repo, repo))?.LatestVersion)).ToArray();
        string? skippedReason = null;
        using (var operation = LauncherRuntime.PortOperation.TryEnter())
        {
            if (operation is null || _clearingShaders || LauncherProcess.IsRunningNoPump(_gameProcess))
            {
                if (!silent && !_closed)
                    ShowLauncherNotice("ports.failure", _text.Get("portUpdateList"), _text.Get("shaderCleanupBusy"));
                return;
            }
            int done = 0;
            foreach (var (repo, targetVersion) in targets)
            {
                cancellation.ThrowIfCancellationRequested();
                if (_closed) return;
                string note = string.Format(_text.Get("portUpdateWorking"), done + 1, targets.Length, repo);
                PreferencesPane.SetPortUpdateProgress(targets.Length, done, note);

                var job = LauncherRuntime.Jobs.Start("update", repo, repo);
                var download = new RepositoryDownloadTrace(targetVersion);
                LauncherJobState state = LauncherJobState.Failed;
                DeployOutcome? outcome = null;
                string? failure = null;
                try
                {
                    using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation, job.Token);
                    outcome = await LauncherUpdates.ApplyAsync(job, repo, targetVersion, linked.Token, download).ConfigureAwait(true);
                    linked.Token.ThrowIfCancellationRequested();
                    if (outcome.Ok)
                        state = LauncherJobState.Done;
                    else
                    {
                        failure = string.Format(_text.Get("portUpdateFailed"), outcome.Error ?? string.Empty);
                        if (outcome.Skipped)
                            skippedReason ??= outcome.Error;
                        else if (!_closed)
                            ReportLaunchFailure("deploy-update", outcome.Error, repo: repo,
                                operation: silent ? "Automatic" : "Manual", elapsedSeconds: (DateTime.UtcNow - job.StartedAt).TotalSeconds, download: download);
                    }
                }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested || job.Token.IsCancellationRequested)
                {
                    state = LauncherJobState.Cancelled;
                    return;
                }
                catch (Exception error)
                {
                    failure = error.Message;
                    if (!_closed && !cancellation.IsCancellationRequested && !job.Token.IsCancellationRequested)
                        ReportLaunchFailure("deploy-update", error: error, repo: repo,
                            operation: error is OperationCanceledException ? "Timeout" : silent ? "Automatic" : "Manual",
                            elapsedSeconds: (DateTime.UtcNow - job.StartedAt).TotalSeconds, download: download);
                    throw;
                }
                finally
                {
                    job.Finish(state, result: outcome?.Port, error: failure);
                }
                done++;
            }
        }

        if (_closed || cancellation.IsCancellationRequested)
            return;

        // Re-check so the list reflects what actually changed.
        bool includeSourceBuilds = !silent || LauncherRuntime.Settings.Build.AutoUpdate;
        var result = await LauncherUpdates.CheckAsync(cancellation, LogPortUpdate, includeSourceBuilds)
            .ConfigureAwait(true);
        if (_closed || cancellation.IsCancellationRequested) return;
        UpdatePortUpdateChip(result);
        RefreshPortUpdateNotice(result, pendingOnly: true);
        if (!silent && !string.IsNullOrEmpty(skippedReason))
            ShowLauncherNotice("ports.failure", _text.Get("portUpdateList"), skippedReason);
        else if (!silent)
            ShowLauncherNotice("ports.done", _text.Get("portUpdateDone"), result.FormatSummary(_text.Get));
    }

    private void PortAutoCheckChanged(bool enabled)
    {
        LauncherRuntime.Settings.Updates.AutoCheck = enabled;
        LauncherRuntime.Save();
        ArmPortUpdateTimer();
    }

    private void PortAutoApplyChanged(bool enabled)
    {
        LauncherRuntime.Settings.Updates.AutoApply = enabled;
        LauncherRuntime.Save();
    }

    private void PortIntervalChanged(int minutes)
    {
        LauncherRuntime.Settings.Updates.IntervalMinutes = Math.Max(5, minutes);
        LauncherRuntime.Save();
        ArmPortUpdateTimer();
    }

    private void LogPortUpdate(string message) => Engine.LauncherLog.Write("updates", message);

    /// <summary>Keep the title-bar chip in sync with the pending update count.</summary>
    private void UpdatePortUpdateChip(UpdateCheckResult? result)
    {
        int count = result?.Updates.Count ?? 0;
        if (UpdateChip is null)
            return;

        if (count <= 0)
        {
            UpdateChip.Visibility = Visibility.Collapsed;
            return;
        }

        UpdateChip.Visibility = Visibility.Visible;
        UpdateChipText.Text = string.Format(_text.Get("portUpdateChip"), count);
        AutomationProperties.SetName(UpdateChip, _text.Get("portUpdateChipTooltip"));
        ToolTipService.SetToolTip(UpdateChip, _text.Get("portUpdateChipTooltip"));
    }

    private void UpdateChip_Click(object sender, RoutedEventArgs args)
    {
        if (PreferencesPane.IsOpen || _launchLoadingScreenOpen)
            return;

        // 跳到「首页 → 仓库目录 → 具体仓库 → 新版本」，焦点直接落在要更新的那一行。
        if (LauncherRuntime.Settings.Updates.LastResult?.Updates.FirstOrDefault() is { } update)
        {
            RepositoryPickerPanel.ShowVersion(update.Repo, update.LatestVersion);
            return;
        }

        SetMainInteractive(false);
        try
        {
            PreferencesPane.Open(SettingsButton, _reduceMotion, _text.Get, "updates");
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException
                                          or System.Runtime.InteropServices.COMException)
        {
            // 面板没开成时必须把交互还回去，否则主界面永久置灰。
            LauncherLog.Write("ui", $"打开更新面板失败：{error.Message}");
            RefreshMainInteractive();
        }
    }
}
