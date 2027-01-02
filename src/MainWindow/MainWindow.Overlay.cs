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
    internal sealed class OverlayMount
    {
        internal LoadedPlugin Plugin = null!;
        internal FrameworkElement Element = null!;
        internal PluginOverlayContext Context = null!;
        internal bool WantsHitTest;
        internal bool HiddenByPlugin;
#if MODULE_FAULT_TESTS
        internal bool ProbeGeometry;
#endif

        /// <summary>上次落进元素上的可见性，避免每次事件都重写一遍属性。</summary>
        internal bool AppliedVisible = true;
    }

    /// <summary>
    /// 挂好窗口状态与浮层容器的监听。必须在插件宿主 <c>Start()</c> 之前调用：
    /// 插件在 <c>Initialize</c> 里就能读到窗口状态。
    /// </summary>
    private void InitializePluginOverlays()
    {
        _modules.Widgets.OnClose("overlays.detach", () =>
        {
            foreach (var mount in _overlayMounts.ToArray())
                _modules.Widgets.Cleanup("overlay.detach", () => UnmountOverlay(mount));
            _overlayMounts.Clear();
        });
        // 插件的 ShowNotice 走启动器自己的通知窗，和账号、更新用的是同一处。
        _hostWindowState.NoticeHandler = (title, detail) => ShowLauncherNotice("plugins.general", title, detail);

        var lifetime = _modules.Widgets;
        lifetime.OnClose("overlay.notice", () => _hostWindowState.NoticeHandler = null);
        foreach (FrameworkElement panel in new FrameworkElement[] { PreferencesPane, ConsolePane, ParamsFlyout, AiChatDrawer, RepositoryPickerPanel, SavePickerPanel, ServerPickerPanel })
        {
            long subscription = panel.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, OnOverlayPanelVisibilityChanged);
            lifetime.OnClose("overlay.panel", () => panel.UnregisterPropertyChangedCallback(UIElement.VisibilityProperty, subscription));
        }

        void HostResized(object sender, SizeChangedEventArgs args)
        {
            if (!OnLaunchPage && _overlayMounts.Any(mount => mount.Plugin.IsDanmakuWidget))
                UpdateLayoutWidth(ScaledContent.Width);
            SyncOverlayGeometry();
        }
        HomeDanmakuHost.SizeChanged += HostResized;
        lifetime.OnClose("danmaku.resize", () => HomeDanmakuHost.SizeChanged -= HostResized);
        HomeDanmakuHost.KeyDown += PluginOverlayHost_KeyDown;
        lifetime.OnClose("danmaku.key", () => HomeDanmakuHost.KeyDown -= PluginOverlayHost_KeyDown);
        PluginOverlayHost.SizeChanged += HostResized;
        lifetime.OnClose("overlay.resize", () => PluginOverlayHost.SizeChanged -= HostResized);
        XamlRoot? observed = null;
        void RootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => QueueSyncOverlayGeometry();
        void DetachRoot()
        {
            if (observed != null) observed.Changed -= RootChanged;
            observed = null;
        }
        _modules.Widgets.OnClose("overlay.scale", DetachRoot);
        void UnloadedRoot(object sender, RoutedEventArgs args) => DetachRoot();
        void LoadedRoot(object sender, RoutedEventArgs args)
        {
            if (_closed || _modules.Widgets.Token.IsCancellationRequested) return;
            DetachRoot();
            observed = PluginOverlayHost.XamlRoot;
            if (observed != null) observed.Changed += RootChanged;
            SyncOverlayGeometry();
        }
        PluginOverlayHost.Unloaded += UnloadedRoot;
        lifetime.OnClose("overlay.unloaded", () => PluginOverlayHost.Unloaded -= UnloadedRoot);
        PluginOverlayHost.Loaded += LoadedRoot;
        lifetime.OnClose("overlay.loaded", () => PluginOverlayHost.Loaded -= LoadedRoot);
        void Resize(object sender, SizeChangedEventArgs args) => QueueSyncOverlayGeometry();
        void Moved(object sender, RoutedEventArgs args) => QueueSyncOverlayGeometry();
        foreach (FrameworkElement target in new FrameworkElement[] { RepositoryPicker, BottomDock, GreetingPanel,
                     HomeProfile, LaunchActionHost, RepositoryStatusRow, ControlPanel, ScaledContent })
        {
            target.SizeChanged += Resize;
            lifetime.OnClose("overlay.anchor.size", () => target.SizeChanged -= Resize);
        }
        foreach (FrameworkElement target in new FrameworkElement[] { HomeProfile, LaunchActionHost, RepositoryStatusRow })
        {
            // XML can move a slot to a new group without changing its size.
            target.Loaded += Moved;
            lifetime.OnClose("overlay.anchor.loaded", () => target.Loaded -= Moved);
        }
        PluginOverlayHost.KeyDown += PluginOverlayHost_KeyDown;
        lifetime.OnClose("overlay.key", () => PluginOverlayHost.KeyDown -= PluginOverlayHost_KeyDown);

        // 前台判定沿用宿主已有的一条：Activated 的 Deactivated 才是「不在前台」，
        // 窗口还没显示出来的那种 Activated 也会带 NonClientActivated，这里只关心前台/后台。
        void ActivationChanged(object sender, WindowActivatedEventArgs args) =>
            _hostWindowState.SetActive(args.WindowActivationState != WindowActivationState.Deactivated);
        Activated += ActivationChanged;
        lifetime.OnClose("overlay.active", () => Activated -= ActivationChanged);

        ApplyOverlayVisibility();
    }

    private void OnOverlayPanelVisibilityChanged(DependencyObject sender, DependencyProperty property)
    {
        if (sender is FrameworkElement panel)
            Engine.LauncherCrashContext.Record(panel.Visibility == Visibility.Visible
                ? Engine.LauncherCrashContext.Action.Open : Engine.LauncherCrashContext.Action.Close, panel.GetType().Name);
        // 标题栏和协议跳转可以直接打开另一块面板，不能在它下面保留过期的选档请求。
        if (SavePickerPanel.IsOpen && sender is FrameworkElement { Visibility: Visibility.Visible } other &&
            !ReferenceEquals(other, SavePickerPanel)) SavePickerPanel.Dismiss();
        if (ServerPickerPanel.IsOpen && sender is FrameworkElement { Visibility: Visibility.Visible } next &&
            !ReferenceEquals(next, ServerPickerPanel)) ServerPickerPanel.Dismiss();
        bool open = PreferencesPane.Visibility == Visibility.Visible
            || ConsolePane.Visibility == Visibility.Visible
            || ParamsFlyout.Visibility == Visibility.Visible
            || AiChatDrawer.Visibility == Visibility.Visible
            || ServerPickerPanel.IsOpen || SavePickerPanel.IsOpen || RepositoryPickerPanel.Visibility == Visibility.Visible;
        if (open == _overlayPanelsOpen)
            return;
        _overlayPanelsOpen = open;
        ApplyOverlayVisibility();
        UpdateFocusTargets();
    }

    /// <summary>
    /// 按当前插件集合挂载 / 卸载浮层。插件的启用、停用、安装、移除都走这里，
    /// 所以「关掉插件 → 元素回收」不是靠插件自觉，而是宿主真的把元素摘下来。
    /// </summary>
    private void ApplyPluginOverlays()
    {
        if (_closed || _modules.Widgets.Token.IsCancellationRequested || _pluginHost is null || PluginOverlayHost is null)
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

        PluginOverlayHost.Visibility = _overlayMounts.Any(m => !m.Plugin.IsDanmakuWidget) ? Visibility.Visible : Visibility.Collapsed;
        HomeDanmakuHost.Visibility = DanmakuButtonHost.Content is Button ? Visibility.Visible : Visibility.Collapsed;
        UpdateLayoutWidth(ScaledContent.Width);
        SyncOverlayGeometry();
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, SyncOverlayGeometry);
        ApplyOverlayVisibility();
    }

    // The overlay holds live brushes. Never mutate shared window resources
    // when account preferences or the local danmaku override change.
    private readonly SolidColorBrush _danmakuAccent = new();
    private readonly SolidColorBrush _danmakuLabel = new();

    // Only the bundled overlay can opt into this local resource. Older versions
    // have no entry. No visual tree search, global resource or PluginApi contract.
    private void SyncDanmakuWidgetStyle(OverlayMount mount)
    {
        if (!mount.Plugin.IsBuiltIn || !mount.Plugin.IsDanmakuWidget) return;
        try
        {
            var style = new PluginWorker.WidgetStyle(ActiveSkinPack?.Skin?.Appearance is not null,
                _skinPolicy.Radius, EffectiveWidgetStyle, new());
            style.Apply(mount.Element);
        }
        catch (Exception error)
        {
            // A missing or unloading style bridge must never prevent mounting the widget.
            LauncherLog.Write("plugins", $"弹幕样式同步已跳过（{error.GetType().Name}）");
        }
    }

    private void RefreshDanmakuBrushes()
    {
        if (!_highContrast && LauncherPalette.TryParseColor(_account?.DanmakuStyle?.DisplayAccent, out var accent))
        {
            _danmakuAccent.Color = accent;
            _danmakuLabel.Color = LauncherPalette.Contrast(accent, Microsoft.UI.Colors.White) >= 4.5
                ? Microsoft.UI.Colors.White : Microsoft.UI.Colors.Black;
        }
        else
        {
            _danmakuAccent.Color = _palette.Accent;
            _danmakuLabel.Color = _palette.AccentText;
        }
        foreach (var mount in _overlayMounts)
            SyncDanmakuWidgetStyle(mount);
    }

    private OverlayMount? MountOverlay(LoadedPlugin plugin)
    {
        if (plugin.OverlayProvider is null || _pluginHost is null)
            return null;

        var mount = new OverlayMount { Plugin = plugin };
        try
        {
            var services = new LauncherPluginServices(() => _text.Language, PluginGreeting, _settingsSession.Read, _repositories.Local, _jobs);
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
                _dataDirectory(),
                new PluginWindowService(this, _hostWindowState, plugin.Notifications))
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
                context.ConfigureWidgetLayout(static (_, _) => { }, static () => { }, ComputeDanmakuBounds);
            }

            // Guard 让插件回调失败计入该插件的失败次数（否则 Failures 永远是 0，
            // 类注释里"反复失败的插件会被记下来"就只是句空话）。
            var element = _pluginHost.Guard(plugin, () => plugin.OverlayProvider!.CreateOverlay(context));
            if (element is null)
            {
                context.Detach();
                if (plugin.IsDanmakuWidget) _pluginHost.DanmakuMountFailed(plugin);
                return null;
            }

            mount.Element = element;
            SyncDanmakuWidgetStyle(mount);
            if (plugin.OverlayProvider is LauncherV.Danmaku.DanmakuComponent component)
            {
                DanmakuButtonHost.Content = component.ToggleButton ?? throw new InvalidOperationException("Missing danmaku button");
                HomeDanmakuHost.Children.Add(element);
                LauncherLog.Write("widgets", "已挂载内置弹幕");
                return mount;
            }
            PluginOverlayHost.Children.Add(element);
            LauncherLog.Write("plugins", $"已挂载插件浮层：{plugin.Manifest.Id}");
            return mount;
        }
        catch (Exception error)
        {
            mount.Context?.Detach();
            if (plugin.IsDanmakuWidget) _pluginHost.DanmakuMountFailed(plugin);
            // 浮层建不起来只是少一层画面，不能把主页带走。
            LauncherLog.Write("plugins", $"{plugin.Manifest.Id} 浮层构建失败：{error}");
            try
            {
                if (mount.Element is not null)
                    RemoveOverlayElement(mount);
            }
            catch (Exception detachError) when (detachError is InvalidOperationException or ArgumentException)
            {
                // Already gone; nothing to undo.
            }
            return null;
        }
    }

    private void RemoveOverlayElement(OverlayMount mount)
    {
        if (mount.Plugin.IsDanmakuWidget)
        {
            DanmakuButtonHost.Content = null;
            HomeDanmakuHost.Children.Remove(mount.Element);
        }
        else PluginOverlayHost.Children.Remove(mount.Element);
    }

    private void UnmountOverlay(OverlayMount mount)
    {
        mount.Context.Detach();
        try
        {
            RemoveOverlayElement(mount);
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException)
        {
            // Already detached.
        }

        // The plugin host owns shutdown. Removing a visual does not end the plugin session.
    }

#if MODULE_FAULT_TESTS
    private Task ProbeOverlayAsync() => new OverlayReplay(
        _modules.Widgets.Token, _pluginHost!, _themePackStore!, () => _installedThemePacks.Any(p => p.Id == "worker-theme"), _overlayMounts,
        old =>
        {
            _overlayMounts.Remove(old);
            UnmountOverlay(old);
            ApplyPluginOverlays();
        },
        () => _pluginHost!.SetEnabled("probe.overlay", true),
        () => PluginSurfaceHost.Content, () => _pluginSurfaceElement!, () => _widgetsSurface,
        ControlPanel, GreetingProfileRow, () => RefreshPluginSurfaceWidgets()).RunAsync();
#endif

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
            surface.FitDefaultWidgets(RepositoryIdentity, ControlPanel, HomeProfile);
        if (PluginOverlayHost is null || _overlayMounts.Count == 0)
            return;

        foreach (var mount in _overlayMounts)
        {
            bool native = mount.Plugin.IsDanmakuWidget;
            var host = native ? HomeDanmakuHost : PluginOverlayHost;
            double width = host.ActualWidth, height = host.ActualHeight;
            if (width <= 0 || height <= 0) continue;
            double scale = host.XamlRoot?.RasterizationScale ?? 1;
            Rect anchorRect = ComputeOverlayAnchorRect(native, out var accountSlot);
            mount.Element.Width = width;
            mount.Element.Height = height;
#if MODULE_FAULT_TESTS
            if (mount.ProbeGeometry) continue;
#endif
            mount.Context.UpdateGeometry(width, height, scale, anchorRect,
                mount.Plugin.IsDanmakuWidget ? accountSlot : default);
        }
    }

    // The built-in dock uses the account's layout units. External overlays use viewport DIPs.
    private Rect OverlayLayoutBounds(FrameworkElement element, bool native = true)
    {
        if (!element.IsLoaded || element.Visibility != Visibility.Visible ||
            element.ActualWidth <= 0 || element.ActualHeight <= 0 || element.XamlRoot != ScaledViewport.XamlRoot)
            return default;
        try
        {
            Rect local = new(0, 0, element.ActualWidth, element.ActualHeight);
            FrameworkElement source = element;
            if (_homeMotion != null && BottomDock.RenderTransform is TranslateTransform slide &&
                (element.Parent == BottomDock || element.Parent == ControlPanel))
            {
                // The overlay already performs the same entrance as the native dock.
                // XML groups outside the dock have no such translation to subtract.
                local = element.TransformToVisual(BottomDock).TransformBounds(local);
                local.X -= slide.X;
                local.Y -= slide.Y;
                source = BottomDock;
            }
            var bounds = source.TransformToVisual(native ? ScaledContent : ScaledViewport).TransformBounds(local);
            return double.IsFinite(bounds.Left) && double.IsFinite(bounds.Top) &&
                double.IsFinite(bounds.Right) && double.IsFinite(bounds.Bottom) ? bounds : default;
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException or System.Runtime.InteropServices.COMException)
        {
            // A skin can detach a group between two layout passes. Loaded will queue another sync.
            return default;
        }
    }

    private Rect ComputeDanmakuBounds(Rect anchor, double x)
    {
        if (anchor.Width <= 0 || anchor.Height <= 0) return default;
        var area = OverlayLayoutBounds(HomeWidgets);
        if (area.Width <= 0) return default;
        double scale = area.Width / HomeWidgets.ActualWidth;
        double left = area.Left + (PluginSurfaceHost.Margin.Left + 24) * scale, right = anchor.Right;
        double top = area.Top + (_shortHomeStack ? 3 : 16) * scale, bottom = anchor.Top - 8;
        // Reserve the entire editor column even while collapsed. Clicking the bubble
        // must not move its anchor or expand over a visible leaderboard.
        double bubbleLeft = left + x * Math.Max(0, right - left - 50);
        double width = Math.Min(Math.Max(200, anchor.Width), Math.Max(0, right - left));
        double editorLeft = Math.Clamp(x < .5 ? bubbleLeft : bubbleLeft + 50 - width, left, Math.Max(left, right - width));
        var greeting = OverlayLayoutBounds(GreetingPanel);
        if (editorLeft < greeting.Right && editorLeft + width > greeting.Left)
            bottom = Math.Min(bottom, greeting.Top - 8);
        if (_widgetsSurface is not null && ReferenceEquals(PluginSurfaceHost.Content, _widgetsSurface))
        {
            foreach (var card in _widgetsSurface.Cards)
            {
                if (card.Opacity == 0) continue;
                var bounds = OverlayLayoutBounds(card);
                if (bounds.Height <= 0 || bounds.Right <= editorLeft || bounds.Left >= editorLeft + width) continue;
                if (bounds.Top < bottom && bounds.Bottom + 8 <= bottom - 50)
                    top = Math.Max(top, bounds.Bottom + 8);
            }
        }
        return new Rect(left, top, Math.Max(0, right - left), Math.Max(0, bottom - top));
    }

    private Rect ComputeOverlayAnchorRect(bool native, out Rect accountSlot)
    {
        accountSlot = default;
        Rect Bounds(FrameworkElement element) => OverlayLayoutBounds(element, native);
        var stage = Bounds(Stage);
        var controls = Bounds(ControlPanel);
        if (stage.Width <= 0 || controls.Height <= 0) return default;

        var profile = Bounds(HomeProfile);
        double scale = stage.Width / Stage.ActualWidth;
        double width = Math.Min(384 * scale, Math.Max(0, stage.Width - (BottomDock.Margin.Left + BottomDock.Margin.Right) * scale));
        double right = Math.Max(stage.Right - BottomDock.Margin.Right * scale, profile.Right);
        right = Math.Min(right, (native ? HomeDanmakuHost : PluginOverlayHost).ActualWidth - 8);
        double top = profile.Height > 0 ? profile.Top : controls.Bottom;

        if (!OnLaunchPage && profile.Width > 0)
        {
            double inset = (DanmakuButtonHost.ActualWidth + HomeProfile.BorderThickness.Left) * profile.Width / HomeProfile.ActualWidth;
            double separator = Math.Min(right - 1, profile.Left + inset);
            double center = profile.Top + profile.Height / 2;
            double start = Math.Min(controls.Right + 2 * scale, profile.Left);
            // In CenteredHome the account occupies its own lower row. When the single-line
            // composer (42 DIP + 8 DIP gap) already fits below ControlPanel.Bottom, let it
            // open directly above the bottom-right toggle instead of jumping over HomeMenu.
            double naturalBottom = center - 30;
            double ceiling = naturalBottom - 52 >= controls.Bottom
                ? naturalBottom
                : Math.Min(controls.Top, profile.Top);
            // When the profile sits left of the entire launch column, the
            // message stack shares its x origin. Reserve any leaderboard above
            // that stack in the slot so moving the widget also updates the feed.
            if (profile.Right <= right - width && profile.Left < controls.Left)
            {
                ceiling = 8;
                if (_widgetsSurface is not null && ReferenceEquals(PluginSurfaceHost.Content, _widgetsSurface))
                {
                    foreach (var card in _widgetsSurface.Cards)
                    {
                        if (card.Opacity == 0) continue;
                        var bounds = Bounds(card);
                        if (bounds.Height > 0 && bounds.Left < profile.Left + 322 && bounds.Right > profile.Left &&
                            bounds.Top < profile.Top)
                            ceiling = Math.Max(ceiling, Math.Min(profile.Top, bounds.Bottom + 8));
                    }
                }
            }
            if (separator > start && center > ceiling)
                accountSlot = new Rect(start, ceiling, separator - start, center - ceiling);

            // AccountFeed caps right-aligned cards at 312 native DIPs. A third profile row
            // no longer keeps them above the launch/repository rows. XML can move each row
            // independently, so test the real hosts, not the animated picker or button.
            double feedLeft = right - 312 - 8;
            if (_compactLayout || (CenteredHome && controls.Right > feedLeft))
                top = Math.Min(top, controls.Top);
            ReserveRow(Bounds(RepositoryIdentity));
            ReserveRow(Bounds(LaunchActionHost));
            ReserveRow(Bounds(RepositoryStatusRow));

            void ReserveRow(Rect row)
            {
                if (row.Height > 0 && row.Right > feedLeft && row.Left < right)
                    top = Math.Min(top, row.Top);
            }
        }
        return new Rect(right - width, top, width, Math.Max(0, stage.Bottom - top));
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
        bool wordmarkEntrance = _wordmarkSkip is not null && _revealingHome;
        bool hiddenByHost = _basePage != ShellPage.Home || (_startupHomePending && !wordmarkEntrance) || _themePlaybackHidesCaption ||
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
            mount.Element.IsHitTestVisible = visible && !wordmarkEntrance && mount.WantsHitTest;
            if (mount.Plugin.IsDanmakuWidget)
            {
                DanmakuButtonHost.Opacity = visible ? 1 : 0;
                DanmakuButtonHost.IsHitTestVisible = mount.Element.IsHitTestVisible;
                DanmakuButtonHost.IsEnabled = mount.Element.IsHitTestVisible;
            }
        }

        PluginOverlayHost.IsHitTestVisible = true;
    }

    /// <summary>从主页键盘焦点向上进入可见浮层的首个可操作控件（如弹幕输入框或「弹」按钮）。</summary>
    private bool TryFocusOverlayDock()
    {
        Control? preferred = null;
        if (DanmakuButtonHost is { Visibility: Visibility.Visible, IsHitTestVisible: true, Content: Button bubble })
            preferred = FindOverlayFocusTarget(HomeDanmakuHost, "DanmakuSendInput") ?? bubble;
        if (PluginOverlayHost is { Visibility: Visibility.Visible, IsHitTestVisible: true })
            preferred ??= FindAnyOverlayFocusTarget(PluginOverlayHost);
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
            Control? topTarget = MoreButton is { Visibility: Visibility.Visible, IsEnabled: true } ? MoreButton : null;
            if (topTarget is not null)
            {
                args.Handled = true;
                if (topTarget.Focus(FocusState.Keyboard))
                    PlayThemeSound("select");
            }
        }
    }
}
