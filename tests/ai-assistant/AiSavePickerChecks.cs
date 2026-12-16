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
                    : results.Length == 1 && JsonNode.Parse(results[0].Content)?["roots"]?[0]?["root"]?.ToString() == @"G:\synthetic",
                    "Scan returns canonical roots or stops all save writes after " + action);
            }
            finally
            {
                McpToolExecutor.ScanSaveTest = null;
                AiProtocolClient.StreamHandler = null;
            }
        }
    }
}
