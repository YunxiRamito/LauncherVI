using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LauncherVI.Ai;

internal static class AiToolProjection
{
    private const int MinimumPayloadLength = 4000;
    private const int DiagnosticLogBudget = 2500;
    private static readonly JsonSerializerOptions CompactJson = new(JsonSerializerOptions.Default)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    // A turn is trimmed as a unit, so its first complete diagnostic stays in
    // the request with every page that refers to it. Never cache the reads themselves.
    internal sealed class DiagnosticHistory(bool official = true)
    {
        private const int GatewayLimit = 24_000;
        private const string Marker = "unchangedFromFirstDiagnostic";
        private static readonly string[] Sections = ["crashArtifacts", "shaderCache", "runtimeHealth"];
        private JsonObject? _first;

        internal string Compact(string payload)
        {
            try
            {
                if (JsonNode.Parse(payload) is not JsonObject result ||
                    result["ok"] is not JsonValue ok || !ok.TryGetValue<bool>(out bool success) || !success ||
                    result.ContainsKey("error") || result.ContainsKey(Marker) || result.ContainsKey("gatewayTruncated") ||
                    result["launcherLogTail"] is not JsonArray || result["watchdogLogTail"] is not JsonArray ||
                    result["logPages"] is not JsonObject || result["crashArtifacts"] is not JsonArray ||
                    result["shaderCache"] is not JsonObject || result["runtimeHealth"] is not JsonObject)
                    return payload;

                if (_first is null)
                {
                    if (official && payload.Length > GatewayLimit) return FitGateway(result);
                    _first = new JsonObject();
                    foreach (string key in Sections) _first[key] = result[key]!.DeepClone();
                    return payload;
                }

                var unchanged = new JsonArray();
                foreach (string key in Sections)
                {
                    if (!JsonNode.DeepEquals(result[key], _first[key])) continue;
                    result.Remove(key);
                    unchanged.Add(JsonValue.Create(key));
                }
                if (unchanged.Count > 0) result[Marker] = unchanged;
                string compact = unchanged.Count == 0 ? payload : result.ToJsonString(CompactJson);
                if (official && compact.Length > GatewayLimit && payload.Length > GatewayLimit)
                    return FitGateway(result);
                return compact.Length < payload.Length ? compact : payload;
            }
            catch (Exception error) when (error is JsonException or ArgumentException or InvalidOperationException)
            {
                return payload;
            }
        }

        // Keep a complete tool message under the official gateway's UTF-16 limit.
        // Bound metadata before trimming potentially more useful filtered log hits.
        private static string FitGateway(JsonObject result)
        {
            result["gatewayTruncated"] = true;
            void LimitRows(JsonObject owner, string key, int budget)
            {
                if (owner[key] is not JsonArray rows) return;
                int keep = 0;
                foreach (var row in rows)
                {
                    budget -= (row?.ToJsonString(CompactJson).Length ?? 4) + 1;
                    if (budget < 0) break;
                    keep++;
                }
                if (keep == rows.Count) return;
                owner[key + "Omitted"] = rows.Count - keep;
                owner[key] = new JsonArray(rows.Take(keep).Select(r => r?.DeepClone()).ToArray());
            }
            LimitRows(result, "crashArtifacts", 3600);
            if (result["shaderCache"] is JsonObject shaders) LimitRows(shaders, "roots", 2000);
            string body = result.ToJsonString(CompactJson);
            if (body.Length <= GatewayLimit) return body;

            var pages = result["logPages"]!.AsObject();
            var changes = result["assistantProjection"] as JsonObject ?? new JsonObject();
            foreach (var (key, source) in new[] { ("launcherLogTail", "launcher"), ("watchdogLogTail", "watchdog") })
            {
                if (result[key] is not JsonArray { Count: > 0 } lines || pages[source] is not JsonObject page)
                    continue;
                // A single line may exceed the budget after JSON escaping. Flag
                // the clipped line; offsets still count it as one source record.
                if (lines[^1] is JsonValue last && last.TryGetValue<string>(out var line) &&
                    last.ToJsonString(CompactJson).Length > 5600)
                {
                    int length = Math.Min(900, line.Length);
                    if (length > 0 && char.IsHighSurrogate(line[length - 1])) length--;
                    lines[^1] = line[..length] + "…";
                    page["partial"] = true;
                }
                KeepRecentLines(result, pages, key, source, changes, 5600);
            }
            if (changes.Count != 0 && changes.Parent is null) result["assistantProjection"] = changes;
            body = result.ToJsonString(CompactJson);
            if (body.Length <= GatewayLimit) return body;
            return """{"ok":false,"gatewayTruncated":true,"error":"diagnostics_too_large","hint":"Narrow the log keyword or time range."}""";
        }
    }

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

    private static void KeepRecentLines(JsonObject result, JsonObject pages, string key, string source, JsonObject changes,
        int budget = DiagnosticLogBudget)
    {
        if (result[key] is not JsonArray { Count: > 1 } lines ||
            pages[source] is not JsonObject page ||
            page["offset"] is not JsonValue offsetNode || !offsetNode.TryGetValue<int>(out int offset) || offset is < 0 or > 50000)
            return;

        // MCP returns oldest to newest, with offsets counted from the newest matching line.
        long size = 0;
        int firstKept = lines.Count;
        for (int i = lines.Count - 1; i >= 0; i--)
        {
            size += (lines[i]?.ToJsonString(CompactJson).Length ?? 4) + 1;
            if (size > budget && firstKept < lines.Count)
                break;
            firstKept = i;
        }

        if (firstKept == 0) return;
        result[key] = new JsonArray(lines.Skip(firstKept).Select(line => line?.DeepClone()).ToArray());
        page["hasMore"] = true;
        page["nextOffset"] = offset + lines.Count - firstKept;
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
