using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LauncherVI.Mcp;

namespace LauncherVI.Ai;

// A native selection is the only source of a new path. A rollback destination comes
// exclusively from the last verified copy, never from the model or user-provided JSON.
internal static class AiDataMigration
{
    private const string ReceiptName = ".launcher-data-migration.dpapi";
    private static readonly StringComparer Same = StringComparer.OrdinalIgnoreCase;

    internal static void Advertise(JsonArray tools) => tools.Add(new JsonObject
    {
        ["name"] = "migrate_launcher_data",
        ["description"] = "Request migration of launcher data only. The user picks an empty local folder and confirms on this PC. " +
            "Rollback selects retained originals without syncing changes. Both take effect only after manual restart. Restart before other changes. No model paths. Never retry refusal.",
        ["inputSchema"] = new JsonObject
        {
            ["type"] = "object", ["additionalProperties"] = false,
            ["properties"] = new JsonObject { ["action"] = new JsonObject
            { ["type"] = "string", ["enum"] = new JsonArray("migrate", "rollback") } }
        }
    });

    internal static bool Parse(JsonObject args, out bool rollback)
    {
        rollback = false;
        if (args.Count == 0) return true;
        if (args.Count != 1 || args["action"] is not JsonValue a || !a.TryGetValue<string>(out var value)) return false;
        rollback = value == "rollback";
        return rollback || value == "migrate";
    }

    internal sealed record Folder(string Path, string Volume, ulong Id, long Created);
    private sealed record Receipt(string Format, Folder Original, Folder Copy);
    private sealed record Entry(string Name, bool Directory, ulong Id, long Modified, long Size, uint Links = 1);
    internal sealed record Plan(Folder Source, Folder Target, int Files, long Bytes, long Free, string Fingerprint, bool Rollback, string ConfigHash = "");
    internal sealed class Refused(string reason) : Exception(reason) { internal string Reason => Message; }
    private static McpLocalPath Local(string path) => McpLocalPath.Parse(Path.TrimEndingDirectorySeparator(path));
    private static McpWindowsFiles.Chain Pin(string path)
    {
        var local = Local(path);
        return new(local, local.Parts.Length);
    }
    private static Folder Identify(string path, McpWindowsFiles.Node node) =>
        new(path, node.Volume, node.Id, node.Created);

    // Keep the default directory pinned while SetDataDir updates its pointer, even
    // when both user data trees are on other drives. Never replace a stale anchor.
    internal static McpWindowsFiles.Chain PinAnchor(string defaultFolder, string expectedRoot)
    {
        var folder = Pin(defaultFolder);
        try
        {
            using var file = McpWindowsFiles.Open(folder.Directory, "data-root.txt", read: true, missingOk: true);
            if (file is null && Same.Equals(Local(defaultFolder).Value, Local(expectedRoot).Value)) return folder;
            if (file is null || file.Length is <= 0 or > 4096) throw new Refused("anchor_changed");
            byte[] bytes = new byte[(int)file.Length];
            if (RandomAccess.Read(file.Handle, bytes, 0) != bytes.Length ||
                !Same.Equals(Local(Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF').Trim()).Value, Local(expectedRoot).Value))
                throw new Refused("anchor_changed");
            return folder;
        }
        catch
        {
            folder.Dispose();
            throw;
        }
    }
    private static IEnumerable<string> Names(McpWindowsFiles.Node dir, CancellationToken ct)
    {
        var (names, truncated) = McpWindowsFiles.Enumerate(dir, 100_003, ct);
        if (truncated) throw new Refused("scan_limit");
        return names.Where(n => n is not ("." or "..")).Order(Same);
    }

    // The downloader can hard-link identical extras across versions. Account for
    // all names before copying any bytes. Never permit links to saves, settings,
    // excluded subtrees or names outside the launcher's port collection.
    private static McpWindowsFiles.Node OpenSource(McpWindowsFiles.Node parent, string name, string relative, bool read) =>
        relative.StartsWith(@"ports\", StringComparison.OrdinalIgnoreCase)
            ? McpWindowsFiles.OpenPortMigrationSource(parent, name, read)
            : McpWindowsFiles.Open(parent, name, read: read)!;

    // Pin every sibling name while reading shared bytes. Merely recounting links
    // would miss a swap of one internal alias for an external name after approval.
    private sealed class PortAliases : IDisposable
    {
        private readonly List<IDisposable> _pins = [];

        internal PortAliases(Folder root, Entry selected, IEnumerable<Entry> aliases, CancellationToken ct)
        {
            try
            {
                int count = 0;
                foreach (var alias in aliases)
                {
                    ct.ThrowIfCancellationRequested();
                    count++;
                    if (alias.Name == selected.Name) continue;
                    var path = Local(Path.Combine(root.Path, alias.Name));
                    var parent = new McpWindowsFiles.Chain(path, path.Parts.Length - 1);
                    _pins.Add(parent);
                    var node = OpenSource(parent.Directory, path.Leaf, alias.Name, read: true);
                    _pins.Add(node);
                    if (node.Id != selected.Id || node.Links != selected.Links || !Same.Equals(node.Volume, root.Volume))
                        throw new Refused("source_changed");
                }
                if (count != selected.Links) throw new Refused("external_hard_link");
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public void Dispose()
        {
            for (int i = _pins.Count - 1; i >= 0; i--) _pins[i].Dispose();
        }
    }

    private static List<Entry> Inventory(Folder root, McpWindowsFiles.Node dir, CancellationToken ct)
    {
        var entries = new List<Entry>();
        Walk(dir, "", 0);
        foreach (var group in entries.Where(e => e.Links > 1).GroupBy(e => e.Id))
        {
            int names = group.Count();
            if (group.Any(e => e.Links != names)) throw new Refused("external_hard_link");
        }
        return entries;

        void Walk(McpWindowsFiles.Node parent, string prefix, int depth)
        {
            if (depth > 24) throw new Refused("scan_limit");
            foreach (string name in Names(parent, ct))
            {
                ct.ThrowIfCancellationRequested();
                if (!McpLocalPath.SafeName(name)) throw new Refused("unsafe_path");
                if (depth == 0 && (Same.Equals(name, ReceiptName) || Same.Equals(name, "data-root.txt"))) continue;
                string relative = prefix + name;
                if (Same.Equals(Path.Combine(root.Path, relative), Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory)))
                    continue; // The default data root may also contain the running app.
                if (entries.Count >= 100_000) throw new Refused("scan_limit");
                using var item = OpenSource(parent, name, relative, read: false);
                entries.Add(new(relative, item.IsDirectory, item.Id,
                    File.GetLastWriteTimeUtc(item.Handle).Ticks, item.IsDirectory ? 0 : item.Length, item.IsDirectory ? 1 : item.Links));
                if (item.IsDirectory)
                {
                    using var child = McpWindowsFiles.Open(parent, name, directoryOnly: true)!;
                    Walk(child, relative + "\\", depth + 1);
                }
                else
                {
                    // Metadata-only opens can succeed even when an exclusive writer
                    // would block the later copy. Check read access before creating files.
                    using var readable = OpenSource(parent, name, relative, read: true);
                    if (readable.Id != item.Id || readable.Links != item.Links) throw new Refused("selection_changed");
                }
            }
        }
    }

    private static string Digest(IEnumerable<Entry> entries)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var row in entries)
            hash.AppendData(Encoding.UTF8.GetBytes($"{row.Name}\0{row.Directory}:{row.Id}:{row.Modified}:{row.Size}:{row.Links}\n"));
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    // Plan only the launcher-owned path indexes. Persist a digest of the exact
    // output in the approval, never file contents or arbitrary user documents.
    private static Dictionary<string, byte[]> Configurations(List<Entry> entries,
        McpWindowsFiles.Node source, string from, string to, CancellationToken ct)
    {
        var files = new Dictionary<string, byte[]>(Same);
        foreach (var entry in entries)
        {
            if (!Same.Equals(entry.Name, "settings.json") && !Same.Equals(entry.Name, "workshop-installed.json") &&
                !Same.Equals(entry.Name, "launcher-builds.json")) continue;
            if (entry.Directory || entry.Size is <= 0 or > 32 * 1024 * 1024) throw new Refused("invalid_migration_config");
            using var file = McpWindowsFiles.Open(source, entry.Name, read: true)!;
            if (file.Id != entry.Id || file.Length != entry.Size) throw new Refused("source_changed");
            byte[] input = new byte[(int)entry.Size];
            for (int offset = 0; offset < input.Length;)
            {
                ct.ThrowIfCancellationRequested();
                int count = RandomAccess.Read(file.Handle, input.AsSpan(offset), offset);
                if (count == 0) throw new Refused("source_changed");
                offset += count;
            }
            files.Add(entry.Name, AiMigrationPaths.Rewrite(entry.Name, input, from, to) ?? input);
        }
        return files;
    }

    private static string ConfigDigest(Dictionary<string, byte[]> files) =>
        string.Concat(files.Values.Select(bytes => Convert.ToHexString(SHA256.HashData(bytes))));

    private static Receipt ReadReceipt(McpWindowsFiles.Node folder)
    {
        using var item = McpWindowsFiles.Open(folder, ReceiptName, read: true, missingOk: true);
        if (item is null || item.Length is <= 0 or > 65536) throw new Refused("rollback_unavailable");
        byte[] data = new byte[(int)item.Length];
        if (RandomAccess.Read(item.Handle, data, 0) != data.Length) throw new Refused("rollback_unavailable");
        var text = LauncherAiSecretStore.UnprotectFromBase64(Encoding.UTF8.GetString(data));
        if (text.Length == 0 || JsonSerializer.Deserialize<Receipt>(text) is not { Format: "launcher-data-v1" } saved)
            throw new Refused("rollback_unavailable");
        return saved;
    }

    internal static Plan Prepare(string source, string? selected, bool rollback, McpFilePolicy policy, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var from = Local(source);
        if (policy.Blocks(from)) throw new Refused("protected_source");
        using var parent = Pin(from.Value);
        var original = Identify(from.Value, parent.Directory);
        var receipt = rollback ? ReadReceipt(parent.Directory) : null;
        var to = Local(receipt?.Original.Path ?? selected ?? throw new Refused("target_required"));
        if (policy.Blocks(to) || McpFilePolicy.AtOrBelow(from.Value, to.Value) || McpFilePolicy.AtOrBelow(to.Value, from.Value))
            throw new Refused("overlapping_or_protected_target");
        using var destination = Pin(to.Value);
        var next = Identify(to.Value, destination.Directory);
        long free = new DriveInfo(to.Root).AvailableFreeSpace;
        if (receipt is not null)
        {
            if (receipt.Copy != original || receipt.Original != next) throw new Refused("rollback_folder_changed");
            using var settings = McpWindowsFiles.Open(destination.Directory, "settings.json", read: true, missingOk: true);
            if (settings is null || settings.Length == 0) throw new Refused("rollback_unavailable");
            // An original tree may have been changed independently since the move.
            // Refuse links, and detect changes between the dialog and the switch.
            return new(original, next, 0, 0, free, Digest(Inventory(next, destination.Directory, ct)), true);
        }
        if (Names(destination.Directory, ct).Any()) throw new Refused("target_not_empty");
        var entries = Inventory(original, parent.Directory, ct);
        if (!entries.Any(e => Same.Equals(e.Name, "settings.json") && e.Size > 0)) throw new Refused("settings_unavailable");
        // Reject unrepresentable descendants before the first destination write.
        foreach (var entry in entries)
        {
            ct.ThrowIfCancellationRequested();
            _ = Local(Path.Combine(from.Value, entry.Name));
            _ = Local(Path.Combine(to.Value, entry.Name));
        }
        var configs = Configurations(entries, parent.Directory, original.Path, next.Path, ct);
        long size = entries.Sum(e => configs.TryGetValue(e.Name, out var bytes) ? bytes.LongLength : e.Size);
        if (free < size + entries.Count * 4096L + 16 * 1024 * 1024L) throw new Refused("insufficient_space");
        return new(original, next, entries.Count(e => !e.Directory), size, free, Digest(entries), false, ConfigDigest(configs));
    }

    // No file may be overwritten. Verify each copy by rereading it. Keep prior and new
    // trees intact after a switch; a rollback only changes which one the launcher opens.
    internal static void Execute(Plan approved, McpFilePolicy policy, Func<bool> active, Action<string> switchFolder, CancellationToken ct)
    {
        if (!active()) throw new Refused("cancelled");
        var fresh = Prepare(approved.Source.Path, approved.Target.Path, approved.Rollback, policy, ct);
        if ((fresh with { Free = approved.Free }) != approved) throw new Refused("selection_changed");
        using var source = Pin(fresh.Source.Path);
        using var target = Pin(fresh.Target.Path);
        if (Identify(fresh.Source.Path, source.Directory) != approved.Source ||
            Identify(fresh.Target.Path, target.Directory) != approved.Target) throw new Refused("selection_changed");
        if (!approved.Rollback) Copy(approved, source.Directory, target.Directory, active, ct);
        ct.ThrowIfCancellationRequested();
        if (!active()) throw new Refused("cancelled");
        switchFolder(approved.Target.Path);
    }

    private static void Copy(Plan plan, McpWindowsFiles.Node source, McpWindowsFiles.Node target,
        Func<bool> active, CancellationToken ct)
    {
        var entries = Inventory(plan.Source, source, ct);
        if (Digest(entries) != plan.Fingerprint) throw new Refused("source_changed");
        var configs = Configurations(entries, source, plan.Source.Path, plan.Target.Path, ct);
        if (ConfigDigest(configs) != plan.ConfigHash) throw new Refused("source_changed");
        var shared = entries.Where(e => e.Links > 1).ToLookup(e => e.Id);
        var written = new List<Entry>();
        var buffer = new byte[128 * 1024];
        foreach (var entry in entries)
        {
            ct.ThrowIfCancellationRequested();
            if (written.Count % 64 == 0 && !active()) throw new Refused("cancelled");
            var to = Local(Path.Combine(plan.Target.Path, entry.Name));
            using var dest = new McpWindowsFiles.Chain(to, to.Parts.Length - 1);
            if (entry.Directory)
            {
                using var folder = McpWindowsFiles.Create(dest.Directory, to.Leaf, directory: true);
                written.Add(new(entry.Name, true, folder.Id, 0, 0));
                continue;
            }
            var from = Local(Path.Combine(plan.Source.Path, entry.Name));
            using var parent = new McpWindowsFiles.Chain(from, from.Parts.Length - 1);
            using var file = OpenSource(parent.Directory, from.Leaf, entry.Name, read: true);
            if (file.Id != entry.Id || file.Links != entry.Links || file.Length != entry.Size || File.GetLastWriteTimeUtc(file.Handle).Ticks != entry.Modified)
                throw new Refused("source_changed");
            using var aliases = entry.Links > 1 ? new PortAliases(plan.Source, entry, shared[entry.Id], ct) : null;
            byte[] expected;
            using (var output = McpWindowsFiles.Create(dest.Directory, to.Leaf, directory: false))
            {
                if (configs.TryGetValue(entry.Name, out var bytes))
                {
                    written.Add(new(entry.Name, false, output.Id, 0, bytes.Length));
                    RandomAccess.Write(output.Handle, bytes, 0);
                    expected = SHA256.HashData(bytes);
                }
                else
                {
                    written.Add(new(entry.Name, false, output.Id, 0, entry.Size));
                    expected = Transfer(file, output);
                }
                RandomAccess.FlushToDisk(output.Handle);
            }
            using var verify = McpWindowsFiles.Open(dest.Directory, to.Leaf, read: true)!;
            if (verify.Id != written[^1].Id || verify.Length != written[^1].Size || !expected.AsSpan().SequenceEqual(Transfer(verify, null)))
                throw new Refused("verification_failed");
            written[^1] = written[^1] with { Modified = File.GetLastWriteTimeUtc(verify.Handle).Ticks };
        }
        if (!Inventory(plan.Target, target, ct).Select(e => e.Directory ? e with { Modified = 0 } : e).SequenceEqual(written) ||
            Digest(Inventory(plan.Source, source, ct)) != plan.Fingerprint ||
            ConfigDigest(Configurations(entries, source, plan.Source.Path, plan.Target.Path, ct)) != plan.ConfigHash)
            throw new Refused("selection_changed");
        var receipt = new Receipt("launcher-data-v1", plan.Source, plan.Target);
        var protectedText = LauncherAiSecretStore.ProtectToBase64(JsonSerializer.Serialize(receipt));
        using (var output = McpWindowsFiles.Create(target, ReceiptName, directory: false))
        {
            RandomAccess.Write(output.Handle, Encoding.UTF8.GetBytes(protectedText), 0);
            RandomAccess.FlushToDisk(output.Handle);
        }
        if (ReadReceipt(target) != receipt) throw new Refused("verification_failed");

        byte[] Transfer(McpWindowsFiles.Node input, McpWindowsFiles.Node? output)
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            for (long offset = 0; offset < input.Length;)
            {
                ct.ThrowIfCancellationRequested();
                int count = RandomAccess.Read(input.Handle, buffer, offset);
                if (count == 0) throw new Refused("verification_failed");
                hash.AppendData(buffer, 0, count);
                if (output is not null) RandomAccess.Write(output.Handle, buffer.AsSpan(0, count), offset);
                offset += count;
            }
            return hash.GetHashAndReset();
        }
    }
}
