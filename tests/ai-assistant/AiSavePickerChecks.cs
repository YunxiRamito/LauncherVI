using System.Text.Json.Nodes;
using LauncherVI.Ai;
using LauncherVI.Mcp;

internal static class AiSavePickerChecks
{
    internal static async Task RunAsync(Action<bool, string> check)
    {
        const string scan = "scan_saves_directory", import = "import_saves_from_directory";
        static JsonObject? Tool(JsonArray? list) => list?.OfType<JsonObject>().FirstOrDefault(t => (string?)t["name"] == scan);
        var tools = McpToolDefinitions.BuildToolsArray();
        AiSavePicker.Advertise(tools);
        var router = new AiToolRouting(tools, 40, "修改画质设置", []);
        check(Tool(router.Definitions()) is null && router.TryExpand(new() { ["name"] = scan }) &&
            Tool(router.Definitions())?["inputSchema"]?["required"] is null &&
            Tool(router.Definitions())?["description"]?.ToString().Contains("Omit path") == true,
            "On-demand save scan exposes a native picker");
        check(Tool(McpToolDefinitions.BuildToolsArray())?["inputSchema"]?["required"]?[0]?.ToString() == "path",
            "External MCP continues requiring explicit paths");

        foreach (string action in new[] { "cancelled", "unsafe_directory", "picked", "specified" })
        {
            int picks = 0, scans = 0, calls = 0;
            var chat = new AiChatOrchestrator
            {
                PickSaveFolder = _ =>
                {
                    picks++;
                    return Task.FromResult<string?>(action == "cancelled" ? null : @"G:\synthetic\nested");
                }
            };
            bool denied = action is "cancelled" or "unsafe_directory";
            try
            {
                McpToolExecutor.ScanSaveTest = args =>
                {
                    scans++;
                    check((string?)args["path"] == (action == "specified" ? @"G:\explicit" : @"G:\synthetic\nested"),
                        "Only a user-selected or explicit path reaches the scanner");
                    return action == "unsafe_directory"
                        ? new(new() { ["ok"] = false, ["error"] = "unsafe_directory" }, true)
                        : new(JsonNode.Parse("""{"ok":true,"roots":[{"root":"G:\\synthetic","slots":[{"id":"slot"}]}]}""")!.AsObject());
                };
                AiProtocolClient.StreamHandler = (_, available, emit, _) =>
                {
                    if (calls++ == 0)
                    {
                        var schema = available?.Select(t => t?["function"]).SingleOrDefault(t => t?["name"]?.ToString() == scan)?["parameters"];
                        check(schema?["properties"]?["path"] is not null && schema["required"] is null,
                            "In-app save scan allows omission in read and write modes");
                        List<AiToolCall> requests = [new("one", scan, action == "specified" ? """{"path":"G:\\explicit"}""" : "{}")];
                        if (denied)
                        {
                            requests.Add(new("two", scan, """{"path":"G:\\other"}"""));
                            requests.Add(new("three", import, """{"sourceRoot":"G:\\other","slotIds":["slot"]}"""));
                            requests.Add(new("four", "update_settings", """{"directories":{"savesDir":"G:\\other"}}"""));
                        }
                        emit(new(AiStreamEventKind.ToolCalls, ToolCalls: requests));
                    }
                    else emit(new(AiStreamEventKind.Delta, DeltaText: "Done"));
                    return Task.CompletedTask;
                };
                var settings = LauncherAiSettings.Defaults with
                {
                    AllowWebsiteMcp = false,
                    FileAccessMode = action == "picked" ? McpFileAccessMode.ReadOnly : McpFileAccessMode.Ask
                };
                await chat.SendUserMessageAsync("帮我扫描存档", settings, new(), default);
                var results = chat.History.Where(m => m.Role == "tool").ToArray();
                check(picks == (action == "specified" ? 0 : 1) && scans == (action == "cancelled" ? 0 : 1),
                    "No repeated native picker after " + action);
                check(denied
                    ? results.Length == 4 && results.Skip(1).All(r => r.Content.Contains("save_access_stopped"))
                    : results.Length == 1 && JsonNode.Parse(results[0].Content)?["roots"]?[0]?["root"]?.ToString() is { } root &&
                        root.StartsWith("save-ref-") && !results[0].Content.Contains("synthetic"),
                    "All in-app scans conceal local results, denied scans stop save writes: " + action);
            }
            finally
            {
                McpToolExecutor.ScanSaveTest = null;
                AiProtocolClient.StreamHandler = null;
            }
        }

        await AiSavePrivacyChecks.RunAsync(check);
        VerifyPreviewLifetime(check);
        await VerifyLocalReferenceAsync(check);
    }

    private sealed class PreviewClock : TimeProvider
    {
        internal DateTimeOffset Now = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static void VerifyPreviewLifetime(Action<bool, string> check)
    {
        var clock = new PreviewClock();
        var previews = new AiImportPreviews(clock);
        const string id = "SARC0001~abc1234567890123";
        var roots = new JsonArray();
        foreach (var folder in new[] { @"G:\private-player\one", @"G:\private-player\two" })
            roots.Add(new JsonObject { ["root"] = folder, ["slots"] = new JsonArray(
                new JsonObject { ["id"] = id, ["slotNumber"] = (int?)1, ["title"] = "untrusted" }) });
        var payload = new JsonObject { ["roots"] = roots };
        check(previews.Saves.ProtectRoots(payload), "Two valid local save roots can be referenced");
        previews.RememberSaves(payload);
        string reference = roots[1]!["root"]!.ToString();
        var request = new JsonObject { ["sourceRoot"] = reference };
        check(reference != roots[0]!["root"]!.ToString() && previews.Saves.TryResolveImport(request, out var local) &&
            local["sourceRoot"]!.ToString() == @"G:\private-player\two" && request["sourceRoot"]!.ToString() == reference,
            "Only the selected second source is resolved, without changing the provider's arguments");
        var tools = McpToolDefinitions.BuildToolsArray();
        AiManagedAction.AdvertiseLocalMods(tools);
        var scanId = Guid.NewGuid().ToString("N");
        previews.RememberMods(new JsonObject { ["scanId"] = scanId, ["items"] = new JsonArray(
            new JsonObject { ["itemId"] = "m1", ["status"] = "ready", ["name"] = "untrusted" }) }.ToJsonString());
        string Definitions(string question)
        {
            var defs = new AiToolRouting(tools, 40, question, [], previews).Definitions();
            previews.Describe(defs);
            return defs!.ToJsonString();
        }
        check(!Definitions("迁移").Contains(reference), "Do not duplicate fresh scan results in the same turn");
        previews.BeginTurn();
        foreach (var choice in new[] { "选第一个", "選第一個", "the first one", "一つ目",
                     "全选", "全選", "import all", "全部インポート",
                     "选第一个吧", "第二个", "選第 ３ 個", "选第 3 个", "the second one", "2つ目" })
        {
            var defs = Definitions(choice);
            check(defs.Contains(reference) && defs.Contains(scanId) && defs.Contains(id) &&
                !defs.Contains("private-player") && !defs.Contains("untrusted"), "Short selection sees IDs only: " + choice);
        }
        foreach (var choice in new[] { "m2", "导入 m2", "只导入 m2、m3", "只匯入 M2、M3", "import only m2 and m3", "m2、m3だけインポート" })
        {
            var defs = Definitions(choice);
            check(defs.Contains(scanId) && !defs.Contains(reference) &&
                previews.SelectionTools(choice).SequenceEqual(new[] { "import_local_mods" }),
                "Explicit Mod IDs only activate the Mod import tool: " + choice);
        }
        foreach (var text in new[] { "2", "第三十三个", "第33个", "第二个？", "the second one?", "不要选第二个", "m2 是什么", "m2.exe", "2つ目は何？" })
            check(!previews.SelectionTools(text).Any(), "Other intents omit preview routing: " + text);
        check(!new AiImportPreviews(clock).SelectionTools("第二个").Any() &&
            !new AiImportPreviews(clock).SelectionTools("m2").Any(), "Selections require a pending preview");
        string replacementId = Guid.NewGuid().ToString("N");
        previews.RememberMods(new JsonObject { ["scanId"] = replacementId, ["items"] = new JsonArray(
            new JsonObject { ["itemId"] = "m2", ["status"] = "ready" }) }.ToJsonString());
        check(!Definitions("m2").Contains(scanId) && !Definitions("m2").Contains(replacementId),
            "A new scan does not attach old or duplicate current IDs");
        previews.BeginTurn();
        check(Definitions("m2").Contains(replacementId) && !Definitions("m2").Contains(scanId),
            "The next turn only sees the replacement scan");
        check(!Definitions("查看画质设置").Contains(reference), "Unrelated questions omit import options");
        clock.Now = clock.Now.AddMinutes(10);
        check(!Definitions("迁移").Contains(reference) && !Definitions("迁移").Contains(replacementId) &&
            !previews.SelectionTools("第二个").Any() && !previews.SelectionTools("m2").Any() &&
            !previews.Saves.TryResolveImport(request, out _), "Expired local references are unusable, including mid-turn");
        previews.BeginTurn();
        check(!previews.SelectionTools("选第一个").Any(), "Expired selections do not activate import routing");

        var turn = new AiTurnProgress();
        turn.ObserveResult("import_saves_from_directory", new(), false, """{"error":"confirmation_required"}""");
        check(turn.Blocked("scan_saves_directory", new()) is not null &&
            turn.Blocked("import_saves_from_directory", new()) is not null &&
            turn.Blocked("update_settings", new() { ["directories"] = new JsonObject { ["savesDir"] = "guess" } }) is not null,
            "Declining import prevents a second save picker and alternative directory changes in that turn");
    }

    private static async Task VerifyLocalReferenceAsync(Action<bool, string> check)
    {
        const string source = @"G:\private-player\another launcher";
        const string scanSave = "scan_saves_directory", importSave = "import_saves_from_directory";
        const string scanMods = "scan_local_mods", importMods = "import_local_mods";
        const string combined = "帮我迁移存档和Mod", saveFollowUp = "先导入第一个存档", modFollowUp = "还有Mod";
        const int slotNumber = 1;
        string slotId = "SARC0001~" + Guid.NewGuid().ToString("N")[..16];
        string modScanId = "";
        const string readyMod = "m1", blockedMod = "m2";
        const string cancelled = """{"ok":false,"error":"cancelled"}""";
        int saveImports = 0, modImports = 0, greetingRequests = 0;
        string saveReference = "";
        bool restored = false;
        var chat = new AiChatOrchestrator
        {
            PickSaveFolder = _ => Task.FromResult<string?>(source),
            SaveApproval = (_, _) => ValueTask.FromResult(false),
            ManagedActionDispatch = (_, _) => throw new InvalidOperationException("Unexpected managed action"),
            LocalModDispatch = (name, args, _) =>
            {
                if (name == scanMods)
                {
                    modScanId = Guid.NewGuid().ToString("N");
                    return Task.FromResult((true, new JsonObject
                    {
                        ["ok"] = true, ["scanId"] = modScanId, ["targetRepo"] = "synthetic",
                        ["targetVersion"] = "1.0", ["truncated"] = false,
                        ["items"] = new JsonArray(
                            new JsonObject { ["itemId"] = readyMod, ["name"] = "Example.dll", ["status"] = "ready",
                                ["layout"] = "Asi", ["conflictsWith"] = new JsonArray() },
                            new JsonObject { ["itemId"] = blockedMod, ["name"] = "Blocked.dll", ["status"] = "conflict",
                                ["conflictsWith"] = new JsonArray() })
                    }.ToJsonString(), "Scanned Mods"));
                }

                modImports++;
                check(name == importMods && args["scanId"]?.ToString() == modScanId &&
                    args["itemIds"]?[0]?.ToString() == readyMod, "Mod follow-up dispatches the ready item from the current scan");
                return Task.FromResult((false, cancelled, "Cancelled"));
            }
        };
        var settings = LauncherAiSettings.Defaults with
        {
            Mode = AiServiceMode.Official, AllowWebsiteMcp = false, FileAccessMode = McpFileAccessMode.Ask
        };
        try
        {
            McpToolExecutor.ScanSaveTest = _ => new(new JsonObject
            {
                ["ok"] = true,
                ["roots"] = new JsonArray(new JsonObject
                {
                    ["root"] = source + @"\saves",
                    ["slots"] = new JsonArray(new JsonObject { ["id"] = slotId, ["slotNumber"] = slotNumber,
                        ["title"] = "Synthetic progress", ["version"] = "1.0" })
                })
            });
            McpToolExecutor.ImportSaveTest = input =>
            {
                saveImports++;
                check(input["sourceRoot"]?.ToString() == source + @"\saves" && input["slotIds"]?[0]?.ToString() == slotId,
                    "Only the selected canonical source reaches the local executor");
                return new(JsonNode.Parse(cancelled)!.AsObject(), true);
            };
            AiProtocolClient.StreamHandler = (history, tools, emit, _) =>
            {
                string definitions = tools?.ToJsonString() ?? "";
                check(!System.Text.Json.JsonSerializer.Serialize(history).Contains("private-player") &&
                    !definitions.Contains("private-player"), "Local save path absent from provider messages and tool definitions");
                string request = history.Last(m => m.Role == "user").Content;
                if (history[^1].Role != "user")
                {
                    var scanResult = history.FirstOrDefault(m => m.ToolName == scanSave);
                    if (request == combined && scanResult is not null)
                    {
                        check(history.TakeLast(2).All(m => m.Role == "tool" && m.ToolFailed),
                            "Interleaved repeat scans stop without replacing either local preview");
                        saveReference = JsonNode.Parse(scanResult.Content)?["roots"]?[0]?["root"]?.ToString() ?? "";
                        check(saveReference.StartsWith("save-ref-"), "Provider receives the protected reference from the scan");
                    }
                    emit(new(AiStreamEventKind.Delta, DeltaText: "Done"));
                    return Task.CompletedTask;
                }

                check(history.All(m => m.Role != "tool" && m.ToolCalls is null),
                    "New turns omit completed tool calls and results");
                JsonNode? Parameter(string name, string parameter) => tools?.Select(t => t?["function"])
                    .SingleOrDefault(t => t?["name"]?.ToString() == name)?["parameters"]?["properties"]?[parameter];
                var saveParameter = Parameter(importSave, "slotIds");
                var modParameter = Parameter(importMods, "itemIds");
                string saveOptions = saveParameter?["description"]?.ToString() ?? "";
                string modOptions = modParameter?["description"]?.ToString() ?? "";
                bool hasSave = saveReference.Length != 0 && saveOptions.Contains(saveReference) && saveOptions.Contains(slotId);
                bool hasMods = modScanId.Length != 0 && modOptions.Contains(modScanId) && modOptions.Contains(readyMod);
                if (request == combined)
                    emit(new(AiStreamEventKind.ToolCalls, ToolCalls: [
                        new("save-scan", scanSave, "{}"), new("mod-scan", scanMods, "{}"),
                        new("save-again", scanSave, "{}"), new("mod-again", scanMods, "{}")]));
                else if (request == saveFollowUp && saveImports == 0 && !restored)
                {
                    check(hasSave && System.Text.RegularExpressions.Regex.IsMatch(saveOptions, $@":\s*{slotNumber}\b"),
                        "Save follow-up advertises the protected source, actual slot ID and displayed slot number");
                    if (hasSave)
                        emit(new(AiStreamEventKind.ToolCalls, ToolCalls: [new("save-import", importSave,
                            new JsonObject { ["sourceRoot"] = saveReference, ["slotIds"] = new JsonArray(slotId) }.ToJsonString())]));
                }
                else if (request == modFollowUp && modImports == 0)
                {
                    check(hasMods && !modOptions.Contains(blockedMod), "Mod follow-up advertises its scan ID and ready item");
                    if (hasMods)
                        emit(new(AiStreamEventKind.ToolCalls, ToolCalls: [new("mod-import", importMods,
                            new JsonObject { ["scanId"] = modScanId, ["itemIds"] = new JsonArray(readyMod) }.ToJsonString())]));
                }
                else
                {
                    if (request == "你好") greetingRequests++;
                    if (request != "你好")
                        check((request == saveFollowUp ? saveParameter : modParameter) is not null,
                            "The relevant import schema remains available after cancellation or restoration");
                    check(!definitions.Contains(slotId) && !definitions.Contains(modScanId),
                        "Greeting, cancelled imports and restored transcript omit previous scan options: " + request);
                    if (restored && request == saveFollowUp)
                        emit(new(AiStreamEventKind.ToolCalls, ToolCalls: [new("expired-save-import", importSave,
                            new JsonObject { ["sourceRoot"] = saveReference, ["slotIds"] = new JsonArray(slotId) }.ToJsonString())]));
                }
                emit(new(AiStreamEventKind.Delta, DeltaText: "Done"));
                return Task.CompletedTask;
            };
            Task Send(string request) => chat.SendUserMessageAsync(request, settings, new(), default);
            await Send(combined);
            await Send(saveFollowUp);
            await Send(modFollowUp);
            await Send(saveFollowUp);
            await Send("导入Mod");
            await Send(combined);
            await Send("你好");
            check(saveImports == 1 && modImports == 1 && greetingRequests == 1,
                "Both migration follow-ups and the unrelated greeting reach the provider");
            chat.RestoreHistory(chat.History.ToArray());
            restored = true;
            await Send(saveFollowUp);
            check(saveImports == 1 && chat.History.LastOrDefault(m => m.Role == "tool")?.Content.Contains("scan_required") == true,
                "Restoring a transcript does not restore local paths");
            await Send("导入Mod");
        }
        finally
        {
            McpToolExecutor.ScanSaveTest = McpToolExecutor.ImportSaveTest = null;
            AiProtocolClient.StreamHandler = null;
        }
    }
}
