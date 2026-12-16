using System.Text.Json.Nodes;

namespace LauncherVI.Ai;

// Only the in-process drawer has a native picker. Leave the shared stdio schema and
// explicit-path scanner untouched, including validation and the separate import approval.
internal static class AiSavePicker
{
    internal static void Advertise(JsonArray tools)
    {
        var tool = tools.OfType<JsonObject>().FirstOrDefault(t => (string?)t["name"] == "scan_saves_directory");
        if (tool?["inputSchema"] is not JsonObject schema) return;
        schema.Remove("required");
        tool["description"] = "Read only. Omit path to let the player pick a local saves folder when the location is unknown. " +
            "Stop after cancellation. With a path, scan a user-specified folder, parent or nested slot. " +
            "Use returned root and slot IDs for import. Show slotNumber and title as progress, never the internal ID.";
    }
}
