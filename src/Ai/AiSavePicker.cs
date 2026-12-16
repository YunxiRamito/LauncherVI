using System.Text.Json.Nodes;

namespace LauncherVI.Ai;

// Only the in-process drawer has a native picker. Leave the shared stdio schema and
// explicit-path scanner untouched, including validation and the separate import approval.
internal sealed class AiSavePicker(TimeProvider clock)
{
    internal DateTimeOffset Expires { get; private set; }
    // These references identify paths, never authorization. The MCP executor still
    // validates the local source, slots and destination and asks for native approval.
    private const string Prefix = "save-ref-";
    private Dictionary<string, string> _roots = new(StringComparer.Ordinal);

    internal void Clear() => _roots = new(StringComparer.Ordinal);

    internal bool ProtectRoots(JsonObject payload)
    {
        if (payload["roots"] is not JsonArray rows) return false;
        var roots = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            if (row is not JsonObject item || item["root"] is not JsonValue value ||
                !value.TryGetValue<string>(out var path) || string.IsNullOrWhiteSpace(path)) return false;
            string reference = Prefix + Guid.NewGuid().ToString("N")[..16];
            roots.Add(reference, path);
            item["root"] = reference;
        }
        _roots = roots;
        Expires = clock.GetUtcNow().AddMinutes(10);
        return true;
    }

    internal bool TryResolveImport(JsonObject input, out JsonObject local)
    {
        local = input;
        if (input["sourceRoot"] is not JsonValue value || !value.TryGetValue<string>(out var reference) ||
            !reference.StartsWith(Prefix, StringComparison.Ordinal)) return true; // Explicit path.
        if (clock.GetUtcNow() >= Expires) Clear();
        if (!_roots.TryGetValue(reference, out var path)) return false;
        local = input.DeepClone().AsObject();
        local["sourceRoot"] = path;
        return true;
    }

    private const string DirectoryPrefix = "save-dir-ref-";
    private readonly Dictionary<string, string> _directories = new(StringComparer.Ordinal);
    private DateTimeOffset _directoriesExpire;

    // Inventory references are for discovery only. They cannot act as a scanned
    // sourceRoot, approve a change or give general file tools access to a path.
    internal void ProtectInventory(JsonObject payload)
    {
        _directories.Clear();
        _directoriesExpire = clock.GetUtcNow().AddMinutes(10);
        if (payload["workshopItems"] is JsonArray mods)
            foreach (var mod in mods.OfType<JsonObject>()) mod.Remove("installedPath");
        if (payload["saves"] is not JsonObject saves) return;
        saves.Remove("backupDir");
        if (saves["backups"] is JsonArray backups)
            foreach (var backup in backups.OfType<JsonObject>()) backup.Remove("path");

        var references = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        void Protect(JsonObject row, string key)
        {
            if (row[key] is not JsonValue value || !value.TryGetValue<string>(out var path) ||
                string.IsNullOrWhiteSpace(path)) return;
            if (!references.TryGetValue(path, out string? reference))
            {
                reference = DirectoryPrefix + Guid.NewGuid().ToString("N")[..16];
                references.Add(path, reference);
                _directories.Add(reference, path);
            }
            row[key] = reference;
        }

        Protect(saves, "activeSavesDir");
        Protect(saves, "candidateSavesDir");
        if (saves["roots"] is JsonArray roots)
            foreach (var row in roots.OfType<JsonObject>())
            {
                row.Remove("base");
                row.Remove("label"); // Can be a local folder name.
                Protect(row, "savesDir");
            }
    }

    internal bool TryResolveDirectory(string name, JsonObject input, out JsonObject local)
    {
        local = input;
        var raw = name == "update_settings" ? (input["directories"] as JsonObject)?["savesDir"] : input["path"];
        if (raw is not JsonValue value || !value.TryGetValue<string>(out var reference) ||
            !reference.StartsWith(DirectoryPrefix, StringComparison.Ordinal)) return true;
        if (clock.GetUtcNow() >= _directoriesExpire) _directories.Clear();
        if (name is not ("scan_saves_directory" or "update_settings") ||
            !_directories.TryGetValue(reference, out var path)) return false;
        local = input.DeepClone().AsObject();
        if (name == "update_settings") local["directories"]!["savesDir"] = path;
        else local["path"] = path;
        return true;
    }

    internal static void ProtectBackups(JsonObject payload)
    {
        payload.Remove("savesDir");
        if (payload["backupFile"] is JsonValue file && file.TryGetValue<string>(out var path))
            payload["backupFile"] = System.IO.Path.GetFileName(path);
        if (payload["prunedOldBackups"] is JsonArray removed)
            for (int i = 0; i < removed.Count; i++)
                if (removed[i] is JsonValue prior && prior.TryGetValue<string>(out var oldPath))
                    removed[i] = System.IO.Path.GetFileName(oldPath);
    }

    internal static void ProtectSaveSettings(JsonObject payload)
    {
        if (payload["directories"] is JsonObject directories)
            foreach (string key in new[] { "savesDir", "effectiveSavesDir", "effectiveSaveBackupDir",
                "savesDirOverride", "saveBackupDirOverride", "saveBackupDir" }) directories.Remove(key);
        if (payload["saves"] is not JsonObject saves) return;
        saves["customDirectory"] = !string.IsNullOrWhiteSpace(saves["dir"]?.ToString());
        saves["customBackupDirectory"] = !string.IsNullOrWhiteSpace(saves["backupDir"]?.ToString());
        saves.Remove("dir");
        saves.Remove("backupDir");
    }

    internal static void Advertise(JsonArray tools)
    {
        var inventory = tools.OfType<JsonObject>().FirstOrDefault(t => (string?)t["name"] == "list_saves_and_mods");
        if (inventory is not null)
            inventory["description"] = "List Workshop items, saves, backups and detected roots. A save-dir-ref- is a temporary local directory ID. Pass it unchanged to scan_saves_directory.path or, only if requested, update_settings.directories.savesDir. Never display IDs or use them as file paths. If candidateSavesDir exists, suggest checking it first.";
        var tool = tools.OfType<JsonObject>().FirstOrDefault(t => (string?)t["name"] == "scan_saves_directory");
        if (tool?["inputSchema"] is not JsonObject schema) return;
        schema.Remove("required");
        tool["description"] = "Read only. Omit path to let the player pick a local saves folder when the location is unknown. " +
            "Stop after cancellation. With path, scan a user-specified folder, nested slot or save-dir-ref- from list_saves_and_mods. " +
            "Pass root from the latest scan unchanged as sourceRoot for import. A save-ref- is local to this chat. Show slotNumber and title, never IDs.";
    }
}
