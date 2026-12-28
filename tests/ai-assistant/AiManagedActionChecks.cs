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
        var city = Json("""{"wallpaperMode":"none","material":"MicaAlt"}""");
        var material = Json("""{"wallpaperMode":"material","material":"MicaAlt"}""");
        var photo = Json("""{"wallpaperMode":"custom","material":"AcrylicThin","wallpaperSource":"private.png"}""");
        check(new AiSettingsBackup("appearance", city, material).Changes["wallpaperMode"]?.GetValue<string>() == "material" &&
              new AiSettingsBackup("appearance", material, city).Changes["wallpaperMode"]?.GetValue<string>() == "none",
            "Rollback includes city/material transitions even if the remembered material did not change");
        check(new AiSettingsBackup("appearance", photo, material).Changes.Count == 0 &&
              new AiSettingsBackup("appearance", city, photo).Changes.Count == 0,
            "Rollback never clears an external wallpaper or restores a media path");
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
            await chat.SendUserMessageAsync("列出所有可用工具", settings, new(), CancellationToken.None);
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
            await CheckExtraInstallAsync(defaults, check);
        }
        finally { AiProtocolClient.StreamHandler = null; }
    }

    private static async Task CheckExtraInstallAsync(LauncherAiSettings defaults, Action<bool, string> check)
    {
        const string name = "install_extra";
        const string valid = """{"repo":"Demo/port","build":"0.7.6.1","extraId":"mingw-runtime"}""";
        var enabled = defaults with { AllowExtraInstall = true };
        var expected = AiManagedAction.Parse(name, JsonNode.Parse(valid)!.AsObject());
        check(!defaults.AllowExtraInstall && !McpToolDefinitions.IsKnownTool(name) &&
              expected is { IsExtraInstall: true, IsRestore: false, IsShaderCleanup: false } &&
              !expected.Matches("mod", "mingw-runtime", "demo/port", "0.7.6.1"),
            "Runtime repair is opt-in, GUI-only, and cannot alias existing managed actions");
        foreach (string invalid in new[] {
            valid.Replace("Demo/port", "../port"), valid.Replace("Demo/port", "https://host/port"),
            valid.Replace("0.7.6.1", "../file"), valid.Replace("0.7.6.1", @"C:\\game"),
            valid.Replace("mingw-runtime", "driver"), valid.Replace("\"mingw-runtime\"", "true"),
            valid.Replace("\"0.7.6.1\"", "123"), valid.Replace("\"Demo/port\"", "null"),
            valid.Replace("}", ",\"url\":\"https://host/file\"}"), valid.Replace("}", ",\"path\":\"other\"}"),
            """{"repo":"demo/port","build":"0.7.6.1"}""" })
            check(AiManagedAction.Parse(name, JsonNode.Parse(invalid)!.AsObject()) is null,
                "Reject paths, URLs, unknown extras, additional fields, missing and mistyped identifiers");

        async Task Attempt(LauncherAiSettings settings, string status, bool advertised = false,
            int targets = 1, bool gui = true, string? dispatchStatus = null, bool cancelTurn = false)
        {
            var chat = new AiChatOrchestrator();
            using var turn = new CancellationTokenSource();
            int dispatched = 0, captured = 0;
            chat.ListInstallableExtras = () =>
            {
                captured++;
                return Enumerable.Repeat(("Demo/port", "0.7.6.1", "mingw-runtime"), targets).ToArray();
            };
            if (gui) chat.ManagedActionDispatch = (request, ct) =>
            {
                dispatched++;
                check(request == expected && ct == turn.Token && !ct.IsCancellationRequested, "Only the captured extra reaches native confirmation");
                if (cancelTurn) turn.Cancel();
                return Task.FromResult(dispatchStatus ?? status);
            };
            AiProtocolClient.StreamHandler = (history, tools, emit, _) =>
            {
                if (history.Last().Role == "user")
                {
                    var tool = tools?.Select(t => t?["function"] ?? t)
                        .SingleOrDefault(t => t?["name"]?.GetValue<string>() == name);
                    if (settings.AllowWebsiteMcp) check(tools?.Count == 40, "Respect the official catalog limit with extra and website tools");
                    check((tool is not null) == advertised, "Offer runtime repair only to an enabled official GUI with one candidate: " + status);
                    if (tool is not null)
                    {
                        var schema = tool["parameters"]!;
                        check(schema["additionalProperties"]!.GetValue<bool>() == false && schema["required"]!.AsArray().Count == 3 &&
                            schema["properties"]!.AsObject().Count == 3 &&
                            JsonNode.Parse(valid)!.AsObject().All(x => schema["properties"]![x.Key]!["enum"]!.AsArray().Single()!.GetValue<string>() == x.Value!.GetValue<string>()),
                            "Official schema constrains all identifiers to the local selection");
                    }
                    emit(new(AiStreamEventKind.ToolCalls) { ToolCalls = [
                        new("other", name, valid.Replace("Demo/port", "other/port")),
                        new("stale", name, valid.Replace("0.7.6.1", "0.7.5")),
                        new("valid", name, valid)
                    ] });
                }
                else if (history.Last().ToolCallId == "valid")
                    emit(new(AiStreamEventKind.ToolCalls) { ToolCalls = [
                        new("again", name, valid.Replace("Demo/port", "DEMO/PORT"))
                    ] });
                else emit(new(AiStreamEventKind.Delta, DeltaText: "OK"));
                return Task.CompletedTask;
            };
            try { await chat.SendUserMessageAsync("列出所有可用工具", settings, new(), turn.Token); }
            catch (OperationCanceledException) when (cancelTurn && turn.IsCancellationRequested)
            {
                check(dispatched == 1 && captured == 1, "Cancellation during confirmation stops tool continuations and retries");
                return;
            }
            check(!cancelTurn, "Cancellation cannot continue into a second tool round");
            var results = chat.History.Where(m => m.Role == "tool").Select(m => JsonNode.Parse(m.Content)!.AsObject()).ToArray();
            string[] states = results.Select(r => (r["error"] ?? r["status"])!.GetValue<string>()).ToArray();
            string[] outcomes = advertised ? ["invalid_extra", "invalid_extra", status, "already_requested"] : [status, status, status, status];
            check(captured == (gui && AiManagedAction.ExtraAllowed(settings) ? 1 : 0) && dispatched == (advertised ? 1 : 0) &&
                states.SequenceEqual(outcomes) && results.All(r => r.Count == 2 && r.ContainsKey("ok")) &&
                results[2]["ok"]!.GetValue<bool>() == (status is "completed" or "unchanged"),
                "Bind to pre-turn snapshot, reject replay across rounds, and return only safe outcome: " + status);
        }
        await Attempt(defaults, "invalid_extra");
        await Attempt(enabled with { Mode = AiServiceMode.Custom }, "invalid_extra");
        await Attempt(enabled with { AllowLauncherTools = false }, "gui_unavailable");
        await Attempt(enabled with { FileAccessMode = McpFileAccessMode.ReadOnly }, "read_only");
        await Attempt(enabled, "gui_unavailable", gui: false);
        await Attempt(enabled, "invalid_extra", targets: 0);
        await Attempt(enabled, "invalid_extra", targets: 2);
        foreach (var status in new[] { "completed", "cancelled", "target_changed", "unchanged", "install_failed", "busy" })
            await Attempt(enabled, status, advertised: true);
        await Attempt(enabled, "operation_failed", advertised: true, dispatchStatus: @"C:\private\path");
        await Attempt(enabled, "cancelled", advertised: true, cancelTurn: true);
        await Attempt(enabled with { FileAccessMode = McpFileAccessMode.FullAccess }, "cancelled", advertised: true);
        var website = AiProtocolClient.WebsiteTools;
        try
        {
            AiProtocolClient.WebsiteTools = Enumerable.Range(0, 41)
                .Select(i => new AiWebsiteToolDef(i == 0 ? name : $"site_{i}", $"remote_{i}", "test", new())).ToArray();
            await Attempt(defaults with { AllowWebsiteMcp = true }, "invalid_extra");
            await Attempt(enabled with { AllowWebsiteMcp = true }, "cancelled", advertised: true);
        }
        finally { AiProtocolClient.WebsiteTools = website; }
    }
}
