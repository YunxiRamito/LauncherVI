using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using LauncherVI.Engine;

namespace LauncherVI;

// Darner's run command always calls ShowWindow for each preparation stage, even
// with redirected pipes and CREATE_NO_WINDOW. The wrapper owns these windows.
// Its game, settings and error dialogs must remain independently visible.
internal sealed class DarnerPreloadWindow : IDisposable
{
    private const string ClassName = "DarnerPreload";
    private const uint Destroy = 0x8001, Show = 0x8002, Close = 0x10;
    private readonly Process _wrapper;
    private readonly WindowEvent _callback;
    private readonly nint _hook;
    private readonly object _gate = new();
    private nint _window;
    private uint _thread;
    private bool _disposed, _closing;

    // Construct and release on the same thread with a message loop. Out-of-context
    // events are delivered on that thread and restricted to the launched process.
    internal DarnerPreloadWindow(Process wrapper)
    {
        _wrapper = wrapper;
        _callback = Changed;
        if (!Running) return;
        _hook = SetWinEventHook(Destroy, Show, 0, _callback, (uint)wrapper.Id, 0, 0);
        Poll();
    }

    private bool Running => !_disposed && OperatingSystem.IsWindows() &&
        _wrapper.Id != Environment.ProcessId && LauncherProcess.IsRunningNoPump(_wrapper);

    private uint Identify(nint window)
    {
        if (window == 0 || !Running) return 0;
        uint thread = GetWindowThreadProcessId(window, out int pid);
        if (thread == 0 || pid != _wrapper.Id) return 0;
        var name = new StringBuilder(ClassName.Length + 2);
        return GetClassNameW(window, name, name.Capacity) == ClassName.Length &&
            name.ToString() == ClassName ? thread : 0;
    }

    private void Changed(nint hook, uint kind, nint window, int category, int child, uint thread, uint time)
    {
        if (category != 0 || child != 0 || window == 0) return;
        lock (_gate)
        {
            if (_disposed) return;
            if (kind == Destroy && window == _window && thread == _thread) _window = 0;
            if (kind == Show) Take(window);
        }
    }

    private void Take(nint window)
    {
        uint thread = Identify(window);
        if (thread == 0 || !IsWindowVisible(window) || !ShowWindowAsync(window, 0)) return;
        if (_window != window) _closing = false;
        _window = window;
        _thread = thread;
    }

    // Also handle a window created before registration or a missed show event.
    internal bool Poll()
    {
        lock (_gate)
        {
            if (!Running) return false;
            if (_window != 0 && Identify(_window) != _thread) _window = 0;
            if (_window == 0)
            {
                nint candidate = 0;
                while ((candidate = FindWindowExW(0, candidate, ClassName, null)) != 0)
                {
                    Take(candidate);
                    if (_window != 0) break;
                }
            }
            return _window != 0;
        }
    }

    internal bool Cancel(int pid)
    {
        lock (_gate)
        {
            if (_closing || _window == 0 || pid != _wrapper.Id || Identify(_window) != _thread) return false;
            // The wrapper handles WM_CLOSE by stopping its compiler tree and
            // retaining resumable work. Do not close the game's own window.
            return _closing = PostMessageW(_window, Close, 0, 0);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            if (_hook != 0) UnhookWinEvent(_hook);
            if (!_closing && _window != 0 && Identify(_window) == _thread)
                ShowWindowAsync(_window, 4); // SW_SHOWNOACTIVATE if observation was interrupted
            _disposed = true;
            _window = 0;
        }
        GC.KeepAlive(_callback);
    }

    private delegate void WindowEvent(nint hook, uint kind, nint hwnd, int category, int child, uint thread, uint time);
    [DllImport("user32.dll")] private static extern nint SetWinEventHook(uint first, uint last, nint module,
        WindowEvent callback, uint pid, uint tid, uint flags);
    [DllImport("user32.dll")] private static extern bool UnhookWinEvent(nint hook);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hwnd, out int pid);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll")] private static extern bool ShowWindowAsync(nint hwnd, int show);
    [DllImport("user32.dll", ExactSpelling = true)] private static extern bool PostMessageW(nint hwnd, uint msg, nint w, nint l);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetClassNameW(nint hwnd, StringBuilder name, int length);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint FindWindowExW(nint parent, nint after, string name, string? text);
}
