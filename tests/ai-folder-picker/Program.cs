using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace LauncherVI;

internal static class LauncherAppearanceFile
{
    public static string FilePath() => throw new InvalidOperationException("Unexpected theme history access.");
}

internal static class Program
{
    private static nint owner;
    private static string title = "";
    private static bool cancel, dispatched;
    private static readonly TimerProc Drive = OnTimer;
    private static readonly EnumProc Check = Visit;
    private static int result = 1;

    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Length == 1)
        {
            var name = new StringBuilder(128);
            if (!GetUserObjectInformation(GetThreadDesktop(GetCurrentThreadId()), 2, name, 256, out _) ||
                !args[0].StartsWith("FolderChecks-") || name.ToString() != args[0]) return 1;
            Run();
            return result;
        }
        // Let Windows attach the child before the CLR creates the first STA window.
        string desktopName = "FolderChecks-" + Guid.NewGuid().ToString("N");
        nint desktop = CreateDesktop(desktopName, 0, 0, 0, 0xC3, 0);
        if (desktop == 0) return 1;
        try
        {
            var info = new Startup { Size = Marshal.SizeOf<Startup>(), Desktop = desktopName };
            string host = Environment.ProcessPath!;
            var cmd = new StringBuilder($"\"{host}\" exec \"{typeof(Program).Assembly.Location}\" {desktopName}");
            if (!CreateProcess(host, cmd, 0, 0, false, 0, 0, null, ref info, out var child)) return 1;
            CloseHandle(child.Thread);
            try
            {
                if (WaitForSingleObject(child.Process, 24000) != 0)
                {
                    TerminateProcess(child.Process, 1);
                    WaitForSingleObject(child.Process, 3000);
                    Console.Error.WriteLine("Private desktop dialog timeout");
                    return 1;
                }
                return GetExitCodeProcess(child.Process, out int code) ? code : 1;
            }
            finally { CloseHandle(child.Process); }
        }
        finally { CloseDesktop(desktop); }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Startup
    {
        internal int Size;
        internal string? Reserved, Desktop, Title;
        internal uint X, Y, Width, Height, Columns, Rows, Fill, Flags;
        internal ushort Show, Padding;
        internal nint Reserved2, Input, Output, Error;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct Child { internal nint Process, Thread; internal uint Pid, Tid; }
    [DllImport("kernel32", CharSet = CharSet.Unicode)] private static extern bool CreateProcess(string path, StringBuilder command, nint processAttributes, nint threadAttributes, bool inherit, uint flags, nint env, string? cwd, ref Startup info, out Child child);
    [DllImport("kernel32")] private static extern bool GetExitCodeProcess(nint process, out int code);
    [DllImport("kernel32")] private static extern bool TerminateProcess(nint process, int code);
    [DllImport("kernel32")] private static extern uint WaitForSingleObject(nint handle, uint timeout);
    [DllImport("kernel32")] private static extern bool CloseHandle(nint handle);
    [DllImport("user32")] private static extern bool CloseDesktop(nint desktop);
    [DllImport("user32")] private static extern nint GetThreadDesktop(uint thread);
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern bool GetUserObjectInformation(nint obj, int index, StringBuilder name, int length, out int needed);

    private static void Run()
    {
        try
        {
            string tmp = Path.GetFullPath(Environment.GetEnvironmentVariable("GTAVI_TMP")!);
            if (!Directory.GetCurrentDirectory().Equals(Path.Combine(tmp, "folder-checks"), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException();
            owner = CreateWindowEx(0, "STATIC", "", 0, 0, 0, 0, 0, 0, 0, 0, 0);
            if (owner == 0) throw new Win32Exception();
            try
            {
                Test("saves", "从文件夹导入");
                Test("mods", "检查这些本地 Mod？");
                Test("migration", "启动器数据位置");
                result = 0;
            }
            finally { DestroyWindow(owner); }
        }
        catch (Exception ex)
        {
            if (ex is Win32Exception e) Console.Error.WriteLine($"{e.Message} {e.NativeErrorCode}");
            Console.Error.WriteLine($"FAIL {ex.GetType().Name} HRESULT={ex.HResult:X8}");
        }
    }

    private static void Test(string feature, string caption)
    {
        title = caption;
        foreach (bool dismiss in new[] { false, true })
        {
            cancel = dismiss;
            dispatched = false;
            string folder = Directory.CreateDirectory($"{feature} 合成数据 {dismiss}").FullName;
            string? path;
            nuint timer = SetTimer(0, 0, 250, Drive);
            if (timer == 0) throw new Win32Exception();
            try
            {
                path = LauncherPluginFileDialog.Show(owner, PluginPathKind.Folder, title, "", [],
                    privateSelection: true, initialFolder: folder);
            }
            finally { KillTimer(0, timer); }
            if (!dispatched || (dismiss ? path != null : !string.Equals(folder, path, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException();
            Console.WriteLine($"PASS {feature} {(dismiss ? "cancel" : "select")}");
        }
    }

    private static void OnTimer(nint hwnd, uint message, nuint id, uint time)
    {
        if (!dispatched) EnumThreadWindows(GetCurrentThreadId(), Check, 0);
    }

    private static bool Visit(nint hwnd, nint data)
    {
        if (!IsWindowVisible(hwnd) || GetWindow(hwnd, 4) != owner ||
            GetWindowThreadProcessId(hwnd, out uint pid) != GetCurrentThreadId() || pid != Environment.ProcessId)
            return true;
        var text = new StringBuilder(128);
        GetClassName(hwnd, text, text.Capacity);
        if (text.ToString() != "#32770") return true;
        GetWindowText(hwnd, text, text.Capacity);
        if (text.ToString() != title) return true;
        int command = cancel ? 2 : 1;
        nint button = GetDlgItem(hwnd, command);
        if (button == 0 || !IsWindowEnabled(button)) return true;
        dispatched = PostMessage(hwnd, 0x111, command, button); // WM_COMMAND, BN_CLICKED
        return false;
    }

    private delegate void TimerProc(nint hwnd, uint message, nuint id, uint time);
    private delegate bool EnumProc(nint hwnd, nint data);
    [DllImport("kernel32")] private static extern uint GetCurrentThreadId();
    [DllImport("user32", CharSet = CharSet.Unicode, SetLastError = true)] private static extern nint CreateDesktop(string name, nint device, nint mode, uint flags, uint access, nint security);
    [DllImport("user32", CharSet = CharSet.Unicode, SetLastError = true)] private static extern nint CreateWindowEx(uint ex, string cls, string text, uint style, int x, int y, int w, int h, nint parent, nint menu, nint instance, nint param);
    [DllImport("user32")] private static extern bool DestroyWindow(nint hwnd);
    [DllImport("user32", SetLastError = true)] private static extern nuint SetTimer(nint hwnd, nuint id, uint ms, TimerProc proc);
    [DllImport("user32")] private static extern bool KillTimer(nint hwnd, nuint id);
    [DllImport("user32")] private static extern bool EnumThreadWindows(uint thread, EnumProc proc, nint data);
    [DllImport("user32")] private static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32")] private static extern bool IsWindowEnabled(nint hwnd);
    [DllImport("user32")] private static extern nint GetWindow(nint hwnd, uint cmd);
    [DllImport("user32")] private static extern uint GetWindowThreadProcessId(nint hwnd, out uint pid);
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern int GetClassName(nint hwnd, StringBuilder name, int length);
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern int GetWindowText(nint hwnd, StringBuilder text, int length);
    [DllImport("user32")] private static extern nint GetDlgItem(nint hwnd, int id);
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern bool PostMessage(nint hwnd, uint msg, nint wParam, nint lParam);
}
