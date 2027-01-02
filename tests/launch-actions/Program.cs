using System.Diagnostics;
using System.Text.Json.Nodes;
using LauncherVI;
using LauncherVI.Engine;
using LauncherVI.Mcp;

if (args is ["--exit", var code])
{
    Console.WriteLine("ready");
    Console.ReadLine();
    return int.Parse(code);
}
string? scratch = args.Length == 1 ? args[0] : Environment.GetEnvironmentVariable("GTAVI_TMP");
if (string.IsNullOrEmpty(scratch) || !Path.IsPathFullyQualified(scratch))
    throw new ArgumentException("Provide an absolute temporary directory as the only argument or set GTAVI_TMP.");
string root = Directory.CreateDirectory(Path.Combine(scratch, $"launch-actions-{Guid.NewGuid():N}")).FullName;
Environment.SetEnvironmentVariable("LAUNCHER_VI_DATA", root);
// Profiles are relative to the launcher installation, not LAUNCHER_VI_DATA.
AppContext.SetData("APP_CONTEXT_BASE_DIRECTORY", Path.Combine(root, "host") + Path.DirectorySeparatorChar);
const string repo = "test/port";
int passed = 0;
try
{
    if (LauncherPaths.DataDir != root || !LauncherPaths.IsInside(root, LauncherPaths.SaveRootDir))
        throw new InvalidOperationException("Launcher data and profile roots must be redirected.");
    await CheckContinueAsync();
    CheckYukibareSkip();
    await CheckCleanupAsync();
    foreach (bool larp in new[] { false, true })
    foreach (string stop in new[] { "before", "prepare", "memory", "plugin", "cancel", "hidden", "ready" })
    {
        using var lifetime = new CancellationTokenSource();
        bool active = stop != "before";
        var order = new List<string>();
        void Step(string name)
        {
            order.Add(name);
            if (stop == name || stop == "prepare" && order.Count == 1) active = false;
        }
        bool start = await CustomLaunch.HandoffAsync(larp, () => active, () => Step("script"),
            async () => { await Task.Yield(); Step("heap"); },
            () => { Step("memory"); return Task.CompletedTask; },
            async () =>
            {
                await Task.Yield();
                Step("plugin");
                if (stop == "cancel") lifetime.Cancel();
                return stop != "hidden";
            }, lifetime.Token);
        int steps = stop switch { "before" => 0, "prepare" => 1, "memory" => 2, _ => 3 };
        Check(start == (stop == "ready") &&
            order.SequenceEqual(new[] { larp ? "heap" : "script", "memory", "plugin" }.Take(steps)),
            $"custom handoff {larp} {stop}");
    }
    var tail = new ScriptOutput();
    Check(tail.Error("script", null) == null && tail.Error("script", 0) == null, "healthy script");
    Check(tail.Error("script", unchecked((int)0xC000013A)) == "script\n0xC000013A", "Ctrl+C detail");
    Parallel.For(0, 1000, i => tail.Observe(i.ToString()));
    Check(tail.Error("script", 7)!.Split('\n').Length == 15, "bounded concurrent tail");
    for (int i = 0; i < 13; i++) tail.Observe($"line{i}");
    Check(tail.Error("script", 7) == "script\n0x00000007\n\n" +
        string.Join("\n", Enumerable.Range(1, 12).Select(i => $"line{i}")), "last twelve lines");
    await CheckCustomAsync();
    CheckMultiplayer();
    Console.WriteLine($"Launch actions: {passed} checks passed.");
    return 0;
}
finally
{
    Directory.Delete(root, recursive: true);
}

void Check(bool ok, string message)
{
    if (!ok) throw new InvalidOperationException(message);
    passed++;
}

static WindowSettings Access(Func<LauncherSettings> current, Func<LauncherSettings, bool, bool>? persist = null) =>
    new(current, () => throw new NotSupportedException(),
        (_, _) => throw new NotSupportedException(), persist ?? ((_, _) => throw new NotSupportedException()), () => null);

static string Put(string path, string content = "fixture")
{
    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
    File.WriteAllText(path, content);
    return path;
}

void CheckYukibareSkip()
{
    const string id = "naixue2233/yukibare";
    const string key = "YUKIBARE_FIRST_START_PRELOAD";
    LaunchPlan Play(params string[] tail) => new()
    {
        Exe = Path.Combine(root, "yukibare.exe"), Workdir = root,
        Args = ["play", "game.exe", .. tail], Env = { ["YUKIBARE_CACHE_DIR"] = root }
    };
    var plain = Play();
    Check(LauncherYukibare.SkipAutomaticPreload(id, plain).Args.SequenceEqual(
        ["play", "game.exe", "--set", key + "=0"]) && plain.Args.Count == 2,
        "Yukibare 0.0.4 / 0.0.6 play does not open a second automatic preload");
    foreach (string name in new[] { key, key.ToLowerInvariant(), "YUKIBARE_PRELOAD", "yukibare_preload" })
    {
        var forced = Play();
        forced.Env[name] = "1";
        Check(ReferenceEquals(LauncherYukibare.SkipAutomaticPreload(id, forced), forced),
            "Keep explicit preload environment setting: " + name);
    }
    var plan = Play("--", "--preload");
    var skipped = LauncherYukibare.SkipAutomaticPreload(id.ToUpperInvariant(), plan);
    Check(skipped.Args.SequenceEqual(["play", "game.exe", "--set", key + "=0", "--", "--preload"]) &&
        skipped.Env["YUKIBARE_CACHE_DIR"] == root && skipped.Workdir == root &&
        plan.Args.SequenceEqual(["play", "game.exe", "--", "--preload"]) && !plan.Env.ContainsKey(key),
        "Yukibare skips only this play invocation and preserves game arguments");
    Check(ReferenceEquals(LauncherYukibare.SkipAutomaticPreload(repo, plan), plan),
        "A different repository is unaffected even with the same executable");
    foreach (var other in new[] { skipped, Play("--set", "YUKIBARE_PRELOAD=1"), Play("--set", key + "=1"), Play("--set=" + key + "=1"),
        Play("--preload"), new LaunchPlan { Exe = "other.exe", Args = ["play"] },
        new LaunchPlan { Exe = plan.Exe, Args = ["preload", "--all"] } })
        Check(ReferenceEquals(LauncherYukibare.SkipAutomaticPreload(id, other), other),
            "Preserve explicit overrides, manual compilation and unrelated launchers");
}

void CheckMultiplayer()
{
    string exe = Put(Path.Combine(root, "mp", "vodka.exe"));
    Put(Path.Combine(root, "mp", "shader-replace", "shader"));
    Put(Path.Combine(root, "mp", "streamline", "sl.interposer.dll"));
    string? inherited = Environment.GetEnvironmentVariable("SIXM_LAUNCH_JOIN");
    var plan = new LaunchPlan { Exe = exe, Args = ["run", "title.exe", "--execute"] };
    plan.Env["LARP_SAFE_MODE"] = "0";
    plan.Env["larp_sharpening"] = "0.2";
    var official = LauncherLarpLaunch.MultiplayerEnvironmentFor(exe, plan.Env, "one.example:30120", true);
    Check(official["VODKA_PLAY_ONLINE"] == "1" && official["FASTERMP_NO_ANALYTICS"] == "1" &&
        official["SIXM_LAUNCH_JOIN"] == "one.example:30120" && official["LARP_LAZY_PIPELINES"] == "1" &&
        official["LARP_ANISO_16"] == "1" && official["LARP_SHARPENING"] == "0.5" &&
        official["LARP_SAFE_MODE"] == "0", "official overlay preserves the per-attempt safe mode");
    Check(official["LARP_STREAMLINE_DIR"] == Path.Combine(root, "mp", "streamline") &&
        !official.ContainsKey("LARP_DLSS_PATH"), "only installed media is forwarded");
    var custom = LauncherLarpLaunch.MultiplayerEnvironmentFor(exe, plan.Env, "two.example:30121", false);
    Check(custom["SIXM_LAUNCH_JOIN"] == "two.example:30121" && custom["LARP_SHARPENING"] == "0.2" &&
        !custom.ContainsKey("LARP_ANISO_16") && official["SIXM_LAUNCH_JOIN"] == "one.example:30120",
        "custom server uses independent join state and preserves graphics settings");
    var single = LauncherLarpLaunch.Prepare(plan, null, "", root);
    Check(plan.Env.Count == 2 && plan.Env["larp_sharpening"] == "0.2" &&
        !single.Env.ContainsKey("SIXM_LAUNCH_JOIN") && !single.Env.ContainsKey("VODKA_PLAY_ONLINE") &&
        Environment.GetEnvironmentVariable("SIXM_LAUNCH_JOIN") == inherited,
        "multiplayer leaves the launch plan, parent process and subsequent solo launches unchanged");
}

async Task CheckContinueAsync()
{
    const string active = "SARC0000~1111111111111111";
    const string newer = "SARC0001~2222222222222222";
    const string duplicate = "SARC0002~3333333333333333";
    string Slot(string dir, string id, string player = "player") =>
        Put(Path.Combine(dir, "0009000000000001", player, id, "v1", "0"));
    string saves = Path.Combine(root, "当前组", "saves");
    File.SetLastWriteTimeUtc(Slot(saves, active), DateTime.UtcNow.AddDays(-1));
    string other = Slot(saves, newer);
    Slot(saves, duplicate);
    Slot(saves, duplicate, "other");
    string rollback = Slot(saves, active + ".rollback-" + Guid.NewGuid().ToString("N"));
    var settings = new LauncherSettings { Saves = { Dir = saves } };
    settings.Saves.ActiveSlots[repo] = active;
    int writes = 0, clears = 0, changes = 0;
    bool writable = false;
    var access = Access(() => settings, (owner, full) =>
    {
        Check(ReferenceEquals(owner, settings) && !full, "Only the current selection is persisted");
        writes++;
        return writable;
    });
    var action = new ContinueSave();
    string? selected = repo;
    Task Refresh(Func<int, string>? label = null, CancellationToken token = default, Func<string?>? route = null) =>
        action.RefreshAsync(access, () => selected, label ?? (id => $"group {id}"), () => clears++, () => changes++, token,
            route ?? (() => LauncherSaves.ResolveSavesDirFor(settings, repo)));
    await Refresh();
    Check(action.Options.Select(x => x.Slot.Id).SequenceEqual([newer, active]) && !action.Options.Any(x => x.IsActive),
        "A consumed selection loses priority to the latest write; ambiguous IDs stay hidden");
    Check(File.Exists(rollback) && writes == 0 && clears == 1 && changes == 1, "Scan never repairs or writes");
    var reentrant = new ContinueSave();
    int reads = 0;
    string? ReadRepo()
    {
        if (++reads == 2)
            _ = reentrant.RefreshAsync(access, () => null, _ => "", () => { }, () => { }, default, () => null);
        return repo;
    }
    await reentrant.RefreshAsync(access, ReadRepo, _ => "", () => { }, () => { }, default, () => null);
    Check(reads == 2 && reentrant.Options.Count == 0, "Reentrant deselection wins during scan completion");
    var candidate = action.Options[0];
    Check(action.Select(access, repo, candidate) == ContinueSave.Selection.Failed && writes == 1 &&
        LauncherSaves.ActiveSlotFor(settings, repo) == active && settings.Saves.PendingSlotActivations.Count == 0,
        "Denied persistence rolls back the selection");
    writable = true;
    File.AppendAllText(other, "changed");
    Check(action.Select(access, repo, candidate) == ContinueSave.Selection.Stale && writes == 1,
        "Changed save is rejected before persistence");
    await Refresh();
    Check(action.Select(access, repo, action.Options[1]) == ContinueSave.Selection.Ready && writes == 2 &&
        LauncherSaves.PendingSlotSourceFor(settings, repo) == saves && LauncherSaves.ActiveSlotFor(settings, repo) == active,
        "Reselecting a consumed slot queues it for the next launch");
    await Refresh();
    Check(action.Featured?.Slot.Id == active && action.HasPending && action.Options[0].IsActive,
        "A pending selection wins even when another file has a later timestamp");
    Check(action.Select(access, repo, action.Options[0]) == ContinueSave.Selection.Ready && writes == 2,
        "Already-pending selection does not write");
    var runtime = Path.Combine(root, "runtime", "7952987A", "saves");
    const string auto = "SARC0015~4444444444444444";
    Slot(runtime, auto);
    await Refresh(route: () => runtime);
    Check(action.Featured is null && action.HasPending && action.Options.Single().Slot.IsAutosave,
        "A pending source outside the runtime must not mark a local slot as selected");
    LauncherSaves.ClearPendingSlot(settings, repo, () => true);
    await Refresh(route: () => runtime);
    Check(action.Featured?.Slot.IsAutosave == true && !action.HasPending && writes == 2,
        "After consumption, follow the actual runtime's newest write without persisting it");
    await Refresh(route: () => null);
    Check(!action.RouteAvailable && action.Options.Count == 0, "Unknown route cannot fall back to a configured recovery source");
    settings.Saves.Profile = 1;
    string profile = LauncherSaves.ProfileSaves(LauncherSaves.ProfileHome(LauncherSaves.ProfilesDir, 1));
    Slot(profile, active);
    int published = changes;
    // Switch after capture but before the scan is dispatched. The result must be ignored.
    await Refresh(_ => { settings.Saves.Profile = 2; return "stale"; });
    Check(changes == published && action.Options.Count == 0, "Ignore a scan after switching profiles");
    await Refresh();
    Check(action.Options.Count == 0 && !Directory.Exists(LauncherSaves.ResolveSavesDirFor(settings, repo)),
        "Do not discover other groups or create a missing profile");
    settings.Saves.Profile = 1;
    await Refresh();
    Check(action.Options.Single().RootDir == profile, "Read only the selected profile");
    selected = null;
    await Refresh();
    Check(action.Options.Count == 0 && action.Select(access, repo, candidate) == ContinueSave.Selection.Stale,
        "A disabled card drops its selection");
    selected = repo;
    Task latest = Task.CompletedTask;
    await Refresh(_ => { latest = Refresh(_ => "latest"); return "stale"; });
    await latest;
    Check(action.Options.Single().Label == "latest", "A superseded scan cannot replace the newest label");
    var oldChoice = action.Options.Single();
    int writesBeforeSwitch = writes;
    var previousOwner = settings;
    settings = new LauncherSettings { Saves = { Dir = saves, Profile = 1 } };
    Check(action.Select(access, repo, oldChoice) == ContinueSave.Selection.Stale && writes == writesBeforeSwitch,
        "Replacing the settings session invalidates a visible slot even with identical paths");
    settings = previousOwner;
    settings.Installed[repo] = new InstalledPort { Repo = repo, Version = "1", PortDir = root, Exe = "a.exe" };
    var exitTarget = ContinueSave.CaptureExitTarget(access, repo, "1", root)!;
    Check(exitTarget() && ContinueSave.CaptureExitTarget(access, repo, "old", root) is null &&
        ContinueSave.CaptureExitTarget(access, repo, "1", Path.Combine(root, "other")) is null,
        "Only an observed matching installation can supply the completed save plan");
    string originalFolder = settings.Saves.Dir;
    settings.Saves.Dir = runtime;
    Check(!exitTarget(), "A changed save directory invalidates the completed plan before scanning");
    settings.Saves.Dir = originalFolder;
    settings.Saves.Profile++;
    Check(!exitTarget(), "A switched profile invalidates the completed plan");
    settings.Saves.Profile--;
    settings = new LauncherSettings { Saves = previousOwner.Saves, Installed = previousOwner.Installed };
    Check(!exitTarget(), "A replacement owner cannot inherit an old game's completed plan");
    settings = previousOwner;
    await Refresh();
    oldChoice = action.Options.Single();
    int visible = changes;
    await Refresh(_ => { settings.Installed[repo].BuildCommit = "replacement"; return "stale"; });
    Check(!exitTarget(), "A same-version replacement cannot publish the prior game's save directory");
    Check(changes == visible && action.Select(access, repo, oldChoice) == ContinueSave.Selection.Stale && writes == writesBeforeSwitch,
        "A same-directory build replacement rejects both late scans and stale choices");
    await Refresh();
    Check(action.Options.Count == 1 && changes == visible + 1, "The current build can scan normally after replacement");
    using var stop = new CancellationTokenSource();
    stop.Cancel();
    selected = null;
    int cleared = clears;
    await Refresh(token: stop.Token);
    Check(cleared == clears, "A closed window does not receive a late clear callback");
}

async Task CheckCleanupAsync()
{
    if (McpLauncherFilePolicy.ProtectedPaths().Blocks(McpLocalPath.Parse(LauncherPaths.DefaultPortsDir)))
        throw new InvalidOperationException("The fixture is under a protected path. Use an ordinary isolated GTAVI_TMP without private names such as 'session'.");
    const string old = "1.0";
    const string active = "2.0";
    string Cache(string version, string name) =>
        Put(Path.Combine(LauncherPrecompile.VersionScopedCacheDir(repo, version), "shaders", name));
    string shader = Cache(old, "compiled.bin");
    string source = Cache(old, "source.hlsl");
    string keep = Cache(active, "existing.bin");
    var settings = new LauncherSettings
    {
        Ui = { SelectedRepo = repo, SelectedVersion = active },
        Saves = { Dir = Path.Combine(root, "saved") },
        Precompile = { CacheMode = "perPort" },
    };
    settings.Installed[repo] = new() { Repo = repo, Version = active, PortDir = Path.Combine(root, "installed") };
    const string engineHook = "SavageCore/EngineHook";
    Check(LauncherPrecompile.VersionIsolatedCacheDir(settings, engineHook, old) == "" &&
        LauncherPrecompile.VersionIsolatedCacheDir(settings, repo, old) == LauncherPrecompile.VersionScopedCacheDir(repo, old),
        "EngineHook shares converted assets while other ports keep version-specific cleanup targets");
    var clock = new TestClock();
    var service = new OldShaderCleanup(clock);
    var gate = new LauncherPortOperation();
    var text = new LauncherText();
    var state = Access(() => settings);
    bool allowed = true;
    var request = new OldShaderRequest("session", repo, old, null, true, () => allowed, () => true, default);
    var busy = new List<bool>();
    async Task<JsonObject> Run(OldShaderRequest input, Func<bool>? confirm = null, CancellationToken lifetime = default)
    {
        var (ok, json, _) = await service.RunAsync(input, state, gate, text, lifetime, () => true, () => false,
            value =>
            {
                if (service.Active != value) throw new InvalidOperationException("Busy view must reflect module state");
                busy.Add(value);
            }, (id, version, snapshot, _) =>
            {
                if (id != repo || version != old || snapshot.Files != 1 || !gate.IsBusy || !busy.Last())
                    throw new InvalidOperationException("Confirmation must match the preview and hold the operation lease");
                return Task.FromResult(confirm?.Invoke() ?? throw new InvalidOperationException("Unexpected confirmation"));
            });
        var result = JsonNode.Parse(json)!.AsObject();
        if (result["ok"]!.GetValue<bool>() != ok || json.Contains(Path.GetFileName(root), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Invalid public result");
        return result;
    }
    async Task<OldShaderRequest> Preview()
    {
        var result = await Run(request);
        if (result["previewId"]?.GetValue<string>() is not { } id || !File.Exists(shader))
            throw new InvalidOperationException($"Expected a non-destructive preview, got {result}");
        return request with { PreviewId = id };
    }
    static string? Status(JsonObject result) => (result["error"] ?? result["status"])?.GetValue<string>();
    void Preserved(string reason) => Check(File.Exists(shader) && !gate.IsBusy &&
        busy.SequenceEqual([true, false]), reason);

    var readOnly = await Run(request with { Writable = false });
    Check(Status(readOnly) == "read_only" && readOnly["previewId"] is null && File.Exists(shader),
        $"A read-only preview has no deletion capability (status: {Status(readOnly)})");
    Check(Status(await Run(request with { Version = active })) == "current_or_registered",
        "The installed version cannot be selected for cleanup");
    settings.ShaderRoot = Path.Combine(root, "custom");
    Check(LauncherPrecompile.VersionIsolatedCacheDir(settings, engineHook, old) == "" &&
        LauncherPrecompile.PortCacheDir(settings, engineHook) == Path.Combine(settings.ShaderRoot, LauncherPaths.RepoSegment(engineHook)),
        "A custom root keeps EngineHook in its own shared cache");
    Check(Status(await Run(request)) == "shared_or_custom_cache_protected", "Reject custom caches");
    settings.ShaderRoot = "";
    settings.Precompile.CacheMode = "shared";
    Check(Status(await Run(request)) == "shared_or_custom_cache_protected", "Reject shared caches");
    settings.Precompile.CacheMode = "perPort";
    Put(LauncherInstalledBuilds.StoreFile, "[broken");
    Check(Status(await Run(request)) == "unverified_repository_or_registry", "Corrupt registration is not an empty inventory");
    Put(LauncherInstalledBuilds.StoreFile,
        """[{"repo":"test/port","version":"0.5","buildId":"x","fileName":"test.exe","directory":"relative"}]""");
    Check(Status(await Run(request)) == "unverified_repository_or_registry", "Unresolved installation paths cannot authorize cleanup");
    File.Delete(LauncherInstalledBuilds.StoreFile);
    var granted = await Preview();
    settings.Ui.SelectedVersion = "3.0";
    Check(Status(await Run(granted)) == "target_changed" && busy.Count == 0 && File.Exists(shader),
        "A version change prior to execution suppresses the stale confirmation dialog");
    settings.Ui.SelectedVersion = active;
    granted = await Preview();
    clock.Advance(TimeSpan.FromMinutes(5));
    Check(Status(await Run(granted)) == "preview_required" && busy.Count == 0 && File.Exists(shader),
        "Approval expires after five minutes without opening a dialog");
    granted = await Preview();
    Check(Status(await Run(granted, () => { clock.Advance(TimeSpan.FromMinutes(5)); return true; })) == "target_changed",
        "An approval expiring during confirmation cannot be executed");
    Preserved("An expired dialog cannot delete files or retain its lease");
    busy.Clear();
    granted = await Preview();
    Check(Status(await Run(granted with { Session = "another" })) == "preview_required" &&
          Status(await Run(granted)) == "preview_required", "Another session cannot borrow or replay approval");
    granted = await Preview();
    using (gate.TryEnter())
        Check(Status(await Run(granted)) == "busy" && busy.Count == 0 && File.Exists(shader),
            "Concurrent installation excludes cleanup before confirmation");
    granted = await Preview();
    Check(Status(await Run(granted, () => false)) == "cancelled" &&
          Status(await Run(granted)) == "preview_required", "Cancellation consumes approval");
    Preserved("Cancellation releases gate and busy state");
    busy.Clear();
    granted = await Preview();
    Check(Status(await Run(granted, () => { allowed = false; return true; })) == "cancelled",
        "Permission revoked in the dialog prevents cleanup");
    Preserved("Revocation releases gate and busy state");
    allowed = true;
    busy.Clear();
    granted = await Preview();
    int permissions = 0;
    var revoked = await Run(granted with { WritePermission = () => ++permissions < 2 }, () => true);
    Check(Status(revoked) == "target_changed" && permissions == 2, "Worker rechecks permission after inspecting files");
    Preserved("Revocation during inspection leaves files intact");
    busy.Clear();
    granted = await Preview();
    try
    {
        await service.RunAsync(granted, state, gate, text, default, () => true, () => false,
            value => { if (value) throw new FormatException("view failed"); },
            (_, _, _, _) => throw new InvalidOperationException("Unexpected confirmation"));
        throw new InvalidOperationException("Expected busy notification failure");
    }
    catch (FormatException ex) when (ex.Message == "view failed")
    {
        Check(!service.Active && !gate.IsBusy && File.Exists(shader), "View failure releases maintenance and port lease");
    }
    granted = await Preview();
    Check(Status(await Run(granted, () => { settings.Ui.SelectedVersion = "3.0"; return true; })) == "target_changed",
        "Version changed after preview");
    Preserved("Do not delete after switching versions");
    settings.Ui.SelectedVersion = active;
    busy.Clear();
    granted = await Preview();
    Check(Status(await Run(granted, () =>
    {
        Put(LauncherInstalledBuilds.StoreFile, System.Text.Json.JsonSerializer.Serialize(new[]
        {
            new InstalledBuild { Repo = repo, Version = old, BuildId = "x", FileName = "port.exe",
                Directory = Path.Combine(root, "other-install") },
        }));
        return true;
    })) == "target_changed", "A version registered after preview is protected");
    Preserved("A newly registered build retains its shaders");
    File.Delete(LauncherInstalledBuilds.StoreFile);
    busy.Clear();
    granted = await Preview();
    Check(Status(await Run(granted, () => { File.AppendAllText(shader, "changed"); return true; })) == "target_changed",
        "A modified shader invalidates the preview");
    Preserved("Changed files survive failed validation");
    busy.Clear();
    granted = await Preview();
    Check(Status(await Run(granted, () => { McpToolHelpers.Running = true; return true; })) == "busy",
        "Recheck for a game started during confirmation");
    Preserved("Do not delete from running games");
    McpToolHelpers.Running = false;
    busy.Clear();
    granted = await Preview();
    try
    {
        await Run(granted, () => throw new InvalidOperationException("dialog fault"));
        throw new InvalidOperationException("Confirmation failure must propagate");
    }
    catch (InvalidOperationException e) when (e.Message == "dialog fault")
    {
        Preserved("A broken confirmation leaves the next operation available");
    }
    busy.Clear();
    granted = await Preview();
    using (var close = new CancellationTokenSource())
    {
        bool cancelled;
        try
        {
            var result = await Run(granted, () => { close.Cancel(); return true; }, close.Token);
            cancelled = Status(result) == "cancelled";
        }
        catch (OperationCanceledException) when (close.IsCancellationRequested) { cancelled = true; }
        Check(cancelled, "Closing cancels the request");
    }
    Preserved("Closing during confirmation releases the gate without deleting anything");
    busy.Clear();
    granted = await Preview();
    Check(Status(await Run(granted, () => true)) == "completed" && !File.Exists(shader) && File.Exists(keep) &&
          File.Exists(source) && !gate.IsBusy && busy.SequenceEqual([true, false]),
        "After cancellation a fresh approval deletes only the reviewed compiled file");
    Check(Status(await Run(granted)) == "preview_required", "Completed approval is consumed exactly once");
}

async Task CheckCustomAsync()
{
    static async Task<CustomLaunch> CaptureAsync(LauncherSettings settings) =>
        await CustomLaunch.CaptureAsync(() => settings, () => true, default)
            ?? throw new InvalidOperationException("Unchanged custom launch was discarded");

    string game = Path.Combine(root, "游戏 目录");
    string gameExe = Put(Path.Combine(game, LauncherScan.GameExeName));
    string bin = Path.Combine(root, "自定义 仓库", "bin");
    var wing = new LauncherSettings { GameDir = game };
    wing.Ui.SelectedRepo = LauncherLocalRepository.Id;
    wing.Ui.CustomRepositoryExecutable = Put(Path.Combine(bin, "WINGVIN.exe"));
    wing.Ui.CustomRepositoryEnvironment["custom"] = "中文";
    wing.SetPortProfileValue(LauncherLocalRepository.Id, "display.upscaler", "unrelated");
    var wingLaunch = await CaptureAsync(wing);
    var wingPlan = wingLaunch.Prepare(game, gameExe);
    Check(wingLaunch.AutoWingVIn && !wingPlan.MissingGame && wingPlan.Plan.Workdir == bin &&
        wingPlan.Plan.Args.SequenceEqual(["run", "--game", game]) && wingPlan.Plan.Env["custom"] == "中文" &&
        wingLaunch.Prepare(game, Path.Combine(game, "missing.exe")).MissingGame,
        "WingVIn defaults use a single game folder argument, require a game and ignore unrelated local settings");
    Check(CustomLaunch.ProfileRepo(wing.Ui) == "wingvindev/WingVIn", "WingVIn local editor shares catalog settings");
    wing.SetPortProfileValue(CustomLaunch.ProfileRepo(wing.Ui), "display.upscaler", "fsr4");
    Check(!wingLaunch.Matches(wing) && wingLaunch.Prepare(game, gameExe).Plan.Args.Count == 3,
        "Changing a WingVIn option invalidates the launch snapshot without mutating it");
    wing.Params.ExtraArgs = ["--dry-run"];
    wingPlan = (await CaptureAsync(wing)).Prepare(game, gameExe);
    Check(wingPlan.Plan.Args.SequenceEqual(["run", "--game", game, "--set", "display.upscaler=fsr4"]) &&
        wingPlan.Plan.Args.SequenceEqual(CustomLaunch.Preview(wing, gameExe).Args),
        "Dedicated WingVIn overrides work without the generic pass-through switch and match the preview");
    wing.Ui.CustomRepositoryPassLaunchParams = true;
    Check((await CaptureAsync(wing)).Prepare(game, gameExe).Plan.Args.Contains("--dry-run"),
        "WingVIn extras do not depend on the hidden classic picture toggle");
    wing.Params.OverrideGameSettings = true;
    wingPlan = (await CaptureAsync(wing)).Prepare(game, gameExe);
    Check(wingPlan.MenuSettings is null && wingPlan.Plan.Args.SequenceEqual(
        ["run", "--game", game, "--dry-run", "--set", "display.upscaler=fsr4"]),
        "WingVIn pass-through includes explicit extras but no LARP picture defaults or menu synchronization");
    var wingExtras = LauncherLocalRepository.BuildEffectiveLaunch(wing.Ui.CustomRepositoryExecutable,
        ["run", "--set=display.fullscreen=false", "--", "--title-option"], game, gameExe,
        passThrough: new() { ExtraSets = [new("display.fullscreen", "true"), new("run.precompile", "all")],
            ExtraArgs = ["--dry-run"] });
    Check(wingExtras.Arguments.SequenceEqual(["run", "--set=display.fullscreen=false", "--set", "run.precompile=all",
            "--dry-run", "--", "--title-option"]),
        "Manual WingVIn keys win and extra switches stay before the title argument separator");
    wing.Ui.CustomRepositoryArguments = ["gui"];
    Check(CustomLaunch.ProfileRepo(wing.Ui) == LauncherLocalRepository.Id &&
        (await CaptureAsync(wing)).Prepare("", "").Plan.Args.SequenceEqual(["gui"]),
        "An explicit WingVIn GUI command remains untouched");
    wing.Ui.CustomRepositoryArguments = ["run", "--game={gameDir}"];
    wing.Ui.CustomRepositoryPassLaunchParams = false;
    wingLaunch = await CaptureAsync(wing);
    Check(!wingLaunch.AutoWingVIn && wingLaunch.Prepare(game, gameExe).Plan.Args.SequenceEqual(
        ["run", "--game=" + game, "--set", "display.upscaler=fsr4"]),
        "A manual WingVIn run command preserves the player's game argument");
    wing.Ui.CustomRepositoryExecutable = Put(Path.Combine(bin, "other-WingVIn.exe"));
    wing.Ui.CustomRepositoryArguments = [];
    Check(CustomLaunch.ProfileRepo(wing.Ui) == LauncherLocalRepository.Id &&
        (await CaptureAsync(wing)).Prepare(game, gameExe).Plan.Args.Count == 0,
        "Switching to an unrelated executable does not leak WingVIn settings");
    string exe = Put(Path.Combine(bin, "larp.exe"));
    var settings = new LauncherSettings { GameDir = game };
    var ui = settings.Ui;
    ui.CustomRepositoryExecutable = exe;
    ui.CustomRepositoryArguments = ["run", "{gameExe}", "--label", "中文 路径", "{installDir}", "{gameDir}", "bad\r\narg"];
    ui.CustomRepositoryEnvironment["用户变量"] = "有 空格";
    await CheckCustomProbeAsync(exe);
    var manual = (await CaptureAsync(settings)).Prepare(game, gameExe);
    Check(manual.Plan.Workdir == bin && manual.Plan.Exe == exe && !manual.MissingGame && manual.MenuSettings is null &&
          manual.Plan.Args.SequenceEqual(["run", gameExe, "--label", "中文 路径", bin, game]) &&
          manual.Plan.Env["用户变量"] == "有 空格", "Expand placeholders into separate Unicode arguments and environment values");
    manual.Plan.Env.Clear();
    Check(ui.CustomRepositoryEnvironment.Count == 1 && ui.CustomRepositoryArguments[1] == "{gameExe}",
        "Preparing a local plan does not mutate the original settings");
    ui.CustomRepositoryArguments = ["--fps=60"];
    ui.CustomRepositoryPassLaunchParams = true;
    Check((await CaptureAsync(settings)).Prepare(game, gameExe).MenuSettings is null,
        "Do not apply pass-through without the game settings override");
    settings.Params.OverrideGameSettings = true;
    settings.Params.ExtraArgs = ["--game", "{gamePath}"];
    var captured = await CaptureAsync(settings);
    foreach (var change in new Action<LauncherSettings>[]
    {
        s => s.Ui.SelectedRepo = "another",
        s => s.Ui.SelectedVersion = "changed",
        s => s.Ui.CustomRepositoryExecutable += ".new",
        s => s.Ui.CustomRepositoryArguments[0] = "--changed",
        s => s.Ui.CustomRepositoryEnvironment.Clear(),
        s => s.Ui.LogMode = !s.Ui.LogMode,
        s => s.Ui.CustomRepositoryPassLaunchParams = false,
        s => s.Params.Fps++,
        s => s.Params.ExtraArgs.Clear(),
        s => s.Params.ExtraSets.Add(new() { Name = "flag" }),
        s => s.GameDir += "other",
        s => s.GameExe = "other.exe",
    })
    {
        var draft = new LauncherSettings { GameDir = game, Params = settings.Params.Clone() };
        draft.Ui.CustomRepositoryExecutable = exe;
        draft.Ui.CustomRepositoryArguments = ["--fps=60"];
        draft.Ui.CustomRepositoryEnvironment["用户变量"] = "有 空格";
        draft.Ui.CustomRepositoryPassLaunchParams = true;
        var customTarget = await CaptureAsync(draft);
        bool entered = false;
        bool start = await CustomLaunch.HandoffAsync(false, () => customTarget.Matches(draft), () => { },
            () => Task.CompletedTask, () => Task.CompletedTask, async () =>
            {
                entered = true;
                await Task.Yield();
                change(draft);
                return true;
            }, default);
        Check(entered && !start, "discard custom launch changed during plugin handoff");
    }
    settings.Precompile.Jobs++;
    Check(captured.Matches(settings), "unrelated precompile edit preserves custom launch");
    settings.GameDir = bin;
    settings.GameExe = LauncherScan.GameExeName;
    Check(!captured.Matches(settings) && captured.Matches(settings, bin), "only resolved nested path is accepted");
    settings.GameDir = game;
    settings.GameExe = "";
    settings.Params.ExtraArgs.Clear();
    ui.CustomRepositoryArguments[0] = "--fps=30";
    ui.CustomRepositoryEnvironment.Clear();
    var overridden = captured.Prepare(game, gameExe);
    Check(overridden.MenuSettings is not null && overridden.Plan.Args.Count(a => a.StartsWith("--fps", StringComparison.Ordinal)) == 1 &&
          overridden.Plan.Args.TakeLast(2).SequenceEqual(["--game", gameExe]), "Keep explicit options during pass-through");
    Check(overridden.Plan.Args.Contains("--fps=60") && overridden.Plan.Env["用户变量"] == "有 空格" &&
        overridden.MenuSettings?.ExtraArgs.Count == 2, "Late settings changes cannot mix two launch requests");

    ui.CustomRepositoryPassLaunchParams = false;
    Put(Path.Combine(bin, "shader_tune_table.json"));
    var explicitArgs = await CaptureAsync(settings);
    Check(!explicitArgs.AutoLmb && explicitArgs.Prepare(game, gameExe).Plan.Args.SequenceEqual(["--fps=30"]),
        "Manual arguments bypass standalone auto-detection");
    ui.CustomRepositoryArguments = [];
    var standalone = await CaptureAsync(settings);
    Check(standalone.AutoLmb && !standalone.IsLarp &&
          standalone.Prepare(game, gameExe).Plan.Args.SequenceEqual(["run", gameExe, "--execute"]),
        "A standalone package receives the selected game path as one argument");
    Check(standalone.Prepare(game, "").MissingGame && standalone.Prepare(game, gameExe + ".missing").MissingGame,
        "Standalone launch requires an existing game");
    Directory.CreateDirectory(Path.Combine(bin, "shader-replace"));
    var full = await CaptureAsync(settings);
    var package = full.Prepare(game, gameExe);
    Check(full.IsLarp && !full.AutoLmb && package.Plan.Args.SequenceEqual(["run", gameExe, "--execute"]) &&
          package.Plan.Env["LARP_GAME_DIR"] == game && !package.MissingGame, "Detect a full Larp package");
    Check(full.Prepare(game, "").MissingGame, "Full Larp launch requires a game");
    Check(CustomLaunch.IsConsoleHost("PwSh.exe") && CustomLaunch.IsConsoleHost("PowerShell.EXE") &&
          CustomLaunch.IsConsoleHost("cmd.exe") && !CustomLaunch.IsConsoleHost(exe), "Only console hosts use the OEM encoding");
    var encoding = CustomLaunch.ConsoleOutputEncoding();
    Check(encoding is null || encoding.CodePage > 0 && encoding.CodePage != 65001,
        "Use the OEM code page or the default UTF-8 decoder");

    // Synthetic package contents are never executed.
    string script = Path.Combine(bin, "launch.ps1");
    string target = Path.Combine(root, "自定义 仓库", "game-dir.txt");
    var plan = new LaunchPlan { Exe = "pwsh.exe", Args = ["-File", script] };
    CustomLaunch.EnsureScriptPackageGameDir(new LaunchPlan { Exe = "pwsh.exe", Args = ["-File", "bin/launch.ps1"] }, game);
    Check(!File.Exists(target), "Relative script paths never authorize directory repair");
    CustomLaunch.EnsureScriptPackageGameDir(plan, game);
    Check(!File.Exists(target), "A missing script never authorizes directory repair");
    Put(script);
    CustomLaunch.EnsureScriptPackageGameDir(new LaunchPlan { Exe = exe, Args = [script] }, game);
    Check(!File.Exists(target), "A script-like argument of an unrelated executable cannot trigger repair");
    CustomLaunch.EnsureScriptPackageGameDir(plan, Path.Combine(root, "missing"));
    Check(!File.Exists(target), "Do not write an invalid game directory");
    CustomLaunch.EnsureScriptPackageGameDir(plan, game);
    Check(File.ReadAllText(target) == game + Environment.NewLine, "Write the selected directory for a recognized package");
    string another = Path.Combine(root, "其他游戏");
    Put(Path.Combine(another, LauncherScan.GameExeName));
    CustomLaunch.EnsureScriptPackageGameDir(plan, another);
    Check(File.ReadAllText(target) == game + Environment.NewLine, "Keep a valid user configuration");
    File.WriteAllText(target, Path.Combine(root, "uninstalled"));
    CustomLaunch.EnsureScriptPackageGameDir(plan, another);
    Check(File.ReadAllText(target) == another + Environment.NewLine, "Repair an obsolete configuration");
    using (File.Open(target, FileMode.Open, FileAccess.Read, FileShare.None))
        CustomLaunch.EnsureScriptPackageGameDir(plan, game);
    Check(File.ReadAllText(target) == another + Environment.NewLine, "A locked configuration remains untouched");

    // Start only this test host, never the game or a user-provided executable.
    foreach (int code in new[] { 0, 17 })
    {
        var start = new ProcessStartInfo(Environment.ProcessPath!)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true,
        };
        if (Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(typeof(Program).Assembly.Location);
        start.ArgumentList.Add("--exit");
        start.ArgumentList.Add(code.ToString());
        using var child = Process.Start(start) ?? throw new InvalidOperationException("Cannot start test child");
        try
        {
            if (await child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(30)) != "ready")
                throw new InvalidOperationException("Test child failed to initialize");
            var exit = CustomLaunch.ExitCodeSoonAsync(child, TimeSpan.FromSeconds(10));
            child.StandardInput.Close();
            Check(await exit == code, $"Preserve process exit code {code} during the grace period");
            Check(await CustomLaunch.ExitCodeSoonAsync(child, TimeSpan.FromSeconds(2)) == code,
                $"Preserve already-exited process code {code}");
        }
        finally
        {
            child.StandardInput.Close();
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
        }
    }
    using var current = Process.GetCurrentProcess();
    Check(await CustomLaunch.ExitCodeSoonAsync(current, TimeSpan.FromMilliseconds(20)) is null && !current.HasExited,
        "The grace period never terminates a running process");
    using var cancel = new CancellationTokenSource();
    cancel.Cancel();
    try
    {
        await CustomLaunch.ExitCodeSoonAsync(current, TimeSpan.FromSeconds(2), cancel.Token);
        throw new InvalidOperationException("User cancellation must not be mistaken for a successful startup");
    }
    catch (OperationCanceledException) when (cancel.IsCancellationRequested)
    {
        Check(!current.HasExited, "Cancelling the grace period leaves process ownership with the session");
    }
}

async Task CheckCustomProbeAsync(string exe)
{
    LauncherSettings Local() => new()
    {
        Ui = { SelectedRepo = LauncherLocalRepository.Id, CustomRepositoryExecutable = exe,
            CustomRepositoryArguments = ["--original"] }
    };
    foreach (string change in new[] { "repo", "missing-repo", "version", "arguments", "owner", "picker", "cancel", "missing", "ready" })
    {
        var settings = Local();
        bool selected = true;
        using var cancellation = new CancellationTokenSource();
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = CustomLaunch.CaptureAsync(() => settings, () => selected, cancellation.Token, path =>
        {
            entered.SetResult();
            if (!release.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException("Custom probe was not released");
            return path == exe && change is not ("missing" or "missing-repo");
        });
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        switch (change)
        {
            case "repo" or "missing-repo": settings.Ui.SelectedRepo = repo; break;
            case "version": settings.Ui.SelectedVersion = "new"; break;
            case "arguments": settings.Ui.CustomRepositoryArguments[0] = "--changed"; break;
            case "owner": settings = Local(); break;
            case "picker": selected = false; break;
            case "cancel": cancellation.Cancel(); break;
        }
        release.Set();
        CustomLaunch? result;
        try { result = await pending; }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { result = null; }
        Check(change switch
        {
            "ready" => result is { Exists: true } && result.Executable == exe,
            "missing" => result is { Exists: false },
            _ => result is null
        }, $"Custom executable probe must discard stale launch and configuration requests ({change})");
    }
}

internal sealed class TestClock : TimeProvider
{
    private DateTimeOffset _now = DateTimeOffset.UnixEpoch;
    public override DateTimeOffset GetUtcNow() => _now;
    internal void Advance(TimeSpan interval) => _now += interval;
}
