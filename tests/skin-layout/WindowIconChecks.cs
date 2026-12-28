using System.Runtime.InteropServices;

namespace LauncherVI;

internal static class WindowIconChecks
{
    // Use an existing PNG from the shipped icon and our own invisible test window.
    // No theme directory, shell registration, Explorer or installed launcher needed.
    internal static void Run(Action<bool, string> check)
    {
        using var file = new BinaryReader(File.OpenRead(Path.Combine(AppContext.BaseDirectory, "launcher-vi.ico")));
        file.BaseStream.Position = 4;
        int count = file.ReadUInt16();
        file.BaseStream.Position += 16 * (count - 1) + 8;
        int size = file.ReadInt32();
        file.BaseStream.Position = file.ReadUInt32();
        var png = file.ReadBytes(size);
        var hwnd = CreateWindowExW(0, "Static", "", 0, 0, 0, 64, 64, 0, 0, 0, 0);
        check(hwnd != 0, "icon test window");
        try
        {
            const int setIcon = 0x80, getIcon = 0x7f;
            var original = LoadIconW(0, 32512);
            check(original != 0, "system icon");
            SendMessageW(hwnd, setIcon, 1, original);
            SendMessageW(hwnd, setIcon, 0, original);
            for (int i = 0; i < 8; i++)
            {
                using (var icon = new SkinWindowIcon(hwnd, png))
                {
                    check(icon.Large != original && SendMessageW(hwnd, getIcon, 1, 0) == icon.Large, "large window icon");
                    var small = SendMessageW(hwnd, getIcon, 0, 0);
                    check(small != 0 && small != original, "small window icon");
                    if (i % 2 == 0) icon.Dispose();
                }
                check(SendMessageW(hwnd, getIcon, 1, 0) == original && SendMessageW(hwnd, getIcon, 0, 0) == original,
                    "restored both window icons");
            }
        }
        finally { DestroyWindow(hwnd); }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint CreateWindowExW(uint flags, string type, string title, int style,
        int x, int y, int w, int h, nint parent, nint menu, nint instance, nint param);
    [DllImport("user32.dll")] private static extern nint SendMessageW(nint window, uint msg, nuint key, nint value);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(nint window);
    [DllImport("user32.dll")] private static extern nint LoadIconW(nint instance, nint name);
}
