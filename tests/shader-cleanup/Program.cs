using LauncherVI.Engine;

var root = Environment.GetEnvironmentVariable("GTAVI_TMP") ?? throw new InvalidOperationException("Run via workspace.ps1");
root = Directory.CreateDirectory(Path.Combine(root, $"shader-cleanup-{Guid.NewGuid():N}")).FullName;
Environment.SetEnvironmentVariable("LAUNCHER_VI_DATA", Path.Combine(root, "data"));
if (!LauncherPaths.IsInside(root, LauncherPaths.DataDir)) throw new InvalidOperationException("Unsafe fixture root");
var settings = LauncherSettingsStore.Current;
const string repo = "owner/port";
const string alias = "owner_port";
const string other = "someone/other";
settings.Ui.SelectedRepo = repo;
settings.Ui.SelectedVersion = "v2";
settings.ShaderRoot = Path.Combine(root, "cache");
settings.Installed[repo] = new() { Repo = repo, Version = "v2", PortDir = Path.Combine(root, "port") };
settings.Installed[other] = new() { Repo = other, Version = "v2", PortDir = Path.Combine(root, "other") };
settings.MarkShaderCompiled(repo, "v2");
settings.MarkShaderCompiled(other, "v2");
settings.Precompile.PipelineWarm[repo] = "v1|1|2025-01-01T00:00:00Z";
settings.Precompile.Unsupported[repo] = "v1";
int checks = 0;
void Check(bool ok, string name)
{
    if (!ok) throw new Exception(name);
    checks++;
}

{
    var policy = new LauncherSettings();
    policy.Precompile.AutoPruneCache = true;
    policy.Ui.SelectedRepo = repo;
    using var stop = new CancellationTokenSource();
    using var entered = new ManualResetEventSlim();
    using var release = new ManualResetEventSlim();
    int reads = 0;
    var maintenance = new ShaderMaintenance(_ =>
    {
        entered.Set();
        if (!release.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException();
        return [];
    }, _ => ++reads == 1 ? throw new IOException("save path") : root);
    Task<bool> Run() => maintenance.RunAsync("probe", policy, () => false, () => false, stop.Token);
    try { Run().GetAwaiter().GetResult(); }
    catch (IOException) { }
    Check(!maintenance.Active, "release gate on path failure");
    var running = Run();
    Check(entered.Wait(TimeSpan.FromSeconds(5)) && maintenance.Active && !Run().GetAwaiter().GetResult(), "reject overlap");
    stop.Cancel();
    release.Set();
    Check(!running.GetAwaiter().GetResult() && !maintenance.Active, "cancel before shader prune");
}

string Write(string dir, string name)
{
    Directory.CreateDirectory(dir);
    string file = Path.Combine(dir, name);
    File.WriteAllText(file, "fixture");
    return file;
}

var cancelledRoot = Path.Combine(root, "pre-cancel");
var cancelledFile = Write(Path.Combine(cancelledRoot, "shaders"), "recent.dxil");
var stopped = LauncherShaderCleanup.PruneOldest([cancelledRoot], 1, shouldStop: () => true);
Check(stopped.Files == 0 && File.Exists(cancelledFile), "pre-cancelled prune must keep the first file");

void Register(string version) => LauncherInstalledBuilds.Record(new()
{
    Repo = repo, Version = version, BuildId = "default", Directory = Path.Combine(root, "builds", version),
    FileName = "port.exe"
});

void SaveFixture()
{
    if (!LauncherSettingsStore.Save(settings)) throw new IOException("Could not save shader test settings");
}

Register("v3");
var shared = await ShaderCleanupPlan.CreateAsync(settings);
Check(shared.Affected.SequenceEqual([new(repo, "v2"), new(repo, "v1"), new(repo, "v3")]),
    "shared cache users include warm records and registered versions, exclude unrelated installs");
string compiled = Write(Path.Combine(shared.Directory, "shaders"), "a.dxil");
{
    var manual = new ShaderMaintenance(_ => [], _ => "");
    var ports = new LauncherPortOperation();
    using var stop = new CancellationTokenSource();
    Task<ShaderMaintenance.Outcome> Run(Func<ShaderCleanupPlan, Task<bool>> confirm) =>
        manual.ClearAsync(ports, () => settings, LauncherSettingsStore.TryCommit, repo, () => true,
            () => false, _ => { }, confirm, stop.Token);
    Check((await Run(async _ =>
    {
        Check(manual.Clearing && ports.IsBusy, "manual cleanup owns lease during confirmation");
        Check((await Run(_ => throw new Exception())).MessageKey == "shaderCleanupBusy", "reject reentrant cleanup");
        return false;
    })).Status == "cancelled", "decline leaves cache untouched");
    try { await Run(_ => throw new IOException()); }
    catch (IOException) { }
    Check(!ports.IsBusy && !manual.Clearing && File.Exists(compiled), "failed confirmation releases lease");
    Check((await Run(_ => { settings.Ui.SelectedRepo = other; return Task.FromResult(true); })).Status == "target_changed",
        "selection change during approval");
    settings.Ui.SelectedRepo = repo;
    Check((await Run(_ => { stop.Cancel(); return Task.FromResult(true); })).Status == "cancelled" &&
        File.Exists(compiled) && !ports.IsBusy && !manual.Clearing, "shutdown prevents deletion");
}
string userFile = Write(Path.Combine(shared.Directory, "shaders"), "notes.txt");
string untouched = Write(Path.Combine(LauncherPrecompile.PortCacheDir(settings, other), "shaders"), "b.dxil");

async Task Reject(Action change, Action restore, string name)
{
    change();
    Check(await shared.ClearIfCurrentAsync(settings, () => LauncherSettingsStore.Current, () => true) is null && File.Exists(compiled) && File.Exists(untouched), name);
    restore();
}

await Reject(() => settings.Ui.SelectedRepo = other, () => settings.Ui.SelectedRepo = repo, "selection drift");
await Reject(() => settings.Ui.SelectedRepo = LauncherLocalRepository.Id, () => settings.Ui.SelectedRepo = repo, "local entry drift");
await Reject(() => settings.Ui.SelectedVersion = "v3", () => settings.Ui.SelectedVersion = "v2", "picker version drift");
await Reject(() => settings.Installed[repo].Version = "v4", () => settings.Installed[repo].Version = "v2", "same path version drift");
string cache = settings.ShaderRoot;
await Reject(() => settings.ShaderRoot = Path.Combine(root, "new"), () => settings.ShaderRoot = cache, "root drift");
await Reject(() => settings.Precompile.CacheMode = "perPort", () => settings.Precompile.CacheMode = "shared", "mode drift");
await Reject(() => settings.MarkShaderCompiled(alias, "v1"), () => settings.Precompile.Compiled.Remove(alias), "mark-only alias");
string oldMark = settings.Precompile.Compiled[repo];
await Reject(() => settings.Precompile.Compiled[repo] = "v2|new", () => settings.Precompile.Compiled[repo] = oldMark,
    "same version recompiled while confirming");
await Reject(() => Register("v4"), () => LauncherInstalledBuilds.ForgetVersion(repo, "v4"), "new registered user");
try
{
    await shared.ClearIfCurrentAsync(settings, () => LauncherSettingsStore.Current, () => false);
    throw new Exception("revoked authorization accepted");
}
catch (OperationCanceledException) { Check(File.Exists(compiled), "revoked before deletion"); }

string registry = File.ReadAllText(LauncherInstalledBuilds.StoreFile);
File.WriteAllText(LauncherInstalledBuilds.StoreFile, "[{}]");
try
{
    await shared.ClearIfCurrentAsync(settings, () => LauncherSettingsStore.Current, () => true);
    throw new Exception("partial inventory accepted");
}
catch (IOException) { Check(File.Exists(compiled), "incomplete registry"); }
finally { File.WriteAllText(LauncherInstalledBuilds.StoreFile, registry); }

settings.Saves.Dir = Path.Combine(shared.Directory, "saves");
try { await shared.ClearIfCurrentAsync(settings, () => LauncherSettingsStore.Current, () => true); throw new Exception("new protected folder ignored"); }
catch (InvalidOperationException) { Check(File.Exists(compiled), "protected folder before deletion"); }
settings.Saves.Dir = "";
settings.MarkShaderCompiled(alias, "v2");
SaveFixture();
shared = await ShaderCleanupPlan.CreateAsync(settings);
Check(shared.Affected.Contains(new(alias, "v2")), "normalized path collision");
Check(await shared.ClearIfCurrentAsync(settings, () => LauncherSettingsStore.Current, () => true) is { Files: 1, Failed: 0 } && !File.Exists(compiled) &&
    File.Exists(untouched) && File.Exists(userFile), "delete only compiled files under confirmed root");
Check(shared.InvalidateMarks(LauncherSettingsStore.TryCommit) && settings.Precompile.Compiled.Keys.SequenceEqual([other]) &&
    settings.Precompile.PipelineWarm.Count == 0 && settings.Precompile.Unsupported.ContainsKey(repo), "selective invalidation");
Check(LauncherSettingsStore.Load(false).Precompile.Compiled.Keys.SequenceEqual([other]), "persisted invalidation");
Check(await shared.ClearIfCurrentAsync(settings, () => LauncherSettingsStore.Current, () => true) is null, "stale mark set");

settings.Precompile.CacheMode = "perPort";
settings.MarkShaderCompiled(repo, "v2");
settings.Precompile.PipelineWarm[repo] = "v1|1|2025-01-01T00:00:00Z";
SaveFixture();
var isolated = await ShaderCleanupPlan.CreateAsync(settings);
Check(isolated.Affected.SequenceEqual([new(repo, "v2")]), "isolated excludes other versions");
Check(await isolated.ClearIfCurrentAsync(settings, () => LauncherSettingsStore.Current, () => true) is { Files: 0, Failed: 0 }, "missing folder");
Check(isolated.InvalidateMarks(LauncherSettingsStore.TryCommit) && settings.Precompile.PipelineWarm.ContainsKey(repo), "preserve other version's mark");
settings.MarkShaderCompiled(repo, "v2");
SaveFixture();
var newer = await ShaderCleanupPlan.CreateAsync(settings);
Check(await newer.ClearIfCurrentAsync(settings, () => LauncherSettingsStore.Current, () => true) is { Files: 0 }, "empty repeat");
settings.Precompile.Compiled[repo] = "v2|after-cleanup";
Check(newer.InvalidateMarks(LauncherSettingsStore.TryCommit) && settings.Precompile.Compiled[repo] == "v2|after-cleanup", "preserve post-cleanup mark");

settings.ShaderRoot = "";
settings.MarkShaderCompiled(repo, "v2");
SaveFixture();
var standard = await ShaderCleanupPlan.CreateAsync(settings);
Check(standard.Directory == LauncherPrecompile.VersionScopedCacheDir(repo, "v2"), "default version root");
string locked = Write(Path.Combine(standard.Directory, "shaders"), "locked.dxil");
Write(Path.Combine(standard.Directory, "shaders"), "ok.dxil");
using (File.Open(locked, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
    Check(await standard.ClearIfCurrentAsync(settings, () => LauncherSettingsStore.Current, () => true) is { Files: 1, Failed: > 0 }, "partial cleanup");
string previous = File.ReadAllText(LauncherPaths.SettingsFile);
File.AppendAllText(LauncherPaths.SettingsFile, " ");
Check(!standard.InvalidateMarks(LauncherSettingsStore.TryCommit) && settings.Precompile.Compiled.ContainsKey(repo), "save conflict preserves retry");
File.WriteAllText(LauncherPaths.SettingsFile, previous);
Check(standard.InvalidateMarks(LauncherSettingsStore.TryCommit) && !settings.Precompile.Compiled.ContainsKey(repo), "retry mark commit");
{
    settings.MarkShaderCompiled(repo, "v2");
    SaveFixture();
    var ports = new LauncherPortOperation();
    var manual = new ShaderMaintenance(_ => [], _ => "");
    Task<ShaderMaintenance.Outcome> Run(bool conflict) => manual.ClearAsync(ports, () => settings,
        LauncherSettingsStore.TryCommit, repo, () => true, () => false, _ => { }, plan =>
        {
            Check(plan.Directory == standard.Directory, "confirmed current cache root");
            if (conflict) File.AppendAllText(LauncherPaths.SettingsFile, " ");
            return Task.FromResult(true);
        }, default);
    string original = File.ReadAllText(LauncherPaths.SettingsFile);
    var failed = await Run(true);
    Check(failed is { Status: "operation_failed", Saved: false, Cleanup.Files: 1 } &&
        !File.Exists(locked) && settings.Precompile.Compiled.ContainsKey(repo), "cleanup reports persistence conflict");
    File.WriteAllText(LauncherPaths.SettingsFile, original);
    Check((await Run(false)) is { Status: "unchanged", Saved: true } &&
        !settings.Precompile.Compiled.ContainsKey(repo) && !ports.IsBusy, "retry persists without extra deletion");
    Write(Path.Combine(standard.Directory, "shaders"), "locked.dxil");
}
var beforeReload = await ShaderCleanupPlan.CreateAsync(settings);
LauncherSettingsStore.Reload();
Check(await beforeReload.ClearIfCurrentAsync(settings, () => LauncherSettingsStore.Current, () => true) is null && File.Exists(locked), "replaced settings");

settings = LauncherSettingsStore.Current;
settings.Ui.SelectedRepo = "test/larp";
settings.Installed["test/larp"] = new() { Version = "v1", PortDir = Path.Combine(root, "larp") };
var larp = await ShaderCleanupPlan.CreateAsync(settings);
string blob = Write(Path.Combine(larp.Directory, "blobs"), "cache.blob");
string index = Write(Path.Combine(larp.Directory, "pipelines"), "known-pipelines.bin");
Check(await larp.ClearIfCurrentAsync(settings, () => LauncherSettingsStore.Current, () => true) is { Files: 1, Failed: 0 } &&
    !File.Exists(blob) && File.Exists(index), "LARP blob cleanup retains pipeline index");
Console.WriteLine($"Shader cleanup checks passed: {checks}");
