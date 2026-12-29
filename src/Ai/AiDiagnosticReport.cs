using System.Text.Json;
using System.Text.Json.Nodes;

namespace LauncherVI.Ai;

internal static class AiDiagnosticReport
{
    private static readonly JsonSerializerOptions DefaultIndentedJson = new(JsonSerializerOptions.Default) { WriteIndented = true };

    private static JsonObject Select(JsonNode? from, params string[] keys)
    {
        var allowed = new JsonObject();
        foreach (string key in keys)
            if (from?[key] is JsonValue value) allowed[key] = value.DeepClone();
        return allowed;
    }

    internal static JsonObject Hardware(JsonNode hardware, string version) => new()
    {
        ["launcher"] = version,
        ["gpu"] = Select(hardware["primaryGpu"], "model", "dedicatedMemoryGiB"),
        ["cpu"] = Select(hardware["cpu"], "logicalThreads", "physicalCores"),
        ["memory"] = Select(hardware["memory"], "totalBytes")
    };

    internal static string Compose(JsonNode hardware, JsonNode diagnostics, JsonNode settings, string version)
    {
        JsonArray Logs(string key)
        {
            var result = new JsonArray();
            if (diagnostics[key] is JsonArray lines)
                foreach (var line in lines.OfType<JsonValue>().TakeLast(40))
                {
                    if (!line.TryGetValue<string>(out var text)) continue;
                    string safe = AiReplyPresentation.Draft(text);
                    if (safe.Length != 0) result.Add(safe);
                }
            return result;
        }

        var data = Hardware(hardware, version);
        data["createdAt"] = DateTimeOffset.UtcNow.ToString("O");
        data["cache"] = Select(diagnostics["shaderCache"], "totalBytes");
        data["precompile"] = Select(settings["precompile"], "cacheMode", "autoPruneCache", "autoPruneMaxGb");
        data["launch"] = Select(settings["activeRepoLaunchParams"], "res", "fps", "dlss", "framegen", "rayTracing", "vsync");
        data["launcherLog"] = Logs("launcherLogTail");
        data["updateLog"] = Logs("watchdogLogTail");
        return data.ToJsonString(DefaultIndentedJson);
    }
}
