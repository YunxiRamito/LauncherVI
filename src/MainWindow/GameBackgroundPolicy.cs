using System.Runtime.InteropServices;

namespace LauncherVI;

internal enum ContentCheck { None, Workshop, All }

// Window dispatcher only. A full check already includes the workshop.
internal sealed class GameBackgroundPolicy
{
    private ContentCheck _pending;
    internal bool HasPending => _pending != ContentCheck.None;

    internal static TimeSpan OnlineInterval(bool playing, bool hidden, bool flyoutOpen) =>
        TimeSpan.FromSeconds((playing, hidden, flyoutOpen) switch
        {
            (true, true, _) => 60,
            (_, false, true) => 1,
            (true, _, _) or (_, true, _) => 15,
            _ => 5,
        });

    internal void Defer(ContentCheck check)
    {
        if (_pending == ContentCheck.None || check == ContentCheck.All)
            _pending = check;
    }

    internal void Clear() => _pending = ContentCheck.None;

    internal ContentCheck Take(bool busy, bool enabled)
    {
        if (!enabled) Clear();
        if (busy) return ContentCheck.None;
        var check = _pending;
        Clear();
        return check;
    }
}

// Only the hidden window's dispatcher opts in. Leave the game, log readers,
// frame collector and the process priority class alone.
internal sealed class WindowEcoQoS
{
    private const int ThreadPowerThrottling = 3;
    private const uint ExecutionSpeed = 1;
    private bool _ownsPolicy;

    internal void SetEnabled(bool enable)
    {
        if (enable == _ownsPolicy || !OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
            return;

        var thread = GetCurrentThread();
        var state = new PowerState { Version = 1 };
        uint size = (uint)Marshal.SizeOf<PowerState>();
        if (!GetThreadInformation(thread, ThreadPowerThrottling, ref state, size)) return;
        // Respect an explicit OS/user policy, including a change made while hidden.
        if (!CanChange(enable, state.ControlMask, state.StateMask))
        {
            _ownsPolicy = false;
            return;
        }
        state.ControlMask = state.StateMask = enable ? ExecutionSpeed : 0;
        if (SetThreadInformation(thread, ThreadPowerThrottling, ref state, size))
            _ownsPolicy = enable;
    }

    internal static bool CanChange(bool enable, uint control, uint state) =>
        enable ? control == 0 && state == 0 : control == ExecutionSpeed && state == ExecutionSpeed;

    [StructLayout(LayoutKind.Sequential)]
    private struct PowerState
    {
        public uint Version, ControlMask, StateMask;
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern nint GetCurrentThread();
    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern bool GetThreadInformation(nint thread, int type, ref PowerState state, uint size);
    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern bool SetThreadInformation(nint thread, int type, ref PowerState state, uint size);
}
