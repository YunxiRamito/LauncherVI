using LauncherVI;
using LauncherVI.Engine;

namespace LauncherVI.Engine
{
    internal static partial class LauncherSaves
    {
        internal static readonly AsyncLocal<string?> CnfTestRoot = new();
        static partial void UseCnfFixture(ref string path) => path = CnfTestRoot.Value ?? string.Empty;
    }
}

internal static class PortSaveRouteChecks
{
    internal static async Task RunAsync(string root, Action<bool, string> check, Func<string, string, string, string> fixture)
    {
        string data = LauncherPaths.DataDir;
        string subdir = Path.Combine(data, "data");
        string home = LauncherSaves.ProfileHome(root, 1);
        string profile = LauncherSaves.ProfileSaves(home);
        string other = Path.Combine(root, "other");
        static string Saves(string dir) => Path.Combine(dir, "7952987A", "saves");
        Directory.CreateDirectory(Saves(other));
        Directory.CreateDirectory(profile);

        var context = new VersionContractContext { InstallDir = root, DataDir = data, CacheDir = Path.Combine(root, "cache") };
        foreach (var (repo, exe, prefix, alias, direct) in new[]
        {
            ("EternalEXE/coroq", "coroq-engine.exe", "COROQ", "COROQENGINE", true),
            ("ByBogdy/victory-bogdy", "victory-amd.exe", "BOGDY", "VICTORYAMD", false),
            ("DKSus17/Suspect", "suspect-classic.exe", "SUSPECT", "SUSPECTCLASSIC", false),
            ("DKSus17/Suspect", "victory-suspect.exe", "SUSPECT", "VICTORYSUSPECT", false),
            ("skuza-oss/vodka", "vodka.exe", "LARP", "VODKA", true),
            ("ClemEsBot1/vodka-continued", "vodka-continued.exe", "LARP", "VODKACONTINUED", true),
            ("recompdev/tequila", "tequila.exe", "LARP", "TEQUILA", true),
        })
        {
            string key = prefix + "_DATA_DIR", legacy = alias + "_DATA_DIR";
            string original = direct ? data : subdir;
            check(LauncherVersionContract.PortEnvPrefix(exe.ToUpperInvariant()) == prefix, $"{exe} uses its runtime prefix");
            RepositoryVersion Version(Dictionary<string, string> paths) => new()
            {
                Executable = new() { EntryPoint = exe },
                Launch = new() { Executable = exe, Environment = paths },
                ShaderCache = new() { Supported = true, Precompile = new() { Environment = paths } },
            };
            var declared = Version(new() { [key] = direct ? "{dataDir}" : Path.Combine("{dataDir}", "data") });
            var plan = LauncherVersionContract.BuildLaunchPlan(declared, context, out var error) ?? throw new Exception(error);
            var precompile = LauncherVersionContract.BuildPrecompilePlan(declared, context, out error) ?? throw new Exception(error);
            check(plan.Env[key] == original && precompile.Env[key] == original &&
                !plan.Env.ContainsKey(legacy) && !precompile.Env.ContainsKey(legacy) &&
                LauncherSaves.ResolveSavesDirFor(null, repo) == Saves(original) &&
                LauncherSaves.ResolveRuntimeSavesDir(plan.Env, data) == Saves(original),
                $"{exe} managed, launch and precompile roots agree");
            var fallback = LauncherVersionContract.BuildLaunchPlan(Version(new()), context, out error) ?? throw new Exception(error);
            check(fallback.Env[key] == original && fallback.Env[prefix + "_HOME"] == data,
                $"{exe} uses its own layout without a declared directory");
            var empty = new VersionContractContext { InstallDir = root };
            var missing = LauncherVersionContract.BuildLaunchPlan(declared, empty, out error) ?? throw new Exception(error);
            var cold = LauncherVersionContract.BuildPrecompilePlan(declared, empty, out error) ?? throw new Exception(error);
            check(missing.Env[key] == original && cold.Env[key] == original,
                $"{exe} missing data context cannot produce a drive-relative directory");
            var custom = LauncherVersionContract.BuildLaunchPlan(Version(new() { [key] = other }), context, out error)
                ?? throw new Exception(error);
            check(LauncherSaves.ResolveRuntimeSavesDir(custom.Env, data) == Saves(other),
                $"{exe} explicit runtime path takes precedence over defaults");
            var lowercase = LauncherVersionContract.BuildLaunchPlan(Version(new() { [key.ToLowerInvariant()] = other }), context, out error)
                ?? throw new Exception(error);
            check(LauncherSaves.ResolveRuntimeSavesDir(lowercase.Env, data) == Saves(other),
                $"{exe} Windows environment casing does not create a conflicting fallback");

            var old = new Dictionary<string, string>
            {
                [legacy] = other, [alias + "_HOME"] = other, [key] = original, ["XDG_CACHE_HOME"] = other,
            };
            check(LauncherSaves.ResolveRuntimeSavesDir(old, data) == Saves(original),
                $"{exe} ignores a stale alias listed before the contract key");
            check(LauncherSaves.ResolveRuntimeSavesDir(old.Reverse().ToDictionary(), data) == Saves(original),
                $"{exe} also honors the contract key before its alias");
            check(LauncherSaves.RouteProfile(old, home, prefix) && old[key] == Path.Combine(home, "data") &&
                old[legacy] == old[key] && old[alias + "_HOME"] == home && old["XDG_CACHE_HOME"] == other &&
                LauncherSaves.ResolveRuntimeSavesDir(old, data) == profile,
                $"{exe} launch and cloud baseline use the selected profile");
            var aliasOnly = new Dictionary<string, string> { [legacy] = other };
            check(LauncherSaves.RouteProfile(aliasOnly, home, alias) && aliasOnly[key] == Path.Combine(home, "data") &&
                aliasOnly[legacy] == aliasOnly[key], $"{exe} upgrades an alias-only profile plan");
        }

        await CheckProfileAsync(check);
        CheckCloudSeparators(check);
        LauncherSaves.CnfTestRoot.Value = Path.Combine(root, "cnf", "GameSave", "000900002C4E0001");
        try { await CheckCnfAsync(root, check); }
        finally { LauncherSaves.CnfTestRoot.Value = null; }
        string target = Path.Combine(root, "runtime");
        var mixed = new Dictionary<string, string> { ["COROQ_DATA_DIR"] = target, ["BOGDY_DATA_DIR"] = other };
        var before = mixed.ToArray();
        check(!LauncherSaves.RouteProfile(mixed, home, "COROQ") && mixed.SequenceEqual(before) &&
            LauncherSaves.ResolveRuntimeSavesDir(mixed, data).Length == 0,
            "conflicting ports cannot select an arbitrary write target");
        const string coroq = "EternalEXE/coroq", slot = "SARC0001~0123456789abcdef";
        var settings = new LauncherSettings { Ui = { SelectedRepo = coroq } };
        string source = fixture(Saves(other), slot, "source");
        string existing = fixture(Saves(target), slot, "current");
        LauncherSaves.TryMarkActiveSlot(settings, coroq, Saves(other), slot, () => true);
        var refused = await LaunchSavePreparation.ApplyAsync(settings, coroq, mixed, "coroq-engine.exe",
            () => throw new Exception(), _ => throw new Exception(), () => true, default);
        check(refused.Failure?.FailureOperation == "SaveInvalid" && File.ReadAllText(existing) == "current" &&
            File.ReadAllText(source) == "source" && LauncherSaves.PendingSlotSourceFor(settings, coroq) == Saves(other),
            "ambiguous routing preserves both same-numbered slots and the pending choice");
        var wrong = new Dictionary<string, string> { ["LARP_DATA_DIR"] = other };
        var aliases = new Dictionary<string, string> { ["VODKA_DATA_DIR"] = other, ["TEQUILA_DATA_DIR"] = target };
        check(LauncherSaves.ResolveRuntimeSavesDir(aliases, data).Length == 0,
            "disagreeing aliases without a real key cannot choose a write target");
        check(!LauncherSaves.RouteProfile(wrong, home, "BOGDY") && wrong.Single().Value == other,
            "an unrelated port key cannot authorize profile routing");
        check(!LauncherSaves.RouteProfile(wrong, Path.Combine(root, "missing"), "LARP") && wrong.Single().Value == other,
            "an absent profile cannot redirect any environment keys");
        var generic = new Dictionary<string, string> { ["LARP_DATA_DIR"] = other, ["DARNER_DATA_DIR"] = other, ["DARNER_HOME"] = other };
        check(LauncherSaves.RouteProfile(generic, home, "GAME") && generic["DARNER_HOME"] == home &&
            LauncherSaves.ResolveRuntimeSavesDir(generic, data) == profile,
            "custom launch still supports the shared legacy layout");
    }

    private static async Task CheckCnfAsync(string root, Action<bool, string> check)
    {
        const string repo = "recklessfish/cnf-v2";
        string player = Path.Combine(root, "cnf", "GameSave", "000900002C4E0001");
        var settings = new LauncherSettings { Ui = { SelectedRepo = repo } };
        settings.Saves.Profile = 9;
        settings.Saves.Dir = Path.Combine(root, "unrelated");
        settings.Saves.BackupDir = Path.Combine(root, "backups");
        settings.Saves.ActiveSlot = LauncherSaves.SaveFolderSlotId(1);
        settings.Saves.PendingSlotSources[""] = settings.Saves.Dir;
        var plan = new LaunchPlan { Exe = "cnf.exe", Env = { ["CNF_DATA_DIR"] = root } };
        var prepared = await LaunchSavePreparation.ApplyAsync(settings, repo, plan.Env, plan.Exe,
            () => throw new Exception(), _ => throw new Exception(), () => true, default);
        check(prepared == default && plan.Env["CNF_DATA_DIR"] == root &&
            settings.Saves.PendingSlotSources[""] == settings.Saves.Dir &&
            LauncherSaves.ResolveSavesDirFor(settings, repo) == LauncherSaves.CnfSavesDir &&
            LauncherSaves.ResolveSavesDir(settings) == LauncherSaves.CnfSavesDir &&
            LauncherSaves.BackupDirOf(settings) == Path.Combine(settings.Saves.BackupDir, "cnf-v2") &&
            CloudSaveRun.Capture(settings, repo, plan, default)?.Scope.Root == player,
            "CNF ignores profiles, preserves global pending data and binds cloud to the native player");
        check(!LauncherSaves.IsCnf("recklessfish/CNF-Larp") && !LauncherSaves.IsCnf("other/cnf-v2") &&
            !LauncherSaves.TryMarkActiveSlot(settings, repo, player, settings.Saves.ActiveSlot, () => throw new Exception()),
            "CNF targets only the native repository and refuses generic slot activation");

        string Put(int slot, int version, bool reversed, string service = "scid-test%5F1")
        {
            string id = LauncherSaves.SaveFolderSlotId(slot);
            string path = Path.Combine(player, service, id[9..], $"v{version}");
            Directory.CreateDirectory(path);
            using var writer = new BinaryWriter(File.Create(Path.Combine(path, "manifest")));
            void Name(string s)
            {
                var bytes = System.Text.Encoding.UTF8.GetBytes(s);
                writer.Write(bytes.Length);
                writer.Write(bytes);
            }
            Name(id[..8]);
            Name("");
            writer.Write(2);
            Name(reversed ? "Save Game Header" : "Save Game Data");
            Name(reversed ? "Save Game Data" : "Save Game Header");
            File.WriteAllBytes(Path.Combine(path, reversed ? "1" : "0"), [1, 2, 3]);
            File.WriteAllBytes(Path.Combine(path, reversed ? "0" : "1"),
                [..new byte[0x24], ..System.Text.Encoding.Unicode.GetBytes($"Test {slot} (42%)")]);
            return path;
        }
        string earlier = Put(1, 2, false);
        string saved = Put(1, 10, true);
        string autosave = Put(15, 0, false);
        string other = Put(1, 1, false, "scid-other");
        Put(3, 1, false, "wrong-service");
        string bad = Put(4, 1, false);
        File.AppendAllText(Path.Combine(bad, "manifest"), "trailing");
        File.WriteAllText(Path.Combine(saved, "ignore.txt"), "private");
        var rows = LauncherSaves.ReadCnfChoices(player);
        var chosen = rows.Slots.Single(x => x.Slot.Version == "v10").Slot;
        check(rows.CanBackup && rows.Slots.Count == 3 && chosen.SlotNumber == 1 &&
            chosen.DisplayProgress() == ("Test 1", 42d) && chosen.Size == 3 &&
            rows.Slots.Single(x => x.Slot.IsAutosave).Slot.Version == "v0",
            "CNF reads counted manifests, matches names in either order, chooses v10 over v2 and rejects malformed metadata");
        check(!LauncherSaves.IsValidSaveTarget(player, settings) &&
            LauncherSaves.ListSlotsReadOnly(player).Count == 0, "native slots cannot be targeted by standard imports");
        string Entry(string path) => "GameSave/" + Path.GetRelativePath(Path.Combine(root, "cnf", "GameSave"), path).Replace('\\', '/');
        string Write(string name, string? selected = null)
        {
            string zip = Path.Combine(root, name);
            using var output = File.Create(zip);
            LauncherSaves.WriteCnfArchive(player, output, selected);
            return zip;
        }
        foreach (string? selected in new[] { chosen.Dir, null })
        {
            string zip = Write(selected is null ? "all.zip" : "one.zip", selected);
            var info = LauncherSaves.InspectBackup(zip);
            using var archive = System.IO.Compression.ZipFile.OpenRead(zip);
            check(info.Status == "cnf" && info.SlotCount == (selected is null ? 3 : 1) &&
                archive.Entries.All(e => !e.FullName.Contains("ignore") && !e.FullName.Contains("wrong-service")) &&
                archive.GetEntry(Entry(saved) + "/1")?.Length == 3,
                "CNF archive retains native layout and exact provider selection without enabling generic restore");
        }

        string empty = Directory.CreateDirectory(Path.Combine(chosen.Dir, "v11")).FullName;
        string pending = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(other)!, "v2")).FullName;
        string temporary = Path.Combine(pending, "0.tmp");
        File.WriteAllText(temporary, "unfinished");
        string history = Write("history.zip");
        var summary = LauncherSaves.InspectBackup(history);
        using (var archive = System.IO.Compression.ZipFile.OpenRead(history))
        {
            check(LauncherSaves.ReadCnfChoices(player).Slots.Single().Slot.IsAutosave &&
                summary is { Status: "cnf", SlotCount: 1 } && summary.FileCount == archive.Entries.Count - 2,
                "CNF backup counts only current progress, not empty version markers or superseded slots");
            check(archive.GetEntry(Entry(empty) + "/")?.Length == 0 && archive.GetEntry(Entry(earlier) + "/0")?.Length == 3 &&
                archive.GetEntry(Entry(saved) + "/1")?.Length == 3 && !Directory.EnumerateFileSystemEntries(empty).Any(),
                "CNF preserves an empty latest version and all previous versions without changing the source");
            check(archive.GetEntry(Entry(pending) + "/")?.Length == 0 && archive.GetEntry(Entry(other) + "/0")?.Length == 3 &&
                archive.GetEntry(Entry(temporary)) is null && File.ReadAllText(temporary) == "unfinished",
                "CNF keeps the version marker but not temporary payloads when a write is unfinished");
        }

        string oversized = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(autosave)!, "v18446744073709551616")).FullName;
        File.WriteAllText(Path.Combine(oversized, "0"), "ignored");
        string overflow = Write("overflow.zip");
        using var exported = System.IO.Compression.ZipFile.OpenRead(overflow);
        check(LauncherSaves.ReadCnfChoices(player).Slots.Single().Slot.Version == "v0" &&
            LauncherSaves.InspectBackup(overflow) is { Status: "cnf", SlotCount: 1 } &&
            exported.Entries.All(e => !e.FullName.StartsWith(Entry(oversized) + "/", StringComparison.Ordinal)),
            "CNF scan and archive both ignore version numbers beyond UInt64 without losing valid progress");

        var access = new SaveAccess(new LauncherPortOperation(), () => settings);
        string fresh = Path.Combine(root, "fresh", "GameSave", "000900002C4E0001");
        LauncherSaves.CnfTestRoot.Value = fresh;
        string one = Path.Combine(root, "one.zip");
        string all = Path.Combine(root, "all.zip");
        Task<SaveOperationResult> Restore(string archive, Func<bool>? current = null,
            CancellationToken ct = default, LauncherSaves.BackupInfo? confirmed = null) =>
            LauncherSaves.RestoreBackupAsync(access, settings, archive, null, null, ct, current,
                confirmed: confirmed ?? LauncherSaves.InspectBackup(archive));
        string Native(string path) => Path.Combine(fresh, Path.GetRelativePath(player, path));
        var restored = await Restore(history);
        check(restored.Ok && Directory.Exists(Native(empty)) && Directory.Exists(Native(pending)) &&
            LauncherSaves.ReadCnfChoices(fresh).Slots.Single().Slot.IsAutosave,
            $"CNF restores empty latest markers without reviving history on a blank machine {restored.Error}");
        LauncherSaves.CnfTestRoot.Value = fresh = Path.Combine(root, "new", "GameSave", "000900002C4E0001");
        restored = await Restore(all);
        check(restored.Ok && restored.Imported == 3 && File.Exists(Native(Path.Combine(saved, "1"))) &&
            LauncherSaves.ReadCnfChoices(fresh).Slots.Count == 3, $"CNF restores all service namespaces {restored.Error}");
        string payload = Native(Path.Combine(saved, "1"));
        string system = Path.Combine(Path.GetDirectoryName(Native(chosen.Dir))!, "settings.bin");
        File.WriteAllText(system, "untouched");
        File.WriteAllBytes(payload, [9, 8, 7]);
        restored = await Restore(one);
        check(restored.Ok && restored.Replaced == 1 && File.ReadAllBytes(payload)[0] == 1 &&
            File.ReadAllText(system) == "untouched" && File.Exists(Native(Path.Combine(autosave, "0"))) &&
            LauncherSaves.InspectBackup(restored.File).SlotCount == 3, $"CNF backs up before replacing one slot {restored.Error}");
        string safety = restored.File;
        check((await Restore(safety)).Ok && File.ReadAllBytes(payload)[0] == 9,
            "CNF pre-restore backup contains the replaced native bytes");
        var rollback = await Restore(one, () => File.ReadAllBytes(payload)[0] == 9);
        check(!rollback.Ok && File.ReadAllBytes(payload)[0] == 9,
            "CNF revoking consent after replacement rolls the original container back");
        using var cancel = new CancellationTokenSource();
        var cancelled = await Restore(one, () =>
        {
            if (File.ReadAllBytes(payload)[0] == 1) cancel.Cancel();
            return true;
        }, cancel.Token);
        check(!cancelled.Ok && File.ReadAllBytes(payload)[0] == 9, "CNF cancellation rolls back the last move");
        check(!(await Restore(one, confirmed: LauncherSaves.InspectBackup(all))).Ok &&
            File.ReadAllBytes(payload)[0] == 9, "CNF refuses stale archive confirmation");
        string corrupt = Path.Combine(root, "broken-native.zip");
        File.Copy(one, corrupt);
        using (var edit = System.IO.Compression.ZipFile.Open(corrupt, System.IO.Compression.ZipArchiveMode.Update))
            edit.GetEntry(Entry(earlier) + "/1")!.Delete();
        check(LauncherSaves.InspectBackup(corrupt).Status == "invalid_zip" && !(await Restore(corrupt)).Ok &&
            File.ReadAllBytes(payload)[0] == 9, "CNF validates old manifests too, before replacing any slot");
        string mixed = Path.Combine(root, "mixed-native.zip");
        File.Copy(one, mixed);
        using (var edit = System.IO.Compression.ZipFile.Open(mixed, System.IO.Compression.ZipArchiveMode.Update))
            edit.CreateEntry($"1/other/{LauncherSaves.SaveFolderSlotId(1)}/v1/0");
        check(LauncherSaves.InspectBackup(mixed).Status == "invalid_zip" && !(await Restore(mixed)).Ok &&
            File.ReadAllBytes(payload)[0] == 9, "CNF rejects mixed native and legacy ZIP entries");
        string changed = Path.Combine(root, "changed-native.zip");
        File.Copy(one, changed);
        var before = LauncherSaves.InspectBackup(changed);
        using (var edit = System.IO.Compression.ZipFile.Open(changed, System.IO.Compression.ZipArchiveMode.Update))
        using (var blob = edit.GetEntry(Entry(saved) + "/1")!.Open())
            blob.WriteByte(6);
        check(LauncherSaves.InspectBackup(changed) is { Status: "cnf", SlotCount: 1 } &&
            (await Restore(changed, confirmed: before)).FailureOperation == "SaveChanged" &&
            File.ReadAllBytes(payload)[0] == 9, "CNF rejects a same-size payload changed after confirmation");
        var backupRoot = settings.Saves.BackupDir;
        settings.Saves.BackupDir = fresh;
        check((await Restore(one)).FailureOperation == "SaveBackup" && File.ReadAllBytes(payload)[0] == 9,
            "CNF backup path overlap blocks the replacement before the original moves");
        settings.Saves.BackupDir = backupRoot;
        LauncherSaves.CnfTestRoot.Value = fresh = Path.Combine(root, "mapped", "GameSave", "000900002C4E0001");
        string service = Directory.CreateDirectory(Path.Combine(fresh, "scid-local")).FullName;
        string mapped = Path.Combine(service, Path.GetFileName(chosen.Dir), "v10", "1");
        check((await Restore(one)).Ok && File.Exists(mapped), "CNF maps a foreign SCID onto a unique local service");
        string damaged = Directory.CreateDirectory(Path.Combine(service, LauncherSaves.SaveFolderSlotId(2)[9..], "v1")).FullName;
        File.WriteAllText(Path.Combine(damaged, "0"), "incomplete");
        var scope = WorkshopSaveScope.Capture(settings);
        var healthy = scope.CloudSlots().Single();
        byte[] rescued = LauncherSaves.PackCloudSave(access, settings, scope, healthy, default);
        using (var upload = new System.IO.Compression.ZipArchive(new MemoryStream(rescued)))
            check(upload.Entries.Count == 3 && upload.Entries.All(e => e.FullName.Contains("/v10/")) &&
                LauncherSaves.CnfCloudSlots(fresh, default) == null,
                "CNF manual rescue uploads only the healthy current version and refuses a partial automatic baseline");
        bool blocked = false;
        try { _ = LauncherSaves.CnfTarget(fresh, healthy, default); }
        catch (InvalidDataException) { blocked = true; }
        check(blocked, "CNF manual rescue does not relax cloud destination checks");
        Directory.CreateDirectory(Path.Combine(fresh, "scid-another"));
        File.WriteAllBytes(mapped, [4]);
        check(!(await Restore(one)).Ok && File.ReadAllBytes(mapped)[0] == 4 &&
            LauncherSaves.CnfCloudSlots(fresh, default) == null,
            "CNF rejects ambiguous foreign service mapping and ambiguous cloud scopes");
        LauncherSaves.CnfTestRoot.Value = fresh = Path.Combine(root, "deleted", "GameSave", "000900002C4E0001");
        check((await Restore(one)).Ok, "CNF prepares the isolated deletion fixture");
        Directory.CreateDirectory(Native(empty));
        string relative = Path.GetRelativePath(player, chosen.Dir);
        string deleted = LauncherSaves.CnfDestinationFingerprint(fresh, relative, default);
        var tombstone = LauncherSaves.Backup(settings, fresh);
        check(deleted.Length > 0 && tombstone.Ok && LauncherSaves.InspectBackup(tombstone.File) is { Status: "cnf", SlotCount: 0 } &&
            LauncherSaves.CnfTarget(fresh, chosen, default).Existing == null,
            "CNF empty latest versions have no active progress but retain a restorable historical backup");
        Directory.CreateDirectory(Path.Combine(Native(chosen.Dir), "v12"));
        check(LauncherSaves.CnfDestinationFingerprint(fresh, relative, default) != deleted,
            "CNF another empty version invalidates a deleted-slot confirmation");
        var afterDelete = await Restore(one);
        check(afterDelete.Ok && LauncherSaves.InspectBackup(afterDelete.File).SlotCount == 0 &&
            LauncherSaves.ReadCnfChoices(fresh).Slots.Single().Slot.Version == "v10",
            "CNF backs up an all-deleted profile before restoring a live slot");
    }

    private static void CheckCloudSeparators(Action<bool, string> check)
    {
        foreach (var (repo, key, subdir) in new[]
        {
            ("ByBogdy/victory-bogdy", "BOGDY_DATA_DIR", "data"),
            ("RedLightDOWN/VIvidia", "VICTORY_DATA_DIR", "data"),
            ("DKSus17/Suspect", "SUSPECT_DATA_DIR", "data"),
            ("SavageCore/EngineHook", "ENGINEHOOK_HOME", "enginehook"),
        })
        {
            var settings = new LauncherSettings { Ui = { SelectedRepo = repo } };
            string declared = LauncherPaths.DataDir + "/" + subdir;
            var plan = new LaunchPlan { Env = { [key] = declared } };
            string managed = LauncherSaves.ResolveSavesDirFor(settings, repo);
            check(CloudSaveRun.Capture(settings, repo, plan, default)?.Scope.Root == managed &&
                plan.Env[key] == declared, $"{repo} accepts catalog separators without changing the launch plan");
            plan.Env[key] = declared + "-other";
            check(CloudSaveRun.Capture(settings, repo, plan, default) is null,
                $"{repo} still rejects a different cloud destination");
            plan.Env[key] = declared;
            var previous = LauncherSaves.CnfTestRoot.Value;
            try
            {
                LauncherSaves.CnfTestRoot.Value = managed;
                check(CloudSaveRun.Capture(settings, repo, plan, default) is null,
                    $"{repo} cannot treat the native cloud root as ordinary by changing separators");
            }
            finally { LauncherSaves.CnfTestRoot.Value = previous; }
        }
    }

    private static async Task CheckProfileAsync(Action<bool, string> check)
    {
        int id = Random.Shared.Next(100000000, int.MaxValue);
        string home = LauncherSaves.ProfileHome(LauncherSaves.ProfilesDir, id);
        if (Path.Exists(home)) throw new IOException("A fresh profile is required.");
        string profile = LauncherSaves.ProfileSaves(home);
        Directory.CreateDirectory(profile);
        try
        {
            foreach (var (repo, exe, key) in new[]
            {
                ("EternalEXE/coroq", "coroq-engine.exe", "COROQ_DATA_DIR"),
                ("ByBogdy/victory-bogdy", "victory-amd.exe", "BOGDY_DATA_DIR"),
                ("Beer-XOF/Beer", "beer.exe", "BEER_DATA_DIR"),
                ("ka1qux/clancy-larp", "clancy.exe", "CLANCY_DATA_DIR"),
                ("gamingwithhomie/larp", "larp.exe", "LARP_DATA_DIR"),
            })
            {
                string initial = LauncherSaves.UsesDirectDataDir(repo) ? LauncherPaths.DataDir : Path.Combine(LauncherPaths.DataDir, "data");
                var plan = new LaunchPlan { Exe = exe, Env = { [key] = initial } };
                var settings = new LauncherSettings { Ui = { SelectedRepo = repo } };
                var baseline = CloudSaveRun.Capture(settings, repo, plan, default);
                check(baseline?.Scope.Root == Path.Combine(initial, "7952987A", "saves"),
                    $"{exe} initial save and cloud roots agree");
                settings.Saves.Profile = id;
                var routed = await LaunchSavePreparation.ApplyAsync(settings, repo, plan.Env, exe,
                    () => throw new Exception(), _ => throw new Exception(), () => true, default);
                check(routed == default && plan.Env[key] == Path.Combine(home, "data") &&
                    LauncherSaves.ResolveSavesDirFor(settings, repo) == profile &&
                    LauncherSaves.ResolveRuntimeSavesDir(plan.Env, LauncherPaths.DataDir) == profile &&
                    !baseline!.Matches(settings) && CloudSaveRun.Capture(settings, repo, plan, default)?.Scope.Root == profile,
                    $"{exe} profile switch binds the runtime, preview and cloud baseline to the same data folder");
            }
        }
        finally
        {
            Directory.Delete(profile);
            Directory.Delete(Path.GetDirectoryName(profile)!);
            Directory.Delete(Path.Combine(home, "data"));
            Directory.Delete(home);
        }
    }
}
