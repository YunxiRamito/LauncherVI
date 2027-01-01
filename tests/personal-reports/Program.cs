using LauncherVI.Engine;
using LauncherVI.Mcp;

var directory = Environment.GetEnvironmentVariable("GTAVI_TMP") ?? Path.GetTempPath();
var file = Path.Combine(directory, $"reports-{Guid.NewGuid():N}.json");
int checks = 0;
void Check(bool condition, string label)
{
    if (!condition) throw new Exception(label);
    checks++;
}
var now = DateTimeOffset.UtcNow;
var first = new PersonalRun(Guid.NewGuid(), "demo/one", "v1", now, 300, 0, false, false, null);
var stats = new PersonalMetrics(61, null, 42, 4, 6, 0.5, 60, 62, "1920x1080", null, null, 120);
var favorite = new ReportBookmark(first.Repo, first.Build);
PersonalRunHistory Store(Func<PersonalRunHistory, PersonalRunHistory>? change = null) =>
    PersonalRunHistory.ReadOrUpdate(file, change);
try
{
    Check(Store().Runs.Length == 0 && !File.Exists(file), "Reading a new profile must not create data");
    Store(x => x.Append(first));
    Check(Store().LastMeasuredFps("demo/one") is null, "Basic history has no implied FPS");
    Store(x => x.WithMetrics(first.Id, stats));
    Store(x => x.SetBookmark(favorite, true));
    Check(Store().LastMeasuredFps("DEMO/ONE", "v1") == 61, "Local FPS roundtrip");
    Check(Store().LastMeasuredFps("demo/one", "v2") is null, "Version isolation");
    Check(Store().LastMeasuredFps("demo/two") is null, "Repository isolation");
    foreach (var invalid in new[] { first with { Forced = true }, first with { BeforeWindow = true },
                 first with { ExitCode = -1 }, first with { Seconds = 12 }, first with { Seconds = null } })
        Check(PersonalRunHistory.Empty.Append(invalid with { Metrics = stats }).LastMeasuredFps(first.Repo) is null,
            "Short, unknown and unsuccessful runs must not influence recommendations");
    Check(PersonalRunHistory.Empty.Append(first with { Metrics = stats with { Presented = 120 } })
        .LastMeasuredFps(first.Repo) is null, "Never use inferred frame generation FPS");
    Store(h => h with { Runs = [] });
    Store(h => h.WithMetrics(first.Id, stats));
    Check(Store().Runs.Length == 0 && Store().Bookmarks.Single() == favorite,
        "Clear history preserves bookmarks and ignores late samples");
    Parallel.For(0, 8, i => Store(h => h.Append(first with { Id = Guid.NewGuid(), Ended = now.AddMinutes(i) })));
    Check(Store().Runs.Length == 8, "Concurrent updates keep all reports");
    var latest = Store();
    for (int i = 8; i < 60; i++)
        latest = latest.Append(first with { Id = Guid.NewGuid(), Ended = now.AddMinutes(i) });
    Check(latest.Runs.Length == PersonalRunHistory.Limit && latest.Runs[0].Ended == now.AddMinutes(59),
        "Bounded newest-first retention");
    Check(latest.Append(latest.Runs[0]).Runs.DistinctBy(x => x.Id).Count() == PersonalRunHistory.Limit,
        "No duplicate reports");
    var diagnostics = McpGameRunDiagnostics.Build(latest, "崩溃点：larp-image.dll+0x22106e0", now.AddHours(1));
    Check(diagnostics["ok"]?.GetValue<bool>() == true &&
          diagnostics["available"]?.GetValue<bool>() == true &&
          diagnostics["latestRun"]?["repository"]?.GetValue<string>() == "demo/one" &&
          diagnostics["latestRun"]?["evidence"]?.GetValue<string>()?.Contains("larp-image.dll") == true,
        "Run diagnostics projects safe latest run and bounded evidence");
    Check(!diagnostics.ToJsonString().Contains("G:\\", StringComparison.Ordinal) &&
          !diagnostics.ToJsonString().Contains("processId", StringComparison.OrdinalIgnoreCase),
        "Run diagnostics never exposes paths or process identifiers");
    Check(McpGameRunDiagnostics.Build(PersonalRunHistory.Empty, null, now)["available"]?.GetValue<bool>() == false,
        "Run diagnostics reports missing history without creating a file");
    foreach (string bad in new[] { "{", """{"Schema":2,"Runs":[],"Bookmarks":[]}""", "null" })
    {
        File.WriteAllText(file, bad);
        try { Store(h => h.Append(first)); throw new Exception("Unreadable file was overwritten"); }
        catch (Exception e) when (e is System.Text.Json.JsonException or InvalidDataException) { }
        Check(File.ReadAllText(file) == bad, "Preserve unknown or malformed files");
    }
    var session = new LauncherVI.PersonalReports<object>(() => file,
        (_, _) => throw new InvalidOperationException("view"), _ => throw new IOException("log"));
    await session.ReadAsync();
    Check(session.Failed && !session.Busy, "damaged history releases busy state");
    File.Delete(file);
    await session.ReadAsync();
    Check(!session.Failed && !session.Busy, "retry after repair");
    object a = new(), b = new(), c = new();
    Task Exit(object key, string version) => session.ExitAsync(key, first.Repo, version, 0, 300, now, false, false);
    await session.SampleAsync(a, stats, () => true);
    await Exit(b, "v2");
    await Exit(a, "v1");
    await Exit(a, "duplicate");
    await session.SampleAsync(b, stats with { Fps = 72 }, () => true);
    Check(Store().Runs.Length == 2 && Store().Runs.Single(r => r.Build == "v1").Metrics?.Fps == 61 &&
        Store().Runs.Single(r => r.Build == "v2").Metrics?.Fps == 72, "both arrival orders preserve attempt identity");
    bool consent = true;
    await session.SampleAsync(c, stats, () => consent);
    consent = false;
    await Exit(c, "v3");
    Check(Store().Runs.Single(r => r.Build == "v3").Metrics is null, "revocation before exit discards sample");
    object identity = new();
    using var lifetime = new CancellationTokenSource();
    int epoch = 0;
    bool allowed = true;
    LauncherVI.RunConsent Capture() => new(() => identity, () => epoch, () => allowed, lifetime.Token);
    var original = Capture();
    Check(original.Current(), "initial consent");
    object previous = new();
    await session.SampleAsync(previous, stats, original.Current);
    identity = new();
    await Exit(previous, "v4");
    await session.SampleAsync(previous, stats, original.Current);
    Check(!original.Current() && Store().Runs.Single(r => r.Build == "v4").Metrics is null,
        "changed login drops both buffered and late sample");
    var revoked = Capture();
    allowed = false;
    var disabled = Capture();
    Check(!revoked.Current(), "declined consent");
    epoch++;
    allowed = true;
    Check(!disabled.Current() && !revoked.Current(), "new consent does not revive old capture");
    var closed = Capture();
    lifetime.Cancel();
    Check(!closed.Current(), "closed lifetime");
    await session.UpdateAsync(h => h with { Runs = [] });
    await session.SampleAsync(a, stats, () => true);
    Check(Store().Runs.Length == 0 && !session.Busy, "late sample cannot resurrect cleared history");
    Console.WriteLine($"Personal reports: {checks} checks passed");
}
finally { File.Delete(file); }

namespace LauncherVI.Engine
{
    internal static class LauncherIntegrity { internal static bool IsLow => false; }
}
