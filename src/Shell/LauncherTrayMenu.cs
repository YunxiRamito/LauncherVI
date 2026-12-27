using System;
using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using Windows.UI;
using WinRT.Interop;

namespace LauncherVI;

/// <summary>
/// 托盘右键菜单。Win32 的 <c>TrackPopupMenu</c> 用的是系统菜单外观，圆角、亚克力、字号都和
/// 启动器对不上，所以这里用一个无标题栏的 WinUI 窗口当弹出菜单：定位到光标处、DWM 圆角、
/// 跟随启动器深浅色，条目样式与主界面菜单一致。
/// </summary>
internal sealed class LauncherTrayMenu : IDisposable
{
    private const int DwmWindowCornerPreference = 33;
    private const int DwmWindowCornerRound = 2;

    private const int MenuWidth = 208;
    private const int ItemHeight = 38;
    private const int MenuPadding = 6;

    /// <summary>必须和 DWM 的窗口圆角一致（DWMWCP_ROUND = 8），否则窗口背景会在四角露出白边。</summary>
    private const int WindowCornerRadius = 8;

    private const int DwmWindowBorderColor = 34;
    private const uint DwmColorNone = 0xFFFFFFFE;

    private const int DwmUseImmersiveDarkMode = 20;
    private const int DwmNcRenderingPolicy = 2;
    private const int DwmNcRenderingDisabled = 1;

    private const int GwlStyle = -16;
    private const int GwlExStyle = -20;
    private const long WsCaption = 0x00C00000;
    private const long WsThickFrame = 0x00040000;
    private const long WsSysMenu = 0x00080000;
    private const long WsMinimizeBox = 0x00020000;
    private const long WsMaximizeBox = 0x00010000;
    private const long WsExWindowEdge = 0x00000100;
    private const long WsExClientEdge = 0x00000200;
    private const long WsExStaticEdge = 0x00020000;
    private const long WsExToolWindow = 0x00000080;
    private const long WsExAppWindow = 0x00040000;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpFrameChanged = 0x0020;

    /// <summary>主项图标：默认是「启动」，运行中由调用方改成停止字形。</summary>
    private const string PrimaryGlyph = "\uE768";
    private const int MenuItemCount = 4;
    private const int MenuItemSpacing = 2;

    /// <summary>窗口高度要把条目间距和边框算进去，否则最后一项会被裁掉一截。</summary>
    private const int MenuHeight = (ItemHeight * MenuItemCount) + (MenuItemSpacing * (MenuItemCount - 1))
                                   + (MenuPadding * 2) + 2;

    private readonly Window _window = new();
    private readonly AppWindow _appWindow;
    private readonly nint _hwnd;
    private readonly Action _onPrimary;
    private readonly Action _onOpen;
    private readonly Action _onSettings;
    private readonly Action _onExit;
    private readonly bool _isDark;
    private Button? _primaryButton;
    private DispatcherQueueTimer? _dismissTimer;
    private bool _disposed;
    private long _shownAt;

    internal bool IsDark => _isDark;

    internal LauncherTrayMenu(bool dark, string primaryText, string openText, string settingsText, string exitText,
        Action onPrimary, Action onOpen, Action onSettings, Action onExit)
    {
        _isDark = dark;
        _onPrimary = onPrimary;
        _onOpen = onOpen;
        _onSettings = onSettings;
        _onExit = onExit;

        _window.ExtendsContentIntoTitleBar = true;
        _window.Title = "Launcher VI";

        _hwnd = WindowNative.GetWindowHandle(_window);
        _appWindow = AppWindow.GetFromWindowId(Win32Interop.GetWindowIdFromWindow(_hwnd));

        if (_appWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.SetBorderAndTitleBar(false, false);
            presenter.IsResizable = false;
            presenter.IsMaximizable = false;
            presenter.IsMinimizable = false;
            presenter.IsAlwaysOnTop = true;
        }

        // AppWindow 的 SetBorderAndTitleBar 在 Win10 上并不去掉 WS_CAPTION，窗口还留着 6px 的
        // 非客户区——那圈白框就是它。这里直接把样式位撕掉，让客户区等于整个窗口。
        StripWindowFrame();

        // 非客户区不再渲染：Win10 不认 DWMWA_BORDER_COLOR，关掉 NC 绘制是唯一能彻底去掉描边的办法。
        int ncPolicy = DwmNcRenderingDisabled;
        int ncHr = DwmSetWindowAttribute(_hwnd, DwmNcRenderingPolicy, ref ncPolicy, sizeof(int));

        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
        {
            int preference = DwmWindowCornerRound;
            int cornerHr = DwmSetWindowAttribute(_hwnd, DwmWindowCornerPreference, ref preference, sizeof(int));

            uint noBorder = DwmColorNone;
            int borderHr = DwmSetWindowAttribute(_hwnd, DwmWindowBorderColor, ref noBorder, sizeof(uint));

            int darkMode = 1;
            int darkHr = DwmSetWindowAttribute(_hwnd, DwmUseImmersiveDarkMode, ref darkMode, sizeof(int));

            Engine.LauncherLog.Write("tray",
                $"托盘菜单 DWM：圆角 hr=0x{cornerHr:X8} 描边 hr=0x{borderHr:X8} 深色非客户区 hr=0x{darkHr:X8}");
        }
        else
        {
            Engine.LauncherLog.Write("tray", $"托盘菜单无边框：已撕掉标题栏样式，非客户区关闭 hr=0x{ncHr:X8}");
        }

        // 不用 SystemBackdrop：浅色主题下 DesktopAcrylicBackdrop 是白的，圆角抗锯齿处会
        // 露出一圈白边（就是外面那圈"白框"）。内容根铺不透明底色，漏出的像素也是暗色。
        _window.Content = BuildContent(dark, primaryText, openText, settingsText, exitText);
        _window.Activated += OnActivated;
    }

    /// <summary>把菜单摆到光标左上方（托盘在屏幕底部，菜单朝上弹）。</summary>
    internal void Show()
    {
        if (_disposed)
            return;

        if (!GetCursorPos(out var point))
            point = default;

        // MoveAndResize operates in physical pixels while XAML layout (MenuWidth/MenuHeight/ItemHeight)
        // is in 96-DPI DIPs. Scale by the window/monitor DPI so high-DPI screens never clip the menu.
        uint dpi = GetDpiForWindow(_hwnd);
        double scale = dpi >= 96 ? dpi / 96.0 : 1.0;
        int physWidth = (int)Math.Ceiling(MenuWidth * scale);
        int physHeight = (int)Math.Ceiling(MenuHeight * scale);
        int margin = (int)Math.Ceiling(8 * scale);

        var area = DisplayArea.GetFromPoint(new PointInt32(point.X, point.Y), DisplayAreaFallback.Primary);
        var work = area.WorkArea;
        int x = Math.Clamp(point.X - physWidth + margin, work.X, Math.Max(work.X, work.X + work.Width - physWidth));
        int y = point.Y - physHeight - margin;
        if (y < work.Y)
            y = Math.Min(point.Y + margin, Math.Max(work.Y, work.Y + work.Height - physHeight));

        _appWindow.MoveAndResize(new RectInt32(x, y, physWidth, physHeight));
        _shownAt = Environment.TickCount64;
        _window.Activate();

        // 进程在后台时 Activate 抢不到前台，点击会落空、菜单随即被判 Deactivated 收起。
        SetForegroundWindow(_hwnd);
        StartDismissWatcher();
    }

    internal void Hide()
    {
        StopDismissWatcher();
        if (!_disposed)
            _appWindow.Hide();
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        StopDismissWatcher();
        _window.Activated -= OnActivated;
        _window.Content = null;
        _appWindow.Hide();
        _window.Close();
    }

    private void OnActivated(object sender, WindowActivatedEventArgs args)
    {
        // 点菜单外面或切到别的窗口就收起，和系统菜单行为一致。
        // 刚弹出的 180ms 内忽略，否则抢前台的瞬间会被自己判成 Deactivated。
        if (args.WindowActivationState == WindowActivationState.Deactivated
            && Environment.TickCount64 - _shownAt > 180)
            Hide();
    }

    private void StartDismissWatcher()
    {
        if (_disposed)
            return;
        if (_dismissTimer is null)
        {
            var dq = DispatcherQueue.GetForCurrentThread();
            if (dq is null)
                return;
            _dismissTimer = dq.CreateTimer();
            _dismissTimer.Interval = TimeSpan.FromMilliseconds(80);
            _dismissTimer.IsRepeating = true;
            _dismissTimer.Tick += (_, _) =>
            {
                if (_disposed || !_appWindow.IsVisible)
                {
                    StopDismissWatcher();
                    return;
                }
                if (Environment.TickCount64 - _shownAt > 180 && GetForegroundWindow() != _hwnd)
                    Hide();
            };
        }
        _dismissTimer.Start();
    }

    private void StopDismissWatcher()
    {
        _dismissTimer?.Stop();
    }

    private FrameworkElement BuildContent(bool dark, string primaryText, string openText, string settingsText,
        string exitText)
    {
        var panel = new StackPanel { Spacing = MenuItemSpacing };
        _primaryButton = MenuItem("TrayLaunchButton", PrimaryGlyph, primaryText, _onPrimary);
        panel.Children.Add(MenuItem("TrayOpenButton", "\uE8A7", openText, _onOpen));
        panel.Children.Add(_primaryButton);
        panel.Children.Add(MenuItem("TraySettingsButton", "\uE713", settingsText, _onSettings));
        panel.Children.Add(MenuItem("TrayExitButton", "\uE7E8", exitText, _onExit));

        var background = dark
            ? Color.FromArgb(0xFF, 0x24, 0x1D, 0x2A)
            : Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF);
        var border = dark
            ? Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF)
            : Color.FromArgb(0x14, 0x20, 0x12, 0x24);

        var panelRoot = new Grid
        {
            // 整块窗口都铺这个底色：DWM 的圆角裁剪之外不会再有其它颜色漏出来。
            Background = new SolidColorBrush(background),
            RequestedTheme = dark ? ElementTheme.Dark : ElementTheme.Light,
        };

        panelRoot.Children.Add(new Border
        {
            Background = new SolidColorBrush(background),
            BorderBrush = new SolidColorBrush(border),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(WindowCornerRadius),
            Padding = new Thickness(MenuPadding),
            Child = panel,
        });

        return panelRoot;
    }

    private static FrameworkElement MenuItemContent(string glyph, string text)
    {
        var icon = new FontIcon
        {
            Glyph = glyph,
            FontSize = 14,
            VerticalAlignment = VerticalAlignment.Center,
        };

        var label = new TextBlock
        {
            Text = text,
            FontSize = 14,
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.NoWrap,
        };

        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            VerticalAlignment = VerticalAlignment.Center,
        };
        row.Children.Add(icon);
        row.Children.Add(label);
        return row;
    }

    /// <summary>运行状态变化后换主项文案与图标（启动 ⇄ 停止）。</summary>
    internal void SetPrimary(string glyph, string text)
    {
        if (_primaryButton is null)
            return;
        _primaryButton.Content = MenuItemContent(glyph, text);
        AutomationProperties.SetName(_primaryButton, text);
    }

    private Button MenuItem(string id, string glyph, string text, Action invoke)
    {
        var button = new Button
        {
            Content = MenuItemContent(glyph, text),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            Height = ItemHeight,
            Padding = new Thickness(12, 0, 12, 0),
            Background = new SolidColorBrush(Colors.Transparent),
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(8),
            // 托盘菜单是鼠标操作，系统那个蓝色焦点框套在整块菜单外面很难看。
            UseSystemFocusVisuals = false,
        };

        AutomationProperties.SetAutomationId(button, id);
        AutomationProperties.SetName(button, text);
        var hover = new SolidColorBrush(Color.FromArgb(0x24, 0xC4, 0x1E, 0x6B));
        var none = new SolidColorBrush(Colors.Transparent);
        button.PointerEntered += (_, _) => button.Background = hover;
        button.PointerExited += (_, _) => button.Background = none;
        button.Click += (_, _) =>
        {
            Hide();
            invoke();
        };

        return button;
    }

    /// <summary>
    /// 撕掉窗口的标题栏 / 可缩放边框样式。Win10 上 <c>AppWindow.SetBorderAndTitleBar(false,false)</c>
    /// 不会清 WS_CAPTION，窗口仍留 6px 非客户区，那圈白框就是这块被 DWM 画出来的边框。
    /// </summary>
    private void StripWindowFrame()
    {
        long style = GetWindowLongPtr(_hwnd, GwlStyle).ToInt64();
        style &= ~(WsCaption | WsThickFrame | WsSysMenu | WsMinimizeBox | WsMaximizeBox);
        _ = SetWindowLongPtr(_hwnd, GwlStyle, (nint)style);

        long exStyle = GetWindowLongPtr(_hwnd, GwlExStyle).ToInt64();
        // 首次显示前隐藏任务栏和 Alt+Tab 入口，兼容不支持 IsShownInSwitchers 的系统。
        exStyle &= ~(WsExWindowEdge | WsExClientEdge | WsExStaticEdge | WsExAppWindow);
        exStyle |= WsExToolWindow;
        _ = SetWindowLongPtr(_hwnd, GwlExStyle, (nint)exStyle);

        _ = SetWindowPos(_hwnd, 0, 0, 0, 0, 0,
            SwpNoMove | SwpNoSize | SwpNoZOrder | SwpNoActivate | SwpFrameChanged);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT point);

    [DllImport("user32.dll")]
    private static extern nint GetWindowLongPtr(nint hwnd, int index);

    [DllImport("user32.dll")]
    private static extern nint SetWindowLongPtr(nint hwnd, int index, nint value);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(nint hwnd, nint insertAfter, int x, int y, int width, int height,
        uint flags);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint hwnd, int attribute, ref int value, int valueSize);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint hwnd, int attribute, ref uint value, int valueSize);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(nint hwnd);

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint hwnd);
}
