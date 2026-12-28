using System.IO;
using System.Runtime.InteropServices;

namespace LauncherVI;

/// <summary>Owns only the two HICONs created from the active skin, never the window's original icons.</summary>
internal sealed class SkinWindowIcon : IDisposable
{
    private const uint SetIcon = 0x0080;
    private readonly nint _window;
    private readonly nint _previousLarge;
    private readonly nint _previousSmall;
    private readonly nint _small;

    internal nint Large { get; private set; }

    internal SkinWindowIcon(nint window, byte[] png)
    {
        if (window == 0) throw new ArgumentException("Missing window.", nameof(window));
        _window = window;
        int dpi = (int)Math.Clamp(GetDpiForWindow(window), 96u, 768u);
        Large = Create(png, 32 * dpi / 96);
        _small = Create(png, 16 * dpi / 96);
        if (Large == 0 || _small == 0)
        {
            if (Large != 0) DestroyIcon(Large);
            if (_small != 0) DestroyIcon(_small);
            throw new InvalidDataException("Unable to load launcher icon.");
        }
        _previousLarge = SendMessageW(window, SetIcon, 1, Large);
        _previousSmall = SendMessageW(window, SetIcon, 0, _small);
    }

    private static nint Create(byte[] bytes, int size) =>
        CreateIconFromResourceEx(bytes, (uint)bytes.Length, true, 0x00030000, size, size, 0);

    public void Dispose()
    {
        if (Large == 0) return;
        if (IsWindow(_window))
        {
            SendMessageW(_window, SetIcon, 1, _previousLarge);
            SendMessageW(_window, SetIcon, 0, _previousSmall);
        }
        DestroyIcon(Large);
        DestroyIcon(_small);
        Large = 0;
    }

    [DllImport("user32.dll")]
    private static extern nint CreateIconFromResourceEx(byte[] data, uint length, bool isIcon,
        uint version, int width, int height, uint flags);
    [DllImport("user32.dll")]
    private static extern nint SendMessageW(nint window, uint message, nuint type, nint icon);
    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(nint icon);
    [DllImport("user32.dll")]
    private static extern bool IsWindow(nint window);
    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint window);
}
