using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace LauncherVI.Engine;

internal static partial class LauncherSaves
{
    // The native port ignores *_DATA_DIR. This is its fixed local player, not a
    // launcher save profile or one of the numeric VIctory provider directories.
    private const string CnfPlayer = "000900002C4E0001";
    private const string CnfArchiveRoot = "GameSave/" + CnfPlayer + "/";
    internal static bool IsCnf(string? repo) =>
        string.Equals(repo, "recklessfish/cnf-v2", StringComparison.OrdinalIgnoreCase);

    // Only the isolated test assembly supplies this partial method.
    static partial void UseCnfFixture(ref string path);
    internal static string CnfSavesDir
    {
        get
        {
            string path = string.IsNullOrWhiteSpace(LocalAppDataDir) ? string.Empty :
                Path.Combine(LocalAppDataDir, "cnf", "GameSave", CnfPlayer);
            UseCnfFixture(ref path);
            return path;
        }
    }

    private static bool InCnfSaves(string path) =>
        Path.IsPathFullyQualified(path) && CnfSavesDir.Length > 0 &&
        LauncherPaths.IsInside(Path.GetDirectoryName(CnfSavesDir)!, path);

    private static readonly Regex CnfService = new(@"\Ascid-(?:[A-Za-z0-9.-]|%[a-fA-F0-9]{2}){1,64}(?<!\.)\z");
    private static readonly Regex CnfContainer = new(@"\A[0-9a-f]{16}\z");
    private static readonly Regex CnfBlob = new(@"\A(?:manifest|0|[1-9][0-9]{0,5})\z");

    // Native manifests store two strings followed by an explicit count. Blob
    // indices follow the names in that list, including header-first imports.
    private static (string Name, string Data, string Header, int Count, List<string> Manifest)? CnfManifest(
        Stream input, long size, string hash)
    {
        if (size is <= 0 or > 8256) return null;
        try
        {
            using var reader = new BinaryReader(input, Encoding.UTF8, leaveOpen: true);
            var utf8 = new UTF8Encoding(false, true);
            string ReadName()
            {
                int count = reader.ReadInt32();
                if (count is < 0 or > 4096) throw new InvalidDataException();
                var bytes = reader.ReadBytes(count);
                if (bytes.Length != count) throw new EndOfStreamException();
                return utf8.GetString(bytes);
            }
            string name = ReadName();
            if (name.Length != 8 || !name.StartsWith("SARC", StringComparison.Ordinal) ||
                !int.TryParse(name.AsSpan(4), NumberStyles.None, CultureInfo.InvariantCulture, out int n) ||
                n is < 0 or > ManualSlotCount || SaveFolderSlotId(n) != name + "~" + hash) return null;
            var manifest = new List<string> { name, ReadName() };
            int blobs = reader.ReadInt32();
            if (blobs is < 2 or > 64) return null;
            var fields = new Dictionary<string, string>(StringComparer.Ordinal);
            for (int i = 0; i < blobs; i++)
            {
                string field = ReadName();
                if (field.Length == 0 || !fields.TryAdd(field, i.ToString(CultureInfo.InvariantCulture))) return null;
                manifest.Add(field);
            }
            if (input.ReadByte() != -1 || !fields.TryGetValue("Save Game Data", out var data) ||
                !fields.TryGetValue("Save Game Header", out var header)) return null;
            return (name, data, header, blobs, manifest);
        }
        catch (Exception ex) when (ex is EndOfStreamException or DecoderFallbackException or InvalidDataException)
        {
            return null;
        }
    }

    private static ulong? CnfVersion(string name) => name.StartsWith('v') &&
        ulong.TryParse(name.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out var number) &&
        name == "v" + number.ToString(CultureInfo.InvariantCulture) ? number : null;

    private static readonly HashSet<string> CnfSlotHashes = Enumerable.Range(0, ManualSlotCount + 1)
        .Select(n => SaveFolderSlotId(n)[9..]).ToHashSet(StringComparer.Ordinal);

    private static bool CompleteCnfFiles(int count, string data, string header, IReadOnlyDictionary<string, long> sizes) =>
        sizes.Count == count + 1 && Enumerable.Range(0, count).All(i =>
            sizes.ContainsKey(i.ToString(CultureInfo.InvariantCulture))) && sizes[data] > 0 && sizes[header] > 0;

    private sealed record CnfFrame(DirectoryInfo Version, List<FileInfo> Files, SaveSlot? Slot);

    private static CnfFrame CnfReadFrame(DirectoryInfo version, FolderBudget budget, bool exact = false)
    {
        if (!SafeSaveEntry(version)) throw new InvalidDataException();
        var entries = budget.Read(version);
        var files = entries.OfType<FileInfo>().Where(f => CnfBlob.IsMatch(f.Name)).ToList();
        if (exact && files.Count != entries.Count || files.Any(f => !SafeSaveEntry(f) || f.Length > MaxSlotBytes))
            throw new InvalidDataException();
        if (files.Count == 0) return new(version, files, null);
        var container = version.Parent!;
        var indexed = files.ToDictionary(f => f.Name, StringComparer.Ordinal);
        if (!indexed.TryGetValue("manifest", out var manifest)) throw new InvalidDataException();
        using var stream = manifest.OpenRead();
        if (CnfManifest(stream, stream.Length, container.Name) is not { } spec ||
            !CompleteCnfFiles(spec.Count, spec.Data, spec.Header, files.ToDictionary(f => f.Name, f => f.Length)))
            throw new InvalidDataException();
        var data = indexed[spec.Data];
        string title = ReadTitle(indexed[spec.Header].FullName);
        return new(version, files, new SaveSlot
        {
            Id = spec.Name, Dir = container.FullName, Version = version.Name, Manifest = spec.Manifest,
            Provider = CnfPlayer, User = container.Parent!.Name, Size = data.Length,
            Title = title, HasHeaderTitle = title.Length > 0, Modified = data.LastWriteTimeUtc,
        });
    }

    private static List<DirectoryInfo> CnfVersions(DirectoryInfo container, FolderBudget budget, bool exact = false)
    {
        if (!SafeSaveEntry(container)) throw new InvalidDataException();
        var entries = budget.Read(container);
        // A second spelling of a valid number could hide a newer or duplicate slot.
        // Truly out-of-range names cannot be native versions and remain ignored.
        if (entries.OfType<DirectoryInfo>().Any(d => VersionPattern.IsMatch(d.Name) &&
            ulong.TryParse(d.Name.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out _) &&
            CnfVersion(d.Name) == null)) throw new InvalidDataException();
        var versions = entries.OfType<DirectoryInfo>().Where(d => CnfVersion(d.Name).HasValue)
            .OrderByDescending(d => CnfVersion(d.Name)).ToList();
        if (exact && (versions.Count != entries.Count || versions.Count == 0)) throw new InvalidDataException();
        return versions;
    }

    private static List<DirectoryInfo> CnfServices(string root, FolderBudget budget)
    {
        if (!TryLocalSavePath(root, out var full, allowMissing: true) || Path.GetFileName(full) != CnfPlayer)
            throw new InvalidDataException();
        if (!Directory.Exists(full)) return [];
        var services = new List<DirectoryInfo>();
        foreach (var entry in budget.Read(new(full)).Where(d => d.Name.StartsWith("scid-", StringComparison.OrdinalIgnoreCase)))
        {
            if (entry is not DirectoryInfo dir || !CnfService.IsMatch(dir.Name) || !SafeSaveEntry(dir))
                throw new InvalidDataException();
            services.Add(dir);
        }
        return services;
    }

    internal static (string? Player, List<SaveSlot> Slots)? CnfCloudSlots(string root, CancellationToken ct,
        bool skipDamaged = false)
    {
        try
        {
            ct.ThrowIfCancellationRequested();
            var budget = new FolderBudget(ct);
            var services = CnfServices(root, budget);
            if (services.Count > 1) return null;
            if (services.Count == 0) return (null, []);
            var slots = new List<SaveSlot>();
            foreach (var item in budget.Read(services[0]))
            {
                if (!CnfSlotHashes.Contains(item.Name.ToLowerInvariant())) continue;
                if (item is not DirectoryInfo container || !CnfSlotHashes.Contains(item.Name) || !SafeSaveEntry(item))
                    return null;
                try
                {
                    var version = CnfVersions(container, budget).FirstOrDefault();
                    if (version != null && CnfReadFrame(version, budget).Slot is { } slot) slots.Add(slot);
                }
                catch (Exception error) when (skipDamaged && (SaveIoError(error) || error is InvalidDataException))
                {
                    // Manual rescue can copy a different, intact slot. Automatic
                    // comparison and writes require the complete service profile.
                }
            }
            return (services[0].FullName, slots);
        }
        catch (Exception error) when (SaveIoError(error) || error is InvalidDataException) { return null; }
    }

    internal static SlotList ReadCnfChoices(string root)
    {
        var rows = new List<SlotChoice>();
        if (!TryLocalSavePath(root, out var full) || Path.GetFileName(full) != CnfPlayer)
            return new(root, false, false, rows);
        var budget = new FolderBudget(default);
        foreach (var service in FolderChildren(new(full), budget).Where(d => CnfService.IsMatch(d.Name)))
        foreach (var container in FolderChildren(service, budget).Where(d => CnfSlotHashes.Contains(d.Name)))
        {
            try
            {
                var version = CnfVersions(container, budget).FirstOrDefault();
                if (version != null && CnfReadFrame(version, budget).Slot is { } slot)
                    rows.Add(new(full, "CNF", slot, false, false));
            }
            catch (Exception error) when (SaveIoError(error) || error is InvalidDataException) { }
        }
        return new(full, true, rows.Count != 0, rows.OrderByDescending(x => x.Slot.Modified).ToList());
    }

    // Never include system/settings containers. Empty native versions suppress older progress.
    internal static void WriteCnfArchive(string root, Stream output, string? selected)
    {
        var budget = new FolderBudget(default, discovery: false);
        using var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true);
        foreach (var service in CnfServices(root, budget))
        foreach (var container in budget.Read(service).OfType<DirectoryInfo>().Where(d => CnfSlotHashes.Contains(d.Name)))
        {
            if (selected != null && !SavePathComparer.Equals(container.FullName, selected)) continue;
            var versions = CnfVersions(container, budget);
            List<CnfFrame> frames;
            try { frames = versions.Select(d => CnfReadFrame(d, budget)).ToList(); }
            catch (InvalidDataException) when (selected is null) { continue; }
            if (frames.All(f => f.Slot is null)) continue;
            foreach (var frame in frames)
            {
                string prefix = $"{CnfArchiveRoot}{service.Name}/{container.Name}/{frame.Version.Name}/";
                if (frame.Files.Count == 0) zip.CreateEntry(prefix);
                foreach (var file in frame.Files)
                {
                    if (!TryLocalSavePath(frame.Version.FullName, out _) ||
                        !LauncherPaths.TryResolveFileInside(root, Path.GetRelativePath(root, file.FullName), out var path))
                        throw new InvalidDataException();
                    budget.CountBytes(file.Length);
                    zip.CreateEntryFromFile(path, prefix + file.Name);
                }
            }
        }
    }

    private static BackupInfo InspectCnfArchive(ZipArchive zip)
    {
        var frames = new Dictionary<(string Service, string Hash, ulong Version), Dictionary<string, ZipArchiveEntry>>();
        var names = new HashSet<string>(SavePathComparer);
        var services = new Dictionary<string, string>(SavePathComparer);
        long bytes = 0;
        int fileCount = 0;
        foreach (var file in zip.Entries)
        {
            if (!file.FullName.StartsWith(CnfArchiveRoot, StringComparison.Ordinal) ||
                !names.Add(file.FullName) || file.Length > MaxSlotBytes ||
                (file.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0 ||
                (file.ExternalAttributes >>> 28) is not (0 or 4 or 8)) throw new InvalidDataException();
            string[] parts = file.FullName[CnfArchiveRoot.Length..].Split('/');
            if (parts.Length != 4 || !CnfService.IsMatch(parts[0]) || !CnfSlotHashes.Contains(parts[1]) ||
                CnfVersion(parts[2]) is not { } version ||
                (parts[3].Length == 0 ? file.Length != 0 || (file.ExternalAttributes >>> 28) == 8 :
                    !CnfBlob.IsMatch(parts[3]) || (file.ExternalAttributes >>> 28) == 4 ||
                    (file.ExternalAttributes & (int)FileAttributes.Directory) != 0)) throw new InvalidDataException();
            if (!services.TryAdd(parts[0], parts[0]) && services[parts[0]] != parts[0]) throw new InvalidDataException();
            if (parts[3].Length != 0) fileCount++;
            bytes = checked(bytes + file.Length);
            if (bytes > LauncherArchive.MaxExpandedBytes) throw new InvalidDataException();
            var key = (parts[0], parts[1], version);
            if (!frames.TryGetValue(key, out var entries)) frames.Add(key, entries = new());
            entries.Add(parts[3], file);
        }
        int slots = 0;
        var containers = frames.GroupBy(f => (f.Key.Service, f.Key.Hash)).ToArray();
        if (containers.Length > MaxFolderSelections) throw new InvalidDataException();
        foreach (var container in containers)
        {
            bool history = false;
            ulong latest = container.Max(f => f.Key.Version);
            foreach (var (key, files) in container)
            {
                if (files.Count == 1 && files.ContainsKey("")) continue;
                if (!files.TryGetValue("manifest", out var manifest)) throw new InvalidDataException();
                using var source = manifest.Open();
                if (CnfManifest(source, manifest.Length, key.Hash) is not { } spec ||
                    !CompleteCnfFiles(spec.Count, spec.Data, spec.Header, files.ToDictionary(f => f.Key, f => f.Value.Length)))
                    throw new InvalidDataException();
                history = true;
                if (key.Version == latest) slots++;
            }
            if (!history) throw new InvalidDataException();
        }
        // A safety backup may consist entirely of deleted slots with valid history.
        // They count as zero current saves but their native version markers matter.
        return new(fileCount, slots, bytes, containers.Length > 0 ? "cnf" : "no_save_slots");
    }

    private static string CnfHash(string path, string? copy, FolderBudget budget, CancellationToken ct)
    {
        if (!TryLocalSavePath(path, out var full) || !CnfSlotHashes.Contains(Path.GetFileName(full)))
            throw new InvalidDataException();
        var dir = new DirectoryInfo(full);
        var versions = CnfVersions(dir, budget, exact: true);
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        bool history = false;
        foreach (var version in versions)
        {
            var frame = CnfReadFrame(version, budget, exact: true);
            history |= frame.Slot != null;
            foreach (var f in frame.Files.OrderBy(f => f.Name, StringComparer.Ordinal))
                digest.AppendData(BitConverter.GetBytes(f.LastWriteTimeUtc.Ticks));
        }
        if (!history) throw new InvalidDataException();
        digest.AppendData(Encoding.UTF8.GetBytes(CopyVersionTree(dir, copy, budget, ct)));
        return Convert.ToHexString(digest.GetHashAndReset());
    }

    private static void CheckCnfIdentity(SaveSlot slot)
    {
        if (slot.SlotNumber is not int n || n > ManualSlotCount || slot.Provider != CnfPlayer ||
            !CnfService.IsMatch(slot.User) || SaveFolderSlotId(n) != slot.Id + "~" + Path.GetFileName(slot.Dir) ||
            Path.GetFileName(Path.GetDirectoryName(slot.Dir)) != slot.User || CnfVersion(slot.Version) == null)
            throw new InvalidDataException();
    }

    internal static string CnfSlotFingerprint(SaveSlot slot, CancellationToken ct = default)
    {
        CheckCnfIdentity(slot);
        return CnfHash(slot.Dir, null, new(ct, false), ct);
    }

    // A deleted slot can still have complete historical versions and an empty
    // newest directory. Never equate it with a path that has never existed.
    internal static string CnfDestinationFingerprint(string root, string relative, CancellationToken ct)
    {
        var parts = relative.Split('\\', '/');
        if (parts.Length != 2 || !CnfService.IsMatch(parts[0]) || !CnfSlotHashes.Contains(parts[1]) ||
            !SavePathComparer.Equals(root, CnfSavesDir)) throw new InvalidDataException();
        string dest = Path.Combine(root, relative);
        if (!TryLocalSavePath(dest, out _, allowMissing: true) || HasPendingSlotRollback(dest))
            throw new InvalidDataException();
        if (!Directory.Exists(dest)) return "";
        var budget = new FolderBudget(ct, false);
        var latest = CnfVersions(new(dest), budget, exact: true)[0];
        if (CnfReadFrame(latest, budget, exact: true).Slot != null) throw new InvalidDataException();
        return CnfHash(dest, null, budget, ct);
    }

    internal static (string RelativePath, SaveSlot? Existing) CnfTarget(string root, SaveSlot source, CancellationToken ct)
    {
        CheckCnfIdentity(source);
        if (CnfCloudSlots(root, ct) is not { } profile) throw new InvalidDataException();
        string service = profile.Player == null ? source.User : Path.GetFileName(profile.Player);
        string relative = Path.Combine(service, Path.GetFileName(source.Dir));
        string dest = Path.Combine(root, relative);
        var existing = profile.Slots.SingleOrDefault(s => SavePathComparer.Equals(s.Dir, dest));
        if (HasPendingSlotRollback(dest) || !TryLocalSavePath(dest, out _, allowMissing: true))
            throw new InvalidDataException();
        if (existing == null) _ = CnfDestinationFingerprint(root, relative, ct);
        return (relative, existing);
    }

    private sealed record CnfWrite(string Source, string Destination, string? ExpectedSource = null,
        string? ExpectedDestination = null);
    private sealed record CnfStaged(CnfWrite Write, string Stage, string Incoming, string Original);

    private static SaveOperationResult CnfChanged() =>
        SaveOperationResult.Fail("目录或存档已变化，请重新确认。", "SaveChanged");

    // NTFS can update a parent's cached write time after the last child handle closes.
    // Bind to directory membership and the exact file bytes and timestamps instead.
    private static (string Path, long Modified, string? Hash)[] CnfSnapshot(string target, CancellationToken ct) =>
        SnapshotRestoreTarget(target, ct).Select(e => (e.Path, e.Hash == null ? 0L : e.Modified, e.Hash)).ToArray();

    internal static Task<SaveOperationResult> ImportCnfSlotAsync(SaveAccess access, LauncherSettings settings,
        string target, SaveFolderSelection selection, CancellationToken ct, LaunchSaveWrite? launch = null) =>
        RunFolderMutationAsync(access, () =>
        {
            if (!IsCnf(settings.Ui.SelectedRepo) || !SavePathComparer.Equals(target, CnfSavesDir) ||
                !TryLocalSavePath(selection.Root, out var source) || Path.GetFileName(source) != CnfPlayer ||
                SavePathsOverlap(source, target) || selection.TargetSlot != selection.Slot.SlotNumber ||
                selection.ConfirmedSourceHash is null || selection.ConfirmedDestinationHash is null ||
                !SavePathComparer.Equals(selection.Slot.Dir, Path.Combine(source, selection.Slot.User,
                    Path.GetFileName(selection.Slot.Dir)))) return CnfChanged();
            var slot = selection.Slot;
            var (relative, existing) = CnfTarget(target, slot, ct);
            if (!SavePathComparer.Equals(relative, selection.ConfirmedRelativePath) ||
                selection.Replace != (existing != null) ||
                (existing == null && CnfDestinationFingerprint(target, relative, ct) != selection.ConfirmedDestinationHash) ||
                CnfVersions(new(slot.Dir), new(ct), exact: true) is not [{ Name: var version }] || version != slot.Version)
                return CnfChanged();
            var write = new CnfWrite(slot.Dir, Path.Combine(target, relative), selection.ConfirmedSourceHash,
                selection.ConfirmedDestinationHash);
            return ApplyCnfWrites(settings, target, [write], ct, () => launch?.StillCurrent() != false,
                null, null);
        }, ct, launch?.Operation);

    private static string CnfWork(string target)
    {
        string work = Path.Combine(Path.GetDirectoryName(target)!, ".vi-cnf-" + Guid.NewGuid().ToString("N"));
        if (!TryLocalSavePath(work, out _, allowMissing: true) || Path.Exists(work)) throw new InvalidDataException();
        Directory.CreateDirectory(work);
        return work;
    }

    // Use the already validated and locked archive. Do not hand a native save to
    // an external extractor or allow a forged length to exhaust the destination.
    private static void ExtractCnf(Stream input, string work, CancellationToken ct)
    {
        using (var zip = new ZipArchive(input, ZipArchiveMode.Read, leaveOpen: true))
        {
            var buffer = new byte[81920];
            foreach (var entry in zip.Entries)
            {
                ct.ThrowIfCancellationRequested();
                string file = Path.GetFullPath(Path.Combine(work, entry.FullName));
                if (!LauncherPaths.IsInside(work, file)) throw new InvalidDataException();
                string parent = entry.Name.Length == 0 ? file : Path.GetDirectoryName(file)!;
                if (!TryLocalSavePath(parent, out _, allowMissing: true)) throw new InvalidDataException();
                Directory.CreateDirectory(parent);
                using var source = entry.Open();
                if (entry.Name.Length != 0)
                {
                    using var output = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    for (long remaining = entry.Length; remaining > 0;)
                    {
                        ct.ThrowIfCancellationRequested();
                        int count = source.Read(buffer, 0, (int)Math.Min(buffer.Length, remaining));
                        if (count == 0) throw new InvalidDataException();
                        output.Write(buffer, 0, count);
                        remaining -= count;
                    }
                }
                if (source.ReadByte() != -1) throw new InvalidDataException();
            }
        }
        input.Position = 0;
        VerifySaveZipAsync(input, work, ct).GetAwaiter().GetResult();
    }

    private static SaveOperationResult RestoreCnf(LauncherSettings settings, string archive, string? savesDir,
        Action<string>? progress, CancellationToken ct, Func<bool>? current, BackupInfo? confirmed)
    {
        if (!IsCnf(settings.Ui.SelectedRepo) ||
            !TryLocalSavePath(savesDir ?? CnfSavesDir, out var target, allowMissing: true) ||
            !SavePathComparer.Equals(target, CnfSavesDir) || !archive.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ||
            !Path.IsPathFullyQualified(archive) || InCnfSaves(archive) || !SafeSaveEntry(new FileInfo(archive)) ||
            !TryLocalSavePath(Path.GetDirectoryName(archive)!, out _))
            return SaveOperationResult.Fail("存档目录不可用。", "SaveInvalid");
        using var held = File.OpenRead(archive);
        var info = InspectBackup(archive);
        if (confirmed != null && confirmed != info) return CnfChanged();
        if (info.Status != "cnf") return SaveOperationResult.Fail("备份格式与当前端口不匹配。", "SaveInvalid");
        var sameSelection = WatchSelection(settings);
        string backup = BackupDirOf(settings);
        var initial = CnfSnapshot(target, ct);
        string work = CnfWork(target);
        try
        {
            progress?.Invoke("正在解压备份…");
            ExtractCnf(held, work, ct);
            string source = Path.Combine(work, "GameSave", CnfPlayer);
            var budget = new FolderBudget(ct, false);
            var local = CnfServices(target, budget);
            var incoming = CnfServices(source, budget);
            List<CnfWrite> writes = [];
            int slots = 0;
            foreach (var service in incoming)
            {
                // Exact IDs retain their own namespace. Cross-machine remapping is
                // permitted only between two unambiguous single-service layouts.
                string? mapped = local.SingleOrDefault(s => s.Name == service.Name)?.Name;
                if (mapped is null && local.Count > 0)
                {
                    if (incoming.Count != 1 || local.Count != 1)
                        return SaveOperationResult.Fail("目标档案不唯一。", "SaveConflict");
                    mapped = local[0].Name;
                }
                foreach (var container in budget.Read(service).OfType<DirectoryInfo>())
                {
                    string dest = Path.Combine(target, mapped ?? service.Name, container.Name);
                    var latest = CnfVersions(container, budget, exact: true)[0];
                    if (CnfReadFrame(latest, budget, exact: true).Slot != null) slots++;
                    else if (Path.Exists(dest)) continue; // An empty marker never erases another machine's progress.
                    writes.Add(new(container.FullName, dest));
                }
            }
            if (slots != info.SlotCount || !initial.SequenceEqual(CnfSnapshot(target, ct))) return CnfChanged();
            if (writes.Count == 0) return SaveOperationResult.Fail("备份中没有可还原的进度。", "SaveConflict");
            return ApplyCnfWrites(settings, target, writes, ct,
                () => sameSelection() && backup == BackupDirOf(settings) && current?.Invoke() != false,
                archive, progress);
        }
        finally { LauncherPaths.DeleteTree(work); }
    }

    // RunFolderMutationAsync owns the operation lease and the thread-affine save mutex.
    // Every nested replacement retains its old directory until the final consent check.
    private static SaveOperationResult ApplyCnfWrites(LauncherSettings settings, string target,
        List<CnfWrite> writes, CancellationToken ct, Func<bool> current, string? archive, Action<string>? progress)
    {
        if (writes.Count is < 1 or > MaxFolderSelections ||
            writes.Select(w => w.Destination).Distinct(SavePathComparer).Count() != writes.Count)
            return SaveOperationResult.Fail("目标档案不唯一。", "SaveConflict");
        string backupDir = BackupDirOf(settings);
        bool Current() => IsCnf(settings.Ui.SelectedRepo) && SavePathComparer.Equals(target, CnfSavesDir) &&
            BackupDirOf(settings) == backupDir && current();
        if (!Current()) return CnfChanged();
        if (Mcp.McpToolHelpers.DetectRunningGameProcesses(settings).Running) return FolderBusy();
        var initial = CnfSnapshot(target, ct);
        var staged = new List<CnfStaged>();
        var created = new Stack<string>();
        string work = CnfWork(target);
        try
        {
            var budget = new FolderBudget(ct, false);
            foreach (var write in writes)
            {
                ct.ThrowIfCancellationRequested();
                string dest = write.Destination;
                if (!LauncherPaths.IsInside(target, dest) || !TryLocalSavePath(dest, out _, allowMissing: true) ||
                    HasPendingSlotRollback(dest) || Path.GetFileName(write.Source) != Path.GetFileName(dest))
                    return CnfChanged();
                string original = Directory.Exists(dest) ? CnfHash(dest, null, budget, ct) : "";
                if (write.ExpectedDestination != null && original != write.ExpectedDestination) return CnfChanged();
                string stage = Path.Combine(work, staged.Count.ToString(CultureInfo.InvariantCulture), Path.GetFileName(dest));
                string incoming = CnfHash(write.Source, stage, budget, ct);
                if (write.ExpectedSource != null && incoming != write.ExpectedSource) return CnfChanged();
                staged.Add(new(write, stage, incoming, original));
            }

            SaveOperationResult? Check()
            {
                ct.ThrowIfCancellationRequested();
                if (!Current() || !initial.SequenceEqual(CnfSnapshot(target, ct))) return CnfChanged();
                return Mcp.McpToolHelpers.DetectRunningGameProcesses(settings).Running ? FolderBusy() : null;
            }
            string safetyFile = "";
            int replaced = staged.Count(w => w.Original.Length != 0);
            if (replaced > 0)
            {
                if (!TryLocalSavePath(backupDir, out var backupRoot, allowMissing: true) ||
                    SavePathsOverlap(target, backupRoot) || writes.Any(w => SavePathsOverlap(w.Source, backupRoot)))
                    return SaveOperationResult.Fail("备份位置不可用。", "SaveBackup");
                progress?.Invoke("正在备份当前存档…");
                if (Check() is { } changed) return changed;
                var safety = Backup(settings, target, "before-restore", preserveArchive: archive, beforePublish: Check);
                if (!safety.Ok) return safety.FailureOperation != null ? safety : SaveOperationResult.Fail(safety.Error, "SaveBackup");
                safetyFile = safety.File;
            }
            if (Check() is { } failure) return failure;
            void Commit(int index)
            {
                ct.ThrowIfCancellationRequested();
                if (!Current()) throw new SaveConsentChangedException();
                ct.ThrowIfCancellationRequested();
                if (index == staged.Count) return;
                var (write, stage, incoming, original) = staged[index];
                string dest = write.Destination;
                if (!TryLocalSavePath(dest, out _, allowMissing: true) || HasPendingSlotRollback(dest) ||
                    (original.Length == 0 ? Path.Exists(dest) : CnfHash(dest, null, new(ct, false), ct) != original) ||
                    CnfHash(stage, null, new(ct, false), ct) != incoming ||
                    CnfHash(write.Source, null, new(ct, false), ct) != incoming)
                    throw new SaveConsentChangedException();
                string service = Path.GetDirectoryName(dest)!;
                foreach (string dir in new[] { target, service })
                    if (!Directory.Exists(dir))
                    {
                        Directory.CreateDirectory(dir);
                        created.Push(dir);
                    }
                LauncherPaths.ReplaceDirectory(stage, dest, () => Commit(index + 1));
            }
            Commit(0);
            created.Clear();
            return new SaveOperationResult
            {
                Ok = true, File = safetyFile, SavesDir = target, Imported = staged.Count, Replaced = replaced,
                Slots = ReadCnfChoices(target).Slots.Select(r => r.Slot).ToList(),
            };
        }
        catch (SaveConsentChangedException) { return CnfChanged(); }
        finally
        {
            LauncherPaths.DeleteTree(work);
            while (created.TryPop(out var dir))
                try { Directory.Delete(dir); }
                catch (Exception error) when (SaveIoError(error)) { }
        }
    }
}
