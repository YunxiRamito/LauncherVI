using System.IO.Compression;
using LauncherVI.Engine;

if (args.Length != 1 || !Path.IsPathFullyQualified(args[0]))
    throw new ArgumentException("Pass an absolute temporary directory on the project drive.");

string root = Path.Combine(args[0], $"deploy-checks-{Guid.NewGuid():N}");
Directory.CreateDirectory(root);
Environment.SetEnvironmentVariable("LAUNCHER_VI_DATA", root);
int passed = 0;
void Check(bool condition, string message)
{
    if (!condition)
        throw new InvalidOperationException(message);
    passed++;
}

const string repo = "owner/port";
ScoutPersistenceChecks.Run(Check);
await MemoryCleanupChecks.RunAsync(Check);
Check(LauncherPipelineWarmup.IsLarpRepo("VGLALALA/vodka-rdna")
    && LauncherPipelineWarmup.IsLarpRepo("skuza-oss/vodka")
    && LauncherPipelineWarmup.IsLarpRepo("gimzzy/GimzzyLarp")
    && LauncherPipelineWarmup.IsLarpRepo("larpcity/larpcity-neo")
    && LauncherPipelineWarmup.IsLarpRepo("ByBogdy/victory-bogdy")
    && !LauncherPipelineWarmup.IsLarpRepo("owner/vodka-other")
    && !LauncherPipelineWarmup.IsLarpRepo("TrustNo1/Darner"), "VODKA and larp-family pipeline detection");
string cache = Path.Combine(root, "cache-diagnostic");
Directory.CreateDirectory(Path.Combine(cache, "pipelines"));
File.WriteAllBytes(Path.Combine(cache, "pipelines", "created-shaders.bin"), [1, 2, 3]);
Check(LauncherPipelineWarmup.DescribeCreatedFiles(cache).Contains("created-shaders.bin 3 B")
    && !LauncherPipelineWarmup.IndexStamp.Read(cache, true).Exists, "Shader bodies alone are not a pipeline index");
File.WriteAllBytes(Path.Combine(cache, "created-pipelines.bin"), [1, 2]);
Check(LauncherPipelineWarmup.DescribeCreatedFiles(cache).Contains("created-pipelines.bin 2 B")
    && LauncherPipelineWarmup.IndexStamp.Read(cache, true).Size == 2, "Pipeline bytes stay independent of shader bodies");

// warm-manifest-v2-<hash>.bin detection in both pipelines/blobs/ and root blobs/
string larpV2Cache = Path.Combine(root, "larp-v2-manifest");
Directory.CreateDirectory(Path.Combine(larpV2Cache, "pipelines", "blobs"));
File.WriteAllBytes(Path.Combine(larpV2Cache, "pipelines", "blobs", "warm-manifest-v2-deadbeef01.bin"), [1, 2, 3, 4]);
var larpV2Out = LauncherPipelineWarmup.OutputLarp(larpV2Cache, null);
Check(larpV2Out.Produced && larpV2Out.Evidence.Contains("warm-manifest-v2-deadbeef01.bin", StringComparison.Ordinal),
    "Larp warmup output recognizes pipelines/blobs/warm-manifest-v2-*.bin");
string larpV2RootBlob = Path.Combine(root, "larp-v2-root-blob");
Directory.CreateDirectory(Path.Combine(larpV2RootBlob, "blobs"));
File.WriteAllBytes(Path.Combine(larpV2RootBlob, "blobs", "warm-manifest-v2-abcdef02.bin"), [1, 2]);
Check(LauncherPipelineWarmup.OutputLarp(larpV2RootBlob, null).Produced,
    "Larp warmup output recognizes blobs/warm-manifest-v2-*.bin");

// Default cache mode migration (v4 -> shared) & external sibling default directories
var freshSettings = new LauncherSettings();
Check(freshSettings.Precompile.CacheMode == "shared", "New settings default to repo-shared cache mode");
var legacyV3 = System.Text.Json.JsonSerializer.Deserialize<LauncherSettings>(
    """{"Precompile":{"DefaultsVersion":3,"CacheMode":"perPort"}}""")!;
legacyV3.MarkShaderCompiled("demo/port", "v1");
legacyV3.RecordPipelineWarmAttempt("demo/port", "v1", cache);
legacyV3.MarkPipelineWarmed("demo/port", "v1", cache);
Check(legacyV3.IsPipelineWarm("demo/port", "v1", cache)
    && legacyV3.PipelineWarmAttempts("demo/port", "v1") == 1, "warm state exists before migration");
legacyV3.Normalize();
Check(!legacyV3.IsShaderCompiled("demo/port", "v1") && legacyV3.PipelineWarmAttempts("demo/port", "v1") == 0
      && !legacyV3.IsPipelineWarm("demo/port", "v1", cache), "migration clears completion and attempts for old paths");
string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
if (programFiles.Length > 0)
{
    string nestedGame = Path.Combine(programFiles, "Example", "Game");
    Check(LauncherSettings.DefaultDeployRootFor(nestedGame) == Path.Combine(LauncherPaths.DataDir, "ports")
        && LauncherSettings.DefaultShaderRootFor(nestedGame) == Path.Combine(LauncherPaths.DataDir, "shader-cache"),
        "protected ancestors fall back for both deployment and shader paths");
    string sibling = Path.Combine(programFiles + "2", "Example");
    Check(LauncherSettings.DefaultDeployRootFor(Path.Combine(sibling, "Game")) == Path.Combine(sibling, "LauncherVI-Ports"),
        "a similarly named sibling is not under Program Files");
}
Check(legacyV3.Precompile.DefaultsVersion >= 4 && legacyV3.Precompile.CacheMode == "shared",
    "DefaultsVersion < 4 migrates legacy perPort default to repo-shared once");
var explicitV4 = System.Text.Json.JsonSerializer.Deserialize<LauncherSettings>(
    """{"Precompile":{"DefaultsVersion":4,"CacheMode":"perPort"}}""")!;
explicitV4.Normalize();
Check(explicitV4.Precompile.CacheMode == "perPort",
    "Explicit perPort selection on DefaultsVersion >= 4 is preserved");
explicitV4.MarkPipelineWarmed("demo/larp", "v1", cache);
Check(explicitV4.IsPipelineWarm("demo/larp", "v1", cache)
    && !explicitV4.IsPipelineWarm("demo/larp", "v1", larpV2Cache),
    "record and compare pipeline indexes in the supplied contract directory");
var invalidCacheMode = System.Text.Json.JsonSerializer.Deserialize<LauncherSettings>(
    """{"Precompile":{"DefaultsVersion":4,"CacheMode":"bogus"}}""")!;
invalidCacheMode.Normalize();
Check(invalidCacheMode.Precompile.CacheMode == "shared",
    "Unknown CacheMode falls back to shared");

string sampleGameDir = Path.Combine(root, "Games", "GTAVI");
Check(string.Equals(LauncherSettings.DefaultDeployRootFor(sampleGameDir),
        Path.Combine(root, "Games", "LauncherVI-Ports"), StringComparison.OrdinalIgnoreCase)
    && string.Equals(LauncherSettings.DefaultShaderRootFor(sampleGameDir),
        Path.Combine(root, "Games", "LauncherVI-Cache"), StringComparison.OrdinalIgnoreCase),
    "Default deploy and shader roots sit as siblings outside gameDir");
var gameDirSettings = new LauncherSettings();
gameDirSettings.Precompile.Compiled[repo] = "v1|2026-12-20T00:00:00Z";
gameDirSettings.Precompile.PipelineWarm[repo] = "v1|1|2026-12-20T00:00:00Z|0|0|warm";
gameDirSettings.SetGameDirectory(sampleGameDir);
Check(gameDirSettings.Precompile.Compiled.Count == 0 && gameDirSettings.Precompile.PipelineWarm.Count == 0,
    "selecting a game directory clears completion records for the previous cache path");
var explicitShaderDirSettings = new LauncherSettings { ShaderRoot = Path.Combine(root, "fixed-cache") };
explicitShaderDirSettings.Precompile.Compiled[repo] = "v1|2026-12-20T00:00:00Z";
explicitShaderDirSettings.Precompile.PipelineWarm[repo] = "v1|1|2026-12-20T00:00:00Z|0|0|warm";
explicitShaderDirSettings.SetGameDirectory(sampleGameDir);
Check(explicitShaderDirSettings.Precompile.Compiled.ContainsKey(repo)
    && explicitShaderDirSettings.Precompile.PipelineWarm.ContainsKey(repo),
    "changing the game directory preserves cache progress when the explicit shader root stays the same");
if (OperatingSystem.IsWindows())
{
    string osDrive = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";
    string osRootGame = Path.Combine(osDrive, "GTAVI");
    Check(string.Equals(LauncherSettings.DefaultShaderRootFor(osRootGame),
            Path.Combine(LauncherPaths.DataDir, "shader-cache"), StringComparison.OrdinalIgnoreCase)
        && string.Equals(LauncherSettings.DefaultDeployRootFor(osRootGame),
            Path.Combine(LauncherPaths.DataDir, "ports"), StringComparison.OrdinalIgnoreCase),
        "Protected OS drive root falls back to LauncherPaths.DataDir instead of writing to C:\\");
}
string ports = Path.Combine(root, "ports");
string port = Path.Combine(ports, LauncherPaths.RepoSegment(repo));
string oldExe = Path.Combine(port, "old.exe");
string newExe = Path.Combine(port, "bin", "game.exe");
byte[] executable = File.ReadAllBytes(typeof(Program).Assembly.Location);

async Task<DeployOutcome> Deploy(string tag, string file, string hint, string[]? required = null, string target = repo,
    byte[]? payload = null)
{
    string dir = Path.Combine(LauncherPaths.DownloadDir, LauncherPaths.RepoSegment(target), tag);
    Directory.CreateDirectory(dir);
    bool single = file.EndsWith(".exe") && !file.Contains('/');
    string asset = single ? file : "port.zip";
    string archive = Path.Combine(dir, asset);
    payload ??= file.EndsWith(".exe") ? executable : System.Text.Encoding.UTF8.GetBytes(tag);
    if (single)
        File.WriteAllBytes(archive, payload);
    else
    {
        using var zip = ZipFile.Open(archive, ZipArchiveMode.Create);
        using var stream = zip.CreateEntry(file).Open();
        stream.Write(payload);
    }

    var adapter = new LauncherAdapter
    {
        Repo = target, Deployable = true,
        Launch = new AdapterLaunch { Exe = hint },
        Deploy = new AdapterDeploy { RequiredFiles = required?.ToList() ?? [] },
        Release = new AdapterRelease
        {
            Tag = tag,
            Assets = [new AdapterAsset
            {
                Name = asset, Size = new FileInfo(archive).Length, Url = $"https://example.invalid/{asset}",
            }],
        },
    };
    var job = new LauncherJob("deploy", tag, target);
    var outcome = await LauncherDeploy.DeployAsync(job, adapter, new LauncherCatalog(), false, CancellationToken.None);
    Check(outcome.Ok == (job.Snapshot().Progress.Percent == 100), "Only committed deployments reach 100%");
    Check(!Directory.EnumerateDirectories(ports).Any(path => path != port), "No stray port, staging or rollback tree");
    return outcome;
}

try
{
    // A skipped repository is neither current nor a failed deployment. The persisted
    // result drives both automatic update notices and the manual check panel.
    static string Text(string key) => key switch
    {
        "portUpdateSkipped" => "{0} skipped",
        "portUpdateChip" => "{0} available",
        _ => key,
    };
    var checkResult = System.Text.Json.JsonSerializer.Deserialize<UpdateCheckResult>("""{"CheckedCount":1}""")!;
    Check(checkResult.FormatSummary(Text) == "portUpdateNone", "Older results default to zero skipped repositories");
    checkResult.SkippedCount = 2;
    Check(checkResult.FormatSummary(Text) == "portUpdateNone · 2 skipped", "A partial comparison reports skips");
    checkResult.CheckedCount = 0;
    Check(checkResult.FormatSummary(Text) == "portUpdateNoComparison · 2 skipped", "No comparable versions is not up to date");
    checkResult.CheckedCount = 1;
    checkResult.Updates.Add(new UpdateCandidate { Repo = repo, LatestVersion = "v2" });
    var restored = System.Text.Json.JsonSerializer.Deserialize<UpdateCheckResult>(System.Text.Json.JsonSerializer.Serialize(checkResult))!;
    Check(restored.FormatSummary(Text) == "1 available · owner/port v2 · 2 skipped", "Updates and skips survive a restart together");

    // Repository update reminder deduplication: already-notified repo+version is suppressed on subsequent checks,
    // while a brand-new repo or a newer version of the same repo is still surfaced once.
    var notifiedMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    var firstBatch = new List<UpdateCandidate>
    {
        new() { Repo = "owner/port-a", LatestVersion = "20261219_1" },
        new() { Repo = "owner/port-b", LatestVersion = "0.8.1" },
    };
    var unnotified1 = UpdateSettings.FilterUnnotifiedUpdates(firstBatch, notifiedMap);
    Check(unnotified1.Count == 2, "First check surfaces all pending repository updates");
    Check(UpdateSettings.MarkUpdatesNotified(notifiedMap, unnotified1), "MarkUpdatesNotified records notified versions");
    Check(!UpdateSettings.MarkUpdatesNotified(notifiedMap, unnotified1), "Re-marking identical versions is a no-op");
    Check(UpdateSettings.FilterUnnotifiedUpdates(firstBatch, notifiedMap).Count == 0, "Already-reminded repositories are suppressed on repeat checks");
    var nextBatch = new List<UpdateCandidate>
    {
        new() { Repo = "owner/port-a", LatestVersion = "20261219_1" },
        new() { Repo = "owner/port-b", LatestVersion = "0.8.2" },
        new() { Repo = "owner/port-c", LatestVersion = "1.0.0" },
    };
    var unnotified2 = UpdateSettings.FilterUnnotifiedUpdates(nextBatch, notifiedMap);
    Check(unnotified2.Count == 2 &&
          unnotified2.Any(u => u.Repo == "owner/port-b" && u.LatestVersion == "0.8.2") &&
          unnotified2.Any(u => u.Repo == "owner/port-c" && u.LatestVersion == "1.0.0"),
        "Only newly updated or newly discovered repositories trigger a reminder");

    var legacy = System.Text.Json.JsonSerializer.Deserialize<LauncherSettings>("""{"Updates":{}}""")!.Normalize();
    var pending = UpdateSettings.FilterUnnotifiedUpdates([
        new() { Repo = " OWNER/Port-A ", LatestVersion = " 20261219_1 " }, firstBatch[0], firstBatch[1],
        new() { Repo = " ", LatestVersion = "v1" }, new() { Repo = "owner/blank", LatestVersion = " " }
    ], legacy.Updates.NotifiedRepoVersions);
    Check(pending.Count == 2, "Legacy preferences ignore empty and duplicate candidates");
    var beforeRestart = LauncherSettingsStore.Current;
    beforeRestart.Updates.LastResult = new UpdateCheckResult { Updates = firstBatch };
    Check(UpdateSettings.SourceLabels.SequenceEqual(["R2", "VI", "VIX", "VI-CC", "IP", "ghproxy.net", "gh-proxy", "GitHub"]) &&
          UpdateSettings.SourceLabels.All(label => UpdateSettings.NormalizePreferredSource(label.ToUpperInvariant()) == label),
          "All eight update source labels must survive settings normalization");
    Check(UpdateSettings.NormalizePreferredSource("GHPROXY") == "gh-proxy" &&
          UpdateSettings.NormalizePreferredSource("GhproxyNet") == "ghproxy.net" &&
          UpdateSettings.NormalizePreferredSource("invalid.example") == "",
          "Legacy proxy alias, new proxy alias and unknown source must remain distinct");
    beforeRestart.Updates.PreferredSource = " GHPROXY.NET ";
    UpdateSettings.MarkUpdatesNotified(beforeRestart.Updates.NotifiedRepoVersions, pending);
    Check(LauncherSettingsStore.Save(beforeRestart), "Persist delivery receipts");
    var settings = LauncherSettingsStore.Reload();
    Check(settings.Updates.PreferredSource == "ghproxy.net" && settings.Updates.LastResult?.Updates.Count == 2 &&
          UpdateSettings.FilterUnnotifiedUpdates(firstBatch, settings.Updates.NotifiedRepoVersions).Count == 0 &&
          UpdateSettings.FilterUnnotifiedUpdates(nextBatch, settings.Updates.NotifiedRepoVersions).Count == 2,
          "Reload preserves source, full panel, and case-insensitive version receipts");
    Console.WriteLine("PASS: persisted repository reminders and preferred update source");
    settings.Notifications.Volume = 20;
    Check(LauncherSettingsStore.Save(settings), "Seed an outstanding check");
    var stale = settings;
    settings = LauncherSettingsStore.Reload();
    settings.Notifications.Volume = 80;
    Check(LauncherSettingsStore.Save(settings) && !ReferenceEquals(stale, settings), "Change volume during the request");
    var snapshot = LauncherSettingsStore.ReadSnapshot();
    Check(!ReferenceEquals(snapshot, settings) && ReferenceEquals(settings, LauncherSettingsStore.Current),
        "A read-only tool must not invalidate live settings");
    var latest = new UpdateCheckResult { CheckedAt = "2026-12-26T08:01:00Z", CheckedCount = 2 };
    Check(LauncherSettingsStore.CommitUpdateCheck(latest, CancellationToken.None), "Commit a check against live state");
    var earlier = new UpdateCheckResult { CheckedAt = "2026-12-26T08:00:00Z" };
    Check(LauncherSettingsStore.CommitUpdateCheck(earlier, CancellationToken.None), "Discard an out-of-order response");
    bool cancelledCheck = false;
    try { LauncherSettingsStore.CommitUpdateCheck(new UpdateCheckResult(), new CancellationToken(true)); }
    catch (OperationCanceledException) { cancelledCheck = true; }
    settings = LauncherSettingsStore.Reload();
    Check(cancelledCheck && settings.Notifications.Volume == 80 && settings.Updates.LastCheckAt == latest.CheckedAt
          && settings.Updates.LastResult?.CheckedCount == 2, "Check must not revert unrelated settings or newer results");
    settings.DeployRoot = ports;
    var original = await Deploy("v1", "old.exe", "");
    Check(original.Ok && File.ReadAllBytes(oldExe).SequenceEqual(executable), "Single-exe install failed");
    string saved = File.ReadAllText(LauncherPaths.SettingsFile);
    void CheckOriginal()
    {
        Check(File.ReadAllBytes(oldExe).SequenceEqual(executable) && !File.Exists(newExe), "Old installation was replaced");
        Check(settings.FindInstalled(repo) == original.Port && LauncherSettingsStore.Current.FindInstalled(repo) == original.Port,
            "Old in-memory registration was lost");
        Check(File.ReadAllText(LauncherPaths.SettingsFile) == saved, "Old settings changed on disk");
    }

    var missing = await Deploy("missing", "wrapper/readme.txt", "game.exe");
    Check(!missing.Ok && missing.Error?.Contains("启动程序") == true, "Package without executable accepted");
    CheckOriginal();
    var text = await Deploy("text", "wrapper/bin/game.exe", "bin/game.exe", payload: "invalid"u8.ToArray());
    Check(!text.Ok && text.Error?.Contains("启动程序") == true, "Text with an exe extension accepted");
    CheckOriginal();
    var truncated = await Deploy("truncated", "game.exe", "", payload: executable[..(executable.Length / 2)]);
    Check(!truncated.Ok && truncated.Error?.Contains("启动程序") == true, "Truncated PE accepted");
    CheckOriginal();
    var external = await Deploy("external", "wrapper/readme.txt", oldExe);
    Check(!external.Ok, "An absolute hint pointing to the old executable was accepted");
    CheckOriginal();
    var incomplete = await Deploy("incomplete", "wrapper/bin/game.exe", "bin/game.exe", ["engine.dll"]);
    Check(!incomplete.Ok && incomplete.Error?.Contains("engine.dll") == true, "Missing dependency accepted");
    CheckOriginal();

    // On Windows, withholding FileShare.Delete blocks the atomic rename of settings.json.
    // Elsewhere use a directory at that path to force the same write failure.
    string path = LauncherPaths.SettingsFile;
    if (!OperatingSystem.IsWindows())
    {
        File.Move(path, path + ".hold");
        Directory.CreateDirectory(path);
    }
    try
    {
        using var held = OperatingSystem.IsWindows() ? File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read) : null;
        var selection = (settings.Ui.SelectedRepo, settings.Ui.SelectedVersion);
        var originalCompiled = settings.Precompile.Compiled;
        var originalUnsupported = settings.Precompile.Unsupported;
        var previousCheck = settings.Updates.LastResult;
        Check(!LauncherSettingsStore.CommitShaderMark(settings, repo, "replacement", unsupported: true)
              && ReferenceEquals(settings.Precompile.Unsupported, originalUnsupported)
              && !LauncherSettingsStore.CommitShaderMark(settings, repo, "replacement", unsupported: false)
              && ReferenceEquals(settings.Precompile.Compiled, originalCompiled),
            "Failed post-install shader marks restore both original maps");
        Check(!LauncherSettingsStore.CommitPort(new InstalledPort { Repo = repo, Version = "replacement" },
                  select: true, resetShaders: true)
              && selection == (settings.Ui.SelectedRepo, settings.Ui.SelectedVersion)
              && ReferenceEquals(settings.Precompile.Compiled, originalCompiled)
              && ReferenceEquals(settings.Precompile.Unsupported, originalUnsupported)
              && settings.FindInstalled(repo) == original.Port, "Failed switch must restore selection, build and shader maps");
        Check(!LauncherSettingsStore.CommitUpdateCheck(new UpdateCheckResult { CheckedAt = "2026-12-26T08:02:00Z" },
                  CancellationToken.None) && ReferenceEquals(settings.Updates.LastResult, previousCheck)
              && settings.Updates.LastCheckAt == latest.CheckedAt, "A failed update check must not advance the schedule");
        var failed = await Deploy("locked", "wrapper/bin/game.exe", "bin/game.exe");
        Check(!failed.Ok && failed.Error?.Contains("安装登记") == true, "Failed settings write reported as success");
        Check(!LauncherDeploy.Adopt(repo, port).Ok, "Adopt ignored a failed settings write");
        const string fresh = "owner/other";
        Check(!(await Deploy("new", "port.exe", "", target: fresh)).Ok && settings.FindInstalled(fresh) is null,
            "Failed first install left a registration");
    }
    finally
    {
        if (!OperatingSystem.IsWindows())
        {
            Directory.Delete(path);
            File.Move(path + ".hold", path);
        }
    }
    CheckOriginal();
    var updated = await Deploy("v2", "wrapper/bin/game.exe", "bin/game.exe", ["bin/game.exe"]);
    Check(updated.Ok && File.ReadAllBytes(newExe).SequenceEqual(executable) && !File.Exists(oldExe), "Valid update did not commit");
    var reloaded = LauncherSettingsStore.Reload().FindInstalled(repo);
    Check(reloaded is { Version: "v2", Exe: "bin/game.exe" } && reloaded.PortDir == port,
        "Stored entry must resolve from the final directory");
    var script = await Deploy("script", "wrapper/run.cmd", "run.cmd", payload: "@echo off"u8.ToArray());
    Check(script.Ok && script.Port?.Exe == "run.cmd", "Explicit script wrapper entry was rejected");
    // Save slots and workshop packages use the same directory helper without a registration callback.
    string replacement = Path.Combine(root, "replacement");
    Directory.CreateDirectory(replacement);
    File.WriteAllText(Path.Combine(replacement, "plain.txt"), "ok");
    string destination = Path.Combine(root, "destination");
    Directory.CreateDirectory(destination);
    File.WriteAllText(Path.Combine(destination, "stale.txt"), "old");
    LauncherPaths.ReplaceDirectory(replacement, destination);
    Check(File.ReadAllText(Path.Combine(destination, "plain.txt")) == "ok" &&
        !File.Exists(Path.Combine(destination, "stale.txt")) &&
        !Directory.EnumerateDirectories(root, "destination.rollback-*").Any(), "Plain replacement regressed");
    Console.WriteLine($"PASS: {passed} deployment checks");
}
finally
{
    Directory.Delete(root, recursive: true);
}
