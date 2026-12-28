using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using LauncherVI.Mcp;

namespace LauncherVI.Engine;

internal sealed class WorkshopSaveProfileException() : InvalidOperationException("Create a local save first.");
internal sealed class WorkshopSaveChangedException() : InvalidOperationException("The selected save changed.");

// Two ports can share a directory. Consent belongs to the selected port and profile as well.
internal sealed record WorkshopSaveScope(string Repo, int Profile, string Root)
{
    internal static WorkshopSaveScope Capture(LauncherSettings settings)
    {
        string repo = settings.Ui.SelectedRepo;
        return new(repo, settings.Saves.Profile, LauncherSaves.ResolveSavesDirFor(settings, repo));
    }

    internal bool Matches(LauncherSettings settings) => Repo == settings.Ui.SelectedRepo &&
        Profile == settings.Saves.Profile && StringComparer.OrdinalIgnoreCase.Equals(Root,
            LauncherSaves.ResolveSavesDirFor(settings, Repo));

    internal List<SaveSlot> ShareableSlots() => LauncherSaves.ListSlotsReadOnly(Root)
        .Where(slot => slot.SlotNumber is >= 0 and <= LauncherSaves.ManualSlotCount)
        .GroupBy(slot => slot.SlotNumber)
        .Where(group => group.Count() == 1)
        .Select(group => group.Single())
        .Where(slot => slot.Id == LauncherSaves.SaveFolderSlotId(slot.SlotNumber!.Value) &&
            slot.Manifest is [var name, _, "Save Game Data", "Save Game Header"] && name == slot.Id[..8])
        .OrderBy(slot => slot.SlotNumber).ToList();
}

// Only the chosen slot is read. Bind the form to its exact public bytes, even if
// a restored save has the same title, timestamp and size as the original one.
internal sealed class WorkshopSaveShare
{
    private readonly WorkshopSaveScope _scope;
    private readonly SaveSlot _slot;
    private readonly byte[] _digest;

    internal WorkshopSaveShare(WorkshopSaveScope scope, SaveSlot slot, LauncherSettings settings, CancellationToken ct)
    {
        _scope = scope;
        _slot = slot;
        _digest = SHA256.HashData(ReadPackage(settings, ct));
    }

    private byte[] ReadPackage(LauncherSettings settings, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!_scope.Matches(settings) || !_scope.ShareableSlots().Any(s =>
            StringComparer.OrdinalIgnoreCase.Equals(s.Dir, _slot.Dir)))
            throw new WorkshopSaveChangedException();
        byte[] bytes = LauncherSaves.PackWorkshopSave(_slot, ct);
        if (!_scope.Matches(settings)) throw new WorkshopSaveChangedException();
        return bytes;
    }

    internal byte[] Confirm(LauncherSettings settings, CancellationToken ct)
    {
        byte[] bytes = ReadPackage(settings, ct);
        if (!SHA256.HashData(bytes).AsSpan().SequenceEqual(_digest))
            throw new WorkshopSaveChangedException();
        return bytes;
    }
}

/// <summary>Keeps a verified download alive only while the player chooses a manual slot.</summary>
internal sealed class WorkshopSaveImport : IDisposable
{
    private readonly LauncherSettings _settings;
    private readonly WorkshopSaveScope _scope;
    private readonly string _root;
    private readonly SaveSlot _source;
    private readonly string _sourceHash;
    private readonly Dictionary<int, string> _destinationHashes = new();
    private bool _disposed;

    internal IReadOnlyList<SaveFolderMapping> Choices { get; }
    internal bool IsPrologue => _source.SlotNumber == LauncherSaves.ManualSlotCount &&
        (_source.CleanTitle is "序幕" or "プロローグ" ||
         _source.CleanTitle.Equals("Prologue", StringComparison.OrdinalIgnoreCase));
    internal string ReservationKey => LauncherSaves.ReservationScope(_scope.Repo, _scope.Profile, _scope.Root);

    internal static bool IsReserved(SaveFolderMapping option, int mask) =>
        option is { Blocked: false, Existing: null, SlotNumber: int index } &&
        index is >= 0 and < LauncherSaves.ManualSlotCount && (mask & (1 << index)) != 0;

    internal List<SaveFolderMapping> Targets(int reservedMask) => Choices
        .Where(c => !c.Blocked && c.SlotNumber is >= 0 and < LauncherSaves.ManualSlotCount)
        .OrderBy(c => c.Existing is not null)
        .ThenByDescending(c => IsReserved(c, reservedMask))
        .ThenBy(c => c.SlotNumber).ToList();

    internal WorkshopSaveImport(LauncherSettings settings, WorkshopSaveScope scope, string root, SaveSlot source,
        IReadOnlyList<SaveFolderMapping> choices, CancellationToken ct)
    {
        _settings = settings;
        _scope = scope;
        _root = root;
        _source = source;
        _sourceHash = LauncherSaves.SaveFolderSlotFingerprint(source, ct);
        Choices = choices;
        // Bind consent to the actual bytes shown before the confirmation, even if the
        // player runs the game or imports a different save while the dialog is open.
        foreach (var choice in choices.Where(m => !m.Blocked))
            _destinationHashes.Add(choice.SlotNumber!.Value, choice.DestinationHash);
    }

    internal Task<SaveOperationResult> ImportAsync(int slotNumber, CancellationToken ct = default,
        bool confirmedReplace = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_destinationHashes.TryGetValue(slotNumber, out string? hash) ||
            !_scope.Matches(_settings))
            return Task.FromResult(SaveOperationResult.Fail("Save destination changed.", "SaveChanged"));
        var choice = Choices[slotNumber];
        if (choice.Existing is not null && !confirmedReplace)
            return Task.FromResult(SaveOperationResult.Fail("Confirm replacement first.", "SaveConflict"));
        var selection = new SaveFolderSelection(_root, _source, choice.Existing is not null)
        {
            TargetSlot = slotNumber,
            ConfirmedRelativePath = choice.RelativePath,
            ConfirmedSourceHash = _sourceHash,
            ConfirmedDestinationHash = hash,
        };
        return LauncherSaves.ImportSaveFoldersAsync(_settings, _scope.Root, [selection], ct);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        LauncherPaths.DeleteTree(_root);
    }
}

internal static partial class LauncherSaves
{
    internal const int WorkshopPackageLimit = 16 * 1024 * 1024;

    // Only the four save payload entries are embedded. Resolve the destination
    // from the local player profile using the same checks as a single-slot import.
    internal static async Task<WorkshopSaveImport> StagePrologueAsync(LauncherSettings settings, CancellationToken ct)
    {
        const string digest = "621EF4181C9694A99C5ACEF40241285FF77C07CF8B2975777E88A45D0C5572C7";
        using var stream = typeof(LauncherSaves).Assembly.GetManifestResourceStream("LauncherVI.Prologue");
        if (stream is null || stream.Length is <= 0 or > WorkshopPackageLimit)
            throw new InvalidDataException("Missing or invalid embedded prologue.");
        byte[] bytes = new byte[(int)stream.Length];
        await stream.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
        var preview = await StageWorkshopSaveAsync(bytes, digest, settings, ct).ConfigureAwait(false);
        if (preview.IsPrologue) return preview;
        preview.Dispose();
        throw new InvalidDataException("Expected a prologue autosave.");
    }

    private static bool WorkshopEntry(string name, long size) => name switch
    {
        "0" => size is > 4 and <= WorkshopPackageLimit,
        "1" => size is >= 0x24 and <= WorkshopPackageLimit,
        "manifest" => size is >= 16 and <= 65536,
        "blobs" => size == 4,
        _ => false,
    };

    private static void CheckWorkshopVersion(string slot, string name, string version, CancellationToken ct)
    {
        CheckVersionManifests(slot, name, null, ct);
        var fields = ReadManifest(Path.Combine(version, "manifest"));
        if (fields is not [_, _, "Save Game Data", "Save Game Header"])
            throw new InvalidDataException("Unexpected save blob list.");
        using var data = File.OpenRead(Path.Combine(version, "0"));
        Span<byte> magic = stackalloc byte[4];
        data.ReadExactly(magic);
        if (!magic.SequenceEqual("ASAV"u8)) throw new InvalidDataException("Invalid save payload.");
    }

    // Only the newest complete version is public. Never send the backup archive,
    // provider, local account, slot directory, older progress or filesystem times.
    internal static byte[] PackWorkshopSave(SaveSlot selected, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (McpToolHelpers.DetectRunningGameProcesses(LauncherRuntime.Settings).Running)
            throw new InvalidOperationException("Game is running.");
        string path = CheckedSlotPath(selected);
        var budget = new FolderBudget(ct);
        var current = ReadFolderSlot(new(path), budget);
        if (current is null || current.SlotNumber is not (>= 0 and <= ManualSlotCount) ||
            current.Id != SaveFolderSlotId(current.SlotNumber.Value) || current.Version != selected.Version ||
            current.Modified != selected.Modified || current.Size != selected.Size || current.CleanTitle != selected.CleanTitle)
            throw new InvalidDataException("Selected save changed.");

        string version = Path.Combine(path, current.Version);
        var files = budget.Read(new(version));
        if (files.Count is < 3 or > 4 || files.Any(f => f is not FileInfo file ||
            !SafeSaveEntry(file) || !WorkshopEntry(file.Name, file.Length)) ||
            files.Cast<FileInfo>().Sum(f => f.Length) > WorkshopPackageLimit)
            throw new InvalidDataException("Unsupported save files.");
        CheckWorkshopVersion(path, current.Id[..8], version, ct);

        using var bytes = new MemoryStream();
        using (var zip = new ZipArchive(bytes, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var file in files.Cast<FileInfo>().OrderBy(f => f.Name, StringComparer.Ordinal))
            {
                ct.ThrowIfCancellationRequested();
                using var input = file.OpenRead();
                if (input.Length != file.Length) throw new InvalidDataException("Save changed.");
                var entry = zip.CreateEntry(file.Name, CompressionLevel.NoCompression);
                entry.LastWriteTime = new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);
                using var output = entry.Open();
                input.CopyTo(output);
            }
        }
        if (bytes.Length > WorkshopPackageLimit) throw new InvalidDataException("Save too large.");
        var after = ReadFolderSlot(new(path), budget);
        if (after is null || after.Version != current.Version || after.Modified != current.Modified ||
            after.CleanTitle != current.CleanTitle || McpToolHelpers.DetectRunningGameProcesses(LauncherRuntime.Settings).Running)
            throw new InvalidOperationException("Save changed during export.");
        return bytes.ToArray();
    }

    private static string WorkshopSlotId(ZipArchiveEntry manifest)
    {
        using var input = manifest.Open();
        Span<byte> first = stackalloc byte[12];
        input.ReadExactly(first);
        if (BinaryPrimitives.ReadUInt32LittleEndian(first) == 8)
        {
            string container = Encoding.ASCII.GetString(first[4..]);
            for (int i = 0; i <= ManualSlotCount; i++)
            {
                string id = SaveFolderSlotId(i);
                if (container == id[..8]) return id;
            }
        }
        throw new InvalidDataException("Invalid save container.");
    }

    internal static async Task<WorkshopSaveImport> StageWorkshopSaveAsync(byte[] bytes, string sha256,
        LauncherSettings settings, CancellationToken ct, WorkshopSaveScope? scope = null)
    {
        ct.ThrowIfCancellationRequested();
        if (bytes.Length is 0 or > WorkshopPackageLimit ||
            !string.Equals(Convert.ToHexString(SHA256.HashData(bytes)), sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Save download failed integrity check.");

        scope ??= WorkshopSaveScope.Capture(settings);
        if (!scope.Matches(settings)) throw new WorkshopSaveChangedException();
        string target = scope.Root;
        if (!TrySaveTarget(target, settings, out var full, out var existing) || existing.Count == 0 ||
            !UniqueFolderProfile(full, existing[0].Provider, existing[0].User, ct))
            throw new WorkshopSaveProfileException();
        string stage = Path.Combine(LauncherPaths.CacheDir, "workshop-save-" + Guid.NewGuid().ToString("N"));
        if (!TryLocalSavePath(stage, out _, allowMissing: true) || SavePathsOverlap(full, stage) || Path.Exists(stage))
            throw new InvalidDataException("Invalid staging path.");

        using var stream = new MemoryStream(bytes, writable: false);
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
        if (zip.Entries.Count is < 3 or > 4 || zip.Entries.Any(e =>
                !WorkshopEntry(e.FullName, e.Length) || e.CompressedLength != e.Length) ||
            zip.Entries.Select(e => e.FullName).Distinct(StringComparer.Ordinal).Count() != zip.Entries.Count ||
            zip.Entries.Sum(e => e.Length) > WorkshopPackageLimit ||
            zip.GetEntry("manifest") is not { } manifest || zip.GetEntry("0") is null || zip.GetEntry("1") is null)
            throw new InvalidDataException("Invalid workshop archive.");
        string slotId = WorkshopSlotId(manifest);
        string path = Path.Combine(stage, existing[0].Provider, existing[0].User, slotId);
        string version = Path.Combine(path, "v1");
        try
        {
            Directory.CreateDirectory(version);
            foreach (var entry in zip.Entries)
            {
                // Only literal allowlisted filenames reach disk. Read no more than
                // the validated length, even for an archive with forged metadata.
                using var input = entry.Open();
                byte[] data = new byte[(int)entry.Length];
                await input.ReadExactlyAsync(data, ct).ConfigureAwait(false);
                if (input.ReadByte() != -1) throw new InvalidDataException("Unexpected save length.");
                using var output = new FileStream(Path.Combine(version, entry.FullName), FileMode.CreateNew, FileAccess.Write);
                await output.WriteAsync(data, ct).ConfigureAwait(false);
            }
            stream.Position = 0;
            await VerifySaveZipAsync(stream, version, ct).ConfigureAwait(false);
            CheckWorkshopVersion(path, slotId[..8], version, ct);
            var source = ListSlotsReadOnly(stage).Single();
            var choices = MapSaveFolderSlots(target, source, existing, ct);
            if (!scope.Matches(settings)) throw new WorkshopSaveChangedException();
            return new WorkshopSaveImport(settings, scope, stage, source, choices, ct);
        }
        catch
        {
            LauncherPaths.DeleteTree(stage);
            throw;
        }
    }
}
