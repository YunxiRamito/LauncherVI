using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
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
        byte[] bytes = LauncherSaves.PackWorkshopSave(slot, default);
        string hash = Convert.ToHexString(SHA256.HashData(bytes));
        using (var zip = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read))
        {
            check(zip.Entries.Select(e => e.FullName).SequenceEqual(["0", "1", "blobs", "manifest"]) &&
                zip.Entries.All(e => e.Length == e.CompressedLength) &&
                !Encoding.UTF8.GetString(bytes).Contains("private-user"), "flat workshop ZIP contains no profile or unrelated files");
        }
        check(LauncherSaves.PackWorkshopSave(slot, default).SequenceEqual(bytes), "repeat exports are byte-identical");
        File.WriteAllText(Path.Combine(current, "notes.txt"), "do not share");
        try { LauncherSaves.PackWorkshopSave(slot, default); throw new Exception("unrelated file accepted"); }
        catch (InvalidDataException) { check(true, "reject extra files instead of uploading them"); }

        Task<WorkshopSaveImport> Stage(byte[] input, string expected) =>
            LauncherSaves.StageWorkshopSaveAsync(input, expected, settings, default);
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
            check(!(await preview.ImportAsync(15)).Ok, "cannot target autosave");
            McpToolHelpers.Running = true;
            try { check((await preview.ImportAsync(1)).FailureOperation == "SaveBusy", "cannot import while running"); }
            finally { McpToolHelpers.Running = false; }
            string backup = settings.Saves.BackupDir;
            settings.Saves.BackupDir = target;
            check((await preview.ImportAsync(0)).FailureOperation == "SaveBackup" &&
                File.ReadAllText(Path.Combine(local, "0")) == "ASAV data-2",
                "backup failure prevents replacement");
            settings.Saves.BackupDir = backup;
            settings.Saves.Dir = source;
            check((await preview.ImportAsync(1)).FailureOperation == "SaveChanged",
                "recipient change invalidates preview");
            settings.Saves.Dir = target;
            File.WriteAllText(Path.Combine(local, "0"), "ASAV changed");
            check((await preview.ImportAsync(0)).FailureOperation == "SaveChanged", "stale replacement blocked");
            var result = await preview.ImportAsync(1);
            var added = LauncherSaves.ListSlotsReadOnly(target).Single(s => s.SlotNumber == 1);
            check(result.Ok && result.Imported == 1 && added.CleanTitle == "测试任务 (42.5%)" &&
                File.ReadAllText(Path.Combine(added.Dir, added.Version, "0")) == "ASAV data-3" &&
                added.Manifest[0] == "SARC0001" && File.ReadAllText(Path.Combine(local, "0")) == "ASAV changed",
                "cross-profile import uses only newest version and rewrites recipient slot without overwriting");
        }
        check(!Directory.EnumerateDirectories(LauncherPaths.CacheDir, "workshop-save-*").Any(), "preview and failure staging cleaned");
    }
}
