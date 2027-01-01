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
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _portUpdateTimer;
    private readonly PortUpdateOperations _portUpdates = new();
    private bool _portUpdateDialogOpen;

    private void InitializePortUpdates()
    {
        PreferencesPane.PortUpdateCheckRequested += PortUpdateCheckRequested;
        PreferencesPane.PortUpdateApplyAllRequested += PortUpdateApplyAllRequested;
        PreferencesPane.PortUpdateApplyRequested += PortUpdateApplyOne;
        var ports = new PortPreferences(_settingsSession, _modules.Repository.Token,
            () =>
            {
                _modules.Repository.TryRun("ports.restore", RefreshPortUpdatePanel);
                _modules.Update.TryRun("ports.rejected", () => UpdatePreferenceSaved(false));
            }, ArmPortUpdateTimer, _updateCoordinator.NotifyConcurrencyChanged);
        void Check(bool value) => _modules.Repository.TryRun("ports.auto-check", () => ports.AutoCheck(value));
        void Apply(bool value) => _modules.Repository.TryRun("ports.auto-apply", () => ports.AutoApply(value));
        void Interval(int value) => _modules.Repository.TryRun("ports.interval", () => ports.Interval(value));
        void Concurrency(int value) => _modules.Repository.TryRun("ports.concurrency", () => ports.Concurrency(value));
        _modules.Repository.OnClose("ports.preferences", () =>
        {
            PreferencesPane.PortAutoCheckChanged -= Check;
            PreferencesPane.PortAutoApplyChanged -= Apply;
            PreferencesPane.PortIntervalChanged -= Interval;
            PreferencesPane.PortMaxConcurrencyChanged -= Concurrency;
        });
        PreferencesPane.PortAutoCheckChanged += Check;
        PreferencesPane.PortAutoApplyChanged += Apply;
        PreferencesPane.PortIntervalChanged += Interval;
        PreferencesPane.PortMaxConcurrencyChanged += Concurrency;
        PreferencesPane.PortPreferencesReset += ResetPortUpdates;
        ResetPortUpdates();

        _portUpdates.ScheduleStartup(_settingsSession.Current.Updates.AutoCheck,
            () => LauncherUpdates.ShouldCheck(_settingsSession.Current), _modules.Repository, _modules.Workshop,
            () => RunPortUpdateCheckAsync(automatic: true), () => CheckWorkshopUpdatesAsync(startup: true));
    }

    private void ResetPortUpdates()
    {
        ArmPortUpdateTimer();
        RefreshPortUpdatePanel();
    }

    private void DisposePortUpdates()
    {
        PreferencesPane.PortUpdateCheckRequested -= PortUpdateCheckRequested;
        PreferencesPane.PortUpdateApplyAllRequested -= PortUpdateApplyAllRequested;
        PreferencesPane.PortUpdateApplyRequested -= PortUpdateApplyOne;
        PreferencesPane.PortPreferencesReset -= ResetPortUpdates;
    }

    private void StopPortTimer() => Interlocked.Exchange(ref _portUpdateTimer, null)?.Stop();

    private void ArmPortUpdateTimer()
    {
        var settings = _settingsSession.Current.Updates;
        var schedule = _portUpdates.Rearm(settings.AutoCheck, settings.IntervalMinutes);
        _modules.Repository.Cleanup("ports.timer.stop", StopPortTimer);
        if (schedule.Interval == TimeSpan.Zero)
        {
            _gameBackground.Clear();
            return;
        }

        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = schedule.Interval;
        timer.IsRepeating = true;
        timer.Tick += (_, _) =>
        {
            _modules.Repository.TryRun("ports.tick", () =>
            {
                if (!_closed && _portUpdates.Due(schedule.Generation, () => LauncherUpdates.ShouldCheck(_settingsSession.Current)))
                    _ = _modules.Repository.RunAsync("ports.check", () => RunPortUpdateCheckAsync(automatic: true));
            });
        };
        timer.Start();
        _portUpdateTimer = timer;
    }

    private void RefreshPortUpdatePanel()
    {
        var settings = _settingsSession.Current.Updates;
        PreferencesPane.SetPortUpdateState(settings.LastResult, settings, _portUpdates.Running, null, null);
        UpdatePortUpdateChip(settings.LastResult);
    }

    private void PortUpdateCheckRequested(object? sender, EventArgs args) => _ = _modules.Repository.RunAsync("ports.check", () => RunPortUpdateCheckAsync(automatic: false));

    private void ResumeDeferredContentCheck()
    {
        if (!_gameBackground.HasPending || _closed || _exitRequested || GameOrLaunchActive) return;
        // Allow the exit observer to finish and any recovery session to take over.
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (_closed || _exitRequested || _updateHandoffInProgress) return;
            switch (_gameBackground.Take(GameOrLaunchActive, _settingsSession.Current.Updates.AutoCheck))
            {
                case ContentCheck.All:
                    _ = _modules.Repository.RunAsync("ports.check", () => RunPortUpdateCheckAsync(automatic: true));
                    break;
                case ContentCheck.Workshop:
                    _ = _modules.Workshop.RunAsync("workshop.retry", () => CheckWorkshopUpdatesAsync());
                    break;
            }
        });
    }

    private Task RunPortUpdateCheckAsync(bool automatic) =>
        _portUpdates.RunCheckAsync<UpdateCheckResult>(automatic, _modules.Repository, _modules.Workshop,
            () =>
            {
                var updates = _settingsSession.Current.Updates;
                return new(updates.AutoCheck, updates.AutoApply, GameOrLaunchActive, _portUpdateDialogOpen, _network.ManualOffline);
            },
            () => _gameBackground.Defer(ContentCheck.All), _gameBackground.Clear, () => CheckWorkshopUpdatesAsync(),
            token => _checkPorts(_repositories.Registration, token, LogPortUpdate),
            (result, token) => result.Updates.Count == 0 ? Task.CompletedTask :
                ApplyPortUpdatesCoreAsync(result.Updates.Select(update => update.Repo).ToList(),
                    silent: true, cancellation: token, checkedResult: result),
            new(() =>
            {
                var updates = _settingsSession.Current.Updates;
                PreferencesPane.SetPortUpdateState(updates.LastResult, updates, true, _text.Get("portUpdateChecking"), null);
            }, key => PreferencesPane.ShowContentCheckStatus(_text.Get(key)),
                PreferencesPane.ShowContentCheckResult, UpdatePortUpdateChip, result => RefreshPortUpdateNotice(result),
                error => LogPortUpdate($"检查失败：{error}"),
                error => PreferencesPane.ShowContentCheckStatus(string.Format(_text.Get("portUpdateFailed"), error)),
                RefreshPortUpdatePanel));

    private void RefreshPortUpdateNotice(UpdateCheckResult result, bool pendingOnly = false) =>
        PortUpdateNotice.Refresh(_settingsSession, result, pendingOnly, _infoWindowClient.ClearPendingSnapshot,
            (id, summary, visible) => _infoWindowClient.Enqueue(id, _text.Get("portUpdateList"),
                summary.FormatSummary(_text.Get), visible), _modules.Update.Token);

    private void PortUpdateApplyAllRequested(object? sender, EventArgs args)
    {
        var pending = _settingsSession.Current.Updates.LastResult?.Updates.Select(update => update.Repo).ToList()
                      ?? [];
        if (pending.Count == 0)
            return;
        _ = _modules.Repository.RunAsync("ports.apply", () => ApplyPortUpdatesAsync(pending));
    }

    private void PortUpdateApplyOne(string repo) => _ = _modules.Repository.RunAsync("ports.apply", () => ApplyPortUpdatesAsync([repo]));

    private Task ApplyPortUpdatesAsync(IReadOnlyList<string> repos, UpdateCheckResult? checkedResult = null) =>
        _portUpdates.RunManualAsync(_modules.Repository, _portUpdateDialogOpen, repos.Count,
            token => ApplyPortUpdatesCoreAsync(repos, silent: false, token, checkedResult),
            RefreshPortUpdatePanel, error => LogPortUpdate($"更新失败：{error}"),
            error => ShowLauncherNotice("ports.failure", _text.Get("portUpdateList"),
                string.Format(_text.Get("portUpdateFailed"), error)));

    private async Task ApplyPortUpdatesCoreAsync(IReadOnlyList<string> repos, bool silent, CancellationToken cancellation,
        UpdateCheckResult? checkedResult = null)
    {
        var batch = new PortUpdateBatch(_operationReports, _portOperation, _updateCoordinator, _jobs, _repositories.Registration,
            _text.Get, LogPortUpdate, () => !_closed && !_exitRequested && !_updateHandoffInProgress,
            () => !_clearingShaders && !GameOrLaunchActive,
            () => !_network.ManualOffline && _settingsSession.Current.Updates is { AutoCheck: true, AutoApply: true });
        var outcome = await batch.ApplyAsync(repos, checkedResult ?? _settingsSession.Current.Updates.LastResult,
            silent, cancellation, PreferencesPane.SetPortUpdateProgress,
            (job, repo, summary) => ReportModTransfers(job, repo, [summary], silent),
            (job, port, repo, token, build) => EnsureExtrasAsync(job, port, repo, new RequiredExtraPolicy(), token, build, portUpdate: true));
        if (_closed || _exitRequested || _updateHandoffInProgress || cancellation.IsCancellationRequested) return;
        if (outcome.Busy && !silent)
            ShowLauncherNotice("ports.failure", _text.Get("portUpdateList"), _text.Get("shaderCleanupBusy"));
        if (outcome.Result is not { } result) return;
        string? skippedReason = outcome.Skipped;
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

    private void LogPortUpdate(string message) => Engine.LauncherLog.Write("updates", message);

    /// <summary>Keep the task center in sync with the pending update count.</summary>
    private void UpdatePortUpdateChip(UpdateCheckResult? result) =>
        SetPortUpdateCount(result?.Updates.Count ?? 0);

    private async Task ShowPortUpdatesDialogAsync()
    {
        if (_closed || _portUpdateDialogOpen || PreferencesPane.IsOpen || _launchLoadingScreenOpen ||
            Root.XamlRoot is not { } root)
            return;
        if (_portUpdates.Checking)
        {
            ShowLauncherNotice("ports.check", _text.Get("portUpdateList"), _text.Get("portUpdateChecking"));
            return;
        }
        var snapshot = _settingsSession.Current.Updates.LastResult;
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
            bool busy = _updateCoordinator.IsRepoUpdating(update.Repo);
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
        if (_closed || _launchLoadingScreenOpen || _modules.Repository.Token.IsCancellationRequested)
            return;

        var selected = choices.Where(item => item.Box.IsChecked == true).ToArray();
        if (selected.Length == 0)
            return;
        var current = _settingsSession.Current.Updates.LastResult;
        if (current is null || selected.Any(item =>
                current.Updates.FirstOrDefault(update => LauncherRepositoryInstall.Same(update.Repo, item.Repo))
                    is not { } live || live.CurrentVersion != item.Current || live.LatestVersion != item.Latest))
        {
            UpdatePortUpdateChip(current);
            ShowLauncherNotice("ports.changed", _text.Get("portUpdateList"), _text.Get("portUpdateChanged"));
            return;
        }
        _ = _modules.Repository.RunAsync("ports.apply", () => ApplyPortUpdatesAsync(selected.Select(item => item.Repo).ToArray(), checkedResult: current));
    }
}
