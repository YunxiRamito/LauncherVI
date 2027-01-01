using System.IO.Compression;
using LauncherVI.Engine;
using LauncherVI.Mcp;

namespace LauncherVI.Mcp
{
    internal static class McpToolHelpers
    {
        internal static bool Running;
        internal static Action? OnCheck;
        internal static (bool Running, object? Processes) DetectRunningGameProcesses(LauncherSettings settings)
        {
            OnCheck?.Invoke();
            return (Running, null);
        }
    }
}

internal static class SaveFolderChecks
{
    internal static async Task Run(string root, Action<bool, string> check, Func<string, string, string, string> fixture)
    {
        string scratch = Path.Combine(root, "folder-checks");
        string input = Path.Combine(scratch, "incoming");
        string source = Path.Combine(input, "larp", "7952987A", "saves");
        string other = Path.Combine(input, "unpacked");
        const string first = "SARC0000~abcdef0123456789";
        const string second = "SARC0015~1111111111111111";
        string blob = fixture(source, first, "old revision");
        string firstDir = Directory.GetParent(blob)!.Parent!.FullName;
        string latest = Directory.CreateDirectory(Path.Combine(firstDir, "v10")).FullName;
        File.WriteAllText(Path.Combine(latest, "0"), "current");
        const string progress = "测试任务 (42.5%)";
        File.WriteAllBytes(Path.Combine(latest, "1"), [.. new byte[0x24], .. System.Text.Encoding.Unicode.GetBytes(progress + "\0ignored")]);
        byte[] name = System.Text.Encoding.UTF8.GetBytes(first);
        File.WriteAllBytes(Path.Combine(latest, "manifest"), [.. BitConverter.GetBytes(name.Length), .. name]);
        string player = fixture(source, "Player~2222222222222222", "ignore");
        fixture(source, "SettingsProfileSettings~2222222222222222", "ignore");
        fixture(source, second, "auto");
        fixture(source, first + ".rollback-" + Guid.NewGuid().ToString("N"), "rollback");
        fixture(source, "SARC0009~1111111111111111", "");
        fixture(other, first, "different");
        string nested = Path.Combine(firstDir, "7952987A", "saves");
        fixture(nested, second, "do not copy");
        fixture(Path.Combine(input, "1", "2", "3", "4", "5", "6"), first, "too deep");

        var scans = LauncherSaves.ScanSaveFolders(input);
        check(scans.Count == 2 && scans.Single(s => s.Root == source).Slots.Count == 2,
            "bounded scan finds real and unpacked roots, ignoring empty, nested and too-deep saves");
        var single = LauncherSaves.ScanSaveFolders(latest).Single();
        var slot = single.Slots.Single();
        check(slot.CleanTitle == progress && LauncherSaves.ListSlotsReadOnly(source).Single(s => s.Id == first).CleanTitle == progress,
            "scan and listing prefer the game progress at 0x24 over the raw manifest ID");
        check(new SaveSlot { Id = first, Title = first }.CleanTitle == "" &&
              new SaveSlot { Id = first, Title = "SARC0000" }.CleanTitle == "" &&
              LauncherSaves.ListSlotsReadOnly(other).Single().CleanTitle == "",
            "missing title and technical manifest names never masquerade as progress");
        foreach (string prefix in new[] { "【自动保存】", "（自動保存）", "[Auto Save]", "(オートセーブ)" })
        {
            var auto = new SaveSlot { Id = second, Title = prefix + progress };
            check(auto.IsAutosave && auto.CleanTitle == progress, $"retain progress without repeated {prefix}");
        }
        check(slot.Id == first && slot.Version == "v10" && single.Root == source &&
            LauncherSaves.ScanSaveFolders(firstDir).Single().Slots.Single().Id == first,
            "a slot or version limits selection to that slot and uses highest numeric version");
        check(LauncherSaves.ScanSaveFolders(Path.GetDirectoryName(player)!).Single().Slots.Count == 2 &&
            LauncherSaves.ScanSaveFolders(Directory.GetParent(firstDir)!.FullName).Single().Root == source,
            "Player version and user resolve to all sibling slots");
        check(LauncherSaves.ScanSaveFolders(nested).Count == 0 &&
            LauncherSaves.ScanSaveFolders(Path.GetPathRoot(root)!).Count == 0,
            "nested imports and volume roots are excluded even when explicitly selected");
        var all = LauncherSaves.ListSlotsReadOnly(source);
        check(all.Count == 2 && Directory.EnumerateDirectories(Directory.GetParent(firstDir)!.FullName, "*.rollback-*").Any(),
            "read-only listing never recovers or deletes a rollback");
        var a = new SaveFolderSelection(source, slot, false)
        {
            ConfirmedSourceHash = LauncherSaves.SaveFolderSlotFingerprint(slot), ConfirmedDestinationHash = "",
        };
        var b = new SaveFolderSelection(source, all.Single(s => s.Id == second), false);
        var duplicate = new SaveFolderSelection(other, LauncherSaves.ListSlotsReadOnly(other).Single(), false);
        var settings = new LauncherSettings();
        settings.Saves.BackupDir = Path.Combine(scratch, "backups");
        string target = Directory.CreateDirectory(Path.Combine(scratch, "out", "saves")).FullName;
        string custom = Directory.CreateDirectory(Path.Combine(scratch, "custom")).FullName;
        check(LauncherSaves.IsValidSaveTarget(target, LauncherRuntime.Settings) && !LauncherSaves.IsValidSaveTarget(custom, LauncherRuntime.Settings) &&
            !LauncherSaves.IsValidSaveTarget(latest, LauncherRuntime.Settings) && !LauncherSaves.IsValidSaveTarget(nested, LauncherRuntime.Settings),
            "only valid progress, empty saves or explicitly configured empty folder are targets");
        LauncherRuntime.Settings.Saves.Dir = custom;
        check(LauncherSaves.IsValidSaveTarget(custom, LauncherRuntime.Settings), "configured empty target is supported");
        LauncherRuntime.Settings.Saves.Dir = "";
        string fresh = Path.Combine(LauncherPaths.DataDir, "data", "7952987A", "saves");
        check(LauncherSaves.IsValidSaveTarget(fresh, settings) && !Directory.Exists(fresh) &&
            !LauncherSaves.IsValidSaveTarget(Path.Combine(scratch, "missing", "saves"), settings),
            "preview permits a missing launcher-owned title root without creating it");
        check((await LauncherSaves.ImportSaveFoldersAsync(new SaveAccess(LauncherRuntime.PortOperation, () => LauncherRuntime.Settings), settings, fresh, [a])).Ok &&
            LauncherSaves.ListSlotsReadOnly(fresh).Count == 1,
            "confirmed first import creates a launcher-owned title root");
        // The same process later tests switching to a port whose saves directory is still missing.
        Directory.Move(fresh, Path.Combine(scratch, "first-import"));
        Task<SaveOperationResult> Import(params SaveFolderSelection[] selected) =>
            LauncherSaves.ImportSaveFoldersAsync(new SaveAccess(LauncherRuntime.PortOperation, () => LauncherRuntime.Settings), settings, target, selected);
        check(!(await Import(a, duplicate)).Ok && !(await Import(a with { Root = other })).Ok &&
            !(await LauncherSaves.ImportSaveFoldersAsync(new SaveAccess(LauncherRuntime.PortOperation, () => LauncherRuntime.Settings), settings, source, [a])).Ok &&
            !(await LauncherSaves.ImportSaveFoldersAsync(new SaveAccess(LauncherRuntime.PortOperation, () => LauncherRuntime.Settings), settings, Directory.CreateDirectory(Path.Combine(source, "saves")).FullName, [a])).Ok,
            "duplicate relative paths, forged roots, same-root and overlapping copies fail before writes");
        using (LauncherRuntime.PortOperation.TryEnter())
            check((await Import(a)).FailureOperation == "SaveBusy", "launch or local mutation prevents import");
        McpToolHelpers.Running = true;
        check((await Import(a)).FailureOperation == "SaveBusy", "running game prevents import");
        McpToolHelpers.Running = false;

        using (var held = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("pwsh")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true,
            ArgumentList = { "-NoProfile", "-Command",
                @"$lock = [Threading.Mutex]::new($true,'Local\LauncherVI.SaveFolderImport'); " +
                "[Console]::WriteLine('ready'); [Console]::ReadLine() | Out-Null; $lock.ReleaseMutex()" },
        })!)
        {
            try
            {
                check(await held.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)) == "ready" &&
                    (await Import(a)).FailureOperation == "SaveBusy", "second process cannot enter another import");
            }
            finally
            {
                held.StandardInput.Close();
                await held.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            }
        }

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        try { LauncherSaves.ScanSaveFolders(input, cancelled.Token); throw new Exception("scan ignored cancellation"); }
        catch (OperationCanceledException) { }
        try { await LauncherSaves.ImportSaveFoldersAsync(new SaveAccess(LauncherRuntime.PortOperation, () => LauncherRuntime.Settings), settings, target, [a], cancelled.Token); throw new Exception("import ignored cancellation"); }
        catch (OperationCanceledException) { }
        File.WriteAllText(blob, "new revision");
        check((await Import(a)).FailureOperation == "SaveChanged" && !Directory.EnumerateFileSystemEntries(target).Any(),
            "cancel and stale old-version fingerprint leave empty target untouched");
        File.WriteAllText(blob, "old revision");

        using var midFlight = new CancellationTokenSource();
        int attempts = 0;
        McpToolHelpers.OnCheck = () => { if (++attempts == 2) midFlight.Cancel(); };
        try { await LauncherSaves.ImportSaveFoldersAsync(new SaveAccess(LauncherRuntime.PortOperation, () => LauncherRuntime.Settings), settings, target, [a], midFlight.Token); throw new Exception("ignored cancellation"); }
        catch (OperationCanceledException) { }
        finally { McpToolHelpers.OnCheck = null; }
        check(!Directory.EnumerateFileSystemEntries(target).Any(), "cancellation after staging cleans up and does not commit");

        string link = Path.Combine(input, "junction");
        try
        {
            // Creating a junction on NTFS needs no developer-mode symlink privilege.
            var info = new System.Diagnostics.ProcessStartInfo("pwsh")
            {
                UseShellExecute = false, CreateNoWindow = true,
                ArgumentList = { "-NoProfile", "-Command",
                    "New-Item -ItemType Junction -Path $env:TEST_LINK -Target $env:TEST_SOURCE -ErrorAction Stop | Out-Null" },
                Environment = { ["TEST_LINK"] = link, ["TEST_SOURCE"] = source },
            };
            using var process = System.Diagnostics.Process.Start(info)!;
            process.WaitForExit();
            if (process.ExitCode != 0) throw new IOException("Failed to construct test junction.");
            check(LauncherSaves.ScanSaveFolders(link).Count == 0 &&
                LauncherSaves.ScanSaveFolders(Path.Combine(link, Path.GetRelativePath(source, latest))).Count == 0 &&
                LauncherSaves.ScanSaveFolders(input).Count == 2, "links are rejected on input, descent and ascent");
            check(LauncherSaves.OccupiedManualSlots(link).All(v => v), "a linked root never advertises free slots");
        }
        finally { if (Directory.Exists(link)) Directory.Delete(link); }

        // Introduce an external destination after preflight. The second commit
        // must preserve that directory and unwind the already committed first slot.
        int checks = 0;
        string autoTarget = Path.Combine(target, slot.Provider, slot.User, second);
        McpToolHelpers.OnCheck = () => { if (++checks == 2) Directory.CreateDirectory(autoTarget); };
        var failed = await Import(a, b);
        McpToolHelpers.OnCheck = null;
        string firstTarget = Path.Combine(target, slot.Provider, slot.User, slot.Id);
        check(!failed.Ok && !Directory.Exists(firstTarget) && Directory.Exists(autoTarget) &&
            !Directory.EnumerateDirectories(target, ".vi-save-*").Any(), "later conflict rolls back prior write and cleans staging");
        Directory.Delete(autoTarget);
        Directory.Delete(Path.GetDirectoryName(autoTarget)!);
        Directory.Delete(Path.GetDirectoryName(Path.GetDirectoryName(autoTarget)!)!);

        string firstStage = Directory.CreateDirectory(Path.Combine(target, $".vi-save-{Guid.NewGuid():N}")).FullName;
        check(LauncherSaves.IsValidSaveTarget(target, settings) && Directory.Exists(firstStage),
            "a read-only check accepts an otherwise empty target without removing staging");
        var imported = await Import(a, b);
        check(imported.Ok && !Directory.Exists(firstStage), "first import cleans only empty staging");
        check(imported.Ok && imported.Imported == 2 && imported.Replaced == 0 && imported.File.Length == 0 &&
            Directory.GetDirectories(Path.GetDirectoryName(firstTarget)!).Length == 2 &&
            File.ReadAllText(Path.Combine(firstTarget, "v1", "0")) == "old revision" &&
            File.ReadAllText(Path.Combine(firstTarget, "v10", "0")) == "current" &&
            !Directory.Exists(Path.Combine(firstTarget, "7952987A")),
            "empty import preserves provider/user, real versions, excludes profiles and nested corruption");
        check((await Import(a)).FailureOperation == "SaveChanged" &&
            (await Import(duplicate)) is { Ok: true, Imported: 0 } && !Directory.Exists(settings.Saves.BackupDir),
            "new conflicts require reconfirmation, skipped conflicts create no backups");
        var replace = duplicate with
        {
            Replace = true, ConfirmedDestinationHash = LauncherSaves.SaveFolderSlotFingerprint(imported.Slots.Single(s => s.Id == first)),
        };
        check(!(await Import(replace with { ConfirmedDestinationHash = "stale" })).Ok, "stale target confirmation cannot overwrite");
        check((await Import(replace with { ConfirmedSourceHash = "stale" })).FailureOperation == "SaveChanged" &&
            !Directory.Exists(settings.Saves.BackupDir), "stale source confirmation cannot prune backups");
        File.WriteAllText(settings.Saves.BackupDir, "blocked");
        check(!(await Import(replace)).Ok && Directory.Exists(Path.Combine(firstTarget, "v10")), "failed backup prevents replacement");
        File.Delete(settings.Saves.BackupDir);
        var replaced = await Import(replace);
        check(replaced.Ok && replaced.Imported == 1 && replaced.Replaced == 1 && File.Exists(replaced.File) &&
            LauncherSaves.InspectBackup(replaced.File).SlotCount == 2 &&
            File.ReadAllText(Path.Combine(firstTarget, "v1", "0")) == "different" &&
            File.ReadAllText(Path.Combine(autoTarget, "v1", "0")) == "auto",
            "replace backs up existing root, counts actual writes and preserves unselected saves");
        await MappedSlots(scratch, check);
        await CheckSaveZipAsync(scratch, check);
    }

    private static async Task CheckSaveZipAsync(string scratch, Action<bool, string> check)
    {
        string zip = Path.Combine(scratch, "dated.ZIP");
        string target = Path.Combine(scratch, "restored");
        string preview = Path.Combine(scratch, "zip-preview");
        var settings = new LauncherSettings();
        settings.Saves.BackupDir = Path.Combine(scratch, "zip-backups");
        var newest = new DateTime(2021, 2, 1, 12, 0, 0, DateTimeKind.Local);
        var oldest = newest.AddDays(-3);
        string first = LauncherSaves.SaveFolderSlotId(0), second = LauncherSaves.SaveFolderSlotId(1);
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
        {
            // Write the newest first so using extraction time would invert the ordering.
            foreach (var (id, date) in new[] { (second, newest), (first, oldest) })
            {
                var entry = archive.CreateEntry($"0009000000000001/test-user/{id}/v1/0", CompressionLevel.NoCompression);
                entry.LastWriteTime = date;
                using var payload = entry.Open();
                payload.Write(id == first ? "earlier-save"u8 : "recent-save"u8);
            }
        }
        bool CorrectTimes(IReadOnlyList<SaveSlot> slots) => slots.Count == 2 &&
            slots[0].Id == second && slots[1].Id == first &&
            (slots[0].Modified - newest.ToUniversalTime()).Duration() <= TimeSpan.FromSeconds(2) &&
            (slots[1].Modified - oldest.ToUniversalTime()).Duration() <= TimeSpan.FromSeconds(2);
        await LauncherSaves.ExtractSaveArchiveAsync(zip, preview, default);
        check(CorrectTimes(LauncherSaves.ScanSaveFolders(preview).Single().Slots),
            "save ZIP preview preserves original timestamps and order");
        var restored = await LauncherSaves.RestoreBackupAsync(new SaveAccess(LauncherRuntime.PortOperation, () => LauncherRuntime.Settings), settings, zip, target, null, default);
        check(restored.Ok && CorrectTimes(restored.Slots), "full restore preserves original timestamps and order");

        byte[] damaged = File.ReadAllBytes(zip);
        damaged[damaged.AsSpan().IndexOf("recent-save"u8)] ^= 1;
        File.WriteAllBytes(zip, damaged);
        bool rejected = false;
        try { await LauncherSaves.ExtractSaveArchiveAsync(zip, Path.Combine(scratch, "bad-preview"), default); }
        catch (InvalidDataException) { rejected = true; }
        check(rejected, "same-length ZIP corruption stops the slot picker before scanning");
        var imported = await LauncherSaves.ImportArchiveAsync(settings, zip, target, null, default);
        check(!imported.Ok && !Directory.Exists(settings.Saves.BackupDir) &&
            File.ReadAllText(Path.Combine(restored.Slots[0].Dir, "v1", "0")) == "recent-save",
            "damaged archive cannot replace a save or rotate backups during import");
    }

    private static async Task MappedSlots(string scratch, Action<bool, string> check)
    {
        string path = Path.Combine(scratch, "numbered");
        string source = Path.Combine(path, "downloaded");
        string target = Path.Combine(path, "saves");
        const string auto = "SARC0015~f3ad35e1a05a7da0";
        const string zero = "SARC0000~f3a9b4e1a0576c96";
        const string one = "SARC0001~f3a9b5e1a0576e49";
        check(LauncherSaves.SaveFolderSlotId(0) == zero && LauncherSaves.SaveFolderSlotId(1) == one &&
            LauncherSaves.SaveFolderSlotId(15) == auto, "real LARP FNV-1a container ids");
        static string Make(string root, string user, string id, string version, string display, string payload)
        {
            string dir = Directory.CreateDirectory(Path.Combine(root, "0009000000000001", user, id, version)).FullName;
            File.WriteAllText(Path.Combine(dir, "0"), payload);
            File.WriteAllBytes(Path.Combine(dir, "1"), [.. new byte[0x24], .. System.Text.Encoding.Unicode.GetBytes("[Auto Save] Progress\0")]);
            File.WriteAllBytes(Path.Combine(dir, "blobs"), [2, 0, 0, 0]);
            using var writer = new BinaryWriter(File.Create(Path.Combine(dir, "manifest")));
            foreach (string text in new[] { id[..8], display, "Save Game Data", "Save Game Header" })
            {
                var bytes = System.Text.Encoding.UTF8.GetBytes(text);
                writer.Write(bytes.Length);
                writer.Write(bytes);
            }
            return dir;
        }
        string first = Make(source, "remote", auto, "v1", "SARC0015", "ASAV 0015 old");
        string latest = Make(source, "remote", auto, "v4", "进度名", "ASAV 0015 latest");
        string existing = Make(target, "local", zero, "v3", "Local", "existing");
        string profile = Directory.GetParent(existing)!.Parent!.FullName;
        string sourceManifest = Path.Combine(latest, "manifest");
        var from = LauncherSaves.ListSlotsReadOnly(source).Single();
        var into = LauncherSaves.ListSlotsReadOnly(target);
        string fingerprint = LauncherSaves.SaveFolderSlotFingerprint(from);
        var settings = new LauncherSettings();
        settings.Saves.BackupDir = Path.Combine(path, "backups");
        settings.Saves.KeepBackups = 1;
        var mappings = LauncherSaves.MapSaveFolderSlots(target, from, into);
        var free = mappings[1];
        check(mappings.Count == 15 && mappings[0].Existing is not null && mappings[0].DestinationHash.Length == 64 &&
            !free.Blocked && free.Existing is null && free.Id == one && free.User == "local" && free.DestinationHash == "",
            "cross-profile source uses the sole target profile and detects occupied slots");
        check(LauncherSaves.RecommendSaveFolderSlot(target, from, into) == 1 &&
            LauncherSaves.RecommendSaveFolderSlot(target, from, into, [1, 2]) == 3 &&
            LauncherSaves.RecommendSaveFolderSlot(target, from, into, Enumerable.Range(0, 15)) is null,
            "lowest free manual number wins, reservations and full destination respected");
        check(LauncherSaves.MapSaveFolderSlot(target, from, -1, into).Blocked &&
            LauncherSaves.MapSaveFolderSlot(target, from, 15, into).Blocked &&
            LauncherSaves.MapSaveFolderSlot(target, from, 16, into).Blocked, "automatic and invalid manual destinations forbidden");
        SaveFolderSelection Select(int n, bool replace = false) => new(source, from, replace)
        {
            TargetSlot = n, ConfirmedRelativePath = mappings[n].RelativePath, ConfirmedSourceHash = fingerprint,
            ConfirmedDestinationHash = mappings[n].DestinationHash,
        };
        Task<SaveOperationResult> Import(params SaveFolderSelection[] selected) =>
            LauncherSaves.ImportSaveFoldersAsync(new SaveAccess(LauncherRuntime.PortOperation, () => LauncherRuntime.Settings), settings, target, selected);
        check((await Import(Select(0))) is { Ok: true, Imported: 0 } && !(await Import(Select(1), Select(1))).Ok &&
            !(await Import(Select(1) with { TargetSlot = 15 })).Ok && !(await Import(Select(1) with { ConfirmedRelativePath = null })).Ok &&
            File.ReadAllText(Path.Combine(existing, "0")) == "existing" && !Directory.Exists(settings.Saves.BackupDir),
            "manual import cannot overwrite without approval or replay an approval for another path");
        Directory.CreateDirectory(Path.Combine(profile, "SARC0001"));
        File.WriteAllText(Path.Combine(profile, LauncherSaves.SaveFolderSlotId(2) + ".gone"), "");
        Directory.CreateDirectory(Path.Combine(profile, "SARC0003~1234567890123456"));
        check(LauncherSaves.OccupiedManualSlots(target).SequenceEqual(Enumerable.Range(0, 15).Select(n => n <= 3)),
            "slot picker counts live, bare, tombstoned and damaged slots without interpreting them as empty");
        check(LauncherSaves.RecommendSaveFolderSlot(target, from, into) == 4 &&
            !(await Import(Select(1))).Ok, "bare, tombstoned, and noncanonical slot names occupy their numbers");
        Directory.Delete(Path.Combine(profile, "SARC0001"));

        string oldManifest = Path.Combine(first, "manifest");
        byte[] older = File.ReadAllBytes(oldManifest);
        File.Delete(oldManifest);
        check(LauncherSaves.InvalidImportSource(from, default) == Path.Combine(auto, "v1"),
            "preview identifies an incomplete old version before choosing a destination");
        File.WriteAllBytes(oldManifest, older);
        check(LauncherSaves.InvalidImportSource(from, default) is null, "complete versions remain selectable");
        byte[] original = File.ReadAllBytes(sourceManifest);
        File.WriteAllBytes(sourceManifest, [.. original, 0xfe]);
        check(LauncherSaves.MapSaveFolderSlot(target, from, 1, into).Blocked, "truncated manifest blocks mapping");
        original[11] = (byte)'4';
        File.WriteAllBytes(sourceManifest, original);
        check(LauncherSaves.MapSaveFolderSlot(target, from, 1, into).Blocked, "manifest must agree with source container");
        original[11] = (byte)'5';
        File.WriteAllBytes(sourceManifest, original);
        File.WriteAllBytes(Path.Combine(first, "blobs"), [3, 0, 0, 0]);
        check(LauncherSaves.MapSaveFolderSlot(target, from, 1, into).Blocked, "old versions also require a valid blob count");
        File.Delete(Path.Combine(first, "blobs"));
        check(!LauncherSaves.MapSaveFolderSlot(target, from, 1, into).Blocked, "legacy manifests without a count remain supported");
        File.WriteAllBytes(Path.Combine(first, "blobs"), [2, 0, 0, 0]);
        string looseSource = Make(Path.Combine(path, "loose"), "wrapper", auto, "v1", "Test", "loose");
        string stage = Directory.CreateDirectory(Path.Combine(path, "staged")).FullName;
        var loose = LauncherSaves.StageLooseSaveFolder(Directory.GetParent(looseSource)!.Parent!.Parent!.FullName, target, stage);
        check(loose?.Slots.Single().User == "local" && File.ReadAllText(Path.Combine(looseSource, "0")) == "loose",
            "single loose slot inside a wrapper stages under the correct local profile");
        string vacant = Directory.CreateDirectory(Path.Combine(path, "empty", "saves")).FullName;
        string vacantStage = Directory.CreateDirectory(Path.Combine(path, "vacant-stage")).FullName;
        check(LauncherSaves.StageLooseSaveFolder(looseSource, vacant, vacantStage) is null &&
            LauncherSaves.StageLooseSaveFolder(existing, target, vacant) is null,
            "loose slots need a unique profile and may not overlap the target");

        string inside = Path.Combine(Directory.GetParent(existing)!.FullName, "input.zip");
        File.WriteAllText(inside, "do not remove");
        var overlap = await LauncherSaves.ImportSaveFoldersAsync(new SaveAccess(LauncherRuntime.PortOperation, () => LauncherRuntime.Settings), settings, target, [Select(0, true)], preserveArchive: inside);
        check(!overlap.Ok && overlap.FailureOperation == "SaveArchiveOverlap" && File.ReadAllText(inside) == "do not remove",
            "a selected archive inside the target container cannot be lost on replacement");
        File.Delete(inside);
        string multi = Path.Combine(path, "two-players");
        string selected = Directory.GetParent(Make(multi, "alice", zero, "v1", "A", "alice progress"))!.FullName;
        Make(multi, "alice", "Player~0123456789abcdef", "v1", "A", "alice profile");
        Make(multi, "bob", zero, "v1", "B", "bob progress");
        Make(multi, "bob", "Player~0123456789abcdef", "v1", "B", "bob profile");
        string singleZip = Path.Combine(path, "single.zip");
        check(!LauncherSaves.Export(settings, multi, singleZip, [zero]).Ok && !File.Exists(singleZip),
            "an ambiguous ID alone cannot export both players");
        var singleExport = LauncherSaves.Export(settings, multi, singleZip, [zero], selected);
        check(LauncherSaves.OccupiedManualSlots(multi).All(v => v) &&
            !(await LauncherSaves.CopyToEmptySlotAsync(new SaveAccess(LauncherRuntime.PortOperation, () => LauncherRuntime.Settings), settings, multi, LauncherSaves.ListSlotsReadOnly(multi)[0], 1)).Ok,
            "multiple accounts cannot be assigned a single shared set of empty slots");
        using (var zip = System.IO.Compression.ZipFile.OpenRead(singleZip))
            check(singleExport is { Ok: true, Imported: 1 } && zip.Entries.Count > 0 &&
                zip.Entries.All(entry => entry.FullName.Contains($"/alice/{zero}/")),
                "card export includes only the selected slot, without companion profiles");
        string fullZip = Path.Combine(path, "all-players.zip");
        check(LauncherSaves.Export(settings, multi, fullZip).Ok, "full archive still exports all players");
        using (var zip = System.IO.Compression.ZipFile.OpenRead(fullZip))
            check(zip.Entries.Any(entry => entry.FullName.Contains("/alice/Player~")) &&
                zip.Entries.Any(entry => entry.FullName.Contains("/bob/Player~")),
                "full archive retains both companion profiles");
        check(!LauncherSaves.Export(settings, multi, singleZip, [zero], existing).Ok,
            "a stale selection cannot fall back to an unrelated same-number slot");

        string interrupted = Path.Combine(path, "interrupted", "saves");
        string live = Directory.GetParent(Make(interrupted, "local", zero, "v1", "Old", "recover me"))!.FullName;
        string saved = live + $".rollback-{Guid.NewGuid():N}";
        Directory.Move(live, saved);
        check(LauncherSaves.OccupiedManualSlots(interrupted)[0] && Directory.Exists(saved) && !Directory.Exists(live),
            "a displaced rollback directory occupies its slot and is not recovered during preview");
        CheckReservations(vacant, target, interrupted, check);
        check(!LauncherSaves.ListSlotsReadOnly(interrupted).Any() && !LauncherSaves.ListSlots(interrupted).Any() &&
            Directory.Exists(saved),
            "a read-only listing leaves an interrupted replacement alone");
        using (LauncherRuntime.PortOperation.TryEnter())
            check(LauncherSaves.ListSlots(interrupted, new SaveAccess(LauncherRuntime.PortOperation, () => LauncherRuntime.Settings)).Count == 0 && Directory.Exists(saved),
                "a pending mutation cannot be recovered by a reentrant listing");
        check(LauncherSaves.ListSlots(interrupted, new SaveAccess(LauncherRuntime.PortOperation, () => LauncherRuntime.Settings)).Single().Id == zero && !Directory.Exists(saved) &&
            File.ReadAllText(Path.Combine(live, "v1", "0")) == "recover me",
            "interactive recovery finds a displaced slot under provider/user");
        Directory.CreateDirectory(saved);
        check(LauncherSaves.ListSlots(interrupted, new SaveAccess(LauncherRuntime.PortOperation, () => LauncherRuntime.Settings)).Count == 1 && Directory.Exists(saved),
            "recovery preserves an existing slot and any remaining copy");
        string competing = live + $".rollback-{Guid.NewGuid():N}";
        Directory.Move(live, competing);
        check(LauncherSaves.ListSlots(interrupted, new SaveAccess(LauncherRuntime.PortOperation, () => LauncherRuntime.Settings)).Count == 0 && Directory.Exists(saved) && Directory.Exists(competing),
            "recovery does not guess when two copies exist");
        string pending = Path.Combine(target, $".vi-save-{Guid.NewGuid():N}");
        Directory.CreateDirectory(pending);
        string keep = Path.Combine(pending, "progress");
        File.WriteAllText(keep, "only copy");
        check(LauncherSaves.OccupiedManualSlots(target).All(v => v) &&
            !(await LauncherSaves.CopyToEmptySlotAsync(new SaveAccess(LauncherRuntime.PortOperation, () => LauncherRuntime.Settings), settings, target, into.Single(), 1)).Ok,
            "unrecovered staged data blocks empty-slot allocation and copying");
        check((await Import(Select(1))).FailureOperation == "SaveRecovery" && File.ReadAllText(keep) == "only copy",
            "a nonempty abandoned stage stays intact and reports a recovery action");
        File.Delete(keep);

        string archive = LauncherSaves.Backup(settings, target).File;
        string tombstone = Path.Combine(profile, "SARC0004.gone");
        int steps = 0;
        McpToolHelpers.OnCheck = () => { if (++steps == 2) File.WriteAllText(tombstone, "external"); };
        try
        {
            var failed = await LauncherSaves.ImportSaveFoldersAsync(new SaveAccess(LauncherRuntime.PortOperation, () => LauncherRuntime.Settings), settings, target, [Select(0, true), Select(4)], preserveArchive: archive);
            check(!failed.Ok && File.Exists(archive) && File.ReadAllText(Path.Combine(existing, "0")) == "existing" &&
                File.Exists(tombstone) && File.ReadAllText(tombstone) == "external",
                "late collision rolls back an earlier replacement and protects the archive");
        }
        finally { McpToolHelpers.OnCheck = null; }
        Directory.CreateDirectory(pending);
        var result = await LauncherSaves.ImportSaveFoldersAsync(new SaveAccess(LauncherRuntime.PortOperation, () => LauncherRuntime.Settings), settings, target, [Select(1)], preserveArchive: archive);
        check(result.Ok && !Directory.Exists(pending), "an empty abandoned stage does not block the next import");
        check(result.Ok && result.Imported == 1 && result.Replaced == 0 && File.Exists(archive) && File.Exists(result.File),
            "mapped addition backs up nonempty target without pruning a selected archive");
        var mapped = result.Slots.Single(s => s.Id == one);
        check(!mapped.IsAutosave && mapped.CleanTitle == "Progress" && mapped.User == "local" &&
            !Directory.Exists(Path.Combine(target, from.Provider, "remote")), "number overrides an inherited autosave title");
        foreach (var version in new[] { first, latest })
        {
            string to = Path.Combine(mapped.Dir, Path.GetFileName(version));
            var manifest = LauncherSaves.ReadManifest(Path.Combine(to, "manifest"));
            check(manifest.SequenceEqual(["SARC0001", version == first ? "SARC0001" : "进度名", "Save Game Data", "Save Game Header"]) &&
                new[] { "0", "1" }.All(f => File.ReadAllBytes(Path.Combine(version, f)).SequenceEqual(File.ReadAllBytes(Path.Combine(to, f)))),
                "each version rewrites only container metadata and preserves both payloads");
        }
        check(LauncherSaves.SaveFolderSlotFingerprint(from) == fingerprint, "source files are never edited");
        await CheckEmptySlotCopyAsync(source, target, settings, from, check);
        Directory.CreateDirectory(Path.Combine(target, from.Provider, "another", "Player~1234567890123456"));
        check(LauncherSaves.RecommendSaveFolderSlot(target, from, LauncherSaves.ListSlotsReadOnly(target)) is null &&
            LauncherSaves.StageLooseSaveFolder(looseSource, target, vacantStage) is null,
            "profiles without saved progress still make a loose or mapped destination ambiguous");
        Make(target, "another", one, "v1", "Other", "other");
        check(LauncherSaves.RecommendSaveFolderSlot(target, from, LauncherSaves.ListSlotsReadOnly(target)) is null &&
            !(await Import(Select(0, true))).Ok, "ambiguous target profiles cannot receive a mapped save");
    }

    private static void CheckReservations(string empty, string occupied, string interrupted, Action<bool, string> check)
    {
        check(LauncherSaves.ManualSlotLabel(0) == "01" && LauncherSaves.ManualSlotLabel(14) == "15" &&
              LauncherSaves.ManualSlotLabel(15) == "–" && LauncherSaves.ManualSlotLabel(-1) == "–",
            "display slots 01 to 15 without renumbering automatic or invalid IDs");
        string scope = LauncherSaves.ReservationScope("Port/A", 0, empty);
        check(scope == LauncherSaves.ReservationScope("port/a", 0, empty.ToUpperInvariant() + Path.DirectorySeparatorChar) &&
            scope != LauncherSaves.ReservationScope("Port/B", 0, empty) &&
            scope != LauncherSaves.ReservationScope("Port/A", 1, empty) &&
            scope != LauncherSaves.ReservationScope("Port/A", 0, occupied),
            "reservations ignore case and a trailing separator but remain isolated by port, profile and directory");
        var free = LauncherSaves.OccupiedManualSlots(empty);
        int first = LauncherSaves.ReserveManualSlot(0, 0, true, free);
        int both = LauncherSaves.ReserveManualSlot(first, 14, true, free);
        int last = LauncherSaves.ReserveManualSlot(both, 0, false, free);
        check(first == 1 && both == 0x4001 && last == 0x4000 &&
            LauncherSaves.ReserveManualSlot(last, 14, false, free) == 0 && !Directory.EnumerateFileSystemEntries(empty).Any(),
            "reserving and releasing distinct manual slots never creates files or synthetic game progress");
        var used = LauncherSaves.OccupiedManualSlots(occupied);
        check(LauncherSaves.ReserveManualSlot(both | (1 << 15), 14, true, used) == last,
            "a new game save supersedes its reservation and non-manual mask bits cannot survive");
        static bool Refused(int number, bool[] status)
        {
            try { LauncherSaves.ReserveManualSlot(0, number, true, status); return false; }
            catch (InvalidOperationException) { return true; }
        }
        check(Refused(-1, free) && Refused(15, free) && Refused(0, []) && Refused(0, used) &&
              Refused(0, LauncherSaves.OccupiedManualSlots(interrupted)),
            "invalid, automatic, occupied and rollback slots are never reservable");
    }

    private static async Task CheckEmptySlotCopyAsync(string root, string differentRoot, LauncherSettings settings,
        SaveSlot auto, Action<bool, string> check)
    {
        var missing = Path.Combine(differentRoot, "missing", "saves");
        check(LauncherSaves.OccupiedManualSlots(missing).SequenceEqual(new bool[15]) && !Directory.Exists(missing) &&
            LauncherSaves.OccupiedManualSlots(root).SequenceEqual(new bool[15]),
            "missing saves and auto-only saves expose fifteen manual slots without writing any directories");
        string original = LauncherSaves.SaveFolderSlotFingerprint(auto);
        Task<SaveOperationResult> Copy(int targetSlot) =>
            LauncherSaves.CopyToEmptySlotAsync(new SaveAccess(LauncherRuntime.PortOperation, () => LauncherRuntime.Settings), settings, root, auto, targetSlot);
        check(!(await Copy(15)).Ok && !(await Copy(-1)).Ok &&
            !(await LauncherSaves.CopyToEmptySlotAsync(new SaveAccess(LauncherRuntime.PortOperation, () => LauncherRuntime.Settings), settings, differentRoot, auto, 5)).Ok,
            "copy rejects automatic, negative and cross-root destinations");
        using (LauncherRuntime.PortOperation.TryEnter())
            check((await Copy(0)).FailureOperation == "SaveBusy", "slot copies respect the launcher operation lease");
        McpToolHelpers.Running = true;
        try { check((await Copy(0)).FailureOperation == "SaveBusy", "slot copies refuse an active game"); }
        finally { McpToolHelpers.Running = false; }

        var copy = await Copy(0);
        check(copy is { Ok: true, Imported: 1, Replaced: 0 } && copy.Slots.Count == 2 &&
              LauncherSaves.OccupiedManualSlots(root)[0], "copy can create exactly one slot beside an automatic save");
        var manual = copy.Slots.Single(s => s.SlotNumber == 0);
        foreach (var version in new[] { "v1", "v4" })
        {
            string destination = Path.Combine(manual.Dir, version);
            check(LauncherSaves.ReadManifest(Path.Combine(destination, "manifest")).First() == "SARC0000" &&
                new[] { "0", "1" }.All(name => File.ReadAllBytes(Path.Combine(auto.Dir, version, name))
                    .SequenceEqual(File.ReadAllBytes(Path.Combine(destination, name)))),
                "copy rewrites container metadata but preserves game payloads " + version);
        }
        string manualHash = LauncherSaves.SaveFolderSlotFingerprint(manual);
        check(!(await Copy(0)).Ok && !(await LauncherSaves.CopyToEmptySlotAsync(new SaveAccess(LauncherRuntime.PortOperation, () => LauncherRuntime.Settings), settings, root, manual, 0)).Ok &&
            (await LauncherSaves.CopyToEmptySlotAsync(new SaveAccess(LauncherRuntime.PortOperation, () => LauncherRuntime.Settings), settings, root, manual, 14)).Ok &&
            LauncherSaves.SaveFolderSlotFingerprint(manual) == manualHash &&
            LauncherSaves.SaveFolderSlotFingerprint(auto) == original,
            "a manual slot can be duplicated but existing slots and the original are never replaced");

        string collision = Path.Combine(Directory.GetParent(auto.Dir)!.FullName, LauncherSaves.SaveFolderSlotId(1));
        int checks = 0;
        McpToolHelpers.OnCheck = () => { if (++checks == 2) File.WriteAllText(collision, "external"); };
        try
        {
            check(!(await Copy(1)).Ok && File.ReadAllText(collision) == "external" &&
                !Directory.EnumerateDirectories(root, ".vi-save-*").Any(), "late occupancy prevents publication and staging is cleaned");
        }
        finally { McpToolHelpers.OnCheck = null; }
        checks = 0;
        using var cancel = new CancellationTokenSource();
        McpToolHelpers.OnCheck = () => { if (++checks == 2) cancel.Cancel(); };
        try
        {
            await LauncherSaves.CopyToEmptySlotAsync(new SaveAccess(LauncherRuntime.PortOperation, () => LauncherRuntime.Settings), settings, root, auto, 2, cancel.Token);
            throw new Exception("copy ignored cancellation");
        }
        catch (OperationCanceledException)
        {
            check(!LauncherSaves.OccupiedManualSlots(root)[2] && !Directory.EnumerateDirectories(root, ".vi-save-*").Any(),
                "cancelled copy leaves no slot or staging directory");
        }
        finally { McpToolHelpers.OnCheck = null; }

        checks = 0;
        string older = Path.Combine(auto.Dir, "v1", "0");
        McpToolHelpers.OnCheck = () => { if (++checks == 2) File.WriteAllText(older, "ASAV replaced"); };
        try
        {
            check((await Copy(2)).FailureOperation == "SaveChanged" && !LauncherSaves.OccupiedManualSlots(root)[2] &&
                File.ReadAllText(older) == "ASAV replaced" && !Directory.EnumerateDirectories(root, ".vi-save-*").Any(),
                "a stale old-version payload is detected even if the newest version still matches");
        }
        finally { McpToolHelpers.OnCheck = null; }
    }
}
