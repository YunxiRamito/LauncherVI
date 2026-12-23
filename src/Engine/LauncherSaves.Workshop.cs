using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using LauncherVI.Mcp;

namespace LauncherVI.Engine;

internal sealed class WorkshopSaveProfileException() : InvalidOperationException("Create a local save first.");

/// <summary>Keeps a verified download alive only while the player chooses a manual slot.</summary>
internal sealed class WorkshopSaveImport : IDisposable
{
    private readonly LauncherSettings _settings;
    private readonly string _target;
    private readonly string _root;
    private readonly SaveSlot _source;
    private readonly string _sourceHash;
    private readonly Dictionary<int, string> _destinationHashes = new();
    private bool _disposed;

    internal IReadOnlyList<SaveFolderMapping> Choices { get; }

    internal WorkshopSaveImport(LauncherSettings settings, string target, string root, SaveSlot source,
        IReadOnlyList<SaveFolderMapping> choices, CancellationToken ct)
    {
        _settings = settings;
        _target = target;
        _root = root;
        _source = source;
        _sourceHash = LauncherSaves.SaveFolderSlotFingerprint(source, ct);
        Choices = choices;
        // Bind consent to the actual bytes shown before the confirmation, even if the
        // player runs the game or imports a different save while the dialog is open.
        foreach (var choice in choices.Where(m => !m.Blocked))
            _destinationHashes.Add(choice.SlotNumber!.Value, choice.DestinationHash);
    }

    internal Task<SaveOperationResult> ImportAsync(int slotNumber, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_destinationHashes.TryGetValue(slotNumber, out string? hash) ||
            !StringComparer.OrdinalIgnoreCase.Equals(_target, LauncherSaves.ResolveSavesDirFor(_settings, _settings.Ui.SelectedRepo)))
            return Task.FromResult(SaveOperationResult.Fail("Save destination changed.", "SaveChanged"));
        var choice = Choices[slotNumber];
        var selection = new SaveFolderSelection(_root, _source, choice.Existing is not null)
        {
            TargetSlot = slotNumber,
            ConfirmedRelativePath = choice.RelativePath,
            ConfirmedSourceHash = _sourceHash,
            ConfirmedDestinationHash = hash,
        };
        return LauncherSaves.ImportSaveFoldersAsync(_settings, _target, [selection], ct);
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
        LauncherSettings settings, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (bytes.Length is 0 or > WorkshopPackageLimit ||
            !string.Equals(Convert.ToHexString(SHA256.HashData(bytes)), sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Save download failed integrity check.");

        string target = ResolveSavesDirFor(settings, settings.Ui.SelectedRepo);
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
            return new WorkshopSaveImport(settings, target, stage, source, choices, ct);
        }
        catch
        {
            LauncherPaths.DeleteTree(stage);
            throw;
        }
    }
}
