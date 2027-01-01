using System.Collections.ObjectModel;
using System.Diagnostics;

namespace LauncherVI;

/// <summary>UI-thread view of the newest live game. An older exit cannot clear a newer run.</summary>
internal sealed class GameSettingsSession
{
    private static readonly string[] GraphicsKeys =
    [
        "LARP_FRAME_GENERATION", "LARP_GENERATOR", "LARP_FRAME_GENERATOR",
        "LARP_UPSCALER", "LARP_UPSCALER_SCALE", "LARP_REFLEX",
        "LARP_FRAME_RATE", "LARP_SHARPENING",
    ];

    private readonly List<Run> Runs = [];
    private Run? Current => Runs.LastOrDefault();
    internal bool IsRunning => Current is not null;
    internal Process? ActiveProcess => Current?.Process;
    internal bool SafeMode => Current?.SafeMode == true;
    internal bool Recovery => Current?.Recovery == true;
    internal string Repo => Current?.Repo ?? string.Empty;
    internal IReadOnlyDictionary<string, string> Overrides =>
        Current?.Overrides ?? ReadOnlyDictionary<string, string>.Empty;
    internal event Action? Changed;

    internal sealed class Subscription
    {
        private GameSettingsSession? _source;
        private Action? _handler;

        internal void Bind(GameSettingsSession? source, Action refresh)
        {
            if (ReferenceEquals(_source, source)) return;
            Clear();
            if (source is null) return;
            _source = source;
            void Dispatch()
            {
                if (_handler == Dispatch) refresh();
            }
            source.Changed += _handler = Dispatch;
        }

        internal void Clear()
        {
            if (_source != null) _source.Changed -= _handler;
            _source = null;
            _handler = null;
        }
    }

    // UI-thread only. This is intentionally separate from the stop/force state:
    // neither a missing HWND nor an expired close deadline grants permission to kill.
    internal sealed class DeferredExit(GameSettingsSession owner)
    {
        private bool _pending;
        private Run? _finishing;
        internal bool Pending => _pending;
        internal bool Finishing => _finishing != null;
        internal int RestoreEpoch { get; private set; }

        internal enum Decision { Exit, Confirm, WaitForGame }

        internal Decision Decide(bool shutdown, bool warned, Func<bool> hasTasks)
        {
            if (shutdown)
            {
                Cancel();
                return Decision.Exit;
            }
            if (Request()) return Decision.WaitForGame;
            return !warned && hasTasks() ? Decision.Confirm : Decision.Exit;
        }

        internal bool Request() => _pending = owner.IsRunning || Finishing;
        internal void Cancel()
        {
            RestoreEpoch++;
            _pending = false;
        }

        // A process may be released while its final save and notices still belong
        // to this run. Only the last tracked game can reserve the pending quit.
        internal bool BeginFinishing(Run run)
        {
            if (owner.Runs.Count != 1 || owner.Current != run) return false;
            _finishing = run;
            return true;
        }

        internal bool EndFinishing(Run run)
        {
            if (_finishing != run) return false;
            _finishing = null;
            if (owner.IsRunning) return false;
            _pending = false;
            return true;
        }

        internal bool TryComplete()
        {
            if (!_pending || owner.IsRunning || Finishing) return false;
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
        private readonly Dictionary<Process, (bool Sending, long? Sent)> _requests = new(ReferenceEqualityComparer.Instance);

        internal StopAction ActionFor(Process process, long now) =>
            !Requested(process) ? StopAction.Close :
            _requests[process].Sending || RemainingGraceMs(process, now) > 0 ? StopAction.Wait : StopAction.Force;

        internal int RemainingGraceMs(Process process, long now) =>
            _requests.TryGetValue(process, out var request) && request.Sent is long start
                ? (int)Math.Clamp(CloseGraceMs - (now - start), 0, CloseGraceMs) : 0;

        internal bool Requested(Process process) => _requests.ContainsKey(process);
        internal void Begin(Process process) => _requests.Add(process, (true, null));
        internal void Record(Process process, bool sent, long now) => _requests[process] = (false, sent ? now : null);
        internal void Clear(Process process) => _requests.Remove(process);
    }

    internal sealed class Run(GameSettingsSession owner, string repo, bool recovery = false)
    {
        private string[] _graphicsKeys = GraphicsKeys;
        internal string Repo { get; } = repo;
        internal bool Recovery { get; } = recovery;
        internal bool SafeMode { get; private set; }
        internal Process? Process { get; private set; }
        internal IReadOnlyDictionary<string, string> Overrides { get; private set; } =
            ReadOnlyDictionary<string, string>.Empty;

        // The planner supplies only verified pin names for this launch. Keep the legacy
        // keys (including non-pin overrides) and never inspect an entire prefix.
        internal void TrackProfileKeys(IEnumerable<string> names)
        {
            if (Process is null)
                _graphicsKeys = GraphicsKeys.Concat(names).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        }

        internal void Started(Process process)
        {
            Process = process;
            Overrides = ReadOverrides(process);
            owner.Runs.Add(this);
            owner.Notify();
        }

        private IReadOnlyDictionary<string, string> ReadOverrides(Process process)
        {
            ProcessStartInfo start;
            try { start = process.StartInfo; }
            catch (InvalidOperationException)
            {
                // A child discovered via GetProcessesByName (Nerr) has no StartInfo in this
                // process. Do not attribute the wrapper's or the launcher's settings to it.
                return ReadOnlyDictionary<string, string>.Empty;
            }
            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string name in _graphicsKeys)
                if (start.Environment.TryGetValue(name, out string? value) && !string.IsNullOrWhiteSpace(value))
                    values[name] = value;
            return new ReadOnlyDictionary<string, string>(values);
        }

        // Output is redirected from both stdout and stderr. Only a real port banner confirms
        // Safe Mode. A leftover file or an environment request alone cannot establish it.
        internal bool ConfirmSafeMode()
        {
            if (SafeMode || !owner.Runs.Contains(this)) return false;
            SafeMode = true;
            if (owner.Current != this) return false;
            owner.Notify();
            return true;
        }
    }

    internal void Ended(Process process)
    {
        var previous = Current;
        Runs.RemoveAll(run => ReferenceEquals(run.Process, process));
        if (previous != Current) Notify();
    }

    private void Notify()
    {
        // A closing settings pane must not interrupt process tracking or exit cleanup.
        if (Changed is not { } handlers) return;
        foreach (Action handler in handlers.GetInvocationList())
        {
            try { handler(); }
            catch (Exception error) { Debug.WriteLine(error.GetType().Name); }
        }
    }
}
