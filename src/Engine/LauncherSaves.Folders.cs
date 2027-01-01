using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using LauncherVI.Mcp;

namespace LauncherVI.Engine;

internal sealed record SaveFolderScan(string Root, List<SaveSlot> Slots);
// A manual restore checks the same consent, but must acquire its own operation lease.
internal sealed record LaunchSaveWrite(IDisposable? Operation, Func<bool> StillCurrent);
internal sealed record SaveFolderSelection(string Root, SaveSlot Slot, bool Replace)
{
    internal int? TargetSlot { get; init; }
    internal string? ConfirmedRelativePath { get; init; }
    internal string? ConfirmedSourceHash { get; init; }
    // Empty means the destination was absent at confirmation.
    internal string? ConfirmedDestinationHash { get; init; }
}

internal sealed record SaveFolderMapping(string Provider, string User, string Id, int? SlotNumber,
    SaveSlot? Existing, bool Blocked)
{
    internal string RelativePath => Path.Combine(Provider, User, Id);
    internal CancellationToken Cancellation { get; init; }
    private string? _destinationHash;
    internal string DestinationHash => _destinationHash ??=
        Existing is null ? string.Empty : LauncherSaves.SaveFolderSlotFingerprint(Existing, Cancellation);
}

internal static partial class LauncherSaves
{
    internal const int ManualSlotCount = 15;
    internal const int MaxFolderSelections = 128;
    private const long MaxSlotBytes = 512L * 1024 * 1024;
    private static readonly StringComparer SavePathComparer = StringComparer.OrdinalIgnoreCase;

    // Discovery has a wall-clock budget. Copy and backup are allowed to take
    // longer, but are bounded in both number of entries and total bytes.
    private sealed class FolderBudget(CancellationToken ct, bool discovery = true)
    {
        private readonly Stopwatch timer = Stopwatch.StartNew();
        private int entries;
        private long bytes;

        internal List<FileSystemInfo> Read(DirectoryInfo directory)
        {
            ct.ThrowIfCancellationRequested();
            var result = new List<FileSystemInfo>();
            foreach (var item in directory.EnumerateFileSystemInfos())
            {
                ct.ThrowIfCancellationRequested();
                if (++entries > (discovery ? 50_000 : LauncherArchive.MaxEntries) ||
                    (discovery && timer.Elapsed >= TimeSpan.FromSeconds(5)))
                    throw new InvalidDataException("目录过大或扫描超时，请选择更接近存档的位置。");
                result.Add(item);
            }
            return result;
        }

        internal void CountBytes(long count)
        {
            if (count > LauncherArchive.MaxExpandedBytes - bytes)
                throw new InvalidDataException("存档总大小超出上限。");
            bytes += count;
        }
    }

    private static bool SafeSaveEntry(FileSystemInfo entry) =>
        (entry.Attributes & (FileAttributes.ReparsePoint | FileAttributes.System)) == 0 &&
        entry.Name.TrimEnd(' ', '.') == entry.Name && !entry.Name.Contains(':');

    private static bool SaveIoError(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException;

    private static bool IsTemporaryContainer(string name) =>
        name.StartsWith(StagePrefix, StringComparison.OrdinalIgnoreCase) ||
        name.Contains(".rollback-", StringComparison.OrdinalIgnoreCase);

    // Check ancestors from the drive down, so a selected path cannot bypass a
    // junction by naming one of its descendants. Do not enumerate volume roots.
    private static bool TryLocalSavePath(string path, out string full, bool allowMissing = false)
    {
        full = string.Empty;
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || path[1] != ':' ||
            path[2..].Split('/', '\\').Any(s => s.TrimEnd(' ', '.') != s || s.Contains(':')))
            return false;
        try
        {
            full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            if (Path.GetDirectoryName(full) is null) return false;
            foreach (var special in new[] { Environment.SpecialFolder.Windows, Environment.SpecialFolder.ProgramFiles,
                Environment.SpecialFolder.ProgramFilesX86 })
                if (LauncherPaths.IsInside(Environment.GetFolderPath(special), full)) return false;
            string current = Path.GetPathRoot(full)!;
            foreach (string segment in full[current.Length..].Split(Path.DirectorySeparatorChar))
            {
                current = Path.Combine(current, segment);
                if (IsTemporaryContainer(segment)) return false;
                FileAttributes attr;
                try { attr = File.GetAttributes(current); }
                catch (Exception ex) when (allowMissing && ex is DirectoryNotFoundException or FileNotFoundException)
                {
                    return true;
                }
                if ((attr & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.System)) != FileAttributes.Directory)
                    return false;
            }
            return true;
        }
        catch (Exception ex) when (SaveIoError(ex)) { return false; }
    }

    private static bool InsideSaveContainer(string path)
    {
        for (var dir = new DirectoryInfo(path); dir is not null; dir = dir.Parent)
            if (ContainerPattern.IsMatch(dir.Name)) return true;
        return false;
    }

    private static List<DirectoryInfo> FolderChildren(DirectoryInfo dir, FolderBudget budget)
    {
        try
        {
            return budget.Read(dir).OfType<DirectoryInfo>()
                .Where(child => SafeSaveEntry(child) && !IsTemporaryContainer(child.Name)).ToList();
        }
        catch (Exception ex) when (SaveIoError(ex)) { return []; }
    }

    private static SaveSlot? ReadFolderSlot(DirectoryInfo slot, FolderBudget budget)
    {
        try
        {
            DirectoryInfo? latest = null;
            int high = -1;
            foreach (var dir in budget.Read(slot).OfType<DirectoryInfo>())
            {
                var match = VersionPattern.Match(dir.Name);
                if (!match.Success) continue;
                if (!SafeSaveEntry(dir) || !int.TryParse(match.Groups[1].Value, out int version)) return null;
                if (version <= high) continue;
                high = version;
                latest = dir;
            }
            if (latest is null) return null;
            var files = budget.Read(latest);
            if (files.Any(f => !SafeSaveEntry(f))) return null;
            var blob = files.OfType<FileInfo>().FirstOrDefault(f => f.Name == "0");
            if (blob is null || blob.Length == 0 || blob.Length > MaxSlotBytes) return null;
            var manifestFile = files.OfType<FileInfo>().FirstOrDefault(f => SavePathComparer.Equals(f.Name, "manifest"));
            var manifest = manifestFile is { Length: <= 8256 } ? ReadManifest(manifestFile.FullName) : [];
            var header = files.OfType<FileInfo>().FirstOrDefault(f => f.Name == "1");
            var title = header is null ? string.Empty : ReadTitle(header.FullName);
            return new SaveSlot
            {
                Id = slot.Name, Dir = slot.FullName, Provider = slot.Parent!.Parent!.Name, User = slot.Parent.Name,
                Version = latest.Name, Manifest = manifest, Modified = blob.LastWriteTimeUtc, Size = blob.Length,
                HasHeaderTitle = title.Length > 0,
                Title = title.Length > 0 ? title : manifest.FirstOrDefault() ?? slot.Name,
            };
        }
        catch (Exception ex) when (SaveIoError(ex)) { return null; }
    }

    private static List<SaveSlot> ReadFolderRoot(List<DirectoryInfo> children, FolderBudget budget)
    {
        var slots = new List<SaveSlot>();
        foreach (var provider in children.Where(d => ProviderPattern.IsMatch(d.Name)))
        foreach (var user in FolderChildren(provider, budget).Where(d => !ContainerPattern.IsMatch(d.Name)))
        foreach (var slot in FolderChildren(user, budget))
            if (IsSafeSlotId(slot.Name) && ReadFolderSlot(slot, budget) is { } valid)
                slots.Add(valid);
        return slots.OrderByDescending(s => s.Modified).ThenBy(s => s.Dir, SavePathComparer).ToList();
    }

    internal static List<SaveSlot> ListSlotsReadOnly(string root)
    {
        if (!TryLocalSavePath(root, out var full) || InsideSaveContainer(full)) return [];
        var budget = new FolderBudget(default);
        try { return ReadFolderRoot(FolderChildren(new(full), budget), budget); }
        catch (InvalidDataException) { return []; }
    }

    internal static List<SaveFolderScan> ScanSaveFolders(string path, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!TryLocalSavePath(path, out var full)) return [];
        var start = new DirectoryInfo(full);
        var budget = new FolderBudget(ct);

        // Walk up from provider/user/Player/vN. Selecting one SARC (or its
        // version) must not silently select its siblings or a nested archive.
        DirectoryInfo? container = null;
        var ancestor = start;
        for (int i = 0; i <= 6 && ancestor is not null; i++, ancestor = ancestor.Parent)
        {
            if (ContainerPattern.IsMatch(ancestor.Name))
            {
                if (container is not null || i > 1 || (i == 1 && !VersionPattern.IsMatch(start.Name))) return [];
                container = ancestor;
            }
            if (!ProviderPattern.IsMatch(ancestor.Name) || ancestor.Parent is not { Parent: not null } root ||
                InsideSaveContainer(root.FullName)) continue;
            var slots = ReadFolderRoot(FolderChildren(root, budget), budget);
            if (slots.Count == 0) continue;
            if (container is not null && IsSafeSlotId(container.Name))
                slots = slots.Where(s => SavePathComparer.Equals(s.Dir, container.FullName)).ToList();
            return slots.Count == 0 ? [] : [new(root.FullName, slots)];
        }
        if (InsideSaveContainer(full)) return [];

        var found = new List<SaveFolderScan>();
        var queue = new Queue<(DirectoryInfo Directory, int Depth)>();
        queue.Enqueue((start, 0));
        while (queue.TryDequeue(out var node))
        {
            var children = FolderChildren(node.Directory, budget);
            var slots = ReadFolderRoot(children, budget);
            if (slots.Count != 0)
            {
                found.Add(new(node.Directory.FullName, slots));
                continue;
            }
            if (node.Depth < 5)
                foreach (var child in children.Where(d => !ContainerPattern.IsMatch(d.Name)))
                    queue.Enqueue((child, node.Depth + 1));
        }
        return found.OrderByDescending(f => f.Slots[0].Modified).ThenBy(f => f.Root, SavePathComparer).ToList();
    }

    internal static bool IsValidSaveTarget(string target, LauncherSettings settings) =>
        TrySaveTarget(target, settings, out _, out _);

    private static bool TrySaveTarget(string target, LauncherSettings settings, out string full, out List<SaveSlot> slots)
    {
        slots = [];
        if (!TryLocalSavePath(target, out full, allowMissing: true) || IsCnf(settings.Ui.SelectedRepo) ||
            InCnfSaves(full) || InsideSaveContainer(full)) return false;
        // A new port may not have run yet. Only allow creation of its own standard
        // title tree. A missing custom directory is never recreated implicitly.
        if (!Directory.Exists(full))
        {
            var title = Directory.GetParent(full);
            if (!string.IsNullOrEmpty(settings.Saves.Dir) || title is null || title.Name.Length != 8 ||
                !TitlePattern.IsMatch(title.Name) ||
                !SavePathComparer.Equals(Path.GetFileName(full), "saves")) return false;
            var home = ManagedTitleRoot(settings.Ui.SelectedRepo);
            return SavePathComparer.Equals(Path.GetFullPath(Path.Combine(home, title.Name, "saves")), full);
        }
        slots = ListSlotsReadOnly(full);
        if (slots.Count != 0) return true;
        var leaf = new DirectoryInfo(full);
        if (ProviderPattern.IsMatch(leaf.Name) || VersionPattern.IsMatch(leaf.Name) ||
            (leaf.Parent is { } parent && ProviderPattern.IsMatch(parent.Name) &&
                !SavePathComparer.Equals(leaf.Name, "saves"))) return false;
        try
        {
            // A crash before the first commit can leave an otherwise empty saves root.
            // Discovery only inspects it. Cleanup runs later under the import mutex.
            return leaf.EnumerateFileSystemInfos().All(item => item is DirectoryInfo dir && IsEmptyImportStage(dir)) &&
                (SavePathComparer.Equals(Path.GetFileName(full), "saves") ||
                 (TryLocalSavePath(settings.Saves.Dir, out var configured) && SavePathComparer.Equals(configured, full)));
        }
        catch (Exception ex) when (SaveIoError(ex)) { return false; }
    }

    private static string CheckedSlotPath(SaveSlot slot)
    {
        if (!IsSafeSlotId(slot.Id) || !TryLocalSavePath(slot.Dir, out var full) ||
            new DirectoryInfo(full) is not { Parent: { Parent: { Parent: { } root } provider } user } dir ||
            !SavePathComparer.Equals(dir.Name, slot.Id) || !SavePathComparer.Equals(slot.User, user.Name) ||
            !ProviderPattern.IsMatch(provider.Name) || !SavePathComparer.Equals(provider.Name, slot.Provider) ||
            InsideSaveContainer(root.FullName))
            throw new InvalidDataException("存档槽路径无效。");
        return full;
    }

    // LARP XGameSave uses FNV-1a over the exact UTF-8 container name.
    // See vodka/crates/larp-hle/src/modules/xgamesave/layout.rs (container_dir).
    internal static string SaveFolderSlotId(int slot)
    {
        if (slot is < 0 or > ManualSlotCount) throw new ArgumentOutOfRangeException(nameof(slot));
        string name = "SARC" + slot.ToString("D4", CultureInfo.InvariantCulture);
        ulong hash = 0xcbf29ce484222325UL;
        foreach (byte value in Encoding.UTF8.GetBytes(name))
            hash = unchecked((hash ^ value) * 0x100000001b3UL);
        return $"{name}~{hash:x16}";
    }

    internal static int? RecommendSaveFolderSlot(string target, SaveSlot source, IReadOnlyList<SaveSlot> existing,
        IEnumerable<int>? reserved = null, CancellationToken ct = default)
    {
        var used = reserved?.ToHashSet() ?? [];
        return MapSaveFolderSlots(target, source, existing, ct)
            .FirstOrDefault(m => !m.Blocked && m.Existing is null && !used.Contains(m.SlotNumber!.Value))?.SlotNumber;
    }

    internal static SaveFolderMapping MapSaveFolderSlot(string target, SaveSlot source, int? targetSlot,
        IReadOnlyList<SaveSlot> existing, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (targetSlot is >= 0 and < ManualSlotCount)
            return MapSaveFolderSlots(target, source, existing, ct)[targetSlot.Value];

        // No requested number retains legacy import semantics and exact profile.
        _ = CheckedSlotPath(source);
        string dest = Path.Combine(target, source.Provider, source.User, source.Id);
        var previous = existing.FirstOrDefault(s => SavePathComparer.Equals(s.Dir, dest));
        bool blocked = targetSlot is not null || !TryLocalSavePath(dest, out _, allowMissing: true) ||
            Directory.Exists(dest) != (previous is not null) || HasPendingSlotRollback(dest);
        return new(source.Provider, source.User, source.Id, targetSlot ?? source.SlotNumber, previous, blocked)
            { Cancellation = ct };
    }

    // A crash after renaming the original can leave a seemingly free slot.
    // Never recover or discard that data during a preview or an import.
    private static bool HasPendingSlotRollback(string destination)
    {
        try
        {
            return Directory.EnumerateFileSystemEntries(Path.GetDirectoryName(destination)!,
                Path.GetFileName(destination) + ".rollback-*").Any();
        }
        catch (DirectoryNotFoundException) { return false; } // New destination profile.
        catch (Exception ex) when (SaveIoError(ex)) { return true; }
    }

    // ListSlotsReadOnly omits empty/damaged profiles and Player-only folders.
    // Their presence still makes a cross-profile destination ambiguous.
    private static bool UniqueFolderProfile(string root, string provider, string user, CancellationToken ct)
    {
        if (!Directory.Exists(root)) return true;
        var budget = new FolderBudget(ct);
        foreach (var entry in budget.Read(new DirectoryInfo(root)))
        {
            if (!ProviderPattern.IsMatch(entry.Name)) continue;
            if (entry is not DirectoryInfo profile || !SafeSaveEntry(entry) || !SavePathComparer.Equals(entry.Name, provider))
                return false;
            foreach (var account in budget.Read(profile).OfType<DirectoryInfo>())
                if (!SafeSaveEntry(account) || !SavePathComparer.Equals(account.Name, user)) return false;
        }
        return true;
    }

    // Even malformed, tombstoned and interrupted containers reserve their number.
    private static int? ContainerNumber(string name)
    {
        if (!name.StartsWith("SARC", StringComparison.OrdinalIgnoreCase)) return null;
        var digits = name.AsSpan(4);
        int count = 0;
        while (count < digits.Length && char.IsAsciiDigit(digits[count])) count++;
        return int.TryParse(digits[..count], NumberStyles.None, CultureInfo.InvariantCulture, out int number) &&
            number is >= 0 and <= ManualSlotCount ? number : null;
    }

    // A single probe feeds all 15 choices. Read only metadata and manifests here;
    // hashing the chosen destination is intentionally deferred to confirmation.
    internal static List<SaveFolderMapping> MapSaveFolderSlots(string target, SaveSlot source,
        IReadOnlyList<SaveSlot> existing, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        string provider = existing.Count == 0 ? source.Provider : existing[0].Provider;
        string user = existing.Count == 0 ? source.User : existing[0].User;
        var blocked = new bool[ManualSlotCount];
        var prior = new SaveSlot?[ManualSlotCount];
        try
        {
            if (!TryLocalSavePath(target, out var root, allowMissing: true) || InsideSaveContainer(root) ||
                existing.Any(s => !SavePathComparer.Equals(s.Provider, provider) || !SavePathComparer.Equals(s.User, user)) ||
                source.SlotNumber is not (>= 0 and <= ManualSlotCount) ||
                !SavePathComparer.Equals(source.Id, SaveFolderSlotId(source.SlotNumber.Value)) ||
                !UniqueFolderProfile(root, provider, user, ct))
                throw new InvalidDataException("无法唯一确定来源或目标档案。");
            string profile = Path.Combine(root, provider, user);
            if (!LauncherPaths.IsInside(root, profile) || !TryLocalSavePath(profile, out _, allowMissing: true))
                throw new InvalidDataException("目标档案路径无效。");
            CheckVersionManifests(CheckedSlotPath(source), source.Id[..8], null, ct);

            foreach (var previous in existing)
            {
                if (previous.SlotNumber is not (>= 0 and < ManualSlotCount)) continue;
                int number = previous.SlotNumber.Value;
                if (prior[number] is not null ||
                    !SavePathComparer.Equals(Path.Combine(profile, SaveFolderSlotId(number)), previous.Dir))
                    blocked[number] = true;
                prior[number] = previous;
            }
            // A damaged slot, an old bare SARCxxxx or a .gone marker also
            // occupies its number. Never create a second copy beside it.
            if (Directory.Exists(profile))
            {
                foreach (var item in new FolderBudget(ct).Read(new DirectoryInfo(profile)))
                {
                    if (ContainerNumber(item.Name) is not int n || n >= ManualSlotCount) continue;
                    if (!SavePathComparer.Equals(item.Name, SaveFolderSlotId(n)) || prior[n] is null ||
                        !SafeSaveEntry(item) || item is not DirectoryInfo) blocked[n] = true;
                }
            }
        }
        catch (Exception ex) when (SaveIoError(ex) || ex is InvalidDataException)
        {
            Array.Fill(blocked, true);
        }

        var result = new List<SaveFolderMapping>(ManualSlotCount);
        for (int n = 0; n < ManualSlotCount; n++)
            result.Add(new(provider, user, SaveFolderSlotId(n), n, prior[n], blocked[n]) { Cancellation = ct });
        return result;
    }

    // Scanning lists the newest progress, but importing rewrites every version. Validate before
    // offering a checkbox, and retain the failing version for the localized preview.
    internal static string? InvalidImportSource(SaveSlot slot, CancellationToken ct)
    {
        if (slot.SlotNumber is not (>= 0 and <= ManualSlotCount) ||
            !SavePathComparer.Equals(slot.Id, SaveFolderSlotId(slot.SlotNumber.Value))) return slot.Id;
        string location = slot.Id;
        try
        {
            CheckVersionManifests(CheckedSlotPath(slot), slot.Id[..8], null, ct,
                version => location = Path.Combine(slot.Id, version));
            return null;
        }
        catch (Exception error) when (SaveIoError(error) || error is InvalidDataException)
        {
            return location;
        }
    }

    // VODKA stores u32 LE byte lengths followed by UTF-8 strings: container,
    // display, then blob names. Only alter staged manifest bytes. Internal ASAV
    // identifiers and checksums in numbered payloads must remain untouched.
    private static void CheckVersionManifests(string directory, string expected, string? rewrite, CancellationToken ct,
        Action<string>? inspecting = null)
    {
        var budget = new FolderBudget(ct);
        var strict = new UTF8Encoding(false, true);
        int versions = 0;
        foreach (var version in budget.Read(new DirectoryInfo(directory)).OfType<DirectoryInfo>())
        {
            if (!VersionPattern.IsMatch(version.Name)) continue;
            inspecting?.Invoke(version.Name);
            if (!SafeSaveEntry(version) || version.Name[0] != 'v' || version.Name[1] == '0')
                throw new InvalidDataException("无效的版本目录。");
            var files = budget.Read(version);
            if (files.Any(f => !SafeSaveEntry(f))) throw new InvalidDataException("版本包含链接。");
            var manifest = files.OfType<FileInfo>().FirstOrDefault(f => SavePathComparer.Equals(f.Name, "manifest"));
            if (manifest is null || manifest.Length is < 16 or > 65536)
                throw new InvalidDataException("存档缺少完整的 manifest。");
            byte[] bytes = new byte[(int)manifest.Length];
            using (var stream = manifest.OpenRead()) stream.ReadExactly(bytes);
            int at = 0, fields = 0;
            while (at < bytes.Length)
            {
                if (bytes.Length - at < 4) throw new InvalidDataException("manifest 字段长度损坏。");
                uint length = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(at));
                at += 4;
                if (length > bytes.Length - at) throw new InvalidDataException("manifest 字段越界。");
                string field = strict.GetString(bytes, at, (int)length);
                if (fields == 0 && !string.Equals(field, expected, StringComparison.Ordinal))
                    throw new InvalidDataException("manifest 中的容器名与目录不符。");
                if (rewrite is not null && fields < 2 && field == expected)
                    Encoding.ASCII.GetBytes(rewrite, bytes.AsSpan(at, (int)length));
                at += (int)length;
                fields++;
            }

            int blobs = fields - 2;
            if (blobs <= 0) throw new InvalidDataException("存档没有数据文件。");
            var names = files.OfType<FileInfo>().Select(f => f.Name).ToHashSet(StringComparer.Ordinal);
            for (int i = 0; i < blobs; i++)
                if (!names.Contains(i.ToString(CultureInfo.InvariantCulture)))
                    throw new InvalidDataException("存档数据文件不完整。");
            var count = files.FirstOrDefault(f => SavePathComparer.Equals(f.Name, "blobs"));
            if (count is not null)
            {
                if (count is not FileInfo { Length: 4 } counter) throw new InvalidDataException("存档文件计数损坏。");
                using var stream = counter.OpenRead();
                using var reader = new BinaryReader(stream);
                if (reader.ReadUInt32() != blobs) throw new InvalidDataException("存档数据文件计数不符。");
            }
            if (rewrite is not null && rewrite != expected)
            {
                var modified = manifest.LastWriteTimeUtc;
                File.WriteAllBytes(manifest.FullName, bytes);
                File.SetLastWriteTimeUtc(manifest.FullName, modified);
            }
            versions++;
        }
        if (versions == 0) throw new InvalidDataException("未找到存档版本。");
    }

    internal static string SaveFolderSlotFingerprint(SaveSlot slot, CancellationToken ct = default) =>
        CopyOrHashSlot(slot, null, new FolderBudget(ct, false), ct);

    // A loose container has no provider/user. Only a single existing destination
    // profile may supply them. The caller owns (and later removes) this private,
    // empty staging directory. Never move or edit the selected directory itself.
    internal static SaveFolderScan? StageLooseSaveFolder(string path, string target, string stagingRoot,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!TryLocalSavePath(path, out var full) || !TryLocalSavePath(target, out var root) ||
            !TryLocalSavePath(stagingRoot, out var staging) || InsideSaveContainer(staging) ||
            SavePathsOverlap(full, root) || SavePathsOverlap(full, staging) || SavePathsOverlap(root, staging) ||
            Directory.EnumerateFileSystemEntries(staging).Any()) return null;
        var targetSlots = ListSlotsReadOnly(root);
        if (targetSlots.Count == 0) return null;
        var profile = targetSlots[0];
        if (!UniqueFolderProfile(root, profile.Provider, profile.User, ct) ||
            targetSlots.Any(s => !SavePathComparer.Equals(s.Provider, profile.Provider) ||
            !SavePathComparer.Equals(s.User, profile.User))) return null;
        var source = new DirectoryInfo(full);
        if (VersionPattern.IsMatch(source.Name) && source.Parent is { } parent) source = parent;
        if (!IsSafeSlotId(source.Name))
        {
            var budget = new FolderBudget(ct);
            for (int i = 0; i < 2 && !IsSafeSlotId(source.Name); i++)
            {
                if (InsideSaveContainer(source.FullName)) return null;
                var children = budget.Read(source).OfType<DirectoryInfo>().ToList();
                if (children.Count != 1 || !SafeSaveEntry(children[0]) || IsTemporaryContainer(children[0].Name)) return null;
                source = children[0];
            }
        }
        if (source.Parent is null || InsideSaveContainer(source.Parent.FullName) ||
            !Enumerable.Range(0, ManualSlotCount + 1).Any(n => SavePathComparer.Equals(source.Name, SaveFolderSlotId(n))) ||
            SavePathsOverlap(source.FullName, root) || SavePathsOverlap(source.FullName, staging)) return null;
        CheckVersionManifests(source.FullName, source.Name[..8], null, ct);
        string slot = Path.Combine(staging, profile.Provider, profile.User, source.Name);
        CopyVersionTree(source, slot, new FolderBudget(ct, false), ct);
        CheckVersionManifests(slot, source.Name[..8], null, ct);
        var slots = ListSlotsReadOnly(staging);
        return slots.Count == 1 ? new SaveFolderScan(staging, slots) : null;
    }

    // The digest describes exactly the data we import, including old versions.
    // A failed archive import can leave a whole second game tree beside vN;
    // never descend into that tree or into Player/SettingsProfile containers.
    private static string CopyOrHashSlot(SaveSlot slot, string? stage, FolderBudget budget, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var source = new DirectoryInfo(CheckedSlotPath(slot));
        if (ReadFolderSlot(source, budget) is not { } current || current.Version != slot.Version ||
            current.Size != slot.Size || current.Modified != slot.Modified)
            throw new InvalidDataException("存档已更改，请重新扫描。");

        return CopyVersionTree(source, stage, budget, ct);
    }

    private static string CopyVersionTree(DirectoryInfo source, string? stage, FolderBudget budget, CancellationToken ct)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[81920];
        long total = 0;
        void CopyVersion(DirectoryInfo dir, int depth)
        {
            if (depth > 5) throw new InvalidDataException("存档目录层级异常。");
            string relative = Path.GetRelativePath(source.FullName, dir.FullName);
            hash.AppendData(Encoding.UTF8.GetBytes($"D{relative}\0"));
            if (stage is not null) Directory.CreateDirectory(Path.Combine(stage, relative));
            foreach (var entry in budget.Read(dir).OrderBy(e => e.Name, StringComparer.Ordinal))
            {
                if (!SafeSaveEntry(entry)) throw new InvalidDataException("存档含链接或不安全的路径。");
                if (entry is DirectoryInfo child)
                {
                    if ((depth == 0 && !SavePathComparer.Equals(entry.Name, "blobs")) ||
                        ContainerPattern.IsMatch(entry.Name) || SavePathComparer.Equals(entry.Name, "saves"))
                        throw new InvalidDataException("版本目录中含嵌套存档或未知目录。");
                    CopyVersion(child, depth + 1);
                    continue;
                }

                var file = (FileInfo)entry;
                if (file.Length > MaxSlotBytes - total)
                    throw new InvalidDataException("单个存档槽超过 512 MB。");
                total += file.Length;
                budget.CountBytes(file.Length);
                string name = Path.GetRelativePath(source.FullName, file.FullName);
                hash.AppendData(Encoding.UTF8.GetBytes($"F{name}\0"));
                hash.AppendData(BitConverter.GetBytes(file.Length));
                string? destination = stage is null ? null : Path.Combine(stage, name);
                using var input = file.Open(FileMode.Open, FileAccess.Read, FileShare.Read);
                using (var output = destination is null ? null : new FileStream(destination, FileMode.CreateNew, FileAccess.Write))
                {
                    if (input.Length != file.Length) throw new InvalidDataException("文件在扫描后已更改。");
                    int read;
                    while ((read = input.Read(buffer)) > 0)
                    {
                        ct.ThrowIfCancellationRequested();
                        hash.AppendData(buffer, 0, read);
                        output?.Write(buffer, 0, read);
                    }
                }
                if (destination is not null) File.SetLastWriteTimeUtc(destination, file.LastWriteTimeUtc);
            }
        }

        foreach (var version in budget.Read(source).OfType<DirectoryInfo>()
            .Where(d => VersionPattern.IsMatch(d.Name)).OrderBy(d => d.Name, StringComparer.Ordinal))
        {
            if (!SafeSaveEntry(version)) throw new InvalidDataException("存档版本目录含链接。");
            CopyVersion(version, 0);
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static bool SavePathsOverlap(string a, string b) =>
        LauncherPaths.IsInside(a, b) || LauncherPaths.IsInside(b, a);

    private static void ValidateBackupTree(DirectoryInfo root, FolderBudget budget, int depth = 0)
    {
        if (depth > 20) throw new InvalidDataException("目标目录层级异常，无法安全备份。");
        foreach (var item in budget.Read(root))
        {
            if (!SafeSaveEntry(item) || IsTemporaryContainer(item.Name))
                throw new InvalidDataException("目标含链接或未完成的替换，无法安全备份。");
            if (item is DirectoryInfo directory) ValidateBackupTree(directory, budget, depth + 1);
            else budget.CountBytes(((FileInfo)item).Length);
        }
    }

    internal static Task<SaveOperationResult> ImportSaveFoldersAsync(SaveAccess access, LauncherSettings settings, string target,
        IReadOnlyList<SaveFolderSelection> selected, CancellationToken ct = default, string? preserveArchive = null,
        LaunchSaveWrite? launch = null)
    {
        if (selected.Count is < 1 or > MaxFolderSelections)
            return Task.FromResult(SaveOperationResult.Fail("请选择 1 至 128 个存档槽。", "SaveInvalid"));
        var snapshot = selected.ToArray();
        return RunFolderMutationAsync(access,
            () => ImportFolderBatch(settings, target, snapshot, ct, preserveArchive, launch), ct, launch?.Operation);
    }

    private static Task<SaveOperationResult> RunFolderMutationAsync(SaveAccess access, Func<SaveOperationResult> operation,
        CancellationToken ct, IDisposable? launchOperation = null) =>
        Task.Run(() =>
        {
            // A named mutex is thread-affine. Keep the whole transaction on this
            // worker thread, including rollback, for both the desktop and MCP.
            using var lease = launchOperation is null ? access.Operations.TryEnter()
                : access.Operations.TryEnterLaunchWrite(launchOperation);
            if (lease is null) return FolderBusy();
            try
            {
                using var mutex = new Mutex(false, SaveMutationMutex);
                if (!TryAcquireSaveMutex(mutex)) return FolderBusy();
                try { return operation(); }
                finally { mutex.ReleaseMutex(); }
            }
            catch (Exception ex) when (SaveIoError(ex) || ex is InvalidDataException)
            {
                return SaveOperationResult.Fail($"存档导入失败：{ex.Message}", "SaveCopy");
            }
        }, ct);

    private static void RemapStagedSlot(string stage, SaveSlot source, int number, CancellationToken ct)
    {
        string name = SaveFolderSlotId(number)[..8];
        CheckVersionManifests(stage, source.Id[..8], name, ct);
        CheckVersionManifests(stage, name, null, ct);
    }

    private const string SaveMutationMutex = @"Local\LauncherVI.SaveFolderImport";

    private static bool TryAcquireSaveMutex(Mutex mutex)
    {
        try { return mutex.WaitOne(0); }
        catch (AbandonedMutexException) { return true; }
    }

    // ReplaceDirectory leaves its old copy beside the slot under provider/user.
    // Never guess between two copies, replace an existing path or remove a backup.
    private static void RecoverSaveSlots(SaveAccess access, string root)
    {
        const string marker = ".rollback-";
        var budget = new FolderBudget(default);
        foreach (var provider in FolderChildren(new(root), budget).Where(d => ProviderPattern.IsMatch(d.Name)))
        foreach (var user in FolderChildren(provider, budget).Where(d => !ContainerPattern.IsMatch(d.Name)))
        {
            var candidates = budget.Read(user).OfType<DirectoryInfo>()
                .Where(d => d.Name.Length > marker.Length + 32 &&
                    d.Name.AsSpan(d.Name.Length - 32 - marker.Length, marker.Length).Equals(marker, StringComparison.OrdinalIgnoreCase) &&
                    Guid.TryParseExact(d.Name.AsSpan(d.Name.Length - 32), "N", out _))
                .GroupBy(d => d.Name[..^(marker.Length + 32)], SavePathComparer);
            foreach (var group in candidates)
            {
                if (!IsSafeSlotId(group.Key) || group.Count() != 1) continue;
                string target = Path.Combine(user.FullName, group.Key);
                var copy = group.First();
                if (!SafeSaveEntry(copy) || Path.Exists(target) || ReadFolderSlot(copy, budget) is null) continue;
                ValidateBackupTree(copy, budget);
                if (McpToolHelpers.DetectRunningGameProcesses(access.ReadSettings()).Running) return;
                Directory.Move(copy.FullName, target);
                LauncherLog.Write("saves", $"已恢复中断的存档槽：{group.Key}");
            }
        }
    }

    // Only an empty, precisely named staging directory can be removed automatically.
    // A nonempty stage may be the only copy of a save. Preserve it for manual review.
    private const string StagePrefix = ".vi-save-";

    private static bool IsEmptyImportStage(DirectoryInfo stage) =>
        SafeSaveEntry(stage) && stage.Name.StartsWith(StagePrefix, StringComparison.OrdinalIgnoreCase) &&
        stage.Name.Length == StagePrefix.Length + 32 &&
        Guid.TryParseExact(stage.Name.AsSpan(StagePrefix.Length), "N", out _) &&
        !stage.EnumerateFileSystemInfos().Any();

    private static string? PendingImport(string root)
    {
        foreach (var stage in new DirectoryInfo(root).EnumerateDirectories(StagePrefix + "*"))
        {
            if (!IsEmptyImportStage(stage)) return stage.FullName;
            stage.Delete(recursive: false);
        }
        return null;
    }

    private static SaveOperationResult FolderBusy() =>
        SaveOperationResult.Fail("游戏正在运行，或有其他操作尚未完成。请稍后再试。", "SaveBusy");

    private sealed record FolderWrite(SaveFolderSelection Selection, string Destination, SaveSlot? Original,
        string OriginalHash, string Stage);

    private sealed class SaveConsentChangedException : InvalidOperationException;

    private static SaveOperationResult ImportFolderBatch(LauncherSettings settings, string target,
        SaveFolderSelection[] selections, CancellationToken ct, string? preserveArchive, LaunchSaveWrite? launch)
    {
        static SaveOperationResult Changed() => SaveOperationResult.Fail("存档目标或授权已更改，请重新确认。", "SaveChanged");
        ct.ThrowIfCancellationRequested();
        if (launch?.StillCurrent() == false) return Changed();
        if (McpToolHelpers.DetectRunningGameProcesses(settings).Running) return FolderBusy();
        if (!TrySaveTarget(target, settings, out var root, out var existing))
            return SaveOperationResult.Fail("请选择有效的目标存档目录。", "SaveInvalid");

        var destinations = new HashSet<string>(SavePathComparer);
        var profiles = new HashSet<string>(SavePathComparer);
        var validation = new FolderBudget(ct, false);
        var sources = new HashSet<string>(SavePathComparer);
        var writes = new List<FolderWrite>();
        string staging = Path.Combine(root, $"{StagePrefix}{Guid.NewGuid():N}");
        foreach (var selection in selections)
        {
            ct.ThrowIfCancellationRequested();
            var slot = selection.Slot;
            if (!TryLocalSavePath(selection.Root, out var source) || SavePathsOverlap(source, root) ||
                !SavePathComparer.Equals(CheckedSlotPath(slot), Path.Combine(source, slot.Provider, slot.User, slot.Id)))
                return SaveOperationResult.Fail("来源与目标不能相同或互相包含，槽位必须属于所选来源。", "SaveInvalid");
            if (sources.Add(source) && sources.Any(s => !SavePathComparer.Equals(s, source) && SavePathsOverlap(s, source)))
                return SaveOperationResult.Fail("所选来源目录互相包含。", "SaveConflict");

            var mapping = MapSaveFolderSlot(root, slot, selection.TargetSlot, existing, ct);
            if (mapping.Blocked)
                return SaveOperationResult.Fail("来源版本不完整，目标槽不可用，或目标档案不唯一。", "SaveConflict");
            if (selection.TargetSlot is not null &&
                (!SavePathComparer.Equals(mapping.RelativePath, selection.ConfirmedRelativePath) ||
                    string.IsNullOrEmpty(selection.ConfirmedSourceHash) || selection.ConfirmedDestinationHash is null))
                return SaveOperationResult.Fail("目标位置已更改或缺少确认，请重新扫描。", "SaveChanged");
            string dest = Path.Combine(root, mapping.RelativePath);
            // Replacing the whole container would also discard an archive stored inside it.
            if (preserveArchive is not null && LauncherPaths.IsInside(dest, preserveArchive))
                return SaveOperationResult.Fail("存档包位于待替换的槽位内，请先移到独立目录。", "SaveArchiveOverlap");
            profiles.Add(Path.GetDirectoryName(dest)!);
            if (!destinations.Add(dest) || !TryLocalSavePath(dest, out _, allowMissing: true))
                return SaveOperationResult.Fail("同一目标槽位被重复选中，或目标路径不安全。", "SaveConflict");
            var original = mapping.Existing;
            if (original is null && Directory.Exists(dest))
                return SaveOperationResult.Fail("目标槽位已有无法识别的内容。", "SaveConflict");
            string originalHash = original is null ? "" : CopyOrHashSlot(original, null, validation, ct);
            if (selection.ConfirmedDestinationHash is { } expected && expected != originalHash)
                return SaveOperationResult.Fail("目标槽位已更改，请重新确认。", "SaveChanged");
            if (original is not null && !selection.Replace) continue;
            writes.Add(new(selection, dest, original, originalHash, Path.Combine(staging, writes.Count.ToString())));
        }

        if (profiles.Count > 1 && selections.Any(s => s.TargetSlot is not null))
            return SaveOperationResult.Fail("不能在一次分配中写入多个档案。", "SaveConflict");
        if (writes.Count == 0) return new SaveOperationResult { Ok = true, SavesDir = root, Slots = existing };
        if (Directory.Exists(root) && PendingImport(root) is { } interrupted)
            return SaveOperationResult.Fail(interrupted, "SaveRecovery");
        string backupFile = "";
        if (existing.Count > 0)
        {
            if (!TryLocalSavePath(BackupDirOf(settings), out var backupDir, allowMissing: true) ||
                SavePathsOverlap(root, backupDir) || sources.Any(s => SavePathsOverlap(s, backupDir)))
                return SaveOperationResult.Fail("备份目录无效或与存档目录重叠。", "SaveBackup");
            // A stale confirmation should not create a backup or prune history.
            var sourceBudget = new FolderBudget(ct, false);
            foreach (var write in writes)
            {
                var actual = CopyOrHashSlot(write.Selection.Slot, null, sourceBudget, ct);
                if (write.Selection.ConfirmedSourceHash is { } expected && actual != expected)
                    return SaveOperationResult.Fail("来源槽位已更改，请重新扫描。", "SaveChanged");
            }
            ValidateBackupTree(new(root), new(ct, false));
            ct.ThrowIfCancellationRequested();
            if (launch?.StillCurrent() == false) return Changed();
            var backup = Backup(settings, root, "before-import", automatic: true, preserveArchive: preserveArchive);
            if (!backup.Ok) return SaveOperationResult.Fail(backup.Error, "SaveBackup");
            backupFile = backup.File;
        }

        var created = new Stack<string>();
        try
        {
            if (!Directory.Exists(root))
            {
                var pending = new Stack<string>();
                for (var part = new DirectoryInfo(root); part is not null && !part.Exists; part = part.Parent)
                    pending.Push(part.FullName);
                while (pending.TryPop(out string? folder))
                {
                    ct.ThrowIfCancellationRequested();
                    Directory.CreateDirectory(folder);
                    created.Push(folder);
                }
                if (!TryLocalSavePath(root, out _) || Directory.EnumerateFileSystemEntries(root).Any())
                    return SaveOperationResult.Fail("目标目录已更改，请重新扫描。", "SaveChanged");
            }
            var budget = new FolderBudget(ct, false);
            foreach (var write in writes)
            {
                var selection = write.Selection;
                var actual = CopyOrHashSlot(selection.Slot, write.Stage, budget, ct);
                if (selection.ConfirmedSourceHash is { } expected && expected != actual)
                    return SaveOperationResult.Fail("来源槽位已更改，请重新扫描。", "SaveChanged");
                if (selection.TargetSlot is { } number)
                    RemapStagedSlot(write.Stage, selection.Slot, number, ct);
                // A restored cloud save can be older than any other local slot.
                // Activate the staged copy only for the explicit launch choice.
                if (launch?.Operation is not null) TouchSlotFiles(write.Stage);
            }
            if (McpToolHelpers.DetectRunningGameProcesses(settings).Running) return FolderBusy();

            // Each outer replacement keeps its rollback directory until all
            // later commits succeed. An exception unwinds the entire batch.
            void Commit(int index)
            {
                ct.ThrowIfCancellationRequested();
                // Recheck after the last move too, while ReplaceDirectory can still roll it back.
                if (launch?.StillCurrent() == false) throw new SaveConsentChangedException();
                if (index == writes.Count) return;
                var write = writes[index];
                if (write.Selection.TargetSlot is { } number)
                {
                    var current = MapSaveFolderSlot(root, write.Selection.Slot, number, ListSlotsReadOnly(root), ct);
                    if (current.Blocked || !SavePathComparer.Equals(current.RelativePath, write.Selection.ConfirmedRelativePath))
                        throw new InvalidDataException("导入期间目标档案或占用状态发生变化。");
                }
                if (!TryLocalSavePath(write.Destination, out _, allowMissing: true) ||
                    (write.Selection.TargetSlot is null && HasPendingSlotRollback(write.Destination)) ||
                    (write.Original is null ? Directory.Exists(write.Destination) :
                        SaveFolderSlotFingerprint(write.Original, ct) != write.OriginalHash))
                    throw new InvalidDataException("导入期间目标槽位发生变化，已中止写入。");
                string user = Path.GetDirectoryName(write.Destination)!;
                foreach (string dir in new[] { Path.GetDirectoryName(user)!, user })
                {
                    if (Directory.Exists(dir)) continue;
                    Directory.CreateDirectory(dir);
                    created.Push(dir);
                }
                LauncherPaths.ReplaceDirectory(write.Stage, write.Destination, () => Commit(index + 1));
            }

            Commit(0);
            created.Clear();
            return new SaveOperationResult
            {
                Ok = true, File = backupFile, SavesDir = root, Imported = writes.Count,
                Replaced = writes.Count(w => w.Original is not null), Slots = ListSlotsReadOnly(root),
            };
        }
        catch (SaveConsentChangedException)
        {
            return Changed();
        }
        finally
        {
            LauncherPaths.DeleteTree(staging);
            while (created.TryPop(out string? dir))
            {
                try { Directory.Delete(dir); }
                catch (Exception ex) when (SaveIoError(ex)) { }
            }
        }
    }
}
