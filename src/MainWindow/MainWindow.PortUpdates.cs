using System.IO;
using System.Net.Http;
using System.Text.Json;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;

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
    private bool _portUpdateDialogOpen;

    private void InitializePortUpdates()
    {
        PreferencesPane.PortUpdateCheckRequested += PortUpdateCheckRequested;
        PreferencesPane.PortUpdateApplyAllRequested += PortUpdateApplyAllRequested;
        PreferencesPane.PortUpdateApplyRequested += PortUpdateApplyOne;
        PreferencesPane.PortAutoCheckChanged += PortAutoCheckChanged;
        PreferencesPane.PortAutoApplyChanged += PortAutoApplyChanged;
        PreferencesPane.PortIntervalChanged += PortIntervalChanged;
        PreferencesPane.PortMaxConcurrencyChanged += PortMaxConcurrencyChanged;
        PreferencesPane.PortPreferencesReset += () =>
        {
            ArmPortUpdateTimer();
            RefreshPortUpdatePanel();
        };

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
        else if (LauncherRuntime.Settings.Updates.AutoCheck)
            _ = CheckWorkshopUpdatesAsync(startup: true);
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
        {
            _gameBackground.Clear();
            return;
        }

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

    private void ResumeDeferredContentCheck()
    {
        if (!_gameBackground.HasPending || _closed || _exitRequested || GameOrLaunchActive) return;
        // Allow the exit observer to finish and any recovery session to take over.
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (_closed || _exitRequested || _updateHandoffInProgress) return;
            switch (_gameBackground.Take(GameOrLaunchActive, LauncherRuntime.Settings.Updates.AutoCheck))
            {
                case ContentCheck.All:
                    _ = RunPortUpdateCheckAsync(automatic: true);
                    break;
                case ContentCheck.Workshop:
                    _ = CheckWorkshopUpdatesAsync();
                    break;
            }
        });
    }

    private async Task RunPortUpdateCheckAsync(bool automatic)
    {
        if (_closed || (automatic && !LauncherRuntime.Settings.Updates.AutoCheck)) return;
        if (automatic && GameOrLaunchActive)
        {
            _gameBackground.Defer(ContentCheck.All);
            return;
        }
        if (_portUpdateRunning || _portUpdateDialogOpen)
        {
            if (!automatic)
                PreferencesPane.ShowContentCheckStatus(_text.Get(_portUpdateChecking ? "contentChecking" : "updatesInProgress"));
            return;
        }
        if (!automatic && LauncherOnlineStatus.ManualOffline)
        {
            PreferencesPane.ShowContentCheckStatus(_text.Get("contentCheckOffline"));
            return;
        }

        _gameBackground.Clear();
        _portUpdateChecking = true;
        _portUpdateRunning = true;
        using var action = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _portUpdateAction = action;
        try
        {
            PreferencesPane.SetPortUpdateState(LauncherRuntime.Settings.Updates.LastResult,
                LauncherRuntime.Settings.Updates, true, _text.Get("portUpdateChecking"), null);
            if (!automatic) PreferencesPane.ShowContentCheckStatus(_text.Get("contentChecking"));

            var workshop = automatic ? CheckWorkshopUpdatesAsync() : PreferencesPane.CheckModUpdatesAsync(action.Token);
            var repositories = LauncherUpdates.CheckAsync(action.Token, LogPortUpdate);
            await Task.WhenAll(repositories, workshop).ConfigureAwait(true);
            var result = await repositories.ConfigureAwait(true);
            if (_closed || action.IsCancellationRequested)
                return;

            if (!automatic) PreferencesPane.ShowContentCheckResult(result);
            UpdatePortUpdateChip(result);
            // Automatic checks only update the title and settings. Never show a toast
            // for a version the background worker may already be installing.
            if (!automatic) RefreshPortUpdateNotice(result);

            if (automatic && LauncherRuntime.Settings.Updates is { AutoCheck: true, AutoApply: true } && result.Updates.Count > 0)
                await ApplyPortUpdatesCoreAsync(result.Updates.Select(update => update.Repo).ToList(), silent: true,
                    cancellation: action.Token, checkedResult: result).ConfigureAwait(true);
        }
        catch (OperationCanceledException) when (action.IsCancellationRequested)
        {
            if (!automatic && !_closed) PreferencesPane.ShowContentCheckStatus(_text.Get("consoleStateCancelled"));
        }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException
                                          or ArgumentException or JsonException or InvalidOperationException
                                          or UnauthorizedAccessException or OperationCanceledException
                                          or System.Runtime.InteropServices.COMException)
        {
            LogPortUpdate($"检查失败：{error.Message}");
            if (!automatic && !_closed)
                PreferencesPane.ShowContentCheckStatus(string.Format(_text.Get("portUpdateFailed"), error.Message));
        }
        finally
        {
            if (ReferenceEquals(_portUpdateAction, action))
                _portUpdateAction = null;
            _portUpdateChecking = false;
            if (_portUpdateApplyCount <= 0)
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

    // Multiple manual batches may overlap a check or other batches.
    private int _portUpdateApplyCount;
    private bool _portUpdateChecking;

    private async Task ApplyPortUpdatesAsync(IReadOnlyList<string> repos, bool silent,
        UpdateCheckResult? checkedResult = null)
    {
        if (_closed || _portUpdateDialogOpen || repos.Count == 0)
            return;

        Interlocked.Increment(ref _portUpdateApplyCount);
        _portUpdateRunning = true;
        using var action = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _portUpdateAction = action;
        try
        {
            RefreshPortUpdatePanel();
            await ApplyPortUpdatesCoreAsync(repos, silent, action.Token, checkedResult).ConfigureAwait(true);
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
            if (Interlocked.Decrement(ref _portUpdateApplyCount) <= 0 && !_portUpdateChecking)
                _portUpdateRunning = false;
            if (!_closed)
                RefreshPortUpdatePanel();
        }
    }

    private async Task ApplyPortUpdatesCoreAsync(IReadOnlyList<string> repos, bool silent, CancellationToken cancellation,
        UpdateCheckResult? checkedResult = null)
    {
        cancellation.ThrowIfCancellationRequested();
        using var updateLease = LauncherRuntime.PortOperation.TryEnterUpdate();
        if (updateLease is null || _clearingShaders || _closed || _exitRequested || _updateHandoffInProgress || GameOrLaunchActive)
        {
            if (!silent && !_closed)
                ShowLauncherNotice("ports.failure", _text.Get("portUpdateList"), _text.Get("shaderCleanupBusy"));
            return;
        }

        // Snapshot all targets before the first await, including later rows of Apply All.
        var pending = (checkedResult ?? LauncherRuntime.Settings.Updates.LastResult)?.Updates;
        var targets = repos.Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(repo => !LauncherRuntime.UpdateCoordinator.IsRepoUpdating(repo))
            .Select(repo => (Repo: repo, Version:
            pending?.FirstOrDefault(item => LauncherRepositoryInstall.Same(item.Repo, repo))?.LatestVersion)).ToArray();
        if (targets.Length == 0) return;
        string? skippedReason = null;
        int done = 0;
        var coordinator = LauncherRuntime.UpdateCoordinator;
        using var cacheBatch = DownloadPackageCache.BeginBatch();

        var tasks = targets.Select(async target =>
        {
            var (repo, targetVersion) = target;
            string repoLabel = repo.Contains('/') ? repo.Split('/')[^1] : repo;
            using var taskHandle = coordinator.Track("repo", repoLabel, targetVersion ?? string.Empty, repo);
            using var downloadScope = LauncherDownloadGate.Bind(taskHandle.Id);
            taskHandle.ReportQueued(_text.Get("updatesQueued"));
            IDisposable? slot = null;
            LauncherJob? job = null;
            LauncherJobState state = LauncherJobState.Failed;
            DeployOutcome? outcome = null;
            string? failure = null;
            var download = new RepositoryDownloadTrace(targetVersion);
            using var taskCts = CancellationTokenSource.CreateLinkedTokenSource(cancellation, taskHandle.Token);
            try
            {
                slot = await coordinator.AcquireSlotAsync(taskCts.Token).ConfigureAwait(true);
                taskCts.Token.ThrowIfCancellationRequested();
                if (_closed || _exitRequested || _updateHandoffInProgress || GameOrLaunchActive
                    || (silent && LauncherRuntime.Settings.Updates is not { AutoCheck: true, AutoApply: true }))
                {
                    taskHandle.Cancelled(_text.Get("consoleStateCancelled"));
                    return;
                }

                job = LauncherRuntime.Jobs.Start("update", repo, repo);
                taskHandle.ReportStatus(_text.Get("workshopDownloading"));
                var progress = new Progress<(long Received, long Total)>(p => taskHandle.ReportBytes(p.Received, p.Total));
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(taskCts.Token, job.Token);
                outcome = await LauncherUpdates.ApplyAsync(
                    job, repo, targetVersion, linked.Token, download, deferMods: !silent,
                    reportMigration: summary => ReportModTransfers(job, repo, [summary], silent),
                    progress: progress,
                    acquireWriteLock: () =>
                    {
                        taskHandle.ReportStatus(_text.Get("updatesInstalling"));
                        // The download is still private. Cancellation is safe until publication.
                        return coordinator.AcquireRepoWriteLockAsync(repo, linked.Token);
                    }).ConfigureAwait(true);

                // Component downloads acquire their own slots, even with a limit of one.
                slot?.Dispose();
                slot = null;
                if (!silent && outcome.Ok && outcome.Port is { } port)
                {
                    var build = LauncherInstalledBuilds.Load().FirstOrDefault(b =>
                        LauncherWorkshopRegistry.SameNormalizedPath(b.Directory, port.PortDir));
                    if (build != null && !await EnsureExtrasAsync(job, port, repo, new RequiredExtraPolicy(), linked.Token, build))
                    {
                        state = LauncherJobState.Cancelled;
                        taskHandle.Cancelled(_text.Get("consoleStateCancelled"));
                        return;
                    }
                }
                linked.Token.ThrowIfCancellationRequested();
                if (outcome.Ok)
                {
                    state = LauncherJobState.Done;
                    taskHandle.Complete(true, _text.Get("updatesDone"));
                }
                else
                {
                    failure = string.Format(_text.Get("portUpdateFailed"), outcome.Error ?? string.Empty);
                    taskHandle.Complete(false, outcome.Error ?? _text.Get("updatesActionFailed"));
                    if (outcome.Skipped)
                        Interlocked.CompareExchange(ref skippedReason, outcome.Error, null);
                    else if (!_closed)
                        ReportLaunchFailure("deploy-update", outcome.Error, repo: repo,
                            operation: silent ? "Automatic" : "Manual", elapsedSeconds: (DateTime.UtcNow - job.StartedAt).TotalSeconds, download: download);
                }
            }
            catch (OperationCanceledException) when (taskCts.IsCancellationRequested || cancellation.IsCancellationRequested || job?.Token.IsCancellationRequested == true)
            {
                state = LauncherJobState.Cancelled;
                taskHandle.Cancelled(_text.Get("consoleStateCancelled"));
            }
            catch (Exception error)
            {
                failure = error.Message;
                taskHandle.Complete(false, error.Message);
                if (!_closed && !cancellation.IsCancellationRequested && job?.Token.IsCancellationRequested != true)
                    ReportLaunchFailure("deploy-update", error: error, repo: repo,
                        operation: error is OperationCanceledException ? "Timeout" : silent ? "Automatic" : "Manual",
                        elapsedSeconds: job is null ? 0 : (DateTime.UtcNow - job.StartedAt).TotalSeconds, download: download);
                LogPortUpdate($"{repo} 更新失败：{error.Message}");
            }
            finally
            {
                job?.Finish(state, result: outcome?.Port, error: failure);
                slot?.Dispose();
                int finished = Interlocked.Increment(ref done);
                string note = string.Format(_text.Get("portUpdateWorking"), finished, targets.Length, repo);
                if (!_closed && _portUpdateRunning)
                    PreferencesPane.SetPortUpdateProgress(targets.Length, finished, note);
            }
        }).ToArray();

        await Task.WhenAll(tasks).ConfigureAwait(true);

        if (_closed || _exitRequested || _updateHandoffInProgress || cancellation.IsCancellationRequested)
            return;

        // Re-check so the list reflects what actually changed.
        var result = await LauncherUpdates.CheckAsync(cancellation, LogPortUpdate)
            .ConfigureAwait(true);
        if (_closed || cancellation.IsCancellationRequested) return;
        UpdatePortUpdateChip(result);
        RefreshPortUpdateNotice(result, pendingOnly: true);
        if (!silent && !string.IsNullOrEmpty(skippedReason))
            ShowLauncherNotice("ports.failure", _text.Get("portUpdateList"), skippedReason);
        else if (!silent)
            ShowLauncherNotice("ports.done", _text.Get("portUpdateDone"), result.FormatSummary(_text.Get));
    }

    private void ReportModTransfers(LauncherJob job, string repo, IReadOnlyList<ModMigrationSummary> transfers, bool silent = false)
    {
        int migrated = transfers.Sum(t => t.MigratedCount);
        int skipped = transfers.Sum(t => t.SkippedCount);
        bool warnings = transfers.Any(t => t.Warnings.Count != 0);
        if (migrated + skipped == 0 && !warnings) return;
        var message = string.Format(_text.Get("modsTransferCounts"), migrated, skipped) + "\n" +
            string.Format(_text.Get("modsTransferSettings"), transfers.Sum(t => t.Configs.Copied),
                transfers.Sum(t => t.Configs.Preserved), transfers.Sum(t => t.Configs.Missing),
                transfers.Sum(t => t.Configs.Failed));
        if (warnings) message += "\n" + _text.Get("modsTransferError");
        foreach (var warning in transfers.SelectMany(t => t.Warnings)) job.Log(warning, "warn");
        job.Log(message, warnings ? "warn" : "info");
        if (!_closed && (!silent || warnings))
            ShowLauncherNotice("ports.mods-" + repo.Replace('.', '-'), _text.Get("modsTransferDone") + " · " + repo, message);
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

    private void PortMaxConcurrencyChanged(int count)
    {
        LauncherRuntime.Settings.Updates.MaxConcurrency = UpdateSettings.NormalizeMaxConcurrency(count);
        LauncherRuntime.Save();
        LauncherRuntime.UpdateCoordinator.NotifyConcurrencyChanged();
    }

    private void LogPortUpdate(string message) => Engine.LauncherLog.Write("updates", message);

    /// <summary>Keep the task center in sync with the pending update count.</summary>
    private void UpdatePortUpdateChip(UpdateCheckResult? result) =>
        SetPortUpdateCount(result?.Updates.Count ?? 0);

    private async Task ShowPortUpdatesDialogAsync()
    {
        if (_closed || _portUpdateDialogOpen || PreferencesPane.IsOpen || _launchLoadingScreenOpen ||
            Root.XamlRoot is not { } root)
            return;
        if (_portUpdateChecking)
        {
            ShowLauncherNotice("ports.check", _text.Get("portUpdateList"), _text.Get("portUpdateChecking"));
            return;
        }
        var snapshot = LauncherRuntime.Settings.Updates.LastResult;
        if (snapshot is not { Updates.Count: > 0 })
        {
            UpdatePortUpdateChip(snapshot);
            return;
        }

        var theme = LauncherDialogTheme.FromPalette(_palette,
            _appearance.WindowStyle == AppearanceWindowStyle.Windows11);
        var list = new StackPanel { Spacing = 8, Padding = new Thickness(0, 0, 14, 0) };
        if (!_reduceMotion)
            list.ChildrenTransitions = new TransitionCollection { new EntranceThemeTransition { FromVerticalOffset = 6 } };
        if (!_highContrast)
        {
            foreach (var (state, brush) in new[]
                     { ("", "AccentBrush"), ("PointerOver", "LaunchHoverBrush"), ("Pressed", "LaunchPressedBrush") })
            {
                list.Resources["CheckBoxCheckBackgroundStrokeChecked" + state] = Root.Resources[brush];
                list.Resources["CheckBoxCheckBackgroundFillChecked" + state] = Root.Resources[brush];
                list.Resources["CheckBoxCheckGlyphForegroundChecked" + state] = Root.Resources["AccentLabelBrush"];
            }
        }
        var dialog = LauncherDialog.Create(root, theme, _text.Get("portUpdateConfirmTitle"),
            LauncherDialog.Scroll(list, maxHeight: 320),
            primaryButtonText: _text.Get("portUpdateApply"),
            closeButtonText: _text.Get("updateDialogLater"),
            defaultButton: ContentDialogButton.Close);
        AutomationProperties.SetAutomationId(dialog, "PortUpdatesDialog");
        AttachDialogBackSound(dialog);

        var choices = new List<(CheckBox Box, string Repo, string Current, string Latest)>();
        void SelectionChanged(object sender, RoutedEventArgs args)
        {
            PlayThemeSound("toggle");
            dialog.IsPrimaryButtonEnabled = choices.Any(item => item.Box.IsChecked == true);
        }

        foreach (var update in snapshot.Updates)
        {
            bool busy = LauncherRuntime.UpdateCoordinator.IsRepoUpdating(update.Repo);
            string versions = string.Format(_text.Get("portUpdateVersionFormat"),
                string.IsNullOrWhiteSpace(update.CurrentLabel) ? update.CurrentVersion : update.CurrentLabel,
                string.IsNullOrWhiteSpace(update.LatestLabel) ? update.LatestVersion : update.LatestLabel);
            if (update.AssetSize > 0)
                versions += " · " + LauncherPaths.FormatBytes(update.AssetSize);
            if (busy)
                versions += " · " + _text.Get("updatesInProgress");
            var row = new StackPanel { Spacing = 2 };
            row.Children.Add(new TextBlock
            {
                Text = update.Repo, FontSize = 13, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = new SolidColorBrush(theme.Text), TextWrapping = TextWrapping.Wrap,
            });
            row.Children.Add(new TextBlock
            {
                Text = versions, FontSize = 12, Foreground = new SolidColorBrush(theme.Muted),
                TextWrapping = TextWrapping.Wrap,
            });
            var box = new CheckBox
            {
                Content = row, IsChecked = !busy, IsEnabled = !busy, MinWidth = 0,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
            };
            AutomationProperties.SetAutomationId(box, "PortUpdate_" + LauncherPaths.SafeSegment(update.Repo));
            AutomationProperties.SetName(box, $"{update.Repo} · {versions}");
            box.Checked += SelectionChanged;
            box.Unchecked += SelectionChanged;
            choices.Add((box, update.Repo, update.CurrentVersion, update.LatestVersion));
            list.Children.Add(box);
        }
        dialog.IsPrimaryButtonEnabled = choices.Any(item => item.Box.IsChecked == true);

        // A periodic check can also apply updates silently. Don't race it against the user's selection.
        _portUpdateDialogOpen = true;
        try
        {
            if (await LauncherDialog.ShowSerializedAsync(dialog, "updates") != ContentDialogResult.Primary)
                return;
        }
        finally
        {
            _portUpdateDialogOpen = false;
        }
        if (_closed || _launchLoadingScreenOpen || _lifetime.IsCancellationRequested)
            return;

        var selected = choices.Where(item => item.Box.IsChecked == true).ToArray();
        if (selected.Length == 0)
            return;
        var current = LauncherRuntime.Settings.Updates.LastResult;
        if (current is null || selected.Any(item =>
                current.Updates.FirstOrDefault(update => LauncherRepositoryInstall.Same(update.Repo, item.Repo))
                    is not { } live || live.CurrentVersion != item.Current || live.LatestVersion != item.Latest))
        {
            UpdatePortUpdateChip(current);
            ShowLauncherNotice("ports.changed", _text.Get("portUpdateList"), _text.Get("portUpdateChanged"));
            return;
        }
        _ = ApplyPortUpdatesAsync(selected.Select(item => item.Repo).ToArray(), silent: false, checkedResult: current);
    }
}
