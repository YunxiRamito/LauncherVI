using System.Diagnostics;
using System.Runtime.InteropServices;
using LauncherVI;
using LauncherVI.Engine;

if (!OperatingSystem.IsWindows()) return;
if (args is ["--dialog", var mode])
{
    FakeDialog.Run(mode);
    return;
}

static void Check(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

static void WaitFor(Func<bool> ready, string message) =>
    Check(SpinWait.SpinUntil(ready, TimeSpan.FromSeconds(3)), message);

Check(CnfStartupObserver.Matches("recklessfish/cnf-v2", @"D:\Ports\CNF.EXE")
    && !CnfStartupObserver.Matches("recklessfish/CNF-Larp", "cnf.exe")
    && !CnfStartupObserver.Matches("recklessfish/cnf-v2", "other.exe"), "Restrict takeover to standalone CNF");

using var invalid = new CnfAudioPreparation(-1);
Check(invalid.Poll() is null && !invalid.Cancel(), "Invalid PID");

foreach (string scenario in new[] { "game", "foreign", "wrong-bar", "range", "hidden", "restore", "release", "timeout", "cancel", "handoff", "fallback", "observe-cancel",
    "native-cancel", "pending-cancel", "failed" })
{
    var start = new ProcessStartInfo(scenario == "foreign" ? "dotnet" : Path.Combine(AppContext.BaseDirectory, "cnf.exe"))
    {
        UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true
    };
    if (scenario == "foreign") start.ArgumentList.Add(typeof(FakeDialog).Assembly.Location);
    start.ArgumentList.Add("--dialog");
    start.ArgumentList.Add(scenario);
    using var child = Process.Start(start)!;
    try
    {
        nint hwnd = nint.Parse(child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)).Result!);
        if (scenario is "handoff" or "fallback" or "observe-cancel" or "native-cancel" or "pending-cancel" or "failed")
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
            int? last = null;
            Task nativeCancel = Task.CompletedTask;
            var observed = await CnfStartupObserver.ObserveAsync(child, (percent, cancel) =>
            {
                if (scenario == "pending-cancel" && cancel != null)
                {
                    Check(percent == null && cancel(child), "Cancel while asynchronous hide is pending");
                    return Task.FromResult(true);
                }
                if (percent is not null)
                {
                    last = percent;
                    Check(!FakeDialog.IsWindowVisible(hwnd), "Read from hidden audio dialog");
                    if (scenario == "observe-cancel")
                        Check(cancel != null && cancel(child), "Forward cancellation to this launch");
                    else if (scenario is "native-cancel" or "failed")
                    {
                        // Have the dialog handle its own Cancel after the launcher returns it.
                        nativeCancel = Task.Run(() =>
                        {
                            WaitFor(() => FakeDialog.IsWindowVisible(hwnd), "Restore before native cancellation");
                            Check(FakeDialog.PostMessageW(hwnd, 0x8003, 0, 0), "Schedule native cancellation");
                        });
                        return Task.FromResult(false);
                    }
                    else if (scenario == "handoff")
                        Check(FakeDialog.PostMessageW(hwnd, 0x8002, 0, 0), "Transition to game");
                    else
                    {
                        timeout.CancelAfter(500);
                        return Task.FromResult(false);
                    }
                }
                return Task.FromResult(true);
            }, timeout.Token);
            await nativeCancel;
            Check(scenario == "pending-cancel" ? last is null : last == 37, "Actual audio progress");
            Check(observed.Cancelled == (scenario is "observe-cancel" or "native-cancel" or "pending-cancel" or "fallback"),
                "Distinguish early failure, native cancellation and shutdown: " + scenario);
            Check(observed.Window == (scenario switch
            {
                "handoff" => StartupWindowObservation.Seen,
                "fallback" => StartupWindowObservation.Unknown,
                _ => StartupWindowObservation.ExitedBeforeWindow
            }), $"Audio is not a game window: {scenario}, observed {observed}");
            if (scenario == "fallback")
                WaitFor(() => FakeDialog.IsWindowVisible(hwnd), "Restore on presentation loss");
            continue;
        }
        using var preparation = new CnfAudioPreparation(child.Id);
        Check(!invalid.IsPreparationWindow(hwnd), "Foreign window");
        Check(preparation.IsDialog(hwnd) == (scenario != "foreign"), "Recognize other CNF dialogs");
        Check(preparation.IsPreparationWindow(hwnd) == (scenario is not ("game" or "foreign")), "Startup detection");
        Check(!preparation.Cancel(), "Cancel without ownership");
        Check(preparation.Poll() == null, "Wait for asynchronous hide");
        if (scenario is "game" or "foreign" or "wrong-bar" or "range" or "hidden")
        {
            Check(preparation.Poll() == null && !preparation.Cancel(), "Rejected window");
            Check(FakeDialog.IsWindowVisible(hwnd) == (scenario != "hidden"), "Original visibility");
            continue;
        }

        Check(preparation.Attached, "Pending asynchronous hide");
        if (scenario == "release")
        {
            preparation.Release();
            WaitFor(() => FakeDialog.IsWindowVisible(hwnd), "Release while hide is pending");
            Check(!preparation.Attached && preparation.IsPreparationWindow(hwnd) && preparation.Poll() == null,
                "Released window remains recognizable");
            continue;
        }
        WaitFor(() => preparation.Poll() == 37, "Read 379 out of 1000");
        Check(!FakeDialog.IsWindowVisible(hwnd), "Hidden after takeover");
        if (scenario == "cancel")
        {
            Check(preparation.Cancel() && !preparation.Cancel(), "One cancellation");
            Check(child.WaitForExit(3000) && child.ExitCode == 0, "IDCANCEL delivered");
            Check(preparation.Poll() is null && !preparation.Cancel(), "Exited process");
            continue;
        }
        if (scenario == "restore")
        {
            foreach (int position in new[] { 0, 900, 999, 1000 })
            {
                FakeDialog.PostMessageW(hwnd, 0x8001, position, 0);
                WaitFor(() => preparation.Poll() == position / 10, $"Progress {position}");
            }
        }
        if (scenario == "timeout")
        {
            FakeDialog.PostMessageW(hwnd, 0x8000, 0, 0);
            Check(child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(3)).Result == "busy", "Stall");
            Check(preparation.Poll() is null, "No fabricated progress on timeout");
            WaitFor(() => FakeDialog.IsWindowVisible(hwnd), "Restore after timeout");
            Check(preparation.Poll() is null, "No repeated takeover");
        }
        preparation.Dispose();
        preparation.Dispose();
        WaitFor(() => FakeDialog.IsWindowVisible(hwnd), "Restore on disposal");
        Check(!preparation.Cancel() && preparation.Poll() is null, "Disposed");
    }
    finally
    {
        if (!child.HasExited) child.Kill();
        child.WaitForExit(3000);
    }
}
Console.WriteLine("PASS CNF audio dialog detection, progress, cancellation, timeout and restoration");

static class FakeDialog
{
    // A real off-screen Win32 dialog in a child process. No game or downloaded files are involved.
    internal static void Run(string mode)
    {
        if (!InitCommonControlsEx(new[] { 8, 0x20 })) throw new InvalidOperationException();
        nint window = CreateWindowExW(0x80, "#32770", mode == "game" ? "Game" : "Preparing the game's sounds",
            0x80c00000, -32000, -32000, 200, 90, 0, 0, 0, 0);
        nint Control(string name, int id) => CreateWindowExW(0, name, "", 0x50000000, 0, 0, 100, 20, window, id, 0, 0);
        nint bar = Control(mode == "wrong-bar" ? "Static" : "msctls_progress32", 101);
        nint cancel = Control("Button", 2);
        if (window == 0 || bar == 0 || cancel == 0 || Control("Static", 100) == 0)
            throw new InvalidOperationException("Fixture creation failed");
        SendMessageW(bar, 0x406, 0, mode == "range" ? 100 : 1000);
        SendMessageW(bar, 0x402, 379, 0);
        if (mode != "hidden") ShowWindow(window, 4);
        Console.WriteLine(window);
        while (GetMessageW(out var message, 0, 0, 0) > 0)
        {
            if (message.Id == 0x111 && message.WParam == 2 && message.LParam == cancel) return;
            if (message.Id == 0x8003)
            {
                if (mode == "failed") Environment.Exit(3);
                PostMessageW(window, 0x111, 2, cancel);
            }
            if (message.Id == 0x8002)
            {
                DestroyWindow(window);
                window = CreateWindowExW(0, "Static", "Game", 0x80c00000, -32000, -32000, 200, 90, 0, 0, 0, 0);
                ShowWindow(window, 4);
                continue;
            }
            if (message.Id == 0x8001) SendMessageW(bar, 0x402, message.WParam, 0);
            if (message.Id == 0x8000)
            {
                Console.WriteLine("busy");
                Thread.Sleep(400);
            }
            DispatchMessageW(ref message);
        }
        throw new InvalidOperationException("Missing IDCANCEL");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Message
    {
        public nint Window;
        public uint Id;
        public nint WParam, LParam;
        public uint Time, X, Y, Private;
    }

    [DllImport("user32.dll")] private static extern bool DestroyWindow(nint hwnd);
    [DllImport("comctl32.dll")] private static extern bool InitCommonControlsEx(int[] config);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint CreateWindowExW(uint ex, string name, string title, uint style, int x, int y, int width,
        int height, nint parent, nint id, nint instance, nint param);
    [DllImport("user32.dll")] private static extern bool ShowWindow(nint hwnd, int command);
    [DllImport("user32.dll")] internal static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll", ExactSpelling = true)] private static extern int GetMessageW(out Message message, nint hwnd, uint min, uint max);
    [DllImport("user32.dll", ExactSpelling = true)] private static extern nint DispatchMessageW(ref Message message);
    [DllImport("user32.dll", ExactSpelling = true)] private static extern nint SendMessageW(nint hwnd, uint id, nint w, nint l);
    [DllImport("user32.dll", ExactSpelling = true)] internal static extern bool PostMessageW(nint hwnd, uint id, nint w, nint l);
}
