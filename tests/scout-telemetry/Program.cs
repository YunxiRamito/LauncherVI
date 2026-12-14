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
Check(ScoutCapture.Fps(400) == 400 && ScoutCapture.Fps(401) == null && ScoutCapture.Fps(double.NaN) == null, "fps bounds");
Check(ScoutCapture.Seconds(86_400) == 86_400 && ScoutCapture.Seconds(86_401) == null, "duration bounds");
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
