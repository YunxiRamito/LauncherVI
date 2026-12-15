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
await MemoryCleanupChecks.RunAsync(Check);
Check(LauncherPipelineWarmup.IsLarpRepo("VGLALALA/vodka-rdna")
    && LauncherPipelineWarmup.IsLarpRepo("skuza-oss/vodka")
    && !LauncherPipelineWarmup.IsLarpRepo("owner/vodka-other")
    && !LauncherPipelineWarmup.IsLarpRepo("TrustNo1/Darner"), "VODKA pipeline family");
string cache = Path.Combine(root, "cache-diagnostic");
Directory.CreateDirectory(Path.Combine(cache, "pipelines"));
File.WriteAllBytes(Path.Combine(cache, "pipelines", "created-shaders.bin"), [1, 2, 3]);
Check(LauncherPipelineWarmup.DescribeCreatedFiles(cache).Contains("created-shaders.bin 3 B")
    && !LauncherPipelineWarmup.IndexStamp.Read(cache, true).Exists, "Shader bodies alone are not a pipeline index");
File.WriteAllBytes(Path.Combine(cache, "created-pipelines.bin"), [1, 2]);
Check(LauncherPipelineWarmup.DescribeCreatedFiles(cache).Contains("created-pipelines.bin 2 B")
    && LauncherPipelineWarmup.IndexStamp.Read(cache, true).Size == 2, "Pipeline bytes stay independent of shader bodies");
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

    var settings = LauncherSettingsStore.Current;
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
