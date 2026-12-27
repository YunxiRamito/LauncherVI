using System.Diagnostics;
using LauncherVI.Shared;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private WorkshopTransferCard? _homeTransfer;
    private WorkshopPane.Transfer? _workshopTransfer;

    private void InitializeWorkshopProgress()
    {
        // Same auto-sized dock slot, separate controls and cancellation. Launch/port tasks always win.
        _homeTransfer = new WorkshopTransferCard("HomeWorkshop", LaunchProgressCard.Background,
            LaunchProgressCard.BorderBrush, LaunchProgressStageText.Foreground, LaunchCardProgressBar.Foreground);
        var card = _homeTransfer.Card;
        card.Margin = LaunchProgressCard.Margin;
        Grid.SetColumn(card, Grid.GetColumn(LaunchProgressCard));
        Grid.SetColumnSpan(card, Grid.GetColumnSpan(LaunchProgressCard));
        ControlPanel.Children.Add(card);
        card.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, (_, _) => TrackProgressWidgets());
        LaunchProgressCard.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, (_, _) =>
        {
            ShowWorkshopProgress();
            TrackProgressWidgets();
        });
        PreferencesPane.WorkshopTransferChanged += transfer =>
        {
            _workshopTransfer = transfer;
            ShowWorkshopProgress();
        };
    }

    private int _unifiedDownloadDepth;

    private bool IsUnifiedDownloadActive =>
        _unifiedDownloadDepth > 0 || Engine.LauncherRuntime.UpdateCoordinator.HasActiveContentTransfer;

    // The button owns the entire deployment, including preparation before the
    // coordinator creates a task. Only its own task may drive the percentage.
    private string? _buttonInstallAction;
    private string? _buttonDownloadId;

    private void ShowInstallProgress(string label, double? percent = null)
    {
        if (!_inlineLaunchLoading || _buttonInstallAction is null) return;
        LaunchHint.Visibility = Visibility.Collapsed;
        LaunchProgressBar.Visibility = Visibility.Visible;
        LaunchProgressBar.IsIndeterminate = percent is null && !_reduceMotion;
        LaunchProgressBar.Value = percent ?? 0;
        if (LaunchLabel.Text == label) return;
        LaunchLabel.Text = label;
        AutomationProperties.SetName(LaunchButton, label);
    }

    private void RefreshInstallProgress(IReadOnlyList<Engine.UpdateTaskSnapshot> tasks)
    {
        if (_buttonDownloadId is null || _buttonInstallAction is null ||
            tasks.FirstOrDefault(t => t.Id == _buttonDownloadId && t.IsActive) is not { } task) return;
        if (task.Status == _text.Get("updatesInstalling"))
        {
            ShowInstallProgress(task.Status, 100);
            return;
        }
        var label = _text.Get(_buttonInstallAction == "launchSwitchVersion" ? "launchUpdating" : "launchDeploying");
        if (task.TotalBytes > 0)
            ShowInstallProgress($"{label} {Math.Floor(task.Percent)}%", task.Percent);
        else
            ShowInstallProgress(label);
    }

    private IDisposable BeginUnifiedDownloadBatch()
    {
        Interlocked.Increment(ref _unifiedDownloadDepth);
        if (!_closed && _inlineLaunchLoading)
        {
            if (LaunchProgressCard.Visibility == Visibility.Visible) EndInlineLaunchProgress();
            if (_buttonInstallAction is not null)
                ShowInstallProgress(_text.Get(_buttonInstallAction == "launchSwitchVersion" ? "launchUpdating" : "launchDeploying"));
            else
                LaunchLabel.Text = _text.Get("launchDeploying");
        }
        return new UnifiedDownloadBatchScope(this);
    }

    private sealed class UnifiedDownloadBatchScope(MainWindow owner) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0 &&
                Interlocked.Decrement(ref owner._unifiedDownloadDepth) == 0)
            {
                owner.DispatcherQueue.TryEnqueue(() =>
                {
                    if (!owner._closed && !owner._launchInFlight)
                        owner.UpdateLaunchAvailability();
                });
            }
        }
    }

    private void ShowWorkshopProgress()
    {
        if (_closed || _homeTransfer == null) return;
        bool transferring = IsUnifiedDownloadActive;
        if (_unifiedDownloadDepth > 0 && LaunchProgressCard.Visibility == Visibility.Visible)
            LaunchProgressCard.Visibility = Visibility.Collapsed;
        bool available = LaunchProgressCard.Visibility != Visibility.Visible && !transferring;
        _homeTransfer.Show(available ? _workshopTransfer : null, available && !_reduceMotion,
            _appearance.WindowStyle == AppearanceWindowStyle.Windows11);
    }

    private double? _inlineLaunchPercent;
    private string? _inlineLaunchDetail;
    private Storyboard? _launchProgressCardStoryboard;
    private long? _launchProgressFrame;
    private readonly Dictionary<FrameworkElement, RectangleGeometry> _launchWidgetClips = new();

    // Keep the widget layout intact even when the compact dock grows upwards. Collapsing a
    // widget would make the surface reflow, so use a temporary empty clip on each overlap.
    private bool _trackingProgressWidgets;
    private void TrackProgressWidgets()
    {
        bool visible = !_closed && (LaunchProgressCard.Visibility == Visibility.Visible ||
            _homeTransfer?.Card.Visibility == Visibility.Visible);
        if (visible == _trackingProgressWidgets) return;
        _trackingProgressWidgets = visible;
        if (visible)
        {
            ControlPanel.LayoutUpdated += AvoidLaunchWidgetOverlap;
            return;
        }
        ControlPanel.LayoutUpdated -= AvoidLaunchWidgetOverlap;
        foreach (var (widget, clip) in _launchWidgetClips)
            if (ReferenceEquals(widget.Clip, clip))
                widget.Clip = null;
        _launchWidgetClips.Clear();
    }

    private void AvoidLaunchWidgetOverlap(object? sender, object args)
    {
        if (_closed || !_trackingProgressWidgets || !ControlPanel.IsLoaded)
            return;
        try
        {
            if (PluginSurfaceHost.Content is LauncherWidgetsSurface surface && surface.IsLoaded)
                foreach (var widget in surface.Cards)
                    UpdateLaunchWidgetClip(widget);
            UpdateLaunchWidgetClip(DashboardCardsHost);
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException
            or System.Runtime.InteropServices.COMException)
        {
            // The widget surface may detach during a reload. Retry on the next layout.
        }
    }

    private void UpdateLaunchWidgetClip(FrameworkElement widget)
    {
        if (!widget.IsLoaded || widget.Visibility != Visibility.Visible)
            return;
        var bounds = widget.TransformToVisual(ControlPanel).TransformBounds(
            new Windows.Foundation.Rect(0, 0, widget.ActualWidth, widget.ActualHeight));
        bool overlaps = LaunchProgressPresentation.OverlapsControls(bounds.Left, bounds.Top,
            bounds.Right, bounds.Bottom, ControlPanel.ActualWidth, ControlPanel.ActualHeight);
        if (overlaps && widget.Clip is null)
        {
            var clip = new RectangleGeometry { Rect = new Windows.Foundation.Rect(0, 0, 0, 0) };
            _launchWidgetClips[widget] = clip;
            widget.Clip = clip;
        }
        else if (!overlaps && _launchWidgetClips.Remove(widget, out var previous) && ReferenceEquals(widget.Clip, previous))
            widget.Clip = null;
    }

    /// <summary>
    /// 进入无主题内联启动进度态：展开独立进度卡片，保持充足空间与清晰对比度。
    /// 主题全屏加载页（_launchLoadingScreenOpen）不走此卡片。
    /// </summary>
    private void BeginInlineLaunchProgress()
    {
        if (LaunchProgressCard is null)
            return;

        _inlineLaunchPercent = null;
        _inlineLaunchDetail = null;
        _launchProgressCardStoryboard?.Stop();
        _launchProgressCardStoryboard = null;
        StopLaunchProgressAnimation();

        // 独立进度卡片负责承载详细副文案与真进度条，避免窄启动按钮内文案被截断。
        LaunchHint.Visibility = Visibility.Collapsed;
        LaunchProgressBar.IsIndeterminate = false;
        LaunchProgressBar.Value = 0;
        LaunchProgressBar.Visibility = Visibility.Collapsed;

        if (_buttonInstallAction is not null)
        {
            LaunchProgressCard.Visibility = Visibility.Collapsed;
            ShowInstallProgress(_text.Get(_buttonInstallAction == "launchSwitchVersion" ? "updatesPreparing" : "launchPreparingDeployment"));
            return;
        }
        if (_unifiedDownloadDepth > 0)
        {
            if (LaunchProgressCard.Visibility == Visibility.Visible)
                LaunchProgressCard.Visibility = Visibility.Collapsed;
            return;
        }
        ApplyInlineLaunchSnapshot(LaunchProgressPresentation.Build(
            rawStatus: null,
            percentage: null,
            fallbackStageTitle: LaunchLabel.Text));

        if (LaunchProgressCard.Visibility != Visibility.Visible)
        {
            LaunchProgressCard.Visibility = Visibility.Visible;
            if (_reduceMotion)
            {
                LaunchProgressCard.Opacity = 1;
                LaunchProgressCardTransform.Y = 0;
            }
            else
            {
                LaunchProgressCard.Opacity = 0;
                LaunchProgressCardTransform.Y = 8;

                var fade = new DoubleAnimation
                {
                    From = 0,
                    To = 1,
                    Duration = TimeSpan.FromMilliseconds(180),
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                };
                Storyboard.SetTarget(fade, LaunchProgressCard);
                Storyboard.SetTargetProperty(fade, "Opacity");

                var slide = new DoubleAnimation
                {
                    From = 8,
                    To = 0,
                    Duration = TimeSpan.FromMilliseconds(220),
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                };
                Storyboard.SetTarget(slide, LaunchProgressCardTransform);
                Storyboard.SetTargetProperty(slide, "Y");

                var storyboard = new Storyboard();
                storyboard.Children.Add(fade);
                storyboard.Children.Add(slide);
                storyboard.Completed += (_, _) =>
                {
                    if (ReferenceEquals(_launchProgressCardStoryboard, storyboard))
                    {
                        LaunchProgressCard.Opacity = 1;
                        LaunchProgressCardTransform.Y = 0;
                    }
                };
                _launchProgressCardStoryboard = storyboard;
                storyboard.Begin();
            }
        }
    }

    /// <summary>
    /// 更新无主题内联进度卡片内容。
    /// <paramref name="preservePercentWhenNull"/> 为 true 时（例如每秒计时 Tick），
    /// 保留当前阶段最近一次收到的真进度百分比，不再把进度条冲回不定态。
    /// </summary>
    private void UpdateInlineLaunchProgress(
        string? information,
        double? percentage,
        bool preservePercentWhenNull = false,
        TimeSpan? elapsed = null)
    {
        if (!_inlineLaunchLoading || _launchLoadingScreenOpen || LaunchProgressCard is null)
            return;

        if (_buttonInstallAction is not null || _unifiedDownloadDepth > 0) return;
        if (LaunchProgressCard.Visibility != Visibility.Visible)
            BeginInlineLaunchProgress();

        if (percentage is { } valid && double.IsFinite(valid))
            _inlineLaunchPercent = Math.Clamp(valid, 0, 100);
        else if (!preservePercentWhenNull)
            _inlineLaunchPercent = null;

        if (!preservePercentWhenNull)
            _inlineLaunchDetail = string.IsNullOrWhiteSpace(information) ? null : information;

        string? effectiveStatus = preservePercentWhenNull && !string.IsNullOrWhiteSpace(_inlineLaunchDetail)
            ? _inlineLaunchDetail
            : information;

        var snapshot = LaunchProgressPresentation.Build(
            rawStatus: effectiveStatus,
            percentage: _inlineLaunchPercent,
            fallbackStageTitle: LaunchLabel.Text,
            fallbackElapsed: elapsed);

        ApplyInlineLaunchSnapshot(snapshot);
    }

    private void ResetInlineLaunchStageProgress()
    {
        _inlineLaunchPercent = null;
        _inlineLaunchDetail = null;
    }

    private void ApplyInlineLaunchSnapshot(LaunchProgressSnapshot snapshot)
    {
        if (LaunchProgressCard is null)
            return;

        LaunchProgressStageGlyph.Glyph = snapshot.StageGlyph;
        if (LaunchProgressStageText.Text != snapshot.StageTitle)
            LaunchProgressStageText.Text = snapshot.StageTitle;

        if (LaunchProgressDetailText.Text != snapshot.DetailText)
            LaunchProgressDetailText.Text = snapshot.DetailText;
        LaunchProgressDetailText.Visibility = snapshot.DetailText.Length > 0
            ? Visibility.Visible
            : Visibility.Collapsed;

        if (LaunchProgressPercentText.Text != snapshot.PercentText)
            LaunchProgressPercentText.Text = snapshot.PercentText;
        LaunchProgressPercentText.Visibility = snapshot.PercentText.Length > 0
            ? Visibility.Visible
            : Visibility.Collapsed;

        if (LaunchProgressElapsedText.Text != snapshot.ElapsedText)
            LaunchProgressElapsedText.Text = snapshot.ElapsedText;
        LaunchProgressElapsedText.Visibility = snapshot.ElapsedText.Length > 0
            ? Visibility.Visible
            : Visibility.Collapsed;

        if (snapshot.Percentage is not { } target)
        {
            StopLaunchProgressAnimation();
            if (!LaunchCardProgressBar.IsIndeterminate)
                LaunchCardProgressBar.IsIndeterminate = true;
        }
        else if (_reduceMotion || LaunchCardProgressBar.IsIndeterminate || target <= LaunchCardProgressBar.Value)
        {
            // First measurement, a real restart, or reduced motion: show the actual value.
            StopLaunchProgressAnimation();
            if (LaunchCardProgressBar.IsIndeterminate)
                LaunchCardProgressBar.IsIndeterminate = false;
            if (LaunchCardProgressBar.Value != target)
                LaunchCardProgressBar.Value = target;
        }
        else if (_launchProgressFrame is null)
        {
            // Speed, timer and byte reports share one frame clock. Stopping and restarting
            // a Value storyboard here would expose its old base value between reports.
            _launchProgressFrame = Stopwatch.GetTimestamp();
            CompositionTarget.Rendering += RenderLaunchProgress;
        }

        AutomationProperties.SetName(LaunchProgressCard, snapshot.AccessibleSummary);
        AutomationProperties.SetHelpText(LaunchButton, snapshot.AccessibleSummary);
    }

    private void RenderLaunchProgress(object? sender, object args)
    {
        if (_closed || _inlineLaunchPercent is not { } target || _launchProgressFrame is not { } last)
        {
            StopLaunchProgressAnimation();
            return;
        }

        long now = Stopwatch.GetTimestamp();
        _launchProgressFrame = now;
        double value = LaunchProgressPresentation.AdvanceBar(
            LaunchCardProgressBar.Value, target, Stopwatch.GetElapsedTime(last, now), _reduceMotion);
        LaunchCardProgressBar.Value = value;
        if (value == target)
            StopLaunchProgressAnimation();
    }

    private void StopLaunchProgressAnimation()
    {
        if (_launchProgressFrame is null)
            return;
        CompositionTarget.Rendering -= RenderLaunchProgress;
        _launchProgressFrame = null;
    }

    private void EndInlineLaunchProgress()
    {
        _inlineLaunchPercent = null;
        _inlineLaunchDetail = null;
        _launchProgressCardStoryboard?.Stop();
        _launchProgressCardStoryboard = null;
        StopLaunchProgressAnimation();

        if (LaunchProgressCard is null)
            return;

        LaunchCardProgressBar.IsIndeterminate = false;
        LaunchCardProgressBar.Value = 0;
        LaunchProgressCard.Visibility = Visibility.Collapsed;
        LaunchProgressCard.Opacity = 1;
        LaunchProgressCardTransform.Y = 0;
        LaunchProgressDetailText.Text = string.Empty;
        LaunchProgressPercentText.Text = string.Empty;
        LaunchProgressElapsedText.Text = string.Empty;
    }
}
