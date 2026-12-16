using System.Text.Json.Nodes;
using LauncherVI.Ai;

internal static class AiToolProjectionChecks
{
    internal static void Run(Action<bool, string> check)
    {
        var lines = new JsonArray();
        for (int i = 0; i < 35; i++)
            lines.Add($"{i:00} {new string('l', 240)}");
        var diagnostics = new JsonObject
        {
            ["ok"] = true,
            ["launcherLogTail"] = lines,
            ["watchdogLogTail"] = new JsonArray(),
            ["logPages"] = new JsonObject
            {
                ["launcher"] = new JsonObject { ["offset"] = 0, ["hasMore"] = true, ["nextOffset"] = lines.Count },
                ["watchdog"] = new JsonObject { ["offset"] = 0, ["reason"] = "unreadable" }
            },
            ["runtimeHealth"] = new JsonObject { ["status"] = "missing_dependency" }
        };
        string payload = diagnostics.ToJsonString();
        string compacted = AiToolProjection.Compact("get_diagnostics", new(), payload);
        check(AiToolProjection.Compact("get_diagnostics", new() { ["logLines"] = 80 }, payload) == compacted &&
            AiToolProjection.Compact("get_diagnostics", new() { ["logLines"] = 81 }, payload) == payload,
            "Only the exact default log count uses the same projected page as omitted logLines");
        var projected = JsonNode.Parse(compacted)!;
        var retained = projected["launcherLogTail"]!.AsArray();
        check(compacted.Length < payload.Length / 2 &&
            retained.Count > 0 && JsonNode.DeepEquals(retained[^1], lines[^1]) &&
            projected["logPages"]!["launcher"]!["nextOffset"]!.GetValue<int>() == retained.Count &&
            projected["assistantProjection"]!["launcherLogTail"]!["omittedOlderLines"]!.GetValue<int>() == lines.Count - retained.Count,
            "diagnostics retain the newest whole lines and paginate from the projected end");
        check(JsonNode.DeepEquals(projected["runtimeHealth"], diagnostics["runtimeHealth"]) &&
            JsonNode.DeepEquals(projected["logPages"]!["watchdog"], diagnostics["logPages"]!["watchdog"]),
            "diagnostics preserve runtime evidence and unreadable-source status");
        check(AiToolProjection.Compact("get_diagnostics", new() { ["keyword"] = "missing" }, payload) == payload &&
            AiToolProjection.Compact("get_diagnostics", new() { ["offset"] = 4 }, payload) == payload,
            "targeted log calls return full tool pages");

        var row = new JsonObject
        {
            ["repoId"] = "owner/port",
            ["downloadable"] = null,
            ["bestMatchingVersion"] = "older",
            ["nextVersionOffset"] = null,
            ["availableVersions"] = new JsonArray(
                new JsonObject { ["name"] = "latest", ["gpuMatch"] = "unknown" },
                new JsonObject { ["name"] = "older", ["notes"] = new string('v', 5000) }),
            ["performance"] = new JsonObject { ["sampleCount"] = 30 }
        };
        payload = new JsonObject
        {
            ["ok"] = true, ["catalogStatus"] = "stale", ["versionOffset"] = 0,
            ["catalog"] = new JsonArray(row)
        }.ToJsonString();
        projected = JsonNode.Parse(AiToolProjection.Compact("list_repositories", new(), payload))!;
        var projectedRow = projected["catalog"]![0]!;
        check(projected["catalogStatus"]!.GetValue<string>() == "stale" &&
            projectedRow["availableVersions"]!.AsArray().Count == 1 &&
            projectedRow["nextVersionOffset"]!.GetValue<int>() == 1 &&
            projectedRow["bestMatchingVersion"]!.GetValue<string>() == "older" &&
            projectedRow.AsObject().ContainsKey("downloadable") && projectedRow["downloadable"] is null &&
            JsonNode.DeepEquals(projectedRow["performance"], row["performance"]),
            "catalog projection retains status, compatibility and performance and updates version pagination");
        check(AiToolProjection.Compact("list_repositories", new() { ["repoId"] = "owner/port" }, payload) == payload &&
            AiToolProjection.Compact("list_repositories", new() { ["versionLimit"] = 2 }, payload) == payload,
            "explicit catalog detail calls return full results");

        var active = new JsonObject { ["extraArgs"] = new JsonArray(JsonValue.Create(new string('a', 2500))) };
        var settings = new JsonObject
        {
            ["ok"] = true,
            ["activeRepoLaunchParams"] = active,
            ["globalLaunchParams"] = active.DeepClone(),
            ["uiLabels"] = new JsonObject { ["theme"] = "深色" }
        };
        projected = JsonNode.Parse(AiToolProjection.Compact("get_all_settings", new(), settings.ToJsonString()))!;
        check(JsonNode.DeepEquals(projected["activeRepoLaunchParams"], active) &&
            !projected.AsObject().ContainsKey("globalLaunchParams") &&
            projected["assistantProjection"]?["globalLaunchParams"] is not null &&
            JsonNode.DeepEquals(projected["uiLabels"], settings["uiLabels"]),
            "settings replace identical global launch parameters with an explicit reference");
        settings["globalLaunchParams"]!["fps"] = 40;
        payload = settings.ToJsonString();
        check(AiToolProjection.Compact("get_all_settings", new(), payload) == payload,
            "different active and global launch parameters remain intact");

        payload = new JsonObject { ["ok"] = false, ["message"] = new string('e', 5000) }.ToJsonString();
        check(AiToolProjection.Compact("get_diagnostics", new(), payload) == payload &&
            AiToolProjection.Compact("download_repository", new(), payload) == payload &&
            AiToolProjection.Compact("get_diagnostics", new(), new string('x', 5000)) == new string('x', 5000) &&
            AiToolProjection.Compact("get_all_settings", new(), "{ \"ok\":true }") == "{ \"ok\":true }",
            "error, unrelated tool, invalid JSON and small results pass through unchanged");
    }
}
