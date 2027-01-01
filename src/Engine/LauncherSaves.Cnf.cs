using System.Globalization;
using System.IO;
using System.IO.Compression;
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

    internal static string CnfSavesDir => string.IsNullOrWhiteSpace(LocalAppDataDir) ? string.Empty :
        Path.Combine(LocalAppDataDir, "cnf", "GameSave", CnfPlayer);

    private static bool InCnfSaves(string path) =>
        Path.IsPathFullyQualified(path) && CnfSavesDir.Length > 0 &&
        LauncherPaths.IsInside(Path.GetDirectoryName(CnfSavesDir)!, path);

    private static readonly Regex CnfService = new(@"\Ascid-(?:[A-Za-z0-9.-]|%[a-fA-F0-9]{2}){1,64}\z");
    private static readonly Regex CnfContainer = new(@"\A[0-9a-f]{16}\z");
    private static readonly Regex CnfBlob = new(@"\A(?:manifest|0|[1-9][0-9]{0,5})\z");

    // Native manifests store two strings followed by an explicit count. Blob
    // indices follow the names in that list, including header-first imports.
    private static (string Name, string Data, string Header)? CnfManifest(Stream input, long size, string hash)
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
            _ = ReadName();
            int blobs = reader.ReadInt32();
            if (blobs is < 2 or > 64) return null;
            var fields = new Dictionary<string, string>(StringComparer.Ordinal);
            for (int i = 0; i < blobs; i++)
                if (!fields.TryAdd(ReadName(), i.ToString(CultureInfo.InvariantCulture))) return null;
            if (input.ReadByte() != -1 || !fields.TryGetValue("Save Game Data", out var data) ||
                !fields.TryGetValue("Save Game Header", out var header)) return null;
            return (name, data, header);
        }
        catch (Exception ex) when (ex is EndOfStreamException or DecoderFallbackException or InvalidDataException)
        {
            return null;
        }
    }

    private static ulong? CnfVersion(string name) => VersionPattern.IsMatch(name) &&
        ulong.TryParse(name.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : null;

    private static IEnumerable<(DirectoryInfo Dir, ulong Number)> CnfVersions(DirectoryInfo container, FolderBudget budget)
    {
        foreach (var dir in budget.Read(container).OfType<DirectoryInfo>())
            if (CnfVersion(dir.Name) is { } number) yield return (dir, number);
    }

    internal static SlotList ReadCnfChoices(string root)
    {
        var rows = new List<SlotChoice>();
        if (!TryLocalSavePath(root, out var full) || Path.GetFileName(full) != CnfPlayer)
            return new(root, false, false, rows);
        var budget = new FolderBudget(default);
        foreach (var service in FolderChildren(new(full), budget).Where(d => CnfService.IsMatch(d.Name)))
        foreach (var container in FolderChildren(service, budget).Where(d => CnfContainer.IsMatch(d.Name)))
        {
            try
            {
                var latest = CnfVersions(container, budget).OrderByDescending(v => v.Number).Select(v => v.Dir).FirstOrDefault();
                if (latest is null || !SafeSaveEntry(latest)) continue;
                var files = budget.Read(latest).OfType<FileInfo>().Where(SafeSaveEntry).ToDictionary(f => f.Name);
                if (!files.TryGetValue("manifest", out var file)) continue;
                using var stream = file.OpenRead();
                if (CnfManifest(stream, stream.Length, container.Name) is not { } spec ||
                    !files.TryGetValue(spec.Data, out var data) || data.Length is <= 0 or > MaxSlotBytes ||
                    !files.TryGetValue(spec.Header, out var header) || header.Length is <= 0 or > MaxSlotBytes) continue;
                string title = ReadTitle(header.FullName);
                var slot = new SaveSlot
                {
                    Id = spec.Name, Dir = container.FullName, Version = latest.Name,
                    Provider = CnfPlayer, User = service.Name, Size = data.Length,
                    Title = title, HasHeaderTitle = title.Length > 0, Modified = data.LastWriteTimeUtc,
                };
                rows.Add(new(full, "CNF", slot, false, false));
            }
            catch (Exception error) when (SaveIoError(error)) { }
        }
        return new(full, true, rows.Count != 0, rows.OrderByDescending(x => x.Slot.Modified).ToList());
    }

    // Preserve the native paths and bytes. Never export .tmp, deleted containers,
    // unrelated files, or a shortcut to data outside the fixed player directory.
    internal static void WriteCnfArchive(string root, Stream output, string? selected)
    {
        if (!TryLocalSavePath(root, out var full) || Path.GetFileName(full) != CnfPlayer)
            throw new InvalidDataException();
        var budget = new FolderBudget(default, discovery: false);
        using var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true);
        foreach (var service in budget.Read(new(full)).OfType<DirectoryInfo>().Where(d => CnfService.IsMatch(d.Name)))
        {
            if (!SafeSaveEntry(service)) throw new InvalidDataException();
            foreach (var container in budget.Read(service).OfType<DirectoryInfo>().Where(d => CnfContainer.IsMatch(d.Name)))
            {
                if (selected != null && !SavePathComparer.Equals(container.FullName, selected)) continue;
                if (!SafeSaveEntry(container)) throw new InvalidDataException();
                foreach (var (version, _) in CnfVersions(container, budget))
                {
                    if (!SafeSaveEntry(version)) throw new InvalidDataException();
                    string prefix = $"{CnfArchiveRoot}{service.Name}/{container.Name}/{version.Name}/";
                    bool empty = true;
                    foreach (var file in budget.Read(version).OfType<FileInfo>().Where(f => CnfBlob.IsMatch(f.Name)))
                    {
                        if (!SafeSaveEntry(file) || file.Length > MaxSlotBytes ||
                            !TryLocalSavePath(version.FullName, out _) ||
                            !LauncherPaths.TryResolveFileInside(full, Path.GetRelativePath(full, file.FullName), out var path))
                            throw new InvalidDataException();
                        budget.CountBytes(file.Length);
                        zip.CreateEntryFromFile(path, prefix + file.Name);
                        empty = false;
                    }
                    // An empty or temporary-only version still supersedes earlier progress.
                    if (empty) zip.CreateEntry(prefix);
                }
            }
        }
    }

    private static BackupInfo InspectCnfArchive(ZipArchive zip)
    {
        var files = new Dictionary<string, ZipArchiveEntry>(SavePathComparer);
        var latest = new Dictionary<string, (ulong Number, string Prefix, string Hash)>(SavePathComparer);
        int fileCount = 0;
        long bytes = 0;
        foreach (var file in zip.Entries)
        {
            if (!file.FullName.StartsWith(CnfArchiveRoot, StringComparison.Ordinal) ||
                !files.TryAdd(file.FullName, file) || file.Length > MaxSlotBytes) throw new InvalidDataException();
            string[] parts = file.FullName[CnfArchiveRoot.Length..].Split('/');
            if (parts.Length != 4 || !CnfService.IsMatch(parts[0]) || !CnfContainer.IsMatch(parts[1]) ||
                CnfVersion(parts[2]) is not { } version ||
                (parts[3].Length == 0 ? file.Length != 0 : !CnfBlob.IsMatch(parts[3]))) throw new InvalidDataException();
            if (parts[3].Length != 0) fileCount++;
            bytes = checked(bytes + file.Length);
            if (bytes > LauncherArchive.MaxExpandedBytes) throw new InvalidDataException();
            string key = parts[0] + "/" + parts[1];
            if (!latest.TryGetValue(key, out var prev) || version > prev.Number)
                latest[key] = (version, CnfArchiveRoot + key + "/" + parts[2] + "/", parts[1]);
        }
        int slots = 0;
        foreach (var (_, prefix, hash) in latest.Values)
        {
            if (!files.TryGetValue(prefix + "manifest", out var manifest)) continue;
            using var source = manifest.Open();
            if (CnfManifest(source, manifest.Length, hash) is { } spec &&
                files.TryGetValue(prefix + spec.Data, out var data) && data.Length > 0 &&
                files.TryGetValue(prefix + spec.Header, out var header) && header.Length > 0) slots++;
        }
        return new(fileCount, slots, bytes, slots > 0 ? "cnf" : "no_save_slots");
    }
}
