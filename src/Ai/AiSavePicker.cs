using System.Text.Json.Nodes;

namespace LauncherVI.Ai;

// Only the in-process drawer has a native picker. Leave the shared stdio schema and
// explicit-path scanner untouched, including validation and the separate import approval.
internal sealed class AiSavePicker
{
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
        return true;
    }

    internal bool TryResolveImport(JsonObject input, out JsonObject local)
    {
        local = input;
        if (input["sourceRoot"] is not JsonValue value || !value.TryGetValue<string>(out var reference) ||
            !reference.StartsWith(Prefix, StringComparison.Ordinal)) return true; // Explicit path.
        if (!_roots.TryGetValue(reference, out var path)) return false;
        local = input.DeepClone().AsObject();
        local["sourceRoot"] = path;
        return true;
    }

    internal static void Advertise(JsonArray tools)
    {
        var tool = tools.OfType<JsonObject>().FirstOrDefault(t => (string?)t["name"] == "scan_saves_directory");
        if (tool?["inputSchema"] is not JsonObject schema) return;
        schema.Remove("required");
        tool["description"] = "Read only. Omit path to let the player pick a local saves folder when the location is unknown. " +
            "Stop after cancellation. With a path, scan a user-specified folder, parent or nested slot. " +
            "Pass root from the latest scan unchanged as sourceRoot for import. A save-ref- is local to this chat. Show slotNumber and title, never IDs.";
    }
}
