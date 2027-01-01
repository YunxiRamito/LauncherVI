using LauncherVI.Engine;
using LauncherVI.Plugins;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;

namespace LauncherVI;

/// <summary>
/// Host side of the home surface.
///
/// The launcher no longer implements a canvas: it discovers plugins, hands the first
/// surface provider a context, and places whatever element comes back. Everything about
/// widgets — layout, editing, persistence — belongs to the plugin.
/// </summary>
public sealed partial class MainWindow
{
    private readonly SystemMonitor _systemMonitor = new();
    private LauncherPluginHost? _pluginHost;
    private LauncherPluginServices? _pluginServices;
    private FrameworkElement? _pluginSurfaceElement;
    private ISurfaceProvider? _mountedSurfaceProvider;
    private SurfaceShellBinding? _surfaceShell;
    private PortWatchClient? _portWatchClient;
    private LauncherWidgetsSurface? _widgetsSurface;
    private ModChangeQueue? _modChanges;
    private bool _homeCanvasInitialized;

    // Stage geometry handed to the surface so it can lay itself out.
    private const double CanvasStageWidth = 1280;
    private const double CanvasStageHeight = 720;

    private int _pluginRepaintQueued;

    /// <summary>
    /// Repaints once for any number of plugin brush changes, always on a later dispatcher turn.
    /// </summary>
    private void QueuePluginRepaint(LauncherPluginHost host)
    {
        if (_closed || Interlocked.Exchange(ref _pluginRepaintQueued, 1) != 0)
            return;
        if (!DispatcherQueue.TryEnqueue(() =>
            {
                Volatile.Write(ref _pluginRepaintQueued, 0);
                if (!_closed && _pluginHost == host)
                    _modules.Theme.TryRun("plugin.repaint", () => ApplyAppearance());
            }))
        {
            Volatile.Write(ref _pluginRepaintQueued, 0);
        }
    }

    /// <summary>The plugin host, exposed so the settings 插件 page can manage it.</summary>
    internal LauncherPluginHost? PluginHostForSettings => _pluginHost;

    private void InitializeHomeCanvas()
    {
        _modules.Plugin.Start("home.plugins", StartHomePlugins);
        _modules.Widgets.Start("home.widgets", StartHomeWidgets);
        _modules.Mod.Start("home.mod", StartHomeModBridge);
        _ = _modules.Workshop.RunAsync("registry.watch", () =>
            WorkshopRegistryWatch.StartAsync(_modules.Workshop, _dataDirectory(), QueueModBridgeChanged));

        _modules.Widgets.OnClose("surface.detach", DetachSurface);
        _modules.Widgets.Start("home.overlays", InitializePluginOverlays);
        if (_pluginHost != null)
        {
            _modules.Plugin.TryRun("home.surface", ApplyPluginSurface);
            _modules.Plugin.TryRun("home.overlays.apply", ApplyPluginOverlays);
            _modules.Plugin.TryRun("home.rescan", BindHomePlugins);
        }
        _modules.Widgets.TryRun("home.shell", ApplySurfaceShell);
        _modules.Core.Start("InitializeHomeCanvas", FinishHomeCanvas);
    }

    private void FinishHomeCanvas()
    {
        _homeCanvasInitialized = true;
        TransitionHomeWidgets(!_startupHomePending && !_themePlaybackHidesCaption);
        SyncDashboardCardsWithSurface();
    }

    private void StartHomePlugins()
    {
        var services = new LauncherPluginServices(() => _text.Language, PluginGreeting, _settingsSession.Read, _repositories.Local, _jobs);
        services.AttachLoadSampler(SampleMachineLoad);
        // Plugins get the window's own view of the theme, window state and machine load.
        services.Bridge = this;

        // 插件网络走连接设置里的代理，窗口状态走同一套最小化判定：两者都是「能力」，
        // 在 Start() 之前就要挂上，否则插件在 Initialize 里读到的是空壳。
        var host = new LauncherPluginHost(services)
        {
            DanmakuNotifications = _infoWindowClient,
            NotificationCatalog = new(_infoWindowClient.Enqueue),
            Http = new PluginHttpAccess(),
            Window = _hostWindowState,
        };
        var dispatcher = DispatcherQueue;
        var stop = host.StartBound(() => _account, HandlePluginAuthRejectedAsync,
            () => QueuePluginRepaint(host),
            (_, _) => dispatcher.TryEnqueue(() =>
            {
                if (!_closed && _pluginHost == host)
                    _modules.Account.TryRun("plugin.preferences", () => RefreshAccountPreferences(force: true));
            }),
            (_, id) => dispatcher.TryEnqueue(() =>
            {
                if (!_closed && _pluginHost == host) RefreshHomePlugin(host, id);
            }));
        _modules.Plugin.OnClose("plugins.shutdown", stop);
        if (_closed || _modules.Stopping) return;
        _pluginServices = services;
        _pluginHost = host;
        _modules.Plugin.TryRun("host.settings", () => PreferencesPane.AttachPluginHost(host));
        if (_account != null) _modules.Account.TryRun("host.badges", () => RefreshNicknameRankBadges());
    }

    private void RefreshHomePlugin(LauncherPluginHost host, string id)
    {
        _modules.Widgets.TryRun("plugin.overlay", () =>
        {
            var provider = host.OverlayPlugins().FirstOrDefault(p => p.Manifest.Id == id);
            var mounted = _overlayMounts.FirstOrDefault(m => m.Plugin.Manifest.Id == id);
            if (!ReferenceEquals(provider, mounted?.Plugin)) ApplyPluginOverlays();
        });
        if (id == PluginStartupPolicy.DanmakuId)
        {
            if (host.DanmakuWidget is { Enabled: false, UserDisabled: false })
                _modules.Widgets.TryRun("plugin.danmaku.status", PreferencesPane.SyncDanmakuWidget);
            _modules.Account.TryRun("plugin.badges", () => RefreshNicknameRankBadges());
            _modules.Widgets.TryRun("plugin.rankStyles", () => PreferencesPane.RefreshRankStyles());
            return;
        }
        _modules.Plugin.TryRun("plugin.surface", () =>
        {
            var surface = host.SurfacePlugins().FirstOrDefault();
            if (!ReferenceEquals(_mountedSurfaceProvider, surface?.SurfaceProvider)) ApplyPluginSurface();
            else if (surface?.Manifest.Id != id || surface.Worker == null) RefreshPluginSurfaceWidgets();
        });
    }

    private void StartHomeWidgets()
    {
        _frameSettings = _widgetPreferences.Read();
        RefreshSelectedFps();
        _ = _modules.Widgets.RunAsync("CacheFrameGpu", CacheFrameGpuAsync);
        var widgetDispatcher = DispatcherQueue;
        _portWatchClient = new PortWatchClient(
            refreshInterval: _widgetPreferences.Interval,
            onUpdated: () => widgetDispatcher.TryEnqueue(() =>
            {
                if (_closed) return;
                _widgetsSurface?.RefreshPortWatch();
                RefreshVisiblePreview();
            }));
        _portWatchClient.SetPollingPaused(_settingsSession.Game.IsRunning && (_hiddenInTray || _themeSurfaceSuspended));
        if (!_listener.NotificationProbe)
            _ = _modules.Widgets.RunAsync("widgets.portwatch", () => _portWatchClient.StartAsync(_modules.Widgets.Token));
#if DEBUG
        else if (Environment.GetEnvironmentVariable("LAUNCHER_VI_PORTWATCH_PROBE") is { Length: > 0 } sample)
        {
            // UI automation runs offline and never modifies the regular PortWatch cache.
            PortWatchParser.ParseCommunity(sample, _portWatchClient.Current);
            _portWatchClient.Current.SiteStats = PortWatchParser.ParseSiteStats(sample);
            _portWatchClient.Current.LiveViewers = PortWatchParser.ParseLiveViewers(sample);
            _widgetsSurface?.RefreshPortWatch();
        }
#endif

        PreferencesPane.WidgetsSettingsChanged.Subscribe(_modules.Widgets, "widgets.SettingsChanged", args =>
        {
            _frameSettings = _widgetPreferences.Read();
            HideFramePreview();
            if (OnLaunchPage) RenderBuildChoices(force: true);
            else RefreshSelectedFps();
            _widgetsSurface?.ReloadSettings();
            SyncOverlayGeometry();
        });
        PreferencesPane.WidgetsResetRequested.Subscribe(_modules.Widgets, "widgets.ResetRequested", args =>
        {
            if (_widgetsSurface is not null)
                _widgetsSurface.ResetLayout();
            else if (_widgetPreferences.ResetLayout())
                SyncOverlayGeometry();
        });

        // A plugin can be enabled, disabled, installed or removed from settings; any of
        // those can change which surface is on screen.
#if MODULE_FAULT_TESTS
        LauncherLog.Write("modules", "home widgets ready");
#endif
    }

    private void StartHomeModBridge()
    {
        PreferencesPane.PluginsChanged.Subscribe(_modules.Mod, "plugins.mod-bridge", _ => QueueModBridgeChanged());
        PreferencesPane.RepositoryStateChanged.Subscribe(_modules.Mod, "settings.repository", _ => QueueModBridgeChanged());
        PreferencesPane.WorkshopTransferChanged.Subscribe(_modules.Mod, "workshop.inventory", activity =>
        {
            if (activity is null)
                QueueModBridgeChanged();
        });
        PreferencesPane.ClosedNotifications.Subscribe(_modules.Mod, "settings.bridge", _ => QueueModBridgeChanged());
        var dispatcher = DispatcherQueue;
        _modChanges = new(_modules.Mod, action => dispatcher.TryEnqueue(action.Invoke),
            () => _pluginHost?.NotifyModBridgeChanged());
    }

    private void BindHomePlugins()
    {
        PreferencesPane.PluginsChanged.Subscribe(_modules.Plugin, "plugins.home-surface", _ => ApplyPluginSurface());
        PreferencesPane.PluginsChanged.Subscribe(_modules.Widgets, "plugins.home-shell", _ => ApplySurfaceShell());
        PreferencesPane.PluginsChanged.Subscribe(_modules.Widgets, "plugins.overlays", _ => ApplyPluginOverlays());
        LogPluginSummary();
#if MODULE_FAULT_TESTS
        LauncherLog.Write("modules", $"plugin host ready count={_pluginHost!.Plugins.Count}");
#endif

        // Dropping a plugin folder next to the exe is enough: re-scan whenever the window
        // comes back to the foreground, then mount whatever is new.
        void Rescan(object sender, WindowActivatedEventArgs args)
        {
            if (args.WindowActivationState != WindowActivationState.Deactivated)
                DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
                {
                    if (!_closed) _modules.Plugin.TryRun("home.activate", () =>
                    {
                        if (!IsWindowMinimized()) RescanPlugins();
                    });
                });
        }
        Activated += Rescan;
        _modules.Plugin.OnClose("host.rescan", () => Activated -= Rescan);
    }

    /// <summary>
    /// Pick up plugin folders added while the launcher is running, and mount a surface if
    /// one just appeared. This is what makes "drop the folder in and it works" true.
    /// </summary>
    private void RescanPlugins()
    {
        if (_pluginHost is not { } host) return;
        PluginRescan.Run(_modules, () => host.ScanForNew().Count, ApplyPluginSurface, ApplyPluginOverlays, added =>
        {
            LauncherLog.Write("plugins", $"热加载 {added} 个插件");
            LogPluginSummary();
#if MODULE_FAULT_TESTS
            LauncherLog.Write("modules", $"plugin host ready count={host.Plugins.Count}");
#endif
        });
    }

    /// <summary>
    /// Build and place the surface from the first plugin that provides one.
    ///
    /// Only one surface is hosted: it owns the home stage, and a second full-stage element
    /// would have nowhere to go.
    /// </summary>
    private void ApplyPluginSurface()
    {
        if (_pluginHost is null || PluginSurfaceHost is null)
            return;

        var provider = _pluginHost.SurfacePlugins().FirstOrDefault();
        if (!ReferenceEquals(_mountedSurfaceProvider, provider?.SurfaceProvider))
            DetachSurface();
        if (provider?.SurfaceProvider is null)
        {
            MountDefaultSurface();
            return;
        }

        if (ReferenceEquals(_mountedSurfaceProvider, provider.SurfaceProvider) && _pluginSurfaceElement is not null &&
            !ReferenceEquals(_pluginSurfaceElement, _widgetsSurface) &&
            ReferenceEquals(PluginSurfaceHost.Content, _pluginSurfaceElement))
        {
            PluginSurfaceHost.Visibility = Visibility.Visible;
            provider.SurfaceProvider.RefreshWidgets();
            SyncDashboardCardsWithSurface();
            return;
        }

        try
        {
            var services = _pluginServices ??= new LauncherPluginServices(() => _text.Language, PluginGreeting, _settingsSession.Read, _repositories.Local, _jobs);
            services.AttachLoadSampler(SampleMachineLoad);
            services.Bridge = this;
            DetachSurface();
            var shell = _surfaceShell = new SurfaceShellBinding(ControlPanel, GreetingProfileRow, AiTitleButton);
            var context = new PluginSurfaceContext(
                key => (Brush)ResolvePaletteBrush(key),
                _text.Get,
                _text.Language,
                services.Snapshot(),
                _pluginHost.SettingsFor(provider.Manifest.Id),
                new PluginLogger(provider.Manifest.Id),
                _dataDirectory(),
                CanvasStageWidth,
                CanvasStageHeight,
                () => CollectWidgetContributions(builtIn: false),
                () => shell.Movables)
            {
                // The surface can lock the shell while it is being edited.
                ShellInteractive = shell.SetInteractive,
            };

            _mountedSurfaceProvider = provider.SurfaceProvider;
            _pluginSurfaceElement = _pluginHost.Guard(provider,
                () => provider.SurfaceProvider!.CreateSurface(context));
            if (_pluginSurfaceElement == null)
            {
                MountDefaultSurface();
                return;
            }
            MountHomeSurface(_pluginSurfaceElement);
            PluginSurfaceHost.Visibility = _pluginSurfaceElement is null
                ? Visibility.Collapsed
                : Visibility.Visible;
            LauncherLog.Write("plugins", $"已挂载插件界面：{provider.Manifest.Id}");

            // 插件自己不知道窗口是 Win10 还是 Win11 档位，宿主在这里补扫一次，
            // 否则切到直角档后插件界面还是圆角。
            SyncCornerRadii(_pluginSurfaceElement);
            SyncDashboardCardsWithSurface();
        }
        catch (Exception error)
        {
            // A surface that throws must not take the home screen with it.
            LauncherLog.Write("plugins", $"{provider.Manifest.Id} 界面构建失败：{error}");
            MountDefaultSurface();
        }
    }

    private void DetachSurface()
    {
        _surfaceShell?.Dispose();
        _surfaceShell = null;
        PluginWorker.DetachSurface(_mountedSurfaceProvider);
        _mountedSurfaceProvider = null;
    }

    private void MountDefaultSurface()
    {
        DetachSurface();
        if (_widgetsSurface is null)
        {
            _widgetsSurface = CreateBuiltInWidgetsSurface();
            ApplyWidgetSkin();
            _widgetsSurface.LayoutReset += SyncOverlayGeometry;
            _widgetsSurface.CardBoundsChanged += QueueSyncOverlayGeometry;
            _widgetsSurface.SkinWidgetPositionChanged += SkinWidgetPositionChanged;
        }
        _pluginSurfaceElement = _widgetsSurface;
        MountHomeSurface(_widgetsSurface);
        PluginSurfaceHost.Visibility = Visibility.Visible;
        _widgetsSurface.SetLanguage(_text.Language);
        _widgetsSurface.RefreshContent();
        SyncCornerRadii(_widgetsSurface);
        SyncDashboardCardsWithSurface();
    }

    private void MountHomeSurface(FrameworkElement? surface)
    {
        if (ReferenceEquals(PluginSurfaceHost.Content, surface)) return;
        PluginSurfaceHost.Content = surface;
        // Skin startup can precede the built-in canvas. Also rebind when a
        // plugin takes ownership of the stage, without moving that plugin.
        if (_mountedLayout is not { Page: "home" }) return;
        _mountedLayout = null;
        QueueSkinPresentation();
    }

    /// <summary>Palette lookup that works both before and after the shell is loaded.</summary>
    private object ResolvePaletteBrush(string key)
    {
        if (!_highContrast && _pluginHost?.BrushOverrideFor(key) is { } overridden)
            return new SolidColorBrush(overridden);
        if (Root.Resources.TryGetValue(key, out object? local) && local is Brush localBrush)
            return localBrush;
        if (Application.Current.Resources.TryGetValue(key, out object? app) && app is Brush appBrush)
            return appBrush;
        return new SolidColorBrush(Microsoft.UI.Colors.Gray);
    }

    /// <summary>
    /// Enable or disable the shell around the surface.
    ///
    /// A surface that is being edited disables the launch controls: a drag that started on
    /// the launch button would otherwise deploy the game. Plugins announce the mode through
    /// <see cref="ISurfaceContext"/> movables; the host only needs to know whether to lock
    /// its own controls.
    /// </summary>
    private void ApplySurfaceShell()
    {
        bool hasSurface = _pluginSurfaceElement is not null;
        BottomDock.Visibility = Visibility.Visible;
        _ = hasSurface;
    }

    private MachineLoad SampleMachineLoad()
    {
        var load = _systemMonitor.Sample();
        return new MachineLoad(load.Cpu, load.Gpu, load.Memory);
    }

    /// <summary>Widgets other plugins contribute, handed to the surface plugin.</summary>
    private IReadOnlyList<HostWidgetContribution> CollectWidgetContributions(bool builtIn)
    {
        var result = new List<HostWidgetContribution>();
        if (_pluginHost is null)
            return result;

        foreach (var (plugin, descriptor) in _pluginHost.AllWidgets())
        {
            if (!builtIn && descriptor.BuiltInSurfaceOnly)
                continue;
            var execute = _pluginHost.BindWidgetCommand(plugin, false);
            string localizedTitle = PluginSettingText.Pick(descriptor.Titles, descriptor.Title, _text.Language);
            result.Add(new HostWidgetContribution
            {
                PluginId = plugin.Manifest.Id,
                PluginDirectory = plugin.Folder,
                WidgetId = descriptor.Id,
                Title = localizedTitle.Length > 0 ? localizedTitle : descriptor.Id,
                Glyph = descriptor.Glyph,
                PreferredWidth = descriptor.PreferredWidth,
                PreferredHeight = descriptor.PreferredHeight,
                HideHeader = descriptor.HideHeader,
                Body = descriptor.Body,
                Render = descriptor.Render,
                CreateView = builtIn && descriptor.HideHeader ? descriptor.CreateView : null,
                ExecuteCommand = cmd => execute(cmd, null),
                ExecuteCommandWithArgument = _pluginHost.BindWidgetCommand(plugin, true),
            });
        }
        return result;
    }

    private LauncherWidgetsSurface CreateBuiltInWidgetsSurface()
    {
        var services = _pluginServices ??= new LauncherPluginServices(() => _text.Language, PluginGreeting, _settingsSession.Read, _repositories.Local, _jobs);
        services.AttachLoadSampler(SampleMachineLoad);
        services.Bridge = this;

        return new LauncherWidgetsSurface(
            getSnapshot: () => _portWatchClient?.Current ?? new PortWatchSnapshot(),
            initialLanguage: _text.Language,
            brush: key => (Brush)ResolvePaletteBrush(key),
            getPluginWidgets: () => CollectWidgetContributions(builtIn: true),
            getPluginSettings: pluginId => _pluginHost!.SettingsFor(pluginId),
            getLauncherInfo: () => services.Snapshot(),
            getLauncherText: _text.Get,
            motionEnabled: () => !_reduceMotion && _appearance.MotionEffects == AppearanceMotionEffects.Full,
            playSound: id => PlayThemeSound(id),
            prepareFlyout: PreparePluginFlyout,
            isDark: () => _palette.IsDark,
            isHighContrast: () => _highContrast,
            isSeamless: () => _horizonEnabled,
            createHttpClient: PluginHttpAccess.CreateImageClient,
            activePack: () => ActiveSkinPack?.Id ?? "",
            readFont: (id, file, ct) => WidgetThemeFont.ReadAsync(
                _installedThemePacks.FirstOrDefault(p => p.Id == id), file, ct));
    }

    private void ApplyWidgetSkin()
    {
        if (_widgetsSurface is null) return;
        FontFamily? font = null;
        if (ActiveSkinPack is { Skin: { } skin } pack)
        {
            string scheme = _palette.IsDark ? "dark" : "light";
            var rule = skin.ParsedStyles.Where(r => r.Target == "home.widgets" && r.State == "normal" &&
                r.FontFamily is not null && (r.Mode == "any" || r.Mode == scheme))
                .OrderBy(r => r.Mode == scheme).LastOrDefault();
            if (rule is not null)
            {
                try { font = SkinLayoutStyles.ResolveFont(pack, rule); }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    LauncherLog.Write("theme", $"Using the default widget font ({error.GetType().Name}).");
                }
            }
        }
        _widgetsSurface.SetSkinStyle(EffectiveWidgetStyle,
            (ControlTemplate)Root.Resources["SkinBevelButtonTemplate"],
            (ControlTemplate)Root.Resources["SkinSurfaceButtonTemplate"], _skinPolicy.Radius, font);
    }

    private void PreparePluginFlyout(FlyoutBase flyout)
    {
        if (_closed)
            return;

        var theme = LauncherDialogTheme.FromPalette(_shellPalette,
            EffectiveWindowStyle == AppearanceWindowStyle.Windows11);
        switch (flyout)
        {
            case Flyout contentFlyout:
                LauncherDialog.ApplyFlyoutPalette(contentFlyout, theme);
                if (contentFlyout.Content is DependencyObject contentRoot)
                    SyncCornerRadii(contentRoot);
                break;
            case MenuFlyout menuFlyout:
                LauncherDialog.ApplyFlyoutPalette(menuFlyout, theme);
                break;
        }
        SyncOpenPopupCornerRadii(theme.Rounded);
    }

    private void QueueModBridgeChanged() => _modChanges?.Signal();

    private void DisposeHomeCanvas()
    {
        Interlocked.Exchange(ref _portWatchClient, null);
    }

    private void RefreshPluginSurfaceWidgets()
    {
        var provider = _pluginHost?.SurfacePlugins().FirstOrDefault();
        try
        {
            if (provider?.SurfaceProvider is not null)
                provider.SurfaceProvider.RefreshWidgets();
            else
                _widgetsSurface?.RefreshContent();
        }
        catch (Exception error)
        {
            LauncherLog.Write("plugins", $"刷新画布小组件失败：{error.Message}");
        }
    }

    private void LogPluginSummary()
    {
        if (_pluginHost is null)
            return;
        int enabled = _pluginHost.Plugins.Count(plugin => plugin.Enabled);
        int surfaces = _pluginHost.SurfacePlugins().Count();
        int overlays = _pluginHost.OverlayPlugins().Count();
        LauncherLog.Write("plugins", $"插件就绪：{enabled} 个已启用，{surfaces} 个提供界面，{overlays} 个提供浮层");
        foreach (var plugin in _pluginHost.Plugins.Where(plugin => !plugin.Enabled && plugin.Error.Length > 0))
            LauncherLog.Write("plugins", $"{plugin.Manifest.Id} 未启用：{plugin.Error}");
    }
}
