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
        CheckDiagnosticHistory(check, projected.AsObject());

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

    private static void CheckDiagnosticHistory(Action<bool, string> check, JsonObject projected)
    {
        const string marker = "unchangedFromFirstDiagnostic";
        string[] stableFields = ["crashArtifacts", "shaderCache", "runtimeHealth"];
        projected = (JsonObject)projected.DeepClone();
        projected["crashArtifacts"] = new JsonArray(new JsonObject { ["summary"] = new string('a', 3_000) });
        projected["shaderCache"] = new JsonObject { ["summary"] = new string('s', 3_000) };
        projected["runtimeHealth"]!["description"] = new string('r', 3_000);
        string baseline = projected.ToJsonString();
        var history = new AiToolProjection.DiagnosticHistory();
        check(history.Compact(baseline) == baseline, "first complete diagnostic is sent verbatim");

        var page = (JsonObject)projected.DeepClone();
        page["launcherLogTail"] = new JsonArray(JsonValue.Create("filtered launcher line"));
        page["watchdogLogTail"] = new JsonArray(JsonValue.Create("filtered watchdog line"));
        page["logPages"]!["launcher"]!["offset"] = 4;
        page["logPages"]!["launcher"]!["nextOffset"] = 5;
        page["runtimeHealth"]!["status"] = "ready";
        string pagePayload = page.ToJsonString();
        var reduced = JsonNode.Parse(history.Compact(pagePayload))!.AsObject();
        check(HasExactly(reduced, "crashArtifacts", "shaderCache") &&
            JsonNode.DeepEquals(reduced["runtimeHealth"], page["runtimeHealth"]) &&
            JsonNode.DeepEquals(reduced["launcherLogTail"], page["launcherLogTail"]) &&
            JsonNode.DeepEquals(reduced["watchdogLogTail"], page["watchdogLogTail"]) &&
            JsonNode.DeepEquals(reduced["logPages"], page["logPages"]),
            "repeat diagnostic preserves changing runtime health, filtered log lines and pagination");

        string returned = history.Compact(baseline);
        check(returned.Length < baseline.Length / 2 &&
            HasExactly(JsonNode.Parse(returned)!.AsObject(), stableFields),
            "returning to the first diagnostic omits three identical sections and halves the synthetic request data");
        check(new AiToolProjection.DiagnosticHistory().Compact(baseline) == baseline,
            "a different turn does not reuse diagnostic history");

        CheckOversizedDiagnosticHistory(check, projected);
        var failed = (JsonObject)projected.DeepClone();
        failed["ok"] = false;
        var invalid = (JsonObject)projected.DeepClone();
        invalid["watchdogLogTail"] = new JsonObject();
        var premarked = (JsonObject)projected.DeepClone();
        premarked[marker] = new JsonArray(JsonValue.Create("runtimeHealth"));
        foreach (string ignored in new[] { failed.ToJsonString(), invalid.ToJsonString(), premarked.ToJsonString(), "{broken" })
        {
            var freshHistory = new AiToolProjection.DiagnosticHistory();
            check(freshHistory.Compact(ignored) == ignored && freshHistory.Compact(baseline) == baseline &&
                freshHistory.Compact(ignored) == ignored && freshHistory.Compact(baseline) == returned,
                "failed, malformed and already marked diagnostics neither establish nor replace the reference");
        }

        const string tiny = """{"ok":true,"launcherLogTail":[],"watchdogLogTail":[],"logPages":{},"crashArtifacts":[],"shaderCache":{},"runtimeHealth":{}}""";
        var tinyHistory = new AiToolProjection.DiagnosticHistory();
        check(tinyHistory.Compact(tiny) == tiny && tinyHistory.Compact(tiny) == tiny,
            "small diagnostics stay intact when the reference marker would make them larger");

        bool HasExactly(JsonObject result, params string[] omitted) =>
            result[marker] is JsonArray names &&
            names.Select(name => name!.GetValue<string>()).ToHashSet().SetEquals(omitted) &&
            names.Count == omitted.Length && omitted.All(name => !result.ContainsKey(name));
    }

    private static void CheckOversizedDiagnosticHistory(Action<bool, string> check, JsonObject baseline)
    {
        const int limit = 24_000;
        const string marker = "unchangedFromFirstDiagnostic";
        const int offset = 11;
        var oversized = (JsonObject)baseline.DeepClone();
        var launcherLines = new JsonArray();
        var watchdogLines = new JsonArray();
        for (int i = 0; i < 20; i++)
        {
            launcherLines.Add($"launcher {i:00} {new string('l', 900)}");
            watchdogLines.Add($"watchdog {i:00} {new string('w', 900)}");
        }
        oversized["launcherLogTail"] = launcherLines;
        oversized["watchdogLogTail"] = watchdogLines;
        var launcherPage = oversized["logPages"]!["launcher"]!;
        launcherPage["offset"] = offset;
        launcherPage["nextOffset"] = offset + launcherLines.Count;
        launcherPage["hasMore"] = false;
        oversized["logPages"]!["watchdog"] = new JsonObject
        {
            ["offset"] = 0, ["nextOffset"] = watchdogLines.Count, ["hasMore"] = false
        };

        string payload = oversized.ToJsonString();
        var history = new AiToolProjection.DiagnosticHistory();
        for (int i = 0; i < 2; i++)
        {
            string result = history.Compact(payload);
            var parsed = JsonNode.Parse(result)!;
            var keptLauncher = parsed["launcherLogTail"]!.AsArray();
            var keptWatchdog = parsed["watchdogLogTail"]!.AsArray();
            check(payload.Length > limit && result.Length <= limit &&
                keptLauncher.Count is > 0 and < 20 && keptWatchdog.Count > 0 &&
                JsonNode.DeepEquals(keptLauncher, new JsonArray(launcherLines.TakeLast(keptLauncher.Count)
                    .Select(line => line!.DeepClone()).ToArray())) &&
                JsonNode.DeepEquals(keptWatchdog, new JsonArray(watchdogLines.TakeLast(keptWatchdog.Count)
                    .Select(line => line!.DeepClone()).ToArray())) &&
                (int?)parsed["logPages"]!["launcher"]!["nextOffset"] == offset + keptLauncher.Count &&
                (bool?)parsed["logPages"]!["launcher"]!["hasMore"] == true &&
                parsed[marker] is null && JsonNode.DeepEquals(parsed["runtimeHealth"], oversized["runtimeHealth"]),
                "each oversized official diagnostic retains whole newest lines, both log sources and accurate pagination");
        }
        check(history.Compact(baseline.ToJsonString()) == baseline.ToJsonString(),
            "an oversized first diagnostic does not become the reference for later static fields");
        check(new AiToolProjection.DiagnosticHistory(false).Compact(payload) == payload,
            "custom mode sends its first oversized diagnostic unchanged");

        var nearLimit = (JsonObject)baseline.DeepClone();
        nearLimit["launcherLogTail"] = new JsonArray(launcherLines.TakeLast(18)
            .Select(line => line!.DeepClone()).ToArray());
        string nearLimitPayload = nearLimit.ToJsonString();
        var referenced = JsonNode.Parse(history.Compact(nearLimitPayload))!;
        check(nearLimitPayload.Length > limit && referenced.ToJsonString().Length <= limit &&
            referenced[marker] is JsonArray { Count: 3 } &&
            JsonNode.DeepEquals(referenced["launcherLogTail"], nearLimit["launcherLogTail"]),
            "a complete earlier diagnostic permits section references before trimming log lines");

        var escaped = (JsonObject)baseline.DeepClone();
        string escapedLine = string.Concat(Enumerable.Repeat("\\\"\n汉", 10_000));
        escaped["launcherLogTail"] = new JsonArray(JsonValue.Create(escapedLine));
        escaped["watchdogLogTail"] = new JsonArray(JsonValue.Create("watchdog still available"));
        string escapedResult = new AiToolProjection.DiagnosticHistory().Compact(escaped.ToJsonString());
        var escapedJson = JsonNode.Parse(escapedResult)!;
        check(escapedResult.Length <= limit &&
            escapedJson["launcherLogTail"] is JsonArray { Count: 1 } partial &&
            ((string?)partial[0]) is { Length: > 0 } fragment && fragment.Length < escapedLine.Length &&
            (bool?)escapedJson["logPages"]!["launcher"]!["partial"] == true &&
            JsonNode.DeepEquals(escapedJson["watchdogLogTail"], escaped["watchdogLogTail"]),
            "an extremely escaped line has a marked partial preview and keeps the other log source");

        var manyArtifacts = (JsonObject)baseline.DeepClone();
        var artifacts = new JsonArray();
        for (int i = 0; i < 100; i++)
            artifacts.Add(new JsonObject { ["summary"] = $"crash {i}: {new string('c', 500)}" });
        manyArtifacts["crashArtifacts"] = artifacts;
        string artifactResult = new AiToolProjection.DiagnosticHistory().Compact(manyArtifacts.ToJsonString());
        var artifactJson = JsonNode.Parse(artifactResult)!;
        check(artifactResult.Length <= limit && artifactJson["crashArtifacts"] is JsonArray { Count: > 0 and < 100 } &&
            (bool?)artifactJson["gatewayTruncated"] == true,
            "oversized artifact arrays retain a subset and expose truncation explicitly");
    }
}
