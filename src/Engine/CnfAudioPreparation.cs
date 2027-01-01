using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace LauncherVI.Engine;

/// <summary>One launch owns at most one CNF sound dialog. Poll, cancel and dispose on the launch worker.</summary>
internal sealed class CnfAudioPreparation : IDisposable
{
    private const string Title = "Preparing the game's sounds";
    private const uint PbmGetRange = 0x407, PbmGetPos = 0x408, WmCommand = 0x111;
    private const int IdCancel = 2, SwHide = 0, SwShowNoActivate = 4;
    private readonly int _processId;
    private readonly SafeProcessHandle? _process;
    private Dialog? _owned;
    private bool _finished;
    private bool _cancelSent;

    private readonly record struct Dialog(nint Window, nint Label, nint Bar, nint Cancel, uint Thread);

    internal CnfAudioPreparation(int processId)
    {
        if (!OperatingSystem.IsWindows() || processId <= 0 || processId == Environment.ProcessId) return;
        _processId = processId;
        // Pin this process for the session. A subsequent process reusing the PID must never be targeted.
        const uint queryLimitedInformationAndSynchronize = 0x1000 | 0x100000;
        var process = OpenProcess(queryLimitedInformationAndSynchronize, false, processId);
        int size = 32768;
        var path = new StringBuilder(size);
        if (!process.IsInvalid && QueryFullProcessImageNameW(process, 0, path, ref size) &&
            Path.GetFileName(path.ToString()).Equals("cnf.exe", StringComparison.OrdinalIgnoreCase))
            _process = process;
        else
            process.Dispose();
    }

    private bool Running => _process is { IsClosed: false } && WaitForSingleObject(_process, 0) == 258;

    internal bool IsDialog(nint hwnd) =>
        hwnd != 0 && Running && GetWindowThreadProcessId(hwnd, out int pid) != 0 &&
        pid == _processId && HasClass(hwnd, "#32770");

    // May be queried before WM_INITDIALOG has finished creating the controls.
    internal bool IsPreparationWindow(nint hwnd)
    {
        if (!IsDialog(hwnd)) return false;
        var text = new StringBuilder(Title.Length + 2);
        return GetWindowTextW(hwnd, text, text.Capacity) == Title.Length && text.ToString() == Title;
    }

    private static bool HasClass(nint hwnd, string expected)
    {
        var name = new StringBuilder(64);
        return GetClassNameW(hwnd, name, name.Capacity) > 0 && name.ToString().Equals(expected, StringComparison.OrdinalIgnoreCase);
    }

    private Dialog? Identify(nint hwnd)
    {
        if (!IsPreparationWindow(hwnd)) return null;
        uint thread = GetWindowThreadProcessId(hwnd, out int pid);
        if (pid != _processId || thread == 0) return null;

        bool Child(nint child, string name) => child != 0 &&
            GetWindowThreadProcessId(child, out int owner) == thread && owner == pid && HasClass(child, name);

        var dialog = new Dialog(hwnd, GetDlgItem(hwnd, 100), GetDlgItem(hwnd, 101), GetDlgItem(hwnd, IdCancel), thread);
        return Child(dialog.Label, "Static") && Child(dialog.Bar, "msctls_progress32") && Child(dialog.Cancel, "Button")
            ? dialog : null;
    }

    private Dialog? FindVisible()
    {
        nint hwnd = 0;
        while ((hwnd = FindWindowExW(0, hwnd, "#32770", null)) != 0)
            if (IsWindowVisible(hwnd) && Identify(hwnd) is { } dialog) return dialog;
        return null;
    }

    // Scalar PBM messages only. A timeout is not a measured zero.
    private static int? Read(nint bar, uint message, int argument = 0)
    {
        const uint blockAbortIfHungAndErrorOnExit = 1 | 2 | 0x20;
        return SendMessageTimeoutW(bar, message, argument, 0, blockAbortIfHungAndErrorOnExit, 50, out nint result) != 0
            && result is >= 0 and <= 1000 ? (int)result : null;
    }

    internal int? Poll()
    {
        if (_finished || !Running) return null;
        if ((_owned ?? FindVisible()) is not { } dialog) return null;
        if (Identify(dialog.Window) != dialog || Read(dialog.Bar, PbmGetRange, 1) != 0 ||
            Read(dialog.Bar, PbmGetRange) != 1000 || Read(dialog.Bar, PbmGetPos) is not int position ||
            Identify(dialog.Window) != dialog)
        {
            Release();
            return null;
        }

        if (_owned is null)
        {
            if (!IsWindowVisible(dialog.Window) || !ShowWindowAsync(dialog.Window, SwHide)) return null;
            _owned = dialog;
            return null; // SW_HIDE is queued. Do not report ownership until confirmed.
        }
        if (IsWindowVisible(dialog.Window))
        {
            Release();
            return null;
        }
        return position / 10;
    }

    internal bool Cancel()
    {
        if (_cancelSent || _owned is not { } dialog) return false;
        // SW_HIDE may still be queued. IDCANCEL is safe as soon as this
        // exact dialog is owned, even before Windows updates its visibility.
        if (Identify(dialog.Window) == dialog && PostMessageW(dialog.Window, WmCommand, IdCancel, dialog.Cancel))
        {
            _cancelSent = true;
            return true;
        }
        Release();
        return false;
    }

    internal bool Attached => _owned is not null;

    internal void Release()
    {
        if (_owned is not { } dialog) return;
        _owned = null;
        _finished = true;
        // Restore even when the bar timed out. Also balances a hide still queued at teardown.
        if (IsPreparationWindow(dialog.Window) && GetWindowThreadProcessId(dialog.Window, out _) == dialog.Thread)
            ShowWindowAsync(dialog.Window, SwShowNoActivate);
    }

    public void Dispose()
    {
        Release();
        _process?.Dispose();
    }

    [DllImport("kernel32.dll")] private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll")] private static extern uint WaitForSingleObject(SafeProcessHandle process, uint milliseconds);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool QueryFullProcessImageNameW(SafeProcessHandle process, uint flags, StringBuilder path, ref int length);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hwnd, out int pid);
    [DllImport("user32.dll")] private static extern nint GetDlgItem(nint hwnd, int id);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll")] private static extern bool ShowWindowAsync(nint hwnd, int command);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint FindWindowExW(nint parent, nint after, string name, string? text);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetClassNameW(nint hwnd, StringBuilder name, int length);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetWindowTextW(nint hwnd, StringBuilder text, int length);
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint SendMessageTimeoutW(nint hwnd, uint message, nint wParam, nint lParam, uint flags, uint timeout, out nint result);
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool PostMessageW(nint hwnd, uint message, nint wParam, nint lParam);
}
