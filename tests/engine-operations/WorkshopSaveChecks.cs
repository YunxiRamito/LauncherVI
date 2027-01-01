using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using LauncherVI;
using LauncherVI.Engine;
using LauncherVI.Mcp;

internal static class WorkshopSaveChecks
{
    internal static async Task Run(string root, Action<bool, string> check)
    {
        string path = Path.Combine(root, "workshop-saves");
        string source = Path.Combine(path, "origin", "saves");
        string target = Path.Combine(path, "recipient", "saves");
        var settings = new LauncherSettings();
        settings.Saves.Dir = target;
        settings.Saves.BackupDir = Path.Combine(path, "backups");

        static string Make(string root, string user, int number, int version)
        {
            string id = LauncherSaves.SaveFolderSlotId(number);
            string dir = Directory.CreateDirectory(Path.Combine(root, "0009000000000001", user, id, $"v{version}")).FullName;
            File.WriteAllText(Path.Combine(dir, "0"), $"ASAV data-{version}");
            File.WriteAllBytes(Path.Combine(dir, "1"), [.. new byte[0x24], .. Encoding.Unicode.GetBytes("测试任务 (42.5%)\0")]);
            File.WriteAllBytes(Path.Combine(dir, "blobs"), [2, 0, 0, 0]);
            using var writer = new BinaryWriter(File.Create(Path.Combine(dir, "manifest")));
            foreach (string name in new[] { id[..8], id[..8], "Save Game Data", "Save Game Header" })
            {
                byte[] data = Encoding.UTF8.GetBytes(name);
                writer.Write(data.Length);
                writer.Write(data);
            }
            return dir;
        }

        Make(source, "private-user", 15, 1);
        string current = Make(source, "private-user", 15, 3);
        var slot = LauncherSaves.ListSlotsReadOnly(source).Single();
        byte[] bytes = LauncherSaves.PackWorkshopSave(new SaveAccess(LauncherRuntime.PortOperation, () => LauncherRuntime.Settings), slot, default);
        string hash = Convert.ToHexString(SHA256.HashData(bytes));
        using (var zip = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read))
        {
            check(zip.Entries.Select(e => e.FullName).SequenceEqual(["0", "1", "blobs", "manifest"]) &&
                zip.Entries.All(e => e.Length == e.CompressedLength) &&
                !Encoding.UTF8.GetString(bytes).Contains("private-user"), "flat workshop ZIP contains no profile or unrelated files");
        }
        check(LauncherSaves.PackWorkshopSave(new SaveAccess(LauncherRuntime.PortOperation, () => LauncherRuntime.Settings), slot, default).SequenceEqual(bytes), "repeat exports are byte-identical");
        var owner = new LauncherSettings();
        owner.Saves.Dir = source;
        owner.Ui.SelectedRepo = "first-port";
        var scope = WorkshopSaveScope.Capture(owner);
        string manual = Make(source, "private-user", 14, 7);
        string incomplete = Make(source, "private-user", 8, 1);
        File.Delete(Path.Combine(incomplete, "manifest"));
        var shareable = scope.ShareableSlots();
        check(shareable.Select(s => s.SlotNumber).SequenceEqual([14, 15]),
            "only real manual and automatic slots with save manifests are offered for sharing");
        var share = new WorkshopSaveShare(new SaveAccess(LauncherRuntime.PortOperation, () => LauncherRuntime.Settings), scope, shareable[0], owner, default);
        byte[] manualPackage = share.Confirm(owner, default);
        using (var zip = new ZipArchive(new MemoryStream(manualPackage), ZipArchiveMode.Read))
        using (var input = new StreamReader(zip.GetEntry("0")!.Open()))
            check(zip.Entries.Count == 4 && input.ReadToEnd() == "ASAV data-7" &&
                !Encoding.UTF8.GetString(manualPackage).Contains("ASAV data-3"), "share only the selected manual slot");
        owner.Ui.SelectedRepo = "second-port";
        try { share.Confirm(owner, default); throw new Exception("same path accepted after switching port"); }
        catch (WorkshopSaveChangedException) { check(true, "sharing consent is scoped to the selected port"); }
        owner.Ui.SelectedRepo = "first-port";
        string blob = Path.Combine(manual, "0");
        DateTime modified = File.GetLastWriteTimeUtc(blob);
        File.WriteAllText(blob, "ASAV data-8");
        File.SetLastWriteTimeUtc(blob, modified);
        try { share.Confirm(owner, default); throw new Exception("different bytes with identical metadata accepted"); }
        catch (WorkshopSaveChangedException) { check(true, "reject a changed share even if title, time and size match"); }
        Make(source, "second-user", 14, 1);
        check(scope.ShareableSlots().Single().IsAutosave, "ambiguous slot numbers excluded from sharing");
        try { _ = new WorkshopSaveShare(new SaveAccess(LauncherRuntime.PortOperation, () => LauncherRuntime.Settings), WorkshopSaveScope.Capture(settings), slot, settings, default);
            throw new Exception("accepted a slot outside the selected root"); }
        catch (WorkshopSaveChangedException) { check(true, "reject sharing from another save location"); }
        File.WriteAllText(Path.Combine(current, "notes.txt"), "do not share");
        try { LauncherSaves.PackWorkshopSave(new SaveAccess(LauncherRuntime.PortOperation, () => LauncherRuntime.Settings), slot, default); throw new Exception("unrelated file accepted"); }
        catch (InvalidDataException) { check(true, "reject extra files instead of uploading them"); }

        Task<WorkshopSaveImport> Stage(byte[] input, string expected) =>
            LauncherSaves.StageWorkshopSaveAsync(new SaveAccess(LauncherRuntime.PortOperation, () => LauncherRuntime.Settings), input, expected, settings, default);
        try { using var result = await Stage(bytes, hash); throw new Exception("no profile accepted"); }
        catch (WorkshopSaveProfileException) { check(true, "never guess a missing recipient profile"); }
        string local = Make(target, "recipient", 0, 2);
        try { using var result = await Stage(bytes, "wrong"); throw new Exception("wrong digest accepted"); }
        catch (InvalidDataException) { check(true, "verify SHA-256 from listing"); }
        var corrupted = (byte[])bytes.Clone();
        corrupted[Array.IndexOf(corrupted, (byte)'S', 31)] ^= 1;
        try { using var result = await Stage(corrupted, Convert.ToHexString(SHA256.HashData(corrupted))); throw new Exception("wrong CRC accepted"); }
        catch (InvalidDataException) { check(true, "reject damaged ZIP entries even with a matching catalog digest"); }
        using (var edited = new MemoryStream())
        {
            edited.Write(bytes);
            using (var zip = new ZipArchive(edited, ZipArchiveMode.Update, leaveOpen: true))
                zip.GetEntry("blobs")!.Delete();
            using (var zip = new ZipArchive(edited, ZipArchiveMode.Update, leaveOpen: true))
                zip.CreateEntry("../x", CompressionLevel.NoCompression).Open().Dispose();
            byte[] bad = edited.ToArray();
            try { using var result = await Stage(bad, Convert.ToHexString(SHA256.HashData(bad))); throw new Exception("path accepted"); }
            catch (InvalidDataException) { check(true, "reject paths in workshop ZIP"); }
        }

        using (var preview = await Stage(bytes, hash))
        {
            check(preview.Choices.Count == 15 && preview.Choices[0].Existing is not null &&
                preview.Choices[1] is { Blocked: false, Existing: null, User: "recipient" }, "local recipient and free slot selected");
            var ordered = preview.Targets((1 << 14) | 1);
            check(ordered[0].SlotNumber == 14 && ordered[1].SlotNumber == 1 && ordered[^1].SlotNumber == 0 &&
                !WorkshopSaveImport.IsReserved(ordered[^1], 1), "prefer reserved free slots, never prefer an occupied slot");
            check(!(await preview.ImportAsync(15)).Ok, "cannot target autosave");
            check((await preview.ImportAsync(0)).FailureOperation == "SaveConflict" &&
                File.ReadAllText(Path.Combine(local, "0")) == "ASAV data-2", "occupied slots require explicit consent");
            settings.Ui.SelectedRepo = "other-port";
            check((await preview.ImportAsync(1)).FailureOperation == "SaveChanged",
                "switching ports invalidates import even if the path is identical");
            settings.Ui.SelectedRepo = "";
            McpToolHelpers.Running = true;
            try { check((await preview.ImportAsync(1)).FailureOperation == "SaveBusy", "cannot import while running"); }
            finally { McpToolHelpers.Running = false; }
            string backup = settings.Saves.BackupDir;
            settings.Saves.BackupDir = target;
            check((await preview.ImportAsync(0, confirmedReplace: true)).FailureOperation == "SaveBackup" &&
                File.ReadAllText(Path.Combine(local, "0")) == "ASAV data-2",
                "backup failure prevents replacement");
            settings.Saves.BackupDir = backup;
            settings.Saves.Dir = source;
            check((await preview.ImportAsync(1)).FailureOperation == "SaveChanged",
                "recipient change invalidates preview");
            settings.Saves.Dir = target;
            File.WriteAllText(Path.Combine(local, "0"), "ASAV changed");
            check((await preview.ImportAsync(0, confirmedReplace: true)).FailureOperation == "SaveChanged", "stale replacement blocked");
            var result = await preview.ImportAsync(1);
            var added = LauncherSaves.ListSlotsReadOnly(target).Single(s => s.SlotNumber == 1);
            check(result.Ok && result.Imported == 1 && added.CleanTitle == "测试任务 (42.5%)" &&
                File.ReadAllText(Path.Combine(added.Dir, added.Version, "0")) == "ASAV data-3" &&
                added.Manifest[0] == "SARC0001" && File.ReadAllText(Path.Combine(local, "0")) == "ASAV changed",
                "cross-profile import uses only newest version and rewrites recipient slot without overwriting");
        }
        using (var preview = await Stage(manualPackage, Convert.ToHexString(SHA256.HashData(manualPackage))))
        {
            var result = await preview.ImportAsync(0, confirmedReplace: true);
            var replaced = LauncherSaves.ListSlotsReadOnly(target).Single(s => s.SlotNumber == 0);
            check(result.Ok && result.Replaced == 1 && File.Exists(result.File) &&
                File.ReadAllText(Path.Combine(replaced.Dir, replaced.Version, "0")) == "ASAV data-7",
                "confirmed replacement backs up before installing the one shared slot");
        }
        using (var later = await Stage(bytes, hash))
            check(!later.IsPrologue, "reject unrelated autosaves as starter templates");
        Make(target, "recipient", 15, 4);
        var starter = LauncherSaves.ListSlotsReadOnly(target).Single(s => s.SlotNumber == 15);
        string original = LauncherSaves.SaveFolderSlotFingerprint(starter, default);
        foreach (int number in new[] { 2, 3 })
        {
            using var preview = await LauncherSaves.StagePrologueAsync(new SaveAccess(LauncherRuntime.PortOperation, () => LauncherRuntime.Settings), settings, default);
            check(preview.IsPrologue, "load the embedded starter without files or saved preferences");
            check((await preview.ImportAsync(0)).FailureOperation == "SaveConflict" &&
                !(await preview.ImportAsync(15)).Ok, "starter cannot replace manual or automatic progress");
            var result = await preview.ImportAsync(number);
            var created = LauncherSaves.ListSlotsReadOnly(target).Single(s => s.SlotNumber == number);
            using var embedded = typeof(LauncherSaves).Assembly.GetManifestResourceStream("LauncherVI.Prologue")!;
            using var zip = new ZipArchive(embedded, ZipArchiveMode.Read);
            bool Identical(string entry)
            {
                using var stream = zip.GetEntry(entry)!.Open();
                using var copy = new MemoryStream();
                stream.CopyTo(copy);
                return copy.ToArray().SequenceEqual(File.ReadAllBytes(Path.Combine(created.Dir, created.Version, entry)));
            }
            check(result.Ok && result.Imported == 1 && result.Replaced == 0 && !created.IsAutosave &&
                created.Manifest[0] == LauncherSaves.SaveFolderSlotId(number)[..8] && Identical("0") && Identical("1") &&
                original == LauncherSaves.SaveFolderSlotFingerprint(starter, default), "starter keeps data and header, leaves autosave intact");
            check(LauncherSaves.TryMarkActiveSlot(settings, settings.Ui.SelectedRepo, target, created.Id, () => true) &&
                LauncherSaves.ActiveSlotFor(settings, settings.Ui.SelectedRepo) == created.Id,
                "new manual slot selected for next launch");
            check(created.CleanTitle == "序幕" && created.User == "recipient", "starter uses local player identity");
        }
        string cloudSource = Path.Combine(path, "cloud-origin", "saves");
        owner.Saves.Dir = cloudSource;
        string latest = Make(cloudSource, "private-user", 15, 5);
        Make(cloudSource, "private-user", 15, 2);
        Make(cloudSource, "private-user", 7, 1);
        DateTime savedAt = new(2026, 5, 2, 23, 42, 16, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(Path.Combine(latest, "0"), savedAt);
        var upload = new SaveAccess(LauncherRuntime.PortOperation, () => owner);
        var download = new SaveAccess(LauncherRuntime.PortOperation, () => settings);
        var origin = WorkshopSaveScope.Capture(owner);
        var selected = LauncherSaves.ListSlots(cloudSource).Single(s => s.IsAutosave);
        byte[] Pack(CancellationToken ct = default) => LauncherSaves.PackCloudSave(upload, owner, origin, selected, ct);
        using (upload.Operations.TryEnter())
        {
            try { Pack(); throw new Exception("packed during deployment"); }
            catch (InvalidOperationException) { check(true, "cloud backup respects the port lease"); }
        }
        McpToolHelpers.Running = true;
        try { Pack(); throw new Exception("packed during game"); }
        catch (InvalidOperationException) { check(true, "cloud backup refuses a running game"); }
        finally { McpToolHelpers.Running = false; }
        try { Pack(new CancellationToken(true)); throw new Exception("ignored cancellation"); }
        catch (OperationCanceledException) { check(true, "cancelled cloud backup releases resources"); }
        owner.Ui.SelectedRepo = "different-port";
        try { Pack(); throw new Exception("packed after switching ports"); }
        catch (WorkshopSaveChangedException) { check(true, "cloud backup bound to the selected port"); }
        owner.Ui.SelectedRepo = origin.Repo;
        byte[] cloud = Pack();
        string digest = Convert.ToHexString(SHA256.HashData(cloud));
        using (var zip = new ZipArchive(new MemoryStream(cloud), ZipArchiveMode.Read))
        using (var input = new StreamReader(zip.GetEntry("0")!.Open()))
            check(zip.Entries.Select(e => e.FullName).SequenceEqual(["0", "1", "blobs", "manifest"]) &&
                input.ReadToEnd() == "ASAV data-5" && !Encoding.UTF8.GetString(cloud).Contains("private-user"),
                "cloud ZIP includes only the selected slot's latest progress and no profile path");
        Task<WorkshopSaveImport> RestoreCloud(string id, string expected) =>
            LauncherSaves.StageCloudSaveAsync(download, cloud, expected, id, settings, default);
        try { using var bad = await RestoreCloud(selected.Id, "bad"); throw new Exception("bad cloud digest accepted"); }
        catch (InvalidDataException) { check(true, "cloud digest must match the listing"); }
        try { using var bad = await RestoreCloud(LauncherSaves.SaveFolderSlotId(1), digest); throw new Exception("bad slot accepted"); }
        catch (InvalidDataException) { check(true, "cloud ZIP manifest must match the listed slot"); }
        using (var preview = await RestoreCloud(selected.Id, digest))
        {
            check(preview.Source.Slot.Modified == savedAt && preview.Source.Slot.Id == selected.Id,
                "cloud preview retains the original save time and identity");
            check((await preview.ImportAsync(0)).FailureOperation == "SaveConflict" && !(await preview.ImportAsync(15)).Ok,
                "cloud restore requires confirmation for occupied slots and never writes autosave");
            var result = await preview.ImportAsync(0, confirmedReplace: true);
            var restored = LauncherSaves.ListSlotsReadOnly(target).Single(s => s.SlotNumber == 0);
            check(result.Ok && result.Replaced == 1 && File.Exists(result.File) && restored.User == "recipient" &&
                restored.Modified == savedAt && restored.Manifest[0] == "SARC0000" &&
                File.ReadAllText(Path.Combine(restored.Dir, restored.Version, "0")) == "ASAV data-5" &&
                original == LauncherSaves.SaveFolderSlotFingerprint(starter, default),
                "cloud restore creates a safety backup and preserves the game's autosave on another device");
        }
        using (var preview = await RestoreCloud(selected.Id, digest))
        using (var launch = download.Operations.TryEnter() ?? throw new Exception("launch lease unavailable"))
        {
            string prior = LauncherSaves.SaveFolderSlotFingerprint(preview.Choices[1].Existing!);
            string ReadCurrent() => LauncherSaves.SaveFolderSlotFingerprint(
                LauncherSaves.ListSlotsReadOnly(target).Single(s => s.SlotNumber == 1));
            check((await preview.ImportAsync(1, confirmedReplace: true)).FailureOperation == "SaveBusy",
                "ordinary imports remain blocked throughout launch");
            check((await preview.ImportBeforeLaunchAsync(1, launch, () => false, default)).FailureOperation == "SaveChanged" &&
                ReadCurrent() == prior, "an expired account cannot confirm a launch replacement");
            try
            {
                await preview.ImportBeforeLaunchAsync(1, launch, () => true, new CancellationToken(true));
                throw new Exception("cancelled prelaunch replacement accepted");
            }
            catch (OperationCanceledException) { check(ReadCurrent() == prior, "cancelled launch keeps local progress"); }
            bool published = false;
            bool StillCurrent()
            {
                published |= ReadCurrent() != prior;
                return !published;
            }
            var expired = await preview.ImportBeforeLaunchAsync(1, launch, StillCurrent, default);
            check(published && expired.FailureOperation == "SaveChanged" && ReadCurrent() == prior,
                "an account switch during commit rolls back the new slot");
            var result = await preview.ImportBeforeLaunchAsync(1, launch, () => true, default);
            check(result.Ok && result.Replaced == 1 && File.Exists(result.File) && ReadCurrent() != prior &&
                download.Operations.TryEnter() is null && LauncherSaves.SaveFolderSlotFingerprint(starter) == original,
                "launch confirms one manual slot with safety backup and retains exclusive ownership");
            check(LauncherSaves.ListSlotsReadOnly(target).MaxBy(s => s.Modified)?.SlotNumber == 1 &&
                preview.Source.Slot.Modified == savedAt, "older cloud progress becomes first for this launch");
            check((await preview.ImportBeforeLaunchAsync(1, launch, () => true, default)).FailureOperation == "SaveChanged",
                "launch cannot reuse consent for changed bytes");
            var added = await preview.ImportBeforeLaunchAsync(4, launch, () => true, default);
            check(added.Ok && added.Replaced == 0 && added.Imported == 1 &&
                LauncherSaves.ListSlotsReadOnly(target).MaxBy(s => s.Modified)?.SlotNumber == 4 &&
                LauncherSaves.SaveFolderSlotFingerprint(starter) == original,
                "launch can activate a cloud autosave in a free manual slot and preserve the local autosave");
        }
        void ResizeData(int length)
        {
            using (var data = File.OpenWrite(Path.Combine(latest, "0"))) data.SetLength(length);
            selected = LauncherSaves.ListSlots(cloudSource).Single(s => s.IsAutosave);
        }
        ResizeData(LauncherSaves.WorkshopPackageLimit + 1);
        try { LauncherSaves.PackWorkshopSave(upload, selected, default); throw new Exception("oversized workshop package"); }
        catch (InvalidDataException) { check(true, "cloud backups do not widen the public workshop upload limit"); }
        byte[] large = Pack();
        using (var preview = await LauncherSaves.StageCloudSaveAsync(download, large,
            Convert.ToHexString(SHA256.HashData(large)), selected.Id, settings, default))
            check(preview.Source.Slot.Size == selected.Size, "private saves above 16 MiB survive a round trip");
        ResizeData(LauncherSaves.CloudPackageLimit);
        try { Pack(); throw new Exception("oversized cloud package"); }
        catch (InvalidDataException) { check(true, "32 MiB cloud limit includes header and archive overhead"); }
        check(!Directory.EnumerateDirectories(LauncherPaths.CacheDir, "workshop-save-*").Any(), "preview and failure staging cleaned");

        var runSettings = new LauncherSettings();
        runSettings.Ui.SelectedRepo = "run-port";
        var plan = new LaunchPlan { Env = { ["LARP_DATA_DIR"] = Path.Combine(path, "run") } };
        string runRoot = LauncherSaves.ResolveRuntimeSavesDir(plan.Env, LauncherPaths.DataDir);
        runSettings.Saves.Dir = runRoot;
        CloudSaveRun Start() => CloudSaveRun.Capture(runSettings, "run-port", plan, default)
            ?? throw new Exception("missing game-start baseline");
        var first = Start();
        string autosave = Path.Combine(Make(runRoot, "current", 15, 1), "0");
        check(first.LatestChange(runSettings, default) is { Slot.IsAutosave: true } initial &&
            initial.Matches(first.LatestChange(runSettings, default)), "a scan alone does not consume the first save");
        var noChange = Start();
        File.SetLastWriteTimeUtc(autosave, savedAt);
        string duplicate = Path.Combine(Make(runRoot, "current", 1, 1), "0");
        check(noChange.LatestChange(runSettings, default) is null,
            "timestamps and copies of existing progress alone never trigger a backup");
        var changed = Start();
        File.WriteAllText(autosave, "ASAV data-9");
        File.SetLastWriteTimeUtc(autosave, savedAt);
        check(changed.LatestChange(runSettings, default) is { Slot.IsAutosave: true },
            "changed progress is detected even with the same size, version and timestamp");
        var newest = Start();
        File.WriteAllText(autosave, "ASAV data-7");
        File.SetLastWriteTimeUtc(autosave, savedAt);
        File.WriteAllText(duplicate, "ASAV data-8");
        File.SetLastWriteTimeUtc(duplicate, savedAt.AddSeconds(1));
        check(newest.LatestChange(runSettings, default)?.Slot.SlotNumber == 1,
            "normal exit chooses the newest changed slot, including manual progress");
        bool Invalidated(CloudSaveRun run)
        {
            try { run.LatestChange(runSettings, default); return false; }
            catch (WorkshopSaveChangedException) { return true; }
        }
        await CloudBackupChecks.RunAsync(runSettings, plan, autosave, check);
        var moved = Start();
        runSettings.Saves.Dir = target;
        check(CloudSaveRun.Capture(runSettings, "run-port", plan, default, out var unrelated) is null && unrelated is null &&
            Invalidated(moved),
            "a different configured directory cannot supply an unrelated backup");
        runSettings.Saves.Dir = runRoot;
        var ambiguous = Start();
        Make(runRoot, "other", 4, 3);
        check(Invalidated(ambiguous) &&
            CloudSaveRun.Capture(runSettings, "run-port", plan, default, out var unreadable) is null &&
            unreadable?.Matches(runSettings) == true,
            "unattended backups never guess between two players");
    }
}
