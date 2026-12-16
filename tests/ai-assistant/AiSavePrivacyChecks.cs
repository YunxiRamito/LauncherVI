using System.Text.Json.Nodes;
using LauncherVI.Ai;
using LauncherVI.Mcp;

internal static class AiSavePrivacyChecks
{
    internal static async Task RunAsync(Action<bool, string> check)
    {
        const string scan = "scan_saves_directory", update = "update_settings";
        const string home = @"G:\private-player";
        const string active = home + @"\active", candidate = home + @"\candidate", detected = home + @"\detected";
        const string backupName = "save-archive.zip", prunedName = "old-archive.zip";
        const string backupDir = home + @"\backups";
        static JsonObject Inventory() => new()
        {
            ["ok"] = true,
            ["workshopItems"] = new JsonArray(new JsonObject
            {
                ["id"] = "example-mod", ["displayName"] = "Example Mod", ["installedPath"] = home + @"\mods\Example.dll"
            }),
            ["saves"] = new JsonObject
            {
                ["activeSavesDir"] = active, ["candidateSavesDir"] = candidate,
                ["roots"] = new JsonArray(new JsonObject
                {
                    ["label"] = "PersonalRootLabel", ["base"] = home, ["savesDir"] = detected,
                    ["slotCount"] = 1, ["missing"] = false, ["configured"] = false
                }),
                ["slots"] = new JsonArray(new JsonObject { ["slotNumber"] = 1, ["title"] = "Synthetic progress" }),
                ["backupDir"] = backupDir,
                ["backups"] = new JsonArray(new JsonObject { ["name"] = backupName, ["path"] = backupDir + @"\" + backupName })
            }
        };

        // Feed back only the reference that actually made it to the provider.
        var chat = new AiChatOrchestrator();
        int requests = 0, scans = 0;
        try
        {
            McpToolExecutor.SaveInventoryTest = () => new(Inventory());
            McpToolExecutor.ScanSaveTest = args =>
            {
                scans++;
                check(args["path"]?.ToString() == candidate, "Only the local scanner receives the candidate path");
                return new(new JsonObject { ["ok"] = true, ["roots"] = new JsonArray(
                    new JsonObject { ["root"] = candidate, ["slots"] = new JsonArray() }) });
            };
            AiProtocolClient.StreamHandler = (history, tools, emit, _) =>
            {
                check(!System.Text.Json.JsonSerializer.Serialize(history).Contains("private-player"),
                    "No local inventory paths sent to the provider");
                if (++requests == 1)
                    emit(new(AiStreamEventKind.ToolCalls, ToolCalls: [new("inventory", "list_saves_and_mods", "{}")]));
                else if (requests == 2)
                {
                    var reference = JsonNode.Parse(history[^1].Content)?["saves"]?["candidateSavesDir"]?.ToString();
                    check(reference?.StartsWith("save-dir-ref-") == true, "Suggested folder has a local reference");
                    emit(new(AiStreamEventKind.ToolCalls, ToolCalls: [new("scan", scan,
                        new JsonObject { ["path"] = reference }.ToJsonString())]));
                }
                else emit(new(AiStreamEventKind.Delta, DeltaText: "Done"));
                return Task.CompletedTask;
            };
            await chat.SendUserMessageAsync("检查建议的存档目录", LauncherAiSettings.Defaults with
                { AllowWebsiteMcp = false, FileAccessMode = McpFileAccessMode.ReadOnly }, new(), default);
            check(requests == 3 && scans == 1 && chat.History.Last(m => m.Role == "tool").Content.Contains("save-ref-") &&
                !System.Text.Json.JsonSerializer.Serialize(chat.History).Contains("private-player"),
                "Read-only inventory to scan flow keeps the original path out of the journal");
        }
        finally
        {
            McpToolExecutor.SaveInventoryTest = null;
            McpToolExecutor.ScanSaveTest = null;
            AiProtocolClient.StreamHandler = null;
        }

        var picker = new AiSavePicker(TimeProvider.System);
        var inventory = Inventory();
        picker.ProtectInventory(inventory);
        string visible = inventory.ToJsonString();
        check(!visible.Contains("private-player") && !visible.Contains("PersonalRootLabel") &&
            visible.Contains("Example Mod") && visible.Contains("Synthetic progress") && visible.Contains(backupName),
            "Save inventory hides paths and detected root labels while retaining useful metadata");

        var saves = inventory["saves"];
        var pairs = new[]
        {
            (Reference: saves?["activeSavesDir"]?.ToString(), Path: active),
            (Reference: saves?["candidateSavesDir"]?.ToString(), Path: candidate),
            (Reference: saves?["roots"]?[0]?["savesDir"]?.ToString(), Path: detected)
        };
        check(pairs.All(pair => pair.Reference?.StartsWith("save-dir-ref-", StringComparison.Ordinal) == true) &&
            pairs.Select(pair => pair.Reference).Distinct().Count() == pairs.Length,
            "Active, suggested and detected directories have distinct opaque references");
        foreach (var (reference, path) in pairs)
        {
            var scanArgs = new JsonObject { ["path"] = reference };
            var updateArgs = new JsonObject { ["directories"] = new JsonObject { ["savesDir"] = reference } };
            check(picker.TryResolveDirectory(scan, scanArgs, out var localScan) && localScan["path"]?.ToString() == path &&
                picker.TryResolveDirectory(update, updateArgs, out var localUpdate) &&
                localUpdate["directories"]?["savesDir"]?.ToString() == path &&
                scanArgs["path"]?.ToString() == reference && updateArgs["directories"]?["savesDir"]?.ToString() == reference,
                "Save tools resolve the matching local path without rewriting model arguments");
            check(!picker.TryResolveDirectory("file_read", scanArgs, out _), "General file access cannot use a save directory reference");
        }

        picker.ProtectInventory(Inventory());
        var newSession = new AiSavePicker(TimeProvider.System);
        foreach (var (reference, _) in pairs)
        {
            var request = new JsonObject { ["path"] = reference };
            check(!picker.TryResolveDirectory(scan, request, out _) && !newSession.TryResolveDirectory(scan, request, out _),
                "Refreshing the inventory or starting a new session invalidates the old references");
        }

        var settings = new JsonObject
        {
            ["directories"] = new JsonObject
            {
                ["savesDir"] = active, ["effectiveSavesDir"] = active, ["effectiveSaveBackupDir"] = backupDir,
                ["savesDirOverride"] = active, ["saveBackupDirOverride"] = backupDir, ["saveBackupDir"] = backupDir
            },
            ["saves"] = new JsonObject { ["dir"] = active, ["backupDir"] = "", ["autoBackup"] = true }
        };
        AiSavePicker.ProtectSaveSettings(settings);
        check(!settings.ToJsonString().Contains("private-player") &&
            settings["saves"]?["customDirectory"]?.GetValue<bool>() == true &&
            settings["saves"]?["customBackupDirectory"]?.GetValue<bool>() == false &&
            settings["saves"]?["autoBackup"]?.GetValue<bool>() == true,
            "Save settings report overrides and backup state without directory values");

        var backup = new JsonObject
        {
            ["ok"] = true, ["backupFile"] = backupDir + @"\" + backupName,
            ["savesDir"] = active, ["prunedOldBackups"] = new JsonArray(backupDir + @"\" + prunedName)
        };
        AiSavePicker.ProtectBackups(backup);
        string visibleBackup = backup.ToJsonString();
        check(!visibleBackup.Contains("private-player") && visibleBackup.Contains(backupName) && visibleBackup.Contains(prunedName),
            "Backup results show the created and pruned archive names without exposing directories");
    }
}
