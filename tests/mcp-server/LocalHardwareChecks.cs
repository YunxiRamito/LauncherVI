using System.Diagnostics;
using System.Text.Json.Nodes;
using LauncherVI.Mcp;

internal static class LocalHardwareChecks
{
    internal static void CheckSchema(JsonObject hardware, Action<bool, string> check)
    {
        check(hardware["collectionStatus"]?.GetValue<string>() is "complete" or "partial" or "unavailable" or "timeout" or "cancelled",
            "hardware has explicit collection status");
        check(hardware["gpus"] is JsonArray && hardware["cpu"]?["processors"] is JsonArray && hardware["memory"] is JsonObject,
            "hardware always has stable GPU/CPU/RAM containers");
        check(hardware["os"]?["version"] is JsonValue && hardware["os"]?["architecture"] is JsonValue,
            "hardware contains OS version and architecture");
        check(hardware["runtime"]?["dotnet"] is JsonValue && hardware["runtime"]?["launcherVersion"] is JsonValue
            && hardware["runtime"]?["launcherFileVersion"] is JsonValue, "hardware contains .NET and Launcher versions");
        string[] keys = ["ok", "collectionStatus", "sampledAtUtc", "cacheMaxAgeSeconds", "gpus", "cpu", "memory", "os", "runtime", "warnings"];
        check(hardware.Select(p => p.Key).ToHashSet().SetEquals(keys), "hardware root uses strict field allowlist");
    }

    internal static async Task RunAsync(Action<bool, string> check)
    {
        const string fixture = """
            {"gpus":[{"model":"NVIDIA GeForce RTX 4090","dedicatedMemoryBytes":25769803776,"reportedAdapterRamBytes":4293918720,"PNPDeviceID":"SECRET_PNP"},
                     {"model":"Intel(R) UHD Graphics","dedicatedMemoryBytes":null}],
             "processors":[{"model":"AMD Ryzen 9 7950X 16-Core Processor","physicalCores":16,"logicalThreads":32},
                           {"model":"AMD Ryzen 9 7950X 16-Core Processor","physicalCores":16,"logicalThreads":32}],
             "totalMemoryBytes":68719476736,"serialNumber":"SECRET_SERIAL","username":"SECRET_USER",
             "token":"SECRET_TOKEN","path":"C:\\Users\\SECRET_USER\\private","error":"SECRET_ERROR"}
            """;
        int calls = 0;
        var reader = new LocalHardwareReader("test-display", "1.2.3.4", _ =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(fixture);
        });
        var result = await reader.ReadAsync(CancellationToken.None);
        CheckSchema(result, check);
        check(result["gpus"]!.AsArray().Count == 2, "multi-GPU names preserved separately");
        check(result["gpus"]![0]!["dedicatedMemoryBytes"]!.GetValue<long>() == 25769803776
            && result["gpus"]![0]!["dedicatedMemoryGiB"]!.GetValue<double>() == 24, "64-bit VRAM above 4 GiB preserved");
        check(result["gpus"]![1]!["dedicatedMemoryBytes"] is null, "iGPU unknown VRAM stays unknown, not shared RAM");
        check(result["cpu"]!["physicalCores"]!.GetValue<long>() == 32
            && result["cpu"]!["logicalThreads"]!.GetValue<long>() == 64, "multi-socket core/thread totals correct");
        check(result["memory"]!["totalBytes"]!.GetValue<long>() == 68719476736, "64-bit total physical RAM preserved");
        check(!result.ToJsonString().Contains("SECRET_", StringComparison.Ordinal), "identifiers, paths, credentials and errors stripped");
        result["gpus"]!.AsArray().Clear();
        var cached = await reader.ReadAsync(CancellationToken.None);
        check(calls == 1 && cached["gpus"]!.AsArray().Count == 2, "cached samples cloned, not mutated by callers");
        var summary = LocalHardwareReader.Summarize(cached);
        summary["gpus"]!.AsArray().Clear();
        check(cached["gpus"]!.AsArray().Count == 2 && summary["os"] is null, "compact summary clones facts and omits redundant runtime");
        var malformed = reader.Normalize("""
            {"gpus":[{"model":"C:\\Users\\SECRET_USER\\gpu"},{"model":"Bearer SECRET_TOKEN"},
                      {"model":"Test GPU","dedicatedMemoryBytes":-2,"reportedAdapterRamBytes":4294967295}],
             "processors":[{"model":"Test CPU","physicalCores":"oops","logicalThreads":99999999}],"totalMemoryBytes":-1}
            """);
        check(malformed["gpus"]!.AsArray().Count == 1 && malformed["gpus"]![0]!["dedicatedMemoryBytes"] is null,
            "unsafe model strings and invalid capacities rejected; WMI uint32 not promoted to VRAM");
        check(malformed["cpu"]!["physicalCores"] is null && malformed["cpu"]!["logicalThreads"] is null
            && malformed["memory"]!["totalBytes"] is null, "invalid core/thread/RAM values become null");
        var complete = reader.Normalize("""
            {"gpus":[{"model":"Test GPU","dedicatedMemoryBytes":17179869184}],
             "processors":[{"model":"Test CPU","physicalCores":8,"logicalThreads":16}],"totalMemoryBytes":34359738368}
            """);
        check(complete["collectionStatus"]!.GetValue<string>() == "complete" && complete["warnings"]!.AsArray().Count == 0,
            "complete sample marked complete");
        foreach (string badJson in new[] { "not JSON", "[]", new string('x', 65537), "{\"gpus\":[5]}" })
        {
            var bad = await new LocalHardwareReader("test", "1", _ => Task.FromResult(badJson)).ReadAsync(CancellationToken.None);
            check(bad["collectionStatus"]!.GetValue<string>() == "unavailable" && bad["ok"]!.GetValue<bool>(),
                "malformed/oversized provider output degrades without escaping MCP");
        }
        var denied = await new LocalHardwareReader("test", "1", _ => throw new UnauthorizedAccessException("SECRET_USER SECRET_TOKEN"))
            .ReadAsync(CancellationToken.None);
        check(denied["collectionStatus"]!.GetValue<string>() == "unavailable" && !denied.ToJsonString().Contains("SECRET_", StringComparison.Ordinal),
            "permission failure does not leak exception text");
        var watch = Stopwatch.StartNew();
        var providerCancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stuck = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var timeoutReader = new LocalHardwareReader("test", "1", token =>
        {
            token.Register(() => providerCancelled.TrySetResult(true));
            return stuck.Task;
        }, TimeSpan.FromMilliseconds(60));
        var timeout = await timeoutReader.ReadAsync(CancellationToken.None);
        check(timeout["collectionStatus"]!.GetValue<string>() == "timeout" && watch.Elapsed < TimeSpan.FromSeconds(2),
            "non-cooperative provider bounded by timeout");
        check(await providerCancelled.Task.WaitAsync(TimeSpan.FromSeconds(1)), "timeout cancels underlying provider");
        CheckSchema(timeout, check);
        stuck.TrySetResult("{}");
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        var cancelledResult = await reader.ReadAsync(cancelled.Token);
        check(cancelledResult["collectionStatus"]!.GetValue<string>() == "cancelled", "cancelled caller receives safe fallback");
        var inFlight = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        int concurrentCalls = 0;
        var shared = new LocalHardwareReader("test", "1", _ => { concurrentCalls++; return inFlight.Task; });
        using var caller = new CancellationTokenSource();
        var first = shared.ReadAsync(caller.Token);
        var second = shared.ReadAsync(CancellationToken.None);
        caller.Cancel();
        check((await first)["collectionStatus"]!.GetValue<string>() == "cancelled", "in-flight caller cancellation stays local");
        inFlight.SetResult(fixture);
        check((await second)["gpus"]!.AsArray().Count == 2 && concurrentCalls == 1, "concurrent requests share one query, cancellation does not poison others");
        var definitions = McpToolDefinitions.BuildToolsArray();
        check(definitions.Count == 21 && McpToolDefinitions.IsKnownTool("get_local_hardware"), "definitions include the hardware tool among 21 local tools");
        var definition = definitions.OfType<JsonObject>().Single(t => t["name"]!.GetValue<string>() == "get_local_hardware");
        check(definition["inputSchema"]?["additionalProperties"]?.GetValue<bool>() == false,
            "hardware tool accepts no arbitrary provider queries");
        check(definition["annotations"]?["readOnlyHint"]?.GetValue<bool>() == true
            && definition["annotations"]?["destructiveHint"]?.GetValue<bool>() == false,
            "hardware tool explicitly advertises read-only non-destructive semantics");
    }
}
