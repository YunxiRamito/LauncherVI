using System.Diagnostics;
using System.Net;
using System.Text.Json;
using LauncherVI;

// A same-installation child for the live ownership test. The parent closes
// stdin to release it, including on test failure.
if (args is ["--owned-child"])
{
    Console.ReadLine();
    return;
}

int checks = 0;
void Check(bool value, string label)
{
    if (!value) throw new InvalidOperationException(label);
    checks++;
}

// The native wrapper stops piping game output. Replay the real Darner
// session::figures format through a shared file without a GPU or elevation.
string darnerRoot = Path.Combine(Path.GetTempPath(), "scout-darner-" + Guid.NewGuid().ToString("N"));
string darnerLogs = Directory.CreateDirectory(Path.Combine(darnerRoot, "logs")).FullName;
try
{
    const string stem = "darner-play-20261230-131314-123";
    string log = Path.Combine(darnerLogs, stem + "-native.log");
    var start = DateTimeOffset.UtcNow.AddSeconds(-1);
    string Rate(int seconds, int fps = 20, int draws = 5123) =>
        $"{start.AddSeconds(seconds).UtcDateTime:O}  INFO darner_gpu::host: {fps}.0 fps, 50.0 ms/frame, {draws} draws/frame\n";
    string Timing(int seconds) =>
        $"{start.AddSeconds(seconds).UtcDateTime:O}  INFO darner_gpu::host: times between presents over 100 frames: shortest 20.0 ms, median 20.0, 95th percentile 20.0, 99th 80.0, longest 300.0\n";
    string announcement = "log            " + Path.Combine(darnerLogs, stem + ".log");
    File.WriteAllText(log, Rate(1, 95));
    var native = new FallbackFpsCollector();
    native.ObserveText(announcement);
    native.BindDarnerNative(123, darnerRoot);
    native.AttachActivityGate(() => true);
    using var tail = native.Darner!;
    void Poll(int second, long epoch = 1, bool active = true) =>
        tail.Poll(darnerRoot, start, start.AddSeconds(second), active, (234, epoch), default);
    Poll(0);
    native.ObserveText("darner 399 fps");
    File.AppendAllText(log, Rate(5, 99, 1));
    Poll(5);
    Check(native.EnteredWorld == false && native.Evidence == FrameEvidence.Filtered,
        "Darner excludes wrapper title, startup history and menu frames");
    File.AppendAllText(log, Rate(10, 99));
    Poll(10, active: false);
    File.AppendAllText(log, Rate(15, 99));
    Poll(15, epoch: 2);
    Check(native.IsConfirmedInWorld && native.TryFinalize() == null, "Darner foreground transition cannot bridge inactivity");
    File.AppendAllText(log, Rate(20, 99).Replace("darner_gpu::host", "unrelated") +
        "30.0 fps, 33.3 ms a frame, the longest 70.0 ms; 90 fps with generated ones\n" +
        Rate(20, 20)[..18]);
    Poll(20, epoch: 2);
    Check(native.Evidence == FrameEvidence.Filtered && tail.Generated, "Darner excludes unrelated and generated figures");
    File.AppendAllText(log, Rate(20)[18..]);
    Poll(21, epoch: 2);
    for (int second = 25; second <= 55; second += 5)
    {
        File.AppendAllText(log, Timing(second) + Rate(second) + Rate(second, 98));
        Poll(second, epoch: 2);
    }
    var result = native.TryFinalize();
    Check(result is { AvgFps: 20, Low1Fps: 12.5, ValidFrames: 8, Segments.DurationSec: 35 },
        "native log produces 35 seconds of eligible original FPS, paired 99th and no duplicate samples");
    Check(DarnerFrameLog.PreferNative(new BenchmarkFrameStats(20, 10, null, 90), result)
        && DarnerFrameLog.PreferNative(new BenchmarkFrameStats(20, 10, null, 90, Segments: new(29, null, null)), result)
        && !DarnerFrameLog.PreferNative(result, result) && !DarnerFrameLog.PreferNative(result, null),
        "a partial ETW trace cannot displace a complete Darner session");
    File.AppendAllText(log, Rate(60, 88));
    tail.Poll(darnerRoot, start, start.AddSeconds(60), true, (234, 2), new CancellationToken(true));
    tail.Dispose();
    Poll(60, epoch: 2);
    Check(native.TryFinalize() == result, "cancelled and closed Darner runs cannot take later readings");

    var other = new FallbackFpsCollector();
    other.BindDarnerNative(124, darnerRoot);
    other.AttachActivityGate(() => true);
    using var wrong = other.Darner!;
    other.ObserveText(announcement);
    wrong.Poll(darnerRoot, start, start, true, (234, 1), default);
    File.AppendAllText(log, Rate(5));
    wrong.Poll(darnerRoot, start, start.AddSeconds(5), true, (234, 1), default);
    Check(other.Evidence == FrameEvidence.None, "same folder, other wrapper PID is ignored");
}
finally
{
    Directory.Delete(darnerRoot, recursive: true);
}

var sample = new FallbackFpsCollector();
Check(sample.DetectedVramStreamPressure == null && sample.EnteredWorld == null, "unsupported fields stay unknown");
sample.ObserveText("streamed memory: unknown refusals");
Check(sample.DetectedVramStreamPressure == null, "unparsable pressure stays unknown");
sample.ObserveText("streamed memory: 0 refusals");
Check(sample.DetectedVramStreamPressure == false, "explicit measured zero");
sample.ObserveText("streamed memory: 12 refusals");
sample.ObserveText("streamed memory: 0 refusals");
Check(sample.DetectedVramStreamPressure == true, "pressure remains latched");

var allocation = new FallbackFpsCollector();
allocation.ObserveText("streamed memory: the native total pool stays 4096 MB; category target 2048 MB");
allocation.ObserveText("streamed memory: the host refused to commit pages of the arena; the hand-out is refused");
allocation.ObserveText("card memory summary refused=0 level=0");
allocation.ObserveText("unrelated window_refused=27");
Check(allocation.DetectedVramStreamPressure == null && allocation.VramPressureMissingReason == "no-signal",
    "allocator diagnostics, per-frame counts and unrelated fields are not window measurements");
allocation.ObserveText("INFO larp_gpu::cardmem: card memory summary budget_samples=60 window_refused=0 refused=0 level=0");
Check(allocation.DetectedVramStreamPressure == false && allocation.VramPressureMissingReason == null,
    "explicit zero across a reporting window");
allocation.ObserveText("card memory summary \u001b[2mwindow_refused\u001b[0m=8 refused=0");
allocation.ObserveText("card memory summary window_refused=0");
Check(allocation.DetectedVramStreamPressure == true, "window refusals latch even if the last frame is clear");

const string pressureEvent = "streaming pressure: far streamed textures thinned to level 1 of 4 ";
var cumulative = new FallbackFpsCollector();
cumulative.ObserveText(pressureEvent + "budget_refused_total=0 space_refused_total=0 level=1");
Check(cumulative.DetectedVramStreamPressure == false, "pressure level alone does not imply a refusal");
cumulative.ObserveText(pressureEvent + "budget_refused_total=0 space_refused_total=2 refused=0");
Check(cumulative.DetectedVramStreamPressure == true, "cumulative space refusals count independently of budget");
var budgetOnly = new FallbackFpsCollector();
budgetOnly.ObserveText(pressureEvent + "budget_refused_total=1 space_refused_total=0");
Check(budgetOnly.DetectedVramStreamPressure == true, "cumulative budget refusals count independently of space");
var pager = new FallbackFpsCollector();
pager.ObserveText("streamed memory: 0 refusals of 0.0 MB in all for the title's budget and 3 of 1.2 MB "
    + "for room in the arena in the last 60 s");
Check(pager.DetectedVramStreamPressure == true, "legacy pager reports arena refusals after the budget count");
foreach (string bad in new[] {
    "card memory summary window_refused=-1", "card memory summary window_refused=0.5",
    "card memory summary window_refused=18446744073709551616", pressureEvent + "budget_refused_total=0",
    pressureEvent + "budget_refused_total=0 space_refused_total=1n",
    "streamed memory: 0 refusals of 0.0 MB in all for the title's budget and -1 of 1.0 MB for room in the arena",
    "streamed memory: 0 refusals of 0.0 MB in all for the title's budget and 2"
})
{
    var invalid = new FallbackFpsCollector();
    invalid.ObserveText(bad);
    Check(invalid.DetectedVramStreamPressure == null && invalid.VramPressureMissingReason == "invalid-signal",
        "invalid or incomplete refusal counters never supply a zero");
}

sample.AttachActivityGate(() => false);
sample.ObserveText("FPS: 33.0, 20 draws/frame (0 being made)");
Check(sample.EnteredWorld == false && sample.TimeToGameplaySec == null, "menu");
sample.ObserveText("700 draws/frame (90 being made)");
Check(sample.EnteredWorld == false, "compilation");
sample.ObserveText("800 draws/frame (0 being made)");
sample.ObserveText("10 draws/frame (0 being made)");
Check(sample.EnteredWorld == true && sample.TimeToGameplaySec >= 0, "entered world remains latched");
Check(sample.FirstFrameSeconds(null) >= 0 && sample.TryFinalize() == null, "first signal does not unlock FPS");

Check(ScoutCapture.StartupEvidence(null, StartupWindowObservation.Unknown, false) == null,
    "timeout, cancellation or unavailable window is unknown");
Check(ScoutCapture.StartupEvidence(null, StartupWindowObservation.ExitedBeforeWindow, false) == "before-window"
    && ScoutCapture.StartupEvidence(null, StartupWindowObservation.Seen, false) == "window-seen",
    "observed window and early exit are distinct");
Check(ScoutCapture.StartupEvidence(null, StartupWindowObservation.ExitedBeforeWindow, true) == "first-frame",
    "a frame signal takes precedence over a missed window");
Check(ScoutCapture.StartupEvidence(true, StartupWindowObservation.Seen, true) == null
    && ScoutCapture.StartupEvidence(false, StartupWindowObservation.Seen, false) == null,
    "startup evidence never overrides known world state");

var inactive = new ActivityGateState();
inactive.Update(1, ForegroundOwnership.Unknown, false);
Check(ScoutCapture.CaptureDetail("gate-inactive", inactive.SawForeground, FrameEvidence.None, sample.Evidence)
    == "foreground-unseen", "no proven game foreground");
inactive.Update(2, ForegroundOwnership.OwnedChild, false);
inactive.Update(3, ForegroundOwnership.Unknown, false);
Check(!inactive.IsArmed && !inactive.IsForeground && inactive.SawForeground &&
    ScoutCapture.CaptureDetail("gate-inactive", inactive.SawForeground, FrameEvidence.Filtered, sample.Evidence)
    == "gate-not-armed", "foreground observation survives focus loss without arming");

var signals = new FallbackFpsCollector();
Check(signals.GpuBusyMissingReason == "no-signal" && signals.VramPressureMissingReason == "no-signal"
    && signals.ComputeAverageGpuBusyPct() == null && signals.DetectedVramStreamPressure == null,
    "unsupported measurements remain absent");
Check(ScoutCapture.CaptureDetail("no-frames", true, FrameEvidence.None, signals.Evidence) == "no-frame-signal",
    "neither source observed a frame");
signals.AttachActivityGate(() => false);
signals.ObserveText("the card about 110% busy");
signals.ObserveText("streamed memory: -1 refusals");
Check(signals.GpuBusyMissingReason == "invalid-signal" && signals.VramPressureMissingReason == "invalid-signal",
    "malformed measurements carry a reason, never zero");
signals.ObserveText("FPS: 30, the card about 80% busy");
Check(signals.ComputeAverageGpuBusyPct() == null && signals.GpuBusyMissingReason == "filtered"
    && ScoutCapture.CaptureDetail("no-frames", true, FrameEvidence.None, signals.Evidence) == "frames-filtered",
    "valid menu frames and GPU load are filtered");
signals.AttachActivityGate(() => true);
signals.ObserveText("the card about 60.5 %   busy, 30 FPS");
signals.ObserveText("streamed memory: 1 refusal");
Check(signals.ComputeAverageGpuBusyPct() == 60.5 && signals.GpuBusyMissingReason == null
    && signals.DetectedVramStreamPressure == true && signals.VramPressureMissingReason == null,
    "spaced GPU load and singular refusal replace missing signals");
Check(ScoutCapture.CaptureDetail("no-frames", true, FrameEvidence.Filtered, signals.Evidence) == "insufficient-frames"
    && ScoutCapture.CaptureDetail("no-frames", true, FrameEvidence.Insufficient, FrameEvidence.None) == "insufficient-frames",
    "some accepted frames from either source, below sampling threshold");
Check(ScoutCapture.CaptureDetail("no-frames", true, FrameEvidence.Complete, FrameEvidence.None) == null
    && ScoutCapture.CaptureDetail("short-sample", false, FrameEvidence.Filtered, FrameEvidence.None) == null,
    "no speculative cause for complete invalid or short samples");
var measuredZero = new FallbackFpsCollector();
measuredZero.ObserveText("the card about 0% busy, streamed memory: 0 refusals");
Check(measuredZero.ComputeAverageGpuBusyPct() == 0 && measuredZero.DetectedVramStreamPressure == false
    && measuredZero.GpuBusyMissingReason == null && measuredZero.VramPressureMissingReason == null,
    "measured zero and pressure false have no missing reason");

var segments = new ScoutSampleWindow();
segments.Record(120_000, 999);
Check(segments.Read().DurationSec == 0, "suspended clock");
for (int i = 0; i < 600 * 60; ++i) segments.Record(1000d / 60, 60);
for (int i = 0; i < 599; ++i) segments.Record(1000, 30);
Check(segments.Read() == new ScoutFpsSegments(1199, null, null), "segments never overlap");
segments.Record(1000, 30);
Check(segments.Read() == new ScoutFpsSegments(1200, 60, 30), "twenty minute threshold");
for (int i = 0; i < 300; ++i) segments.Record(1000, 20);
Check(segments.Read() == new ScoutFpsSegments(1500, 60, 25), "late window slides");
Check(segments.Read().ToNative(2) == new ScoutFpsSegments(1500, 30, 12.5), "frame generation adjustment");

Check(ScoutCapture.Classify(false, 0, null, null) == ("failed", "gate-inactive"), "inactive");
Check(ScoutCapture.Classify(true, 40, null, null) == ("failed", "no-frames"), "missing frames");
Check(ScoutCapture.Classify(true, 40, null, 42) == ("partial", "framegen-unresolved"), "unknown generation");
Check(ScoutCapture.Classify(true, 29, 40, null) == ("partial", "short-sample"), "short");
Check(ScoutCapture.Classify(true, 30, 40, null) == ("ok", null), "valid");

Check(ScoutCapture.Classify(true, 300, 35, null, 4) == ("partial", "short-sample"), "sparse capture");

Check(ScoutCapture.Classify(false, 0, null, null, 0, 120, exitCode: 1) == ("failed", "no-frames"),
    "crashed long session is not gate-inactive");
Check(ScoutCapture.Classify(false, 0, null, 42, 0, 120, exitCode: 1) == ("partial", "framegen-unresolved"),
    "crashed long session with presented frames is classified by frames");
Check(ScoutCapture.Classify(false, 0, null, null, 0, 120, exitCode: 1, forceStopped: true) == ("failed", "no-frames"),
    "forced long session is not gate-inactive");
Check(ScoutCapture.Classify(false, 0, null, null, 0, 120, exitCode: 0, forceStopped: true) == ("failed", "no-frames"),
    "force stop alone is not gate-inactive");
Check(ScoutCapture.Classify(false, 0, null, null, 0, 120, exitCode: 0) == ("failed", "gate-inactive"),
    "zero exit code is not a crash");
Check(ScoutCapture.Classify(false, 0, null, null, 0, 20) == ("partial", "short-sample"),
    "known short session is not gate-inactive");
Check(ScoutCapture.Classify(false, 0, null, null, 0, 600) == ("failed", "gate-inactive"),
    "long session with zero gameplay stays gate-inactive");
Check(ScoutCapture.Classify(true, 10, 40, null, 0, 600) == ("partial", "short-sample"),
    "an FPS reading without 30 sampled seconds is not a complete sample even in a long session");
Check(ScoutCapture.Classify(true, 300, 40, null, 30, 600, exitCode: 2) == ("ok", null),
    "session outcome stays a separate field");
Check(ScoutCapture.Classify(true, 300, 40, null, 29, 600) == ("partial", "short-sample"),
    "long session with 29 sampled seconds remains partial");
Check(ScoutCapture.Classify(true, 30, 40, null, 30, 30) == ("ok", null), "30 seconds is inclusive");

Check(ScoutCapture.Feedback(true, false, 0, 600, "failed", "gate-inactive") == ScoutCaptureFeedback.GateInactive,
    "long normal session without activity gets gate feedback");
Check(ScoutCapture.Feedback(true, false, 0, 600, "failed", "no-frames") == ScoutCaptureFeedback.NoFrames,
    "long normal session without frames gets frame feedback");
Check(ScoutCapture.Feedback(true, false, 0, 600, "partial", "short-sample") == ScoutCaptureFeedback.ShortSample,
    "long session with insufficient sampling gets sampling feedback");
Check(ScoutCapture.Feedback(true, false, 0, 600, "partial", "framegen-unresolved") == ScoutCaptureFeedback.FrameGenUnresolved,
    "long normal session with unresolved frame generation gets feedback");
Check(ScoutCapture.Feedback(false, false, 0, 600, "failed", "no-frames") == ScoutCaptureFeedback.None &&
      ScoutCapture.Feedback(true, true, 0, 600, "failed", "no-frames") == ScoutCaptureFeedback.None &&
      ScoutCapture.Feedback(true, false, 1, 600, "failed", "no-frames") == ScoutCaptureFeedback.None &&
      ScoutCapture.Feedback(true, false, null, 600, "failed", "no-frames") == ScoutCaptureFeedback.None,
    "revoked consent, force stop, crash and unknown exit emit no feedback");
Check(ScoutCapture.Feedback(true, false, 0, 29, "partial", "short-sample") == ScoutCaptureFeedback.None,
    "known short session emits no feedback");
Check(ScoutCapture.Feedback(true, false, 0, 600, "ok", null) == ScoutCaptureFeedback.None &&
      ScoutCapture.Feedback(true, false, 0, 600, "failed", "unknown-reason") == ScoutCaptureFeedback.None,
    "successful or unknown capture emits no feedback");
Check(ScoutCapture.FeedbackTextKey(ScoutCaptureFeedback.GateInactive) == "scoutFeedbackGateInactive" &&
      ScoutCapture.FeedbackTextKey(ScoutCaptureFeedback.NoFrames) == "scoutFeedbackNoFrames" &&
      ScoutCapture.FeedbackTextKey(ScoutCaptureFeedback.ShortSample) == "scoutFeedbackShortSample" &&
      ScoutCapture.FeedbackTextKey(ScoutCaptureFeedback.FrameGenUnresolved) == "scoutFeedbackFrameGen" &&
      ScoutCapture.FeedbackTextKey(ScoutCaptureFeedback.None) == string.Empty,
    "feedback text keys stay mapped");

foreach (var (line, expected) in new (string, double)[]
{
    ("GPU: 59.94 fPs", 59.94), ("FPS = 60", 60), ("FPS: 30 / 45 FPS", 45),
    ("Frame\tTime = 20 mS", 50), ("frametime: 10ms", 100), ("25 MS/Frame", 40),
    ("FPS: 999, 8 ms/frame", 125)
})
    Check(FallbackFpsCollector.TryExtractFps(line, out double parsed) && Math.Abs(parsed - expected) < 0.0001,
        "FPS and frame time literal guards preserve formats and precedence: " + line);
Check(!FallbackFpsCollector.TryExtractFps("created buffer #93204, 5 ms", out _), "unrelated timing skipped");
var diagnostics = new FallbackFpsCollector();
diagnostics.ObserveText("DLSS-G activated but unsupported");
Check(diagnostics.DetectedFrameGenType == "", "unsupported frame generation ignored");
diagnostics.ObserveText("DlSsG initialized");
Check(diagnostics.DetectedFrameGenType == "dlss", "DLSS frame generation still recognized");
diagnostics.ObserveText("settings menu: frame_generator -> off");
diagnostics.ObserveText("FSR frame generation enabled");
Check(diagnostics.DetectedFrameGenType == "fsr", "FSR after menu reset still recognized");
diagnostics.ObserveText("FATAL: device lost");
Check(diagnostics.DetectedErrorSummary.Contains("device lost"), "error without timing tokens still recorded");
diagnostics.ObserveText("F\u001b[33mPS\u001b[0m: 24");
Check(diagnostics.FirstFrameSeconds(null).HasValue, "strip split ANSI sequences before filtering FPS tokens");

const string larpLine = "INFO times between presents over 301 frames: shortest 8.0 ms, median 16.0, "
    + "95th percentile 20.0, 99th percentile 39.0, longest 50.0; change from one to the next: median 1.0 ms, "
    + "95th percentile 2.0, largest 3.0; total interval 5000000 us";
Check(FallbackFpsCollector.TryExtractIntervalFps(larpLine, out double larpFps) &&
    Math.Abs(larpFps - 60.2) < 0.0001, "larp interval total yields average fps");
Check(!FallbackFpsCollector.TryExtractIntervalFps("times between presents over 50 frames: median 21.0", out _),
    "old larp line without total interval is not used");
Check(!FallbackFpsCollector.TryExtractIntervalFps("times between presents over 301 frames: total interval 5000000", out _),
    "missing microsecond unit is not trusted");
Check(!FallbackFpsCollector.TryExtractIntervalFps("times between presents over 0 frames: total interval 5000000 us", out _),
    "zero frame count rejected");
Check(!FallbackFpsCollector.TryExtractIntervalFps("times between presents over 301 frames: total interval 0 us", out _),
    "zero total interval rejected");
var larpFallback = new FallbackFpsCollector();
larpFallback.AttachActivityGate(() => true);
for (int i = 0; i < 3; i++)
{
    if (i > 0) Thread.Sleep(600);
    larpFallback.ObserveText(larpLine);
}
var larpStats = larpFallback.TryFinalize();
Check(larpFallback.Evidence == FrameEvidence.Complete && larpStats is not null && Math.Abs(larpStats.Value.AvgFps - 60.2) < 0.1,
    "larp interval line feeds the fallback sampler");

Check(ScoutCapture.Fps(400) == 400 && ScoutCapture.Fps(401) == null && ScoutCapture.Fps(double.NaN) == null, "fps bounds");
Check(ScoutCapture.Seconds(86_400) == 86_400 && ScoutCapture.Seconds(86_401) == null, "duration bounds");
Check(ScoutCapture.SessionSeconds(DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddSeconds(29.9)) == 29
      && ScoutCapture.SessionSeconds(DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddSeconds(30)) == 30,
    "session seconds round down before the 30-second boundary");
Check(ScoutCapture.CrashCategory("file not found /home/player/private.txt", -1) == "file not found", "fixed crash category");
Check(ScoutCapture.CrashCategory("custom error with sensitive information", 5) ==
    "Process exited with code 0x00000005 (5)", "unknown errors reduce to exit code");
Check(ScoutConsentPlan.Resolve(true, false, true, 0, 7) == ScoutAccountAction.Reconcile, "upgrade sync only");
Check(ScoutConsentPlan.Resolve(true, false, true, 7, 7) == ScoutAccountAction.None, "no repeated grants");
Check(ScoutConsentPlan.Resolve(true, true, false, 0, 7) == ScoutAccountAction.Grant, "guest opt-in and sign-in");
Check(ScoutConsentPlan.Resolve(false, true, false, 7, 7) == ScoutAccountAction.Withdraw, "explicit off after on");
Check(ScoutConsentPlan.Resolve(false, true, false, 7, 8) == ScoutAccountAction.None, "withdrawal cannot cross accounts");
Check(ScoutConsentPlan.Resolve(true, true, false, 7, 8) == ScoutAccountAction.None, "grant cannot cross accounts");
Check(ScoutConsentPlan.Resolve(false, false, false, 0, 7) == ScoutAccountAction.None, "first refusal is local");
Check(ScoutConsentPlan.Resolve(true, true, false, 0, 0) == ScoutAccountAction.None, "signed out");

const long rootStart = 10_000;
string gameImage = Path.GetFullPath(Path.Combine("port", "game.exe"));
Check(ProcessOwnershipProbe.IsGameImage(gameImage, Path.GetFullPath(Path.Combine("port", "bin", "render.exe"))),
    "same installation child can own the foreground");
Check(!ProcessOwnershipProbe.IsGameImage(gameImage, Path.GetFullPath(Path.Combine("port-tools", "browser.exe"))) &&
      !ProcessOwnershipProbe.IsGameImage(gameImage, null) &&
      !ProcessOwnershipProbe.IsGameImage(gameImage, "unknown.exe"),
    "external or unidentified child windows are excluded");
var rootProcess = new OwnedProcess(100, 0, rootStart);
var childProcess = new OwnedProcess(200, 100, 11_000);
var grandchildProcess = new OwnedProcess(300, 200, 12_000);
var unrelatedProcess = new OwnedProcess(400, 0, 13_000);
var processes = new[] { rootProcess, childProcess, grandchildProcess, unrelatedProcess };
Check(GameProcessOwnership.Resolve(100, rootStart, processes, 100) == ForegroundOwnership.Game,
    "root foreground is the current instance");
Check(GameProcessOwnership.Resolve(100, rootStart, processes, 200) == ForegroundOwnership.OwnedChild &&
      GameProcessOwnership.Resolve(100, rootStart, processes, 300) == ForegroundOwnership.OwnedChild,
    "proven descendant windows count as game foreground");
Check(GameProcessOwnership.Resolve(100, rootStart, processes, 400) == ForegroundOwnership.Other,
    "unrelated or tool foreground is not the game");
Check(GameProcessOwnership.Resolve(100, rootStart, processes, 0) == ForegroundOwnership.Unknown &&
      GameProcessOwnership.Resolve(0, rootStart, processes, 100) == ForegroundOwnership.Unknown &&
      GameProcessOwnership.Resolve(100, 0, processes, 100) == ForegroundOwnership.Unknown &&
      GameProcessOwnership.Resolve(-1, rootStart, processes, 100) == ForegroundOwnership.Unknown,
    "unknown/invalid identity stays unknown");
Check(GameProcessOwnership.Resolve(100, rootStart, [new OwnedProcess(100, 0, 20_000), childProcess], 200)
        == ForegroundOwnership.Unknown,
    "reused root PID is rejected by start time");
Check(GameProcessOwnership.Resolve(100, rootStart, [rootProcess, new OwnedProcess(200, 100, 9_000)], 200)
        == ForegroundOwnership.Other,
    "parent created after child is rejected");
Check(GameProcessOwnership.Resolve(100, rootStart,
        [rootProcess, new OwnedProcess(200, 300, 11_000), new OwnedProcess(300, 200, 12_000)], 200)
        == ForegroundOwnership.Other,
    "ownership cycle is rejected");
Check(ProcessOwnershipProbe.TryCaptureStartTicks(Environment.ProcessId, out long selfStart) && selfStart > 0 &&
      !ProcessOwnershipProbe.TryCaptureStartTicks(0, out _) &&
      !ProcessOwnershipProbe.TryCaptureStartTicks(-1, out _),
    "process identity capture rejects invalid pids");
if (OperatingSystem.IsWindows())
{
    using var self = Process.GetCurrentProcess();
    Check(self.StartTime.ToUniversalTime().Ticks == selfStart, "native start time matches the wrapper identity");
    var probe = new ProcessOwnershipProbe(self.Id, selfStart);
    Check(probe.Probe(self.Id) == ForegroundOwnership.Game &&
        ProcessOwnershipProbe.Probe(self.Id, selfStart - 1, self.Id) == ForegroundOwnership.Unknown,
        "live root accepted only with original creation time");
    var start = new ProcessStartInfo(Environment.ProcessPath!)
    {
        UseShellExecute = false, RedirectStandardInput = true, CreateNoWindow = true
    };
    if (Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        start.ArgumentList.Add(typeof(CaptureHandler).Assembly.Location);
    start.ArgumentList.Add("--owned-child");
    using var child = Process.Start(start)!;
    try
    {
        Check(probe.Probe(child.Id) == ForegroundOwnership.OwnedChild &&
              probe.Probe(child.Id) == ForegroundOwnership.OwnedChild, "live and cached child identities agree");
        Check(ProcessOwnershipProbe.Probe(child.Id, child.StartTime.ToUniversalTime().Ticks, self.Id)
            == ForegroundOwnership.Other, "older process cannot be owned by a younger root");
    }
    finally
    {
        child.StandardInput.Close();
        Check(child.WaitForExit(15000) && child.ExitCode == 0, "probe child exited");
    }
    Check(probe.Probe(child.Id) == ForegroundOwnership.Unknown, "cached child ownership expires on exit");
}
Check(EtwDxgiFrameSampler.TryStart(0, 0) is null && EtwDxgiFrameSampler.TryStart(-1, 0) is null,
    "invalid ETW pids do not start");

var gateState = new ActivityGateState(requiredInputs: 2, windowMs: 1000, autoArmMs: 5000);
Check(!gateState.Update(0, ForegroundOwnership.Other, true) && !gateState.IsForeground &&
      !gateState.RecordInputs(0, 5, false),
    "background inputs never arm the gate");
Check(!gateState.Update(100, ForegroundOwnership.Unknown, true) && !gateState.RecordInputs(100, 1, false),
    "unknown foreground never arms the gate");
gateState.Update(200, ForegroundOwnership.Game, false);
Check(gateState.IsForeground && !gateState.RecordInputs(250, 1, false), "first foreground input is recorded");
gateState.Update(300, ForegroundOwnership.Other, false);
Check(!gateState.IsForeground && !gateState.RecordInputs(350, 1, false),
    "leaving foreground clears pending input residue");
gateState.Update(400, ForegroundOwnership.OwnedChild, false);
Check(!gateState.RecordInputs(450, 1, false) && gateState.RecordInputs(500, 1, false) &&
      gateState.IsArmed && gateState.ArmReason == ActivityArmReason.Input,
    "owned child foreground can arm from fresh inputs");
Check(!gateState.Update(1000, ForegroundOwnership.Game, false) &&
      gateState.ActiveMilliseconds == 500,
    "foreground credits active time from the arm time");
gateState.Update(1500, ForegroundOwnership.Game, false);
Check(gateState.ActiveMilliseconds == 1000, "foreground keeps crediting active time");
gateState.Update(2000, ForegroundOwnership.Other, false);
gateState.Update(2500, ForegroundOwnership.Unknown, false);
Check(gateState.ActiveMilliseconds == 1000, "background and unknown do not credit active time");
gateState.Update(3000, ForegroundOwnership.Game, false);
Check(gateState.ActiveMilliseconds == 1000 && gateState.ActiveSeconds == 1,
    "returning foreground does not credit the preceding background interval");
gateState.Update(3500, ForegroundOwnership.Game, false);
Check(gateState.ActiveMilliseconds == 1500, "continuous foreground resumes time accounting");
gateState.Update(8000, ForegroundOwnership.Game, false);
Check(gateState.ActiveMilliseconds == 3500, "large poll gap is capped at 2000ms");
gateState.Update(7000, ForegroundOwnership.Game, false);
Check(gateState.ActiveMilliseconds == 3500, "backwards clock does not subtract active time");
gateState.Update(8100, ForegroundOwnership.Game, false);
Check(gateState.ActiveMilliseconds == 3600, "a backwards clock does not count the same interval twice");

var autoGate = new ActivityGateState(requiredInputs: 4, windowMs: 6000, autoArmMs: 1000);
Check(!autoGate.Update(0, ForegroundOwnership.Other, true) && !autoGate.IsArmed,
    "in-world signal alone cannot auto-arm in background");
Check(!autoGate.Update(100, ForegroundOwnership.Game, true) &&
      !autoGate.Update(1099, ForegroundOwnership.Game, true),
    "auto-arm waits for foreground duration");
Check(autoGate.Update(1100, ForegroundOwnership.Game, true) &&
      autoGate.ArmReason == ActivityArmReason.ConfirmedInWorld,
    "confirmed foreground duration auto-arms");
var windowGate = new ActivityGateState(requiredInputs: 2, windowMs: 1000);
windowGate.Update(0, ForegroundOwnership.Game, false);
Check(!windowGate.RecordInputs(0, 1, false) && !windowGate.RecordInputs(1001, 1, false),
    "input at exactly one window later expires");
Check(windowGate.RecordInputs(1001, 1, false), "fresh input pair arms");
var clampedGate = new ActivityGateState(requiredInputs: 0, windowMs: 0);
clampedGate.Update(0, ForegroundOwnership.Game, false);
Check(clampedGate.RecordInputs(0, 1, false), "invalid input bounds clamp conservatively");

using (var liveGate = PlayerActivityGate.Start(Environment.ProcessId, requiredInputs: 1))
{
    Check(liveGate is not null, "gate starts for a running process");
    liveGate!.Dispose();
    liveGate.Dispose();
}
Check(PlayerActivityGate.Start(0) is null && PlayerActivityGate.Start(-1) is null,
    "invalid pids do not start a gate");

var continuity = new ForegroundContinuity();
Check(continuity.Read() == (0, 0L), "continuity starts without a foreground");
continuity.Publish(100);
Check(continuity.Read() == (100, 1L), "first foreground publishes epoch one");
continuity.Publish(100);
Check(continuity.Read() == (100, 1L), "stable foreground keeps the same epoch");
continuity.Publish(200);
Check(continuity.Read() == (200, 2L), "foreground PID change starts a new epoch");
continuity.Publish(0);
continuity.Publish(100);
Check(continuity.Read() == (100, 4L), "background return starts another epoch");

var tracker = new FrameIntervalTracker();
Check(!tracker.Observe(1_000, 1, 1, 2000, out _), "first frame seeds the interval");
Check(tracker.Observe(1_500, 1, 1, 2000, out double interval) && interval == 500,
    "same epoch frame interval is measured");
tracker.Block(1);
Check(!tracker.Observe(2_000, 2, 1, 2000, out _),
    "first frame after background does not count the gap");
Check(tracker.Observe(2_500, 2, 1, 2000, out interval) && interval == 500,
    "new interval resumes only after its first frame");
tracker.Block(2);
Check(!tracker.Observe(5_000_000, 3, 1, 2000, out _),
    "background with no frames still resets before the next foreground interval");
Check(tracker.Observe(5_000_500, 3, 1, 2000, out interval) && interval == 500,
    "long background gap cannot become a fake slow frame");
Check(!tracker.Observe(5_001_000, 4, 1, 2000, out _),
    "foreground PID change seeds a new interval");
Check(tracker.Observe(5_001_250, 4, 1, 2000, out interval) && interval == 250,
    "changed PID frames measure only their own interval");
Check(!tracker.Observe(5_003_750, 4, 1, 2000, out interval) && interval == 2500,
    "oversized interval is rejected after timestamp advancement");

Check(EtwDxgiFrameSampler.AcceptsFrameProcess(100, null, 100, out _) &&
      !EtwDxgiFrameSampler.AcceptsFrameProcess(100, null, 200, out _),
    "legacy ETW overload accepts only the original PID");
continuity.Publish(200);
Check(EtwDxgiFrameSampler.AcceptsFrameProcess(100, continuity, 200, out long frameEpoch) && frameEpoch == 5 &&
      !EtwDxgiFrameSampler.AcceptsFrameProcess(100, continuity, 100, out _),
    "gated ETW accepts only the gate's foreground PID");
continuity.Publish(0);
Check(!EtwDxgiFrameSampler.AcceptsFrameProcess(100, continuity, 100, out _),
    "gated ETW rejects frames when foreground is unknown");

var run = new BenchmarkTelemetryPayload
{
    RunId = Guid.NewGuid(), LauncherVersion = "1.2.3", Repo = "example/test", MachineHash = new string('a', 64),
    CaptureStatus = "ok", ActivityGateTriggered = true, AvgFps = 30, VramStreamPressure = false,
    SamplingDurationSec = 1200, EarlyAvgFps = 30, LateAvgFps = 28, TimeToFirstFrameSec = 5
};
Check(await LauncherTelemetryClient.ReportBenchmarkAsync(run), "anonymous run accepted");
var body = CaptureHandler.Last;
Check(!CaptureHandler.Authorized && body.GetProperty("runId").GetGuid() == run.RunId &&
    body.GetProperty("telemetrySchemaVersion").GetInt32() == 2, "anonymous run identity");
Check(!body.GetProperty("vramStreamPressure").GetBoolean() && !body.TryGetProperty("exitCode", out _) &&
    !body.TryGetProperty("enteredWorld", out _) && !body.TryGetProperty("captureFailureReason", out _), "unknown omitted, false preserved");
Check(await LauncherTelemetryClient.ReportBenchmarkAsync(run) &&
    CaptureHandler.Last.GetProperty("runId").GetGuid() == run.RunId, "retry keeps runId");
Check(!body.TryGetProperty("startupEvidence", out _) && !body.TryGetProperty("captureDetail", out _)
    && !body.TryGetProperty("gpuBusyMissingReason", out _) && !body.TryGetProperty("vramPressureMissingReason", out _),
    "optional evidence is absent in legacy payloads");
var missingRun = new BenchmarkTelemetryPayload
{
    RunId = Guid.NewGuid(), LauncherVersion = "1.2.3", Repo = "example/test", MachineHash = new string('b', 64),
    CaptureStatus = "failed", CaptureFailureReason = "no-frames", StartupEvidence = "window-seen",
    CaptureDetail = "no-frame-signal", GpuBusyMissingReason = "filtered", VramPressureMissingReason = "invalid-signal"
};
Check(await LauncherTelemetryClient.ReportBenchmarkAsync(missingRun), "missing telemetry accepted");
var missingBody = CaptureHandler.Last;
Check(missingBody.GetProperty("startupEvidence").GetString() == "window-seen"
    && missingBody.GetProperty("captureDetail").GetString() == "no-frame-signal"
    && missingBody.GetProperty("gpuBusyMissingReason").GetString() == "filtered"
    && missingBody.GetProperty("vramPressureMissingReason").GetString() == "invalid-signal"
    && !missingBody.TryGetProperty("gpuBusyPct", out _) && !missingBody.TryGetProperty("vramStreamPressure", out _)
    && !missingBody.TryGetProperty("enteredWorld", out _) && !missingBody.TryGetProperty("avgFps", out _),
    "schema 2 transmits only optional labels for missing evidence");
Check(await LauncherTelemetryClient.ReportHardwareAsync(new() { ConsentVersion = 2 }) &&
    !CaptureHandler.Authorized && CaptureHandler.Last.GetProperty("consentVersion").GetInt32() == 2,
    "anonymous hardware accepted without badge grant");
Check(await LauncherTelemetryClient.UpdateStarScoutConsentAsync(true, "test", syncOnly: true) &&
    CaptureHandler.Authorized && CaptureHandler.Last.GetProperty("syncOnly").GetBoolean() &&
    !CaptureHandler.Last.TryGetProperty("machineHash", out _), "migration is account only");
Check(await LauncherTelemetryClient.UpdateStarScoutConsentAsync(false, "test", syncOnly: false) &&
    !CaptureHandler.Last.GetProperty("consented").GetBoolean(), "withdrawal");
Check(!await LauncherTelemetryClient.UpdateStarScoutConsentAsync(true, "", syncOnly: false), "no anonymous account change");
Check(await LauncherTelemetryClient.FetchStarScoutTotalsAsync() == new LauncherTelemetryClient.ScoutTotals(2, 15, 64),
    "account grants, devices and samples stay distinct");
Check(CaptureHandler.PathAndQuery == "/api/stats/summary?view=totals" && !CaptureHandler.Authorized,
    "startup fetches only anonymous scout counters");
const string page = "https://vi.ramirinko.top/stats/#whatsmyfps";
Check(LauncherTelemetryClient.BuildScoutAdviceUrl(false, "org/project", "RTX 4080") == page, "no consent, no parameters");
Check(LauncherTelemetryClient.BuildScoutAdviceUrl(true, null, "RTX 4080") ==
    page + "?gpu=RTX%204080&targetFps=30", "uncatalogued repo omitted");
var link = new Uri(LauncherTelemetryClient.BuildScoutAdviceUrl(true, "org/project", "Card #1 & #2"));
Check(link.Query == "" && link.Fragment == "#whatsmyfps?repo=org%2Fproject&gpu=Card%20%231%20%26%20%232&targetFps=30",
    "fragment only with escaped parameters");
CaptureHandler.Status = HttpStatusCode.ServiceUnavailable;
Check(await LauncherTelemetryClient.FetchStarScoutTotalsAsync() == default, "unavailable stats are not displayed");
Check(!await LauncherTelemetryClient.ReportHardwareAsync(new()), "HTTP failure stays retryable");
await ScoutDatabaseChecks.RunAsync(Check);
Console.WriteLine($"{checks} scout checks passed");

internal sealed class CaptureHandler : HttpMessageHandler
{
    public static string? PathAndQuery { get; private set; }
    public static JsonElement Last { get; private set; }
    public static bool Authorized { get; private set; }
    public static HttpStatusCode Status { get; set; } = HttpStatusCode.OK;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        PathAndQuery = request.RequestUri?.PathAndQuery;
        Authorized = request.Headers.Authorization?.Scheme == "Bearer";
        if (request.Content is not null)
            Last = JsonSerializer.Deserialize<JsonElement>(await request.Content.ReadAsStringAsync(ct));
        return new HttpResponseMessage(Status)
        {
            Content = new StringContent("""{"ok":true,"starScoutGranted":false,"totals":{"devices":15,"starScouts":2,"samples":64,"fpsSamples":30}}""")
        };
    }
}
