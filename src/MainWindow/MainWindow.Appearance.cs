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
using Microsoft.UI.Xaml.Media.Animation;
using Windows.UI.ViewManagement;
using WinRT;
using Color = Windows.UI.Color;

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
    private LauncherAppearanceSettings _appearance = LauncherAppearanceSettings.Defaults;
    private LauncherPalette _palette;
    private AppearanceWindowStyle? _appliedWindowStyle;
    private ISystemBackdropControllerWithTargets? _backdropController;
    private SystemBackdropConfiguration? _backdropConfiguration;
    private AppearanceMaterial _appliedMaterial;
    private AppearanceMotionEffects? _appliedMotionEffects;
    private bool _windowActive;
    private bool _highContrast;

    private void InitializeAppearance()
    {
        _appearance = LauncherAppearanceFile.Load();
        _appearanceDispatcher = DispatcherQueue;
        _appearanceHwnd = Win32Interop.GetWindowFromWindowId(AppWindow.Id);
        _appearanceSubclass = HandleSystemAppearanceMessage;
        if (!SetWindowSubclass(_appearanceHwnd, _appearanceSubclass, 1, 0))
            _appearanceSubclass = null;
        PreferencesPane.AppearanceChanged += AppearanceChanged;
        _systemColors.ColorValuesChanged += SystemColorsChanged;
        ContentViewport.SizeChanged += AdaptiveViewportChanged;
        // 圆角同步要补几次：构造期那一遍跑在首次布局之前，XAML 里的字面角这时候有的还没进
        // 可视树；Root.Loaded 补一次，各覆盖层（设置页 / 画面参数 / 运行日志 / 仓库面板）
        // 每次展开再补一次 —— UserControl 的模板要到那时才实例化，否则 Win10 档会留着圆角。
        Root.Loaded += (_, _) => SyncCornerRadii(Root);
        PreferencesPane.Opened += (_, _) => SyncCornerRadiiAfterLayout(PreferencesPane);
        PreferencesPane.Loaded += (_, _) => SyncCornerRadiiAfterLayout(PreferencesPane);
        ParamsFlyout.Loaded += (_, _) => SyncCornerRadiiAfterLayout(ParamsFlyout);
        ConsolePane.Loaded += (_, _) => SyncCornerRadiiAfterLayout(ConsolePane);
        RepositoryPickerPanel.Loaded += (_, _) => SyncCornerRadiiAfterLayout(RepositoryPickerPanel);
        // 系统材质的「输入中」外观跟着窗口激活状态走。上一轮把它固定成 true 是一次未经
        // 有效手工验证的实验，用户复测仍是闪，而且固定在 true 会让窗口失焦时材质还按
        // 激活态着色 —— 那不是这个问题的修法，所以按原样还原。每一次变化都留日志：
        // 判断闪烁是不是「激活变化导致的材质重着色」,必须能在时间线上对齐到面板退场的帧。
        Activated += (_, args) =>
        {
            bool active = args.WindowActivationState != WindowActivationState.Deactivated;
            if (active == _windowActive)
                return;

            _windowActive = active;
            if (_backdropConfiguration is not null)
                _backdropConfiguration.IsInputActive = _windowActive;
            LauncherLog.Write("backdrop", $"input active={_windowActive} controller={DescribeBackdrop()}");
        };
        WireBackdropDiagnostics();
        ApplyAppearance();
    }

    private void DisposeAppearance()
    {
        _systemColors.ColorValuesChanged -= SystemColorsChanged;
        ContentViewport.SizeChanged -= AdaptiveViewportChanged;
        if (_appearanceSubclass is not null)
            RemoveWindowSubclass(_appearanceHwnd, _appearanceSubclass, 1);
        PreferencesPane.AppearanceChanged -= AppearanceChanged;
        ReleaseBackdrop();
    }

    private void AppearanceChanged(object? sender, LauncherAppearanceSettings settings)
    {
        if (settings == _appearance)
            return;

        bool ratioChanged = settings.WindowRatio != _appearance.WindowRatio;
        _appearance = settings;
        if (ratioChanged)
            ApplyWindowRatio();
        ApplyAppearance();
        PreferencesPane.SetAppearanceSaveFailed(!LauncherAppearanceFile.Save(settings));
    }

    private void SystemColorsChanged(UISettings sender, object args) => QueueSystemAppearance();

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

    private nint HandleSystemAppearanceMessage(nint hwnd, uint message, nuint wParam, nint lParam, nuint id, nuint data)
    {
        if (ShouldSuppressMaximize(message, wParam))
            return 0;

        if (message is SystemColorChangedMessage or SettingChangedMessage or ThemeChangedMessage or DpiChangedMessage)
            QueueSystemAppearance();
        nint result = DefSubclassProc(hwnd, message, wParam, lParam);
        return TryConstrainSizing(message, wParam, lParam) ? 1 : HitTestFallbackCaption(message, lParam, result);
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
        bool dark = _appearance.Theme == AppearanceTheme.Dark || (_appearance.Theme == AppearanceTheme.System &&
            2 * systemForeground.R + 5 * systemForeground.G + systemForeground.B > 8 * 128);
        _activeThemePack = _installedThemePacks.FirstOrDefault(theme => theme.Id == _appearance.ActiveThemePackId);
        var accountStyle = _account?.DanmakuStyle;
        string? themeAccent = _appearance.UseThemeColorOverride ? _activeThemePack?.DanmakuAccent : null;
        _palette = LauncherPalette.Create(_systemColors, dark, _highContrast, accountStyle, themeAccent, _appearance.LauncherAccentId);
        ApplySystemAccentResources();
        ThemePlayback.SetPalette(_palette, _highContrast, themeAccent);
        ThemePlayback.SetLoadingScale(_appearance.LoadingStatusBarScalePercent);

        var requestedTheme = _highContrast ? ElementTheme.Default
            : dark ? ElementTheme.Dark : ElementTheme.Light;
        bool rounded = _appearance.WindowStyle == AppearanceWindowStyle.Windows11;
        bool changedStyle = ApplyWindowStyle(rounded);
        if (changedStyle && Root.IsLoaded && Root.RequestedTheme == requestedTheme)
        {
            // Re-resolve the native popup templates' corner resources in the same frame.
            Root.RequestedTheme = Root.ActualTheme == ElementTheme.Light ? ElementTheme.Dark : ElementTheme.Light;
        }
        Root.RequestedTheme = requestedTheme;

        ApplyWindowMaterial(_highContrast ? AppearanceMaterial.Solid : _appearance.EffectiveMaterial);
        bool translucent = _backdropController is not null;

        SetBrush(Root.Resources, "SurfaceBrush", _palette.Surface);
        SetBrush(Root.Resources, "SurfaceHoverBrush", _highContrast ? _palette.AccentSoft :
            LauncherPalette.Mix(_palette.Surface, _palette.Accent, _palette.IsDark ? 0.10 : 0.05));
        SetBrush(Root.Resources, "SurfacePressedBrush", _highContrast ? _palette.AccentSoft :
            LauncherPalette.Mix(_palette.Surface, _palette.Accent, _palette.IsDark ? 0.18 : 0.10));
        SetBrush(Root.Resources, "SurfaceHoverBorderBrush", _highContrast ? _palette.Accent :
            LauncherPalette.Mix(_palette.Line, _palette.AccentStrong, _palette.IsDark ? 0.35 : 0.28));
        SetBrush(Root.Resources, "RailButtonHoverBrush", _palette.AccentSoft);
        SetBrush(Root.Resources, "RailButtonPressedBrush", _highContrast ? _palette.AccentSoft :
            LauncherPalette.Mix(_palette.AccentSoft, _palette.Accent, _palette.IsDark ? 0.22 : 0.16));
        SetBrush(Root.Resources, "RailButtonHoverForegroundBrush", _palette.OnAccentSoft);
        SetBrush(Root.Resources, "LineBrush", _palette.Line);
        SetBrush(Root.Resources, "TextBrush", _palette.Text);
        SetBrush(Root.Resources, "MutedBrush", _palette.Muted);
        SetBrush(Root.Resources, "AccentBrush", _palette.Accent);
        SetBrush(Root.Resources, "AccentLabelBrush", _palette.AccentText);
        SetBrush(Root.Resources, "GreetingAccentBrush", _palette.AccentStrong);
        SetBrush(Root.Resources, "GreetingOnlineBrush", _highContrast ? _palette.Text
            : _palette.IsDark ? ColorHelper.FromArgb(255, 44, 203, 108) : ColorHelper.FromArgb(255, 22, 116, 71));
        SetBrush(Root.Resources, "FocusBrush", _palette.AccentStrong);
        SetBrush(Root.Resources, "FocusHaloBrush", _palette.Background);
        SetBrush(Root.Resources, "BadgeBrush", _palette.AccentSoft);
        SetBrush(Root.Resources, "BadgeLabelBrush", _palette.OnAccentSoft);
        bool lightTextOnAccent = _palette.AccentText.R > 128;
        Color launchHover = _highContrast ? _palette.Accent
            : lightTextOnAccent ? LauncherPalette.Mix(_palette.Accent, Colors.White, 0.10)
            : LauncherPalette.Mix(_palette.Accent, Colors.White, 0.22);
        Color launchPressed = _highContrast ? _palette.Accent
            : lightTextOnAccent ? LauncherPalette.Mix(_palette.Accent, Colors.Black, 0.22)
            : LauncherPalette.Mix(_palette.Accent, Colors.Black, 0.10);
        Color launchBorder = _highContrast ? _palette.AccentText
            : LauncherPalette.Mix(_palette.Accent, Colors.White, _palette.IsDark ? 0.24 : 0.16);
        SetBrush(Root.Resources, "LaunchHoverBrush", launchHover);
        SetBrush(Root.Resources, "LaunchPressedBrush", launchPressed);
        SetBrush(Root.Resources, "LaunchBorderBrush", launchBorder);
        // Subtle vertical luminance gradient that keeps >=4.5:1 contrast for both white and dark ink labels.
        LaunchButton.Background = _highContrast
            ? new SolidColorBrush(_palette.Accent)
            : lightTextOnAccent
                ? VerticalGradient(_palette.Accent, LauncherPalette.Mix(_palette.Accent, Colors.Black, 0.16))
                : VerticalGradient(LauncherPalette.Mix(_palette.Accent, Colors.White, 0.14), _palette.Accent);
        Root.Background = new SolidColorBrush(translucent ? Colors.Transparent : _palette.Background);
        TitleBar.Background = new SolidColorBrush(translucent ? LauncherPalette.WithAlpha(_palette.Title, _palette.IsDark ? (byte)112 : (byte)138) : _palette.Title);
        SetCaptionColors();
        ApplyStageAppearance();
        if (_appearance.ScaleMode == AppearanceScaleMode.Adaptive)
            _appearance = _appearance with { UiScale = _appearance.EffectiveScalePercent(ContentViewport.ActualWidth, ContentViewport.ActualHeight) };
        ResizeScaledContent(ContentViewport.ActualWidth, ContentViewport.ActualHeight);
        PreferencesPane.ApplyAppearance(_appearance, _palette, _text, _highContrast, _account is not null, accountStyle);
        ApplyMotionEffects();
        ApplyConsolePalette();
        ApplyParamsFlyoutPalette();
        ApplySettingsRail();
        _mainFocusFrost.UpdateTheme(_palette, _highContrast, _reduceMotion);
        ApplyDashboardCardsPalette(_palette, _highContrast);
        ApplyRepositoryPickerPalette(_palette, _highContrast);
        RefreshNicknameRankBadges();
        _backdropCurtainBrush.Color = _palette.Background;
        // 材质在覆盖层打开期间被切成纯色：没有系统合成表面可交接了，接管层立刻撤掉。
        if (_backdropController is null && _curtainHolding)
            SetBackdropCurtain(false, "材质切换");
        LogBackdropSurface("应用外观");
    }

    private static void SetBrush(ResourceDictionary resources, string key, Color color)
    {
        if (resources[key] is SolidColorBrush brush && brush.Color != color)
            brush.Color = color;
    }

    /// <summary>
    /// 运行日志二级界面跟随外壳调色板。日志正文区用比卡片更深/更浅的专用底色，
    /// 保证等宽字体在小字号下也有足够对比度。
    /// </summary>
    private void ApplyConsolePalette()
    {
        var logSurface = _highContrast ? _palette.Surface
            : _palette.IsDark ? LauncherPalette.Mix(_palette.Surface, Colors.Black, 0.28)
            : LauncherPalette.Mix(_palette.Surface, Colors.White, 0.45);
        var logText = _highContrast ? _palette.Text
            : _palette.IsDark ? LauncherPalette.Mix(_palette.Text, Colors.White, 0.18)
            : LauncherPalette.Mix(_palette.Text, Colors.Black, 0.12);
        ConsolePane.ApplyPalette(
            new SolidColorBrush(_palette.Surface), new SolidColorBrush(_palette.Line),
            new SolidColorBrush(_palette.Text), new SolidColorBrush(_palette.Text),
            new SolidColorBrush(_palette.Muted), new SolidColorBrush(_palette.AccentStrong),
            new SolidColorBrush(_palette.AccentSoft), new SolidColorBrush(logSurface),
            new SolidColorBrush(logText), new SolidColorBrush(_palette.Background), _palette.IsDark, _highContrast);
        ConsolePane.SetReduceMotion(_reduceMotion);
    }

    /// <summary>画面参数浮层跟随外壳调色板。</summary>
    private void ApplyParamsFlyoutPalette()
    {
        ParamsFlyout.ApplyPalette(
            new SolidColorBrush(_palette.Surface), new SolidColorBrush(_palette.Line),
            new SolidColorBrush(_palette.Text), new SolidColorBrush(_palette.Text),
            new SolidColorBrush(_palette.Muted), new SolidColorBrush(_palette.Accent),
            new SolidColorBrush(_palette.AccentSoft), new SolidColorBrush(_palette.AccentText),
            new SolidColorBrush(_palette.Background), _palette.IsDark, _highContrast);
        ParamsFlyout.SetReduceMotion(_reduceMotion);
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
        RepositoryPickerPanel.SetMotionEffects(effects);
        _mainFocusFrost.SetMotionEffects(effects);

        if (_appliedMotionEffects == effects)
            return;

        _appliedMotionEffects = effects;
        LauncherLog.Write("appearance", effects == AppearanceMotionEffects.Speed
            ? "动态效果：极速（全部压暗，材质临时改为纯色）"
            : "动态效果：完整（毛玻璃）");
    }

    private void ApplySystemAccentResources()
    {
        Application.Current.Resources["SystemAccentColor"] = _palette.Accent;
    }

    private void SetCaptionColors()
    {
        if (!ExtendsContentIntoTitleBar || !AppWindowTitleBar.IsCustomizationSupported())
            return;

        var caption = AppWindow.TitleBar;
        caption.ButtonBackgroundColor = Colors.Transparent;
        caption.ButtonForegroundColor = _palette.Text;
        caption.ButtonInactiveBackgroundColor = Colors.Transparent;
        caption.ButtonInactiveForegroundColor = _palette.Muted;
        caption.ButtonHoverBackgroundColor = _palette.AccentSoft;
        caption.ButtonHoverForegroundColor = _palette.OnAccentSoft;
        caption.ButtonPressedBackgroundColor = _palette.Accent;
        caption.ButtonPressedForegroundColor = _palette.AccentText;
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
        if (_appliedWindowStyle == _appearance.WindowStyle)
            return false;

        _appliedWindowStyle = _appearance.WindowStyle;
        // 图标字体跟着窗口风格走：Win11 用 Fluent 图标字体（带回退），Win10 上的
        // Fluent Icons 字体不一定存在，退回纯 MDL2，才不会出现方框或错位字形。
        ApplyWindowStyleIconFont(rounded);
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
        if (_appliedMaterial == material)
        {
            if (_backdropController is MicaController existingMica)
                ConfigureMica(existingMica, material, theme);
            else if (_backdropController is DesktopAcrylicController existingAcrylic)
                ConfigureAcrylic(existingAcrylic, material, theme);
            else if (_backdropConfiguration is not null)
                _backdropConfiguration.Theme = theme;
            return;
        }
        _appliedMaterial = material;

        if ((material is AppearanceMaterial.Mica or AppearanceMaterial.MicaAlt) && _backdropController is MicaController mica)
        {
            ConfigureMica(mica, material, theme);
            return;
        }
        if ((material is AppearanceMaterial.AcrylicThin or AppearanceMaterial.AcrylicBase) && _backdropController is DesktopAcrylicController acrylic)
        {
            ConfigureAcrylic(acrylic, material, theme);
            return;
        }

        ReleaseBackdrop();
        if (material == AppearanceMaterial.Solid)
            return;

        try
        {
            DispatcherQueue.EnsureSystemDispatcherQueue();
            bool wantsMica = material is AppearanceMaterial.Mica or AppearanceMaterial.MicaAlt;
            if (wantsMica && MicaController.IsSupported())
            {
                var controller = new MicaController();
                ConfigureMica(controller, material, theme);
                if (ConnectBackdrop(controller, theme))
                    return;
            }
            if (DesktopAcrylicController.IsSupported())
            {
                var controller = new DesktopAcrylicController();
                ConfigureAcrylic(controller, material, theme);
                _ = ConnectBackdrop(controller, theme);
            }
        }
        catch (Exception error) when (error is COMException or InvalidOperationException or NotSupportedException)
        {
            ReleaseBackdrop(); // Unsupported environments retain the usable solid palette.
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
        {
            LogBackdropSurface("连接系统材质");
            return true;
        }

        ReleaseBackdrop();
        return false;
    }

    private void ReleaseBackdrop()
    {
        var controller = _backdropController;
        _backdropController = null;
        _backdropConfiguration = null;
        (controller as IDisposable)?.Dispose();
        if (controller is not null)
            LogBackdropSurface("释放系统材质");
    }

    // ── 系统材质交接层（背景闪烁修复） + 取证日志 ─────────────────────────────

    /// <summary>接管层画刷：颜色取 Mica/Acrylic 的 TintColor（也就是它们的 FallbackColor），
    /// 交还时那块区域从它渐变回系统材质，色差是这一层能压到最小的上限。</summary>
    private readonly SolidColorBrush _backdropCurtainBrush = new();
    private Storyboard? _curtainStoryboard;
    private bool _curtainHolding;
    private bool _backdropDiagnosticsWired;

    /// <summary>
    /// Mica / Acrylic 下内容区里没有应用自己画的不透明底：主界面直接画在系统合成表面上。
    /// 覆盖层把整块盖住、再整层折叠时，「折叠」那一帧同时也是「这块区域重新交给合成表面」
    /// 的那一帧 —— DWM 得在同一帧里重采一次，观感就是一闪（纯色材质不闪，因为整窗本来就是
    /// 应用自己画的）。
    /// <para>
    /// 这里的修法是把「交出区域」从折叠那一帧里拿出来：覆盖层一出现，就用一层不透明底把
    /// 内容区接过来（颜色 = 材质 TintColor）；覆盖层消失之后，动画已经跑完、没有别的属性在
    /// 动的那几帧里再用 240ms 把它淡掉。折叠仍然是这一帧唯一的突变，交还发生在平稳的帧里。
    /// 纯色 / 高对比度没有系统材质可交接，这条路径直接跳过，云母、亚克力照旧透出来。
    /// </para>
    /// </summary>
    private void WireBackdropDiagnostics()
    {
        if (_backdropDiagnosticsWired)
            return;
        _backdropDiagnosticsWired = true;

        // 背景画刷本身的每一处赋值都留痕：时间线上要能看出「谁在哪一帧把 Root/Stage 的
        // 背景换掉了」,而不是只看到覆盖层的状态机。
        Root.RegisterPropertyChangedCallback(Panel.BackgroundProperty,
            (_, _) => LauncherLog.Write("backdrop", $"root background → {LauncherPaneDiagnostics.DescribeBrush(Root.Background)}"));
        Stage.RegisterPropertyChangedCallback(Panel.BackgroundProperty,
            (_, _) => LauncherLog.Write("backdrop", $"stage background → {LauncherPaneDiagnostics.DescribeBrush(Stage.Background)}"));

        // 四个覆盖层都用 Visibility 开关自己；只听这一个属性，不碰它们各自的状态机。
        PreferencesPane.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, (_, _) => SyncBackdropCurtain("设置页"));
        RepositoryPickerPanel.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, (_, _) => SyncBackdropCurtain("仓库面板"));
        ParamsFlyout.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, (_, _) => SyncBackdropCurtain("画面参数"));
        ConsolePane.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, (_, _) => SyncBackdropCurtain("运行日志"));
    }

    private void SyncBackdropCurtain(string source)
    {
        bool anyOverlayVisible = PreferencesPane.Visibility == Visibility.Visible
            || RepositoryPickerPanel.Visibility == Visibility.Visible
            || ParamsFlyout.Visibility == Visibility.Visible
            || ConsolePane.Visibility == Visibility.Visible;
        SetBackdropCurtain(anyOverlayVisible, source);
    }

    private void SetBackdropCurtain(bool hold, string source)
    {
        // 纯色 / 高对比度 / 材质不可用：整窗本来就是应用自己画的，没有区域要交接。
        bool translucent = _backdropController is not null && !_highContrast;
        if (hold && !translucent)
            return;
        if (!hold && !_curtainHolding)
            return;

        _curtainHolding = hold;
        if (_backdropCurtainBrush.Color != _palette.Background)
            _backdropCurtainBrush.Color = _palette.Background;
        if (!ReferenceEquals(BackdropCurtain.Background, _backdropCurtainBrush))
            BackdropCurtain.Background = _backdropCurtainBrush;

        if (!translucent || _reduceMotion)
        {
            _curtainStoryboard?.Stop();
            _curtainStoryboard = null;
            BackdropCurtain.Opacity = hold ? 1 : 0;
            BackdropCurtain.Visibility = hold ? Visibility.Visible : Visibility.Collapsed;
            LauncherLog.Write("backdrop",
                $"curtain {source}: {(hold ? "接管" : "交还")}（无动画）opacity={BackdropCurtain.Opacity:0.###} " +
                $"controller={DescribeBackdrop()}");
            return;
        }

        double from = BackdropCurtain.Opacity;
        double to = hold ? 1 : 0;
        int durationMs = hold ? 160 : 240;
        var animation = new DoubleAnimation
        {
            From = from,
            To = to,
            Duration = new Duration(TimeSpan.FromMilliseconds(durationMs))
        };
        Storyboard.SetTarget(animation, BackdropCurtain);
        Storyboard.SetTargetProperty(animation, nameof(UIElement.Opacity));

        var storyboard = new Storyboard();
        storyboard.Children.Add(animation);
        storyboard.Completed += (_, _) =>
        {
            if (!ReferenceEquals(_curtainStoryboard, storyboard))
                return;
            _curtainStoryboard = null;
            BackdropCurtain.Opacity = to;
            if (!hold)
                BackdropCurtain.Visibility = Visibility.Collapsed;
            LauncherLog.Write("backdrop",
                $"curtain {source}: {(hold ? "接管" : "交还")}动画完成 opacity={BackdropCurtain.Opacity:0.###} " +
                $"controller={DescribeBackdrop()}");
        };

        _curtainStoryboard?.Stop();
        _curtainStoryboard = storyboard;
        BackdropCurtain.Visibility = Visibility.Visible;
        storyboard.Begin();
        LauncherLog.Write("backdrop",
            $"curtain {source}: {(hold ? "接管" : "交还")} opacity={from:0.###}→{to:0.###} {durationMs}ms " +
            $"controller={DescribeBackdrop()} stageBrush={LauncherPaneDiagnostics.DescribeBrush(Stage.Background)}");
    }

    /// <summary>材质控制器的当前身份，日志里用来区分「云母 / 亚克力 / 纯色」三条时间线。</summary>
    private string DescribeBackdrop() => _backdropController switch
    {
        MicaController mica => $"Mica(kind={mica.Kind})",
        DesktopAcrylicController acrylic => $"Acrylic(kind={acrylic.Kind})",
        null => "none",
        var other => other.GetType().Name
    };

    /// <summary>窗口背景这一层的快照：谁在画、材质是什么、覆盖层各是什么状态。</summary>
    private void LogBackdropSurface(string stage) =>
        LauncherLog.Write("backdrop",
            $"surface {stage}: material={_appliedMaterial} controller={DescribeBackdrop()} " +
            $"root={LauncherPaneDiagnostics.DescribeBrush(Root.Background)} " +
            $"stage={LauncherPaneDiagnostics.DescribeBrush(Stage.Background)} " +
            $"curtain={(_curtainHolding ? "hold" : "release")}/{BackdropCurtain.Opacity:0.###}/{BackdropCurtain.Visibility} " +
            $"overlays[settings={PreferencesPane.Visibility} repo={RepositoryPickerPanel.Visibility} " +
            $"params={ParamsFlyout.Visibility} console={ConsolePane.Visibility}]");

    private void ApplyStageAppearance()
    {
        var configured = _configuration.Background.Color;
        bool hasColor = !_highContrast && !string.Equals(configured, "#FFF7FA", StringComparison.OrdinalIgnoreCase) &&
            LauncherPalette.TryParseColor(configured, out _);
        var baseColor = _palette.Background;
        if (hasColor && LauncherPalette.TryParseColor(configured, out var color))
        {
            // Keep the operator's hue while maintaining contrast with launcher text.
            baseColor = LauncherPalette.Mix(_palette.Background, color, _palette.IsDark ? 0.22 : 0.4);
        }

        Stage.Background = !hasColor ? null : new SolidColorBrush(_backdropController is null ? baseColor
            : LauncherPalette.WithAlpha(baseColor, 145));
        // Operator-supplied media and OS contrast settings take precedence over the default artwork.
        bool showImage = !_highContrast && BackdropImage.Source is not null;
        BackdropLayer.Visibility = showImage ? Visibility.Visible : Visibility.Collapsed;
        // 极速档的材质生效值是纯色，背景也要跟着变成纯色：不铺渐变底图。
        // 完整档保留原来的渐变熏陶底图（就是那层随主题色走的背景）。
        bool speedEffects = _appearance.MotionEffects == AppearanceMotionEffects.Speed;
        bool showArtwork = !speedEffects && !_highContrast && !showImage && !hasColor &&
            _appearance.EffectiveMaterial == AppearanceMaterial.Solid;
        BrandArtwork.Visibility = showArtwork ? Visibility.Visible : Visibility.Collapsed;
        if (speedEffects)
            Stage.Background = new SolidColorBrush(_palette.Background);
        if (showArtwork)
        {
            BrandArtwork.Background = VerticalGradient(
                LauncherPalette.Mix(_palette.Background, _palette.Line, 0.40),
                LauncherPalette.Mix(_palette.Background, _palette.Accent, _palette.IsDark ? 0.16 : 0.06));
        }
        UpdateSettingsRailSurface();
    }

    private static LinearGradientBrush VerticalGradient(Color top, Color bottom)
    {
        var brush = new LinearGradientBrush { StartPoint = new(0, 0), EndPoint = new(0, 1) };
        brush.GradientStops.Add(new GradientStop { Color = top, Offset = 0 });
        brush.GradientStops.Add(new GradientStop { Color = bottom, Offset = 1 });
        return brush;
    }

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
