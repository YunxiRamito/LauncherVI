using System.Text.Json.Nodes;
using LauncherVI.Ai;
using LauncherVI.Mcp;

internal static class AiManagedActionChecks
{
    internal static async Task RunAsync(Action<bool, string> check)
    {
        const string restore = "restore_save_backup", mod = "set_mod_enabled";
        static JsonObject Json(string raw) => JsonNode.Parse(raw)!.AsObject();
        var live = Json("""{"params":{"fps":60,"dlss":"off","extraArgs":["live"]},"gameDir":"live"}""");
        var saved = Json("""{"params":{"fps":120,"dlss":"invalid","extraArgs":["secret"]},"gameDir":"secret"}""");
        var plan = new AiSettingsBackup("settings", live, saved);
        check(plan.Changes.Count == 1 && plan.Changes["fps"]!.GetValue<int>() == 120 &&
            !plan.Describe().ToJsonString().Contains("120") && !plan.Describe().ToJsonString().Contains("secret"),
            "Settings rollback compares only allowlisted values and exposes names only");
        saved["params"]!["fps"] = 144;
        check(!plan.SameSelection(new AiSettingsBackup("settings", live, saved)), "Rollback notices changed backup after confirmation");
        var network = new AiSettingsBackup("connection", Json("""{"proxyHost":"old","automaticSource":false}"""),
            Json("""{"proxyHost":"secret","automaticSource":true}""")).Describe();
        check(!network["canRestore"]!.GetValue<bool>() && !network.ToJsonString().Contains("proxy") &&
              network["changedFields"]!.AsArray().Count == 1, "Connection comparison never restores settings or exposes proxy fields");
        check(AiManagedAction.Parse("restore_settings_backup", new() { ["scope"] = "connection" }) is null &&
            AiManagedAction.Parse("restore_settings_backup", new() { ["scope"] = "settings", ["file"] = "other.bak" }) is null &&
            AiManagedAction.Parse("restore_settings_backup", new() { ["scope"] = "appearance" }) is { IsRollback: true },
            "Rollback rejects injected paths and read-only scopes");
        var appearance = new AiSettingsBackup("appearance", Json("""{"theme":"Dark","material":"Solid","activeThemePackId":"foo"}"""),
            Json("""{"theme":"Light","material":"not valid","activeThemePackId":"other"}"""));
        check(appearance.Changes.Count == 1 && appearance.Changes["theme"]!.GetValue<string>() == "Light",
            "Appearance rollback leaves custom resources and invalid enums alone");
        check(!McpToolDefinitions.IsKnownTool(restore) && !McpToolDefinitions.IsKnownTool(mod),
            "No save restore or mod mutation entrypoint on stdio");
        check(new[] { @"C:\save.zip", "../save.zip", @"..\save.zip", "test.zip:alt", "save", "" }
            .All(name => AiManagedAction.Parse(restore, new() { ["backupName"] = name }) is null),
            "Restore accepts a ZIP basename only");
        check(AiManagedAction.Parse(restore, new() { ["backupName"] = "save.zip", ["savesDir"] = "other" }) is null &&
              AiManagedAction.Parse(mod, new() { ["modId"] = "a", ["enabled"] = "false" }) is null,
            "Reject extra arguments, destination overrides and mistyped booleans");
        var request = AiManagedAction.Parse(mod, new() { ["modId"] = "mod-1", ["enabled"] = true, ["targetRepo"] = "test/port" })!;
        check(request.Matches("mod", "mod-1", "test/port", "v1") &&
              !request.Matches("plugin", "mod-1", "test/port", "v1") && !request.Matches("mod", "mod-1", "other/port", "v1"),
            "Match only the specified managed mod and repository");
        var defaults = LauncherAiSettings.Defaults with { AllowLauncherTools = true, AllowWebsiteMcp = false, FileAccessMode = McpFileAccessMode.Ask };
        async Task Attempt(LauncherAiSettings settings, bool gui, string expected)
        {
            var chat = new AiChatOrchestrator();
            int dispatched = 0;
            if (gui) chat.ListSettingsBackups = () => new JsonObject { ["settings"] = plan.Describe() };
            if (gui) chat.ManagedActionDispatch = (operation, _) =>
            {
                dispatched++;
                return Task.FromResult(operation.IsRestore ? "cancelled" : "game_running");
            };
            bool available = expected == "cancelled";
            AiProtocolClient.StreamHandler = (history, tools, emit, _) =>
            {
                if (history.Last().Role == "user")
                {
                    var names = tools?.Select(t => t!["function"]!["name"]!.GetValue<string>()).ToArray() ?? [];
                    check(names.Contains(restore) == available && names.Contains(mod) == available, "GUI-only catalog gate " + expected);
                    check(names.Contains("restore_settings_backup") == available &&
                        names.Contains("list_settings_backups") == (gui && settings.AllowLauncherTools),
                        "Backup comparison remains available in read-only mode, rollback requires consent mode");
                    emit(new AiStreamEvent(AiStreamEventKind.ToolCalls) { ToolCalls = [
                        new("restore", restore, """{"backupName":"test.zip"}"""),
                        new("again", restore, """{"backupName":"test.zip"}"""),
                        new("toggle", mod, """{"modId":"test","enabled":false}"""),
                        new("rollback", "restore_settings_backup", """{"scope":"appearance"}"""),
                        new("clear", "manage_shader_cache", """{"action":"clear_repo","repoId":"demo/port","dryRun":false}"""),
                        new("duplicate", "manage_shader_cache", """{"action":"clear_repo","repoId":"DEMO/PORT","dryRun":false}"""),
                        new("overscope", "manage_shader_cache", """{"action":"clear_all","dryRun":false}"""),
                        new("path", "manage_shader_cache", """{"action":"clear_repo","repoId":"demo/port","dryRun":false,"path":"untrusted"}""")
                    ] });
                }
                else emit(new AiStreamEvent(AiStreamEventKind.Delta, DeltaText: "OK"));
                return Task.CompletedTask;
            };
            await chat.SendUserMessageAsync("test", settings, new(), CancellationToken.None);
            var errors = chat.History.Where(m => m.Role == "tool").Select(m => JsonNode.Parse(m.Content)!["error"]?.GetValue<string>()).ToArray();
            check(dispatched == (available ? 4 : 0) && errors.SequenceEqual(available
                    ? [expected, "already_requested", "game_running", "game_running", "game_running", "already_requested", "invalid_arguments", "invalid_arguments"]
                    : Enumerable.Repeat(expected, 8).ToArray()),
                "Refuse stale or duplicate requests and preserve native refusal " + expected);
        }
        try
        {
            await Attempt(defaults, false, "gui_unavailable");
            await Attempt(defaults with { AllowLauncherTools = false }, true, "gui_unavailable");
            await Attempt(defaults with { FileAccessMode = McpFileAccessMode.ReadOnly }, true, "read_only");
            await Attempt(defaults, true, "cancelled");
        }
        finally { AiProtocolClient.StreamHandler = null; }
    }
}
