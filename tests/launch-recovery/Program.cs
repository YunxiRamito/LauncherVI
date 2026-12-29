using LauncherVI.Engine;

int count = 0;
void Check(bool ok, string message)
{
    if (!ok) throw new Exception(message);
    count++;
}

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
var projected = trial.Project(source, profile)!;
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

var vodka = new PortLaunchProfile("vodka", new PortProfileOption("upscaler", "ini", new PortProfileChoice("fsr")));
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
GameSettingPins.Apply(vodka, pin, plan.Env, null, true, plan.Args);
Check(upscale.Conflict(vodka, input.Params, plan) == "upscaler", "skipped pin cannot silently pass");
plan.Env["LARP_UPSCALER"] = "off";
Check(upscale.Conflict(vodka, input.Params, plan) == "upscaler", "RDNA workaround preserved");
plan.Args.Add("--set=LARP_UPSCALER=fsr");
Check(upscale.Conflict(vodka, input.Params, plan) is null, "matching explicit value can proceed");

var baseline = new KnownGoodRun(repo, "1", "mock", values,
    [new("foo", "Foo", "1", true), new("bar", "Bar", "1", false)], DateTimeOffset.UtcNow.AddHours(-1), 360);
var current = baseline with { Mods = [new("foo", "Foo", "1", false), new("baz", "Baz", "2", false)] };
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
