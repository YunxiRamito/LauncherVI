using System.Collections.ObjectModel;
using System.Diagnostics;

namespace LauncherVI;

/// <summary>UI-thread view of the newest live game. An older exit cannot clear a newer run.</summary>
internal static class GameSettingsSession
{
    private static readonly string[] GraphicsKeys =
    [
        "LARP_FRAME_GENERATION", "LARP_GENERATOR", "LARP_FRAME_GENERATOR",
        "LARP_UPSCALER", "LARP_UPSCALER_SCALE", "LARP_REFLEX",
        "LARP_FRAME_RATE", "LARP_SHARPENING",
    ];

    private static readonly List<Run> Runs = [];
    private static Run? Current => Runs.LastOrDefault();
    internal static bool IsRunning => Current is not null;
    internal static Process? ActiveProcess => Current?.Process;
    internal static bool SafeMode => Current?.SafeMode == true;
    internal static bool Recovery => Current?.Recovery == true;
    internal static string Repo => Current?.Repo ?? string.Empty;
    internal static IReadOnlyDictionary<string, string> Overrides =>
        Current?.Overrides ?? ReadOnlyDictionary<string, string>.Empty;
    internal static event Action? Changed;

    // UI-thread only. This is intentionally separate from the stop/force state:
    // neither a missing HWND nor an expired close deadline grants permission to kill.
    internal sealed class DeferredExit
    {
        private bool _pending;
        internal bool Pending => _pending;

        internal bool Request() => _pending = IsRunning;
        internal void Cancel() => _pending = false;
        internal bool TryComplete()
        {
            if (!_pending || IsRunning) return false;
            _pending = false;
            return true;
        }
    }

    internal enum StopAction { Close, Wait, Force }
    internal const int CloseGraceMs = 2000;
    // No window to close means the second click can be used immediately. A successful
    // WM_CLOSE gets a grace interval so a double click cannot terminate the save operation.
    internal sealed class StopRequests
    {
        private readonly Dictionary<Process, long?> _requests = new(ReferenceEqualityComparer.Instance);

        internal StopAction ActionFor(Process process, long now) =>
            !Requested(process) ? StopAction.Close :
            RemainingGraceMs(process, now) > 0 ? StopAction.Wait : StopAction.Force;

        internal int RemainingGraceMs(Process process, long now) =>
            _requests.TryGetValue(process, out var sent) && sent is long start
                ? (int)Math.Clamp(CloseGraceMs - (now - start), 0, CloseGraceMs) : 0;

        internal bool Requested(Process process) => _requests.ContainsKey(process);
        internal void Record(Process process, bool sent, long now) => _requests[process] = sent ? now : null;
        internal void Clear(Process process) => _requests.Remove(process);
    }

    internal sealed class Run(string repo, bool recovery = false)
    {
        internal string Repo { get; } = repo;
        internal bool Recovery { get; } = recovery;
        internal bool SafeMode { get; private set; }
        internal Process? Process { get; private set; }
        internal IReadOnlyDictionary<string, string> Overrides { get; private set; } =
            ReadOnlyDictionary<string, string>.Empty;

        internal void Started(Process process)
        {
            Process = process;
            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string name in GraphicsKeys)
                if (process.StartInfo.Environment.TryGetValue(name, out string? value) && !string.IsNullOrWhiteSpace(value))
                    values[name] = value;
            Overrides = new ReadOnlyDictionary<string, string>(values);
            Runs.Add(this);
            Notify();
        }

        // Output is redirected from both stdout and stderr. Only a real port banner confirms
        // Safe Mode. A leftover file or an environment request alone cannot establish it.
        internal bool ConfirmSafeMode()
        {
            if (SafeMode || !Runs.Contains(this)) return false;
            SafeMode = true;
            if (Current != this) return false;
            Notify();
            return true;
        }
    }

    internal static void Ended(Process process)
    {
        var previous = Current;
        Runs.RemoveAll(run => ReferenceEquals(run.Process, process));
        if (previous != Current) Notify();
    }

    private static void Notify()
    {
        // A closing settings pane must not interrupt process tracking or exit cleanup.
        try { Changed?.Invoke(); }
        catch (Exception error) { Debug.WriteLine(error.GetType().Name); }
    }
}
