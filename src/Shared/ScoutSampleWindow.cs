using System.Collections.Generic;

namespace LauncherVI;

/// <summary>
/// Optional high-precision frame-time sampler contract (e.g. ETW DXGI/DwmCore Present timestamps
/// skipping the first 30s warmup). Kept cleanly extensible without requiring UAC elevation.
/// </summary>
internal interface IBenchmarkFrameSampler : IDisposable
{
    string TelemetryMode { get; }
    BenchmarkFrameStats? TryFinalize();
    long? FirstFrameTick => null;
    FrameEvidence Evidence { get; }
}

internal enum StartupWindowObservation { Unknown, ExitedBeforeWindow, Seen }

// Ordered by strongest evidence across ETW and fallback. A complete sample
// can still fail later validation; don't report it as too few frames.
internal enum FrameEvidence { None, Filtered, Insufficient, Complete }

internal readonly record struct BenchmarkFrameStats(
    double AvgFps,
    double? Low1Fps,
    double? Low01Fps,
    int ValidFrames,
    double? StutterPct = null,
    ScoutFpsSegments Segments = default);


internal readonly record struct ScoutFpsSegments(int? DurationSec, double? EarlyAvgFps, double? LateAvgFps)
{
    public ScoutFpsSegments ToNative(int multiplier) => new(DurationSec,
        EarlyAvgFps is { } early ? Math.Round(early / multiplier, 1) : null,
        LateAvgFps is { } late ? Math.Round(late / multiplier, 1) : null);
}

/// <summary>Bounded, time-weighted 10-minute windows. The caller holds the sampler lock.
/// Only accepted intervals advance time. Complete seconds make the two windows disjoint.</summary>
internal sealed class ScoutSampleWindow
{
    private const int WindowSeconds = 600;
    private readonly double[] _lastSeconds = new double[WindowSeconds];
    private int _seconds;
    private double _earlySum;
    private double _pendingMs;
    private double _pendingFrames;

    public void Record(double durationMs, double fps)
    {
        if (!(durationMs > 0 && durationMs <= 15_000 && fps > 0 && fps <= 2000))
            return;
        while (durationMs > 0)
        {
            double ms = Math.Min(1000 - _pendingMs, durationMs);
            _pendingMs += ms;
            _pendingFrames += ms * fps / 1000;
            durationMs -= ms;
            if (_pendingMs < 1000 - 1e-6)
                break;

            if (_seconds < WindowSeconds)
                _earlySum += _pendingFrames;
            _lastSeconds[_seconds++ % WindowSeconds] = _pendingFrames;
            _pendingMs = 0;
            _pendingFrames = 0;
        }
    }

    public ScoutFpsSegments Read() => _seconds < WindowSeconds * 2
        ? new(_seconds, null, null)
        : new(_seconds, Math.Round(_earlySum / WindowSeconds, 1),
            Math.Round(_lastSeconds.Sum() / WindowSeconds, 1));
}

internal static class ScoutCapture
{
    // A window or a first frame is evidence of startup progress, never proof of gameplay.
    internal static string? StartupEvidence(bool? enteredWorld, StartupWindowObservation window, bool sawFrame)
    {
        if (enteredWorld.HasValue) return null;
        if (sawFrame) return "first-frame";
        return window switch
        {
            StartupWindowObservation.Seen => "window-seen",
            StartupWindowObservation.ExitedBeforeWindow => "before-window",
            _ => null,
        };
    }

    internal static string? CaptureDetail(string? reason, bool? sawForeground, FrameEvidence etw, FrameEvidence fallback)
    {
        if (reason == "gate-inactive")
            return sawForeground switch { true => "gate-not-armed", false => "foreground-unseen", _ => null };
        if (reason != "no-frames") return null;
        return (FrameEvidence)Math.Max((int)etw, (int)fallback) switch
        {
            FrameEvidence.None => "no-frame-signal",
            FrameEvidence.Filtered => "frames-filtered",
            FrameEvidence.Insufficient => "insufficient-frames",
            _ => null,
        };
    }

    // Drop malformed optional measurements rather than losing an entire run on HTTP 400.
    internal static double? Fps(double? value, int max = 400) => value is > 0 && value <= max ? value : null;
    internal static int? Seconds(int? value) => value is >= 0 and <= 86_400 ? value : null;
    // Sub-second remainder must not round a 29.x-second session up into a "long" one.
    internal static int SessionSeconds(DateTimeOffset startedAt, DateTimeOffset endedAt) =>
        Math.Max(0, (int)Math.Floor((endedAt - startedAt).TotalSeconds));

    internal static string CrashCategory(string hint, int code)
    {
        // Never send raw stdout, filenames, pipeline hashes or the contents of an error.
        foreach (string category in new[] { "Larp:DriverCapability", "Larp:CommitExhausted",
                     "Larp:OutOfMemory", "Larp:DeviceLost", "DXGI_ERROR_DEVICE_REMOVED",
                     "DXGI_ERROR_DEVICE_HUNG", "VK_ERROR_DEVICE_LOST", "VK_ERROR_OUT_OF_DEVICE_MEMORY",
                     "out of memory", "access violation", "assertion failed", "file not found" })
        {
            if (hint.Contains(category, StringComparison.OrdinalIgnoreCase)) return category;
        }
        return $"Process exited with code 0x{code:X8} ({code})";
    }

    /// <summary>
    /// The exit outcome and session duration determine eligibility on the server. The capture
    /// status describes the usable sample, which may be short even in a long session.
    /// </summary>
    internal static (string Status, string? Reason) Classify(bool? active, int? activeSec,
        double? nativeFps, double? presentedFps, int? samplingSec = null,
        int? sessionSec = null, int? exitCode = null, bool forceStopped = false)
    {
        bool forcedOrCrashed = forceStopped || exitCode is not (null or 0);
        if (sessionSec is >= 0 and < 30)
            return ("partial", "short-sample");
        if (active == false && !forcedOrCrashed)
            return ("failed", "gate-inactive");
        if (nativeFps is not > 0)
            return presentedFps > 0 ? ("partial", "framegen-unresolved") : ("failed", "no-frames");
        return activeSec < 30 || samplingSec < 30 ? ("partial", "short-sample") : ("ok", null);
    }

    /// <summary>
    /// Decides whether a completed, consented, normal long session should tell the player
    /// why its frame sample was not usable. Short sessions, crashes, force stops, revoked
    /// consent and unknown exit outcomes stay silent; upload success/failure is separate.
    /// </summary>
    internal static ScoutCaptureFeedback Feedback(bool consented, bool forceStopped, int? exitCode,
        int sessionSec, string status, string? reason)
    {
        if (!consented || forceStopped || exitCode != 0 || sessionSec < 30)
            return ScoutCaptureFeedback.None;
        if (status is not ("partial" or "failed"))
            return ScoutCaptureFeedback.None;
        return reason switch
        {
            "gate-inactive" => ScoutCaptureFeedback.GateInactive,
            "no-frames" => ScoutCaptureFeedback.NoFrames,
            "short-sample" => ScoutCaptureFeedback.ShortSample,
            "framegen-unresolved" => ScoutCaptureFeedback.FrameGenUnresolved,
            _ => ScoutCaptureFeedback.None
        };
    }

    internal static string FeedbackTextKey(ScoutCaptureFeedback feedback) => feedback switch
    {
        ScoutCaptureFeedback.GateInactive => "scoutFeedbackGateInactive",
        ScoutCaptureFeedback.NoFrames => "scoutFeedbackNoFrames",
        ScoutCaptureFeedback.ShortSample => "scoutFeedbackShortSample",
        ScoutCaptureFeedback.FrameGenUnresolved => "scoutFeedbackFrameGen",
        _ => string.Empty
    };
}

internal enum ForegroundOwnership : byte
{
    Unknown,
    Other,
    Game,
    OwnedChild
}

internal readonly record struct OwnedProcess(int Pid, int ParentPid, long StartTicks);

/// <summary>
/// Pure process-ownership policy. A foreground window is accepted only for the
/// original game process (matched by start time) or a descendant whose parent
/// chain reaches it with non-decreasing creation times. PID reuse, missing
/// identity, cycles and unrelated foreground windows are not accepted.
/// </summary>
internal static class GameProcessOwnership
{
    internal static ForegroundOwnership Resolve(int rootPid, long rootStartTicks,
        IReadOnlyList<OwnedProcess> processes, int foregroundPid)
    {
        if (rootPid <= 0 || rootStartTicks <= 0 || foregroundPid <= 0)
            return ForegroundOwnership.Unknown;
        var byPid = new Dictionary<int, OwnedProcess>();
        foreach (var process in processes)
        {
            if (process.Pid <= 0 || process.StartTicks <= 0)
                continue;
            byPid[process.Pid] = process;
        }
        if (!byPid.TryGetValue(rootPid, out var root) || root.StartTicks != rootStartTicks)
            return ForegroundOwnership.Unknown;
        if (foregroundPid == rootPid)
            return ForegroundOwnership.Game;

        var visited = new HashSet<int>();
        int current = foregroundPid;
        while (current != rootPid)
        {
            if (current <= 0 || !visited.Add(current) || visited.Count > 64)
                return ForegroundOwnership.Other;
            if (!byPid.TryGetValue(current, out var node) || node.ParentPid <= 0)
                return ForegroundOwnership.Other;
            if (!byPid.TryGetValue(node.ParentPid, out var parent))
                return ForegroundOwnership.Other;
            // A parent created after its child means the parent PID was reused.
            if (node.StartTicks < parent.StartTicks)
                return ForegroundOwnership.Other;
            current = parent.Pid;
        }
        return ForegroundOwnership.OwnedChild;
    }
}

internal enum ActivityArmReason : byte
{
    None,
    Input,
    InputHold,
    ConfirmedInWorld
}

/// <summary>
/// Publishes one (epoch, foreground PID) pair atomically. The epoch advances
/// whenever the proven foreground identity changes, including background/Unknown
/// transitions; frame samplers use it to reset their interval timestamp.
/// </summary>
internal sealed class ForegroundContinuity
{
    private long _state; // high 32 bits: epoch, low 32 bits: foreground PID

    internal (int Pid, long Epoch) Read()
    {
        long state = Volatile.Read(ref _state);
        return ((int)(state & int.MaxValue), state >> 32);
    }

    internal void Publish(int pid)
    {
        long state = Volatile.Read(ref _state);
        pid = Math.Max(0, pid);
        if ((state & int.MaxValue) == pid)
            return;
        long epoch = (state >> 32) + 1;
        Interlocked.Exchange(ref _state, (epoch << 32) | (uint)pid);
    }
}

/// <summary>
/// Frame-interval guard shared by the ETW sampler and synthetic tests. The
/// first frame of a new foreground epoch only seeds the timestamp; it never
/// turns a background/Unknown gap or a PID switch into one fake frame.
/// </summary>
internal sealed class FrameIntervalTracker
{
    private long _lastTimestamp;
    private long _lastEpoch;

    internal void Block(long epoch)
    {
        _lastTimestamp = 0;
        _lastEpoch = epoch;
    }

    internal void Seed(long timestamp, long epoch)
    {
        _lastTimestamp = timestamp;
        _lastEpoch = epoch;
    }

    internal bool Observe(long timestamp, long epoch, double ticksToMs, double maxDeltaMs, out double deltaMs)
    {
        deltaMs = 0;
        if (_lastEpoch != epoch)
        {
            _lastTimestamp = 0;
            _lastEpoch = epoch;
        }
        if (_lastTimestamp == 0)
        {
            _lastTimestamp = timestamp;
            return false;
        }
        deltaMs = (timestamp - _lastTimestamp) * ticksToMs;
        _lastTimestamp = timestamp;
        return deltaMs >= 0.5 && deltaMs <= maxDeltaMs;
    }
}

/// <summary>
/// Pure gate state for foreground tracking, input residues and active-time
/// accounting. Unknown/background ownership never arms or credits time and
/// clears pending input counts; active time is only credited while foreground
/// is proven to belong to this game instance.
/// </summary>
internal sealed class ActivityGateState
{
    private readonly Queue<long> _recentInputs = new();
    private readonly int _requiredInputs;
    private readonly int _windowMs;
    private readonly int _autoArmMs;
    private readonly long _maxActiveDeltaMs;
    private long _activeMs;
    private long _lastTick;
    private long _inWorldSince;
    private volatile bool _armed;
    private volatile bool _foreground;
    private volatile bool _sawForeground;
    private volatile ActivityArmReason _armReason;

    internal ActivityGateState(int requiredInputs = 4, int windowMs = 6000,
        int autoArmMs = 20_000, long maxActiveDeltaMs = 2000)
    {
        _requiredInputs = Math.Max(1, requiredInputs);
        _windowMs = Math.Max(1000, windowMs);
        _autoArmMs = Math.Max(0, autoArmMs);
        _maxActiveDeltaMs = Math.Max(0, maxActiveDeltaMs);
    }

    internal bool IsArmed => _armed;
    internal bool IsForeground => _foreground;
    internal bool SawForeground => _sawForeground;
    internal ActivityArmReason ArmReason => _armReason;
    internal long ActiveMilliseconds => Interlocked.Read(ref _activeMs);
    internal int ActiveSeconds => (int)Math.Round(ActiveMilliseconds / 1000.0);

    /// <summary>
    /// Returns true when this call armed the gate. While unarmed, a confirmed
    /// in-world signal only auto-arms after the required foreground time.
    /// </summary>
    internal bool Update(long now, ForegroundOwnership ownership, bool confirmedInWorld)
    {
        bool foreground = ownership is ForegroundOwnership.Game or ForegroundOwnership.OwnedChild;
        bool wasForeground = _foreground;
        _foreground = foreground;
        if (foreground) _sawForeground = true;
        if (!_armed)
        {
            if (!foreground)
            {
                _inWorldSince = 0;
                _recentInputs.Clear();
                return false;
            }
            if (!confirmedInWorld)
            {
                _inWorldSince = 0;
                return false;
            }
            if (_inWorldSince == 0)
            {
                _inWorldSince = now;
                return false;
            }
            if (now - _inWorldSince < _autoArmMs)
                return false;
            Arm(now, ActivityArmReason.ConfirmedInWorld);
            return true;
        }

        long delta = Math.Clamp(now - _lastTick, 0, _maxActiveDeltaMs);
        if (wasForeground && foreground && delta > 0)
            Interlocked.Add(ref _activeMs, delta);
        _lastTick = Math.Max(_lastTick, now);
        return false;
    }

    /// <summary>
    /// Records only inputs observed while proven foreground. Leaving the
    /// foreground clears the queue so pre-background inputs cannot re-arm it.
    /// </summary>
    internal bool RecordInputs(long now, int newInputCount, bool holdTrigger)
    {
        if (_armed || !_foreground)
            return false;
        for (int index = 0; index < newInputCount; index++)
            _recentInputs.Enqueue(now);
        while (_recentInputs.Count > 0 && now - _recentInputs.Peek() > _windowMs)
            _recentInputs.Dequeue();
        if (!holdTrigger && _recentInputs.Count < _requiredInputs)
            return false;
        Arm(now, holdTrigger ? ActivityArmReason.InputHold : ActivityArmReason.Input);
        return true;
    }

    private void Arm(long now, ActivityArmReason reason)
    {
        _armReason = reason;
        _lastTick = now;
        _inWorldSince = 0;
        _recentInputs.Clear();
        _armed = true;
    }
}

internal enum ScoutCaptureFeedback
{
    None,
    GateInactive,
    NoFrames,
    ShortSample,
    FrameGenUnresolved
}

internal enum ScoutAccountAction { None, Reconcile, Grant, Withdraw }

internal static class ScoutConsentPlan
{
    internal static ScoutAccountAction Resolve(bool accepted, bool pending, bool synced, long previousUid, long uid)
    {
        if (uid <= 0) return ScoutAccountAction.None;
        if (pending)
        {
            if (previousUid != uid && !(accepted && previousUid == 0)) return ScoutAccountAction.None;
            return accepted ? ScoutAccountAction.Grant : ScoutAccountAction.Withdraw;
        }
        return accepted && (!synced || previousUid != uid)
            ? ScoutAccountAction.Reconcile
            : ScoutAccountAction.None;
    }
}
