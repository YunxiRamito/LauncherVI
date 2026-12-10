using System;
using System.Runtime.InteropServices;

namespace LauncherVI;

/// <summary>
/// 任务栏通知区图标。WinUI 3 没有内置 NotifyIcon，这里直接走 Shell_NotifyIcon：
/// 一个永不显示的隐藏窗口收托盘消息，右键弹系统菜单，左键双击回到主窗口。
/// </summary>
internal sealed class LauncherTrayIcon : IDisposable
{
    /// <summary>隐藏窗口的类名。诊断脚本靠 <c>FindWindow</c> 拿它手动投 WM_COMMAND 做端到端验证。</summary>
    internal const string HostClassName = "LauncherVITrayMessageWindow";

    internal const int CommandShow = 1;
    internal const int CommandHide = 2;
    internal const int CommandExit = 3;

    private const int WM_DESTROY = 0x0002;
    private const int WM_COMMAND = 0x0111;
    private const int WM_NULL = 0x0000;
    private const int WM_CONTEXTMENU = 0x007B;
    private const int WM_LBUTTONUP = 0x0202;
    private const int WM_LBUTTONDBLCLK = 0x0203;
    private const int WM_RBUTTONUP = 0x0205;
    private const int NIN_SELECT = 0x0400;             // NOTIFYICON_VERSION_4 的“选中”
    private const int NIN_KEYSELECT = 0x0401;
    private const uint WM_TRAY = 0x8000 + 1;           // WM_APP + 1
    private const int NOTIFYICON_VERSION_4 = 4;
    private const int NIM_ADD = 0x0;
    private const int NIM_MODIFY = 0x1;
    private const int NIM_DELETE = 0x2;
    private const int NIM_SETVERSION = 0x4;
    private const int NIF_MESSAGE = 0x01;
    private const int NIF_ICON = 0x02;
    private const int NIF_TIP = 0x04;
    private const int NIF_INFO = 0x10;
    private const int NIF_SHOWTIP = 0x80;
    private const int NIIF_INFO = 0x1;
    private const uint IMAGE_ICON = 1;
    private const uint LR_LOADFROMFILE = 0x10;
    private const uint LR_DEFAULTSIZE = 0x40;
    private const uint MF_STRING = 0x0;
    private const uint MF_SEPARATOR = 0x800;
    private const uint TPM_RIGHTBUTTON = 0x02;
    private const uint TPM_LEFTALIGN = 0x0;
    private const uint TPM_BOTTOMALIGN = 0x20;
    private const int WS_POPUP = unchecked((int)0x80000000);
    private const int WS_EX_TOOLWINDOW = 0x00000080;

    private readonly Action _onShow;
    private readonly Action _onHide;
    private readonly Action _onExit;
    private readonly string _tip;
    private readonly WndProcDelegate _wndProc;   // 必须字段持有，否则 GC 后回调地址失效

    private ushort _classAtom;
    private nint _hwnd;
    private nint _icon;
    private bool _iconOwned;
    private bool _added;
    private bool _disposed;

    internal LauncherTrayIcon(string iconPath, string tip, Action onShow, Action onHide, Action onExit)
    {
        _tip = string.IsNullOrWhiteSpace(tip) ? "Launcher VI" : tip;
        _onShow = onShow;
        _onHide = onHide;
        _onExit = onExit;
        _wndProc = WindowProc;

        _classAtom = RegisterHostClass();
        if (_classAtom == 0)
            throw new InvalidOperationException($"RegisterClassEx 失败：{Marshal.GetLastWin32Error()}");

        nint module = GetModuleHandle(null);
        _hwnd = CreateWindowEx(WS_EX_TOOLWINDOW, HostClassName, HostClassName, WS_POPUP,
            0, 0, 0, 0, 0, 0, module, 0);
        if (_hwnd == 0)
        {
            ushort atom = _classAtom;
            UnregisterClass(HostClassName, module);
            _classAtom = 0;
            throw new InvalidOperationException($"CreateWindowEx 失败：{Marshal.GetLastWin32Error()}");
        }

        _icon = LoadImage(0, iconPath, IMAGE_ICON, 0, 0, LR_LOADFROMFILE | LR_DEFAULTSIZE);
        _iconOwned = _icon != 0;
        if (_icon == 0)
            _icon = LoadIcon(0, (nint)32512);   // IDI_APPLICATION，图标文件丢了也不至于没图标

        AddIcon();
    }

    /// <summary>Shell 是否接受了 NIM_ADD。失败通常是 explorer 重启期间，图标没进通知区。</summary>
    internal bool IsAttached => _added;

    /// <summary>托盘气泡提示。只在第一次收到“关闭/最小化到托盘”时用。</summary>
    internal void Notify(string title, string message)
    {
        if (_disposed || !_added)
            return;

        var data = NewData();
        data.uFlags = NIF_INFO;
        data.szInfoTitle = Truncate(title, 63);
        data.szInfo = Truncate(message, 255);
        data.dwInfoFlags = NIIF_INFO;
        Shell_NotifyIcon(NIM_MODIFY, ref data);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        if (_added)
        {
            var data = NewData();
            Shell_NotifyIcon(NIM_DELETE, ref data);
            _added = false;
        }

        if (_hwnd != 0)
        {
            DestroyWindow(_hwnd);
            _hwnd = 0;
        }

        if (_classAtom != 0)
        {
            UnregisterClass(HostClassName, GetModuleHandle(null));
            _classAtom = 0;
        }

        if (_iconOwned && _icon != 0)
            DestroyIcon(_icon);
        _icon = 0;
    }

    private void AddIcon()
    {
        var data = NewData();
        data.uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP | NIF_SHOWTIP;
        data.uCallbackMessage = (int)WM_TRAY;
        data.hIcon = _icon;
        data.szTip = Truncate(_tip, 127);
        if (!Shell_NotifyIcon(NIM_ADD, ref data))
            return;

        _added = true;

        // NIM_SETVERSION 之后 uCallbackMessage 的回参才带事件码；不设的话只能收到老式 WM_*。
        var version = NewData();
        version.uVersion = NOTIFYICON_VERSION_4;
        Shell_NotifyIcon(NIM_SETVERSION, ref version);
    }

    private NOTIFYICONDATAW NewData()
    {
        var data = new NOTIFYICONDATAW
        {
            cbSize = Marshal.SizeOf<NOTIFYICONDATAW>(),
            hWnd = _hwnd,
            uID = 1,
            szTip = string.Empty,
            szInfo = string.Empty,
            szInfoTitle = string.Empty,
        };
        return data;
    }

    private static string Truncate(string value, int max)
    {
        if (string.IsNullOrEmpty(value) || value.Length <= max)
            return value ?? string.Empty;
        return value[..max];
    }

    private nint WindowProc(nint hwnd, uint message, nint wParam, nint lParam)
    {
        switch ((int)message)
        {
            case (int)WM_TRAY:
            {
                // NOTIFYICON_VERSION_4：lParam 低字是事件码，wParam 低字是图标 id。
                int code = (short)(lParam & 0xFFFF);
                switch (code)
                {
                    case WM_LBUTTONUP:
                    case NIN_SELECT:
                    case NIN_KEYSELECT:
                    case WM_LBUTTONDBLCLK:
                        _onShow();
                        return 0;
                    case WM_CONTEXTMENU:
                    case WM_RBUTTONUP:
                        ShowMenu();
                        return 0;
                }
                return 0;
            }
            case WM_COMMAND:
            {
                switch ((int)(wParam & 0xFFFF))
                {
                    case CommandShow:
                        _onShow();
                        return 0;
                    case CommandHide:
                        _onHide();
                        return 0;
                    case CommandExit:
                        _onExit();
                        return 0;
                }
                return 0;
            }
            case WM_DESTROY:
                _hwnd = 0;
                return 0;
        }

        return DefWindowProc(hwnd, message, wParam, lParam);
    }

    private void ShowMenu()
    {
        if (_hwnd == 0)
            return;

        nint menu = CreatePopupMenu();
        if (menu == 0)
            return;

        try
        {
            AppendMenu(menu, MF_STRING, CommandShow, "显示主窗口");
            AppendMenu(menu, MF_STRING, CommandHide, "隐藏到托盘");
            AppendMenu(menu, MF_SEPARATOR, 0, string.Empty);
            AppendMenu(menu, MF_STRING, CommandExit, "退出程序");

            if (!GetCursorPos(out var point))
                point = default;

            // 弹菜单前必须抢前台，否则点外面菜单不会消失（老 Win32 的老毛病）。
            SetForegroundWindow(_hwnd);
            int command = TrackPopupMenu(menu, TPM_RIGHTBUTTON | TPM_LEFTALIGN | TPM_BOTTOMALIGN,
                point.X, point.Y, 0, _hwnd, 0);
            PostMessage(_hwnd, WM_NULL, 0, 0);

            switch (command)
            {
                case CommandShow:
                    _onShow();
                    break;
                case CommandHide:
                    _onHide();
                    break;
                case CommandExit:
                    _onExit();
                    break;
            }
        }
        finally
        {
            DestroyMenu(menu);
        }
    }

    private ushort RegisterHostClass()
    {
        nint module = GetModuleHandle(null);
        var wc = new WNDCLASSEXW
        {
            cbSize = Marshal.SizeOf<WNDCLASSEXW>(),
            style = 0,
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
            hInstance = module,
            lpszClassName = HostClassName,
        };

        // 类可能已经注册过（同进程只创建一个托盘图标，这里只是防御）。
        ushort atom = RegisterClassEx(ref wc);
        return atom;
    }

    private delegate nint WndProcDelegate(nint hwnd, uint message, nint wParam, nint lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEXW
    {
        public int cbSize;
        public uint style;
        public nint lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public nint hInstance;
        public nint hIcon;
        public nint hCursor;
        public nint hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public nint hIconSm;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATAW
    {
        public int cbSize;
        public nint hWnd;
        public int uID;
        public int uFlags;
        public int uCallbackMessage;
        public nint hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
        public int dwState;
        public int dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
        public int uVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
        public int dwInfoFlags;
        public Guid guidItem;
        public nint hBalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassEx(ref WNDCLASSEXW wndClass);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool UnregisterClass(string className, nint instance);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowEx(int exStyle, string className, string windowName,
        int style, int x, int y, int width, int height, nint parent, nint menu, nint instance, nint param);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyWindow(nint hwnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint DefWindowProc(nint hwnd, uint message, nint wParam, nint lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint LoadImage(nint instance, string name, uint type, int cx, int cy, uint load);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint LoadIcon(nint instance, nint name);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(nint icon);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool AppendMenu(nint menu, uint flags, int id, string text);

    [DllImport("user32.dll")]
    private static extern bool DestroyMenu(nint menu);

    [DllImport("user32.dll")]
    private static extern int TrackPopupMenu(nint menu, uint flags, int x, int y, int reserved, nint hwnd, nint rect);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT point);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(nint hwnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool PostMessage(nint hwnd, uint message, nint wParam, nint lParam);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Shell_NotifyIcon(int message, ref NOTIFYICONDATAW data);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern nint GetModuleHandle(string? name);
}
