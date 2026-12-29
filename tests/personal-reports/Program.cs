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
    Console.WriteLine($"Personal reports: {checks} checks passed");
}
finally { File.Delete(file); }

namespace LauncherVI.Engine
{
    internal static class LauncherIntegrity { internal static bool IsLow => false; }
}
