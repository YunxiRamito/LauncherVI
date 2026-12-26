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
    private LauncherTitleUpdates _titleUpdates = null!;
    private int _pendingPorts, _pendingMods, _pendingPlugins;
    private readonly HashSet<TitleUpdateKind> _activeTitleDialogs = [];
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _activityTimer;
    private bool _activityDirty;
    private bool _titleRefreshQueued;

    private void ApplyTitleUpdatesAppearance() =>
        _titleUpdates?.ApplyAppearance(_shellPalette, _highContrast,
            _appearance.WindowStyle == AppearanceWindowStyle.Windows11);

    private void InitializeTitleUpdates()
    {
        _titleUpdates = new LauncherTitleUpdates(
            TitleUpdateHost,
            (Style)Root.Resources["TitleUpdateButtonStyle"],
            (Microsoft.UI.Xaml.Media.Brush)Root.Resources["BadgeLabelBrush"],
            _reduceMotion);
        _titleUpdates.Requested += OnTitleUpdateRequested;
        _titleUpdates.ClearCompletedRequested += () =>
        {
            LauncherRuntime.UpdateCoordinator.ClearCompleted();
            RefreshUpdateActivity();
        };
        _titleUpdates.CancelTaskRequested += taskId =>
        {
            LauncherRuntime.UpdateCoordinator.Cancel(taskId);
            RefreshUpdateActivity();
        };
        LauncherRuntime.UpdateCoordinator.Changed += OnUpdateCoordinatorChanged;
        _activityTimer = DispatcherQueue.CreateTimer();
        _activityTimer.Interval = TimeSpan.FromMilliseconds(250);
        _activityTimer.IsRepeating = true;
        _activityTimer.Tick += (_, _) =>
        {
            if (_closed) { _activityTimer.Stop(); return; }
            if (!_activityDirty && !_titleUpdates.IsActivityFlyoutOpen)
            {
                var summary = LauncherRuntime.UpdateCoordinator.GetSummary();
                if (summary.ActiveCount == 0) { _activityTimer.Stop(); return; }
            }
            _activityDirty = false;
            RefreshUpdateActivity();
        };
        TitleBarContent.SizeChanged += (_, _) => Resize();
        TitleBrand.SizeChanged += (_, _) => Resize();
        TitleUpdateHost.SizeChanged += (_, _) => UpdateTitleHitRegions();
        TitleBarRight.SizeChanged += (_, _) => UpdateTitleHitRegions();
        // Restoring can move the tools without changing their size. The inset callback
        // runs before Arrange, so read the new positions after that layout pass.
        CaptionInset.RegisterPropertyChangedCallback(Microsoft.UI.Xaml.Controls.ColumnDefinition.WidthProperty,
            (_, _) =>
            {
                TitleBar.LayoutUpdated -= TitleBar_AfterInsetChange;
                TitleBar.LayoutUpdated += TitleBar_AfterInsetChange;
            });
        Activated += (_, args) =>
        {
            if (args.WindowActivationState != WindowActivationState.Deactivated)
                QueueTitleRefresh();
        };
        VisibilityChanged += (_, args) =>
        {
            if (args.Visible) QueueTitleRefresh();
        };
        // Leave a drag target between the last update and the window commands.
        void Resize()
        {
            _titleUpdates.Layout(TitleBarContent.ActualWidth - TitleBrand.ActualWidth - TitleBarContent.ColumnSpacing - 44);
            UpdateTitleHitRegions();
        }
        PreferencesPane.PluginUpdateCountChanged += count =>
        {
            _pendingPlugins = count;
            RefreshTitleUpdates();
        };
        PreferencesPane.ModUpdateCountChanged += count =>
        {
            _pendingMods = count;
            RefreshTitleUpdates();
        };
    }

    private void OnUpdateCoordinatorChanged()
    {
        _activityDirty = true;
        if (_closed) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_closed) return;
            if (_activityTimer is { IsRunning: false })
            {
                RefreshUpdateActivity();
                _activityTimer.Start();
            }
        });
    }

    private int _lastActiveTaskCount;

    private void RefreshUpdateActivity()
    {
        if (_closed) return;
        var coordinator = LauncherRuntime.UpdateCoordinator;
        var tasks = coordinator.GetSnapshots();
        var (active, _, avg, speed) = coordinator.GetSummary();
        _titleUpdates.RefreshActivity(_text, tasks, active, avg, speed);
        if (active > _lastActiveTaskCount && !_titleUpdates.IsActivityFlyoutOpen)
            _titleUpdates.PulseAttention();
        _lastActiveTaskCount = active;
        ShowWorkshopProgress();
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

    // SetTitleBar owns the drag area. Pass the page links and both command groups through to XAML.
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
            var regions = new List<RectInt32>(3);
            foreach (var group in new FrameworkElement[] { TitleUpdateHost, TitleBarRight, ShellNav })
            {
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
        && !string.Equals(LauncherRuntime.Settings.Updates.SkippedTag, release.Version, StringComparison.OrdinalIgnoreCase)
        && ((_lastUpdateSnapshot.CanInstall && !_lastUpdateSnapshot.IsWorking)
            || (_lastUpdateSnapshot.Activity == Updates.UpdateUiActivity.Downloading && _lastUpdateSnapshot.BackgroundDownload)
            || _lastUpdateSnapshot.Activity == Updates.UpdateUiActivity.ReadyToInstall)
            ? release.Version : null;

    private void RefreshTitleUpdates()
    {
        if (_closed) return;
        bool downloading = _lastUpdateSnapshot.Activity == Updates.UpdateUiActivity.Downloading
            && _lastUpdateSnapshot.BackgroundDownload;
        bool ready = _lastUpdateSnapshot.Activity == Updates.UpdateUiActivity.ReadyToInstall;
        double? progress = downloading ? (_lastUpdateSnapshot.ProgressPercent ?? 0) : null;
        _titleUpdates.Refresh(_text, PendingLauncherVersion, _pendingPorts, _pendingMods, progress, ready, _pendingPlugins);
    }

    private async Task CheckWorkshopUpdatesAsync(bool startup = false)
    {
        try
        {
            if (startup) await Task.Delay(TimeSpan.FromSeconds(10), _lifetime.Token);
            if (_closed || LauncherOnlineStatus.ManualOffline || (startup && !LauncherRuntime.Settings.Updates.AutoCheck))
                return;
            await PreferencesPane.CheckModUpdatesAsync(_lifetime.Token);
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidOperationException
            or JsonException or ArgumentException or UnauthorizedAccessException or COMException)
        {
            LauncherLog.Write("workshop", $"检查模组更新失败：{error.Message}");
        }
    }

    private async void OnTitleUpdateRequested(TitleUpdateKind kind)
    {
        if (TitleUpdateInteractionBlocked || _activeTitleDialogs.Contains(kind) || _updateDialogOpen || Root.XamlRoot is not { } root)
            return;
        _activeTitleDialogs.Add(kind);
        try
        {
            PlayThemeSound("selected");
            switch (kind)
            {
                case TitleUpdateKind.Launcher when PendingLauncherVersion is { } version && _updateAction is null:
                    if (_lastUpdateSnapshot.Activity == Updates.UpdateUiActivity.Downloading && _lastUpdateSnapshot.BackgroundDownload)
                    {
                        if (!PreferencesPane.IsOpen)
                            OpenShellSection(NavSettings, "updates");
                        PreferencesPane.SelectUpdatesCategory();
                        break;
                    }
                    using (var action = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token))
                    {
                        _updateAction = action;
                        try { await ShowUpdateDialogAsync(version, action, _availableUpdateNotes, _availableUpdateNotesFailed); }
                        finally
                        {
                            if (ReferenceEquals(_updateAction, action)) _updateAction = null;
                            if (!_closed) PublishUpdateState(_lastUpdateSnapshot);
                        }
                    }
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
            LauncherLog.Write("updates", $"标题栏更新失败：{error.Message}");
            if (!_closed) ShowLauncherNotice("updates.failure", _text.Get("updates"), _text.Get("updateFailed"));
        }
        finally { _activeTitleDialogs.Remove(kind); }
    }
}
