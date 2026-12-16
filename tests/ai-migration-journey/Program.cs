using System.IO.Compression;
using System.Security.Cryptography;
using LauncherVI;
using LauncherVI.Engine;
using LauncherVI.Mcp;

string scratch = Environment.GetEnvironmentVariable("GTAVI_TMP")
    ?? throw new InvalidOperationException("Run in a workspace task with GTAVI_TMP set.");
string root = Directory.CreateDirectory(Path.Combine(scratch, $"journey-{Guid.NewGuid():N}")).FullName;
string old = Path.Combine(root, "旧启动器 A");
string home = Path.Combine(root, "Launcher VI");
Environment.SetEnvironmentVariable("LAUNCHER_VI_DATA", home);
Check(LauncherPaths.DataDir == home, "isolated launcher data");

string source = Path.Combine(old, "larp", "7952987A", "saves");
string mods = Path.Combine(old, "larp", "mods");
string target = Path.Combine(home, "data", "7952987A", "saves");
string build = Path.Combine(home, "ports", "larp");
string ledger = Path.Combine(home, "workshop.json");
string backups = Path.Combine(home, "backups");
const string slot = "SARC0000~abcdef0123456789";
string blob = Path.Combine("0009000000000001", "test-user", slot, "v1", "0");
Write(Path.Combine(source, blob), "old launcher progress");
Write(Path.Combine(target, blob), "existing progress");
Write(Path.Combine(mods, "a.dll"), "mod A");
Write(Path.Combine(mods, "b.dll"), "mod B");
Write(Path.Combine(mods, "skip.dll"), "unselected");
Directory.CreateDirectory(build);
// The workshop keeps this empty cache between imports.
Directory.CreateDirectory(Path.Combine(home, "cache", "workshop-staging"));
var registry = new LauncherWorkshopRegistry(ledger);
registry.Save([]);
var originalLedger = File.ReadAllBytes(ledger);
var settings = LauncherRuntime.Settings;
settings.Saves.BackupDir = backups;
var policy = new McpFilePolicy([]);
var destination = new ModTargetBuild("test/larp", "1", "abc", build);
LocalModScan Preview() => LocalModMigration.Scan(McpLocalPath.Parse(mods), destination, policy, registry, default);
string[] original = Snapshot(old);
string[] initial = Snapshot(home);

var saves = LauncherSaves.ScanSaveFolders(old).Single();
var incoming = saves.Slots.Single();
var existing = LauncherSaves.ListSlotsReadOnly(target).Single();
Check(saves.Root == source && incoming.Id == slot, "nested save discovery");
var selection = new SaveFolderSelection(saves.Root, incoming, true)
{
    ConfirmedSourceHash = LauncherSaves.SaveFolderSlotFingerprint(incoming),
    ConfirmedDestinationHash = LauncherSaves.SaveFolderSlotFingerprint(existing)
};
// An interrupted ReplaceDirectory leaves the old data beside the exact slot.
string interrupted = Directory.CreateDirectory(Path.Combine(root, "interrupted")).FullName;
Write(Path.Combine(interrupted, blob.Replace(slot, "SARC0001~abcdef0123456789")), "unrelated progress");
var otherSlots = LauncherSaves.ListSlotsReadOnly(interrupted);
Check(otherSlots.Count == 1 && LauncherSaves.IsValidSaveTarget(interrupted, settings), "valid interrupted profile");
var empty = LauncherSaves.MapSaveFolderSlot(interrupted, incoming, null, otherSlots, default);
Check(!empty.Blocked, "unused exact destination");
string pending = Path.Combine(interrupted, empty.RelativePath) + ".rollback-" + Guid.NewGuid().ToString("N");
Write(Path.Combine(pending, "v1", "0"), "unrecovered progress");
string[] interruptedState = Snapshot(interrupted);
var interruptedResult = await LauncherSaves.ImportSaveFoldersAsync(settings, interrupted,
    [selection with { ConfirmedDestinationHash = "" }]);
Check(interruptedResult.FailureOperation == "SaveConflict" &&
    interruptedState.SequenceEqual(Snapshot(interrupted)) && initial.SequenceEqual(Snapshot(home)),
    "do not fill an interrupted slot after confirmation " + interruptedResult.FailureOperation);
Check(LauncherSaves.MapSaveFolderSlot(interrupted, incoming, null, otherSlots, default).Blocked,
    "exact destination with pending rollback must not be offered");

var scan = Preview();
Check(scan.Items.Length == 3 && scan.Items.All(i => i.Status == "ready"), "preview");
string[] ids = scan.Items.Where(i => Path.GetFileName(i.File) != "skip.dll").Select(i => i.ItemId).ToArray();
string Import(CancellationToken ct = default) => LocalModMigration.Import(scan, scan.Id, ids, policy, registry, ct);
Check(initial.SequenceEqual(Snapshot(home)), "preview left destination untouched");
Check(Import(new CancellationToken(true)) == "rolled_back" && initial.SequenceEqual(Snapshot(home)), "cancel");
var stale = await LauncherSaves.ImportSaveFoldersAsync(settings, target, [selection with { ConfirmedDestinationHash = "stale" }]);
Check(stale.FailureOperation == "SaveChanged" && initial.SequenceEqual(Snapshot(home)), "stale save confirmation");

var result = await LauncherSaves.ImportSaveFoldersAsync(settings, target, [selection]);
Check(result is { Ok: true, Imported: 1, Replaced: 1 } && File.ReadAllText(Path.Combine(target, blob)) == "old launcher progress",
    "save replacement " + result.FailureOperation);
Check(LauncherSaves.InspectBackup(result.File).SlotCount == 1, "backup slot count");
using (var archive = ZipFile.OpenRead(result.File))
using (var reader = new StreamReader(archive.GetEntry(blob.Replace('\\', '/'))!.Open()))
    Check(reader.ReadToEnd() == "existing progress", "backup payload");
string[] saved = Snapshot(target);
string[] archived = Snapshot(backups);

// A foreign file arrives after preview. The first DLL must also be rolled back.
string conflict = Path.Combine(build, "mods", "b.dll");
Write(conflict, "foreign");
string[] beforeConflict = Snapshot(home);
Check(Import() == "rolled_back", "rolled back");

Check(beforeConflict.SequenceEqual(Snapshot(home)), "state unchanged");
Check(Preview().Items.Single(i => Path.GetFileName(i.File) == "b.dll").Status == "conflict", "late conflict rollback");
File.Delete(conflict);
scan = Preview();
ids = scan.Items.Take(2).Select(i => i.ItemId).ToArray();
string outcome = Import();
Check(outcome == "completed", "mod import " + outcome);
Check(File.ReadAllBytes(ledger + ".pre-migration.bak").SequenceEqual(originalLedger), "registry backup");
var records = new LauncherWorkshopRegistry(ledger).Load();
Check(records.Count == 2 && Directory.GetFiles(build, "*", SearchOption.AllDirectories).Length == 2, "only selected mods");
foreach (var name in new[] { "a.dll", "b.dll" })
{
    string rel = "mods/" + name;
    var row = records.Single(r => r.Files.Contains(rel));
    byte[] bytes = File.ReadAllBytes(Path.Combine(mods, name));
    Check(row.InstalledPath == build && row.TargetBuildId == destination.BuildId &&
        row.FileHashes[rel].Equals(Convert.ToHexString(SHA256.HashData(bytes)), StringComparison.OrdinalIgnoreCase) &&
        File.ReadAllBytes(Path.Combine(build, rel)).SequenceEqual(bytes), "registered bytes " + name);
}
Check(Preview().Items.Select(i => i.Status).SequenceEqual(["already_registered", "already_registered", "ready"]), "rescan");
Check(saved.SequenceEqual(Snapshot(target)) && archived.SequenceEqual(Snapshot(backups)), "save and backup survive mod migration");
Check(original.SequenceEqual(Snapshot(old)), "old launcher preserved");

static void Write(string path, string text)
{
    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
    File.WriteAllText(path, text);
}

static string[] Snapshot(string path) => Directory.EnumerateFileSystemEntries(path, "*", SearchOption.AllDirectories)
    .Order().Select(p => Path.GetRelativePath(path, p) + (File.Exists(p) ? ":" + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(p))) : "/")).ToArray();

static void Check(bool condition, string step)
{
    if (!condition) throw new Exception(step);
    Console.WriteLine("PASS " + step);
}
