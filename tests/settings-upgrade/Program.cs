using System.Text.Json;
using System.Text.Json.Nodes;
using LauncherVI.Engine;
using Store = LauncherVI.Engine.LauncherSettingsStore;

int checks = 0;
void Check(bool pass, string name)
{
    if (!pass) throw new Exception(name);
    ++checks;
}

string run = Path.Combine(LauncherPaths.DataDir, "migration-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(run);
Environment.SetEnvironmentVariable("GTAVI_TMP", run);
string live = LauncherPaths.SettingsFile;
string snapshot = Path.Combine(run, "settings.before-v2.json");
Check(Store.Save(Store.Load()) && !File.Exists(snapshot), "fresh install");
Check(Store.Save(Store.Load()) && !File.Exists(snapshot), "new installation remains new");

const string original = """
{
  "gameDir": "D:/game", "ui": {"language":"ja","selectedRepo":"demo/one","customRepositoryEnvironment":{"SECRET":"PRIVATE"}},
  "precompile":{"defaultsVersion":0,"onLaunch":false,"cacheMode":"perPort","extraArgs":["PRIVATE"]},
  "params":{"res":"1080","fps":90,"extraArgs":["PRIVATE"]},
  "repoParams":{"demo/one":{"fps":70,"extraSets":[{"name":"test","value":"PRIVATE"}]}},
  "installed":{"demo/one":{"repo":"demo/one","portDir":"D:/one","version":"1","exe":"port.exe","launch":{"arg":"PRIVATE"}},
               "demo/two":{"repo":"demo/two","portDir":"D:/two","version":"1","exe":"port.exe"},
               "demo/old":{"repo":"demo/old","portDir":"D:/old","version":"1","exe":"port.exe"}},
  "cloud":{"private":"PRIVATE"},"telemetry":{"consentState":"accepted","starScoutSyncUid":12345},
  "futureField":"PRIVATE"
}
""";
File.WriteAllText(live, original);
_ = Store.Load(false);
Check(!File.Exists(snapshot) && File.ReadAllText(live) == original, "read only");
Directory.CreateDirectory(snapshot);
var pending = Store.Load();
Check(File.ReadAllText(live) == original && pending.LauncherGeneration == 0, "block unsafe write");
Directory.Delete(snapshot);
LauncherPaths.Denied = true;
Check(!Store.Save(pending) && pending.LauncherGeneration == 0 && File.ReadAllText(live) == original, "failed save does not stamp");
LauncherPaths.Denied = false;
string immutable = File.ReadAllText(snapshot);
Check(!immutable.Contains("PRIVATE") && !immutable.Contains("telemetry") && !immutable.Contains("12345"), "no sensitive data");
var current = Store.Reload();
Check(current.LauncherGeneration == 2 && current.Precompile.OnLaunch && current.Installed.Count == 3, "persist automatic migration");
Check(File.ReadAllText(snapshot) == immutable, "interrupted upgrade retry");
current.Installed.Remove("demo/one");
current.Installed.Remove("demo/old");
current.Installed["demo/two"].Version = "2";
current.Params.Fps = 60;
current.Params.ExtraArgs = ["current"];
current.Telemetry.ConsentState = "declined";
current.Ui.Language = "en";
current.Precompile.CacheMode = "shared";
current.Precompile.Compiled["demo/two"] = "old-location";
current.Precompile.PipelineWarm["demo/two"] = "old-warm";
Check(Store.Save(current) && File.ReadAllText(snapshot) == immutable, "immutable backup");
var preview = Store.PreviewUpgradeRestore();
Check(preview.Language == "ja", "old language");
var changed = JsonNode.Parse(File.ReadAllText(live))!.AsObject();
changed["unknown"] = "keep";
changed["futureField"] = "keep";
File.WriteAllText(live, changed.ToJsonString());
Check(!Store.RestoreUpgrade(preview, _ => true), "do not apply stale confirmation");
_ = Store.Reload();
preview = Store.PreviewUpgradeRestore();
LauncherRepositoryInstall.Verified = new InstalledBuild { Repo = "demo/one", Version = "1" };
Check(Store.RestoreUpgrade(preview, entry => LauncherRepositoryInstall.Verified is { } verified &&
    entry.Repo == verified.Repo && entry.Version == verified.Version), "recovery");
string restored = File.ReadAllText(live);
var read = Store.Load(false);
Check(read.Params.Fps == 90 && !read.Precompile.OnLaunch && read.Ui.Language == "ja", "before normalize");
Check(read.Precompile.CacheMode == "perPort" && read.Precompile.Compiled.Count == 0 &&
      read.Precompile.PipelineWarm.Count == 0, "discard cache markers after changing cache scope");
Check(read.Telemetry.ConsentState == "declined" && read.Params.ExtraArgs.SequenceEqual(["current"]) &&
      JsonNode.Parse(restored)!["unknown"]?.GetValue<string>() == "keep", "keep consent, commands and extensions");
Check(read.Installed.Count == 2 && read.Installed["demo/two"].Version == "2" &&
      read.Installed["demo/one"].Version == "1", "keep newer registration, skip unavailable");
Check(Store.RestoreUpgrade(Store.PreviewUpgradeRestore(), _ => false) && File.ReadAllText(live) == restored, "idempotent restore");
changed = JsonNode.Parse(restored)!.AsObject();
changed["launcherGeneration"] = 3;
File.WriteAllText(live, changed.ToJsonString());
try { _ = Store.PreviewUpgradeRestore(); throw new Exception("downgraded newer settings"); }
catch (JsonException) { Check(File.ReadAllText(live) == changed.ToJsonString(), "newer settings untouched"); }
var future = Store.Reload();
Check(!Store.Save(future), "future Save refused");
Check(!Store.TryCommit(_ => true, (_, _) => { }), "future commit refused");
Store.Reset();
Check(File.ReadAllText(live) == changed.ToJsonString(), "future reset refused");
File.Delete(live);
_ = Store.Reload();
Check(Store.RestoreUpgrade(Store.PreviewUpgradeRestore(), _ => false), "restore missing document");
var recreated = Store.Load(false);
Check(!recreated.Precompile.OnLaunch && recreated.Precompile.CacheMode == "perPort", "restored cache preferences survive reload");
File.WriteAllText(live, restored);
preview = Store.PreviewUpgradeRestore();
File.WriteAllText(snapshot, immutable.Replace("1080", "2160"));
try { _ = Store.PreviewUpgradeRestore(); throw new Exception("accepted corrupt snapshot"); }
catch (JsonException) { Check(File.ReadAllText(live) == restored, "reject corruption"); }
try { _ = Store.RestoreUpgrade(preview, _ => true); throw new Exception("applied corrupted snapshot"); }
catch (JsonException) { Check(File.ReadAllText(live) == restored, "recheck integrity after prompt"); }
File.WriteAllText(live, original);
_ = Store.Reload();
Check(File.ReadAllText(live) == original && File.ReadAllText(snapshot) != immutable, "do not replace faulty restore point");
File.WriteAllText(snapshot, immutable);
_ = Store.Reload();
read = Store.Current;
read.Ui.Language = "en";
Check(Store.Save(read), "prepare write denial");
preview = Store.PreviewUpgradeRestore();
LauncherPaths.DenyDirectory = true;
try { _ = Store.RestoreUpgrade(preview, _ => false); throw new Exception("ignored denied write"); }
catch (UnauthorizedAccessException) { Check(File.ReadAllText(live) == preview.Revision, "read-only folder keeps live document"); }
LauncherPaths.DenyDirectory = false;
LauncherPaths.BeforeReplace = () => throw new IOException("interrupted");
try { _ = Store.RestoreUpgrade(preview, _ => false); throw new Exception("ignored interruption"); }
catch (IOException) { Check(File.ReadAllText(live) == preview.Revision, "interrupted write keeps live document"); }
LauncherPaths.BeforeReplace = null;
Check(Store.RestoreUpgrade(preview, _ => false) && Store.Load(false).Ui.Language == "ja", "retry recovery");
Check(!Directory.EnumerateFiles(run, "*.tmp").Any(), "no temporary files");
Console.WriteLine($"{checks} upgrade checks passed");
