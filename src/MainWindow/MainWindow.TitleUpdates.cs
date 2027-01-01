using LauncherVI.Engine;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.Json;
using Windows.Graphics;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private LauncherTitleUpdates? _titleUpdates;
    private int _pendingPorts, _pendingMods, _pendingPlugins;
    private readonly TaskCenterActions _taskCenterActions = new();
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _activityTimer;
    private int _activityDirty;
    private volatile bool _activitySuspended;
    private bool _titleRefreshQueued;

    private void ApplyTitleUpdatesAppearance() =>
        _titleUpdates?.ApplyAppearance(_shellPalette, _highContrast,
            _appearance.WindowStyle == AppearanceWindowStyle.Windows11);

    private void InitializeTitleUpdates()
    {
        _titleUpdates = new LauncherTitleUpdates(
            HomeTaskHost,
            (Style)Root.Resources["ShellCommand"],
            (Microsoft.UI.Xaml.Media.Brush)Root.Resources["GreetingAccentBrush"],
            _reduceMotion);
        var lifetime = _modules.Update;
        void Pause(string id, bool paused)
        {
            if (_closed) return;
            _updateCoordinator.Downloads.SetPaused(id, paused);
            RefreshUpdateActivity();
        }
        void Limit(int limit)
        {
            if (_closed) return;
            _updateCoordinator.BandwidthLimit = limit;
            RefreshUpdateActivity();
        }
        void Clear()
        {
            if (_closed) return;
            _updateCoordinator.ClearCompleted();
            RefreshUpdateActivity();
        }
        void Cancel(string id)
        {
            if (_closed) return;
            _updateCoordinator.Cancel(id);
            RefreshUpdateActivity();
        }
        lifetime.OnClose("task-center.actions", () =>
        {
            _titleUpdates.OpenRequested -= ShowTaskCenterAt;
            _titleUpdates.Requested -= OnTitleUpdateRequested;
            _titleUpdates.RetryRequested -= ReviewFailedTask;
            _titleUpdates.PauseTaskRequested -= Pause;
            _titleUpdates.SpeedLimitRequested -= Limit;
            _titleUpdates.ClearCompletedRequested -= Clear;
            _titleUpdates.CancelTaskRequested -= Cancel;
        });
        _titleUpdates.OpenRequested += ShowTaskCenterAt;
        _titleUpdates.Requested += OnTitleUpdateRequested;
        _titleUpdates.RetryRequested += ReviewFailedTask;
        _titleUpdates.PauseTaskRequested += Pause;
        _titleUpdates.SpeedLimitRequested += Limit;
        _titleUpdates.ClearCompletedRequested += Clear;
        _titleUpdates.CancelTaskRequested += Cancel;
        lifetime.OnClose("task-center.open", () => PreferencesPane.TaskCenterRequested -= ShowTaskCenterAt);
        PreferencesPane.TaskCenterRequested += ShowTaskCenterAt;
        _activityTimer = DispatcherQueue.CreateTimer();
        _activityTimer.Interval = TimeSpan.FromMilliseconds(250);
        _activityTimer.IsRepeating = false;
        void Tick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
        {
            if (_closed || _activitySuspended) return;
            Interlocked.Exchange(ref _activityDirty, 0);
            RefreshUpdateActivity();
        }
        lifetime.OnClose("task-center.tick", () => _activityTimer.Tick -= Tick);
        _activityTimer.Tick += Tick;
        lifetime.OnClose("task-center.timer", _activityTimer.Stop);
        lifetime.OnClose("task-center.surface", () => _hostWindowState.MinimizedChanged -= TaskSurfaceChanged);
        _hostWindowState.MinimizedChanged += TaskSurfaceChanged;
        lifetime.OnClose("task-center.jobs", () => _updateCoordinator.Changed -= OnUpdateCoordinatorChanged);
        _updateCoordinator.Changed += OnUpdateCoordinatorChanged;
        lifetime.OnClose("task-center.downloads", () => _updateCoordinator.Downloads.ActivityChanged -= OnUpdateCoordinatorChanged);
        _updateCoordinator.Downloads.ActivityChanged += OnUpdateCoordinatorChanged;

        void Resized(object sender, SizeChangedEventArgs args) => UpdateTitleHitRegions();
        foreach (FrameworkElement element in new FrameworkElement[] { TitleBarContent, TitleBrand, TitleBarRight })
        {
            lifetime.OnClose("task-center.size", () => element.SizeChanged -= Resized);
            element.SizeChanged += Resized;
        }
        // The inset callback runs before Arrange, so read positions after the layout pass.
        lifetime.OnClose("task-center.layout", () => TitleBar.LayoutUpdated -= TitleBar_AfterInsetChange);
        var width = Microsoft.UI.Xaml.Controls.ColumnDefinition.WidthProperty;
        long inset = CaptionInset.RegisterPropertyChangedCallback(width, (_, _) =>
        {
            if (_closed) return;
            TitleBar.LayoutUpdated -= TitleBar_AfterInsetChange;
            TitleBar.LayoutUpdated += TitleBar_AfterInsetChange;
        });
        lifetime.OnClose("task-center.inset", () => CaptionInset.UnregisterPropertyChangedCallback(width, inset));
        void Active(object sender, WindowActivatedEventArgs args)
        {
            if (args.WindowActivationState != WindowActivationState.Deactivated) QueueTitleRefresh();
        }
        void Visible(object sender, WindowVisibilityChangedEventArgs args)
        {
            if (args.Visible) QueueTitleRefresh();
        }
        lifetime.OnClose("task-center.active", () => Activated -= Active);
        Activated += Active;
        lifetime.OnClose("task-center.visible", () => VisibilityChanged -= Visible);
        VisibilityChanged += Visible;
        PreferencesPane.WorkshopUpdateCounts.Subscribe(_modules.Update, "workshop.title-counts", counts =>
        {
            _pendingPlugins = counts.PluginCount;
            _pendingMods = counts.ModCount;
            RefreshTitleUpdates();
        });
    }

    private void TaskSurfaceChanged(object? sender, bool suspended)
    {
        // The shell publishes the same state for minimize and hide-to-tray.
        // Keep transfers running, without dispatching UI work until the window is restored.
        _activitySuspended = suspended;
        _activityTimer?.Stop();
        if (suspended || _closed) return;
        Interlocked.Exchange(ref _activityDirty, 0);
        RefreshTitleUpdates();
        RefreshUpdateActivity();
    }

    private void OnUpdateCoordinatorChanged()
    {
        // Hundreds of byte callbacks may arrive in one frame. Only schedule one tick.
        if (_closed || Interlocked.Exchange(ref _activityDirty, 1) != 0 || _activitySuspended) return;
        if (!DispatcherQueue.TryEnqueue(() =>
        {
            if (!_closed && !_activitySuspended && _activityTimer is { IsRunning: false })
                _activityTimer.Start();
        }))
            Interlocked.Exchange(ref _activityDirty, 0);
    }

    private void RefreshUpdateActivity()
    {
        if (_titleUpdates is null) return;
        if (_closed || _activitySuspended) return;
        var tasks = _updateCoordinator.GetSnapshots();
        var pausable = _updateCoordinator.Downloads.Snapshot();
        RefreshInstallProgress(tasks);
        _titleUpdates.RefreshActivity(_text, tasks, pausable, _updateCoordinator.BandwidthLimit);
        ShowWorkshopProgress();
        // An open flyout with a live transfer may need one last sample to expire stale
        // speed/ETA. Paused, waiting, hidden and completed tasks never need polling.
        if (_titleUpdates.IsActivityFlyoutOpen && tasks.Any(t =>
                t.SpeedBytesPerSecond > 0 && !pausable.GetValueOrDefault(t.Id)))
            _activityTimer?.Start();
    }

    internal void OpenTaskCenter() => ShowTaskCenterAt(DetachedNavigation ? TitleBar : ShellNav);

    private void ShowTaskCenterAt(FrameworkElement anchor)
    {
        if (_titleUpdates is null) return;
        if (TitleUpdateInteractionBlocked || _updateDialogOpen || _exitRequested || anchor.XamlRoot is null) return;
        RefreshTitleUpdates();
        RefreshUpdateActivity();
        PlayThemeSound(_titleUpdates.IsActivityFlyoutOpen ? "back" : "selected");
        // Align the home flyout with the launch controls. Right-aligning it to the
        // small download button pushes the wider panel against the window edge.
        bool home = anchor == _titleUpdates.Buttons[0];
        _titleUpdates.Show(home ? RepositoryStatusRow : anchor, home);
    }

    private void ReviewFailedTask(UpdateTaskSnapshot task)
    {
        if (TitleUpdateInteractionBlocked || _exitRequested || !task.IsError || !task.IsUpdate) return;
        // Retrying a stale row must never silently install a different version.
        if (task.Kind == "repo" && task.RepoKey.Length > 0 &&
            _settingsSession.Current.Updates.LastResult?.Updates.FirstOrDefault(item =>
                LauncherRepositoryInstall.Same(item.Repo, task.RepoKey)) is { } target &&
            target.LatestVersion == task.Subtitle && !_updateCoordinator.IsRepoUpdating(target.Repo))
        {
            PortUpdateApplyOne(target.Repo);
            return;
        }
        OnTitleUpdateRequested(task.Kind switch
        {
            "launcher" when PendingLauncherVersion == task.Subtitle => TitleUpdateKind.Launcher,
            "plugin" => TitleUpdateKind.Plugins,
            "mod" => TitleUpdateKind.Mods,
            _ => TitleUpdateKind.Settings,
        });
    }

    private void TitleBar_AfterInsetChange(object? sender, object args)
    {
        TitleBar.LayoutUpdated -= TitleBar_AfterInsetChange;
        UpdateTitleHitRegions();
    }

    private void QueueTitleRefresh()
    {
        if (_closed || _titleRefreshQueued) return;
        _titleRefreshQueued = DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            _titleRefreshQueued = false;
            if (!_closed && _customTitleBarRegistered && !IsWindowMinimized())
                UpdateCaptionInset();
        });
    }

    // SetTitleBar owns the drag area. Pass the page links and window commands through to XAML.
    private void UpdateTitleHitRegions()
    {
        if (_closed || !_customTitleBarRegistered || TitleBar.XamlRoot is not { } root || IsWindowMinimized()) return;
        try
        {
            double scale = root.RasterizationScale;
            // Never let a stale XAML position mask native caption buttons during restore.
            int inset = AppWindow.TitleBar.RightInset;
            int limit = AppWindow.ClientSize.Width - inset;
            if (inset <= 0 || limit <= 0) return;
            var regions = new List<RectInt32>(2);
            foreach (var group in new FrameworkElement[] { TitleBarRight, ShellNav })
            {
                if (group == ShellNav && DetachedNavigation) continue;
                if (group.ActualWidth <= 0 || group.ActualHeight <= 0) continue;
                var pos = group.TransformToVisual(Root).TransformPoint(new(0, 0));
                int left = Math.Max(0, (int)Math.Floor(pos.X * scale));
                int right = Math.Min(limit, (int)Math.Ceiling((pos.X + group.ActualWidth) * scale));
                if (right <= left) continue;
                regions.Add(new RectInt32(left, (int)Math.Floor(pos.Y * scale),
                    right - left, (int)Math.Ceiling(group.ActualHeight * scale)));
            }
            InputNonClientPointerSource.GetForWindowId(AppWindow.Id)
                .SetRegionRects(NonClientRegionKind.Passthrough, regions.ToArray());
        }
        catch (Exception error) when (error is COMException or InvalidOperationException or ArgumentException)
        {
            LauncherLog.Write("ui", $"无法更新标题栏按钮区域：{error.Message}");
        }
    }

    private void SetPortUpdateCount(int count)
    {
        _pendingPorts = count;
        RefreshTitleUpdates();
    }

    private string? PendingLauncherVersion =>
        _availableUpdate is { } release && !_updateBlockedByRollback
        && !string.Equals(_settingsSession.Current.Updates.SkippedTag, release.Version, StringComparison.OrdinalIgnoreCase)
        && ((_lastUpdateSnapshot.CanInstall && !_lastUpdateSnapshot.IsWorking)
            || (_lastUpdateSnapshot.Activity == Updates.UpdateUiActivity.Downloading && _lastUpdateSnapshot.BackgroundDownload)
            || _lastUpdateSnapshot.Activity == Updates.UpdateUiActivity.ReadyToInstall)
            ? release.Version : null;

    private void RefreshTitleUpdates()
    {
        if (_titleUpdates is null) return;
        if (_closed || _activitySuspended) return;
        bool downloading = _lastUpdateSnapshot.Activity == Updates.UpdateUiActivity.Downloading
            && _lastUpdateSnapshot.BackgroundDownload;
        bool ready = _lastUpdateSnapshot.Activity == Updates.UpdateUiActivity.ReadyToInstall;
        // A background download already has a live task, so do not count it twice.
        _titleUpdates.Refresh(_text, downloading ? null : PendingLauncherVersion, _pendingPorts, _pendingMods, ready, _pendingPlugins);
    }

    private async Task CheckWorkshopUpdatesAsync(bool startup = false)
    {
        try
        {
            if (_closed || _network.ManualOffline || (startup && !_settingsSession.Current.Updates.AutoCheck))
                return;
            if (GameOrLaunchActive)
            {
                _gameBackground.Defer(ContentCheck.Workshop);
                return;
            }
            await PreferencesPane.CheckModUpdatesAsync(_modules.Workshop.Token);
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidOperationException
            or JsonException or ArgumentException or UnauthorizedAccessException or COMException)
        {
            LauncherLog.Write("workshop", $"检查模组更新失败：{error.Message}");
        }
    }

    private void OnTitleUpdateRequested(TitleUpdateKind kind) =>
        _ = _taskCenterActions.RunAsync(_modules, kind, () => ShowTitleUpdateAsync(kind));

    private async Task ShowTitleUpdateAsync(TitleUpdateKind kind)
    {
        if (TitleUpdateInteractionBlocked || _exitRequested || _updateDialogOpen || Root.XamlRoot is not { } root)
            return;
        try
        {
            PlayThemeSound("selected");
            switch (kind)
            {
                case TitleUpdateKind.Launcher when PendingLauncherVersion is { } version && !_updateOperation.Busy:
                    if (_lastUpdateSnapshot.Activity == Updates.UpdateUiActivity.Downloading && _lastUpdateSnapshot.BackgroundDownload)
                    {
                        if (!PreferencesPane.IsOpen)
                            OpenShellSection(NavSettings, "updates");
                        PreferencesPane.SelectUpdatesCategory();
                        break;
                    }
                    using (var action = CancellationTokenSource.CreateLinkedTokenSource(_modules.Update.Token))
                    {
                        if (!_updateOperation.TryBegin(action)) return;
                        try { await ShowUpdateDialogAsync(version, action, _availableUpdateNotes, _availableUpdateNotesFailed); }
                        finally
                        {
                            _updateOperation.End(action);
                            if (!_closed) PublishUpdateState(_lastUpdateSnapshot);
                        }
                    }
                    break;
                case TitleUpdateKind.Settings:
                    OpenSettingsCategory(PreferencesPane.SelectUpdatesCategory, initialCategory: "updates");
                    break;
                case TitleUpdateKind.Plugins:
                    if (!PreferencesPane.IsOpen)
                        OpenShellSection(NavSettings, "updates");
                    PreferencesPane.SelectPluginUpdates();
                    break;
                case TitleUpdateKind.Repositories:
                    await ShowPortUpdatesDialogAsync();
                    break;
                case TitleUpdateKind.Mods:
                    await PreferencesPane.ShowModUpdatesAsync(root);
                    break;
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (error is COMException or InvalidOperationException or ArgumentException
            or IOException or HttpRequestException or UnauthorizedAccessException or JsonException)
        {
            LauncherLog.Write("updates", $"任务中心操作失败：{error.Message}");
            if (!_closed) ShowLauncherNotice("updates.failure", _text.Get("updates"), _text.Get("updateFailed"));
        }
    }
}
