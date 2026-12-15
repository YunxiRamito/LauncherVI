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
}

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
