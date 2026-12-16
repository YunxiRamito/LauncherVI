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
                        (action == "specified" ? root == @"G:\synthetic" : root.StartsWith("save-ref-") && !results[0].Content.Contains("synthetic")),
                    "Only explicit scans return a full path, denied scans stop save writes: " + action);
            }
            finally
            {
                McpToolExecutor.ScanSaveTest = null;
                AiProtocolClient.StreamHandler = null;
            }
        }

        await VerifyLocalReferenceAsync(check);
    }

    private static async Task VerifyLocalReferenceAsync(Action<bool, string> check)
    {
        const string source = @"G:\private-player\another launcher";
        var chat = new AiChatOrchestrator
        {
            PickSaveFolder = _ => Task.FromResult<string?>(source),
            SaveApproval = (_, _) => ValueTask.FromResult(false)
        };
        var settings = LauncherAiSettings.Defaults with { AllowWebsiteMcp = false, FileAccessMode = McpFileAccessMode.Ask };
        int imports = 0, round = 0;
        string? reference = null;
        try
        {
            McpToolExecutor.ScanSaveTest = _ => new(new JsonObject
            {
                ["ok"] = true, ["roots"] = new JsonArray(new JsonObject { ["root"] = source + @"\saves", ["slots"] = new JsonArray() },
                    new JsonObject { ["root"] = source + @"\other", ["slots"] = new JsonArray() })
            });
            McpToolExecutor.ImportSaveTest = input =>
            {
                imports++;
                check(input["sourceRoot"]?.ToString() == source + @"\other" && input["slotIds"]?[0]?.ToString() == "slot",
                    "Only the selected canonical source reaches the local executor");
                return new(new JsonObject { ["ok"] = false, ["error"] = "confirmation_required" }, true);
            };
            AiProtocolClient.StreamHandler = (history, _, emit, _) =>
            {
                check(!System.Text.Json.JsonSerializer.Serialize(history).Contains("private-player"),
                    "Local save path absent from provider transcript");
                var n = round++;
                if (n == 0)
                    emit(new(AiStreamEventKind.ToolCalls, ToolCalls: [new("pick1", "scan_saves_directory", "{}")]));
                else if (n is 2 or 4)
                    emit(new(AiStreamEventKind.ToolCalls, ToolCalls: [new("import" + n, "import_saves_from_directory",
                        new JsonObject { ["sourceRoot"] = reference, ["slotIds"] = new JsonArray("slot") }.ToJsonString())]));
                else emit(new(AiStreamEventKind.Delta, DeltaText: "Done"));
                return Task.CompletedTask;
            };
            await chat.SendUserMessageAsync("扫描存档", settings, new(), default);
            var roots = JsonNode.Parse(chat.History.Single(m => m.Role == "tool").Content)!["roots"]!;
            reference = roots[1]!["root"]!.ToString();
            check(reference != roots[0]!["root"]!.ToString() && reference.StartsWith("save-ref-"), "Distinct save references");
            await chat.SendUserMessageAsync("导入存档", settings, new(), default);
            check(imports == 1 && !System.Text.Json.JsonSerializer.Serialize(chat.History).Contains("private-player"),
                "Local reference survives follow-up without exposing import arguments");
            chat.RestoreHistory(chat.History.ToArray());
            await chat.SendUserMessageAsync("导入存档", settings, new(), default);
            check(imports == 1 && chat.History.Last(m => m.Role == "tool").Content.Contains("scan_required"),
                "Restoring a transcript does not restore local paths");
        }
        finally
        {
            McpToolExecutor.ScanSaveTest = McpToolExecutor.ImportSaveTest = null;
            AiProtocolClient.StreamHandler = null;
        }
    }
}
