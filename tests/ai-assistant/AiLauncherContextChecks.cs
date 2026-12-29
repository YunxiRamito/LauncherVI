using System.Text.Json.Nodes;
using LauncherVI.Ai;

internal static class AiLauncherContextChecks
{
    internal static async Task RunAsync(Action<bool, string> check)
    {
        await CheckTrimNoticeAsync(check);
        await CheckMemoryAsync(check);
        static JsonObject Effort(AiCustomProtocol protocol, string model, string? level)
        {
            var payload = new JsonObject();
            AiReasoningPolicy.ApplyCustom(payload, protocol, model, level);
            return payload;
        }
        check(Effort(AiCustomProtocol.OpenAi, "custom", null).Count == 0 &&
              Effort(AiCustomProtocol.Anthropic, "custom", "invalid").Count == 0 &&
              Effort(AiCustomProtocol.Gemini, "gemini-2.5-pro", "none").Count == 0,
            "Default and unsupported efforts never add provider parameters");
        check(AiReasoningPolicy.Choices(AiCustomProtocol.OpenAi, "gateway", ["low", "high", "bogus"]).SequenceEqual(["low", "high"]) &&
              AiReasoningPolicy.Choices(AiCustomProtocol.OpenAi, "gateway", []).Length == 0 &&
              AiReasoningPolicy.Choices(AiCustomProtocol.OpenAi, "gateway", null).Contains("medium"),
            "Only published known efforts are offered, while missing metadata keeps manual options");
        check(Effort(AiCustomProtocol.OpenAi, "custom", "xhigh")["reasoning_effort"]?.ToString() == "xhigh" &&
              Effort(AiCustomProtocol.OpenAi, "deepseek-v4", "none")["thinking"]?["type"]?.ToString() == "disabled" &&
              Effort(AiCustomProtocol.Anthropic, "claude", "high")["output_config"]?["effort"]?.ToString() == "high" &&
              Effort(AiCustomProtocol.Gemini, "gemini-2.5-flash", "low")["generationConfig"]?["thinkingConfig"]?["thinkingBudget"]?.GetValue<int>() == 1024 &&
              Effort(AiCustomProtocol.Gemini, "gemini-3-flash", "medium")["generationConfig"]?["thinkingConfig"]?["thinkingLevel"]?.ToString() == "MEDIUM",
            "Custom providers receive protocol-specific effort fields");
        static AiToolExecutionUpdate Catalog(string json) =>
            AiToolExecutionUpdate.Completed("list_repositories", "read", true, "ok", json);
        check(Catalog("""{"catalogStatus":"ready","catalogCount":11,"matchingBrandCount":9}""") is
              { Status: "ready", Count: 11, MatchingCount: 9 },
            "Catalog timeline exposes real totals and brand-filtered counts separately");
        check(Catalog("""{"catalogStatus":"offline","catalogCount":2,"matchingBrandCount":4}""").MatchingCount is null &&
              Catalog("""{"catalogStatus":"stale","catalogCount":"123","matchingBrandCount":-1}""") is
                  { Status: "stale", Count: null, MatchingCount: null } &&
              Catalog("""{"catalogStatus":{}}""").Status is null && Catalog("bad JSON").Status is null &&
              AiToolExecutionUpdate.Completed("check_updates", "c", true, "ok", """{"status":"partial"}""").Status == "partial",
            "Malformed or partial tool data never fabricates counts or aborts the timeline");
        var state = new AiLauncherContext("repository-picker", "zh-Hant", "main/repo", "v2.0", "other/repo",
            true, false, 11, ["download", "precompile", "private file path"]);
        var unsafeState = state with { Page = "private text", Locale = "private", SelectedRepo = "private filename",
            ViewingRepo = "other/repo\n", SelectedVersion = "private instruction" };
        check(!unsafeState.ToModelData().ToJsonString().Contains("private") &&
            unsafeState.ToModelData()["viewingRepo"] is null, "Local paths, job labels and invalid page values stay private");
        var longest = state with { SelectedVersion = new string('+', 64), ViewingRepo = new string('a', 60) + "/" + new string('b', 59),
            JobKinds = ["download", "launch", "update", "precompile", "build", "unknown"] };
        var definitions = new JsonArray(new JsonObject { ["name"] = "get_launcher_status" });
        AiLauncherContext.DescribeOfficialStatus(definitions, longest.ToModelData());
        check(definitions[0]!["description"]!.GetValue<string>().Length <= 512,
            "Official per-turn status stays inside the server description limit");

        var capabilityState = state.ToModelData();
        AiLauncherContext.AddCapabilityStatus(capabilityState, LauncherAiSettings.Defaults,
            AiLocalCapabilities.Current, "available", 3);
        var capabilities = capabilityState["capabilityStatus"]!.AsObject();
        check(capabilities["launcherTools"]?.GetValue<string>() == "enabled" &&
              capabilities["websiteMcp"]?.GetValue<string>() == "available" &&
              capabilities["websiteToolCount"]?.GetValue<int>() == 3 &&
              !capabilityState.ToJsonString().Contains("SkillsPath", StringComparison.Ordinal) &&
              !capabilityState.ToJsonString().Contains("\\", StringComparison.Ordinal),
            "Capability status exposes bounded enums and counts without paths");
        var disabled = new JsonObject();
        var disabledSettings = LauncherAiSettings.Defaults with
        {
            AllowLauncherTools = false,
            AllowWebsiteMcp = false
        };
        AiLauncherContext.AddCapabilityStatus(disabled, disabledSettings,
            AiLocalCapabilities.Current, "disabled", 0, "disabled");
        check(disabled["capabilityStatus"]?["launcherTools"]?.GetValue<string>() == "disabled" &&
              disabled["capabilityStatus"]?["fileAccess"]?.GetValue<string>() == "disabled" &&
              disabled["capabilityStatus"]?["websiteMcpReason"]?.GetValue<string>() == "disabled",
            "Disabled tools are distinguishable from an unavailable or empty service");

        try
        {
            foreach (var mode in new[] { AiServiceMode.Official, AiServiceMode.Custom })
            {
                int captures = 0;
                bool accept = true;
                var settings = LauncherAiSettings.Defaults with { Mode = mode, AllowWebsiteMcp = false };
                var chat = new AiChatOrchestrator
                {
                    CaptureLauncherContext = () => ++captures == 1 ? state : state with { Page = "home", ViewingRepo = null },
                    LocalProtocolDispatch = _ => accept
                };
                var prompts = new List<string>();
                AiProtocolClient.StreamHandler = (history, tools, send, _) =>
                {
                    string prompt = mode == AiServiceMode.Official
                        ? tools?.Select(t => t!["function"]!).First(f => f["name"]!.GetValue<string>() == "get_launcher_status")
                            ["description"]!.GetValue<string>() ?? ""
                        : AiProtocolClient.SentPrompt!;
                    prompts.Add(prompt);
                    if (tools is not null && history.Last().Role == "user")
                        send(new AiStreamEvent(AiStreamEventKind.ToolCalls) { ToolCalls =
                        [
                            new("p", "open_launcher_page", """{"page":"repository-picker"}"""),
                            new("d", "download_repository", """{"repoId":"other/repo"}"""),
                            new("r", "delete_repository", """{"repoId":"other/repo"}""")
                        ] });
                    else send(new AiStreamEvent(AiStreamEventKind.Delta, DeltaText: "OK"));
                    return Task.CompletedTask;
                };
                await chat.SendUserMessageAsync("recommend", settings, new(), CancellationToken.None, reasoningEffort: "high");
                check(AiProtocolClient.SentEffort == (mode == AiServiceMode.Official ? "low" : "high"),
                    $"{mode} applies the correct effort throughout tool continuation");
                check(captures == 1 && prompts.Count == 2 && prompts.Distinct().Count() == 1 &&
                    new[] { "repository-picker", "other/repo", "v2.0", "precompile", "list_repositories", "includePerformance=true" }
                        .All(prompts[0].Contains) && !prompts[0].Contains("private"),
                    $"{mode} uses one bounded UI snapshot across tool continuations and guides recommendations");
                if (mode == AiServiceMode.Official)
                {
                    check(AiProtocolClient.SentContext?["locale"]?.GetValue<string>() == "zh-Hant" &&
                        AiProtocolClient.SentContext?["activeRepo"]?.GetValue<string>() == "main/repo",
                        "Official context uses server-recognized locale and activeRepo fields");
                    check(AiProtocolClient.SentContext?["jingjingVersion"]?.GetValue<int>() == 2 &&
                        AiProtocolClient.SentContext?["launcherActions"]?.GetValue<string>() == "v2",
                        "Official requests report assistant generation separately from action protocol");
                }
                var results = chat.History.Where(m => m.Role == "tool").Select(m => JsonNode.Parse(m.Content)!).ToArray();
                check(results.Select(r => r["status"]?.GetValue<string>()).SequenceEqual(
                          new[] { "page_requested", "download_requested", "awaiting_user_confirmation" }) &&
                      results.All(r => r["uiVerified"]?.GetValue<bool>() == false) && results[1]["installationVerified"]?.GetValue<bool>() == false,
                    $"{mode} reports queued UI requests separately from verified outcomes");
                accept = false;
                await chat.SendUserMessageAsync("next", settings, new(), CancellationToken.None);
                check(AiProtocolClient.SentEffort == (mode == AiServiceMode.Official ? "low" : null),
                    $"{mode} uses the correct default without carrying over the last turn");
                check(captures == 2 && prompts.Last().Contains("home") && !prompts.Last().Contains("other/repo") &&
                    chat.History.Where(m => m.Role == "tool").TakeLast(3).All(m => m.ToolFailed),
                    $"{mode} refreshes state next turn and reports rejected UI dispatch");
                await chat.SendUserMessageAsync("private", settings with { AllowLauncherTools = false }, new(), CancellationToken.None);
                check(captures == 2 && !prompts.Last().Contains("main/repo") &&
                    (mode != AiServiceMode.Official || AiProtocolClient.SentContext?["activeRepo"] is null) &&
                    chat.History.All(m => !m.Content.Contains("activeJobCount")),
                    $"{mode} skips local snapshots with launcher tools off and never stores them as messages");
            }
            var malformed = new AiChatOrchestrator
            {
                LocalProtocolDispatch = _ => throw new Exception("Malformed action reached UI dispatch")
            };
            AiProtocolClient.StreamHandler = (history, _, send, _) =>
            {
                if (history.Last().Role == "user")
                    send(new AiStreamEvent(AiStreamEventKind.ToolCalls) { ToolCalls =
                    [
                        new("p", "open_launcher_page", """{"page":{}}"""),
                        new("v", "download_repository", """{"repoId":"other/repo","version":["bad"]}"""),
                        new("s", "download_repository", """{"repoId":"other/repo","source":"untrusted"}"""),
                        new("r", "delete_repository", """{"repoId":42}""")
                    ] });
                else send(new AiStreamEvent(AiStreamEventKind.Delta, DeltaText: "OK"));
                return Task.CompletedTask;
            };
            await malformed.SendUserMessageAsync("malformed", LauncherAiSettings.Defaults, new(), CancellationToken.None);
            check(malformed.History.Count(m => m.Role == "tool" && m.ToolFailed) == 4,
                "Malformed GUI tool values fail before dispatch without aborting the conversation");
        }
        finally { AiProtocolClient.StreamHandler = null; }
    }

    private static async Task CheckMemoryAsync(Action<bool, string> check)
    {
        const string earlier = "我喜欢先看结论";
        const string current = "我偏好稳定帧率";
        AiMemoryEntry[] entries = [new(Guid.NewGuid(), null, earlier, DateTimeOffset.UtcNow)];
        try
        {
            foreach (var mode in new[] { AiServiceMode.Official, AiServiceMode.Custom })
            {
                var settings = LauncherAiSettings.Defaults with { Mode = mode, AllowLauncherTools = true, AllowWebsiteMcp = false };
                var memory = new AiTurnMemory(entries);
                var chat = new AiChatOrchestrator();
                int requests = 0;
                AiProtocolClient.StreamHandler = (history, tools, send, _) =>
                {
                    requests++;
                    var prompt = history.Last(m => m.Role == "user").Content;
                    check(prompt.StartsWith(current) && prompt.Split(earlier).Length == 2 &&
                        tools?.ToJsonString().Contains(AiTurnMemory.Tool) == true && !tools.ToJsonString().Contains(earlier),
                        $"{mode} sends preferences once as optional user context, including on continuation");
                    if (requests == 1)
                        send(new(AiStreamEventKind.ToolCalls, ToolCalls: [
                            new("a", AiTurnMemory.Tool, """{"text":"我喜欢先看结论"}"""),
                            new("b", AiTurnMemory.Tool, """{"text":"我偏好稳定帧率"}"""),
                            new("c", AiTurnMemory.Tool, """{"text":"我偏好稳定帧率"}""")]));
                    else send(new(AiStreamEventKind.Delta, DeltaText: "OK"));
                    return Task.CompletedTask;
                };
                await chat.SendUserMessageAsync(current, settings, new() { Memory = memory }, default);
                check(requests == 2 && memory.Candidate == current && chat.History.First().Content == current &&
                    chat.History.Where(m => m.Role == "tool").Select(m => m.ToolFailed).SequenceEqual([true, false, true]),
                    $"{mode} accepts only one original preference and keeps recall out of history");
                memory.Discard();
                check(memory.Candidate is null && !memory.Propose(new() { Content = current }, new() { ["text"] = current }, ""),
                    $"{mode} rejected turns cannot re-propose a memory");

                foreach (bool off in new[] { true, false })
                {
                    var isolated = new AiChatOrchestrator();
                    var prefs = off ? null : new AiTurnMemory(entries);
                    AiProtocolClient.StreamHandler = (history, tools, send, _) =>
                    {
                        check(tools?.ToJsonString().Contains(AiTurnMemory.Tool) != true &&
                              history.First().Content.Contains(earlier) == !off,
                            $"{mode} respects independent memory and launcher tool switches");
                        if (history.Last().Role == "user")
                            send(new(AiStreamEventKind.ToolCalls, ToolCalls: [new("f", AiTurnMemory.Tool, """{"text":"我偏好稳定帧率"}""")]));
                        else send(new(AiStreamEventKind.Delta, DeltaText: "OK"));
                        return Task.CompletedTask;
                    };
                    await isolated.SendUserMessageAsync(current, settings with { AllowLauncherTools = off }, new() { Memory = prefs }, default);
                    check(isolated.History.Single(m => m.Role == "tool").ToolFailed && prefs?.Candidate is null,
                        $"{mode} refuses unadvertised memory writes");
                }
            }
        }
        finally { AiProtocolClient.StreamHandler = null; }
    }

    private static async Task CheckTrimNoticeAsync(Action<bool, string> check)
    {
        int notices = 0;
        var callbacks = new AiTurnCallbacks { OnContextTrimmed = () => notices++ };
        var chat = new AiChatOrchestrator();
        var settings = LauncherAiSettings.Defaults with { Mode = AiServiceMode.Custom };
        await chat.SendUserMessageCoreAsync("short", settings, callbacks, (_, _, emit, _) =>
        {
            emit(new(AiStreamEventKind.Delta, DeltaText: "OK"));
            return Task.CompletedTask;
        }, null, default);
        check(notices == 0, "Short turns emit no history-trimming notice");
        chat.RestoreHistory(Enumerable.Range(0, AiConversationLimits.MaxTurns)
            .Select(i => new AiChatMessage { Role = "user", Content = i + new string('a', 7000) }).ToArray());
        var before = chat.History.ToArray();
        try
        {
            await chat.SendUserMessageCoreAsync("rejected", settings, callbacks, (_, _, _, _) =>
                throw new AiApiException(413, "response_too_large", "rejected"), null, default);
        }
        catch (AiApiException e) when (e.ErrorCode == "response_too_large") { }
        check(notices == 0 && chat.History.SequenceEqual(before), "History rollback never announces discarded turns");
        await chat.SendUserMessageCoreAsync("next", settings, callbacks, (history, _, emit, _) =>
        {
            if (history.Last().Role == "user")
                emit(new(AiStreamEventKind.ToolCalls, ToolCalls: [new("t1", "read", "{}"), new("t2", "read", "{}")]));
            else emit(new(AiStreamEventKind.Delta, DeltaText: "OK"));
            return Task.CompletedTask;
        }, (_, _, _) => Task.FromResult((true, new string('x', 32000), "ok")), default);
        check(notices == 1 && chat.History.Count(m => m.Role == "user") < AiConversationLimits.MaxTurns,
            "Repeated real evictions within a multi-tool turn produce one trimming notice");
    }
}
