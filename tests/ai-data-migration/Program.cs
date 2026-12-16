using System.Text.Json.Nodes;
using System.Runtime.InteropServices;
using LauncherVI.Ai;
using LauncherVI.Mcp;

if (args.Length != 0 && args is not ["--second-volume", _])
{
    MigrationRestart.Phase(args);
    return;
}

string root = Path.Combine(Environment.GetEnvironmentVariable("GTAVI_TMP") ?? throw new InvalidOperationException("Run with workspace.ps1."), "data-checks");
string Folder(string name) => Directory.CreateDirectory(Path.Combine(root, name)).FullName;
string source = Folder("source"), target = Folder("target"), occupied = Folder("occupied");
string save = Path.Combine(Folder("source/saves/one"), "sample.bin");
string settings = Path.Combine(source, "settings.json");
File.WriteAllText(settings, "{}");
File.WriteAllText(save, "synthetic");
File.WriteAllText(Path.Combine(source, "data-root.txt"), "not part of the user's portable data");
File.WriteAllText(Path.Combine(occupied, "existing.txt"), "do not change");
var policy = new McpFilePolicy([]);
[DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
static extern bool CreateHardLinkW(string destination, string existing, IntPtr securityAttributes);
int count = 0;
void Check(bool passed, string name)
{
    if (!passed) throw new InvalidOperationException(name);
    count++;
}
void Refuses(Action action, string name)
{
    try { action(); }
    catch (Exception e) when (e is AiDataMigration.Refused or McpFileFault or OperationCanceledException)
    { count++; return; }
    throw new InvalidOperationException(name);
}
string current = source;
void Switch(string path) => current = path;
AiDataMigration.Plan Plan() => AiDataMigration.Prepare(source, target, false, policy, default);
RelocationChecks.Run(Check);
var catalog = new JsonArray();
string fixedRoot = Folder("default");
using (AiDataMigration.PinAnchor(fixedRoot, fixedRoot)) Check(true, "default root has no anchor");
Refuses(() => AiDataMigration.PinAnchor(fixedRoot, source).Dispose(), "missing custom anchor");
File.WriteAllText(Path.Combine(fixedRoot, "data-root.txt"), source);
using (AiDataMigration.PinAnchor(fixedRoot, source)) Check(true, "custom anchor");
Refuses(() => AiDataMigration.PinAnchor(fixedRoot, target).Dispose(), "unexpected custom anchor");
string linked = Folder("linked");
Check(CreateHardLinkW(Path.Combine(linked, "settings.json"), Path.Combine(occupied, "existing.txt"), IntPtr.Zero), "set up hard link");
Refuses(() => AiDataMigration.Prepare(linked, target, false, policy, default), "linked source");
// A settings edit with the same length and timestamp must invalidate consent.
var prefs = Folder("config-checks");
var prefsFile = Path.Combine(prefs, "settings.json");
var prefsTarget = Folder("config-target");
var workshop = Path.Combine(prefs, "workshop-installed.json");
File.WriteAllText(prefsFile, """{"flag":1}""");
File.WriteAllText(workshop, """{"records":false}""");
AiDataMigration.Plan ConfigPlan() => AiDataMigration.Prepare(prefs, prefsTarget, false, policy, default);
Refuses(() => ConfigPlan(), "invalid Workshop index rejected during preview");
File.WriteAllText(workshop, "[]");
var configPlan = ConfigPlan();
DateTime stamp = File.GetLastWriteTimeUtc(prefsFile);
File.WriteAllText(prefsFile, """{"flag":2}""");
File.SetLastWriteTimeUtc(prefsFile, stamp);
Refuses(() => AiDataMigration.Execute(configPlan, policy, () => true, Switch, default), "stale config consent");
Check(current == source && !Directory.EnumerateFileSystemEntries(prefsTarget).Any(), "config refusal before writes");
// The downloader reuses matching port extras across installed versions.
// Only a complete group of names below the data root's ports folder can migrate.
string sharedRoot = Folder("shared");
File.WriteAllText(Path.Combine(sharedRoot, "settings.json"), "{}");
string firstExtra = Path.Combine(Folder("shared/ports/demo/v1"), "extra.bin");
string otherExtra = Path.Combine(Folder("shared/ports/demo/v2"), "extra.bin");
File.WriteAllBytes(firstExtra, [1, 2, 3, 4]);
Check(CreateHardLinkW(otherExtra, firstExtra, IntPtr.Zero), "shared port fixture");
var extraPath = McpLocalPath.Parse(firstExtra);
using (var chain = new McpWindowsFiles.Chain(extraPath, extraPath.Parts.Length - 1))
    Refuses(() => McpWindowsFiles.Open(chain.Directory, extraPath.Leaf, read: true)?.Dispose(), "ordinary file access stays blocked");
string sharedCopy = Folder("shared-copy");
AiDataMigration.Plan SharedPlan() => AiDataMigration.Prepare(sharedRoot, sharedCopy, false, policy, default);
var sharedPlan = SharedPlan();
Check(sharedPlan.Files == 3 && sharedPlan.Bytes == 10, "account for both independent copies");
var outside = Path.Combine(occupied, "outside.bin");
Check(CreateHardLinkW(outside, firstExtra, IntPtr.Zero), "external alias after preview");
Refuses(() => AiDataMigration.Execute(sharedPlan, policy, () => true, Switch, default), "refuse external alias");
Check(current == source && !Directory.EnumerateFileSystemEntries(sharedCopy).Any(), "external alias stopped before writes");
File.Delete(outside);
string crossTree = Path.Combine(Folder("shared/saves"), "other.bin");
Check(CreateHardLinkW(crossTree, firstExtra, IntPtr.Zero), "alias across data categories");
Refuses(() => SharedPlan(), "no aliases to saves");
File.Delete(crossTree);
File.WriteAllText(firstExtra + ":metadata", "alternate data");
Refuses(() => SharedPlan(), "alternate stream still refused");
File.Delete(firstExtra + ":metadata");
AiDataMigration.Execute(SharedPlan(), policy, () => true, Switch, default);
string copy1 = Path.Combine(sharedCopy, "ports", "demo", "v1", "extra.bin");
string copy2 = Path.Combine(sharedCopy, "ports", "demo", "v2", "extra.bin");
Check(current == sharedCopy && File.ReadAllBytes(copy1).SequenceEqual(File.ReadAllBytes(firstExtra)), "port bytes copied");
File.WriteAllBytes(copy1, [9]);
Check(File.ReadAllBytes(copy2).SequenceEqual(new byte[] { 1, 2, 3, 4 }) &&
    File.ReadAllBytes(otherExtra).SequenceEqual(File.ReadAllBytes(copy2)), "independent destination copies");
AiDataMigration.Execute(AiDataMigration.Prepare(sharedCopy, null, true, policy, default), policy, () => true, Switch, default);
Check(current == sharedRoot && File.ReadAllBytes(copy1).Length == 1, "rollback to original shared files");
current = source;
AiDataMigration.Advertise(catalog);
Check(catalog.Count == 1 && catalog[0]?["name"]?.ToString() == "migrate_launcher_data", "tool registration");
Check(AiDataMigration.Parse(new(), out bool rollback) && !rollback &&
    AiDataMigration.Parse(new() { ["action"] = "rollback" }, out rollback) && rollback, "action selection");
Check(!AiDataMigration.Parse(new() { ["targetDir"] = target }, out _) &&
    !AiDataMigration.Parse(new() { ["action"] = "delete" }, out _), "reject model paths and destructive requests");
Refuses(() => AiDataMigration.Prepare(source, occupied, false, policy, default), "non-empty destination");
Refuses(() => AiDataMigration.Prepare(source, Folder("source/nested"), false, policy, default), "nested destination");
Refuses(() => AiDataMigration.Prepare(source, target, false, new([], protectedTrees: [target]), default), "protected destination");
Refuses(() => AiDataMigration.Prepare(source, null, true, policy, default), "no rollback without receipt");
var pending = Plan();
Check(pending.Bytes == 11 && pending.Files == 2 && !Directory.EnumerateFileSystemEntries(target).Any(), "preview only");
Refuses(() => AiDataMigration.Execute(pending, policy, () => false, Switch, default), "no consent");
Refuses(() => AiDataMigration.Execute(pending, policy, () => true, Switch, new(true)), "cancelled request");
File.WriteAllText(settings, """{"v":2}""");
Refuses(() => AiDataMigration.Execute(pending, policy, () => true, Switch, default), "changed source");
Check(current == source && !Directory.EnumerateFileSystemEntries(target).Any(), "no copy after denial or stale consent");
pending = Plan();
File.WriteAllText(Path.Combine(target, "late.txt"), "keep");
Refuses(() => AiDataMigration.Execute(pending, policy, () => true, Switch, default), "changed target");
Check(File.ReadAllText(Path.Combine(target, "late.txt")) == "keep" && current == source, "preserve late conflict");
target = Folder("interrupted");
var interrupted = Plan();
using (var locked = new FileStream(save, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
    Refuses(() => AiDataMigration.Execute(interrupted, policy, () => true, Switch, default), "file in use");
Check(current == source && !Directory.EnumerateFileSystemEntries(target).Any(), "no writes before resolving locks");
int activeChecks = 0;
Refuses(() => AiDataMigration.Execute(interrupted, policy, () => ++activeChecks <= 2, Switch, default), "approval revoked before switching");
Check(current == source && File.ReadAllText(save) == "synthetic", "interrupted release preserves original");
target = Folder("verified");
AiDataMigration.Execute(Plan(), policy, () => true, Switch, default);
string copy = Path.Combine(target, "saves", "one", "sample.bin");
Check(current == target && File.ReadAllText(copy) == "synthetic" && File.ReadAllText(save) == "synthetic", "verified copy");
Check(!File.Exists(Path.Combine(target, "data-root.txt")), "exclude root pointer");
File.WriteAllText(copy, "later save");
var back = AiDataMigration.Prepare(current, null, true, policy, default);
Check(back.Target.Path == source && back.Rollback, "receipt identifies retained original");
Refuses(() => AiDataMigration.Execute(back, policy, () => false, Switch, default), "refuse rollback");
File.WriteAllText(Path.Combine(source, "late.log"), "modified after approval");
Refuses(() => AiDataMigration.Execute(back, policy, () => true, Switch, default), "changed rollback tree");
Check(current == target, "refused rollback does not change active selection");
back = AiDataMigration.Prepare(current, null, true, policy, default);
AiDataMigration.Execute(back, policy, () => true, Switch, default);
Check(current == source && File.ReadAllText(save) == "synthetic" && File.ReadAllText(copy) == "later save", "no reverse sync");
string original = Path.Combine(root, "original");
Directory.Move(source, original);
File.WriteAllText(Path.Combine(Folder("source"), "settings.json"), "{}");
Refuses(() => AiDataMigration.Prepare(target, null, true, policy, default), "refuse replaced original");
File.WriteAllText(Directory.EnumerateFiles(target, "*.dpapi").Single(), "tampered");
Refuses(() => AiDataMigration.Prepare(target, null, true, policy, default), "damaged receipt");
if (args.Length == 0 && Environment.GetEnvironmentVariable("VI_HOSTED_CROSS_VOLUME") == "github-hosted")
    MigrationRestart.RunHosted();
else
    MigrationRestart.Run(args.Length == 0 ? null : args[1]);
Console.WriteLine($"PASS: {count} data migration checks");
