using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LauncherVI.Ai;

internal static class AiToolProjection
{
    private const int MinimumPayloadLength = 4000;
    private const int DiagnosticLogBudget = 2500;
    private static readonly JsonSerializerOptions CompactJson = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    // Keep the model-visible page and duplicate detection in sync with the MCP default.
    internal static bool IsDefaultDiagnostics(JsonObject args) =>
        args.Count == 0 || (args.Count == 1 && args["logLines"] is JsonValue lines &&
            lines.TryGetValue<int>(out int count) && count == 80);

    internal static string Compact(string name, JsonObject args, string payload)
    {
        if (payload.Length < MinimumPayloadLength ||
            name is not ("get_diagnostics" or "get_all_settings" or "list_repositories"))
            return payload;

        try
        {
            if (JsonNode.Parse(payload) is not JsonObject result ||
                result["ok"] is not JsonValue ok || !ok.TryGetValue<bool>(out bool succeeded) || !succeeded ||
                result.ContainsKey("error") || result.ContainsKey("assistantProjection"))
                return payload;

            var changes = new JsonObject();
            switch (name)
            {
                case "get_diagnostics" when IsDefaultDiagnostics(args) && result["logPages"] is JsonObject pages:
                    KeepRecentLines(result, pages, "launcherLogTail", "launcher", changes);
                    KeepRecentLines(result, pages, "watchdogLogTail", "watchdog", changes);
                    break;
                case "get_all_settings":
                    if (result["globalLaunchParams"] is JsonObject global &&
                        result["activeRepoLaunchParams"] is JsonObject active && JsonNode.DeepEquals(global, active))
                    {
                        result.Remove("globalLaunchParams");
                        changes["globalLaunchParams"] = "Identical to activeRepoLaunchParams in this snapshot. Read its values there.";
                    }
                    break;
                case "list_repositories" when !args.ContainsKey("repoId") &&
                                              !args.ContainsKey("versionOffset") &&
                                              !args.ContainsKey("versionLimit"):
                    KeepLatestVersions(result, changes);
                    break;
            }

            if (changes.Count == 0) return payload;
            result["assistantProjection"] = changes;
            string compacted = result.ToJsonString(CompactJson);
            return compacted.Length < payload.Length ? compacted : payload;
        }
        catch (JsonException)
        {
            return payload;
        }
    }

    private static void KeepRecentLines(JsonObject result, JsonObject pages, string key, string source, JsonObject changes)
    {
        if (result[key] is not JsonArray { Count: > 1 } lines ||
            pages[source] is not JsonObject page ||
            page["offset"] is not JsonValue offsetNode || !offsetNode.TryGetValue<int>(out int offset) || offset != 0)
            return;

        // MCP returns oldest to newest, with offsets counted from the newest matching line.
        long size = 0;
        int firstKept = lines.Count;
        for (int i = lines.Count - 1; i >= 0; i--)
        {
            size += (lines[i]?.ToJsonString(CompactJson).Length ?? 4) + 1;
            if (size > DiagnosticLogBudget && firstKept < lines.Count)
                break;
            firstKept = i;
        }

        if (firstKept == 0) return;
        result[key] = new JsonArray(lines.Skip(firstKept).Select(line => line?.DeepClone()).ToArray());
        page["hasMore"] = true;
        page["nextOffset"] = lines.Count - firstKept;
        changes[key] = new JsonObject
        {
            ["omittedOlderLines"] = firstKept,
            ["readMore"] = "Call get_diagnostics with this source's logPages.nextOffset as offset, or use keyword/since/until."
        };
    }

    private static void KeepLatestVersions(JsonObject result, JsonObject changes)
    {
        if (result["catalog"] is not JsonArray catalog ||
            result["versionOffset"] is not JsonValue offsetNode ||
            !offsetNode.TryGetValue<int>(out int offset) || offset != 0)
            return;

        int omitted = 0;
        foreach (var row in catalog.OfType<JsonObject>())
        {
            if (row["availableVersions"] is not JsonArray { Count: > 1 } versions) continue;
            omitted += versions.Count - 1;
            row["availableVersions"] = new JsonArray(versions[0]?.DeepClone());
            row["nextVersionOffset"] = 1;
        }
        if (omitted == 0) return;
        changes["catalog"] = new JsonObject
        {
            ["omittedVersionEntries"] = omitted,
            ["readMore"] = "Call list_repositories with the exact repoId and the row's nextVersionOffset as versionOffset. Preserve includeAllBrands and includePerformance when relevant."
        };
    }
}
