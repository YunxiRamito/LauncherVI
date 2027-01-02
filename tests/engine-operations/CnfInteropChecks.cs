using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using LauncherVI;
using LauncherVI.Engine;

// Test-only container experiment. Never target an existing profile or change bytes
// inside the game payload. Launcher readback cannot prove that the game loads it.
internal static class CnfInteropChecks
{
    private const string Player = "000900002C4E0001";
    private const string Service = "00000000-0000-0000-0000-00007952987a";
    private const string Data = "Save Game Data", Header = "Save Game Header";
    private sealed record Frame(int Number, string Display, byte[] DataBytes, byte[] HeaderBytes)
    {
        public string Slot => LauncherSaves.SaveFolderSlotId(Number);
    }

    internal static async Task RunAsync(string root, Action<bool, string> check, bool includeExternal)
    {
        using var prologue = typeof(LauncherSaves).Assembly.GetManifestResourceStream("LauncherVI.Prologue")!;
        var start = ReadPackage(prologue);
        check(start.Number == 15, "embedded prologue is an autosave");
        await ExerciseAsync(Path.Combine(root, "prologue"), start, check);

        // A synthetic manual fixture tests routing only. Never relabel a real save.
        byte[] data = "ASAV manual fixture"u8.ToArray();
        byte[] header = new byte[296];
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(4), data.Length);
        Encoding.Unicode.GetBytes("剧情测试 (42%)", header.AsSpan(0x24));
        await ExerciseAsync(Path.Combine(root, "manual"), new(0, "", data, header), check);
        if (!includeExternal) return;

        // Optional offline runs. Read explicitly supplied copies only, never the live save root.
        if (Environment.GetEnvironmentVariable("VI_CNF_TEST_NATIVE_ZIP") is { Length: > 0 } archive)
        {
            string nativeRoot = Path.Combine(root, "native-input");
            Directory.CreateDirectory(nativeRoot);
            string copy = Path.Combine(nativeRoot, "native.zip");
            File.Copy(archive, copy);
            var slot = await RestoreAsync(nativeRoot, copy, check);
            var original = ReadNative(slot);
            var ordinary = await ExportOrdinaryAsync(nativeRoot, original, slot, check);
            await ExerciseAsync(Path.Combine(nativeRoot, "return"), ordinary, check);
        }

        // Optionally replay locally supplied, previously verified public workshop ZIPs.
        // This test does not fetch samples or scan the player's save directories.
        if (Environment.GetEnvironmentVariable("VI_CNF_TEST_ZIPS") is { Length: > 0 } samples)
        {
            int count = 0;
            foreach (string file in Directory.EnumerateFiles(samples, "*.zip").Order())
            {
                using var input = File.OpenRead(file);
                await ExerciseAsync(Path.Combine(root, $"sample-{++count}"), ReadPackage(input), check);
            }
            check(count > 0, $"replayed {count} additional workshop samples");
        }
    }

    private static Frame ReadPackage(Stream input)
    {
        using var zip = new ZipArchive(input, ZipArchiveMode.Read, leaveOpen: true);
        if (zip.Entries.Count is < 3 or > 4 ||
            zip.Entries.Any(e => e.FullName is not ("manifest" or "0" or "1" or "blobs")) ||
            zip.Entries.DistinctBy(e => e.FullName).Count() != zip.Entries.Count)
            throw new InvalidDataException("Expected a single ordinary two-block slot.");
        byte[] Read(string name, int limit)
        {
            var entry = zip.GetEntry(name) ?? throw new InvalidDataException("Missing block.");
            if (entry.Length <= 0 || entry.Length > limit) throw new InvalidDataException("Unexpected block size.");
            using var stream = entry.Open();
            var bytes = new byte[entry.Length];
            stream.ReadExactly(bytes);
            if (stream.ReadByte() != -1) throw new InvalidDataException("Trailing bytes.");
            return bytes;
        }

        using var reader = new BinaryReader(new MemoryStream(Read("manifest", 8256)));
        string Field()
        {
            int length = reader.ReadInt32();
            if (length is < 0 or > 4096) throw new InvalidDataException("Invalid field length.");
            byte[] bytes = reader.ReadBytes(length);
            if (bytes.Length != length) throw new EndOfStreamException();
            return new UTF8Encoding(false, true).GetString(bytes);
        }
        string name = Field(), display = Field(), first = Field(), second = Field();
        if (name.Length != 8 || !int.TryParse(name.AsSpan(4), out int slot) || slot is < 0 or > 15 ||
            LauncherSaves.SaveFolderSlotId(slot)[..8] != name || reader.BaseStream.Position != reader.BaseStream.Length ||
            (first, second) is not ((Data, Header) or (Header, Data)) ||
            zip.GetEntry("blobs") != null && !Read("blobs", 4).AsSpan().SequenceEqual(new byte[] { 2, 0, 0, 0 }))
            throw new InvalidDataException("Unexpected slot manifest.");
        byte[] data = Read(first == Data ? "0" : "1", LauncherSaves.WorkshopPackageLimit);
        byte[] header = Read(first == Header ? "0" : "1", 296);
        return StoryFrame(slot, display, data, header);
    }

    private static Frame StoryFrame(int slot, string display, byte[] data, byte[] header)
    {
        if (!data.AsSpan().StartsWith("ASAV"u8) || header.Length != 296 ||
            BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4)) != data.Length)
            throw new InvalidDataException("Header and payload do not match.");
        return new(slot, display, data, header);
    }

    private static void WriteFrame(string version, Frame frame, bool native, bool headerFirst)
    {
        if (Path.Exists(version)) throw new IOException("Fixture must be fresh.");
        Directory.CreateDirectory(version);
        using var writer = new BinaryWriter(File.Create(Path.Combine(version, "manifest")));
        void Field(string value)
        {
            var bytes = Encoding.UTF8.GetBytes(value);
            writer.Write(bytes.Length);
            writer.Write(bytes);
        }
        Field(frame.Slot[..8]);
        // CNF permits a blank display name. The ordinary launcher reader stops
        // at zero-length strings, so use the canonical slot name for that case.
        Field(!native && frame.Display.Length == 0 ? frame.Slot[..8] : frame.Display);
        if (native) writer.Write(2);
        else File.WriteAllBytes(Path.Combine(version, "blobs"), [2, 0, 0, 0]);
        Field(headerFirst ? Header : Data);
        Field(headerFirst ? Data : Header);
        File.WriteAllBytes(Path.Combine(version, headerFirst ? "1" : "0"), frame.DataBytes);
        File.WriteAllBytes(Path.Combine(version, headerFirst ? "0" : "1"), frame.HeaderBytes);
    }

    private static async Task ExerciseAsync(string root, Frame source, Action<bool, string> check)
    {
        foreach (bool headerFirst in new[] { true, false })
        {
            string path = Path.Combine(root, headerFirst ? "header-first" : "data-first");
            string player = Path.Combine(path, "source", "GameSave", Player);
            string version = Path.Combine(player, "scid-" + Service, source.Slot[9..], headerFirst ? "v0" : "v10");
            WriteFrame(version, source, native: true, headerFirst);
            var slot = LauncherSaves.ReadCnfChoices(player).Slots.Single().Slot;
            check(slot.SlotNumber == source.Number && slot.HasHeaderTitle && slot.Size == source.DataBytes.Length &&
                slot.IsAutosave == (source.Number == 15), "CNF recognizes slot, title and data length");

            string backup = Path.Combine(path, "cnf.zip");
            using (var output = File.Create(backup)) LauncherSaves.WriteCnfArchive(player, output, slot.Dir);
            var current = await RestoreAsync(path, backup, check);
            var back = ReadNative(current);
            check(current.SlotNumber == slot.SlotNumber && current.Title == slot.Title &&
                back.Display == source.Display && back.DataBytes.SequenceEqual(source.DataBytes) &&
                back.HeaderBytes.SequenceEqual(source.HeaderBytes), "CNF backup preserves slot and both named blocks");
            await ExportOrdinaryAsync(path, back, current, check);
        }
    }

    private static async Task<SaveSlot> RestoreAsync(string path, string backup, Action<bool, string> check)
    {
        var info = LauncherSaves.InspectBackup(backup);
        if (info is not { Status: "cnf", SlotCount: 1 }) throw new InvalidDataException("Expected one CNF slot.");
        var settings = new LauncherSettings { Ui = { SelectedRepo = "recklessfish/cnf-v2" } };
        settings.Saves.BackupDir = Path.Combine(path, "history");
        var access = new SaveAccess(new LauncherPortOperation(), () => settings);
        string restored = Path.Combine(path, "restored", "GameSave", Player);
        var previous = LauncherSaves.CnfTestRoot.Value;
        try
        {
            LauncherSaves.CnfTestRoot.Value = restored;
            var result = await LauncherSaves.RestoreBackupAsync(access, settings, backup, null, null,
                default, confirmed: info);
            check(result.Ok, "restore native backup into empty fixture");
        }
        finally { LauncherSaves.CnfTestRoot.Value = previous; }
        return LauncherSaves.ReadCnfChoices(restored).Slots.Single().Slot;
    }

    private static Frame ReadNative(SaveSlot current)
    {
        if (current.Manifest is not [_, _, _, _] || current.SlotNumber is not int number)
            throw new InvalidDataException("Expected a two-block story slot.");
        byte[] Block(string name)
        {
            int index = current.Manifest.IndexOf(name, 2) - 2;
            if (index is not (0 or 1)) throw new InvalidDataException("Unknown block.");
            string path = Path.Combine(current.Dir, current.Version, index.ToString());
            if (new FileInfo(path).Length > LauncherSaves.WorkshopPackageLimit) throw new InvalidDataException();
            return File.ReadAllBytes(path);
        }
        return StoryFrame(number, current.Manifest[1], Block(Data), Block(Header));
    }

    private static async Task<Frame> ExportOrdinaryAsync(string path, Frame source, SaveSlot slot, Action<bool, string> check)
    {
        var settings = new LauncherSettings();
        var access = new SaveAccess(new LauncherPortOperation(), () => settings);
        string standard = Path.Combine(path, "ordinary", "saves");
        WriteFrame(Path.Combine(standard, "0009000000000001", Service, source.Slot, "v1"),
            source, native: false, headerFirst: false);
        var ordinary = LauncherSaves.ListSlotsReadOnly(standard).Single();
        using var exported = new MemoryStream(LauncherSaves.PackWorkshopSave(access, ordinary, default));
        var final = ReadPackage(exported);
        string display = source.Display.Length == 0 ? source.Slot[..8] : source.Display;
        check(ordinary.Id == source.Slot && ordinary.Title == slot.Title && ordinary.DisplayProgress() == slot.DisplayProgress() &&
            final.Number == source.Number && final.Display == display &&
            final.DataBytes.SequenceEqual(source.DataBytes) && final.HeaderBytes.SequenceEqual(source.HeaderBytes),
            "ordinary re-export preserves both blocks byte for byte, display name, title, progress and slot");
        await CheckCloudAsync(path, standard, source, slot, ordinary, check);
        return final;
    }

    // Exercise each existing cloud format locally. Compare the progress inside the
    // two packages, never their ZIP hashes. No account, network or import commit.
    private static async Task CheckCloudAsync(string path, string standard, Frame source,
        SaveSlot native, SaveSlot ordinary, Action<bool, string> check)
    {
        string expected = Convert.ToHexString(SHA256.HashData(source.DataBytes));
        async Task VerifyAsync(string repo, SaveSlot selected)
        {
            var settings = new LauncherSettings { Ui = { SelectedRepo = repo }, Saves = { Dir = standard } };
            var access = new SaveAccess(new LauncherPortOperation(), () => settings);
            var scope = WorkshopSaveScope.Capture(settings);
            string id = LauncherSaves.CloudSlotId(selected);
            byte[] package = LauncherSaves.PackCloudSave(access, settings, scope, selected, default, automatic: true);
            using var preview = await LauncherSaves.StageCloudSaveAsync(access, package,
                Convert.ToHexString(SHA256.HashData(package)), id, settings, default, scope);
            var staged = preview.Source.Slot;
            check(id == source.Slot && LauncherSaves.CloudSlotId(staged) == id &&
                CloudSaveRun.Progress(staged, default) == expected && staged.Title == selected.Title,
                "offline cloud package preserves canonical slot, progress and title for " + repo);
        }

        var previous = LauncherSaves.CnfTestRoot.Value;
        try
        {
            LauncherSaves.CnfTestRoot.Value = Path.Combine(path, "restored", "GameSave", Player);
            await VerifyAsync("recklessfish/cnf-v2", native);
            await VerifyAsync("DKSus17/Suspect", ordinary);
        }
        finally { LauncherSaves.CnfTestRoot.Value = previous; }
    }
}
