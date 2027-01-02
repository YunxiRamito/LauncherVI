using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using LauncherVI;

internal static class DarnerPreloadWindowChecks
{
    // Use the same apphost image for both probes. A class name, caption or process
    // name alone must never select another launcher's preparation window.
    internal static void Run(string image, Action<bool, string> check)
    {
        using var target = new Probe(image);
        using var other = new Probe(image);
        var first = target.Read();
        var second = other.Read();
        bool ControlsVisible() => IsWindowVisible(first.Control) && IsWindowVisible(second.Control)
            && IsWindowVisible(second.Preload);
        check(IsWindowVisible(first.Preload) && ControlsVisible(), "Darner helper windows start visible off screen");

        // The WinEvent callback is delivered on the installing thread. Do not
        // await or move the message pump between construction and disposal.
        nint replacement;
        using (var windows = new DarnerPreloadWindow(target.Child))
        {
            windows.Poll();
            check(Until(() => Hidden(first.Preload)) && ControlsVisible(),
                "Darner polling hides only the matching process and window class");
            check(!windows.Cancel(other.Child.Id) && Hidden(first.Preload) && ControlsVisible(),
                "a stale cancellation cannot target a different Darner wrapper");
            check(windows.Cancel(target.Child.Id) && Until(() => !IsWindow(first.Preload)) && ControlsVisible(),
                "Darner cancellation delivers WM_CLOSE to the captured window");

            target.Child.StandardInput.WriteLine("next");
            replacement = target.Read().Preload;
            check(Until(() => Hidden(replacement)) && ControlsVisible(),
                "WinEvent catches the second Darner phase without polling");
        }
        check(Until(() => IsWindowVisible(replacement)) && ControlsVisible(),
            "disposing the Darner watcher restores a still-running preparation window");
    }

    private sealed class Probe(string image) : IDisposable
    {
        internal Process Child { get; } = Process.Start(new ProcessStartInfo(image)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            RedirectStandardOutput = true, ArgumentList = { "--darner-window-probe" },
        }) ?? throw new InvalidOperationException("Could not start Darner window probe");

        internal (nint Preload, nint Control) Read()
        {
            string? line = Child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
            if (line?.Split(' ') is not [var preload, var control])
                throw new InvalidOperationException("Missing Darner window handles");
            return (nint.Parse(preload), nint.Parse(control));
        }

        public void Dispose()
        {
            Child.StandardInput.Close();
            if (!Child.WaitForExit(3000))
            {
                Child.Kill();
                Child.WaitForExit();
            }
            Child.Dispose();
        }
    }

    private static bool Hidden(nint hwnd) => IsWindow(hwnd) && !IsWindowVisible(hwnd);

    private static bool Until(Func<bool> ready)
    {
        var timer = Stopwatch.StartNew();
        while (timer.Elapsed < TimeSpan.FromSeconds(4))
        {
            Pump();
            if (ready()) return true;
            Thread.Sleep(8);
        }
        return false;
    }

    // This process owns both windows. No input is sent to the desktop. The
    // standard window procedure destroys the preload window on WM_CLOSE.
    internal static void RunChild()
    {
        var windowClass = new WindowClass
        {
            Instance = GetModuleHandleW(null), Name = "DarnerPreload", Procedure = DefaultProcedure
        };
        if (RegisterClassW(ref windowClass) == 0) throw new Win32Exception();
        nint Create(string name)
        {
            const uint toolWindowNoActivate = 0x08000080, popup = 0x80000000;
            nint hwnd = CreateWindowExW(toolWindowNoActivate, name, "DarnerPreload", popup,
                -30000, -30000, 320, 120, 0, 0, windowClass.Instance, 0);
            if (hwnd == 0) throw new Win32Exception();
            ShowWindow(hwnd, 4); // SW_SHOWNOACTIVATE
            return hwnd;
        }
        nint control = Create("STATIC");
        var lifetime = Stopwatch.StartNew();
        do
        {
            nint preload = Create(windowClass.Name);
            Console.WriteLine($"{preload} {control}");
            var command = Task.Run(Console.ReadLine);
            while (!command.IsCompleted)
            {
                if (lifetime.Elapsed > TimeSpan.FromSeconds(30)) return;
                Pump();
                Thread.Sleep(8);
            }
            if (command.Result != "next") return;
        } while (true);
    }

    private static void Pump()
    {
        while (PeekMessageW(out var message, 0, 0, 0, 1))
            DispatchMessageW(ref message);
    }

    private delegate nint WindowProcedure(nint hwnd, uint message, nuint wParam, nint lParam);
    private static readonly WindowProcedure DefaultProcedure = DefWindowProcW;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WindowClass
    {
        internal uint Style;
        internal WindowProcedure Procedure;
        internal int ClassExtra, WindowExtra;
        internal nint Instance, Icon, Cursor, Background, Menu;
        internal string Name;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Message
    {
        internal nint Window;
        internal uint Id;
        internal nuint WParam;
        internal nint LParam;
        internal uint Time;
        internal int X, Y;
        internal uint Private;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern nint GetModuleHandleW(string? name);
    [DllImport("user32.dll", SetLastError = true)] private static extern ushort RegisterClassW(ref WindowClass value);
    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern nint CreateWindowExW(uint extendedStyle, string className, string caption, uint style,
        int x, int y, int width, int height, nint parent, nint menu, nint instance, nint param);
    [DllImport("user32.dll")] private static extern nint DefWindowProcW(nint hwnd, uint msg, nuint wParam, nint lParam);
    [DllImport("user32.dll")] private static extern bool PeekMessageW(out Message msg, nint hwnd, uint min, uint max, uint remove);
    [DllImport("user32.dll")] private static extern nint DispatchMessageW(ref Message msg);
    [DllImport("user32.dll")] private static extern bool IsWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(nint hwnd, int command);
}
