namespace LauncherVI;

using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics;
using Windows.Graphics.Imaging;
using Windows.Security.Cryptography;

/// <summary>
/// 崩溃弹窗那两个窗口（真弹窗 + 截图诱饵）共用的 Win32 调用。
/// <para>
/// 全部自己声明，不借道 WinForms / System.Drawing：启动器里没有这两套依赖，
/// 加进来只为截一张图不值得。
/// </para>
/// </summary>
internal static class LauncherCrashWindowInterop
{
    /// <summary>正常参与截图。</summary>
    internal const uint DisplayAffinityNone = 0x00;

    /// <summary>Win10 1903+：窗口不进截图，截图里显示它背后的内容。</summary>
    internal const uint DisplayAffinityExcludeFromCapture = 0x11;

    private const int GwlExStyle = -20;

    private const long WsExTransparent = 0x00000020;
    private const long WsExToolWindow = 0x00000080;
    private const long WsExAppWindow = 0x00040000;
    private const long WsExNoActivate = 0x08000000;

    private const uint SwpNoActivate = 0x0010;

    internal static nint HandleOf(Window window)
    {
        try
        {
            return Win32Interop.GetWindowFromWindowId(window.AppWindow.Id);
        }
        catch (Exception error) when (error is COMException or InvalidOperationException)
        {
            return 0;
        }
    }


    /// <summary>主窗口客户区的屏幕矩形（物理像素）：诱饵要盖的是这块。</summary>
    internal static bool TryGetClientRectOnScreen(nint hwnd, out RectInt32 rect)
    {
        rect = default;
        if (hwnd == 0 || !GetClientRect(hwnd, out NativeRect client))
            return false;
        var origin = new NativePoint { X = client.Left, Y = client.Top };
        if (!ClientToScreen(hwnd, ref origin))
            return false;
        rect = new RectInt32(origin.X, origin.Y, client.Right - client.Left, client.Bottom - client.Top);
        return rect.Width > 0 && rect.Height > 0;
    }

    internal static bool ExcludeFromCapture(nint hwnd, out int error)
    {
        error = 0;
        if (hwnd == 0 || SetWindowDisplayAffinity(hwnd, DisplayAffinityExcludeFromCapture))
            return hwnd != 0;
        error = Marshal.GetLastWin32Error();
        return false;
    }

    /// <summary>恢复成正常参与截图；窗口已经销毁时失败也无所谓（affinity 随窗口一起没了）。</summary>
    internal static void RestoreCapture(nint hwnd)
    {
        if (hwnd == 0)
            return;
        if (!SetWindowDisplayAffinity(hwnd, DisplayAffinityNone))
            Engine.LauncherLog.Write("ui", $"恢复截图排除失败（Win32 {Marshal.GetLastWin32Error()}）。");
    }


    /// <summary>不可激活 / 不进 Alt+Tab / 鼠标穿透：诱饵绝不抢焦点、也绝不吃点击。</summary>
    internal static void MakeOverlay(nint hwnd)
    {
        if (hwnd == 0)
            return;
        long style = GetWindowLongPtr(hwnd, GwlExStyle).ToInt64();
        // 部分系统的 AppWindow.IsShownInSwitchers 返回 E_NOTIMPL。首次显示前直接设置工具窗口样式。
        SetWindowLongPtr(hwnd, GwlExStyle, (nint)((style & ~WsExAppWindow) | WsExNoActivate | WsExToolWindow | WsExTransparent));
    }

    /// <summary>把 <paramref name="hwnd"/> 摆到指定矩形，并塞进 <paramref name="below"/> 的正下层。</summary>
    internal static void PlaceBelow(nint hwnd, nint below, RectInt32 rect) =>
        SetWindowPos(hwnd, below, rect.X, rect.Y, rect.Width, rect.Height, SwpNoActivate);

    internal static bool IsMinimized(nint hwnd) => hwnd != 0 && IsIconic(hwnd);

    /// <summary>
    /// 把窗口客户区抓成一张位图（抓不到就返回 null）。
    /// <para>
    /// 没有 System.Drawing：BitBlt 进 DIB section，像素直接包成 <see cref="SoftwareBitmap"/>。
    /// 必须在 <see cref="ExcludeFromCapture"/> 之前调用 —— 之后这张窗口自己也进不了截图了。
    /// </para>
    /// </summary>
    internal static async Task<ImageSource?> TrySnapshotClientAreaAsync(nint hwnd)
    {
        if (!TryGetClientRectOnScreen(hwnd, out RectInt32 rect))
            return null;

        int stride = rect.Width * 4;
        var pixels = new byte[stride * rect.Height];
        var info = new BitmapInfo
        {
            Header = new BitmapInfoHeader
            {
                Size = 40,
                Width = rect.Width,
                // 负高度 = 自上而下，省一次翻转。
                Height = -rect.Height,
                Planes = 1,
                BitCount = 32,
                Compression = 0,
            },
        };

        nint screen = 0;
        nint memory = 0;
        nint bitmap = 0;
        nint previous = 0;
        try
        {
            screen = GetDC(0);
            if (screen == 0)
                return null;
            memory = CreateCompatibleDC(screen);
            if (memory == 0)
                return null;
            bitmap = CreateDIBSection(screen, ref info, 0, out nint bits, 0, 0);
            if (bitmap == 0 || bits == 0)
                return null;
            previous = SelectObject(memory, bitmap);
            if (!BitBlt(memory, 0, 0, rect.Width, rect.Height, screen, rect.X, rect.Y, SrcCopy | CaptureBlt))
                return null;
            Marshal.Copy(bits, pixels, 0, pixels.Length);
        }
        finally
        {
            if (previous != 0 && memory != 0)
                SelectObject(memory, previous);
            if (bitmap != 0)
                DeleteObject(bitmap);
            if (memory != 0)
                DeleteDC(memory);
            if (screen != 0)
                ReleaseDC(0, screen);
        }

        try
        {
            var buffer = CryptographicBuffer.CreateFromByteArray(pixels);
            using SoftwareBitmap software = SoftwareBitmap.CreateCopyFromBuffer(buffer, BitmapPixelFormat.Bgra8,
                rect.Width, rect.Height, BitmapAlphaMode.Ignore);
            var image = new SoftwareBitmapSource();
            await image.SetBitmapAsync(software);
            return image;
        }
        catch (Exception error) when (error is ArgumentException or COMException or OutOfMemoryException)
        {
            Engine.LauncherLog.Write("ui", $"诱饵底图转换失败，改用纯色底：{error.Message}");
            return null;
        }
    }

    private const uint SrcCopy = 0x00CC0020;
    private const uint CaptureBlt = 0x40000000;

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public int Size;
        public int Width;
        public int Height;
        public short Planes;
        public short BitCount;
        public int Compression;
        public int SizeImage;
        public int XPelsPerMeter;
        public int YPelsPerMeter;
        public int ColorsUsed;
        public int ColorsImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfo
    {
        public BitmapInfoHeader Header;
        public int Colors;
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint GetDC(nint hwnd);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int ReleaseDC(nint hwnd, nint dc);

    [DllImport("gdi32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern nint CreateCompatibleDC(nint dc);

    [DllImport("gdi32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteDC(nint dc);

    [DllImport("gdi32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern nint CreateDIBSection(nint dc, ref BitmapInfo info, uint usage, out nint bits,
        nint section, uint offset);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    private static extern nint SelectObject(nint dc, nint objectHandle);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(nint objectHandle);

    [DllImport("gdi32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool BitBlt(nint destination, int x, int y, int width, int height, nint source,
        int sourceX, int sourceY, uint operation);


    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowDisplayAffinity(nint hwnd, uint affinity);


    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetClientRect(nint hwnd, out NativeRect rect);

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ClientToScreen(nint hwnd, ref NativePoint point);

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(nint hwnd, nint insertAfter, int x, int y, int width, int height,
        uint flags);

    [DllImport("user32.dll", ExactSpelling = true, EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
    private static extern nint GetWindowLongPtr(nint hwnd, int index);

    [DllImport("user32.dll", ExactSpelling = true, EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    private static extern nint SetWindowLongPtr(nint hwnd, int index, nint value);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(nint hwnd);
}
