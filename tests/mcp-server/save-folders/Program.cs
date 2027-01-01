global using Environment = System.Environment;
using System.Text.Json.Nodes;
using LauncherVI.Ai;
using LauncherVI.Engine;
using LauncherVI.Mcp;

string temp = Environment.GetEnvironmentVariable("GTAVI_TMP") ?? throw new InvalidOperationException("Run in workspace.ps1.");
string root = Directory.CreateDirectory(Path.Combine(temp, "mcp-saves-" + Guid.NewGuid().ToString("N"))).FullName;
Environment.SetEnvironmentVariable("LAUNCHER_VI_DATA", root);
if (!string.Equals(LauncherPaths.DataDir, root, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException();
if (!LauncherPaths.IsInside(root, LauncherSaves.SavedGamesDir) || !LauncherPaths.IsInside(root, LauncherSaves.LocalAppDataDir))
    throw new InvalidOperationException("Profile discovery is not isolated.");
int checks = 0;
void Check(bool ok, string name)
{
    if (!ok) throw new InvalidOperationException(name);
    checks++;
}

const string first = "SARC1~0123456789abcdef", second = "SARC2~0123456789abcdef";
const string profile = "synthetic-user", provider = "123456";
string source = Path.Combine(root, "from", "7952987A", "saves");
string target = Path.Combine(root, "to", "7952987A", "saves");
string nested = Directory.CreateDirectory(Path.Combine(source, provider, profile, "Player~1111111111111111", "v16")).FullName;
string Blob(string path, string id, string user = profile) => Path.Combine(path, provider, user, id, "v2", "0");
void Put(string path, string value)
{
    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
    File.WriteAllText(path, value);
}
void Configure(string path) => McpToolHelpers.SaveSettingsWithBackup(new LauncherSettings { Saves = { Dir = path } });
Put(Blob(source, first), "first");
const string progress = "Night Drive (42.5%)";
File.WriteAllBytes(Path.Combine(Path.GetDirectoryName(Blob(source, first))!, "1"),
    [.. new byte[0x24], .. System.Text.Encoding.Unicode.GetBytes(progress)]);
Put(Blob(source, second), "second");
Put(Blob(target, first), "older");
Configure(target);

var tools = McpToolDefinitions.BuildToolsArray();
Check(tools.Count == 32 &&
    tools.Any(t => (string?)t?["name"] == "import_saves_from_directory") &&
    tools.Any(t => (string?)t?["name"] == "get_game_run_diagnostics") &&
    tools.Any(t => (string?)t?["name"] == "inspect_workshop_installation"), "discovery");
McpToolDefinitions.RestrictToReadOnly(tools);
Check(tools.Any(t => (string?)t?["name"] == "scan_saves_directory") &&
    !tools.Any(t => (string?)t?["name"] == "import_saves_from_directory"), "read-only discovery");
var scan = McpSaveTools.Scan(new() { ["path"] = nested }, default);
Check((string?)scan.Payload["roots"]?[0]?["root"] == source &&
    scan.Payload["roots"]?[0]?["slots"]?.AsArray().Count == 2, "nested scan");
var scannedSlots = scan.Payload["roots"]![0]!["slots"]!.AsArray();
Check((string?)scannedSlots.Single(s => (string?)s?["id"] == first)!["title"] == progress &&
      (string?)scannedSlots.Single(s => (string?)s?["id"] == second)!["title"] == "",
    "progress is separate from the stable ID, even for unnamed saves");
Check(!scan.Payload.ToJsonString().Contains(profile), "no profile disclosure");
Check(McpSaveTools.Scan(new() { ["path"] = source, ["extra"] = true }, default).IsError, "strict scan schema");
Check(McpSaveTools.Scan(new() { ["path"] = source + @"\.." }, default).IsError, "traversal");
Check(McpSaveTools.Scan(new() { ["path"] = @"\\server\share\folder" }, default).IsError, "UNC");
var diagnostics = McpSaveTools.Describe(new LauncherSettings { Saves = { Dir = nested } }, [], default);
Check((string?)diagnostics["candidateSavesDir"] == source && diagnostics["slots"]?.AsArray().Count == 0, "suggest only");
Check(diagnostics["roots"]!.AsArray().Count == 2 && (bool)diagnostics["roots"]![1]!["configured"]!, "configured root");
Check(McpSaveTools.ReadSettings().Saves.Dir == target, "scan leaves settings unchanged");

int calls = 0;
McpSaveApprovalRequest? preview = null;
Func<bool> choice = () => false;
var session = new McpFileSession(McpFileAccessMode.FullAccess, approveSave: (request, _) =>
{
    calls++;
    preview = request;
    return ValueTask.FromResult(choice());
});
// Legacy, noncanonical IDs are accepted only when the client requests in-place import.
JsonObject Import(params string[] ids) => new() { ["sourceRoot"] = source,
    ["slotIds"] = new JsonArray(ids.Select(x => (JsonNode)x).ToArray()), ["conflictMode"] = "skip" };
JsonObject Change(string path) => new() { ["directories"] = new JsonObject { ["savesDir"] = path } };
Task<McpToolResult> Run(JsonObject args) => McpSaveTools.ImportAsync(args, session, new SaveAccess(LauncherRuntime.PortOperation, () => LauncherRuntime.Settings), default);
static string? Error(McpToolResult result) => (string?)result.Payload["error"];

Check(Error(await McpSaveTools.ImportAsync(Import(first), new(McpFileAccessMode.ReadOnly), new SaveAccess(LauncherRuntime.PortOperation, () => LauncherRuntime.Settings), default)) == "read_only", "read-only call");
Check(Error(await McpSaveTools.ImportAsync(Import(second), new(McpFileAccessMode.FullAccess), new SaveAccess(LauncherRuntime.PortOperation, () => LauncherRuntime.Settings), default)) == "confirmation_required", "missing UI");
LauncherIntegrity.IsLow = true;
Check(Error(await Run(Import(first))) == "low_integrity", "do not blame the source folder when Windows blocks saves");
Check(Error(await McpSaveTools.ChangeDirectoryAsync(Change(source), session, McpToolHelpers.SaveSettingsWithBackup, default)) == "low_integrity" &&
      calls == 0 && McpSaveTools.ReadSettings().Saves.Dir == target, "no prompt or switch in low integrity");
Check(!McpSaveTools.Scan(new() { ["path"] = source }, default).IsError, "read-only preview still works");
LauncherIntegrity.IsLow = false;
Check(Error(await Run(Import(first, first.ToUpperInvariant()))) == "invalid_arguments", "duplicate");
Check(Error(await Run(Import())) == "invalid_arguments", "empty selection");
var fake = Import(first);
fake["confirmed"] = true;
Check(Error(await Run(fake)) == "invalid_arguments", "no client confirmation");
fake.Remove("confirmed");
fake["conflictMode"] = "all";
Check(Error(await Run(fake)) == "invalid_arguments", "unknown conflict mode");
fake = Import(first);
fake["sourceRoot"] = target;
Check(Error(await Run(fake)) == "unsafe_directory", "same root");
Put(Blob(source, first, "other"), "duplicate");
Check(Error(await Run(Import(first))) == "missing_or_ambiguous_slot", "ambiguous");
File.Delete(Blob(source, first, "other"));
McpToolHelpers.Running = true;
Check(Error(await Run(Import(second))) == "game_running" && calls == 0, "game running");
McpToolHelpers.Running = false;
Check(Error(await Run(Import(first, second))) == "confirmation_required" && !File.Exists(Blob(target, second)), "denied");
Check(preview is { Changes.Count: 2 } && preview.SourceRoot == source && preview.TargetRoot == target &&
    preview.Changes[0].Skip && preview.Detail((_, fallback) => fallback).Contains(Path.Combine(provider, profile, first)), "complete local preview");
choice = () => { Configure(source); return true; };
Check(Error(await Run(Import(second))) == "target_changed", "settings changed");
Configure(target);
choice = () => { McpToolHelpers.Running = true; return true; };
Check(Error(await Run(Import(second))) == "game_running", "game started");
McpToolHelpers.Running = false;
choice = () => { LauncherAiSettingsStore.Load().FileAccessMode = McpFileAccessMode.ReadOnly; return true; };
Check(Error(await Run(Import(second))) == "read_only", "permission revoked");
LauncherAiSettingsStore.Load().FileAccessMode = McpFileAccessMode.Ask;
choice = () => { Put(Blob(source, second), "edited"); return true; };
Check(Error(await Run(Import(second))) == "target_changed" && !File.Exists(Blob(target, second)), "source changed");
choice = () => true;
var copied = await Run(Import(first, second));
Check((int?)copied.Payload["imported"] == 1 && (int?)copied.Payload["skipped"] == 1 &&
    File.ReadAllText(Blob(target, first)) == "older" && File.ReadAllText(Blob(target, second)) == "edited", "skip conflict");
Check(copied.Payload["mappings"]?[0]?["verified"] is null &&
    (bool?)copied.Payload["mappings"]?[1]?["verified"] == true, "only copied slots have readback evidence");
var allSkipped = await Run(Import(first));
Check((int?)allSkipped.Payload["imported"] == 0 && allSkipped.Payload["managePage"] is null &&
    allSkipped.Payload["mappings"]?[0]?["verified"] is null, "no import receipt when every slot was skipped");
var replace = Import(first);
replace["conflictMode"] = "replace";
choice = () => { Put(Blob(target, first), "newer"); return true; };
Check(Error(await Run(replace)) == "target_changed" && File.ReadAllText(Blob(target, first)) == "newer", "destination changed");
choice = () => true;
var replaced = await Run(replace);
Check((int?)replaced.Payload["imported"] == 1 && (int?)replaced.Payload["replaced"] == 1 &&
    File.ReadAllText(Blob(target, first)) == "first" && preview?.Changes[0] is { Skip: false, Target.Version: "v2" }, "replace");
Check(LauncherSaves.ListBackups(LauncherPaths.SaveBackupDir).Any() && !replaced.Payload.ToJsonString().Contains(profile), "backup and result");
Check(Error(await McpSaveTools.ChangeDirectoryAsync(Change(nested), session, McpToolHelpers.SaveSettingsWithBackup, default)) == "unsafe_directory", "reject nested override");
choice = () => false;
Check(Error(await McpSaveTools.ChangeDirectoryAsync(Change(source), session, McpToolHelpers.SaveSettingsWithBackup, default)) == "confirmation_required" &&
    McpSaveTools.ReadSettings().Saves.Dir == target, "denied settings");
choice = () => true;
Check(!(await McpSaveTools.ChangeDirectoryAsync(Change(source), session, McpToolHelpers.SaveSettingsWithBackup, default)).IsError &&
    McpSaveTools.ReadSettings().Saves.Dir == source && preview is { IsDirectoryChange: true }, "confirmed settings");
var grouped = McpSaveTools.ReadSettings();
grouped.Saves.Profile = 1;
McpToolHelpers.SaveSettingsWithBackup(grouped);
Check(Error(await McpSaveTools.ChangeDirectoryAsync(Change(target), session, McpToolHelpers.SaveSettingsWithBackup, default)) == "invalid_saves_directory" &&
      McpSaveTools.ReadSettings().Saves.Dir == source, "a portable profile cannot change the original save path");
string custom = Path.Combine(root, "absent", "saves");
Configure(custom);
Check(Error(await Run(Import(first))) == "unsafe_directory" && !Directory.Exists(custom), "no implicit custom destination");
foreach (bool direct in new[] { false, true })
{
    var fresh = new LauncherSettings();
    if (direct) fresh.Ui.SelectedRepo = "test/direct";
    McpToolHelpers.SaveSettingsWithBackup(fresh);
    string expected = Path.Combine(direct ? root : Path.Combine(root, "data"), "7952987A", "saves");
    Check(McpSaveTools.ActiveRoot(fresh) == expected && !Directory.Exists(expected), "unplayed default root");
    choice = () => false;
    Check(Error(await Run(Import(first))) == "confirmation_required" && preview?.TargetRoot == expected &&
        !Directory.Exists(expected), "denied default root stays absent");
    choice = () => { Directory.CreateDirectory(Path.GetDirectoryName(expected)!); return true; };
    Check(Error(await Run(Import(first))) == "target_changed" && !Directory.Exists(expected), "ancestor appeared");
    choice = () => !Directory.Exists(expected);
    Check((int?)(await Run(Import(first))).Payload["imported"] == 1 &&
        File.ReadAllText(Blob(expected, first)) == "first", "confirmed default root created");
}
string mappedSource = Path.Combine(root, "canonical-source", "saves");
string mappedTarget = Path.Combine(root, "canonical-target", "saves");
string Id(int n) => LauncherSaves.SaveFolderSlotId(n);
void Canonical(string folder, int n, string content)
{
    string blob = Blob(folder, Id(n));
    Put(blob, content);
    string version = Path.GetDirectoryName(blob)!;
    File.WriteAllBytes(Path.Combine(version, "1"), [.. new byte[0x24], .. System.Text.Encoding.Unicode.GetBytes(content)]);
    using var manifest = new BinaryWriter(File.Create(Path.Combine(version, "manifest")));
    foreach (string text in new[] { Id(n).Split('~')[0], "Test", "save" })
    {
        byte[] bytes = System.Text.Encoding.UTF8.GetBytes(text);
        manifest.Write(bytes.Length);
        manifest.Write(bytes);
    }
}
JsonObject Map(params int[] slots) => new()
{
    ["sourceRoot"] = mappedSource, ["slotIds"] = new JsonArray(slots.Select(n => (JsonNode)Id(n)).ToArray())
};
Canonical(mappedSource, 9, progress);
Canonical(mappedSource, 8, "Morning Call (78%)");
Canonical(mappedSource, 15, "Automatic (81%)");
Canonical(mappedTarget, 0, "Old mission (33%)");
Canonical(mappedTarget, 15, "Keep autosave");
Configure(mappedTarget);
var request = Map(9);
request["targetSlot"] = 15;
int prior = calls;
Check(Error(await Run(request)) == "invalid_arguments", "never select slot 15");
request = Map(15);
request["conflictMode"] = "replace";
Check(Error(await Run(request)) == "invalid_target_slot", "legacy overwrite cannot touch autosave");
request = Map(9, 8);
request["targetSlot"] = 1;
Check(Error(await Run(request)) == "invalid_arguments", "one slot for two saves");
request.Remove("targetSlot");
request["targetSlots"] = new JsonArray(2, 2);
Check(Error(await Run(request)) == "invalid_arguments", "duplicate targets");
request["targetSlots"] = new JsonArray(2);
Check(Error(await Run(request)) == "invalid_arguments" && calls == prior, "no partial mapping");
request = Map(9);
request["targetSlot"] = 0;
Check((int?)(await Run(request)).Payload["skipped"] == 1 && calls == prior, "no implicit replacement");
request["conflictMode"] = "replace";
choice = () => false;
Check(Error(await Run(request)) == "confirmation_required" && File.ReadAllText(Blob(mappedTarget, Id(0))) == "Old mission (33%)",
    "mapped overwrite declined");
string detail = preview!.Detail((_, fallback) => fallback);
Check(new[] { progress, "Old mission (33%)", "手动槽位 9", "手动槽位 0", Id(9), Id(0) }.All(detail.Contains),
    "native prompt shows both progress titles, exact slots and paths");
choice = () => true;
var automatic = await Run(Map(9, 8));
Check((int?)automatic.Payload["imported"] == 2 && (int?)automatic.Payload["mappings"]?[0]?["targetSlot"] == 1 &&
    (int?)automatic.Payload["mappings"]?[1]?["targetSlot"] == 2 && File.ReadAllText(Blob(mappedTarget, Id(1))) == progress &&
    File.ReadAllText(Blob(mappedTarget, Id(2))) == "Morning Call (78%)", "lowest distinct free slots in request order");
request = Map(15, 8);
request["targetSlots"] = new JsonArray(6, 0);
request["conflictMode"] = "replace";
var batchResult = await Run(request);
Check((int?)batchResult.Payload["replaced"] == 1 && (int?)batchResult.Payload["imported"] == 2 &&
    File.ReadAllText(Blob(mappedTarget, Id(6))) == "Automatic (81%)" &&
    File.ReadAllText(Blob(mappedTarget, Id(0))) == "Morning Call (78%)" &&
    File.ReadAllText(Blob(mappedTarget, Id(15))) == "Keep autosave", "batch mapping preserves automatic target");
Check(!batchResult.Payload.ToJsonString().Contains(profile) &&
    LauncherSaves.ReadManifest(Path.Combine(Path.GetDirectoryName(Blob(mappedTarget, Id(6)))!, "manifest"))[0] == "SARC0006",
    "rewritten container name, no profile disclosure");
request = Map(9);
request["targetSlot"] = 3;
choice = () => { Canonical(mappedTarget, 3, "New during approval"); return true; };
Check(Error(await Run(request)) == "target_changed" && File.ReadAllText(Blob(mappedTarget, Id(3))) == "New during approval",
    "new destination cannot be silently replaced");
for (int i = 4; i < LauncherSaves.ManualSlotCount - 1; i++)
    if (!File.Exists(Blob(mappedTarget, Id(i)))) Canonical(mappedTarget, i, "Occupied");
prior = calls;
choice = () => true;
Check(Error(await Run(Map(9, 8))) == "no_free_slot" && calls == prior && !File.Exists(Blob(mappedTarget, Id(14))),
    "no partial import when only one manual slot is free");
request = Map(9);
request["targetSlot"] = 14;
choice = () => { Directory.CreateDirectory(Path.Combine(mappedTarget, provider, "new-account")); return true; };
Check((await Run(request)).IsError && calls == prior + 1 && !File.Exists(Blob(mappedTarget, Id(14))),
    "additional profile without progress invalidates prior consent");
Check(Error(await Run(request)) == "invalid_target_slot" && calls == prior + 1,
    "multiple target profiles rejected before prompting even when only one has progress");

const string activationRepo = "test/import-activation";
string activationSource = Path.Combine(root, "activation-source", "7952987A", "saves");
string librarySaves = Path.Combine(root, "activation-library", "7952987A", "saves");
string runtimeHome = Path.Combine(root, "activation-runtime");
string runtimeSaves = Directory.CreateDirectory(Path.Combine(runtimeHome, "7952987A", "saves")).FullName;
string runtimeFromPlan = LauncherSaves.ResolveRuntimeSavesDir(
    new Dictionary<string, string> { ["LARP_DATA_DIR"] = runtimeHome }, root);
Check(runtimeFromPlan == runtimeSaves && runtimeFromPlan != librarySaves,
    "launch plan resolves a runtime save directory separate from the configured library");
Canonical(activationSource, 9, progress);
Directory.CreateDirectory(librarySaves);
var activationSettings = new LauncherSettings { Saves = { Dir = librarySaves } };
activationSettings.Ui.SelectedRepo = activationRepo;
Check(McpToolHelpers.SaveSettingsWithBackup(activationSettings), "configure the isolated save library");
choice = () => true;
string importedId = Id(4);
var libraryImport = await Run(new JsonObject
{
    ["sourceRoot"] = activationSource,
    ["slotIds"] = new JsonArray((JsonNode)Id(9)),
    ["targetSlot"] = 4
});
Check(!libraryImport.IsError && (int?)libraryImport.Payload["imported"] == 1 &&
    (string?)libraryImport.Payload["mappings"]?[0]?["targetId"] == importedId &&
    (bool?)libraryImport.Payload["mappings"]?[0]?["verified"] == true &&
    (bool?)libraryImport.Payload["defaultChanged"] == false &&
    (string?)libraryImport.Payload["managePage"] == "saves",
    "import reports the remapped slot and saves page without changing the default");

activationSettings = McpSaveTools.ReadSettings();
var inventory = McpSaveTools.Describe(activationSettings, LauncherSaves.DiscoverRoots(activationSettings), default);
Check((string?)inventory["activeSavesDir"] == librarySaves && inventory["slots"] is JsonArray { Count: 1 } librarySlots &&
    (string?)librarySlots[0]?["id"] == importedId && (int?)librarySlots[0]?["slotNumber"] == 4 &&
    (string?)librarySlots[0]?["title"] == progress,
    "a fresh inventory reads the remapped slot and progress from the library");
string runtimeBlob = Blob(runtimeFromPlan, importedId);
bool PersistActivation() => McpToolHelpers.SaveSettingsWithBackup(activationSettings);
Check(LauncherSaves.ActiveSlotFor(activationSettings, activationRepo).Length == 0 &&
    LauncherSaves.ApplyPendingSlotAsync(activationSettings, activationRepo, runtimeFromPlan, PersistActivation).GetAwaiter().GetResult() is null &&
    !File.Exists(runtimeBlob), "launch preparation has no runtime copy before an explicit save selection");
Check(LauncherSaves.TryMarkActiveSlot(activationSettings, activationRepo, librarySaves, importedId, PersistActivation),
    "select the imported slot from the library");
activationSettings = McpSaveTools.ReadSettings();
Check(LauncherSaves.ApplyPendingSlotAsync(activationSettings, activationRepo, runtimeFromPlan, PersistActivation).GetAwaiter().GetResult() is { Ok: true } &&
    File.ReadAllText(runtimeBlob) == File.ReadAllText(Blob(librarySaves, importedId)),
    "launch preparation copies the selected slot into the runtime directory");
Canonical(runtimeFromPlan, 4, "New game progress (55%)");
activationSettings = McpSaveTools.ReadSettings();
Check(LauncherSaves.ApplyPendingSlotAsync(activationSettings, activationRepo, runtimeFromPlan, PersistActivation).GetAwaiter().GetResult() is null &&
    File.ReadAllText(runtimeBlob) == "New game progress (55%)" && File.ReadAllText(Blob(librarySaves, importedId)) == progress,
    "later launch preparation preserves runtime progress and leaves the library copy alone");

const string cnf = "recklessfish/cnf-v2";
string nativeRoot = LauncherSaves.CnfSavesDir;
string nativeVersion = Directory.CreateDirectory(Path.Combine(nativeRoot, "scid-test", Id(1)[9..], "v1")).FullName;
using (var writer = new BinaryWriter(File.Create(Path.Combine(nativeVersion, "manifest"))))
{
    void Name(string value)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(value);
        writer.Write(bytes.Length);
        writer.Write(bytes);
    }
    Name("SARC0001");
    Name("");
    writer.Write(2);
    Name("Save Game Data");
    Name("Save Game Header");
}
Put(Path.Combine(nativeVersion, "0"), "native");
File.WriteAllBytes(Path.Combine(nativeVersion, "1"), [.. new byte[0x24], .. System.Text.Encoding.Unicode.GetBytes(progress)]);
var savedSelection = McpSaveTools.ReadSettings().Ui.SelectedRepo;
var snapshot = McpSaveTools.ReadSettings();
snapshot.Ui.SelectedRepo = cnf;
snapshot.Saves.Dir = librarySaves;
var nativeInventory = McpSaveTools.Describe(snapshot, [], default);
Check((string?)nativeInventory["activeSavesDir"] == nativeRoot &&
    (int?)nativeInventory["roots"]?[0]?["slotCount"] == 1 &&
    (string?)nativeInventory["slots"]?[0]?["title"] == progress, "CNF inventory uses the native reader");
snapshot.Saves.BackupDir = Path.Combine(root, "repo-backups");
var regularBackup = McpSaveTools.Backup(snapshot, activationRepo, "", default);
Check(regularBackup.Ok && regularBackup.SavesDir == librarySaves &&
    Path.GetDirectoryName(regularBackup.File) == snapshot.Saves.BackupDir &&
    LauncherSaves.InspectBackup(regularBackup.File).Status == "ok", "ordinary backup while CNF is selected");
var nativeBackup = McpSaveTools.Backup(snapshot, cnf, "", default);
Check(nativeBackup.Ok && nativeBackup.SavesDir == nativeRoot &&
    Path.GetDirectoryName(nativeBackup.File) == Path.Combine(snapshot.Saves.BackupDir, "cnf-v2") &&
    LauncherSaves.InspectBackup(nativeBackup.File).Status == "cnf" &&
    McpSaveTools.ReadSettings().Ui.SelectedRepo == savedSelection, "CNF backup uses its own history without switching the UI");

Console.WriteLine($"MCP save checks passed: {checks}");
