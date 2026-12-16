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
            "Rollback switches back to retained originals without syncing changes. Both require manual restart. No model paths. Never retry refusal.",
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
    private sealed record Entry(string Name, bool Directory, ulong Id, long Modified, long Size);
    internal sealed record Plan(Folder Source, Folder Target, int Files, long Bytes, long Free, string Fingerprint, bool Rollback);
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

    private static List<Entry> Inventory(Folder root, McpWindowsFiles.Node dir, CancellationToken ct)
    {
        var entries = new List<Entry>();
        Walk(dir, "", 0);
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
                using var item = McpWindowsFiles.Open(parent, name)!;
                entries.Add(new(relative, item.IsDirectory, item.Id,
                    File.GetLastWriteTimeUtc(item.Handle).Ticks, item.IsDirectory ? 0 : item.Length));
                if (item.IsDirectory)
                {
                    using var child = McpWindowsFiles.Open(parent, name, directoryOnly: true)!;
                    Walk(child, relative + "\\", depth + 1);
                }
                else
                {
                    // Metadata-only opens can succeed even when an exclusive writer
                    // would block the later copy. Check read access before creating files.
                    using var readable = McpWindowsFiles.Open(parent, name, read: true)!;
                    if (readable.Id != item.Id) throw new Refused("selection_changed");
                }
            }
        }
    }

    private static string Digest(IEnumerable<Entry> entries)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var row in entries)
            hash.AppendData(Encoding.UTF8.GetBytes($"{row.Name}\0{row.Directory}:{row.Id}:{row.Modified}:{row.Size}\n"));
        return Convert.ToHexString(hash.GetHashAndReset());
    }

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
        long size = entries.Sum(e => e.Size);
        if (free < size + entries.Count * 4096L + 16 * 1024 * 1024L) throw new Refused("insufficient_space");
        return new(original, next, entries.Count(e => !e.Directory), size, free, Digest(entries), false);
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
            using var file = McpWindowsFiles.Open(parent.Directory, from.Leaf, read: true)!;
            if (file.Id != entry.Id || file.Length != entry.Size || File.GetLastWriteTimeUtc(file.Handle).Ticks != entry.Modified)
                throw new Refused("source_changed");
            byte[] expected;
            using (var output = McpWindowsFiles.Create(dest.Directory, to.Leaf, directory: false))
            {
                written.Add(new(entry.Name, false, output.Id, 0, entry.Size));
                expected = Transfer(file, output);
                RandomAccess.FlushToDisk(output.Handle);
            }
            using var verify = McpWindowsFiles.Open(dest.Directory, to.Leaf, read: true)!;
            if (verify.Id != written[^1].Id || verify.Length != entry.Size || !expected.AsSpan().SequenceEqual(Transfer(verify, null)))
                throw new Refused("verification_failed");
            written[^1] = written[^1] with { Modified = File.GetLastWriteTimeUtc(verify.Handle).Ticks };
        }
        if (!Inventory(plan.Target, target, ct).Select(e => e.Directory ? e with { Modified = 0 } : e).SequenceEqual(written) ||
            Digest(Inventory(plan.Source, source, ct)) != plan.Fingerprint) throw new Refused("selection_changed");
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
