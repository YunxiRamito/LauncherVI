using System.Diagnostics;
using System.Security.AccessControl;
using LauncherVI.Engine;
using Store = LauncherVI.Engine.LauncherSettingsStore;
using Changes = LauncherVI.Engine.LauncherSettingsChanges;

static void RunPeer(string operation)
{
    var original = Store.Current;
    Console.WriteLine("ready");
    if (Console.ReadLine() != "go") throw new Exception("missing parent");
    Console.WriteLine("started");
    bool result = operation switch
    {
        "save" => Store.Save(original),
        "commit" => Store.TryRecordLaunch(),
        "restore" => Store.TryReplaceSettings(() => throw new Exception("entered stale replacement")),
        "reload" => Store.Reload().Notifications.Volume != original.Notifications.Volume,
        "stop" => original.Telemetry.ConsentState == "accepted" && Store.Current.Telemetry.ConsentState == "declined",
        "grant" => Store.TrySetScoutConsent(true, false, 42),
        "marker" => original.Telemetry is { ConsentState: "declined", StarScoutSyncUid: 42 },
        _ => throw new ArgumentException(operation)
    };
    Console.WriteLine(result ? "yes" : "no");
}

static void WithPeer(string operation, Action<Action> run, bool expected, bool waitForLock = true)
{
    string exe = Environment.ProcessPath!;
    var start = new ProcessStartInfo(exe)
    {
        UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true,
        CreateNoWindow = true
    };
    if (Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        start.ArgumentList.Add(typeof(Program).Assembly.Location);
    start.ArgumentList.Add("--peer");
    start.ArgumentList.Add(operation);
    using var peer = Process.Start(start)!;
    string? Read() => peer.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(20)).GetAwaiter().GetResult();
    try
    {
        if (Read() != "ready") throw new Exception("peer startup");
        run(() =>
        {
            peer.StandardInput.WriteLine("go");
            if (Read() != "started") throw new Exception("peer handshake");
            if (waitForLock && peer.WaitForExit(250)) throw new Exception("peer crossed write barrier: " + operation);
        });
        if (Read() != (expected ? "yes" : "no") || !peer.WaitForExit(10000) || peer.ExitCode != 0)
            throw new Exception("peer result: " + operation);
    }
    finally
    {
        if (!peer.HasExited) { peer.Kill(); peer.WaitForExit(); }
    }
}

if (args is ["--peer", var operation])
{
    RunPeer(operation);
    return;
}

int count = 0;
void Check(bool ok, string name)
{
    if (!ok) throw new InvalidOperationException(name);
    Console.WriteLine($"PASS {++count} {name}");
}

if (args is ["--ntfs-denial"] && OperatingSystem.IsWindows())
{
    // Limit the deny rule to a newly created, non-inheriting test directory.
    var folder = Directory.CreateDirectory(Path.Combine(LauncherPaths.DataDir, "scout-" + Guid.NewGuid().ToString("N")));
    Environment.SetEnvironmentVariable("GTAVI_TMP", folder.FullName);
    Check(Store.TrySetScoutConsent(true, false, 42), "NTFS fixture granted");
    string original = File.ReadAllText(LauncherPaths.SettingsFile);
    using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
    var security = folder.GetAccessControl(AccessControlSections.Access);
    var deny = new FileSystemAccessRule(identity.User!, FileSystemRights.CreateFiles, AccessControlType.Deny);
    security.AddAccessRule(deny);
    try
    {
        folder.SetAccessControl(security);
        Check(Store.CommitScoutChoice(false, false, 42) == ScoutChoiceSave.Failed &&
            Store.Reload().Telemetry.ConsentState == "declined" &&
            File.ReadAllText(LauncherPaths.SettingsFile) == original && folder.GetFiles().Length == 1,
            "NTFS rejects atomic settings and marker creation, collection remains off");
    }
    finally
    {
        security.RemoveAccessRuleSpecific(deny);
        folder.SetAccessControl(security);
    }
    Check(Store.RetryScoutWithdrawal() == ScoutChoiceSave.Saved && Store.Reload().Telemetry.ConsentState == "declined",
        "restored NTFS permissions persist pending withdrawal");
    WithPeer("marker", release => release(), true, false);
    Console.WriteLine($"{count} NTFS checks passed");
    return;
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

Check(Changes.SetSlotNote(live, "slot", null, "note") && Changes.SetReservedSlots(live, "scope", 0, 5)
    && live.Notifications.Volume == 77 && Store.Load(false).Notifications.Volume == 80
    && Store.Load(false).Saves.LocalSlotNotes["slot"] == "note" && Store.Load(false).Saves.ReservedManualSlots["scope"] == 5,
    "slot edits persist just the selected preference");
Check(!Changes.SetSlotNote(live, "slot", null, "stale") && !Changes.SetReservedSlots(live, "scope", 0, 6)
    && live.Saves.LocalSlotNotes["slot"] == "note" && live.Saves.ReservedManualSlots["scope"] == 5,
    "stale slot editors cannot overwrite newer values");
var detachedOwner = Store.Load(false);
Check(!Changes.SetSlotNote(detachedOwner, "slot", "note", "") && !Changes.SetReservedSlots(detachedOwner, "scope", 5, 0),
    "detached slot editors are rejected even when the values match");
LauncherPaths.Denied = true;
Check(!Changes.SetSlotNote(live, "slot", "note", "") && !Changes.SetReservedSlots(live, "scope", 5, 0)
    && live.Saves.LocalSlotNotes["slot"] == "note" && live.Saves.ReservedManualSlots["scope"] == 5
    && Store.Load(false).Saves.LocalSlotNotes["slot"] == "note" && Store.Load(false).Saves.ReservedManualSlots["scope"] == 5,
    "failed slot preference writes leave disk and live settings unchanged");
LauncherPaths.Denied = false;
Check(Changes.SetSlotNote(live, "slot", "note", "") && Changes.SetReservedSlots(live, "scope", 5, 0)
    && !live.Saves.LocalSlotNotes.ContainsKey("slot") && !live.Saves.ReservedManualSlots.ContainsKey("scope")
    && !Store.Load(false).Saves.LocalSlotNotes.ContainsKey("slot") && !Store.Load(false).Saves.ReservedManualSlots.ContainsKey("scope")
    && live.Notifications.Volume == 77 && Store.Load(false).Notifications.Volume == 80,
    "clearing a note or the last reservation removes its key and preserves pending edits");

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
var timestampOnly = DateTime.UtcNow.AddMinutes(1).ToString("o");
live.Updates.LastCheckAt = timestampOnly;
live.Updates.LastResult = null;
Check(Store.Save(live), "seed timestamp-only legacy settings");
await LauncherUpdates.CheckAsync(default);
Check(Store.Load(false).Updates.LastCheckAt == timestampOnly && live.Updates.LastResult is null,
    "late response preserves newer timestamp even without a cached result");
live.Updates.LastCheckAt = fast.CheckedAt;
live.Updates.LastResult = fast;
Check(Store.Save(live), "restore cached result");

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
WithPeer("marker", release => release(), true, false);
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
var overviewLive = Store.Current;
var pendingSelection = overviewLive.Ui.SelectedRepo;
overviewLive.Ui.SelectedRepo = "pending/edit";
var overviewSnapshot = Store.Load(persistMigration: false);
Check(overviewSnapshot.Ui.SelectedRepo == pendingSelection && ReferenceEquals(overviewLive, Store.Current)
    && overviewLive.Ui.SelectedRepo == "pending/edit" && File.ReadAllText(LauncherPaths.SettingsFile) == saved + " ",
    "overview reads durable settings without flushing edits, rewriting disk or replacing live state");
overviewLive.Ui.SelectedRepo = pendingSelection;
Check(!Store.TryReplaceSettings(() => throw new Exception("stale restore")), "reject stale restore before callback");
Store.Reload();
Check(Store.TryReplaceSettings(() => { File.WriteAllText(LauncherPaths.SettingsFile, before); return true; })
    && Store.Current.Telemetry.ConsentState == "unset", "explicit restore refreshes cache");
var originalPort = Store.Current.FindInstalled(repo)!;
Store.Current.MarkShaderCompiled(repo, "v2");
Store.Current.MarkPrecompileUnsupported(repo, "v1");
Check(Store.Save(Store.Current), "seed shader marks before local verification");
Check(await LauncherRepositoryRegistration.VerifyCurrentAsync(catalog, originalPort, repo, "v2", default) is null
    && !LauncherRepositoryInstall.HoldingLease, "unverified local build cannot register");
LauncherRepositoryInstall.Verified = new() { Repo = repo, Version = "v2", Source = "adopt" };
var imported = await LauncherRepositoryRegistration.VerifyCurrentAsync(catalog, originalPort, repo, "v2", default);
Check(imported is { IsAdopted: true } && Store.Load(false).FindInstalled(repo)?.IsAdopted == true &&
    !LauncherRepositoryInstall.HoldingLease, "source-only switch commits under lease");
bool MarksPreserved(LauncherSettings settings) =>
    settings.IsShaderCompiled(repo, "v2") && settings.IsPrecompileUnsupported(repo, "v1");
Check(MarksPreserved(Store.Current) && MarksPreserved(Store.Load(false)),
    "verified re-registration preserves compiled and unsupported marks in memory and on disk");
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
const string manualRepo = "test/manual";
using (await LauncherRuntime.UpdateCoordinator.AcquireRepoWriteLockAsync(manualRepo, default))
{
    var manualBuild = new InstalledBuild { Repo = manualRepo, Version = "v3" };
    LauncherRepositoryRegistration.Commit(manualBuild, select: true, selectionCancellation: cancel.Token);
    bool RegisteredOnly(LauncherSettings settings) => settings.FindInstalled(manualRepo)?.Version == "v3"
        && settings.Ui.SelectedRepo == repo && settings.Ui.SelectedVersion == "v2";
    Check(RegisteredOnly(Store.Current) && RegisteredOnly(Store.Load(false)),
        "late cancellation registers published files without changing selection");
    LauncherRepositoryRegistration.Commit(manualBuild with { Version = "v4" }, select: false);
    Check(Store.Current.FindInstalled(manualRepo)?.Version == "v4" && Store.Load(false).Ui.SelectedRepo == repo,
        "superseded job updates registration only");
    LauncherRepositoryRegistration.Commit(manualBuild with { Version = "v4" }, select: true);
    Check(Store.Current.Ui.SelectedRepo == manualRepo && Store.Load(false).Ui.SelectedVersion == "v4",
        "current manual install still selects its build");
}
Check(!LauncherRepositoryInstall.HoldingLease && Changes.SaveCustomRepository(repo, "v2", null, [], false, []),
    "release manual install lease and restore selection");
Check(Changes.EditExtras(repo, values => values["extra.done"] = "installed") &&
    Store.Load(false).LaunchProfileFor(repo)["fps"] == "100", "component status preserves launch arguments");
Check(!Store.TryCommit(draft => { draft.Installed[repo].PortDir = ""; return true; },
    (_, _) => throw new Exception("published invalid port")), "reject empty installation directory");
foreach (var (writer, reader) in new[] { ("save", "commit"), ("commit", "restore"), ("restore", "save"), ("save", "reload") })
{
    var current = Store.Reload();
    int volume = current.Notifications.Volume - 1;
    WithPeer(reader, release =>
    {
        LauncherPaths.BeforeReplace = release;
        try
        {
            current.Notifications.Volume = volume;
            bool ok = writer switch
            {
                "commit" => Store.TryCommit(draft => { draft.Notifications.Volume = volume; return true; },
                    (owner, draft) => owner.Notifications.Volume = draft.Notifications.Volume),
                "restore" => Store.TryReplaceSettings(() =>
                {
                    var snapshot = Store.Load(false);
                    snapshot.Notifications.Volume = volume;
                    return Store.Save(snapshot);
                }),
                _ => Store.Save(current)
            };
            if (!ok) throw new Exception("parent " + writer);
        }
        finally { LauncherPaths.BeforeReplace = null; }
    }, expected: reader == "reload");
    Check(Store.Reload().Notifications.Volume == volume, $"two processes: {writer} locks out {reader} through replacement");
}
Check(!Store.Save(new LauncherSettings()), "unversioned document cannot overwrite an existing file");
Check(Store.TrySetScoutConsent(true, false, 42), "grant before directory denial");
var oldGrant = Store.Current.Telemetry;
Store.Reload();
Check(!Changes.EditScoutSync(oldGrant, t => t.StarScoutSynced = true), "identical grant from an older cache cannot acknowledge sync");
var receipt = new ScoutSyncReceipt();
LauncherPaths.Denied = true;
Check(!receipt.Record(Store.Current.Telemetry, 42, t => t.StarScoutHardwareV2Sent = true)
    && !Store.Current.Telemetry.StarScoutHardwareV2Sent, "receipt retained separately from committed settings");
LauncherPaths.Denied = false;
Check(receipt.Retry(Store.Current.Telemetry, 42) && Store.Load(false).Telemetry.StarScoutHardwareV2Sent,
    "retry persists receipt without another network operation");
LauncherPaths.Denied = true;
Check(!receipt.Record(Store.Current.Telemetry, 42, t => t.StarScoutSynced = true), "pending account receipt");
LauncherPaths.Denied = false;
Check(receipt.Retry(Store.Current.Telemetry, 43) && receipt.Retry(Store.Current.Telemetry, 42)
    && !Store.Current.Telemetry.StarScoutSynced, "account change discards stale receipt");
var oldSettings = Store.Load(false);
var oldBytes = File.ReadAllText(LauncherPaths.SettingsFile);
var marker = LauncherPaths.SettingsFile + ".scout-withdrawal";
LauncherPaths.DenyDirectory = true;
WithPeer("stop", release =>
{
    Check(Store.CommitScoutChoice(false, false, 42) == ScoutChoiceSave.Failed &&
        Store.Current.Telemetry.ConsentState == "declined", "directory denial stops sampling immediately");
    release();
}, expected: true, waitForLock: false);
Check(Store.Reload().Telemetry.ConsentState == "declined" && Store.Load(false).Telemetry.StarScoutSyncUid == 42 &&
    !Store.TrySetScoutConsent(true, false, 42) && !Store.Save(oldSettings) &&
    File.ReadAllText(LauncherPaths.SettingsFile) == oldBytes && !File.Exists(marker),
    "all writes denied: withdrawal survives reload, stale save and failed regrant");
Check(!Store.TryReplaceSettings(() => throw new Exception("restore while withdrawal pending")),
    "pending withdrawal blocks raw replacement");
var changed = System.Text.Json.Nodes.JsonNode.Parse(oldBytes)!;
changed["notifications"]!["volume"] = 33;
changed["futureOption"] = "keep";
File.WriteAllText(LauncherPaths.SettingsFile, changed.ToJsonString());
LauncherPaths.DenyDirectory = false;
Check(Store.RetryScoutWithdrawal() == ScoutChoiceSave.Saved && !Store.Save(Store.Current) &&
    Store.Reload().Notifications.Volume == 33 && File.ReadAllText(LauncherPaths.SettingsFile).Contains("futureOption"),
    "restored permissions patch only consent, preserve external changes and reject stale cache");
WithPeer("marker", release => release(), true, false);
Check(Store.Current.Telemetry.StarScoutChoicePending, "fresh process reads recovered withdrawal and pending account");
Check(Store.TrySetScoutConsent(true, false, 42) && Store.RetryScoutWithdrawal() == ScoutChoiceSave.Saved &&
    Store.Reload().Telemetry.ConsentState == "accepted", "obsolete retry cannot overwrite a new grant");
LauncherPaths.Denied = true;
Check(Store.CommitScoutChoice(false, true, 42) == ScoutChoiceSave.MarkerOnly &&
    Store.Reload().Telemetry is { StarScoutSyncUid: 0, StarScoutChoicePending: false }, "first refusal cannot revoke a future account");
LauncherPaths.Denied = false;
using (File.Open(marker, FileMode.Open, FileAccess.Read, FileShare.Read))
{
    Check(!Store.TrySetScoutConsent(true, false, 42) && Store.Current.Telemetry.ConsentState == "declined" &&
        !File.ReadAllText(LauncherPaths.SettingsFile).Contains("accepted"), "failed marker retirement never leaves a durable grant");
}
Check(Store.RetryScoutWithdrawal() == ScoutChoiceSave.Saved && !File.Exists(marker), "marker retirement retries safely");
Check(Store.TrySetScoutConsent(true, false, 42), "grant after retirement");
File.WriteAllText(LauncherPaths.SettingsFile + ".scout-off", "42");
Check(Store.Reload().Telemetry is { ConsentState: "declined", StarScoutSyncUid: 42 } &&
    Store.RetryScoutWithdrawal() == ScoutChoiceSave.Saved && !File.Exists(LauncherPaths.SettingsFile + ".scout-off"),
    "stable-line withdrawal marker migrates only after saving a decline");
Check(Store.TrySetScoutConsent(true, false, 42), "fresh grant for cross-process retry");
var priorGrant = Store.Load(false);
LauncherPaths.DenyDirectory = true;
Check(Store.CommitScoutChoice(false, false, 42) == ScoutChoiceSave.Failed, "unsaved refusal awaiting recovery");
LauncherPaths.DenyDirectory = false;
WithPeer("grant", release => release(), true, false);
Check(Store.RetryScoutWithdrawal() == ScoutChoiceSave.Saved && !Store.Save(priorGrant) &&
    !Store.Save(Store.Current) && Store.Reload().Telemetry.ConsentState == "accepted",
    "a newer explicit peer grant supersedes a queued retry and invalidates same-value snapshots");
Console.WriteLine($"{count} checks passed");
