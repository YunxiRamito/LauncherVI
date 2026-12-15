using System.Net;
using System.Text.Json;
using LauncherVI;

int checks = 0;
void Check(bool value, string label)
{
    if (!value) throw new InvalidOperationException(label);
    checks++;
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
sample.AttachActivityGate(() => false);
sample.ObserveText("FPS: 33.0, 20 draws/frame (0 being made)");
Check(sample.EnteredWorld == false && sample.TimeToGameplaySec == null, "menu");
sample.ObserveText("700 draws/frame (90 being made)");
Check(sample.EnteredWorld == false, "compilation");
sample.ObserveText("800 draws/frame (0 being made)");
sample.ObserveText("10 draws/frame (0 being made)");
Check(sample.EnteredWorld == true && sample.TimeToGameplaySec >= 0, "entered world remains latched");
Check(sample.FirstFrameSeconds(null) >= 0 && sample.TryFinalize() == null, "first signal does not unlock FPS");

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
Check(larpStats is not null && Math.Abs(larpStats.Value.AvgFps - 60.2) < 0.1,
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
Check(await LauncherTelemetryClient.ReportHardwareAsync(new() { ConsentVersion = 2 }) &&
    !CaptureHandler.Authorized && CaptureHandler.Last.GetProperty("consentVersion").GetInt32() == 2,
    "anonymous hardware accepted without badge grant");
Check(await LauncherTelemetryClient.UpdateStarScoutConsentAsync(true, "test", syncOnly: true) &&
    CaptureHandler.Authorized && CaptureHandler.Last.GetProperty("syncOnly").GetBoolean() &&
    !CaptureHandler.Last.TryGetProperty("machineHash", out _), "migration is account only");
Check(await LauncherTelemetryClient.UpdateStarScoutConsentAsync(false, "test", syncOnly: false) &&
    !CaptureHandler.Last.GetProperty("consented").GetBoolean(), "withdrawal");
Check(!await LauncherTelemetryClient.UpdateStarScoutConsentAsync(true, "", syncOnly: false), "no anonymous account change");
Check(await LauncherTelemetryClient.FetchStarScoutDeviceCountAsync() == 15, "devices separate from grants");
const string page = "https://vi.ramirinko.top/stats/#whatsmyfps";
Check(LauncherTelemetryClient.BuildScoutAdviceUrl(false, "org/project", "RTX 4080") == page, "no consent, no parameters");
Check(LauncherTelemetryClient.BuildScoutAdviceUrl(true, null, "RTX 4080") ==
    page + "?gpu=RTX%204080&targetFps=30", "uncatalogued repo omitted");
var link = new Uri(LauncherTelemetryClient.BuildScoutAdviceUrl(true, "org/project", "Card #1 & #2"));
Check(link.Query == "" && link.Fragment == "#whatsmyfps?repo=org%2Fproject&gpu=Card%20%231%20%26%20%232&targetFps=30",
    "fragment only with escaped parameters");
CaptureHandler.Status = HttpStatusCode.ServiceUnavailable;
Check(!await LauncherTelemetryClient.ReportHardwareAsync(new()), "HTTP failure stays retryable");
Console.WriteLine($"{checks} scout checks passed");

internal sealed class CaptureHandler : HttpMessageHandler
{
    public static JsonElement Last { get; private set; }
    public static bool Authorized { get; private set; }
    public static HttpStatusCode Status { get; set; } = HttpStatusCode.OK;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Authorized = request.Headers.Authorization?.Scheme == "Bearer";
        if (request.Content is not null)
            Last = JsonSerializer.Deserialize<JsonElement>(await request.Content.ReadAsStringAsync(ct));
        return new HttpResponseMessage(Status)
        {
            Content = new StringContent("""{"ok":true,"starScoutGranted":false,"totals":{"devices":15,"starScouts":2}}""")
        };
    }
}
