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

    private readonly SaveAccess _access;
    internal WorkshopSaveShare(SaveAccess access, WorkshopSaveScope scope, SaveSlot slot, LauncherSettings settings, CancellationToken ct)
    {
        _scope = scope;
        _access = access;
        _slot = slot;
        _digest = SHA256.HashData(ReadPackage(settings, ct));
    }

    private byte[] ReadPackage(LauncherSettings settings, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!_scope.Matches(settings) || !_scope.ShareableSlots().Any(s =>
            StringComparer.OrdinalIgnoreCase.Equals(s.Dir, _slot.Dir)))
            throw new WorkshopSaveChangedException();
        byte[] bytes = LauncherSaves.PackWorkshopSave(_access, _slot, ct);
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
    private readonly SaveAccess _access;
    private readonly LauncherSettings _settings;
    private readonly WorkshopSaveScope _scope;
    private readonly string _root;
    private readonly SaveSlot _source;
    private readonly string _sourceHash;
    private readonly Dictionary<int, string> _destinationHashes = new();
    private bool _disposed;

    internal IReadOnlyList<SaveFolderMapping> Choices { get; }
    internal SaveFolderSelection Source => new(_root, _source, false) { ConfirmedSourceHash = _sourceHash };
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

    internal WorkshopSaveImport(SaveAccess access, LauncherSettings settings, WorkshopSaveScope scope, string root, SaveSlot source,
        IReadOnlyList<SaveFolderMapping> choices, CancellationToken ct)
    {
        _access = access;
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
        bool confirmedReplace = false) => ImportCoreAsync(slotNumber, ct, confirmedReplace, null);

    // Called only after the player confirms the displayed local/cloud pair.
    internal Task<SaveOperationResult> ImportBeforeLaunchAsync(int number, IDisposable operation,
        Func<bool> current, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(operation);
        ArgumentNullException.ThrowIfNull(current);
        return ImportCoreAsync(number, ct, true, new(operation, () => current() && _scope.Matches(_access.ReadSettings())));
    }

    private Task<SaveOperationResult> ImportCoreAsync(int slotNumber, CancellationToken ct,
        bool confirmedReplace, LaunchSaveWrite? launch)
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
        return LauncherSaves.ImportSaveFoldersAsync(_access, _settings, _scope.Root, [selection], ct, launch: launch);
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
    internal const int CloudPackageLimit = 32 * 1024 * 1024;

    // Only the four save payload entries are embedded. Resolve the destination
    // from the local player profile using the same checks as a single-slot import.
    internal static async Task<WorkshopSaveImport> StagePrologueAsync(SaveAccess access, LauncherSettings settings, CancellationToken ct)
    {
        const string digest = "621EF4181C9694A99C5ACEF40241285FF77C07CF8B2975777E88A45D0C5572C7";
        using var stream = typeof(LauncherSaves).Assembly.GetManifestResourceStream("LauncherVI.Prologue");
        if (stream is null || stream.Length is <= 0 or > WorkshopPackageLimit)
            throw new InvalidDataException("Missing or invalid embedded prologue.");
        byte[] bytes = new byte[(int)stream.Length];
        await stream.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
        var preview = await StageWorkshopSaveAsync(access, bytes, digest, settings, ct).ConfigureAwait(false);
        if (preview.IsPrologue) return preview;
        preview.Dispose();
        throw new InvalidDataException("Expected a prologue autosave.");
    }

    private static bool SlotPackageEntry(string name, long size, int limit) => name switch
    {
        "0" => size > 4 && size <= limit,
        "1" => size >= 0x24 && size <= limit,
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

    // A partial result is useful for a manual picker, but cannot be a baseline for
    // unattended uploads. Require a complete scan of one local player or a new root.
    internal static (string? Player, List<SaveSlot> Slots)? CloudRunSlots(string root, CancellationToken ct)
    {
        if (!TryLocalSavePath(root, out string full, allowMissing: true) || InsideSaveContainer(full)) return null;
        var budget = new FolderBudget(ct);
        List<FileSystemInfo> entries;
        try { entries = budget.Read(new DirectoryInfo(full)); }
        catch (DirectoryNotFoundException) { return (null, []); }
        string? player = null;
        var slots = new List<SaveSlot>();
        foreach (var provider in entries.Where(e => ProviderPattern.IsMatch(e.Name)))
        {
            if (provider is not DirectoryInfo directory || !SafeSaveEntry(provider)) return null;
            foreach (var user in budget.Read(directory).OfType<DirectoryInfo>())
            {
                if (player is not null || !SafeSaveEntry(user) || IsTemporaryContainer(user.Name) ||
                    ContainerPattern.IsMatch(user.Name)) return null;
                player = user.FullName;
                foreach (var entry in budget.Read(user))
                {
                    if (!IsSafeSlotId(entry.Name)) continue;
                    if (entry is not DirectoryInfo slot || !SafeSaveEntry(slot) ||
                        ReadFolderSlot(slot, budget) is not { } current ||
                        current.SlotNumber is not (>= 0 and <= ManualSlotCount) ||
                        current.Id != SaveFolderSlotId(current.SlotNumber.Value)) return null;
                    slots.Add(current);
                }
            }
        }
        return (player, slots);
    }

    // Keep the launch lease and cross-process mutex only while taking the snapshot.
    // No network request or user interaction runs under either lock.
    internal static byte[] PackCloudSave(SaveAccess access, LauncherSettings settings, WorkshopSaveScope scope,
        SaveSlot selected, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var lease = access.Operations.TryEnter();
        using var mutex = new Mutex(false, SaveMutationMutex);
        if (lease is null || !TryAcquireSaveMutex(mutex)) throw new InvalidOperationException("Save operation busy.");
        try
        {
            if (!scope.Matches(settings) || !scope.Matches(access.ReadSettings()) ||
                !scope.ShareableSlots().Any(s => s.Id == selected.Id && SavePathComparer.Equals(s.Dir, selected.Dir)))
                throw new WorkshopSaveChangedException();
            var bytes = PackSlotPackage(access, selected, CloudPackageLimit, preserveTime: true, ct);
            ct.ThrowIfCancellationRequested();
            if (!scope.Matches(settings) || !scope.Matches(access.ReadSettings())) throw new WorkshopSaveChangedException();
            return bytes;
        }
        finally { mutex.ReleaseMutex(); }
    }

    internal static byte[] PackWorkshopSave(SaveAccess access, SaveSlot selected, CancellationToken ct) =>
        PackSlotPackage(access, selected, WorkshopPackageLimit, preserveTime: false, ct);

    // Both services receive only the newest complete version, with no account or
    // local paths. The public Workshop also strips the original write time.
    private static byte[] PackSlotPackage(SaveAccess access, SaveSlot selected, int limit, bool preserveTime,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (McpToolHelpers.DetectRunningGameProcesses(access.ReadSettings()).Running)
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
            !SafeSaveEntry(file) || !SlotPackageEntry(file.Name, file.Length, limit)) ||
            files.Cast<FileInfo>().Sum(f => f.Length) > limit)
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
                // ZIP has no time zone. Cloud packages store the save time as UTC.
                entry.LastWriteTime = preserveTime && current.Modified.Year is >= 1980 and <= 2107
                    ? new DateTimeOffset(current.Modified, TimeSpan.Zero)
                    : new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);
                using var output = entry.Open();
                input.CopyTo(output);
            }
        }
        if (bytes.Length > limit) throw new InvalidDataException("Save too large.");
        var after = ReadFolderSlot(new(path), budget);
        if (after is null || after.Version != current.Version || after.Modified != current.Modified ||
            after.CleanTitle != current.CleanTitle || McpToolHelpers.DetectRunningGameProcesses(access.ReadSettings()).Running)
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

    internal static Task<WorkshopSaveImport> StageWorkshopSaveAsync(SaveAccess access, byte[] bytes, string sha256,
        LauncherSettings settings, CancellationToken ct, WorkshopSaveScope? scope = null) =>
        StageSlotPackageAsync(access, bytes, sha256, settings, ct, scope, WorkshopPackageLimit, null);

    internal static Task<WorkshopSaveImport> StageCloudSaveAsync(SaveAccess access, byte[] bytes, string sha256,
        string slotId, LauncherSettings settings, CancellationToken ct, WorkshopSaveScope? scope = null) =>
        StageSlotPackageAsync(access, bytes, sha256, settings, ct, scope, CloudPackageLimit, slotId ?? string.Empty);

    private static async Task<WorkshopSaveImport> StageSlotPackageAsync(SaveAccess access, byte[] bytes, string sha256,
        LauncherSettings settings, CancellationToken ct, WorkshopSaveScope? scope, int limit, string? expectedSlotId)
    {
        ct.ThrowIfCancellationRequested();
        if (bytes.Length == 0 || bytes.Length > limit ||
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
                !SlotPackageEntry(e.FullName, e.Length, limit) || e.CompressedLength != e.Length) ||
            zip.Entries.Select(e => e.FullName).Distinct(StringComparer.Ordinal).Count() != zip.Entries.Count ||
            zip.Entries.Sum(e => e.Length) > limit ||
            zip.GetEntry("manifest") is not { } manifest || zip.GetEntry("0") is null || zip.GetEntry("1") is null)
            throw new InvalidDataException("Invalid workshop archive.");
        string slotId = WorkshopSlotId(manifest);
        if (expectedSlotId is not null && slotId != expectedSlotId)
            throw new InvalidDataException("Cloud save slot does not match its listing.");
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
            if (expectedSlotId is not null)
                File.SetLastWriteTimeUtc(Path.Combine(version, "0"),
                    DateTime.SpecifyKind(zip.GetEntry("0")!.LastWriteTime.DateTime, DateTimeKind.Utc));
            CheckWorkshopVersion(path, slotId[..8], version, ct);
            var source = ListSlotsReadOnly(stage).Single();
            var choices = MapSaveFolderSlots(target, source, existing, ct);
            if (!scope.Matches(settings)) throw new WorkshopSaveChangedException();
            return new WorkshopSaveImport(access, settings, scope, stage, source, choices, ct);
        }
        catch
        {
            LauncherPaths.DeleteTree(stage);
            throw;
        }
    }
}
