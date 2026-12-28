using System.Text.Json;
using System.Text.Json.Nodes;

namespace LauncherVI.Ai;

internal static class AiDiagnosticReport
{
    private static readonly JsonSerializerOptions DefaultIndentedJson = new(JsonSerializerOptions.Default) { WriteIndented = true };

    internal static string Compose(JsonNode hardware, JsonNode diagnostics, JsonNode settings, string version)
    {
        static JsonObject Select(JsonNode? from, params string[] keys)
        {
            var allowed = new JsonObject();
            foreach (string key in keys)
                if (from?[key] is JsonValue value) allowed[key] = value.DeepClone();
            return allowed;
        }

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

        var data = new JsonObject
        {
            ["launcher"] = version, ["createdAt"] = DateTimeOffset.UtcNow.ToString("O"),
            ["gpu"] = Select(hardware["primaryGpu"], "model", "dedicatedMemoryGiB"),
            ["cpu"] = Select(hardware["cpu"], "logicalThreads", "physicalCores"),
            ["memory"] = Select(hardware["memory"], "totalBytes"),
            ["cache"] = Select(diagnostics["shaderCache"], "totalBytes"),
            ["precompile"] = Select(settings["precompile"], "cacheMode", "autoPruneCache", "autoPruneMaxGb"),
            ["launch"] = Select(settings["activeRepoLaunchParams"], "res", "fps", "dlss", "framegen", "rayTracing", "vsync"),
            ["launcherLog"] = Logs("launcherLogTail"), ["updateLog"] = Logs("watchdogLogTail")
        };
        return data.ToJsonString(DefaultIndentedJson);
    }
}
