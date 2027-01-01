using LauncherVI;
using LauncherVI.Engine;

int count = 0;
void Check(bool ok, string message)
{
    if (!ok) throw new Exception(message);
    count++;
}

Check(await KnownGoodRun.ProbeAsync(() => true, default), "available comparison");
Check(!await KnownGoodRun.ProbeAsync(() => false, default), "missing comparison");
Check(!await KnownGoodRun.ProbeAsync(() => throw new UnauthorizedAccessException(), default), "denied comparison");
using (var stop = new CancellationTokenSource())
{
    stop.Cancel();
    int calls = 0;
    Check(!await KnownGoodRun.ProbeAsync(() => ++calls > 0, stop.Token) && calls == 0, "closed before probe");
}
var releaseProbe = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
try
{
    Check(!await KnownGoodRun.ProbeAsync(() => releaseProbe.Task.GetAwaiter().GetResult(), default)
        .WaitAsync(TimeSpan.FromSeconds(3)), "blocked comparison does not suppress crash dialog");
}
finally { releaseProbe.TrySetResult(true); }

const int deviceLost = unchecked((int)0x887A0005);
Check(LaunchExitPolicy.IsStartupFailure(deviceLost, 90, true, false, null), "slow failure before first window");
Check(LaunchExitPolicy.IsStartupFailure(1, 2, false, false, null), "Series S startup grace boundary");
Check(!LaunchExitPolicy.IsStartupFailure(1, 2.01, false, false, null), "outside startup grace");
Check(!LaunchExitPolicy.IsStartupFailure(deviceLost, 3600, false, false, null), "no LARP relaunch during gameplay");
Check(!LaunchExitPolicy.IsStartupFailure(-1, 120, false, false, false), "missing world signal alone cannot trigger retry");
Check(!LaunchExitPolicy.IsStartupFailure(1, null, false, false, null), "no timing evidence");
Check(!LaunchExitPolicy.IsStartupFailure(deviceLost, 1, true, false, true), "world evidence overrides window polling");
Check(!LaunchExitPolicy.IsStartupFailure(0, 1, true, false, null), "clean shutdown");
Check(!LaunchExitPolicy.IsStartupFailure(-1, 1, true, true, null), "forced stop");
Check(!LaunchExitPolicy.IsStartupFailure(unchecked((int)0xC000013A), 1, true, false, null), "Ctrl+C shutdown");

Check(KnownGoodRun.Qualifies(true, 0, 120, false, false), "normal exit");
Check(!KnownGoodRun.Qualifies(false, 0, 600, false, false), "wrapper or unknown window");
Check(!KnownGoodRun.Qualifies(true, 0, 119, false, false), "early exit");
Check(!KnownGoodRun.Qualifies(true, 1, 600, false, false), "crash");
Check(!KnownGoodRun.Qualifies(true, null, 600, false, false), "unknown exit");
Check(!KnownGoodRun.Qualifies(true, 0, null, false, false), "unknown duration");
Check(!KnownGoodRun.Qualifies(true, 0, 600, true, false), "forced exit");
Check(!KnownGoodRun.Qualifies(true, 0, 600, false, true), "safe mode");

const string repo = "test/example";
var source = new LauncherSettings();
source.Precompile.CacheMode = "perPort";
source.Installed[repo] = new InstalledPort { Repo = repo, Version = "1", PortDir = "A" };
{
    bool Ready(string? id, string version = "1", bool busy = false, bool missing = false, bool blocked = false) =>
        LaunchRequest.CanContinue(new(id, version), "custom", busy, source, () => missing,
            (key, wanted) => blocked || key != id || wanted != version);
    Check(Ready(repo) && Ready(repo, ""), "continue installed version");
    Check(!Ready(null) && !Ready(" ") && !Ready("custom") && !Ready("missing"), "continue requires installed repository");
    Check(!Ready(repo, "2") && !Ready(repo, busy: true) && !Ready(repo, missing: true) &&
        !Ready(repo, blocked: true), "continue respects deployment, launch, path and version gates");
}
source.Params.ExtraArgs.Add("unrelated");
source.SetPortProfileValue(repo, "resolution", "1080");
source.SetPortProfileValue(repo, "path", "secret");
var profile = new PortLaunchProfile("mock", new PortProfileOption("resolution", "env", new PortProfileChoice("1080"),
    new PortProfileChoice("1440")), new PortProfileOption("path", "env", new PortProfileChoice("secret")));
var values = LaunchTrial.ReadPicture(profile, source.PortProfileValuesFor(repo), "");
Check(values.Count == 1 && values["resolution"] == "1080", "omit non-graphics preferences");
var trial = new LaunchTrial(repo, "1", "mock", new Dictionary<string, string> { ["resolution"] = "1440" });
Check(trial.Matches(repo, "1") && !trial.Matches("other", "1") && !trial.Matches(repo, "2"), "trial scope");
var pinned = trial with { ExpectedDirectory = "A" };
Check(pinned.Matches(new InstalledPort { Repo = repo, Version = "1", PortDir = "A" }) &&
    !pinned.Matches(new InstalledPort { Repo = repo, Version = "1", PortDir = "B" }), "do not trial on a different build");
{
    var ports = new LauncherPortOperation();
    var settings = new LauncherSettings();
    settings.Installed[repo] = source.Installed[repo];
    settings.Launch.SingleInstance = true;
    settings.Launch.OneClickLaunch = true;
    LaunchRequest? captured = null;
    foreach (string scenario in new[] { "replace", "switch", "cancel", "busy", "ready" })
    {
        var admission = new LaunchAdmission();
        var live = settings;
        var selection = new LaunchSelection(repo, "1");
        var refresh = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stop = new CancellationTokenSource();
        int launched = 0;
        Task<LaunchRequestResult> Admit() => LaunchRequest.AdmitAsync(admission, ports, () => selection, () => live,
            null, () => false, () => false, () => refresh.Task, () => false, request =>
            {
                Check(ports.IsBusy && request.Repo == repo && request.Version == "1", "admitted request owns lease");
                launched++;
                return Task.CompletedTask;
            }, stop.Token);
        var click = Admit();
        Check(!ports.IsBusy && await Admit() == LaunchRequestResult.Blocked, "no lease or reentry during refresh");
        if (scenario == "replace") live = new LauncherSettings();
        if (scenario == "switch") selection = new(repo, "2");
        if (scenario == "cancel") stop.Cancel();
        using (scenario == "busy" ? ports.TryEnterUpdate() : null)
        {
            refresh.SetResult();
            var expected = scenario switch
            {
                "ready" => LaunchRequestResult.Completed,
                "busy" => LaunchRequestResult.Busy,
                _ => LaunchRequestResult.Blocked
            };
            Check(await click == expected && launched == (scenario == "ready" ? 1 : 0) && !admission.Waiting,
                "admission through launch " + scenario);
        }
    }
    foreach (var during in new[] { "switch", "replace", "cancel" })
    {
        var currentSettings = settings;
        var currentSelection = new LaunchSelection(repo, "1");
        using var stop = new CancellationTokenSource();
        bool Running()
        {
            if (during == "cancel") stop.Cancel();
            if (during == "replace") currentSettings = new();
            if (during == "switch") currentSelection = new(repo, "2");
            return false;
        }
        var admitted = await LaunchRequest.AdmitAsync(new(), ports, () => currentSelection,
            () => currentSettings, null, () => false, () => false, () => Task.CompletedTask, Running,
            _ => throw new InvalidOperationException("stale launch after process check " + during), stop.Token);
        Check(admitted == LaunchRequestResult.Blocked && !ports.IsBusy, "reject stale process check " + during);
    }
    foreach (var route in new[] { "@local", repo })
    {
        int attempts = 0;
        Task<LaunchRequestResult> Start() => LaunchRequest.RunAsync(ports, new(route, "1"), settings, null,
            () => false, request => request.DispatchAsync("@local", () => ++attempts,
                (generation, operation) => Visit(generation, operation, true),
                (generation, selected) => Visit(generation, selected.Operation, false)));
        Task Visit(int generation, IDisposable lease, bool custom)
        {
            using var write = ports.TryEnterLaunchWrite(lease);
            Check(write != null && custom == (route == "@local") && generation == attempts, "route owns launch write");
            return generation == 1 ? Task.FromException(new IOException()) : Task.CompletedTask;
        }
        try { await Start(); throw new Exception("missing failure"); }
        catch (IOException) { }
        Check(!ports.IsBusy && await Start() == LaunchRequestResult.Completed && attempts == 2 && !ports.IsBusy,
            "failed dispatch can retry " + route);
    }
    Task<LaunchRequestResult> Run(string name, string version, LaunchTrial? replay = null, bool running = false) =>
        LaunchRequest.RunAsync(ports, new(name, version), settings, replay, () => running,
            request => { captured = request; return Task.CompletedTask; });
    Check(await Run("", "") == LaunchRequestResult.SelectRepository && !ports.IsBusy, "picker releases lock");
    Check(await Run(repo, "2", pinned) == LaunchRequestResult.SelectionChanged && !ports.IsBusy, "wrong version");
    Check(await Run(repo, "", pinned with { ExpectedDirectory = "B" }) == LaunchRequestResult.SelectionChanged,
        "wrong trial directory");
    Check(await Run(repo, "", running: true) == LaunchRequestResult.AlreadyRunning && captured == null, "single instance");
    using (ports.TryEnterUpdate())
        Check(await Run(repo, "") == LaunchRequestResult.Busy, "update prevents launch");
    settings.Launch.SingleInstance = false;
    settings.Launch.OneClickLaunch = false;
    bool validJoin = true;
    Task<LaunchRequestResult> Join(string version, Func<bool> running, LaunchTrial? replay = null) =>
        LaunchRequest.RunAsync(ports, new(repo, version), settings, replay, running,
            request => { captured = request; return Task.CompletedTask; },
            join: (selection, installed) => validJoin && installed != null && selection.Repo == repo);
    Check(await Join("", () => true) == LaunchRequestResult.AlreadyRunning && captured == null,
        "multiplayer refuses a second game even when normal launch allows one");
    Check(await Join("2", () => false) == LaunchRequestResult.SelectionChanged && captured == null,
        "multiplayer cannot switch deployment");
    Check(await Join("", () => false, pinned) == LaunchRequestResult.SelectionChanged && captured == null,
        "multiplayer cannot replay a recovery trial");
    Check(await Join("", () => { validJoin = false; return false; }) == LaunchRequestResult.SelectionChanged &&
        captured == null && !ports.IsBusy, "lost authorization during process check releases the lease");
    validJoin = true;
    Check(await Join("", () => false) == LaunchRequestResult.Completed &&
        captured is { Version: "1", OneClick: true, InstallAction: null }, "pin installed version on implicit selection");
    settings.Launch.SingleInstance = true;
    settings.Launch.OneClickLaunch = true;
    var pending = new TaskCompletionSource();
    var active = LaunchRequest.RunAsync(ports, new(repo, ""), settings, pinned, () => false,
        request => { captured = request; return pending.Task; });
    Check(ports.IsBusy && await Run(repo, "") == LaunchRequestResult.Busy &&
        captured is { Version: "1", OneClick: true, InstallAction: null }, "pin trial while busy");
    pending.SetException(new IOException());
    try { await active; throw new Exception("lost launch failure"); }
    catch (IOException) { Check(!ports.IsBusy, "fault releases port"); }
    Check(await Run(repo, "2") == LaunchRequestResult.Completed && captured?.InstallAction == "launchSwitchVersion",
        "switch after fault");
    Check(await Run("missing", "") == LaunchRequestResult.Completed && captured?.InstallAction == "launchDeployNow",
        "first deployment");
}
var projected = trial.Project(source, profile)!;
int priorProfile = source.Saves.Profile;
source.Saves.Profile = 7;
Check(projected.Saves.Profile != source.Saves.Profile, "trial graphics projection cannot track live saves");
source.Saves.Profile = priorProfile;
Check(projected.GetPortProfileValue(repo, "resolution") == "1440", "projected graphics");
var resolved = new LaunchPlan { Env = new() { ["resolution"] = "1440" } };
Check(trial.Conflict(profile, source.Params, resolved) == null, "resolved environment matches");
resolved.Args.Add("--set=resolution=1080");
Check(trial.Conflict(profile, source.Params, resolved) == "resolution", "expose explicit environment conflict");
Check(projected.Precompile.CacheMode == "perPort" && projected.Installed[repo].Version == "1"
    && !ReferenceEquals(projected.Installed, source.Installed), "keep the versioned cache input");
Check(source.GetPortProfileValue(repo, "resolution") == "1080", "original graphics untouched");
Check(trial.Project(source, null) is null, "profile changed");
Check(!LaunchTrial.CanApply(profile, profile.Options[0], "unlisted"), "reject stale option");
Check(!LaunchTrial.CanApply(profile, profile.Options[1], "secret"), "reject path");
var basic = new LaunchTrial(repo, "1", LaunchTrial.Classic, new Dictionary<string, string> { ["fps"] = "60" });
var draft = basic.Project(source, null)!;
draft.Params.ExtraArgs.Clear();
Check(draft.Params.Fps == 60 && draft.Params.OverrideGameSettings && source.Params.ExtraArgs.Count == 1
    && !source.Params.OverrideGameSettings, "isolated classic settings");
Check(!LaunchTrial.ValidClassic("fps", "-1") && !LaunchTrial.ValidClassic("extraArgs", "60"), "classic allowlist");
Check(LauncherOptionSets.ResValues.All(v => LaunchTrial.ValidClassic("res", v)) &&
      LauncherOptionSets.DlssValues.All(v => LaunchTrial.ValidClassic("dlss", v)) &&
      LaunchTrial.ValidClassic("framegen", "6") && !LaunchTrial.ValidClassic("fps", "29"), "classic option parity");
var fsr = basic with { Values = new Dictionary<string, string> { ["fgType"] = "fsr", ["framegen"] = "2" } };
var fg = fsr.Project(source, null)!.Params;
Check(LaunchTrial.ReadClassic(fg)["fgType"] == "fsr" && fsr.Conflict(null, fg, new()) is null,
    "restore generator and multiplier separately");
fg.FgType = "dlss";
Check(fsr.Conflict(null, fg, new()) == "fgType", "adapter adjustment must be disclosed");

var vodka = new PortLaunchProfile("vodka", new PortProfileOption("upscaler", "ini",
    new PortProfileChoice("off"), new PortProfileChoice("fsr")));
Check(LaunchTrial.ReadPicture(vodka, new Dictionary<string, string>(), LauncherPaths.DataDir)["upscaler"] == "default",
    "no INI created yet uses defaults");
using (var locked = File.Open(Path.Combine(LauncherPaths.DataDir, "picture.ini"), FileMode.CreateNew,
    FileAccess.ReadWrite, FileShare.None))
{
    try
    {
        LaunchTrial.ReadPicture(vodka, new Dictionary<string, string>(), LauncherPaths.DataDir);
        throw new Exception("locked INI mistaken for defaults");
    }
    catch (IOException) { Check(true, "locked INI aborts capture"); }
}
var upscale = trial with { Profile = vodka.Id, Values = new Dictionary<string, string> { ["upscaler"] = "fsr" } };
var input = upscale.Project(source, vodka)!;
var pin = input.PortProfileValuesFor(repo);
Check(pin["gamePin.upscaler"] == "fsr" && source.GetPortProfileValue(repo, "gamePin.upscaler") is null,
    "one-shot pin is private to trial");
var plan = new LaunchPlan();
GameSettingPins.Apply(vodka, pin, plan.Env, null, false, plan.Args);
Check(upscale.Conflict(vodka, input.Params, plan) is null, "effective pin");
plan.Args.AddRange(["--set", "LARP_UPSCALER=off"]);
Check(upscale.Conflict(vodka, input.Params, plan) == "upscaler" && plan.Args.Last().EndsWith("=off"),
    "explicit --set wins over trial");
plan.Args.Clear();
plan.Env["LARP_UPSCALER"] = "xess";
GameSettingPins.Apply(vodka, pin, plan.Env, null, false, plan.Args);
Check(upscale.Conflict(vodka, input.Params, plan) == "upscaler" && plan.Env["LARP_UPSCALER"] == "xess",
    "contract value is not replaced");
plan.Env.Clear();
var noSwitch = new PortLaunchProfile("vodka", new PortProfileOption("upscaler", "ini", new PortProfileChoice("fsr")));
GameSettingPins.Apply(noSwitch, pin, plan.Env, null, true, plan.Args);
Check(plan.Env.GetValueOrDefault("LARP_UPSCALER") == "fsr" && upscale.Conflict(noSwitch, input.Params, plan) is null,
    "a stale workaround cannot override a trial on a profile without an off switch");
plan.Env.Clear();
GameSettingPins.Apply(vodka, pin, plan.Env, new HashSet<string> { "LARP_UPSCALER" }, true, plan.Args);
Check(plan.Env.Count == 0 && upscale.Conflict(vodka, input.Params, plan) == "upscaler",
    "a protected key blocks both the workaround and the trial, and reports the skipped pin");
GameSettingPins.Apply(vodka, pin, plan.Env, null, true, plan.Args);
Check(plan.Env.GetValueOrDefault("LARP_UPSCALER") == "off" && upscale.Conflict(vodka, input.Params, plan) == "upscaler",
    "the supported RDNA workaround takes precedence and the trial reports the conflict");
plan.Args.Add("--set=LARP_UPSCALER=fsr");
Check(upscale.Conflict(vodka, input.Params, plan) is null, "matching explicit value can proceed");

var baseline = new KnownGoodRun(repo, "1", "mock", values,
    [new("foo", "Foo", "1", true), new("bar", "Bar", "1", false)], DateTimeOffset.UtcNow.AddHours(-1), 360);
var current = baseline with { Mods = [new("foo", "Foo", "1", false), new("baz", "Baz", "2", false)] };
{
    var snapshot = new RecoveryTarget(repo, "1", "A");
    Check(snapshot.Matches(source.Installed[repo]) && !snapshot.Matches(null), "review installation identity");
    Check(!snapshot.Matches(new InstalledPort { Repo = repo, Version = "2", PortDir = "A" }) &&
        !snapshot.Matches(new InstalledPort { Repo = repo, Version = "1", PortDir = "B" }), "stale recovery target");
    var prior = baseline with { Graphics = new() { ["resolution"] = "1440", ["path"] = "secret" } };
    var review = RecoveryReview.Compare(prior, current, profile, "A");
    Check(review.Trial?.Values.Count == 1 && review.Trial.Values["resolution"] == "1440" &&
        review.Trial.ExpectedDirectory == "A" && review.Changes[0] is { Key: "path", Usable: false },
        "only graphics replayable, order stable");
    Check(RecoveryReview.Compare(prior with { Profile = "other" }, current, profile, "A").Trial is null,
        "different profile is view only");
    var classic = baseline with { Profile = LaunchTrial.Classic, Graphics = new() { ["fps"] = "0" } };
    Check(RecoveryReview.Compare(classic, classic with { Graphics = new() }, null, "A").Trial is null,
        "invalid classic fps is view only");
}
Check(baseline.ModChanges(current).Count() == 3, "disable, remove, install");
Check(!baseline.ModChanges(baseline with { Mods = null }).Any(), "unknown inventory is not a removal");

var dir = Path.Combine(LauncherPaths.DataDir, "launch-recovery");
Directory.CreateDirectory(dir);
// Any accidental settings write or deployment would be a test failure.
LauncherPaths.Denied = true;
LauncherRepositoryInstall.Verified = null;
baseline.Save(LauncherPaths.DataDir);
var stored = KnownGoodRun.Read(LauncherPaths.DataDir, repo);
Check(stored?.Version == "1" && stored.Mods?.Length == 2, "round trip");
Check(KnownGoodRun.Read(LauncherPaths.DataDir, "other") is null, "repository isolation");
(baseline with { Started = baseline.Started.AddMinutes(-5), Version = "old" }).Save(LauncherPaths.DataDir);
Check(KnownGoodRun.Read(LauncherPaths.DataDir, repo)?.Version == "1", "delayed exit ignored");
var file = Directory.GetFiles(dir, "*.json").Single();
var json = File.ReadAllText(file);
Check(!json.Contains("unrelated") && !json.Contains("secret"), "private inputs absent");
var replacement = baseline with { Started = baseline.Started.AddMinutes(1), Version = "new" };
LauncherPaths.DenyDirectory = true;
try { replacement.Save(LauncherPaths.DataDir); throw new Exception("write failure not simulated"); }
catch (UnauthorizedAccessException) { Check(File.ReadAllText(file) == json, "denied write keeps last good record"); }
finally { LauncherPaths.DenyDirectory = false; }
LauncherPaths.BeforeReplace = () => throw new IOException("interrupted");
try { replacement.Save(LauncherPaths.DataDir); throw new Exception("interrupt not simulated"); }
catch (IOException) { Check(File.ReadAllText(file) == json && Directory.GetFiles(dir).Length == 1,
    "interrupted write keeps last good record and removes temporary file"); }
finally { LauncherPaths.BeforeReplace = null; }
File.WriteAllText(file, json.Replace(repo, "another"));
Check(KnownGoodRun.Read(LauncherPaths.DataDir, repo) is null, "reject mismatched repo");
File.WriteAllText(file, "{");
Check(KnownGoodRun.Read(LauncherPaths.DataDir, repo) is null, "ignore truncated record");
Console.WriteLine($"Launch recovery checks passed: {count}");
