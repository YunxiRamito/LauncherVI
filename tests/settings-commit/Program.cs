using System.Diagnostics;
using System.Security.AccessControl;
using LauncherVI.Engine;
using Store = LauncherVI.Engine.LauncherSettingsStore;
using Changes = LauncherVI.Engine.LauncherSettingsChanges;

static bool LiveBusy()
{
    try { Store.ReloadLive(); return false; }
    catch (IOException) { return true; }
}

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
        "reloadLive" => LiveBusy(),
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
            if (operation == "reloadLive" && !peer.WaitForExit(2000))
                throw new Exception("live reload queued behind other process");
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
{
    const string port = "naixue2233/yukibare";
    var previous = new LauncherSettings().Normalize();
    Check(previous.Precompile.OnLaunch && !previous.Precompile.SkipsOnLaunch(port), "no skip by default");
    live.Precompile.SetSkipOnLaunch("  " + port.ToUpperInvariant() + "  ", true);
    live.Precompile.SetSkipOnLaunch(port, true);
    live.Precompile.SetSkipOnLaunch(LauncherLocalRepository.Id, true);
    live.Precompile.SetSkipOnLaunch("", true);
    Check(Store.Save(live), "save per-repository skip");
    var roundtrip = Store.Load(false).Precompile;
    Check(roundtrip.OnLaunch && roundtrip.SkipOnLaunchRepos.Count == 1 && roundtrip.SkipsOnLaunch(port)
        && !roundtrip.SkipsOnLaunch(repo) && roundtrip.Compiled.Count == 0 && roundtrip.Unsupported.Count == 0
        && roundtrip.PipelineWarm.Count == 0, "skip is case-insensitive, scoped and independent of cache receipts");
    live.Precompile.SetSkipOnLaunch(port, false);
    Check(Store.Save(live) && !Store.Load(false).Precompile.SkipsOnLaunch(port), "opt back into auto precompile");
}
{
    const string upstream = "gamingwithhomie/larp";
    const string alternate = "larpcity/larp";
    const string beer = "Beer-XOF/Beer";
    var colors = new LauncherSettings();
    colors.SetPortProfileValue(upstream, "panel_color", "navy");
    colors.SetPortProfileValue(alternate, "panel_color", "plum");
    colors.SetPortProfileValue(alternate, "extra_panel_color", "wine");
    colors.SetPortProfileValue(beer, "panel_color", "navy");
    colors.Normalize().Normalize();
    Check(colors.GetPortProfileValue(upstream, "extra_panel_color") == "navy"
          && colors.GetPortProfileValue(upstream, "panel_color") is null, "migrate upstream panel color only once");
    Check(colors.GetPortProfileValue(alternate, "extra_panel_color") == "wine"
          && colors.GetPortProfileValue(alternate, "panel_color") is null, "preserve the existing ten-color selection");
    Check(colors.GetPortProfileValue(beer, "panel_color") == "navy"
          && colors.GetPortProfileValue(beer, "extra_panel_color") is null, "retain another port's own panel color");
    colors.SetPortProfileValue(upstream, "extra_panel_color", null);
    colors.SetPortProfileValue(upstream, "panel_color", "default");
    Check(colors.Normalize().PortProfileValuesFor(upstream).Count == 0, "default cannot revive an old panel color");
    colors.SetPortProfileValue(upstream, "panel_color", "custom");
    Check(colors.Normalize().GetPortProfileValue(upstream, "panel_color") == "custom", "leave custom palettes alone");
}
{
    string gameFolder = Path.Combine(LauncherPaths.DataDir, "directory");
    Check(!Changes.SelectGameDirectory(new LauncherSettings(), gameFolder), "directory rejects obsolete settings");
    live.Precompile.Compiled["probe"] = "pending";
    using (File.Open(LauncherPaths.SettingsFile, FileMode.Open, FileAccess.Read, FileShare.None))
        Check(!Changes.SelectGameDirectory(live, gameFolder) && live.GameDir.Length == 0 &&
            live.ShaderRoot.Length == 0 && live.Precompile.Compiled.ContainsKey("probe"), "locked settings preserve game folder and progress");
    live.Notifications.Volume = 31;
    Check(Changes.SelectGameDirectory(live, gameFolder) && live.GameDir == gameFolder && live.ShaderRoot.Length > 0 &&
        !live.Precompile.Compiled.ContainsKey("probe") && live.Notifications.Volume == 31, "publish directory defaults after commit");
    Check(System.Text.Json.JsonSerializer.Deserialize<LauncherSettings>(File.ReadAllText(LauncherPaths.SettingsFile),
        new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true })!.Notifications.Volume == 20,
        "directory commit excludes pending volume");
    live.Notifications.Volume = 20;
    Check(Changes.SelectGameDirectory(live, "") && live.GameDir == "" && live.GameExe == "", "clear directory transaction");
}
var oldCheck = RepositoryDownloader.Fetch;
LauncherRepositoryRegistration NewRegistration() => new(LauncherRuntime.UpdateCoordinator.AcquireRepoWriteLockAsync,
    () => Store.Current, Store.InstalledVersionsForUpdate, Store.TryCommit, LauncherRuntime.AdapterFor, LauncherRuntime.RegisterInstalledPort);
var registration = NewRegistration();
var first = LauncherUpdates.CheckAsync(registration, default);
live = Store.ReloadLive();
{
    string originalText = File.ReadAllText(LauncherPaths.SettingsFile);
    try
    {
        File.WriteAllText(LauncherPaths.SettingsFile, "{");
        try { Store.ReloadLive(); throw new Exception("corrupt live settings accepted"); }
        catch (System.Text.Json.JsonException) { }
        Check(ReferenceEquals(Store.Current, live) && File.ReadAllText(LauncherPaths.SettingsFile) == "{",
            "bad live reload preserves cached instance and source");
    }
    finally { File.WriteAllText(LauncherPaths.SettingsFile, originalText); }
}
live.Notifications.Volume = 80;
Check(Store.Save(live), "volume saved during fetch");
var catalog = new RepositoryCatalog([]);
oldCheck.SetResult(catalog);
var result = await first;
Check(ReferenceEquals(live, Store.Current) && Store.Load(false).Notifications.Volume == 80 &&
    Store.Load(false).Updates.LastCheckAt == result.CheckedAt, "check merges into reloaded settings");
Check(ReferenceEquals(live, Store.Current), "read-only queries leave cache intact");
await PreflightChecks.RunAsync(Check);
live.Notifications.Volume = 77;
var windowSettings = new LauncherVI.WindowSettings(() => Store.Current,
    Store.Reload, Store.TryCommit, Changes.PersistSaveSelection, () => Store.Load(false).DiskRevision);
{
    var owner = new LauncherSettings { GameDir = "original" };
    var access = windowSettings with { Read = () => owner };
    var picked = access.CaptureDirectoryEdit("folder A");
    owner.Notifications.Volume = 35;
    Check(picked("folder A") && !picked("folder B"), "folder picker follows only its original input");
    owner.GameDir = "newer";
    Check(!picked("folder A"), "late folder pick rejected after game directory changed");
    var probing = access.CaptureDirectoryEdit("folder A");
    owner = new LauncherSettings { GameDir = "newer" };
    Check(!probing("folder A"), "late folder probe rejected after reload even with the same directory");
}
{
    var owner = new LauncherSettings();
    var disk = new LauncherSettings();
    owner.Notifications.Volume = 22;
    disk.Notifications.Volume = 54;
    var access = windowSettings with { Read = () => owner, TryCommit = (change, publish) =>
    {
        if (!change(disk)) return false;
        publish(owner, disk);
        return true;
    }};
    bool Select(LauncherVI.WindowSettings session) => session.SelectRepository(owner, "", "", "second", "v2");
    var rejected = access with { TryCommit = (_, _) => false };
    Check(!Select(rejected) && !rejected.DismissNvidiaPrompt(owner) && !owner.Launch.DismissNvidiaProfilePrompt &&
        owner.Ui.SelectedRepo == "", "failed preferences stay unpublished");
    var replaced = access with { Read = () => new LauncherSettings() };
    Check(!Select(replaced) && !replaced.DismissNvidiaPrompt(owner), "old dialog cannot change replacement");
    disk.Ui.SelectedVersion = "v1";
    Check(!Select(access) && disk.Ui.SelectedVersion == "v1", "reject newer disk version");
    disk.Ui.SelectedVersion = "";
    owner.Ui.SelectedRepo = "other";
    Check(!Select(access) && disk.Ui.SelectedRepo == "", "reject newer live selection");
    owner.Ui.SelectedRepo = "";
    Check(Select(access) && owner.Ui.SelectedRepo == "second" && owner.Ui.SelectedVersion == "v2" &&
        disk.Ui.SelectedRepo == "second" && disk.Ui.SelectedVersion == "v2", "selection published together");
    Check(access.DismissNvidiaPrompt(owner) && disk.Launch.DismissNvidiaProfilePrompt &&
        owner.Launch.DismissNvidiaProfilePrompt && owner.Notifications.Volume == 22 &&
        disk.Notifications.Volume == 54, "prompt keeps pending fields separate");
}
{
    var owner = new LauncherSettings();
    var disk = new LauncherSettings();
    int changes = 0, timers = 0, workers = 0, failures = 0;
    bool denied = false;
    var access = windowSettings with { Read = () => owner, TryCommit = (edit, publish) =>
    {
        changes++;
        if (denied || !edit(disk)) return false;
        publish(owner, disk);
        return true;
    }};
    using var lifetime = new CancellationTokenSource();
    var prefs = new LauncherVI.PortPreferences(access, lifetime.Token, () => failures++, () => timers++, () => workers++);
    owner.Notifications.Volume = 17;
    prefs.Interval(1);
    prefs.AutoCheck(false);
    prefs.AutoApply(true);
    prefs.Concurrency(99);
    Check(timers == 2 && workers == 1 && owner.Updates is { IntervalMinutes: 5, AutoCheck: false, AutoApply: true, MaxConcurrency: 8 }
        && disk.Notifications.Volume != 17, "port settings publish only committed fields");
    disk.Updates.IntervalMinutes = 42;
    prefs.Interval(30);
    denied = true;
    prefs.Concurrency(3);
    Check(failures == 2 && timers == 2 && workers == 1 && disk.Updates.IntervalMinutes == 42 &&
        owner.Updates.MaxConcurrency == 8, "stale and denied port changes preserve state and scheduling");
    lifetime.Cancel();
    prefs.AutoApply(false);
    Check(changes == 6 && owner.Updates.AutoApply, "closed port preferences reject new work");
}
{
    var welcome = new LauncherSettings { WelcomePending = true };
    var stored = new LauncherSettings { WelcomePending = true };
    stored.WelcomeSeen.Add("other");
    var access = windowSettings with { Read = () => welcome, TryCommit = (change, publish) =>
    {
        if (!change(stored)) return false;
        publish(welcome, stored);
        return true;
    }};
    var denied = access with { TryCommit = (_, _) => false };
    Check(!denied.SaveWelcome(welcome, ["theme"], true) && welcome.WelcomePending && welcome.WelcomeSeen.Count == 0,
        "welcome rejection cannot publish completion");
    Check(!access.SaveWelcome(new(), ["stale"]) && !stored.WelcomeSeen.Contains("stale"), "stale welcome owner ignored");
    Check(access.SaveWelcome(welcome, ["theme"], true) && !welcome.WelcomePending &&
        welcome.WelcomeSeen.SetEquals(["other", "theme"]), "welcome completion merges concurrent pages");
    welcome.WelcomePending = true;
    Check(access.SaveWelcome(welcome, ["scout"]) && !stored.WelcomePending && !welcome.WelcomePending,
        "late page visit cannot undo completed welcome");
}
bool SetVolume(LauncherVI.WindowSettings access, NotificationSettings owner, int previous, int value) =>
    access.EditNotice(owner, n => n.Volume, (n, v) => n.Volume = v, previous, value);
Check(!SetVolume(windowSettings, live.Notifications, 77, 32) && live.Notifications.Volume == 77,
    "pending volume does not overwrite external edit");
live.Notifications.Volume = 80;
Check(!SetVolume(windowSettings, new NotificationSettings(), 80, 32) &&
    !SetVolume(windowSettings with { TryCommit = (_, _) => false }, live.Notifications, 80, 32)
    && live.Notifications.Volume == 80, "stale or denied volume leaves live settings intact");
Check(SetVolume(windowSettings, live.Notifications, 80, 32) && Store.Load(false).Notifications.Volume == 32
    && live.Notifications.Volume == 32 && SetVolume(windowSettings, live.Notifications, 32, 80), "volume round trip");
live.Notifications.Volume = 77;
Check(windowSettings.SaveWelcome(live, ["directory"]) && live.WelcomeSeen.Contains("directory") && Store.Load(false).WelcomeSeen.Contains("directory") &&
    Store.Load(false).Notifications.Volume == 80, "welcome persists independently");
{
    string original = live.Ui.Language;
    string next = original == "en" ? "zh-CN" : "en";
    LauncherPaths.Denied = true;
    try { Check(!windowSettings.SaveLanguage(next), "language write denied"); }
    finally { LauncherPaths.Denied = false; }
    Check(live.Ui.Language == original && Store.Load(false).Ui.Language == original, "language rejection preserves state");
    Check(windowSettings.SaveLanguage(next) && live.Ui.Language == next && Store.Load(false).Ui.Language == next &&
        Store.Load(false).Notifications.Volume == 80, "language changes independently");
    Check(windowSettings.SaveLanguage(original), "language restored");
}
Check(windowSettings.Edit(value => value.Updates.IntervalMinutes = 37) &&
    Store.Load(false).Updates.IntervalMinutes == 37 && live.Updates.IntervalMinutes == 37 &&
    Store.Load(false).Notifications.Volume == 80, "window edit commits only changed field");
Check(Changes.MarkPipelineWarmed(live, repo, "test-version", Path.GetTempPath()) &&
    Store.Load(false).Precompile.PipelineWarm[repo] == live.Precompile.PipelineWarm[repo] &&
    Store.Load(false).Notifications.Volume == 80 && live.Notifications.Volume == 77,
    "pipeline record does not persist drafts");
Check(!Changes.MarkPipelineWarmed(new LauncherSettings(), repo, "old", Path.GetTempPath()), "reject stale warmup record");
LauncherPaths.Denied = true;
Check(!Changes.SetPrecompileUnsupported(live, repo, "v1", true) && !live.IsPrecompileUnsupported(repo, "v1"),
    "failed support write stays unpublished");
LauncherPaths.Denied = false;
live.MarkShaderCompiled(repo, "v2");
live.Stats.LastPrecompileAt = "2026-01-02T00:00:00Z";
Check(Changes.SetPrecompileUnsupported(live, repo, "v1", true) && Store.Load(false).IsPrecompileUnsupported(repo, "v1")
    && !Store.Load(false).IsShaderCompiled(repo, "v2"), "support marker excludes pending completion");
Check(!Changes.SetPrecompileUnsupported(live, repo, "v2", false) && live.IsPrecompileUnsupported(repo, "v1"),
    "cannot remove another version's support marker");
LauncherPaths.Denied = true;
Check(!Changes.SetPrecompileUnsupported(live, repo, "v1", false) && live.IsPrecompileUnsupported(repo, "v1"),
    "failed support removal retains marker");
LauncherPaths.Denied = false;
var targetCommit = new LauncherVI.PrecompileCommit(windowSettings, live, live.FindInstalled(repo) ??
    new InstalledPort { Repo = repo, Version = "v2" });
Check(Changes.SetPrecompileUnsupported(live, repo, "v1", false) && targetCommit.Commit(draft =>
    {
        draft.MarkShaderCompiled(repo, "v2");
        draft.Stats.LastPrecompileAt = live.Stats.LastPrecompileAt;
    }) && Store.Load(false).IsShaderCompiled(repo, "v2") && !Store.Load(false).IsPrecompileUnsupported(repo, "v1")
    && Store.Load(false).Notifications.Volume == 80 && !Changes.SetPrecompileUnsupported(new LauncherSettings(), repo, "v1", true),
    "persist only target precompile records and reject stale settings");
int originalProfile = live.Saves.Profile;
live.Saves.Profile = 2;
live.Saves.Dir = "pending";
Check(Changes.PersistSaveSelection(live, false) && Store.Load(false).Saves.Profile == 2 &&
    Store.Load(false).Saves.Dir != "pending" && Store.Load(false).Notifications.Volume == 80,
    "profile selection excludes draft directory and notifications");
Check(!Changes.PersistSaveSelection(new LauncherSettings(), true) &&
    Store.Load(false).Saves.Profile == 2, "stale save view rejected");
live.Saves.Dir = Store.Load(false).Saves.Dir;
live.Saves.Profile = originalProfile;
Check(Changes.PersistSaveSelection(live, false), "original profile restored");
Check(Changes.SetUpdateMode("manual") && Changes.SetUpdateSource(false, " cc ") &&
    live.Updates.PreferredSource == "VI-CC" && Store.Load(false).Updates.PreferredSource == "VI-CC" &&
    Changes.SkipLauncherVersion("1.0.0") && Store.Load(false).Updates.Mode == "manual" &&
    !Store.Load(false).Updates.AutoProbeSource && Store.Load(false).Updates.SkippedTag == "1.0.0" &&
    live.Updates.SkippedTag == "1.0.0" && Store.Load(false).Notifications.Volume == 80 &&
    live.Notifications.Volume == 77, "update preferences preserve pending notification changes");
Check(windowSettings.SkipModVersion("rollback-test", "2") &&
    Store.Load(false).Updates.IsModVersionSkipped("rollback-test", "2") &&
    live.Updates.IsModVersionSkipped("rollback-test", "2") &&
    Store.Load(false).Notifications.Volume == 80 && live.Notifications.Volume == 77,
    "rollback skip preserves pending notification edits");
Check(windowSettings.Profiles.SetProfileValue(repo, "sample", "yes") && live.Notifications.Volume == 77 &&
    Store.Load(false).Notifications.Volume == 80, "commit does not flush an unrelated pending UI edit");

{
    var portForCompile = new InstalledPort { Repo = "manual-test", Version = "1", PortDir = "test" };
    var completion = new LauncherVI.PrecompileCommit(windowSettings, live, portForCompile);
    void RecordCompile(LauncherSettings draft) => draft.MarkShaderCompiled("manual-test", "1");
    string cacheRoot = live.ShaderRoot, mode = live.Precompile.CacheMode;
    live.ShaderRoot = Path.Combine(Path.GetTempPath(), "other-cache");
    Check(!completion.Commit(RecordCompile), "reject stale shader directory");
    live.ShaderRoot = cacheRoot;
    live.Precompile.CacheMode = "different";
    Check(!completion.Commit(RecordCompile), "reject stale shader cache mode");
    live.Precompile.CacheMode = mode;
    portForCompile.Version = "2";
    Check(!completion.Commit(_ => throw new Exception("stale compile")), "reject replaced manual compilation target");
    portForCompile.Version = "1";
    string cache = Path.Combine(LauncherPaths.DataDir, "interrupted");
    LauncherPipelineWarmup.MarkIncomplete(cache, true, true);
    Action RecordWithMarkers(LauncherSettings draft)
    {
        RecordCompile(draft);
        return () => LauncherPipelineWarmup.ClearIncomplete(cache);
    }
    LauncherPaths.Denied = true;
    Check(!completion.CommitWithMarkers(RecordWithMarkers) && !live.Precompile.Compiled.ContainsKey("manual-test"),
        "failed manual compile commit preserves live settings");
    Check(LauncherPipelineWarmup.HasShaderIncompleteMarker(cache) &&
        LauncherPipelineWarmup.HasPipelineIncompleteMarker(cache), "rejected commit preserves both retry markers");
    LauncherPaths.Denied = false;
    Check(completion.CommitWithMarkers(RecordWithMarkers) && live.Precompile.Compiled["manual-test"] ==
        Store.Load(false).Precompile.Compiled["manual-test"] && Store.Load(false).Notifications.Volume == 80,
        "build-only target records completion without flushing pending volume");
    Check(!LauncherPipelineWarmup.HasShaderIncompleteMarker(cache) &&
        !LauncherPipelineWarmup.HasPipelineIncompleteMarker(cache), "committed retry clears both markers");
    void SwitchCache(LauncherSettings s)
    {
        s.Precompile.CacheMode = "perPort";
        s.ResetCacheProgress();
    }
    LauncherPaths.Denied = true;
    Check(!windowSettings.Edit(SwitchCache) && live.Precompile.Compiled.ContainsKey("manual-test"),
        "cache mode rejection preserves previous compilation");
    LauncherPaths.Denied = false;
    Check(windowSettings.Edit(SwitchCache) && !live.Precompile.Compiled.ContainsKey("manual-test") &&
        !Store.Load(false).Precompile.Compiled.ContainsKey("manual-test") && Store.Load(false).Notifications.Volume == 80,
        "committed cache mode resets progress without touching pending volume");
    bool original = live.Launch.OneClickLaunch;
    LauncherPaths.Denied = true;
    Check(!windowSettings.Edit(s => s.Launch.OneClickLaunch = !original) && live.Launch.OneClickLaunch == original,
        "failed launch preference leaves state untouched");
    var legacyLaunch = System.Text.Json.JsonSerializer.Deserialize<LaunchSettings>("{}")!;
    Check(!legacyLaunch.ExitAfterGame && !live.Launch.ExitAfterGame,
        "old and new settings return to the launcher after a game");
    Check(!windowSettings.Edit(s => s.Launch.ExitAfterGame = true) && !live.Launch.ExitAfterGame &&
        !Store.Load(false).Launch.ExitAfterGame, "rejected exit preference leaves live and saved choices unchanged");
    Check(!windowSettings.Edit(s => s.Launch.MemoryCleanup = MemoryCleanupMode.Always) &&
        live.Launch.MemoryCleanup == MemoryCleanupMode.LowMemory &&
        Store.Load(false).Launch.MemoryCleanup == MemoryCleanupMode.LowMemory,
        "rejected memory cleanup opt-in leaves the saved and live default unchanged");
    LauncherPaths.Denied = false;
    Check(windowSettings.Edit(s => s.Launch.ExitAfterGame = true) && live.Launch.ExitAfterGame &&
        Store.Load(false).Launch.ExitAfterGame && live.Notifications.Volume == 77 &&
        Store.Load(false).Notifications.Volume == 80, "exit preference persists without flushing pending volume");
    foreach (var cleanupMode in new[] { MemoryCleanupMode.Always, MemoryCleanupMode.Off, MemoryCleanupMode.LowMemory })
    {
        Check(windowSettings.Edit(s => s.Launch.MemoryCleanup = cleanupMode) && live.Launch.MemoryCleanup == cleanupMode &&
            Store.Load(false).Launch.MemoryCleanup == cleanupMode && live.Launch.ExitAfterGame &&
            Store.Load(false).Launch.ExitAfterGame && live.Notifications.Volume == 77 &&
            Store.Load(false).Notifications.Volume == 80, $"memory cleanup {cleanupMode} preserves exit intent and pending volume");
    }
    Check(windowSettings.Edit(s => s.Launch.ExitAfterGame = legacyLaunch.ExitAfterGame) &&
        !live.Launch.ExitAfterGame && !Store.Load(false).Launch.ExitAfterGame &&
        live.Launch.OneClickLaunch == original, "resetting the exit choice preserves other launch preferences");
    Check(windowSettings.Edit(s => s.Precompile.ExtraArgs = ["--example"]) &&
        windowSettings.Edit(s => s.WelcomeSeen.Add("theme")) && Store.Load(false).WelcomeSeen.Contains("theme") &&
        Store.Load(false).Precompile.ExtraArgs.SequenceEqual(["--example"]) &&
        live.Notifications.Volume == 77 && Store.Load(false).Notifications.Volume == 80,
        "precompile and welcome edits preserve pending volume");
    const string resetRepo = "extras/reset";
    Check(Changes.EditExtras(resetRepo, values =>
    {
        values[RepositoryExtras.RememberKey] = "1";
        values[RepositoryExtras.ChosenKey] = "keep";
        values[RepositoryExtras.UnchosenKey] = "omit";
        values["quality"] = "medium";
    }), "seed remembered extras");
    var reset = windowSettings.CaptureExtraReset(live, resetRepo);
    var profile = live.Ui.LaunchProfiles[resetRepo];
    profile[RepositoryExtras.ChosenKey] = "new";
    Check(!reset(), "reject stale extra selection");
    profile[RepositoryExtras.ChosenKey] = "keep";
    profile["quality"] = "high";
    LauncherPaths.Denied = true;
    Check(!reset() && profile.Count == 4, "failed extra reset keeps all keys");
    LauncherPaths.Denied = false;
    Check(reset() && !reset() && profile.Count == 1 && profile["quality"] == "high" &&
        Store.Load(false).LaunchProfileFor(resetRepo)["quality"] == "medium", "extra reset commits only remembered choices once");
    string scope = RepositoryExtras.ChoiceScope("v2", "gpu");
    Check(Changes.EditExtras(resetRepo, values =>
    {
        values[scope + RepositoryExtras.RememberKey] = "1";
        values[scope + RepositoryExtras.ChosenKey] = "mod:pack";
        values[scope + "pack.mod:pack"] = "base,extra";
        values[scope + RepositoryExtras.ModsKey] = "0";
        values[RepositoryExtras.RemoveOldKey] = "1";
        values[RepositoryExtras.StateKey("build." + scope + "runtime")] = "done";
    }), "seed build-specific choices and independent switches");
    var scopedReset = windowSettings.CaptureExtraReset(live, resetRepo);
    var scoped = live.Ui.LaunchProfiles[resetRepo];
    scoped[scope + "pack.mod:pack"] = "new";
    Check(!scopedReset(), "changed pack selection invalidates an open reset prompt");
    scoped[scope + "pack.mod:pack"] = "base,extra";
    Check(scopedReset() && !scopedReset() && !RepositoryExtras.HasChoices(scoped) &&
        !scoped.ContainsKey(scope + "pack.mod:pack") && scoped[scope + RepositoryExtras.ModsKey] == "0" &&
        scoped[RepositoryExtras.RemoveOldKey] == "1" && scoped[RepositoryExtras.StateKey("build." + scope + "runtime")] == "done" &&
        !RepositoryExtras.HasChoices(Store.Load(false).LaunchProfileFor(resetRepo)),
        "reset only choices, preserving build switches, upgrade preference and completed files");
}

foreach (bool reverse in new[] { false, true })
{
    var slotA = new LauncherSettings();
    var slotB = new LauncherSettings();
    var owner = reverse ? slotB : slotA;
    var peer = reverse ? slotA : slotB;
    var disk = new LauncherSettings();
    var isolated = windowSettings with
    {
        Read = () => owner,
        TryCommit = (edit, publish) =>
        {
            if (!edit(disk)) return false;
            publish(owner, disk);
            return true;
        }
    };
    owner.Saves.LocalSlotNotes["pending"] = "unsaved";
    owner.Saves.ReservedManualSlots["pending"] = 7;
    Check(!isolated.SetSlotNote(peer, "slot", null, "wrong") && !isolated.SetReservedSlots(peer, "slot", 0, 4)
        && isolated.SetSlotNote(owner, "slot", null, "ok") && isolated.SetReservedSlots(owner, "slot", 0, 3)
        && owner.Saves.LocalSlotNotes["slot"] == "ok" && owner.Saves.ReservedManualSlots["slot"] == 3
        && peer.Saves.LocalSlotNotes.Count == 0 && peer.Saves.ReservedManualSlots.Count == 0,
        "isolated save preferences stay with their owner");
    Check(owner.Saves.LocalSlotNotes["pending"] == "unsaved" && owner.Saves.ReservedManualSlots["pending"] == 7
        && !disk.Saves.LocalSlotNotes.ContainsKey("pending") && !disk.Saves.ReservedManualSlots.ContainsKey("pending"),
        "unrelated pending slot edits remain local");
}

Check(windowSettings.SetSlotNote(live, "slot", null, "note") && windowSettings.SetReservedSlots(live, "scope", 0, 5)
    && live.Notifications.Volume == 77 && Store.Load(false).Notifications.Volume == 80
    && Store.Load(false).Saves.LocalSlotNotes["slot"] == "note" && Store.Load(false).Saves.ReservedManualSlots["scope"] == 5,
    "slot edits persist just the selected preference");
Check(!windowSettings.SetSlotNote(live, "slot", null, "stale") && !windowSettings.SetReservedSlots(live, "scope", 0, 6)
    && live.Saves.LocalSlotNotes["slot"] == "note" && live.Saves.ReservedManualSlots["scope"] == 5,
    "stale slot editors cannot overwrite newer values");
var detachedOwner = Store.Load(false);
Check(!windowSettings.SetSlotNote(detachedOwner, "slot", "note", "") && !windowSettings.SetReservedSlots(detachedOwner, "scope", 5, 0),
    "detached slot editors are rejected even when the values match");
LauncherPaths.Denied = true;
Check(!windowSettings.SetSlotNote(live, "slot", "note", "") && !windowSettings.SetReservedSlots(live, "scope", 5, 0)
    && live.Saves.LocalSlotNotes["slot"] == "note" && live.Saves.ReservedManualSlots["scope"] == 5
    && Store.Load(false).Saves.LocalSlotNotes["slot"] == "note" && Store.Load(false).Saves.ReservedManualSlots["scope"] == 5,
    "failed slot preference writes leave disk and live settings unchanged");
LauncherPaths.Denied = false;
Check(windowSettings.SetSlotNote(live, "slot", "note", "") && windowSettings.SetReservedSlots(live, "scope", 5, 0)
    && !live.Saves.LocalSlotNotes.ContainsKey("slot") && !live.Saves.ReservedManualSlots.ContainsKey("scope")
    && !Store.Load(false).Saves.LocalSlotNotes.ContainsKey("slot") && !Store.Load(false).Saves.ReservedManualSlots.ContainsKey("scope")
    && live.Notifications.Volume == 77 && Store.Load(false).Notifications.Volume == 80,
    "clearing a note or the last reservation removes its key and preserves pending edits");

RepositoryDownloader.Fetch = new();
var slow = LauncherUpdates.CheckAsync(registration, default);
var blocked = RepositoryDownloader.Fetch;
await Task.Delay(15);
RepositoryDownloader.Fetch = new();
RepositoryDownloader.Fetch.SetResult(catalog);
var fast = await LauncherUpdates.CheckAsync(NewRegistration(), default);
blocked.SetResult(catalog);
Check((await slow).CheckedAt == fast.CheckedAt && Store.Load(false).Updates.LastCheckAt == fast.CheckedAt,
    "late response cannot replace newer result");
var timestampOnly = DateTime.UtcNow.AddMinutes(1).ToString("o");
live.Updates.LastCheckAt = timestampOnly;
live.Updates.LastResult = null;
Check(Store.Save(live), "seed timestamp-only legacy settings");
async Task RejectStaleResult()
{
    try
    {
        await LauncherUpdates.CheckAsync(registration, default);
        throw new InvalidOperationException("unpaired late check reached the auto-install caller");
    }
    catch (IOException) { }
}
await RejectStaleResult();
Check(Store.Load(false).Updates.LastCheckAt == timestampOnly && live.Updates.LastResult is null,
    "late response preserves newer timestamp even without a cached result");
live.Updates.LastResult = new UpdateCheckResult { CheckedAt = DateTime.UtcNow.AddSeconds(30).ToString("o") };
Check(Store.Save(live), "seed cached result older than the last check");
await RejectStaleResult();
Check(Store.Load(false).Updates.LastCheckAt == timestampOnly, "reject stale cache without overwriting newer timestamp");
live.Updates.LastCheckAt = fast.CheckedAt;
live.Updates.LastResult = fast;
Check(Store.Save(live), "restore cached result");

using var cancel = new CancellationTokenSource();
var apply = LauncherUpdates.ApplyAsync(registration, new(), repo, "v2", cancel.Token);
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

var committedBuild = new InstalledBuild { Repo = repo, Version = "v2" };
LauncherRepositoryInstall.Install = new();
LauncherRepositoryInstall.Install.SetResult(new(committedBuild));
var applied = await LauncherUpdates.ApplyAsync(registration, new(), repo, "v2", default);
Check(applied.Ok && ReferenceEquals(applied.Build, committedBuild), "update returns the registered build without another inventory lookup");

Check(Store.TryRecordLaunch() && Store.Load(false).Stats.Launches == 1 && live.Stats.LastLaunchAt.Length != 0 &&
    live.Notifications.Volume == 90, "record launch against the latest settings");
var projection = live.WithIsolatedParameters(repo);
projection.EffectiveParamsFor(repo).Fps = 777;
Check(live.EffectiveParamsFor(repo).Fps != 777, "launch projection isolates shared parameters");
Check(windowSettings.Profiles.SetOverride(repo, true), "enable independent params");
projection = live.WithIsolatedParameters(repo);
projection.EffectiveParamsFor(repo).Fps = 778;
Check(live.EffectiveParamsFor(repo).Fps != 778, "launch projection isolates repository parameters");
var target = LaunchParameterTarget.Selected(live);
live.Ui.SelectedRepo = "other";
Check(windowSettings.Profiles.EditParameters(target, p => { p.Fps = 95; return true; })
    && Store.Load(false).LaunchProfileFor(repo)["fps"] == "95" && live.Params.Fps != 95,
    "queued edit targets original profile");
Check(windowSettings.Profiles.SetOverride(repo, false) && !windowSettings.Profiles.EditParameters(target, p => { p.Fps = 88; return true; })
    && live.Params.Fps != 88, "removed override cannot redirect to global");
Check(windowSettings.Profiles.SaveLaunchProfile(repo, new Dictionary<string, string> { ["fps"] = "100" }) &&
    live.LaunchProfileFor(repo)["extra.keep"] == "1", "profile preserves extra state");
var stale = Store.Load(false);
Check(windowSettings.Profiles.SetProfileValue(repo, "quality", "high") && !Store.Save(stale),
    "detached stale write rejected");
LauncherPaths.Denied = true;
string before = File.ReadAllText(LauncherPaths.SettingsFile);
int oldInterval = live.Updates.IntervalMinutes;
Check(!windowSettings.Edit(value => value.Updates.IntervalMinutes = 50) &&
    live.Updates.IntervalMinutes == oldInterval, "window edit does not publish after denial");
var oldMode = live.Updates.Mode;
var oldSkip = live.Updates.SkippedTag;
var oldSource = live.Updates.PreferredSource;
Check(!Changes.SetUpdateMode("silent") && !Changes.SetUpdateSource(true, "IP") &&
    !Changes.SkipLauncherVersion("rejected") && live.Updates.Mode == oldMode &&
    live.Updates.SkippedTag == oldSkip && live.Updates.PreferredSource == oldSource,
    "denied update preference writes keep prior values");
Check(!Store.TryRecordLaunch() && live.Stats.Launches == 1, "failed statistics write leaves live count unchanged");
Store.RecordLaunchedDirectory(repo, LauncherPaths.DataDir);
Check(string.IsNullOrEmpty(live.Stats.LastLaunchedDirectory(repo)), "failed launch directory write leaves live record unchanged");
Check(!windowSettings.Profiles.SetProfileValue(repo, "quality", "bad") && live.GetPortProfileValue(repo, "quality") == "high",
    "failed profile edit not published");
Check(!Store.TrySetScoutConsent(true, false, 42) && live.Telemetry.ConsentState != "accepted",
    "failed opt-in stays off");
LauncherRepositoryInstall.Install = new();
LauncherRepositoryInstall.Install.SetResult(new(new() { Repo = repo, Version = "v3" }));
var failed = await LauncherUpdates.ApplyAsync(registration, new(), repo, "v3", default);
Check(failed.Build is null && failed.Error is { Length: > 0 } && live.FindInstalled(repo)?.Version == "v2", "failed registration not published");
try { await LauncherUpdates.CheckAsync(registration, default); throw new Exception("unchecked save"); }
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
Check(windowSettings.Profiles.EditProfile(repo, draft => draft.SetPortProfileValue(repo, "sample", null), markPrompted: true)
    && Store.Load(false).Ui.PortProfilePromptedRepos.Contains(repo) && Store.Current.GetPortProfileValue(repo, "sample") == null,
    "profile values and first-launch acknowledgement committed together");
string saved = File.ReadAllText(LauncherPaths.SettingsFile);
File.WriteAllText(LauncherPaths.SettingsFile, saved + " ");
Check(!windowSettings.Profiles.SetProfileValue(repo, "quality", "bad") && File.ReadAllText(LauncherPaths.SettingsFile) == saved + " ",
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
Check(await registration.VerifyCurrentAsync(catalog, originalPort, repo, "v2", default) is null
    && !LauncherRepositoryInstall.HoldingLease, "unverified local build cannot register");
LauncherRepositoryInstall.Verified = new() { Repo = repo, Version = "v2", Source = "adopt" };
var imported = await registration.VerifyCurrentAsync(catalog, originalPort, repo, "v2", default);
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
    await registration.VerifyCurrentAsync(catalog, imported!, repo, "v2", default);
    throw new Exception("failed registration continued");
}
catch (IOException) { }
Check(!LauncherRepositoryInstall.HoldingLease && Store.Current.FindInstalled(repo)?.IsAdopted == true,
    "failed switch retains previous registration and releases lease");
Check(!Changes.SaveCustomRepository(new(Store.Current.Ui), "local", "", "failed.exe", [], false, []) &&
    Store.Current.Ui.CustomRepositoryExecutable == "", "failed custom edit keeps previous executable");
LauncherPaths.Denied = false;
Check(Changes.SaveCustomRepository(new(Store.Current.Ui), "local", "", "custom.exe", ["--arg"], true, new() { ["test"] = "value" })
    && Store.Load(false).Ui.CustomRepositoryArguments.Single() == "--arg", "custom launch arguments and selection");
var staleDialog = new CustomRepositoryBaseline(Store.Current.Ui);
string[] editedArgs = ["--changed"];
Check(Changes.SaveCustomRepository(staleDialog, "local", "", "custom.exe", editedArgs, true, new() { ["test"] = "value" }),
    "save newer profile");
editedArgs[0] = "--leaked";
Check(Store.Current.Ui.CustomRepositoryArguments.Single() == "--changed", "editor cannot mutate published arguments");
Check(!Changes.SaveCustomRepository(staleDialog, "", "", "", [], false, []) &&
    Store.Current.Ui.CustomRepositoryExecutable == "custom.exe" &&
    Store.Load(false).Ui.CustomRepositoryArguments.Single() == "--changed", "stale clear cannot erase newer local edit");
var beforePending = new CustomRepositoryBaseline(Store.Current.Ui);
Store.Current.Ui.CustomRepositoryEnvironment["test"] = "pending";
Check(!Changes.SaveCustomRepository(beforePending, "", "", "", [], false, []) &&
    Store.Current.Ui.CustomRepositoryEnvironment["test"] == "pending" &&
    Store.Load(false).Ui.CustomRepositoryEnvironment["test"] == "value", "preserve unpublished edit");
Store.Current.Ui.CustomRepositoryEnvironment["test"] = "value";
Check(Changes.SaveCustomRepository(staleDialog, repo, "v2", null, [], false, []) &&
    Store.Current.Ui.CustomRepositoryExecutable == "custom.exe" && Store.Load(false).Ui.SelectedRepo == repo,
    "official repository selection keeps the local profile");
Check(!Changes.SaveCustomRepository(staleDialog, "other", "", null, [], false, []) &&
    Store.Current.Ui.SelectedRepo == repo && Store.Load(false).Ui.SelectedVersion == "v2",
    "stale selection cannot replace current repository");
const string manualRepo = "test/manual";
using (await LauncherRuntime.UpdateCoordinator.AcquireRepoWriteLockAsync(manualRepo, default))
{
    var manualBuild = new InstalledBuild { Repo = manualRepo, Version = "v3" };
    registration.Commit(manualBuild, select: true, selectionCancellation: cancel.Token);
    bool RegisteredOnly(LauncherSettings settings) => settings.FindInstalled(manualRepo)?.Version == "v3"
        && settings.Ui.SelectedRepo == repo && settings.Ui.SelectedVersion == "v2";
    Check(RegisteredOnly(Store.Current) && RegisteredOnly(Store.Load(false)),
        "late cancellation registers published files without changing selection");
    foreach (bool cancelLaunch in new[] { true, false })
    {
        using var launchStop = new CancellationTokenSource();
        using var taskStop = new CancellationTokenSource();
        using var selectionStop = CancellationTokenSource.CreateLinkedTokenSource(launchStop.Token, taskStop.Token);
        (cancelLaunch ? launchStop : taskStop).Cancel();
        string cancelledVersion = cancelLaunch ? "v3-launch" : "v3-task";
        Check(Store.TryCommit(draft =>
        {
            draft.SaveLaunchProfile(manualRepo, new Dictionary<string, string>
            {
                ["fps"] = "45", ["extra.remember"] = "1", ["extra.chosen"] = "a",
                ["extra.unchosen"] = "b", ["extra.a"] = "done"
            });
            return true;
        }, (state, draft) => state.SaveLaunchProfile(manualRepo, draft.LaunchProfileFor(manualRepo))),
            $"seed extras before {cancelledVersion}");
        registration.Commit(manualBuild with { Version = cancelledVersion }, select: true, resetExtras: true,
            selectionCancellation: selectionStop.Token, expectedSelection: (repo, "v2"));
        Check(new[] { Store.Current, Store.Load(false) }.All(state =>
            state.FindInstalled(manualRepo)?.Version == cancelledVersion &&
            (state.Ui.SelectedRepo, state.Ui.SelectedVersion) == (repo, "v2")),
            $"committed deployment keeps selection after {cancelledVersion}");
        Check(new[] { Store.Current, Store.Load(false) }.All(state =>
        {
            var profile = state.LaunchProfileFor(manualRepo);
            return profile["fps"] == "45" && profile["extra.remember"] == "1" &&
                profile["extra.chosen"] == "a" && profile["extra.unchosen"] == "b" && !profile.ContainsKey("extra.a");
        }), $"clear settlement while retaining extras preferences after {cancelledVersion}");
    }
    registration.Commit(manualBuild with { Version = "v3-late" }, select: true, expectedSelection: (repo, "v1"));
    Check(Store.Current.FindInstalled(manualRepo)?.Version == "v3-late" &&
        Store.Current.Ui.SelectedRepo == repo && Store.Load(false).Ui.SelectedVersion == "v2",
        "obsolete deployment registers without overwriting a newer selection");
    registration.Commit(manualBuild with { Version = "v4" }, select: false);
    Check(Store.Current.FindInstalled(manualRepo)?.Version == "v4" && Store.Load(false).Ui.SelectedRepo == repo,
        "superseded job updates registration only");
    var online = registration.Commit(manualBuild with { Version = "online" }, select: false, resetExtras: true,
        expectedSelection: (repo, "v2"));
    Check(new[] { Store.Current, Store.Load(false) }.All(state =>
        (state.Ui.SelectedRepo, state.Ui.SelectedVersion) == (repo, "v2") &&
        LauncherVI.LaunchTarget.From(online).Matches(state.FindInstalled(manualRepo)) &&
        state.LaunchProfileFor(manualRepo)["fps"] == "45"),
        "online deployment updates its target without adopting it or clearing unrelated launch preferences");
    registration.Commit(manualBuild with { Version = "v4" }, select: true);
    Check(Store.Current.Ui.SelectedRepo == manualRepo && Store.Load(false).Ui.SelectedVersion == "v4",
        "current manual install still selects its build");
}
Check(!LauncherRepositoryInstall.HoldingLease && Changes.SaveCustomRepository(new(Store.Current.Ui), repo, "v2", null, [], false, []),
    "release manual install lease and restore selection");
Check(Changes.EditExtras(repo, values => values["extra.done"] = "installed") &&
    Store.Load(false).LaunchProfileFor(repo)["fps"] == "100", "component status preserves launch arguments");
Check(!Store.TryCommit(draft => { draft.Installed[repo].PortDir = ""; return true; },
    (_, _) => throw new Exception("published invalid port")), "reject empty installation directory");
WithPeer("reloadLive", release =>
{
    var owner = Store.Current;
    LauncherPaths.BeforeReplace = () =>
    {
        release();
        Check(Task.Run(LiveBusy).WaitAsync(TimeSpan.FromSeconds(1)).GetAwaiter().GetResult(),
            "live reload never queues behind local save");
    };
    try { Check(Store.Save(owner), "external live reload returns busy while writer holds lease"); }
    finally { LauncherPaths.BeforeReplace = null; }
}, true, waitForLock: false);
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
int receiptWrites = 0;
var detached = new ScoutSyncReceipt((_, _) => { receiptWrites++; return false; });
Check(!detached.Record(Store.Current.Telemetry, 42, _ => { }) &&
    detached.Retry(new(), 42) && detached.Retry(Store.Current.Telemetry, 42) &&
    receiptWrites == 1, "consent replacement discards pending receipt without writing");
var receipt = new ScoutSyncReceipt(Changes.EditScoutSync);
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
{
    InstalledPort Installed() => new() { Repo = "test", Version = "A", PortDir = "port", Exe = "run.exe",
        DeployedAt = "first", BuildCommit = "abc" };
    var sourcePort = Installed();
    var frozen = LauncherVI.LaunchTarget.From(sourcePort);
    Check(frozen.Matches(Installed()) && !frozen.Matches(null), "deployment copy accepted and removal rejected");
    foreach (Action<InstalledPort> replace in new Action<InstalledPort>[] {
        p => p.Repo = "other", p => p.Version = "B", p => p.PortDir = "moved", p => p.Exe = "other.exe",
        p => p.DeployedAt = "second", p => p.BuildCommit = "def" })
    {
        var changedPort = Installed();
        replace(changedPort);
        Check(!frozen.Matches(changedPort), "deployment change invalidates prepared launch");
    }
    sourcePort.Version = "C";
    Check(frozen.Version == "A" && !frozen.Matches(sourcePort), "in-place update cannot rewrite launch version");
}
Console.WriteLine($"{count} checks passed");
