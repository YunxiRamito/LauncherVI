using LauncherVI.Engine;
using Store = LauncherVI.Engine.LauncherSettingsStore;
using Changes = LauncherVI.Engine.LauncherSettingsChanges;

int count = 0;
void Check(bool ok, string name)
{
    if (!ok) throw new InvalidOperationException(name);
    Console.WriteLine($"PASS {++count} {name}");
}

const string repo = "test/port";
var live = Store.Current;
live.DeployRoot = Path.Combine(LauncherPaths.DataDir, "ports");
live.Notifications.Volume = 20;
live.Ui.SelectedRepo = repo;
live.SaveLaunchProfile(repo, new Dictionary<string, string> { ["fps"] = "60", ["extra.keep"] = "1" });
Check(Store.Save(live), "initial save");
var oldCheck = RepositoryDownloader.Fetch;
var first = LauncherUpdates.CheckAsync(default);
live = Store.Reload();
live.Notifications.Volume = 80;
Check(Store.Save(live), "volume saved during fetch");
var catalog = new RepositoryCatalog([]);
oldCheck.SetResult(catalog);
var result = await first;
Check(ReferenceEquals(live, Store.Current) && Store.Load(false).Notifications.Volume == 80 &&
    Store.Load(false).Updates.LastCheckAt == result.CheckedAt, "check merges into reloaded settings");
Check(ReferenceEquals(live, Store.Current), "read-only queries leave cache intact");
live.Notifications.Volume = 77;
Check(Changes.SetProfileValue(repo, "sample", "yes") && live.Notifications.Volume == 77 &&
    Store.Load(false).Notifications.Volume == 80, "commit does not flush an unrelated pending UI edit");

RepositoryDownloader.Fetch = new();
var slow = LauncherUpdates.CheckAsync(default);
var blocked = RepositoryDownloader.Fetch;
await Task.Delay(15);
RepositoryDownloader.Fetch = new();
RepositoryDownloader.Fetch.SetResult(catalog);
var fast = await LauncherUpdates.CheckAsync(default);
blocked.SetResult(catalog);
Check((await slow).CheckedAt == fast.CheckedAt && Store.Load(false).Updates.LastCheckAt == fast.CheckedAt,
    "late response cannot replace newer result");

using var cancel = new CancellationTokenSource();
var apply = LauncherUpdates.ApplyAsync(new(), repo, "v2", cancel.Token);
live = Store.Reload();
live.Notifications.Volume = 90;
live.MarkShaderCompiled(repo, "v1");
live.MarkShaderCompiled("other", "v1");
Check(Store.Save(live), "save while installing");
cancel.Cancel();
LauncherRepositoryInstall.Install.SetResult(new(new() { Repo = repo, Version = "v2" }));
try { await apply; throw new Exception("cancel ignored"); }
catch (OperationCanceledException) { }
Check(LauncherRepositoryInstall.Registrations == 1, "exactly one registration under installation lease");
live = Store.Reload();
Check(live.FindInstalled(repo)?.Version == "v2" && !live.IsShaderCompiled(repo, "v1")
    && live.IsShaderCompiled("other", "v1") && live.Notifications.Volume == 90,
    "irreversible install registered before cancellation, unrelated data retained");

Check(Store.TryRecordLaunch() && Store.Load(false).Stats.Launches == 1 && live.Stats.LastLaunchAt.Length != 0 &&
    live.Notifications.Volume == 90, "record launch against the latest settings");
Check(Changes.SetOverride(repo, true), "enable independent params");
var target = LaunchParameterTarget.Selected(live);
live.Ui.SelectedRepo = "other";
Check(Changes.EditParameters(target, p => { p.Fps = 95; return true; })
    && Store.Load(false).LaunchProfileFor(repo)["fps"] == "95" && live.Params.Fps != 95,
    "queued edit targets original profile");
Check(Changes.SetOverride(repo, false) && !Changes.EditParameters(target, p => { p.Fps = 88; return true; })
    && live.Params.Fps != 88, "removed override cannot redirect to global");
Check(Changes.SaveLaunchProfile(repo, new Dictionary<string, string> { ["fps"] = "100" }) &&
    live.LaunchProfileFor(repo)["extra.keep"] == "1", "profile preserves extra state");
var stale = Store.Load(false);
Check(Changes.SetProfileValue(repo, "quality", "high") && !Store.Save(stale),
    "detached stale write rejected");
LauncherPaths.Denied = true;
string before = File.ReadAllText(LauncherPaths.SettingsFile);
Check(!Store.TryRecordLaunch() && live.Stats.Launches == 1, "failed statistics write leaves live count unchanged");
Store.RecordLaunchedDirectory(repo, LauncherPaths.DataDir);
Check(string.IsNullOrEmpty(live.Stats.LastLaunchedDirectory(repo)), "failed launch directory write leaves live record unchanged");
Check(!Changes.SetProfileValue(repo, "quality", "bad") && live.GetPortProfileValue(repo, "quality") == "high",
    "failed profile edit not published");
Check(!Store.TrySetScoutConsent(true, false, 42) && live.Telemetry.ConsentState != "accepted",
    "failed opt-in stays off");
LauncherRepositoryInstall.Install = new();
LauncherRepositoryInstall.Install.SetResult(new(new() { Repo = repo, Version = "v3" }));
var failed = await LauncherUpdates.ApplyAsync(new(), repo, "v3", default);
Check(failed.Error is { Length: > 0 } && live.FindInstalled(repo)?.Version == "v2", "failed registration not published");
try { await LauncherUpdates.CheckAsync(default); throw new Exception("unchecked save"); }
catch (IOException) { }
Check(File.ReadAllText(LauncherPaths.SettingsFile) == before && live.Updates.LastCheckAt == fast.CheckedAt,
    "denied updates preserve live and disk state");

LauncherPaths.Denied = false;
Check(Store.TrySetScoutConsent(true, false, 42), "explicit opt-in");
var accepted = live.Telemetry;
LauncherPaths.Denied = true;
Check(!Store.TrySetScoutConsent(false, false, 42) && live.Telemetry.ConsentState == "declined",
    "withdrawal takes effect before save");
var pending = typeof(Store).GetField("_pendingWithdrawal",
    System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
pending.SetValue(null, null); // Simulate process restart while settings.json still contains the grant.
Check(Store.Reload().Telemetry is { ConsentState: "declined", StarScoutSyncUid: 42, StarScoutChoicePending: true },
    "withdrawal survives restart when settings file is read-only");
LauncherPaths.Denied = false;
Check(Store.Reload().Telemetry.ConsentState == "declined" &&
    !Changes.EditScoutSync(accepted, t => t.StarScoutSynced = true), "late grant ignored after reload");
Check(Store.TrySetScoutConsent(false, false, 42) && Store.Reload().Telemetry.StarScoutChoicePending,
    "withdrawal can be retried");
Check(!File.Exists(LauncherPaths.SettingsFile + ".scout-withdrawal"), "retry retires withdrawal marker");
Check(Changes.EditProfile(repo, draft => draft.SetPortProfileValue(repo, "sample", null), markPrompted: true)
    && Store.Load(false).Ui.PortProfilePromptedRepos.Contains(repo) && Store.Current.GetPortProfileValue(repo, "sample") == null,
    "profile values and first-launch acknowledgement committed together");
string saved = File.ReadAllText(LauncherPaths.SettingsFile);
File.WriteAllText(LauncherPaths.SettingsFile, saved + " ");
Check(!Changes.SetProfileValue(repo, "quality", "bad") && File.ReadAllText(LauncherPaths.SettingsFile) == saved + " ",
    "external change detected");
Check(Store.TryReplaceSettings(() => { File.WriteAllText(LauncherPaths.SettingsFile, before); return true; })
    && Store.Current.Telemetry.ConsentState == "unset", "explicit restore refreshes cache");
var originalPort = Store.Current.FindInstalled(repo)!;
Check(await LauncherRepositoryRegistration.VerifyCurrentAsync(catalog, originalPort, repo, "v2", default) is null
    && !LauncherRepositoryInstall.HoldingLease, "unverified local build cannot register");
LauncherRepositoryInstall.Verified = new() { Repo = repo, Version = "v2", Source = "adopt" };
var imported = await LauncherRepositoryRegistration.VerifyCurrentAsync(catalog, originalPort, repo, "v2", default);
Check(imported is { IsAdopted: true } && Store.Load(false).FindInstalled(repo)?.IsAdopted == true &&
    !LauncherRepositoryInstall.HoldingLease, "source-only switch commits under lease");
LauncherRepositoryInstall.Verified = new() { Repo = repo, Version = "v2" };
LauncherPaths.Denied = true;
try
{
    await LauncherRepositoryRegistration.VerifyCurrentAsync(catalog, imported!, repo, "v2", default);
    throw new Exception("failed registration continued");
}
catch (IOException) { }
Check(!LauncherRepositoryInstall.HoldingLease && Store.Current.FindInstalled(repo)?.IsAdopted == true,
    "failed switch retains previous registration and releases lease");
Check(!Changes.SaveCustomRepository("local", "", "failed.exe", [], false, []) &&
    Store.Current.Ui.CustomRepositoryExecutable == "", "failed custom edit keeps previous executable");
LauncherPaths.Denied = false;
Check(Changes.SaveCustomRepository("local", "", "custom.exe", ["--arg"], true, new() { ["test"] = "value" })
    && Store.Load(false).Ui.CustomRepositoryArguments.Single() == "--arg", "custom launch arguments and selection");
Check(Changes.SaveCustomRepository(repo, "v2", null, [], false, []) &&
    Store.Current.Ui.CustomRepositoryExecutable == "custom.exe" && Store.Load(false).Ui.SelectedRepo == repo,
    "official repository selection keeps the local profile");
Check(Changes.EditExtras(repo, values => values["extra.done"] = "installed") &&
    Store.Load(false).LaunchProfileFor(repo)["fps"] == "100", "component status preserves launch arguments");
Check(!Store.TryCommit(draft => { draft.Installed[repo].PortDir = ""; return true; },
    (_, _) => throw new Exception("published invalid port")), "reject empty installation directory");
Console.WriteLine($"{count} checks passed");
