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
        string[] keys = ["ok", "collectionStatus", "sampledAtUtc", "cacheMaxAgeSeconds", "gpus", "cpu", "memory", "os", "runtime", "warnings",
            "primaryGpu", "primaryGpuDedicatedGib", "primaryGpuReason", "partialReasons"];
        if (hardware.ContainsKey("livePerformance")) keys = [.. keys, "livePerformance"];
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
        const string missingGpu = """{"gpus":[{"model":"Microsoft Basic Render Driver"},{"model":"Virtual GPU"},{"model":"NVIDIA Remote Adapter"},{"model":"RDP Mirror Driver"}]}""";
        const string pci = @"PCI\VEN_10DE&DEV_1234&SUBSYS_SECRET_ID";
        int fallbackCalls = 0;
        var desktop = new LocalHardwareReader("test", "1", _ => Task.FromResult(missingGpu), displayFallback: () =>
        {
            fallbackCalls++;
            return [new("NVIDIA GeForce RTX 4060", pci, 1), new("NVIDIA GeForce RTX 4060", pci, 1),
                new("NVIDIA Virtual Machine", pci, 1), new("NVIDIA Other", pci, 9), new("NVIDIA Other", pci, 0x04000001),
                new("NVIDIA Disabled", pci, 0), new("Intel GPU", pci, 1), new("NVIDIA Unknown", @"ROOT\DISPLAY", 1)];
        });
        var desktopSample = await desktop.ReadAsync(default);
        await desktop.ReadAsync(default);
        check(fallbackCalls == 1 && desktopSample["primaryGpu"]?["model"]?.ToString() == "NVIDIA GeForce RTX 4060" &&
            desktopSample["primaryGpuDedicatedGib"] is null && !desktopSample.ToJsonString().Contains("SECRET_ID") &&
            desktopSample["collectionStatus"]?.ToString() == "partial", "Single PCI desktop model is cached without identifiers, VRAM or game-GPU claims");
        var noGpu = new LocalHardwareReader("test", "1", _ => Task.FromResult(missingGpu),
            displayFallback: () => [new("NVIDIA RTX 4060", pci, 1), new("AMD Radeon RX 7900 XT", @"PCI\VEN_1002&DEV_1111", 1)]);
        check((await noGpu.ReadAsync(default))["primaryGpu"] is null &&
            reader.Normalize("""{"gpus":[{"model":"GeForce RTX 4060","pciDisplay":false}]}""")["primaryGpu"] is null,
            "Ambiguous fallback models and non-PCI software devices cannot become the primary adapter");
        var deniedFallback = new LocalHardwareReader("test", "1", _ => Task.FromResult(missingGpu),
            displayFallback: () => throw new UnauthorizedAccessException("SECRET_ERR"));
        var safeSample = await deniedFallback.ReadAsync(default);
        check(safeSample["primaryGpuReason"]?.ToString() == "no_physical_adapter" &&
            !safeSample.ToJsonString().Contains("SECRET_ERR"), "Display API refusal preserves the sanitized original reason");
        var preferred = new LocalHardwareReader("test", "1", _ => Task.FromResult(fixture),
            displayFallback: () => { fallbackCalls++; return []; });
        await preferred.ReadAsync(default);
        check(fallbackCalls == 1, "Working CIM samples never trigger another hardware source");
        var summary = LocalHardwareReader.Summarize(cached);
        summary["gpus"]!.AsArray().Clear();
        check(cached["gpus"]!.AsArray().Count == 2 && summary["os"] is null, "compact summary clones facts and omits redundant runtime");
        var hybrid = reader.Normalize("""
            {"gpus":[{"model":"Intel(R) UHD Graphics","reportedAdapterRamBytes":4294967295},
                     {"model":"NVIDIA GeForce RTX 3070 Laptop GPU","dedicatedMemoryBytes":8589934592},
                     {"model":"Virtual GPU","dedicatedMemoryBytes":17179869184}]}
            """);
        check(hybrid["primaryGpu"]?["dedicatedMemoryGiB"]?.GetValue<double>() == 8 &&
              hybrid["primaryGpuDedicatedGib"]?.GetValue<double>() == 8 &&
              hybrid["gpus"]?[0]?["dedicatedMemoryGiB"] is null && !hybrid.ToJsonString().Contains("4294967295") &&
              hybrid["partialReasons"]!.AsArray().Count > 0, "Prefer discrete GPU, discard unreliable WMI RAM and explain partial data");
        var load = McpMachineLoad.Describe(new LauncherVI.SystemLoad(30, -1, 60));
        check(load["cpuPercent"]?.GetValue<double>() == 30 && load["gpuPercent"] is null && load["gameFps"] is null &&
              load["gameFpsReason"] is not null, "System counters never imply measured game FPS");
        string cache = Path.Combine(Path.GetTempPath(), $"scout-{Guid.NewGuid():N}.json");
        try
        {
            var missing = McpStarScoutSamples.Read(cache, hybrid, new());
            check(missing.ForRepo("x")["reason"]?.GetValue<string>() == "offline_no_cache", "Offline cache has an explicit reason");
            await File.WriteAllTextAsync(cache, """
                {"repos":[
                  {"repo":"port","topGpus":[{"gpu":"RTX 3070","fpsSamples":500,"avgFps":60},
                      {"gpu":"RTX3070 Mobile","fpsSamples":7,"avgFps":27.5,"low1Fps":19,"fpsRange":[24,32]}]},
                  {"repo":"incomplete","topGpus":[{"gpu":"RTX3070 Mobile","fpsSamples":4,"avgFps":21}]},
                  {"repo":"other","topGpus":[{"gpu":"RTX 3070 Ti Laptop","fpsSamples":42,"avgFps":31}]},
                  {"repo":"tiny","topGpus":[{"gpu":"RTX 3070 Laptop","fpsSamples":1,"avgFps":18}]},
                  {"repo":"zero","topGpus":[{"gpu":"RTX 3070 Laptop","fpsSamples":0}]}
                ]}
                """);
            var stats = McpStarScoutSamples.Read(cache, hybrid, new());
            check(stats.ForRepo("PORT")["matchedGpuKey"]?.GetValue<string>() == "RTX3070 Mobile" &&
                  stats.ForRepo("PORT")["avgFps"]?.GetValue<double>() == 27.5 &&
                  stats.ForRepo("other")["reason"]?.GetValue<string>() == "gpu_not_in_sample",
                  "Normalized mobile GPU matches without conflating desktop or Ti data");
            var statsRow = stats.ForRepo("port");
            check(statsRow["medianFps"]!.GetValue<double>() == 27.5 && statsRow["low1Fps"]!.GetValue<double>() == 19 &&
                  statsRow["fpsRange"]![1]!.GetValue<double>() == 32 && statsRow["rangeType"]!.GetValue<string>() == "p25_p75",
                  "Cached median, 1% low and quartile interval are preserved");
            var absent = stats.ForRepo("incomplete");
            check(absent["low1Fps"] is null && absent["fpsRange"] is null && absent["missingMetricsReason"] is not null,
                  "No fabricated quartiles or 1% low when the source only reports the median");
            check(stats.ForRepo("tiny")["reason"]?.GetValue<string>() == "insufficient_samples" &&
                  stats.ForRepo("tiny")["avgFps"] is null && stats.ForRepo("zero")["reason"]?.GetValue<string>() == "no_fps_samples",
                  "Zero and insufficient samples are distinguished without guessing FPS");
            var context = new JsonObject { ["catalogStatus"] = "ready" };
            var fresh = McpStarScoutSamples.Read(cache, hybrid, context);
            JsonObject Row(string name, string sample, bool compatible = true)
            {
                var observation = fresh.ForRepo(sample);
                if (compatible) observation["compatibleVersion"] = "v2";
                return new() { ["repoId"] = name, ["downloadable"] = true, ["performance"] = observation };
            }
            var rows = new JsonArray(Row("a", "port"), Row("b", "incomplete"), Row("c", "port", false),
                Row("d", "tiny"), Row("e", "other"));
            JsonObject Compare(string locale = "en") => McpStarScoutSamples.Compare(context, rows, locale);
            var ranking = Compare();
            check(ranking["listed"]!.GetValue<int>() == 5 && ranking["compatible"]!.GetValue<int>() == 4 &&
                ranking["withSamples"]!.GetValue<int>() == 2 && ranking["preferredRepo"] == null &&
                ranking["reason"]!.GetValue<string>() == "missing_quartiles", "coverage excludes incompatible, sparse and different GPUs");
            rows[1]!["performance"]!["fpsRange"] = new JsonArray(18d, 25d);
            check(Compare()["reason"]!.GetValue<string>() == "overlapping_quartiles", "overlapping observations lack a clear winner");
            rows[1]!["performance"]!["fpsRange"] = new JsonArray(18d, 23d);
            check(Compare()["reason"]!.GetValue<string>() == "limited_samples", "small groups cannot decide the preferred port");
            rows[0]!["performance"]!["fpsSamples"] = 14;
            rows[1]!["performance"]!["fpsSamples"] = 17;
            check(Compare()["preferredRepo"]?.GetValue<string>() == "a" && Compare()["confidence"]?.GetValue<string>() == "moderate",
                "adequate same-GPU evidence and separated ranges can suggest one compatible candidate");
            check(new[] { "zh-CN", "zh-TW", "en", "ja" }.Select(l => Compare(l)["guidance"]!.GetValue<string>()).Distinct().Count() == 4,
                "comparison guidance in all four languages");
            context["catalogTruncated"] = true;
            check(Compare()["preferredRepo"] == null && Compare()["candidatesByMedian"] == null, "partial catalog cannot rank");
            context["catalogTruncated"] = false;
            context["catalogStatus"] = "offline";
            check(Compare()["reason"]!.GetValue<string>() == "catalog_unverified", "offline catalog cannot recommend downloads");
            context["catalogStatus"] = "ready";
            File.SetLastWriteTimeUtc(cache, DateTime.UtcNow.AddDays(-2));
            _ = McpStarScoutSamples.Read(cache, hybrid, context);
            check(Compare()["reason"]!.GetValue<string>() == "stale_cache" && Compare()["preferredRepo"] == null,
                "stale observations are historical only");
        }
        finally { File.Delete(cache); }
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
        check(definitions.Count == 26 && McpToolDefinitions.IsKnownTool("get_local_hardware") &&
            McpToolDefinitions.IsKnownTool("get_game_run_diagnostics") &&
            McpToolDefinitions.IsKnownTool("inspect_workshop_installation"), "definitions include hardware, game-run, and Workshop diagnostics among 26 local tools");
        var definition = definitions.OfType<JsonObject>().Single(t => t["name"]!.GetValue<string>() == "get_local_hardware");
        check(definition["inputSchema"]?["additionalProperties"]?.GetValue<bool>() == false,
            "hardware tool accepts no arbitrary provider queries");
        check(definition["annotations"]?["readOnlyHint"]?.GetValue<bool>() == true
            && definition["annotations"]?["destructiveHint"]?.GetValue<bool>() == false,
            "hardware tool explicitly advertises read-only non-destructive semantics");
    }
}
