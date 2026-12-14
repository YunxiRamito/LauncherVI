using LauncherVI.Ai;

internal static class AiReasoningCapabilitiesChecks
{
    internal static async Task RunAsync(Action<bool, string> check)
    {
        const string fixture = """
            {"data":[
                {"id":"z","reasoning_effort":{"enum":["high","LOW","low","future"],"default":"high"}},
                {"id":"a","supported_reasoning_levels":[{"effort":"medium"},{"effort":"max","supported":false}],"default_reasoning_level":"max"},
                {"id":"a"},{"id":"plain","supported_parameters":["reasoning"]},
                {"id":"off","capabilities":{"reasoning":{"supported":false}}},
                {"id":"auto","default_parameters":{"reasoning_effort":"minimal"}},
                {"id":"unknown","supported_reasoning_efforts":[null,true,{},"unsafe"]},
                {"id":"nested","capabilities":{"effort":{"supported":true,"low":{"supported":true},"medium":{"supported":false},"max":{"supported":true}}}}
            ]}
            """;
        int calls = 0;
        string body = fixture;
        var client = new AiModelCatalogClient((_, _, _) => { calls++; return Task.FromResult(body); });
        var settings = LauncherAiSettings.Defaults with
        {
            Mode = AiServiceMode.Custom, CustomBaseUrl = "https://provider.invalid", CustomModel = "z"
        };
        Task<AiReasoningCapabilities> Lookup(string model) =>
            client.FetchReasoningCapabilitiesAsync(settings with { CustomModel = model }, default);

        await client.FetchReasoningCapabilitiesAsync(LauncherAiSettings.Defaults, default);
        await Lookup(" ");
        check(calls == 0, "Official mode and empty model never contact a custom site");
        var names = await client.FetchModelsAsync(settings, "", default);
        check(names.SequenceEqual(["a", "auto", "nested", "off", "plain", "unknown", "z"]), "Model list still deduplicates and sorts");
        var result = await Lookup("z");
        check(result.HasMetadata && result.Levels.SequenceEqual(["low", "high"]) && result.DefaultLevel == "high",
            "Only known levels and a valid advertised default are exposed");
        result = await Lookup("a");
        check(result.Levels.SequenceEqual(["medium"]) && result.DefaultLevel == null, "Disabled levels and invalid defaults are ignored");
        check((await Lookup("nested")).Levels.SequenceEqual(["low", "max"]), "Per-effort capability flags are honored");
        check(await Lookup("off") is { HasMetadata: true, Levels.Count: 0 }, "Explicit negative capability disables the picker");
        check(await Lookup("auto") is { HasMetadata: false, DefaultLevel: "minimal" }, "A default alone keeps manual levels available");
        check(!(await Lookup("plain")).HasMetadata && !(await Lookup("unknown")).HasMetadata && !(await Lookup("Z")).HasMetadata,
            "Absent, malformed and nonmatching model metadata preserve manual selection");
        check(calls == 1, "Switching models uses the existing settings refresh");

        body = """{"data":[{"id":"z","reasoning_efforts":["medium"]}]}""";
        await client.FetchModelsAsync(settings, "fixture-only", default);
        await Lookup("z");
        check(calls == 3, "Explicit refresh bypasses cache and different credentials cannot reuse it");
        settings = settings with { CustomBaseUrl = "https://second.invalid" };
        await Lookup("z");
        check(calls == 4, "Each endpoint has an independent catalog");
        settings = settings with { CustomProtocol = AiCustomProtocol.Gemini };
        body = """{"models":[{"name":"models/z","supportedThinkingLevels":["LOW","HIGH"],"defaultThinkingLevel":"LOW"}]}""";
        result = await Lookup("models/z");
        check(calls == 5 && result.DefaultLevel == "low" && result.Levels.SequenceEqual(["low", "high"]),
            "Protocol change reloads and recognizes Gemini model names");
        check((await client.FetchModelsAsync(settings, "", default)).SequenceEqual(["z"]), "Gemini list strips models prefix");

        foreach (var error in new Exception[] { new HttpRequestException(), new TaskCanceledException() })
        {
            var unavailable = new AiModelCatalogClient((_, _, _) => Task.FromException<string>(error));
            check(!(await unavailable.FetchReasoningCapabilitiesAsync(settings, default)).HasMetadata,
                $"Optional discovery tolerates {error.GetType().Name}");
        }
        using var cts = new CancellationTokenSource();
        var cancelled = new AiModelCatalogClient((_, _, ct) =>
        {
            check(ct == cts.Token, "User cancellation reaches the original transport");
            cts.Cancel();
            return Task.FromResult(fixture);
        });
        try
        {
            await cancelled.FetchReasoningCapabilitiesAsync(settings, cts.Token);
            check(false, "Cancelled catalog request must not return stale metadata");
        }
        catch (OperationCanceledException) { check(true, "Cancellation wins over a late response"); }

        int order = 0;
        var slow = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var race = new AiModelCatalogClient((_, _, _) => ++order == 1 ? slow.Task : Task.FromResult(fixture));
        var first = race.FetchModelsAsync(settings, "", default);
        await race.FetchModelsAsync(settings, "", default);
        slow.SetResult("""{"data":[{"id":"z","reasoning_efforts":["minimal"]}]}""");
        await first;
        check((await race.FetchReasoningCapabilitiesAsync(settings, default)).DefaultLevel == "high" && order == 2,
            "Late catalog responses cannot overwrite the last refresh");
    }
}
