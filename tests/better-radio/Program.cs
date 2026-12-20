using System.Collections.Concurrent;
using System.Reflection;
using System.Text.Json.Nodes;
using Bridge = LauncherVI.BetterRadioBridge;

// These checks run against the same source as the launcher. No installed game or vendor executable is needed.
if (!OperatingSystem.IsWindows())
    throw new PlatformNotSupportedException("The bridge validates Windows drive paths.");

// Run in a dedicated test process. Redirect only its application base before the bridge resolves its fixed tool path.
var sandbox = Directory.CreateTempSubdirectory("BR-");
AppContext.SetData("APP_CONTEXT_BASE_DIRECTORY", sandbox.FullName + Path.DirectorySeparatorChar);

int passed = 0;
var failures = new List<string>();
void Check(bool ok, string name)
{
    if (ok) passed++;
    else failures.Add(name);
}

const string version = "0.1.0-preview.3";
const long music = 158448164, fonts = 14617982;
const string toolHash = "5413AAB0CB4EA4B8596E404950A0C3735592439EE49E2A160110571FA92605F1";
const string vodka = "skuza-oss/vodka", larp = "gamingwithhomie/larp";
var build = new Bridge.Target(vodka, "0.8.1", "universal", @"D:\联调 目录\skuza-oss_vodka\0.8.1\universal", "vodka.exe");

Check(Bridge.ValidToolDigest(2425344, toolHash), "pinned tool");
Check(!Bridge.ValidToolDigest(2425343, toolHash), "wrong length");
Check(!Bridge.ValidToolDigest(2425344, "0" + toolHash[1..]), "same length, wrong digest");

// The independently pinned metadata catches crossed IDs, swapped same-size binaries and missing targets.
var targets = new JsonArray();
void Target(string repo, string tag, string id, string edition, long length, string sha256)
{
    string fileName = repo == vodka ? "vodka.exe" : "larp.exe";
    string suffix = Path.Combine(repo.Replace('/', '_'), tag, id);
    var candidate = new Bridge.Target(repo, tag, id, Path.Combine(@"D:\联调 目录", suffix), fileName);
    Check(Bridge.Supports(candidate) && Bridge.ValidDirectory(candidate), $"supported {repo}/{tag}/{id}");
    targets.Add(new JsonObject {
        ["repo"] = repo, ["version"] = tag, ["buildId"] = id, ["fileName"] = fileName,
        ["suffix"] = suffix, ["edition"] = edition, ["sizeBytes"] = length, ["sha256"] = sha256,
        ["runtimeVerified"] = false
    });
}
Target(larp, "20261217_3", "arc", "vi-larp-1.4-Arc-rc.2", 32440320, "91AF2ADC98063129546BB9212B7E3F93941BB06A3DF34CE29268DEE5CE649FB1");
Target(larp, "20261217_2", "amd", "vi-larp-1.4-AMD-rc.2", 32441856, "490F6707DBDA926EFC8C4BCF45C3C96EC4D68E4EDC057D02CA96E2DAA4550167");
Target(larp, "20261217_1", "nvidia", "vi-larp-1.4-NVIDIA-rc.2", 32440320, "37D4ADB13E9627A1068AED18F49B8676E58EC50B3152228C308A92DE8FA897D2");
Target(vodka, "0.8.1", "universal", "vi-vodka-0.8.1", 37704704, "F48D913F99A127C7F398F8F8F375A77FC6ED1D9192754C05B188052CDEFDA0A5");
Target(vodka, "0.8.0", "universal", "vi-vodka-0.8.0", 37704704, "833DF1D51AF9DB949B906F35FCC8F1EF8FB3BC53429C75BC137A3B8993B09BE9");
Target(vodka, "0.7.7", "universal", "vi-vodka-0.7.7", 36607488, "185F9C0A669D08FD0C0A15D0C1CEE5BC3661D1EEAE5AAADB870FB01C43A14185");
Target(vodka, "0.7.6", "universal", "vi-vodka-0.7.6", 30581760, "A9E9DE63B5BA54604B1FAD86ADB5F776DAC4CED64834AC7D458F73F0EDE126BE");
Target(vodka, "0.7.5", "universal", "vi-vodka-0.7.5", 30445568, "515E2AF1BBC04FD883DA3E09D1CADDBEEA08D98D00512F2847443D778A55262D");
Target("larp-more-better/larp-more-better", "0.6.3", "universal", "vi-lmb-0.6.3", 27229696, "516AB4598A7FFEC2CD3BE7A88606A6DC07D7FD79845CC230AFEF5A9852207405");
var catalog = new JsonObject { ["protocol"] = 1, ["version"] = version, ["operation"] = "targets", ["targets"] = targets };
Check(Bridge.ValidTargets(catalog.ToJsonString()), "complete target catalog");
targets[3]!["sha256"] = targets[4]!["sha256"]!.GetValue<string>();
Check(!Bridge.ValidTargets(catalog.ToJsonString()), "same-size Vodka 0.8.0 in 0.8.1");
targets.RemoveAt(3);
Check(!Bridge.ValidTargets(catalog.ToJsonString()), "missing target");
targets.Add(targets[0]!.DeepClone());
Check(!Bridge.ValidTargets(catalog.ToJsonString()), "duplicate target");

foreach (var invalid in new[] {
    build with { Repo = "other/vodka" }, build with { Version = "0.8.2" }, build with { BuildId = "amd" },
    build with { FileName = @"..\vodka.exe" }, build with { FileName = "larp.exe" },
    new Bridge.Target(larp, "20261217_3", "nvidia", build.Directory, "larp.exe")
})
    Check(!Bridge.Supports(invalid), $"unlisted {invalid.Repo}/{invalid.Version}/{invalid.BuildId}/{invalid.FileName}");
foreach (var path in new[] {
    "", @"skuza-oss_vodka\0.8.1\universal", @"D:\vodka", @"D:\skuza-oss_vodka\0.8.0\universal",
    @"D:\skuza-oss_vodka\0.8.1\amd", @"\\server\shared\skuza-oss_vodka\0.8.1\universal",
    @"\\?\D:\skuza-oss_vodka\0.8.1\universal", @"D:\other\..\skuza-oss_vodka\0.8.1\universal",
    @"D:\" + new string('a', 170) + @"\skuza-oss_vodka\0.8.1\universal"
})
    Check(!Bridge.ValidDirectory(build with { Directory = path }), "invalid directory " + path);

var previous = build with { Version = "0.8.0", Directory = build.Directory.Replace("0.8.1", "0.8.0") };
var unsupported = build with { Version = "0.8.1.1" };
Check(Bridge.SelectTargets([build, previous, unsupported, build], null).SequenceEqual([build, previous]),
    "workshop menu lists distinct supported builds");
Check(Bridge.SelectTargets([previous, build], build).SequenceEqual([build]), "installed card stays pinned");
Check(Bridge.SelectTargets([previous], build).Length == 0, "removed card cannot fall back to another build");
Check(Bridge.SelectTargets([unsupported, build], unsupported).Length == 0, "unsupported card does not select another build");
Check(Bridge.SelectTargets([build], build with { FileName = "other.exe" }).Length == 0, "replaced entry does not match a stale card");

var capabilities = JsonNode.Parse("""
    {
      "protocol":1, "tool":"BetterRadio.VI", "version":"0.1.0-preview.3", "tier":"integration",
      "operations":["capabilities","targets","status","probe","install","repair","disable","enable","uninstall","recover"],
      "downloadDefault":false, "runtimeVerified":false,
      "payloadSha256":"DDABAD249DD09DFA70D2040303214D39B8E75839B0AA180DBE5F00B9FD58501B",
      "music":{"file":"electron-v45.6.2-win32-x64.zip","bytes":158448164,
               "sha256":"0AA6BF239DEC143CFF672FF7E86FF8C1D4FF27B6539F604758D0607403905290"},
      "fonts":{"file":"Better-Radio-Fonts-v1.zip","bytes":14617982,
               "sha256":"84C0B5F07B0A1F84CDB47524750C619BF044F7367AC7DC0FD103BE6DB2FCE6DC"}
    }
    """)!.AsObject();
Check(Bridge.ValidCapabilities(capabilities.ToJsonString()), "protocol 1 capabilities");
string Changed(JsonObject source, string name, JsonNode? value)
{
    var copy = source.DeepClone();
    copy[name] = value;
    return copy.ToJsonString();
}
Check(!Bridge.ValidCapabilities(Changed(capabilities, "downloadDefault", true)), "default download rejected");
Check(!Bridge.ValidCapabilities(Changed(capabilities, "runtimeVerified", true)), "unverified runtime claim");
Check(!Bridge.ValidCapabilities(Changed(capabilities, "version", "0.1.0")), "unknown tool revision");
capabilities["music"]!["bytes"] = music + 1;
Check(!Bridge.ValidCapabilities(capabilities.ToJsonString()), "component size mismatch");

JsonObject Receipt(string operation, string action, string status, string state, string planned = "") => new()
{
    ["protocol"] = 1, ["version"] = version, ["operation"] = operation, ["action"] = action,
    ["code"] = 0, ["status"] = status, ["edition"] = "vi-vodka-0.8.1",
    ["state"] = state, ["plannedState"] = planned, ["service"] = "ready",
    ["allowed"] = operation == "probe", ["plan"] = operation == "probe" ? new string('A', 64) : "",
    ["musicBytes"] = 0, ["fontsBytes"] = 0, ["sharedPrepared"] = false, ["runtimeVerified"] = false
};
var status = Receipt("status", "status", "inspected", "enabled");
Bridge.Result Read(string json, int exit = 0) => Bridge.ParseResult(build, "status", "status", exit, json);
string inspected = status.ToJsonString();
Check(Read(inspected) is { Status: "inspected", State: "enabled", Service: "ready", ExitCode: null }, "read-only status");
foreach (var key in status.Select(field => field.Key))
{
    var incomplete = status.DeepClone().AsObject();
    incomplete.Remove(key);
    Check(Read(incomplete.ToJsonString()).Status == "recheck", "missing " + key);
}
foreach (var (reason, json) in new[] {
    ("empty", ""), ("truncated", "{"), ("two receipts", inspected + "\n" + inspected),
    ("duplicate key", "{\"protocol\":1," + inspected[1..]), ("oversized", new string(' ', 65536) + inspected)
})
    Check(Read(json) is { Status: "recheck", ExitCode: null }, "invalid status: " + reason);
foreach (var (key, value) in new (string, JsonNode?)[] {
    ("protocol", 2), ("version", "0.0.1"), ("code", "0"), ("operation", "probe"), ("action", "install"),
    ("edition", "vi-vodka-0.8.0"), ("runtimeVerified", true), ("allowed", true), ("sharedPrepared", true),
    ("musicBytes", -1), ("state", "unknown"), ("plan", new string('F', 64)), ("plannedState", "enabled")
})
    Check(Read(Changed(status, key, value)) is { Status: "recheck", ExitCode: null }, "invalid status: " + key);
Check(Read(inspected, 12) is { Status: "recheck", ExitCode: null }, "conflicting exit code");
var failure = Receipt("status", "status", "vise_review_required", "unknown");
failure["code"] = 12;
failure["edition"] = "";
Check(Read(failure.ToJsonString(), 12) is { Status: "needs_attention", ExitCode: 12, ViseReviewRequired: true },
    "verified VISE conflict before target resolution");
Check(!Read(Changed(failure, "status", "ownership_conflict"), 12).ViseReviewRequired, "other ownership issues are not VISE conflicts");
Check(Read(failure.ToJsonString(), 11) is { Status: "recheck", ExitCode: null }, "mismatched failure code");
Check(Read(Changed(failure, "code", 42), 42).ExitCode is null, "unknown error code not exposed");

var probe = Receipt("probe", "install", "ready", "absent", "enabled");
probe["service"] = "missing";
probe["musicBytes"] = music;
probe["fontsBytes"] = fonts;
var consent = Bridge.ParseProbe(build, "install", 0, probe.ToJsonString());
Check(consent is { MusicBytes: music, FontsBytes: fonts, Service: "missing" }, "first install sizes");
if (consent is not null)
{
    Check(Bridge.ValidApproval(consent, new(DownloadConsent: true)), "explicit component consent");
    Check(Bridge.NeedsComponents(consent) && !Bridge.NeedsComponents(consent with {
        MusicBytes = 0, FontsBytes = 0, Service = "ready" }), "ready shared service needs no downloads");
    var fetched = new List<Bridge.Component>();
    var components = new Bridge(() => build)
    {
        ComponentRoot = sandbox.FullName,
        FetchComponent = (pkg, destination, notify, cancellation) =>
        {
            fetched.Add(pkg);
            File.WriteAllText(destination, "fixture");
            notify(pkg.Bytes, pkg.Bytes);
            return Task.CompletedTask;
        }
    };
    string folder;
    using (var files = components.FetchComponentsAsync(null, default).GetAwaiter().GetResult())
    {
        folder = Path.GetDirectoryName(files.Music)!;
        Check(File.Exists(files.Music) && File.Exists(files.Fonts) && fetched.Count == 2 &&
            fetched[0].Bytes == music && fetched[1].Bytes == fonts && fetched.All(c =>
                c.Address.AbsoluteUri == "https://dl.ramirinko.top/workshop/data/better-radio/" + version + "/" + c.Name &&
                c.Sha256.Length == 64), "two fixed first-party offline resources");
    }
    Check(!Directory.Exists(folder), "paired download cleaned after use");
    Check(Bridge.ValidApproval(consent, new()), "local-only consent");
    Check(Bridge.ValidApproval(consent, new(false, @"D:\Media files\Music.zip", @"D:\中文\Fonts.zip")), "offline pair");
    Check(!Bridge.ValidApproval(consent, new(false, @"D:\Music.zip", @"D:\MUSIC.zip")), "same offline file");
    Check(!Bridge.ValidApproval(consent, new(MusicZip: @"D:\Music.zip")), "incomplete offline pair");
    Check(!Bridge.ValidApproval(consent, new(MusicZip: "Music.zip", FontsZip: @"D:\Fonts.zip")), "relative offline path");
    Check(!Bridge.ValidApproval(consent, new(true, @"D:\Music.zip", @"D:\Fonts.zip")), "online and offline mutually exclusive");
}
foreach (var (key, value) in new (string, JsonNode?)[] {
    ("plan", new string('A', 63)), ("plan", new string('a', 64)), ("plan", new string('G', 64)),
    ("allowed", false), ("status", "inspected"), ("state", "disabled"), ("plannedState", "disabled"),
    ("action", "repair"), ("operation", "status"), ("edition", "vi-vodka-0.8.0"),
    ("sharedPrepared", true), ("musicBytes", -1), ("fontsBytes", -1), ("service", "unknown")
})
    Check(Bridge.ParseProbe(build, "install", 0, Changed(probe, key, value)) is null, $"reject probe {key}={value}");
Check(Bridge.ParseProbe(build, "install", 12, probe.ToJsonString()) is null, "nonzero exit with ready probe");

foreach (var (action, before, after, expected) in new[] {
    ("install", "absent", "enabled", "installed"), ("enable", "disabled", "enabled", "enabled"),
    ("disable", "enabled", "disabled", "disabled"), ("uninstall", "disabled", "absent", "uninstalled"),
    ("repair", "incomplete", "disabled", "repaired"), ("repair", "disabled", "disabled", "repaired"),
    ("recover", "interrupted", "enabled", "recovered")
})
{
    var plan = Receipt("probe", action, "ready", before, after);
    var preview = Bridge.ParseProbe(build, action, 0, plan.ToJsonString());
    Check(preview?.PlannedState == after, $"{action} {before} → {after}");
    if (preview is null) continue;
    if (after != "enabled" || action == "recover")
        Check(!Bridge.ValidApproval(preview, new(DownloadConsent: true)), $"no download for {action} {before}");
    if (action == "repair")
    {
        Check(Bridge.ParseProbe(build, action, 0, Changed(plan, "plannedState", "enabled")) is null, "repair cannot enable");
        Check(Bridge.ParseProbe(build, action, 0, Changed(plan, "musicBytes", music)) is null, "disabled repair cannot fetch");
    }

    var final = Receipt(action, action, expected, after, after);
    string Result(string json) => Bridge.ParseResult(build, action, action, 0, json, preview).Status;
    Check(Result(final.ToJsonString()) == expected, $"{action} confirmed");
    Check(Result(Changed(final, "status", "unchanged")) == "unchanged", $"{action} already applied");
    Check(Bridge.ParseResult(build, action, action, 0, final.ToJsonString()).Status == "recheck", $"{action} needs a plan");
    Check(Bridge.ParseResult(build, action, action, 0, final.ToJsonString(),
        preview with { Build = build with { Version = "0.8.0" } }).Status == "recheck", $"{action} other build's plan");
    Check(Bridge.ParseResult(build, action, action, 0, final.ToJsonString(),
        preview with { Action = "status" }).Status == "recheck", $"{action} other action's plan");
    Check(Result(Changed(final, "edition", "vi-vodka-0.8.0")) == "recheck", $"{action} wrong build");
    Check(Result(Changed(final, "plannedState", "interrupted")) == "recheck", $"{action} changed plan");
    Check(Result(Changed(final, "state", "interrupted")) == "recheck", $"{action} inconsistent state");
    Check(Result(Changed(final, "allowed", true)) == "recheck", $"{action} returned a probe");
    if (after != "enabled")
        Check(Result(Changed(final, "sharedPrepared", true)) == "recheck", $"{action} cannot prepare shared data while disabled");
    if (after == "enabled" && action != "recover")
        Check(Result(Changed(final, "service", "missing")) == "recheck", $"{action} missing service");
}

// The process adapter must finish reading a malformed pipe so the other end cannot block on a full buffer.
var drain = typeof(Bridge).GetMethod("DrainLinesAsync", BindingFlags.NonPublic | BindingFlags.Static)!
    .CreateDelegate<Func<Stream, int, Func<string, bool>, Task<bool>>>();
void Pipe(byte[] bytes, bool accepted, string name)
{
    using var input = new MemoryStream(bytes);
    bool result = drain(input, 1, line => line == inspected).GetAwaiter().GetResult();
    Check(result == accepted && input.Position == input.Length, name);
}
var line = System.Text.Encoding.UTF8.GetBytes(inspected);
Pipe([.. line, 13, 10], true, "one CRLF receipt");
Pipe([.. line, 10, .. line, 10], false, "duplicate stdout");
Pipe([0xff, 10, .. new byte[9000]], false, "invalid UTF-8 drains to EOF");
Pipe(new byte[70000], false, "oversized line drains to EOF");

var ui = new TestContext();
SynchronizationContext.SetSynchronizationContext(ui);
var tool = Path.Combine(sandbox.FullName, "tools", "BetterRadio", "BetterRadio.VI.exe");
var selected = build;
var bridge = new Bridge(() => selected);
var results = new List<Bridge.Result>();
try
{
    if (Bridge.ToolPresent) throw new InvalidOperationException("Refusing to test with a real tool present.");
    ui.Run(bridge.StatusAsync(results.Add));
    Check(results is [{ Status: "recheck", ExitCode: null }], "missing tool cannot report success");
    results.Clear();

    // Same size, entirely zero-filled and deliberately not an executable. No game entry exists in this fixture.
    Directory.CreateDirectory(Path.GetDirectoryName(tool)!);
    using (var fake = File.Open(tool, FileMode.CreateNew, FileAccess.Write))
        fake.SetLength(2425344);
    Check(Bridge.ToolPresent, "isolated tool fixture found");
    ui.Run(bridge.RunAsync("install", (_, _) => throw new Exception("Unexpected confirmation"), results.Add));
    Check(results is [{ Status: "recheck", ExitCode: null }], "invalid tool cannot offer installation");
    results.Clear();

    // Hold UI continuations while switching away and back. Target equality alone cannot reject the stale response.
    var pending = bridge.StatusAsync(results.Add);
    // A worker may have finished before the first await on a heavily loaded test host.
    for (int retry = 0; pending.IsCompletedSuccessfully && retry < 3; retry++)
    {
        results.Clear();
        pending = bridge.StatusAsync(results.Add);
    }
    Check(bridge.Busy, "pending query owns the bridge");
    var concurrent = bridge.StatusAsync(results.Add);
    Check(concurrent.Exception?.InnerException is InvalidOperationException, "overlapping query refused");
    selected = build with { Version = "0.8.0", Directory = build.Directory.Replace("0.8.1", "0.8.0") };
    bridge.Invalidate();
    selected = build;
    bridge.Invalidate();
    ui.Run(pending);
    bridge.DrainAsync().GetAwaiter().GetResult();
    Check(!bridge.Busy && results.Count == 0, "A → B → A drops stale result and releases bridge");
    ui.Run(bridge.StatusAsync(results.Add));
    Check(results.Count == 1 && results[0].Build == build, "new query still reaches current selection");
    results.Clear();
    selected = build with { Version = "unsupported" };
    ui.Run(bridge.RunAsync("install", (_, _) => throw new Exception("Unexpected prompt"), results.Add));
    Check(results is [{ Status: "needs_attention", ExitCode: null }], "unsupported target refused locally");
}
finally
{
    SynchronizationContext.SetSynchronizationContext(null);
    sandbox.Delete(recursive: true);
}

foreach (string failureName in failures) Console.Error.WriteLine("FAIL " + failureName);
Console.WriteLine($"Better Radio bridge: {passed} passed, {failures.Count} failed.");
return failures.Count == 0 ? 0 : 1;

sealed class TestContext : SynchronizationContext
{
    private readonly BlockingCollection<(SendOrPostCallback Callback, object? State)> _queue = new();
    public override void Post(SendOrPostCallback d, object? state) => _queue.Add((d, state));

    public void Run(Task task)
    {
        while (!task.IsCompleted)
        {
            if (!_queue.TryTake(out var next, TimeSpan.FromSeconds(10)))
                throw new TimeoutException("Timed out waiting for the bridge UI continuation.");
            next.Callback(next.State);
        }
        task.GetAwaiter().GetResult();
    }
}
