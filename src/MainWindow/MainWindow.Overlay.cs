using LauncherVI.Engine;
using LauncherVI.Plugins;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Rect = Windows.Foundation.Rect;
using VirtualKey = Windows.System.VirtualKey;

namespace LauncherVI;

/// <summary>
/// 宿主侧的「插件浮层」：和主页舞台是两回事。
///
/// <see cref="ISurfaceProvider"/> 只有一个槽位（<c>ApplyPluginSurface</c> 取第一个），
/// 那是画布插件的地盘；弹幕、录制指示这类东西要盖在整窗上，又不能把画布挤掉，所以走这里。
/// 浮层可以同时挂多个，不参与主页布局，尺寸跟着窗口走。
///
/// 浮层与缩放视口共用 PageMotionHost，按原生尺寸跟随首页切换，位于主题播放层下方。
/// 设置、控制台等面板打开时由 <see cref="ApplyOverlayVisibility"/> 隐藏浮层。
///
/// 事件全部收敛到 UI 线程；任何一个插件抛错都只影响它自己那一条挂载。
/// </summary>
public sealed partial class MainWindow
{
    private readonly HostWindowState _hostWindowState = new();
    private readonly List<OverlayMount> _overlayMounts = [];

    /// <summary>设置 / 控制台 / 仓库选择器有没有盖在主页上。</summary>
    private bool _overlayPanelsOpen;

    /// <summary>One mounted overlay: who owns it and what it asked for.</summary>
    private sealed class OverlayMount
    {
        internal LoadedPlugin Plugin = null!;
        internal FrameworkElement Element = null!;
        internal PluginOverlayContext Context = null!;
        internal bool WantsHitTest;
        internal bool HiddenByPlugin;

        /// <summary>上次落进元素上的可见性，避免每次事件都重写一遍属性。</summary>
        internal bool AppliedVisible = true;
    }

    /// <summary>
    /// 挂好窗口状态与浮层容器的监听。必须在插件宿主 <c>Start()</c> 之前调用：
    /// 插件在 <c>Initialize</c> 里就能读到窗口状态。
    /// </summary>
    private void InitializePluginOverlays()
    {
        // 插件的 ShowNotice 走启动器自己的通知窗，和账号、更新用的是同一处。
        _hostWindowState.NoticeHandler = (title, detail) => ShowLauncherNotice("plugins.general", title, detail);

        foreach (FrameworkElement panel in new FrameworkElement[] { PreferencesPane, ConsolePane, ParamsFlyout, AiChatDrawer, RepositoryPickerPanel })
            panel.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, OnOverlayPanelVisibilityChanged);

        PluginOverlayHost.SizeChanged += (_, _) =>
        {
            if (!OnLaunchPage && _overlayMounts.Any(mount => mount.Plugin.IsDanmakuWidget))
                UpdateLayoutWidth(ScaledContent.Width);
            SyncOverlayGeometry();
        };
        PluginOverlayHost.Loaded += (_, _) => SyncOverlayGeometry();
        RepositoryPicker.SizeChanged += (_, _) => QueueSyncOverlayGeometry();
        BottomDock.SizeChanged += (_, _) => QueueSyncOverlayGeometry();
        GreetingPanel.SizeChanged += (_, _) => QueueSyncOverlayGeometry();
        HomeProfile.SizeChanged += (_, _) => QueueSyncOverlayGeometry();
        ControlPanel.SizeChanged += (_, _) => QueueSyncOverlayGeometry();
        ScaledContent.SizeChanged += (_, _) => QueueSyncOverlayGeometry();
        PluginOverlayHost.KeyDown += PluginOverlayHost_KeyDown;

        // 前台判定沿用宿主已有的一条：Activated 的 Deactivated 才是「不在前台」，
        // 窗口还没显示出来的那种 Activated 也会带 NonClientActivated，这里只关心前台/后台。
        Activated += (_, args) =>
            _hostWindowState.SetActive(args.WindowActivationState != WindowActivationState.Deactivated);

        ApplyOverlayVisibility();
    }

    private void OnOverlayPanelVisibilityChanged(DependencyObject sender, DependencyProperty property)
    {
        if (sender is FrameworkElement panel)
            Engine.LauncherCrashContext.Record(panel.Visibility == Visibility.Visible
                ? Engine.LauncherCrashContext.Action.Open : Engine.LauncherCrashContext.Action.Close, panel.GetType().Name);
        bool open = PreferencesPane.Visibility == Visibility.Visible
            || ConsolePane.Visibility == Visibility.Visible
            || ParamsFlyout.Visibility == Visibility.Visible
            || AiChatDrawer.Visibility == Visibility.Visible
            || RepositoryPickerPanel.Visibility == Visibility.Visible;
        if (open == _overlayPanelsOpen)
            return;
        _overlayPanelsOpen = open;
        ApplyOverlayVisibility();
        ApplySettingsRail(reconcileDismissFocus: false);
    }

    /// <summary>
    /// 按当前插件集合挂载 / 卸载浮层。插件的启用、停用、安装、移除都走这里，
    /// 所以「关掉插件 → 元素回收」不是靠插件自觉，而是宿主真的把元素摘下来。
    /// </summary>
    private void ApplyPluginOverlays()
    {
        if (_pluginHost is null || PluginOverlayHost is null)
            return;

        var live = _pluginHost.OverlayPlugins().ToList();

        // 已经不在列表里的（停用 / 移除 / 加载失败）先摘掉。
        for (int index = _overlayMounts.Count - 1; index >= 0; index--)
        {
            var mount = _overlayMounts[index];
            if (live.Any(plugin => ReferenceEquals(plugin, mount.Plugin)))
                continue;
            UnmountOverlay(mount);
            _overlayMounts.RemoveAt(index);
            LauncherLog.Write("plugins", $"已卸载插件浮层：{mount.Plugin.Manifest.Id}");
        }

        foreach (var plugin in live)
        {
            if (_overlayMounts.Any(mount => ReferenceEquals(mount.Plugin, plugin)))
                continue;
            if (MountOverlay(plugin) is { } mounted)
                _overlayMounts.Add(mounted);
        }

        PluginOverlayHost.Visibility = _overlayMounts.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        UpdateLayoutWidth(ScaledContent.Width);
        SyncOverlayGeometry();
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, SyncOverlayGeometry);
        ApplyOverlayVisibility();
    }

    // The overlay holds live brushes. Never mutate shared window resources
    // when account preferences or the local danmaku override change.
    private readonly SolidColorBrush _danmakuAccent = new();
    private readonly SolidColorBrush _danmakuLabel = new();

    private void RefreshDanmakuBrushes()
    {
        string? color = _appearance.UseThemeColorOverride ? _activeThemePack?.DanmakuAccent : null;
        if (!_highContrast && (LauncherPalette.TryParseColor(color, out var accent) ||
            LauncherPalette.TryParseColor(_account?.DanmakuStyle?.DisplayAccent, out accent)))
        {
            _danmakuAccent.Color = accent;
            _danmakuLabel.Color = LauncherPalette.Contrast(accent, Microsoft.UI.Colors.White) >= 4.5
                ? Microsoft.UI.Colors.White : Microsoft.UI.Colors.Black;
            return;
        }
        _danmakuAccent.Color = _palette.Accent;
        _danmakuLabel.Color = _palette.AccentText;
    }

    private OverlayMount? MountOverlay(LoadedPlugin plugin)
    {
        if (plugin.OverlayProvider is null || _pluginHost is null)
            return null;

        var mount = new OverlayMount { Plugin = plugin };
        try
        {
            var services = new LauncherPluginServices(() => _text.Language, PluginGreeting);
            services.AttachLoadSampler(SampleMachineLoad);

            var context = new PluginOverlayContext(
                key => (plugin.IsDanmakuWidget, key) switch
                {
                    (true, "AccentBrush") => _danmakuAccent,
                    (true, "AccentLabelBrush") => _danmakuLabel,
                    _ => (Brush)ResolvePaletteBrush(key)
                },
                _text.Get,
                _text.Language,
                services.Snapshot(),
                _pluginHost.SettingsFor(plugin.Manifest.Id),
                new PluginLogger(plugin.Manifest.Id),
                LauncherPaths.DataDir,
                new PluginWindowService(this, _hostWindowState, new PluginNotifications(plugin.Manifest)))
            {
                HitTestRequested = wanted =>
                {
                    mount.WantsHitTest = wanted;
                    ApplyOverlayVisibility();
                },
                VisibleRequested = visible =>
                {
                    bool changed = mount.HiddenByPlugin == visible;
                    mount.HiddenByPlugin = !visible;
                    if (changed && plugin.IsDanmakuWidget && !OnLaunchPage)
                        UpdateLayoutWidth(ScaledContent.Width);
                    ApplyOverlayVisibility();
                },
                SoundRequested = actionId =>
                {
                    if (!string.IsNullOrWhiteSpace(actionId))
                        PlayThemeSound(actionId);
                },
            };
            mount.Context = context;
            if (plugin.IsDanmakuWidget)
            {
                context.ConfigureWidgetLayout(static (_, _) => { }, static () => { },
                    x => ComputeDanmakuBounds(context.AnchorRect, x));
            }

            // Guard 让插件回调失败计入该插件的失败次数（否则 Failures 永远是 0，
            // 类注释里"反复失败的插件会被记下来"就只是句空话）。
            var element = _pluginHost.Guard(plugin, () => plugin.OverlayProvider!.CreateOverlay(context));
            if (element is null)
                return null;

            mount.Element = element;
            PluginOverlayHost.Children.Add(element);
            LauncherLog.Write("plugins", $"已挂载插件浮层：{plugin.Manifest.Id}");
            return mount;
        }
        catch (Exception error)
        {
            // 浮层建不起来只是少一层画面，不能把主页带走。
            LauncherLog.Write("plugins", $"{plugin.Manifest.Id} 浮层构建失败：{error}");
            try
            {
                if (mount.Element is not null)
                    PluginOverlayHost.Children.Remove(mount.Element);
            }
            catch (Exception detachError) when (detachError is InvalidOperationException or ArgumentException)
            {
                // Already gone; nothing to undo.
            }
            return null;
        }
    }

    private void UnmountOverlay(OverlayMount mount)
    {
        try
        {
            PluginOverlayHost?.Children.Remove(mount.Element);
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException)
        {
            // Already detached.
        }

        // 让插件自己收尾（断流、停定时器）。停用路径上 Shutdown 已经由宿主调过一次，
        // 这里的调用只是保底，插件那边必须幂等。
        try
        {
            mount.Plugin.Instance?.Shutdown();
        }
        catch (Exception error)
        {
            LauncherLog.Write("plugins", $"{mount.Plugin.Manifest.Id} 浮层收尾失败：{error.Message}");
        }
    }

    private bool _overlayGeometrySyncQueued;

    private void QueueSyncOverlayGeometry()
    {
        if (_closed || _overlayGeometrySyncQueued || (_overlayMounts.Count == 0 && _widgetsSurface is null))
            return;

        _overlayGeometrySyncQueued = DispatcherQueue.TryEnqueue(
            Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,
            () =>
            {
                _overlayGeometrySyncQueued = false;
                if (!_closed)
                    SyncOverlayGeometry();
            });
    }

    /// <summary>窗口尺寸变了就把浮层重新撑满，并通知插件重算轨道 / 坐标。</summary>
    private void SyncOverlayGeometry()
    {
        if (_widgetsSurface is { IsLoaded: true } surface && ReferenceEquals(PluginSurfaceHost.Content, surface))
            surface.FitDefaultWidgets(GreetingPanel, ControlPanel,
                _compactLayout ? 64d / Math.Max(.5, (_appearance.UiScale ?? 100) / 100d) : 0);
        if (PluginOverlayHost is null || _overlayMounts.Count == 0)
            return;

        double width = PluginOverlayHost.ActualWidth;
        double height = PluginOverlayHost.ActualHeight;
        if (width <= 0 || height <= 0)
            return;

        double scale = PluginOverlayHost.XamlRoot?.RasterizationScale ?? 1;
        Rect anchorRect = ComputeOverlayAnchorRect();
        foreach (var mount in _overlayMounts)
        {
            mount.Element.Width = width;
            mount.Element.Height = height;
            mount.Context.UpdateGeometry(width, height, scale, anchorRect);
            if (mount.Plugin.IsDanmakuWidget && !OnLaunchPage && HomeProfile.Visibility == Visibility.Visible)
                mount.Context.UpdateWidgetLayout(true, null, ComputeDanmakuBounds(anchorRect, 1, besideAccount: true));
        }
    }

    private Rect ComputeDanmakuBounds(Rect anchor, double x, bool besideAccount = false)
    {
        if (anchor.Width <= 0 || anchor.Height <= 0) return default;
        // Leave the settings rail and the greeting accessible at either left corner.
        var stage = StageToOverlayLayout();
        if (besideAccount && !OnLaunchPage && HomeProfile is { Visibility: Visibility.Visible, ActualHeight: > 0 })
        {
            // Use arranged positions so that entrance and pointer animations never move the dock.
            // The top edge also marks where an editor wider than the gap can clear the launcher.
            var dock = BottomDock.ActualOffset;
            var profile = HomeProfile.ActualOffset;
            var controls = ControlPanel.ActualOffset;
            var corner = stage.TransformPoint(new Windows.Foundation.Point(
                dock.X + controls.X + ControlPanel.ActualWidth + 2, dock.Y + controls.Y));
            var center = stage.TransformPoint(new Windows.Foundation.Point(
                dock.X + profile.X + HomeProfile.Padding.Left + HomeProfile.BorderThickness.Left,
                dock.Y + profile.Y + HomeProfile.ActualHeight / 2));
            if (center.X > corner.X && center.Y > corner.Y)
                return new Rect(corner.X, corner.Y, center.X - corner.X, center.Y - corner.Y);
        }
        var start = stage.TransformPoint(new Windows.Foundation.Point(PluginSurfaceHost.Margin.Left + 24, _shortHomeStack ? 3 : 16));
        double left = start.X, right = anchor.Right, top = start.Y, bottom = anchor.Top - 8;
        // Reserve the entire editor column even while collapsed. Clicking the bubble
        // must not move its anchor or expand over a visible leaderboard.
        double bubbleLeft = left + x * Math.Max(0, right - left - 50);
        double width = Math.Min(Math.Max(200, anchor.Width), Math.Max(0, right - left));
        double editorLeft = Math.Clamp(x < .5 ? bubbleLeft : bubbleLeft + 50 - width, left, Math.Max(left, right - width));
        if (GreetingPanel is { Visibility: Visibility.Visible, ActualHeight: > 0 })
        {
            var greeting = stage.TransformPoint(new Windows.Foundation.Point(
                BottomDock.ActualOffset.X + GreetingPanel.ActualOffset.X + GreetingPanel.ActualWidth,
                BottomDock.ActualOffset.Y + GreetingPanel.ActualOffset.Y));
            if (editorLeft < greeting.X) bottom = Math.Min(bottom, greeting.Y - 8);
        }
        if (_widgetsSurface is not null && ReferenceEquals(PluginSurfaceHost.Content, _widgetsSurface))
        {
            foreach (var card in _widgetsSurface.Cards)
            {
                if (card.Visibility != Visibility.Visible || card.Opacity == 0 || card.ActualHeight <= 0) continue;
                double px = Canvas.GetLeft(card), py = Canvas.GetTop(card);
                if (!double.IsFinite(px) || !double.IsFinite(py)) continue;
                var bounds = stage.TransformBounds(new Rect(px + PluginSurfaceHost.Margin.Left, py,
                    card.ActualWidth, card.ActualHeight));
                if (bounds.Right <= editorLeft || bounds.Left >= editorLeft + width) continue;
                if (bounds.Top < bottom && bounds.Bottom + 8 <= bottom - 50)
                    top = Math.Max(top, bounds.Bottom + 8);
            }
        }
        return new Rect(left, top, Math.Max(0, right - left), Math.Max(0, bottom - top));
    }

    // ScaledViewport and PluginOverlayHost fill the same content row. Stop at
    // the Viewbox to retain its layout scale but exclude the page slide applied
    // to its RenderTransform. Both the editor and live feed use this space.
    private Microsoft.UI.Xaml.Media.GeneralTransform StageToOverlayLayout() =>
        Stage.TransformToVisual(ScaledViewport);

    private Rect ComputeOverlayAnchorRect()
    {
        if (RepositoryPicker is not { ActualWidth: > 0, ActualHeight: > 0 } ||
            ControlPanel is not { ActualWidth: > 0, ActualHeight: > 0 })
        {
            return default;
        }

        try
        {
            // ActualOffset is the arranged position in the direct parent. A transform
            // from the picker itself would include the dock entrance and press scale.
            // Convert only once, from the stationary stage to the overlay's DIP space.
            var dock = BottomDock.ActualOffset;
            double width = Math.Min(384, Math.Max(0, ScaledContent.ActualWidth - BottomDock.Margin.Left - BottomDock.Margin.Right));
            double right = ScaledContent.ActualWidth - BottomDock.Margin.Right;
            double top = HomeProfile.Visibility == Visibility.Visible && HomeProfile.ActualHeight > 0
                ? dock.Y + HomeProfile.ActualOffset.Y : dock.Y + ControlPanel.ActualOffset.Y + ControlPanel.ActualHeight;
            // In narrow layouts a full card can extend into the launch controls.
            // Keep it in the account column and clear only those controls, not the entire title.
            if (_compactLayout)
                top = Math.Min(top, dock.Y + ControlPanel.ActualOffset.Y);
            return StageToOverlayLayout().TransformBounds(new Rect(
                right - width, top, width, Math.Max(0, ScaledContent.ActualHeight - top)));
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException)
        {
        }

        return default;
    }

    /// <summary>
    /// 浮层的可见性由三件事决定：宿主是否最小化、宿主面板是否打开、插件自己是否要求隐藏。
    /// 最小化时折叠（不进合成树，DWM 不再为它合成），恢复时放回来 —— 和主题画布同一套理由。
    /// </summary>
    private void ApplyOverlayVisibility()
    {
        if (PluginOverlayHost is null)
            return;

        // 开场动画 / 游戏加载页会盖满整屏，而且它是"一次性播完就收"的东西；
        // 浮层这时候露出来只会碍眼（用户实测：开场时弹幕按钮叠在画面上）。
        bool hiddenByHost = OnLaunchPage || _startupHomePending || _themePlaybackHidesCaption ||
            _hostWindowState.IsMinimized || _overlayPanelsOpen || ThemePlayback.HasLauncherRun;

        foreach (var mount in _overlayMounts)
        {
            bool visible = !hiddenByHost && !mount.HiddenByPlugin;
            if (visible != mount.AppliedVisible)
            {
                mount.AppliedVisible = visible;
                mount.Element.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            }

            // 命中测试逐层设置：容器本身没有背景（空白处仍然穿透），
            // 这样「只有一个浮层要点击」不会把整块铺满窗口的容器变成吞点击的罩子。
            mount.Element.IsHitTestVisible = visible && mount.WantsHitTest;
        }

        PluginOverlayHost.IsHitTestVisible = true;
    }

    /// <summary>从主页键盘焦点向上进入可见浮层的首个可操作控件（如弹幕输入框或「弹」按钮）。</summary>
    private bool TryFocusOverlayDock()
    {
        if (PluginOverlayHost is null || PluginOverlayHost.Visibility != Visibility.Visible || !PluginOverlayHost.IsHitTestVisible)
            return false;

        Control? preferred = FindOverlayFocusTarget(PluginOverlayHost, "DanmakuSendInput")
            ?? FindOverlayFocusTarget(PluginOverlayHost, "DanmakuBubbleButton")
            ?? FindAnyOverlayFocusTarget(PluginOverlayHost);
        return preferred is not null && preferred.Focus(FocusState.Keyboard);
    }

    private static Control? FindOverlayFocusTarget(DependencyObject root, string automationId)
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int index = 0; index < count; index++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, index);
            if (child is Control control &&
                control.Visibility == Visibility.Visible &&
                control.IsEnabled &&
                control.IsTabStop &&
                string.Equals(AutomationProperties.GetAutomationId(control), automationId, StringComparison.Ordinal))
            {
                return control;
            }
            if (child is UIElement { Visibility: Visibility.Collapsed })
                continue;
            if (FindOverlayFocusTarget(child, automationId) is { } found)
                return found;
        }
        return null;
    }

    private static Control? FindAnyOverlayFocusTarget(DependencyObject root)
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int index = 0; index < count; index++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, index);
            if (child is UIElement { Visibility: Visibility.Collapsed })
                continue;
            if (child is Control control && control.IsEnabled && control.IsTabStop)
                return control;
            if (FindAnyOverlayFocusTarget(child) is { } found)
                return found;
        }
        return null;
    }

    /// <summary>浮层内未消费的上下方向键平滑交还主页焦点（下回启动区首项，上回标题栏按钮）。</summary>
    private void PluginOverlayHost_KeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Handled || PreferencesPane.IsOpen || RepositoryPicker.IsOpen || ParamsFlyout.IsOpen || args.KeyStatus.IsMenuKeyDown)
            return;

        if (args.Key == VirtualKey.Down && FirstDockButton is { Visibility: Visibility.Visible, IsEnabled: true } picker)
        {
            args.Handled = true;
            if (picker.Focus(FocusState.Keyboard))
                PlayThemeSound("select");
            return;
        }

        if (args.Key == VirtualKey.Up)
        {
            Control? topTarget = _titleUpdates.Buttons.FirstOrDefault(b => b.Visibility == Visibility.Visible && b.IsEnabled)
                ?? (ConsoleButton is { Visibility: Visibility.Visible, IsEnabled: true } ? ConsoleButton : null);
            if (topTarget is not null)
            {
                args.Handled = true;
                if (topTarget.Focus(FocusState.Keyboard))
                    PlayThemeSound("select");
            }
        }
    }
}
