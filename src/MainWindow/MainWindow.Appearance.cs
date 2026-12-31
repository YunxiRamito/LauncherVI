using System.Linq;
using System.Runtime.InteropServices;
using LauncherVI.Engine;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI.ViewManagement;
using WinRT;
using Color = Windows.UI.Color;
using SystemPower = Windows.System.Power.PowerManager;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private const uint GetHighContrast = 0x42;
    private const int HighContrastOn = 1;
    private const uint SystemColorChangedMessage = 0x0015;
    private const uint SettingChangedMessage = 0x001A;
    private const uint ThemeChangedMessage = 0x031A;
    private readonly UISettings _systemColors = new();
    private DispatcherQueue? _appearanceDispatcher;
    private nint _appearanceHwnd;
    private WindowSubclassProc? _appearanceSubclass;
    private int _systemUpdateQueued;
    private readonly LauncherAppearanceSession _appearanceSession = new();
    private LauncherAppearanceSettings _appearance = LauncherAppearanceSettings.Defaults;
    private LauncherPalette _palette;
    private AppearanceWindowStyle? _appliedWindowStyle;
    private double? _appliedSkinRadius;
    private LauncherSkinPolicy _skinPolicy;
    private AppearanceWindowStyle EffectiveWindowStyle => _skinPolicy.WindowStyle;
    private ISystemBackdropControllerWithTargets? _backdropController;
    private SystemBackdropConfiguration? _backdropConfiguration;
    private bool _energySaver;
    private bool _powerEventsAttached;
    private bool SolidBackground => _highContrast || _energySaver || _appearance.MotionEffects == AppearanceMotionEffects.Speed;
    private bool WantsGlass => ActiveSkinPack?.Skin?.Appearance.Material == "glass";
    private bool GlassEnabled => WantsGlass && !SolidBackground && _systemColors.AdvancedEffectsEnabled;
    private string EffectiveWidgetStyle => ActiveSkinPack?.Skin?.Appearance.WidgetStyle switch
    {
        "bevel" => "bevel",
        "flat" => "flat",
        _ when WantsGlass => GlassEnabled ? "glass" : "flat",
        _ => "native"
    };
    private AppearanceMaterial EffectiveShellMaterial =>
        SolidBackground || _skinPolicy.Colors?.Background is not null || !_systemColors.AdvancedEffectsEnabled
            ? AppearanceMaterial.Solid : _appearance.EffectiveMaterial;
    private ActiveWallpaper? _stageWallpaper;
    private ActiveWallpaper? _resolvedWallpaper;
    private string _wallpaperSourceKey = string.Empty;
    private int _wallpaperSourceVersion;
    private bool _wallpaperResolving;
    private string? _failedCustomPath;
    private DateTime _failedCustomWriteTime;
    private AppearanceMotionEffects? _appliedMotionEffects;
    private string? _wallpaperAccentHex;
    private string? StageAccentId => _stageWallpaper is { Mode: "custom" } ? _appearance.EffectiveLauncherAccentId : null;
    private bool HasChosenAccent => StageAccentId is not null;
    private string _wallpaperColorKey = string.Empty;
    private int _wallpaperColorVersion;
    private bool _windowActive;
    private bool _highContrast;

    private void InitializeAppearance()
    {
        _appearance = _appearanceSession.Reload();
        InitializeSkinPresentation();
        _appearanceDispatcher = DispatcherQueue;
        _appearanceHwnd = Win32Interop.GetWindowFromWindowId(AppWindow.Id);
        _appearanceSubclass = HandleSystemAppearanceMessage;
        if (!SetWindowSubclass(_appearanceHwnd, _appearanceSubclass, 1, 0))
            _appearanceSubclass = null;
        PreferencesPane.BindShaderCleanup(ClearShadersAsync);
        PreferencesPane.BindStorageGuard(() => _closed || _clearingShaders ||
            Volatile.Read(ref _autoPruningShaders) != 0 || ShaderCacheInUse() ||
            Mcp.McpToolHelpers.DetectRunningGameProcesses(_settingsSession.Current).Running);
        PreferencesPane.BindPortInUse(() => _closed || LauncherProcess.IsRunningNoPump(_gameProcess));
        PreferencesPane.SaveAppearance = CommitAppearance;
        WallpaperLayer.WallpaperColorExtracted += OnWallpaperColorExtracted;
        WallpaperLayer.CustomWallpaperFailed += OnCustomWallpaperFailed;
        _systemColors.AdvancedEffectsEnabledChanged += SystemColorsChanged;
        try
        {
            SystemPower.EnergySaverStatusChanged += EnergySaverChanged;
            _powerEventsAttached = true;
        }
        catch (Exception error) when (error is COMException or NotSupportedException or UnauthorizedAccessException) { }
        GameSettingsSession.Changed += OnGameSessionChangedForWallpaper;
        _systemColors.ColorValuesChanged += SystemColorsChanged;
        ContentViewport.SizeChanged += AdaptiveViewportChanged;
        // 圆角同步要补几次：构造期那一遍跑在首次布局之前，XAML 里的字面角这时候有的还没进
        // 可视树；Root.Loaded 补一次，各覆盖层（设置页 / 画面参数 / 运行日志 / 仓库面板）
        // 每次展开再补一次 —— UserControl 的模板要到那时才实例化，否则 Win10 档会留着圆角。
        Root.Loaded += (_, _) => SyncCornerRadii(Root);
        PreferencesPane.Opened += (_, _) => SyncCornerRadiiAfterLayout(PreferencesPane);
        ArtworkBlur.Loaded += (_, _) => SyncHomePanelShade();
        PreferencesPane.Loaded += (_, _) => SyncCornerRadiiAfterLayout(PreferencesPane);
        ParamsFlyout.Loaded += (_, _) => SyncCornerRadiiAfterLayout(ParamsFlyout);
        ConsolePane.Loaded += (_, _) => SyncCornerRadiiAfterLayout(ConsolePane);
        RepositoryPickerPanel.Loaded += (_, _) => SyncCornerRadiiAfterLayout(RepositoryPickerPanel);
        Activated += (_, args) =>
        {
            _windowActive = args.WindowActivationState != WindowActivationState.Deactivated;
            UpdateSkinPlaybackState();
            if (_windowActive && !_closed && !_highContrast && !_wallpaperResolving &&
                _appearance.WallpaperMode == "custom" && _appearance.HasWallpaper)
                BeginWallpaperResolution();
            if (_backdropConfiguration is not null)
                _backdropConfiguration.IsInputActive = _windowActive;
        };
        ApplyAppearance();
    }

    private void DisposeAppearance()
    {
        ++_wallpaperSourceVersion;
        ++_wallpaperColorVersion;
        _systemColors.ColorValuesChanged -= SystemColorsChanged;
        ContentViewport.SizeChanged -= AdaptiveViewportChanged;
        if (_appearanceSubclass is not null)
            RemoveWindowSubclass(_appearanceHwnd, _appearanceSubclass, 1);
        PreferencesPane.SaveAppearance = null;
        WallpaperLayer.WallpaperColorExtracted -= OnWallpaperColorExtracted;
        WallpaperLayer.CustomWallpaperFailed -= OnCustomWallpaperFailed;
        _systemColors.AdvancedEffectsEnabledChanged -= SystemColorsChanged;
        if (_powerEventsAttached)
        {
            try { SystemPower.EnergySaverStatusChanged -= EnergySaverChanged; }
            catch (Exception error) when (error is COMException or NotSupportedException or UnauthorizedAccessException) { }
        }
        GameSettingsSession.Changed -= OnGameSessionChangedForWallpaper;
        _artworkBlur?.Release();
        DisposeSkinPresentation();
        WallpaperLayer.DisposeWallpaper();
        ReleaseBackdrop();
    }

    private void AppearanceChanged(object? sender, LauncherAppearanceSettings settings)
    {
        if (settings != _appearance)
            CommitAppearance(_appearance, settings, reset: false);
    }

    private bool CommitAppearance(LauncherAppearanceSettings before, LauncherAppearanceSettings requested, bool reset)
    {
        if (_closed) return false;
        var result = _appearanceSession.Commit(before, requested, reset ? AppearanceEdit.Reset : AppearanceEdit.Selection);
        var settings = result.Display;
        var previous = _appearance;
        if (previous.ActiveThemePackId != settings.ActiveThemePackId || previous.WallpaperMode != settings.WallpaperMode)
        {
            CloseSkinEditor();
            _skinRecovery = false;
        }
        if (settings.WallpaperMode != previous.WallpaperMode ||
            !string.Equals(settings.WallpaperSource, previous.WallpaperSource, StringComparison.OrdinalIgnoreCase))
            _failedCustomPath = null;
        bool ratioChanged = settings.WindowRatio != previous.WindowRatio;
        _appearance = settings;
        PreferencesPane.SetAppearanceSaveFailed(!result.Saved || result.HasPreview);
        if (ratioChanged)
            ApplyWindowRatio();
        ApplyAppearance();
        return result.Saved;
    }

    private void SystemColorsChanged(UISettings sender, object args) => QueueSystemAppearance();
    private void EnergySaverChanged(object? sender, object args) => QueueSystemAppearance();

    private static bool IsEnergySaverOn()
    {
        try { return SystemPower.EnergySaverStatus == Windows.System.Power.EnergySaverStatus.On; }
        catch (Exception error) when (error is COMException or NotSupportedException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private void AdaptiveViewportChanged(object sender, SizeChangedEventArgs args)
    {
        if (_appearance.ScaleMode != AppearanceScaleMode.Adaptive || args.NewSize.Width <= 0 || args.NewSize.Height <= 0)
            return;

        int scale = _appearance.EffectiveScalePercent(args.NewSize.Width, args.NewSize.Height);
        if (_appearance.UiScale == scale)
            return;

        _appearance = _appearance with { UiScale = scale };
        ResizeScaledContent(args.NewSize.Width, args.NewSize.Height);
    }

    private double EffectiveUiScaleFactor(double viewportWidth = 0, double viewportHeight = 0)
    {
        return _appearance.ScaleMode switch
        {
            AppearanceScaleMode.Custom => Math.Clamp(_appearance.UiScale ?? 100,
                LauncherAppearanceSettings.MinimumUiScale, LauncherAppearanceSettings.MaximumUiScale) / 100d,
            AppearanceScaleMode.Adaptive when viewportWidth > 0 && viewportHeight > 0 =>
                _appearance.EffectiveScalePercent(viewportWidth, viewportHeight) / 100d,
            AppearanceScaleMode.Adaptive => Math.Clamp(_appearance.UiScale ?? 100,
                LauncherAppearanceSettings.MinimumUiScale, LauncherAppearanceSettings.MaximumUiScale) / 100d,
            _ => 1d,
        };
    }

    private nint HandleSystemAppearanceMessage(nint hwnd, uint message, nuint wParam, nint lParam, nuint id, nuint data)
    {
        if (ShouldSuppressMaximize(message, wParam))
            return 0;

        if (message is SystemColorChangedMessage or SettingChangedMessage or ThemeChangedMessage or DpiChangedMessage)
            QueueSystemAppearance();
        nint result = DefSubclassProc(hwnd, message, wParam, lParam);
        return TryConstrainSizing(message, wParam, lParam) ? 1 : result;
    }

    private void QueueSystemAppearance()
    {
        if (Interlocked.Exchange(ref _systemUpdateQueued, 1) != 0)
            return;

        if (_appearanceDispatcher?.TryEnqueue(() =>
        {
            Interlocked.Exchange(ref _systemUpdateQueued, 0);
            if (!_closed)
                ApplyAppearance();
        }) != true)
            Interlocked.Exchange(ref _systemUpdateQueued, 0);
    }

    private void ApplyAppearance()
    {
        var contrast = new HighContrastInfo { Size = (uint)Marshal.SizeOf<HighContrastInfo>() };
        _highContrast = SystemParametersInfoW(GetHighContrast, contrast.Size, ref contrast, 0) && (contrast.Flags & HighContrastOn) != 0;
        var systemForeground = _systemColors.GetColorValue(UIColorType.Foreground);
        bool systemDark = 2 * systemForeground.R + 5 * systemForeground.G + systemForeground.B > 8 * 128;
        _activeThemePack = _installedThemePacks.FirstOrDefault(theme => theme.Id == _appearance.ActiveThemePackId);
        _energySaver = IsEnergySaverOn();
        _reduceMotion = !_systemColors.AnimationsEnabled;
        RepositoryPicker.ReduceMotion = _reduceMotion;
        RepositoryPickerPanel.ReduceMotion = _reduceMotion;
        _stageWallpaper = ResolveStageWallpaper();
        if (_stageWallpaper is not null) _failedCustomPath = null;
        SyncWallpaperAccentExtraction(_stageWallpaper);
        _skinPolicy = LauncherSkinPolicy.Resolve(_appearance, ActiveSkinPack?.Skin, systemDark, _highContrast, _skinRecovery);
        bool dark = _skinPolicy.Dark;
        var colors = _skinPolicy.Colors;
        var accentId = colors?.Accent ?? StageAccentId;
        _palette = LauncherPalette.Create(_systemColors, dark, _highContrast,
            accentId, accentId is null ? "wallpaper" : "custom",
            _stageWallpaper is not null && accentId is null ? _wallpaperAccentHex : null,
            colors?.Background, colors?.Text);
        ApplySkinMotionSettings();
        ThemePlayback.SetLoadingScale(_appearance.LoadingStatusBarScalePercent);

        var requestedTheme = _highContrast ? ElementTheme.Default
            : dark ? ElementTheme.Dark : ElementTheme.Light;
        // XML values temporarily shadow native properties. Detach the outgoing style before
        // the global corner sweep so a later reset cannot put the previous skin's radius back.
        if (_mountedLayout is { } mounted &&
            (!ReferenceEquals(mounted.Pack, ActiveSkinPack) || _appliedWindowStyle != EffectiveWindowStyle ||
                _appliedSkinRadius != _skinPolicy.Radius || mounted.Theme != requestedTheme))
        {
            // The editor's deferred close should see the new layout if the preference is still active.
            if (SkinEditorOpen && ActiveSkinPack is not null) QueueSkinPresentation();
            ClearSkinLayout();
        }
        bool rounded = EffectiveWindowStyle == AppearanceWindowStyle.Windows11;
        bool changedStyle = ApplyWindowStyle(rounded);
        if (changedStyle && Root.IsLoaded && Root.RequestedTheme == requestedTheme)
        {
            // Re-resolve the native popup templates' corner resources in the same frame.
            Root.RequestedTheme = Root.ActualTheme == ElementTheme.Light ? ElementTheme.Dark : ElementTheme.Light;
        }
        Root.RequestedTheme = requestedTheme;

        var effectiveMaterial = EffectiveShellMaterial;
        ApplyWindowMaterial(effectiveMaterial);
        bool translucent = _backdropController is not null;

        Color surfaceColor = ResolveMaterialSurfaceColor(_palette.Surface, _palette.IsDark, effectiveMaterial, translucent, _highContrast);
        Color lineColor = ResolveMaterialLineColor(_palette.Line, _palette.IsDark, effectiveMaterial, translucent, _highContrast);

        SetBrush(Root.Resources, "SurfaceBrush", surfaceColor);
        SetBrush(Root.Resources, "ControlRestBrush", _highContrast ? surfaceColor : LauncherControlFill.Rest(_palette.IsDark));
        SetBrush(Root.Resources, "ControlStrokeBrush", _highContrast ? lineColor : LauncherControlFill.Stroke(_palette.IsDark));
        SetBrush(Root.Resources, "SurfaceHoverBrush", _highContrast ? _palette.AccentSoft : LauncherControlFill.Hover(_palette.IsDark));
        SetBrush(Root.Resources, "SurfacePressedBrush", _highContrast ? _palette.AccentSoft : LauncherControlFill.Pressed(_palette.IsDark));
        SetBrush(Root.Resources, "SurfaceHoverBorderBrush", _highContrast ? _palette.Accent : LauncherControlFill.Stroke(_palette.IsDark));
        SetBrush(Root.Resources, "LineBrush", lineColor);
        SetBrush(Root.Resources, "FocusHaloBrush", _palette.Background);
        // 仓库面板的语义色：浅色主题下「已部署」原来是系统警示黄，白底上几乎看不见，
        // 现在三种颜色都由 LauncherPalette 按当前表面算到 ≥4.5:1。
        SetBrush(Root.Resources, "RepositoryDeployableBrush", _palette.DeployableStatus);
        SetBrush(Root.Resources, "RepositoryInstalledBrush", _palette.InstalledStatus);
        SetBrush(Root.Resources, "RepositoryNewBadgeBrush", _palette.NewBadge);
        SetBrush(Root.Resources, "CommandEdgeBrush", _highContrast ? _palette.Text :
            WithAlpha(_palette.Text, _palette.IsDark ? (byte)39 : (byte)33));
        ApplyOnlineStatusAppearance(rounded);
        Root.Background = new SolidColorBrush(translucent ? Colors.Transparent : _palette.Background);
        ApplyStageAppearance();
        if (_appearance.ScaleMode == AppearanceScaleMode.Adaptive)
            _appearance = _appearance with { UiScale = _appearance.EffectiveScalePercent(ContentViewport.ActualWidth, ContentViewport.ActualHeight) };
        ResizeScaledContent(ContentViewport.ActualWidth, ContentViewport.ActualHeight);
        PreferencesPane.SetSkinAvailability(ActiveSkinPack?.Id, SkinMotionAllowed);
        PreferencesPane.SetPluginSkin(EffectiveWidgetStyle, _skinPolicy.Radius);
        PreferencesPane.ApplyAppearance(_appearance, _shellPalette, _text, _highContrast, _account is not null, _account?.DanmakuStyle);
        ApplyMotionEffects();
        ApplyConsolePalette();
        ApplyParamsFlyoutPalette();
        _toolPalettePending = false;
        UpdateFocusTargets();
        _mainFocusFrost.UpdateTheme(_shellPalette, _highContrast, _reduceMotion);
        ApplyDashboardCardsPalette(_shellPalette, _highContrast);
        ApplyRepositoryPickerPalette(_shellPalette, _highContrast);
        RefreshNicknameRankBadges();
        // Every repaint is also the moment a theme plugin should hear about, so a handler that
        // only wants the fresh palette does not have to poll.
        RefreshDanmakuBrushes();
        ApplyWidgetSkin();
        _pluginHost?.RaiseThemeChanged();
        _widgetsSurface?.RefreshContent(forceRebuild: true);
        QueueSkinPresentation();
    }

    /// <summary>
    /// Writes one palette brush, after letting a plugin theme replace it.
    ///
    /// The override is applied here rather than at each call site so every brush the shell
    /// paints — including the ones set from other partials — goes through the same gate, and
    /// clearing an override simply restores the player's colour on the next repaint.
    /// </summary>
    private void SetBrush(ResourceDictionary resources, string key, Color color)
    {
        // 高对比度下插件配色会把对比度压回「普通」：系统无障碍设置优先于插件主题。
        if (!_highContrast && _pluginHost?.BrushOverrideFor(key) is { } overridden)
            color = overridden;
        if (resources[key] is SolidColorBrush brush && brush.Color != color)
            brush.Color = color;
    }

    /// <summary>
    /// 运行日志二级界面跟随外壳调色板。日志正文区用比卡片更深/更浅的专用底色，
    /// 保证等宽字体在小字号下也有足够对比度。
    /// </summary>
    private void ApplyConsolePalette()
    {
        var logSurface = _highContrast ? _shellPalette.Surface
            : _shellPalette.IsDark ? LauncherPalette.Mix(_shellPalette.Surface, Colors.Black, 0.28)
            : LauncherPalette.Mix(_shellPalette.Surface, Colors.White, 0.45);
        var logText = _highContrast ? _shellPalette.Text
            : _shellPalette.IsDark ? LauncherPalette.Mix(_shellPalette.Text, Colors.White, 0.18)
            : LauncherPalette.Mix(_shellPalette.Text, Colors.Black, 0.12);
        ConsolePane.ApplyPalette(
            new SolidColorBrush(_shellPalette.Surface), new SolidColorBrush(_shellPalette.Line),
            new SolidColorBrush(_shellPalette.Text), new SolidColorBrush(_shellPalette.Text),
            new SolidColorBrush(_shellPalette.Muted), new SolidColorBrush(_shellPalette.AccentStrong),
            new SolidColorBrush(_shellPalette.AccentSoft), new SolidColorBrush(logSurface),
            new SolidColorBrush(logText), new SolidColorBrush(_shellPalette.Background), _shellPalette.IsDark, _highContrast);
        ConsolePane.SetReduceMotion(_reduceMotion);
    }

    /// <summary>画面参数浮层跟随外壳调色板。</summary>
    private void ApplyParamsFlyoutPalette()
    {
        ParamsFlyout.ApplyPalette(
            new SolidColorBrush(_shellPalette.Surface), new SolidColorBrush(_shellPalette.Line),
            new SolidColorBrush(_shellPalette.Text), new SolidColorBrush(_shellPalette.Text),
            new SolidColorBrush(_shellPalette.Muted), new SolidColorBrush(_shellPalette.Accent),
            new SolidColorBrush(_shellPalette.AccentSoft), new SolidColorBrush(_shellPalette.AccentText),
            new SolidColorBrush(_shellPalette.Background), _shellPalette.IsDark, _highContrast,
            new SolidColorBrush(_shellPalette.AccentStrong), new SolidColorBrush(_shellPalette.OnAccentSoft));
        ParamsFlyout.SetReduceMotion(_reduceMotion);
        AiChatDrawer.ApplyPalette(
            new SolidColorBrush(_shellPalette.Surface), new SolidColorBrush(_shellPalette.Line),
            new SolidColorBrush(_shellPalette.Text), new SolidColorBrush(_shellPalette.Text),
            new SolidColorBrush(_shellPalette.Muted), new SolidColorBrush(_shellPalette.Accent),
            new SolidColorBrush(_shellPalette.AccentSoft), new SolidColorBrush(_shellPalette.AccentText),
            _shellPalette.IsDark, _highContrast,
            new SolidColorBrush(_shellPalette.AccentStrong), new SolidColorBrush(_shellPalette.OnAccentSoft));
        AiChatDrawer.SetReduceMotion(_reduceMotion);
        AiChatDrawer.ApplyCornerStyle(EffectiveWindowStyle == AppearanceWindowStyle.Windows11);
    }

    /// <summary>
    /// 「启动器动态效果」在窗口这一层的落点。
    /// 完整：所有 in-app 面继续用 AcrylicBrush 毛玻璃，窗口材质按用户选的原样生效。
    /// 极速：窗口材质已经由 <see cref="LauncherAppearanceSettings.EffectiveMaterial"/> 降级成纯色，
    /// 这里再把日志页、参数浮层、按钮焦点霜化这类 in-app 毛玻璃一起换成等效的半透明实色 tint。
    /// 切换立即生效：本方法只改笔刷引用，不重建控件，也不要求重启。
    /// </summary>
    private void ApplyMotionEffects()
    {
        var effects = _appearance.MotionEffects;
        ConsolePane.SetMotionEffects(effects);
        ParamsFlyout.SetMotionEffects(effects);
        AiChatDrawer.SetMotionEffects(effects);
        UpdateAiEntrySweep();
        RepositoryPickerPanel.SetMotionEffects(effects);
        _mainFocusFrost.SetMotionEffects(effects);

        if (_appliedMotionEffects == effects)
            return;

        _appliedMotionEffects = effects;
        LauncherLog.Write("appearance", effects == AppearanceMotionEffects.Speed
            ? "动态效果：极速（全部压暗，材质临时改为纯色）"
            : "动态效果：完整（毛玻璃）");
    }

    private void ApplyTitleBarGradient()
    {
        if (_highContrast)
        {
            TitleBarContainer.BorderThickness = new Thickness(0, 0, 0, 1);
            TitleBar.Background = new SolidColorBrush(_palette.Title);
            TitleBarScrim.Visibility = Visibility.Collapsed;
            return;
        }

        TitleBarContainer.BorderThickness = new Thickness(0);
        // Keep a non-null Transparent brush on TitleBar so SetTitleBar hit-testing stays active
        // while the full-bleed wallpaper and vertical scrim gradient flow seamlessly behind it.
        TitleBar.Background = new SolidColorBrush(Colors.Transparent);
        Color scrimBase = _horizonEnabled ? SunsetTheme.Upper(_palette.IsDark) : _palette.IsDark
            ? LauncherPalette.Mix(_palette.Title, Colors.Black, 0.42)
            : LauncherPalette.Mix(_palette.Title, Colors.White, 0.24);
        var gradient = new LinearGradientBrush
        {
            StartPoint = new Windows.Foundation.Point(0, 0),
            EndPoint = new Windows.Foundation.Point(0, 1),
        };
        if (_palette.IsDark)
        {
            gradient.GradientStops.Add(new GradientStop { Offset = 0.00, Color = LauncherPalette.WithAlpha(scrimBase, 216) });
            gradient.GradientStops.Add(new GradientStop { Offset = 0.36, Color = LauncherPalette.WithAlpha(scrimBase, 168) });
            gradient.GradientStops.Add(new GradientStop { Offset = 0.56, Color = LauncherPalette.WithAlpha(scrimBase, 104) });
            gradient.GradientStops.Add(new GradientStop { Offset = 0.78, Color = LauncherPalette.WithAlpha(scrimBase, 36) });
            gradient.GradientStops.Add(new GradientStop { Offset = 1.00, Color = LauncherPalette.WithAlpha(scrimBase, 0) });
        }
        else
        {
            gradient.GradientStops.Add(new GradientStop { Offset = 0.00, Color = LauncherPalette.WithAlpha(scrimBase, 224) });
            gradient.GradientStops.Add(new GradientStop { Offset = 0.36, Color = LauncherPalette.WithAlpha(scrimBase, 178) });
            gradient.GradientStops.Add(new GradientStop { Offset = 0.56, Color = LauncherPalette.WithAlpha(scrimBase, 112) });
            gradient.GradientStops.Add(new GradientStop { Offset = 0.78, Color = LauncherPalette.WithAlpha(scrimBase, 38) });
            gradient.GradientStops.Add(new GradientStop { Offset = 1.00, Color = LauncherPalette.WithAlpha(scrimBase, 0) });
        }
        TitleBarScrim.Background = gradient;
        SyncTitleBarScrimVisibility();
    }

    private void SetCaptionColors(bool prepareWordmark = false)
    {
        if ((!prepareWordmark && !ExtendsContentIntoTitleBar) || !AppWindowTitleBar.IsCustomizationSupported())
            return;

        var colors = _shellPalette == default ? _palette : _shellPalette;
        var caption = AppWindow.TitleBar;
        // Use the OS caption API only. Hit testing, icons, Snap Layouts and Close feedback stay native.
        (Color Background, Color Foreground) State(string state, Color fill, Color ink)
        {
            if (ActiveSkinPack?.Skin is not { } skin) return (fill, ink);
            bool styled = false;
            foreach (var rule in SkinLayoutXml.MatchingStyles(skin.ParsedStyles, "titlebar.caption", colors.IsDark, state))
            {
                if (LauncherPalette.TryParseColor(rule.Background, out var bg)) fill = bg;
                if (LauncherPalette.TryParseColor(rule.Foreground, out var fg)) ink = fg;
                styled = true;
            }
            if (styled)
            {
                var surface = fill.A == 255 ? fill : colors.Background;
                if (LauncherPalette.Contrast(surface, ink) < 3)
                    ink = LauncherPalette.Contrast(surface, Colors.Black) > LauncherPalette.Contrast(surface, Colors.White)
                        ? Colors.Black : Colors.White;
            }
            return (fill, ink);
        }
        var normal = State("normal", Colors.Transparent, PosterTitle
            ? ((SolidColorBrush)MultiplayerPane.Resources["MpCaptionText"]).Color : colors.Text);
        var inactive = State("disabled", Colors.Transparent, PosterTitle
            ? ((SolidColorBrush)MultiplayerPane.Resources["MpCaptionMuted"]).Color : colors.Muted);
        var hover = State("hover", colors.AccentSoft, colors.OnAccentSoft);
        var pressed = State("pressed", colors.Accent, colors.AccentText);
        if (caption.ButtonBackgroundColor != normal.Background) caption.ButtonBackgroundColor = normal.Background;
        if (caption.ButtonForegroundColor != normal.Foreground) caption.ButtonForegroundColor = normal.Foreground;
        if (caption.ButtonInactiveBackgroundColor != inactive.Background) caption.ButtonInactiveBackgroundColor = inactive.Background;
        if (caption.ButtonInactiveForegroundColor != inactive.Foreground) caption.ButtonInactiveForegroundColor = inactive.Foreground;
        if (caption.ButtonHoverBackgroundColor != hover.Background) caption.ButtonHoverBackgroundColor = hover.Background;
        if (caption.ButtonHoverForegroundColor != hover.Foreground) caption.ButtonHoverForegroundColor = hover.Foreground;
        if (caption.ButtonPressedBackgroundColor != pressed.Background) caption.ButtonPressedBackgroundColor = pressed.Background;
        if (caption.ButtonPressedForegroundColor != pressed.Foreground) caption.ButtonPressedForegroundColor = pressed.Foreground;
    }

    private static readonly FontFamily FluentIconFont = new("Segoe Fluent Icons, Segoe MDL2 Assets");
    private static readonly FontFamily LegacyIconFont = new("Segoe MDL2 Assets");
    private FontFamily _iconFontFamily = FluentIconFont;

    /// <summary>
    /// Win11 用自己的那套图标（Fluent Icons，带 MDL2 回退），Win10 换成纯 MDL2。
    /// <para>
    /// 逐元素改而不是换资源字典：FontIcon 的 FontFamily 是静态资源，换字典不会重解析；
    /// 而窗口风格是运行时切换的，只能遍历可视树补一次。风格切换很少发生，代价可以忽略。
    /// 弹出层里的图标（菜单、下拉候选）挂在自己的可视树上，单独走一遍。
    /// </para>
    /// </summary>
    private void ApplyWindowStyleIconFont(bool windows11)
    {
        _iconFontFamily = windows11 ? FluentIconFont : LegacyIconFont;
        ApplyIconFontTo(Root, _iconFontFamily);
    }

    /// <summary>弹出层不挂在主可视树上，打开时单独补一次。</summary>
    internal void ApplyIconFontToFlyout(DependencyObject? flyoutRoot) => ApplyIconFontTo(flyoutRoot, _iconFontFamily);

    private void ApplyIconFontTo(DependencyObject? root, FontFamily family)
    {
        if (root is null)
            return;
        if (root is FontIcon icon)
        {
            // Tag="KeepLegacyIconFont" 的图标固定用 MDL2：同一个码位在 Fluent Icons 里
            // 是实心字形，跟着窗口风格切换会变成实心，和设计稿对不上。
            if (!string.Equals(icon.Tag as string, "KeepLegacyIconFont", StringComparison.Ordinal))
                icon.FontFamily = family;
        }
        int children = VisualTreeHelper.GetChildrenCount(root);
        for (int index = 0; index < children; index++)
            ApplyIconFontTo(VisualTreeHelper.GetChild(root, index), family);
    }

    private bool ApplyWindowStyle(bool rounded)
    {
        LauncherCornerStyle.ThemeRounded = ActiveSkinPack?.Skin?.Appearance.WindowStyle is "windows10" or "windows11" or "custom"
            ? rounded : null;
        if (_appliedWindowStyle == EffectiveWindowStyle && _appliedSkinRadius == _skinPolicy.Radius)
            return false;

        _appliedWindowStyle = EffectiveWindowStyle;
        _appliedSkinRadius = LauncherCornerStyle.ThemeRadius = _skinPolicy.Radius;
        // 图标字体跟着窗口风格走：Win11 用 Fluent 图标字体（带回退），Win10 上的
        // Fluent Icons 字体不一定存在，退回纯 MDL2，才不会出现方框或错位字形。
        ApplyWindowStyleIconFont(rounded);
        GreetingAvatarButton.Template = (ControlTemplate)Root.Resources[rounded ? "SolidSurfaceButtonTemplate" : "UnframedButtonTemplate"];
        // 圆角同理：Win10 档整窗直角，Win11 档回到设计稿的圆角。资源级 + 代码级 + 元素级一起改，
        // 原值登记在 MainWindow.CornerRadii.cs，切回 Win11 能逐元素还原。
        ApplyCornerRadii(rounded);

        // 窗口外框的 DWM 圆角只跟系统版本有关，和界面直角是两件事，保持原样。
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
        {
            int cornerPreference = rounded ? 2 : 1; // DWMWCP_ROUND / DWMWCP_DONOTROUND
            _ = DwmSetWindowAttribute(_appearanceHwnd, 33, ref cornerPreference, sizeof(int));
        }
        return true;
    }

    private void ApplyWindowMaterial(AppearanceMaterial material)
    {
        var theme = _palette.IsDark ? SystemBackdropTheme.Dark : SystemBackdropTheme.Light;
        if (material == AppearanceMaterial.Solid)
        {
            ReleaseBackdrop();
            return;
        }

        try
        {
            bool wantsMica = material is AppearanceMaterial.Mica or AppearanceMaterial.MicaAlt;
            if (wantsMica && _backdropController is MicaController mica)
            {
                ConfigureMica(mica, material, theme);
                return;
            }
            if (!wantsMica && _backdropController is DesktopAcrylicController acrylic)
            {
                ConfigureAcrylic(acrylic, material, theme);
                return;
            }

            ReleaseBackdrop();
            DispatcherQueue.EnsureSystemDispatcherQueue();
            // An unavailable material falls back to the opaque root without changing the saved choice.
            if (wantsMica)
            {
                if (!MicaController.IsSupported()) return;
                var controller = new MicaController();
                if (ConnectBackdrop(controller, theme)) ConfigureMica(controller, material, theme);
            }
            else if (DesktopAcrylicController.IsSupported())
            {
                var controller = new DesktopAcrylicController();
                if (ConnectBackdrop(controller, theme)) ConfigureAcrylic(controller, material, theme);
            }
        }
        catch (Exception error) when (error is COMException or InvalidOperationException or NotSupportedException
            or UnauthorizedAccessException or ArgumentException)
        {
            ReleaseBackdrop();
        }
    }

    private void ConfigureMica(MicaController mica, AppearanceMaterial material, SystemBackdropTheme theme)
    {
        mica.Kind = material == AppearanceMaterial.MicaAlt ? MicaKind.BaseAlt : MicaKind.Base;
        mica.TintColor = _palette.Background;
        mica.FallbackColor = _palette.Background;
        mica.TintOpacity = _palette.IsDark
            ? (material == AppearanceMaterial.MicaAlt ? 0.68f : 0.56f)
            : (material == AppearanceMaterial.MicaAlt ? 0.62f : 0.48f);
        mica.LuminosityOpacity = _palette.IsDark ? 0.94f : 0.96f;
        if (_backdropConfiguration is not null)
        {
            _backdropConfiguration.Theme = theme;
            _backdropConfiguration.IsInputActive = _windowActive;
        }
    }

    private void ConfigureAcrylic(DesktopAcrylicController acrylic, AppearanceMaterial material, SystemBackdropTheme theme)
    {
        bool thin = material == AppearanceMaterial.AcrylicThin;
        acrylic.Kind = thin ? DesktopAcrylicKind.Thin : DesktopAcrylicKind.Base;
        acrylic.TintColor = _palette.IsDark ? _palette.Background : _palette.Title;
        acrylic.FallbackColor = _palette.Background;
        acrylic.TintOpacity = thin
            ? (_palette.IsDark ? 0.24f : 0.26f)
            : (_palette.IsDark ? 0.52f : 0.50f);
        acrylic.LuminosityOpacity = thin
            ? (_palette.IsDark ? 0.56f : 0.78f)
            : (_palette.IsDark ? 0.82f : 0.88f);
        if (_backdropConfiguration is not null)
        {
            _backdropConfiguration.Theme = theme;
            _backdropConfiguration.IsInputActive = _windowActive;
        }
    }

    private bool ConnectBackdrop(ISystemBackdropControllerWithTargets controller, SystemBackdropTheme theme)
    {
        _backdropController = controller;
        _backdropConfiguration = new SystemBackdropConfiguration { IsInputActive = _windowActive, Theme = theme };
        controller.SetSystemBackdropConfiguration(_backdropConfiguration);
        if (controller.AddSystemBackdropTarget(this.As<ICompositionSupportsSystemBackdrop>()))
            return true;

        ReleaseBackdrop();
        return false;
    }

    private void ReleaseBackdrop()
    {
        var controller = _backdropController;
        _backdropController = null;
        _backdropConfiguration = null;
        (controller as IDisposable)?.Dispose();
    }

    private ActiveWallpaper? ResolveStageWallpaper()
    {
        string key = _skinRecovery || _highContrast || !_appearance.HasWallpaper
            ? string.Empty : $"{_appearance.WallpaperMode}|{_appearance.WallpaperSource}";
        if (!string.Equals(key, _wallpaperSourceKey, StringComparison.OrdinalIgnoreCase))
        {
            _wallpaperSourceKey = key;
            _resolvedWallpaper = null;
            BeginWallpaperResolution();
        }

        if (_resolvedWallpaper is not { } wallpaper) return null;
        if (wallpaper.Mode == "custom" && string.Equals(_failedCustomPath, wallpaper.MainPath, StringComparison.OrdinalIgnoreCase)
            && _failedCustomWriteTime == wallpaper.CustomWriteTimeUtc) return null;
        if (wallpaper.Kind != WallpaperMediaKind.Image && string.IsNullOrEmpty(wallpaper.PreviewPath)
            && (SolidBackground || _reduceMotion || !LauncherThemeSupport.IsSupported)) return null;
        // Options may have changed while the project was loading. Never reopen it for a slider change.
        return wallpaper.WithOptions(_appearance);
    }

    private void BeginWallpaperResolution()
    {
        int version = ++_wallpaperSourceVersion;
        _wallpaperResolving = _wallpaperSourceKey.Length > 0;
        if (_wallpaperResolving)
            _ = ResolveStageWallpaperAsync(_appearance, version, _modules.Token);
    }

    private async Task ResolveStageWallpaperAsync(LauncherAppearanceSettings settings, int version, CancellationToken token)
    {
        ActiveWallpaper? resolved;
        try
        {
            resolved = await LauncherWallpaperStore.ResolveActiveAsync(settings, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }

        if (_closed || token.IsCancellationRequested || version != _wallpaperSourceVersion)
            return;

        _wallpaperResolving = false;
        // An activation check can keep the current player, including its live frame color.
        if (_resolvedWallpaper is not null && _resolvedWallpaper.WithOptions(settings) == resolved)
            return;
        _resolvedWallpaper = resolved;
        QueueSystemAppearance();
    }

    private void OnCustomWallpaperFailed(ActiveWallpaper wallpaper)
    {
        if (_closed || _stageWallpaper != wallpaper) return;
        _failedCustomPath = wallpaper.MainPath;
        _failedCustomWriteTime = wallpaper.CustomWriteTimeUtc;
        // Keep the saved source. A replacement file or a fresh selection can recover.
        QueueSystemAppearance();
    }

    private void ApplyStageAppearance()
    {
        var configured = _configuration.Background.Color;
        // Only an unavailable WE project can use the existing campaign fallback.
        bool useCampaign = !SolidBackground && !_wallpaperResolving &&
            _appearance.WallpaperMode == "we" && _stageWallpaper is null;
        bool hasColor = useCampaign && !string.Equals(configured, "#FFF7FA", StringComparison.OrdinalIgnoreCase) &&
            LauncherPalette.TryParseColor(configured, out _);
        var baseColor = _palette.Background;
        if (hasColor && LauncherPalette.TryParseColor(configured, out var color))
        {
            // Keep the operator's hue while maintaining contrast with launcher text.
            baseColor = LauncherPalette.Mix(_palette.Background, color, _palette.IsDark ? 0.22 : 0.4);
        }

        // Keep the previous player alive until the new source is known. Accessibility and power
        // changes still take effect immediately, even during a slow read.
        bool holdPlayer = _wallpaperResolving && _resolvedWallpaper is null && WallpaperLayer.HasActiveWallpaper &&
            !SolidBackground && !_reduceMotion;
        bool hasUserWallpaper = _stageWallpaper is not null || holdPlayer || HasPageSkinBackground;
        if (!holdPlayer)
            WallpaperLayer.ApplyWallpaper(_stageWallpaper, _palette.IsDark, _highContrast, _reduceMotion || SolidBackground,
                !HasChosenAccent);
        PreferencesPane.SetHasWebWallpaper(WallpaperLayer.HasWebWallpaper);
        UpdateWallpaperPlaybackState();

        Stage.Background = hasUserWallpaper || !hasColor ? null : new SolidColorBrush(_backdropController is null ? baseColor
            : LauncherPalette.WithAlpha(baseColor, 145));
        bool showImage = !hasUserWallpaper && useCampaign && BackdropImage.Source is not null;
        BackdropLayer.Visibility = showImage ? Visibility.Visible : Visibility.Collapsed;
        if (SolidBackground && !hasUserWallpaper)
            Stage.Background = new SolidColorBrush(_palette.Background);
        // Keep an opaque palette under HTML while the isolated renderer starts, pauses or falls back.
        SkinBackdropHost.Background = HasPageSkinBackground ? new SolidColorBrush(_palette.Background) : null;
        // Never paint the city over a material, including an unsupported material on Win10.
        SetHorizonEnabled(_appearance.WallpaperMode != "material" && !SolidBackground &&
            !hasUserWallpaper && !showImage && !hasColor && _skinPolicy.Colors is null &&
            (!_wallpaperResolving || _horizonEnabled));
    }

    private void OnGameSessionChangedForWallpaper()
    {
        if (_closed)
            return;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!_closed)
            {
                UpdateWallpaperPlaybackState();
                SyncBackgroundTimers();
                RefreshContinueSaveCard();
            }
        });
    }

    private void UpdateWallpaperPlaybackState()
    {
        if (_closed)
            return;
        bool covered = _visiblePage == ShellPage.Settings;
        bool gameRunning = GameSettingsSession.IsRunning;
        bool visible = !covered && !_themeSurfaceSuspended && !_hiddenInTray &&
            !_waitingForShellPaint && !_themePlaybackHidesCaption;
        _mpPreview?.SetPlayback(MpMediaVisible);
        _mpOfficialPlayer?.SetPlayerVisible(MpMediaVisible);
        BackdropLayer.Opacity = covered ? 0 : 1;
        WallpaperLayer.SetPlaybackState(visible,
            collapseSurface: _hiddenInTray || (_themeSurfaceSuspended && gameRunning), covered: covered,
            suspendRenderer: gameRunning);
        UpdateSkinPlaybackState();
    }

    private void SyncWallpaperAccentExtraction(ActiveWallpaper? wallpaper)
    {
        string key = wallpaper is null
            ? string.Empty
            : $"{wallpaper.Mode}|{wallpaper.ProjectDir}|{wallpaper.MainPath}|{wallpaper.PreviewPath}|{wallpaper.CustomWriteTimeUtc.Ticks}";
        if (string.Equals(_wallpaperColorKey, key, StringComparison.OrdinalIgnoreCase)) return;

        // The player may hold the previous image while the new source resolves. Its
        // color must not become the fallback for the next image or the built-in theme.
        _wallpaperColorKey = key;
        _wallpaperAccentHex = null;
        int version = ++_wallpaperColorVersion;
        if (wallpaper is not null)
            _ = ExtractWallpaperAccentAsync(wallpaper, version, _modules.Token);
    }

    private async Task ExtractWallpaperAccentAsync(ActiveWallpaper wallpaper, int version, CancellationToken token)
    {
        try
        {
            var hex = await Task.Run(() => LauncherWallpaperColorExtractor.ExtractAsync(wallpaper, token), token);
            if (!_closed && !token.IsCancellationRequested && version == _wallpaperColorVersion && hex is not null)
                ApplyExtractedWallpaperColor(hex);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private void OnWallpaperColorExtracted(string hex)
    {
        if (_closed || _stageWallpaper is null || !LauncherPalette.TryParseColor(hex, out _)) return;
        // The wallpaper layer validates the renderer and publishes frames on the UI thread.
        ++_wallpaperColorVersion;
        ApplyExtractedWallpaperColor(hex);
    }

    private void ApplyExtractedWallpaperColor(string hex)
    {
        if (string.Equals(_wallpaperAccentHex, hex, StringComparison.OrdinalIgnoreCase)) return;
        _wallpaperAccentHex = hex;
        LauncherLog.Write("wallpaper", $"已提取壁纸主题色：{hex}");
        if (!HasChosenAccent) QueueSystemAppearance();
    }

    private static LinearGradientBrush LaunchGradient(Color top, Color bottom)
    {
        var brush = new LinearGradientBrush { StartPoint = new(0, .15), EndPoint = new(1, .85) };
        brush.GradientStops.Add(new GradientStop { Color = top, Offset = 0 });
        brush.GradientStops.Add(new GradientStop { Color = bottom, Offset = 1 });
        return brush;
    }

    private static Color ResolveMaterialSurfaceColor(Color baseSurface, bool isDark,
        AppearanceMaterial material, bool translucent, bool highContrast)
    {
        if (highContrast || !translucent || material == AppearanceMaterial.Solid)
            return baseSurface;

        if (isDark)
        {
            byte alpha = material switch
            {
                AppearanceMaterial.AcrylicThin => 0x76,  // ~46% glass
                AppearanceMaterial.AcrylicBase => 0x92,  // ~57% glass
                AppearanceMaterial.MicaAlt => 0xB0,      // ~69% MicaAlt
                _ => 0xBC,                               // ~74% Mica
            };
            return WithAlpha(baseSurface, alpha);
        }
        else
        {
            byte alpha = material switch
            {
                AppearanceMaterial.AcrylicThin => 0x98,  // ~60% frosted white
                AppearanceMaterial.AcrylicBase => 0xB2,  // ~70% frosted white
                AppearanceMaterial.MicaAlt => 0xC6,      // ~78% MicaAlt white
                _ => 0xD2,                               // ~82% Mica white
            };
            return ColorHelper.FromArgb(alpha, 0xFF, 0xFF, 0xFF);
        }
    }

    private static Color ResolveMaterialLineColor(Color baseLine, bool isDark,
        AppearanceMaterial material, bool translucent, bool highContrast)
    {
        if (highContrast || !translucent || material == AppearanceMaterial.Solid)
            return baseLine;

        if (isDark)
        {
            byte alpha = material switch
            {
                AppearanceMaterial.AcrylicThin => 0x2B,
                AppearanceMaterial.AcrylicBase => 0x24,
                _ => 0x1D,
            };
            return ColorHelper.FromArgb(alpha, 0xFF, 0xFF, 0xFF);
        }
        else
        {
            byte alpha = material switch
            {
                AppearanceMaterial.AcrylicThin => 0x1A,
                AppearanceMaterial.AcrylicBase => 0x17,
                _ => 0x14,
            };
            return ColorHelper.FromArgb(alpha, 0x00, 0x00, 0x00);
        }
    }

    private static Color WithAlpha(Color color, byte alpha) =>
        ColorHelper.FromArgb(alpha, color.R, color.G, color.B);

    [DllImport("dwmapi.dll", ExactSpelling = true)]
    private static extern int DwmSetWindowAttribute(nint hwnd, int attribute, ref int value, int valueSize);

    [StructLayout(LayoutKind.Sequential)]
    private struct HighContrastInfo { public uint Size, Flags; public nint DefaultScheme; }

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SystemParametersInfoW(uint action, uint size, ref HighContrastInfo value, uint flags);

    private delegate nint WindowSubclassProc(nint hwnd, uint message, nuint wParam, nint lParam, nuint id, nuint data);

    [DllImport("comctl32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowSubclass(nint hwnd, WindowSubclassProc callback, nuint id, nuint data);

    [DllImport("comctl32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RemoveWindowSubclass(nint hwnd, WindowSubclassProc callback, nuint id);

    [DllImport("comctl32.dll", ExactSpelling = true)]
    private static extern nint DefSubclassProc(nint hwnd, uint message, nuint wParam, nint lParam);
}
