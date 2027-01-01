using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LauncherVI;
using LauncherVI.Mcp;

if (args is ["--evidence-only"])
{
    EnvironmentDiagnosticsChecks.Run();
    RunEvidenceChecks.Run();
    var catalog = McpToolDefinitions.BuildToolsArray();
    McpToolDefinitions.RestrictToReadOnly(catalog);
    foreach (var name in new[] { "get_crash_evidence", "compare_game_runs", "get_recent_changes",
        "inspect_game_directory", "inspect_mod_environment", "verify_game_files" })
    {
        var tool = catalog.Single(t => (string?)t?["name"] == name)!;
        if (!McpToolDefinitions.IsKnownTool(name) || (bool?)tool["annotations"]?["readOnlyHint"] != true ||
            (bool?)tool["inputSchema"]?["additionalProperties"] != false ||
            tool["inputSchema"]?["properties"]?.AsObject().ContainsKey("path") != false)
            throw new InvalidOperationException("Unexpected diagnostic permissions: " + name);
    }
    Console.WriteLine("Environment, run evidence and read-only tool contracts passed.");
    return 0;
}

if (args is ["--game-assets-only"])
{
    string root = Directory.CreateTempSubdirectory("launcher-game-probe-").FullName;
    const string exe = LauncherVI.Engine.LauncherGameAssets.ScarlettExecutable;
    var archives = LauncherVI.Engine.LauncherGameAssets.Archives;
    var dlls = LauncherVI.Engine.LauncherGameAssets.TitleDlls;
    int checks = 0;
    var protection = McpLauncherFilePolicy.ProtectedPaths();
    void Expect(bool ok, string reason)
    {
        if (!ok) throw new InvalidOperationException(reason);
        checks++;
    }
    JsonObject Probe(string folder, string expected, string executable = "", bool? required = true, bool disabled = false)
    {
        var result = McpGameAssets.Inspect(folder, executable, required, disabled,
            path => protection.Blocks(path) || McpLauncherFilePolicy.IsBroadRoot(path), default);
        Expect(result["state"]?.ToString() == expected, $"Expected {expected}, received {result["state"]}");
        string encoded = result.ToJsonString();
        Expect(!encoded.Contains("launcher-game-probe-") && !encoded.Contains("PRIVATE") && !encoded.Contains('\\'),
            "Only fixed asset names may be emitted");
        return result;
    }
    void Touch(string parent, string name) => File.WriteAllText(Path.Combine(parent, name), "PRIVATE");
    try
    {
        Probe("", "unset");
        Probe(Path.Combine(root, "gone"), "invalid_directory");
        Probe(@"\\server\share", "invalid_directory");
        Probe(Path.GetPathRoot(root)!, "invalid_directory");
        Probe(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "blocked");
        Probe(Path.Combine(root, ".ssh", "game"), "blocked");
        Probe(root, "not_applicable", required: false);
        Probe(root, "custom_layout", "PRIVATE.exe");
        Probe(root, "check_disabled", disabled: true);
        Probe(root, "executable_missing");
        Touch(root, exe);
        var empty = Probe(root, "archives_empty");
        Expect(empty["missingArchives"]!.AsArray().Count == 12 && empty["missingTitleDlls"]!.AsArray().Count == 4,
            "The full manifest is checked");
        string nested = Directory.CreateDirectory(Path.Combine(root, "PRIVATE", "two")).FullName;
        foreach (string asset in archives) Touch(nested, asset);
        Probe(root, "archives_nested");
        string blockedChild = Directory.CreateDirectory(Path.Combine(root, ".git")).FullName;
        Expect(Probe(root, "archives_empty")["scanIncomplete"]?.GetValue<bool>() == true,
            "An excluded subtree prevents a unique recommendation even with one observed match");
        Directory.Delete(blockedChild);
        Touch(root, archives[0]);
        Expect(Probe(root, "archives_partial")["missingArchives"]!.AsArray().Count == 11, "Partial set");
        foreach (string asset in archives) Touch(root, asset);
        Probe(root, "dll_missing");
        foreach (string dll in dlls) Touch(root, dll);
        Expect(Probe(root, "present", required: null)["requiredByContract"] is null, "Do not invent a contract requirement");
        File.Delete(Path.Combine(root, exe));
        Touch(nested, exe);
        Expect(Probe(root, "nested")["missingTitleDlls"]!.AsArray().Count == 4, "DLLs are checked beside the nested executable");
        Touch(Directory.CreateDirectory(Path.Combine(root, "other")).FullName, exe);
        Probe(root, "ambiguous");
        try
        {
            McpGameAssets.Inspect(root, "", true, false, _ => false, new CancellationToken(true));
            Expect(false, "Expected cancellation");
        }
        catch (OperationCanceledException) { checks++; }
        Console.WriteLine($"Game assets: {checks} checks passed.");
        return 0;
    }
    finally { Directory.Delete(root, recursive: true); }
}

if (args is ["--hardware-only"])
{
    await LocalHardwareChecks.RunAsync((ok, description) =>
    {
        if (!ok) throw new InvalidOperationException($"CHECK FAILED: {description}");
        Console.WriteLine("[PASS] " + description);
    });
    return 0;
}

if (args is ["--files-only", var fileTemp] && Path.IsPathFullyQualified(fileTemp))
{
    string fixture = Directory.CreateDirectory(Path.Combine(fileTemp, $"mcp-files-{Guid.NewGuid():N}")).FullName;
    int checks = 0;
    try
    {
        await LocalFileChecks.RunAsync(fixture, (ok, description) =>
        {
            if (!ok) throw new InvalidOperationException($"CHECK FAILED: {description}");
            checks++;
        });
        Console.WriteLine($"MCP file checks passed: {checks}");
        return 0;
    }
    finally { try { Directory.Delete(fixture, recursive: true); } catch { } }
}
if (args.Length < 2 || !Path.IsPathFullyQualified(args[0]) || !File.Exists(args[1]))
{
    Console.Error.WriteLine("Usage: McpServerChecks <absolute-temp-dir> <path-to-LauncherVI.exe>");
    return 2;
}

string tempParent = Path.GetFullPath(args[0]);
string launcherExe = Path.GetFullPath(args[1]);
string workRoot = Path.Combine(tempParent, $"mcp-checks-{Guid.NewGuid():N}");
string dataDir = Path.Combine(workRoot, "launcher-data");
string fakeRepoDir = Path.Combine(workRoot, "ports", "test-owner_test-port", "v1.0.0", "default");
string fakeExePath = Path.Combine(fakeRepoDir, "fake-port.exe");
string fakeShaderFile = Path.Combine(dataDir, "ports", "test-owner-test-port", "v1.0.0", "home", "cache", "shaders", "sample.dxil");

Directory.CreateDirectory(dataDir);
Directory.CreateDirectory(fakeRepoDir);
Directory.CreateDirectory(Path.GetDirectoryName(fakeShaderFile)!);
File.WriteAllBytes(fakeExePath, new byte[4096]);
File.WriteAllBytes(fakeShaderFile, new byte[2048]);

// Seed an initial settings.json so update_settings creates settings.json.bak.
string initialSettingsJson = JsonSerializer.Serialize(new
{
    schema = 1,
    gameDir = string.Empty,
    deployRoot = string.Empty,
    shaderRoot = Path.Combine(workRoot, "old-shader-root"),
    build = new { sourceMode = "git", jobs = 7, autoUpdate = false },
    precompile = new
    {
        defaultsVersion = 4,
        cacheMode = "shared",
        compiled = new Dictionary<string, string> { ["test-owner/test-port"] = "v1.0.0|2026-12-20T00:00:00Z" },
        pipelineWarm = new Dictionary<string, string> { ["test-owner/test-port"] = "v1.0.0|1|2026-12-20T00:00:00Z|0|0|warm" },
    },
    ui = new { selectedRepo = "test-owner/test-port", selectedVersion = "v1.0.0", language = "" },
    installed = new Dictionary<string, object>
    {
        ["test-owner/test-port"] = new
        {
            repo = "test-owner/test-port",
            portDir = fakeRepoDir,
            exe = "fake-port.exe",
            version = "v1.0.0",
            sizeBytes = 4096,
            source = "repository"
        }
    }
}, new JsonSerializerOptions { WriteIndented = true });
File.WriteAllText(Path.Combine(dataDir, "settings.json"), initialSettingsJson, new UTF8Encoding(false));

File.WriteAllText(Path.Combine(dataDir, "ai-settings.json"), "{\"fileAccessMode\":\"fullAccess\"}");

int passed = 0;

void Check(bool condition, string message)
{
    if (!condition)
        throw new InvalidOperationException($"CHECK FAILED: {message}");
    passed++;
}

try
{
    await LocalHardwareChecks.RunAsync(Check);

    // ── 1. Protocol URI parsing & strict rejection unit tests ─────────────
    Check(LauncherProtocol.TryParseRequest("ramirinkovi://open", out var openReq) &&
          openReq.Activation == LauncherProtocolActivation.Open,
        "parse bare ramirinkovi://open");

    Check(LauncherProtocol.TryParseRequest("ramirinkovi://open/home", out var homeReq) &&
          homeReq.Activation == LauncherProtocolActivation.OpenPage &&
          homeReq.Target == "home",
        "parse ramirinkovi://open/home");

    Check(LauncherProtocol.TryParseRequest("ramirinkovi://open/settings/shaders", out var shadersReq) &&
          shadersReq.Activation == LauncherProtocolActivation.OpenPage &&
          shadersReq.Target == "settings/shaders",
        "parse ramirinkovi://open/settings/shaders");

    Check(LauncherProtocol.TryParseRequest("ramirinkovi://open/settings/precompile", out var precompileAliasReq) &&
          precompileAliasReq.Activation == LauncherProtocolActivation.OpenPage &&
          precompileAliasReq.Target == "settings/shaders",
        "alias settings/precompile normalizes to settings/shaders");

    Check(LauncherProtocol.TryParseRequest("ramirinkovi://action/download-repo?repo=owner/port&version=20261206_1&source=r2", out var dlReq) &&
          dlReq.Activation == LauncherProtocolActivation.DownloadRepo &&
          dlReq.Target == "owner/port" &&
          dlReq.Version == "20261206_1" &&
          dlReq.Source == "r2",
        "parse ramirinkovi://action/download-repo");

    Check(LauncherProtocol.TryParseRequest("ramirinkovi://action/delete-repo?repo=owner/port", out var delReq) &&
          delReq.Activation == LauncherProtocolActivation.DeleteRepo &&
          delReq.Target == "owner/port",
        "parse ramirinkovi://action/delete-repo");

    Check(LauncherProtocol.TryParseRequest("ramirinkovi://action/reload-settings", out var reloadReq) &&
          reloadReq.Activation == LauncherProtocolActivation.ReloadSettings,
        "parse ramirinkovi://action/reload-settings");

    // Round-trip BuildUri -> TryParseRequest
    foreach (var sample in new[] { homeReq, shadersReq, dlReq, delReq, reloadReq })
    {
        string built = LauncherProtocol.BuildUri(sample);
        Check(LauncherProtocol.TryParseRequest(built, out var roundTripped) && roundTripped == sample,
            $"round-trip URI {built}");
    }

    // Strict rejection of invalid pages, repoIds, traversal, shell metacharacters, extra params
    string[] invalidUris =
    [
        "ramirinkovi://open/nonexistent-page",
        "ramirinkovi://open/../etc/passwd",
        "ramirinkovi://open/settings\\..\\evil",
        "ramirinkovi://open/home?extra=1",
        "ramirinkovi://action/delete-repo?repo=../evil",
        "ramirinkovi://action/delete-repo?repo=no-slash",
        "ramirinkovi://action/delete-repo?repo=owner/port&force=true",
        "ramirinkovi://action/download-repo?repo=owner/port&source=evil-mirror",
        "ramirinkovi://action/download-repo?repo=owner/port;calc.exe",
        "ramirinkovi://action/reload-settings?foo=bar",
        "ramirinkovi://action/unknown-op?repo=owner/port",
        "http://open/home",
        "ramirinkovi://open/home\n{\"injected\":true}"
    ];
    foreach (string bad in invalidUris)
    {
        Check(!LauncherProtocol.TryParseRequest(bad, out _), $"reject invalid protocol URI: {bad}");
    }

    // ── 2. Real child-process pipe test: LauncherVI.exe --mcp ─────────────
    var psi = new ProcessStartInfo(launcherExe)
    {
        UseShellExecute = false,
        CreateNoWindow = true,
        RedirectStandardInput = true,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        StandardInputEncoding = new UTF8Encoding(false),
        StandardOutputEncoding = new UTF8Encoding(false),
        StandardErrorEncoding = new UTF8Encoding(false),
    };
    psi.ArgumentList.Add("--mcp");
    psi.Environment["LAUNCHER_VI_DATA"] = dataDir;
    psi.Environment["LAUNCHER_APPEARANCE_DIR"] = dataDir;
    psi.Environment["LAUNCHER_CONNECTION_DIR"] = dataDir;
    psi.Environment["LAUNCHER_SKIP_PROTOCOL_REG"] = "1";
    psi.Environment["LAUNCHER_MCP_NO_GUI_LAUNCH"] = "1";

    using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start LauncherVI.exe --mcp");
    var stderrTask = proc.StandardError.ReadToEndAsync();

    async Task<JsonObject> SendAsync(object payload)
    {
        string line = JsonSerializer.Serialize(payload);
        await proc.StandardInput.WriteLineAsync(line);
        await proc.StandardInput.FlushAsync();

        using var readCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        string? respLine = await proc.StandardOutput.ReadLineAsync(readCts.Token);
        Check(!string.IsNullOrWhiteSpace(respLine), $"non-empty JSON-RPC response for {line}");
        var parsed = JsonNode.Parse(respLine!) as JsonObject;
        Check(parsed is not null && parsed["jsonrpc"]?.GetValue<string>() == "2.0",
            $"valid JSON-RPC 2.0 envelope (no stdout pollution): {respLine}");
        return parsed!;
    }

    JsonObject UnwrapToolResult(JsonObject rpcResp, out bool isError)
    {
        Check(rpcResp["error"] is null, $"no JSON-RPC error: {rpcResp.ToJsonString()}");
        var result = rpcResp["result"] as JsonObject ?? throw new InvalidOperationException("Missing result");
        isError = result["isError"]?.GetValue<bool>() == true;
        var content = result["content"] as JsonArray ?? throw new InvalidOperationException("Missing content array");
        Check(content.Count == 1 && content[0]?["type"]?.GetValue<string>() == "text", "single text content block");
        string text = content[0]!["text"]!.GetValue<string>();
        return JsonNode.Parse(text) as JsonObject ?? throw new InvalidOperationException("Tool text payload is not JSON object");
    }

    // 2a. initialize (2025-03-26)
    var initResp = await SendAsync(new
    {
        jsonrpc = "2.0",
        id = 1,
        method = "initialize",
        @params = new { protocolVersion = "2025-03-26", capabilities = new { }, clientInfo = new { name = "test", version = "1.0" } }
    });
    Check(initResp["result"]?["protocolVersion"]?.GetValue<string>() == "2025-03-26", "initialize negotiates 2025-03-26");
    Check(initResp["result"]?["serverInfo"]?["name"]?.GetValue<string>() == "launcher-vi", "initialize serverInfo.name");

    // 2b. initialize (2024-11-05)
    var initLegacy = await SendAsync(new
    {
        jsonrpc = "2.0",
        id = 2,
        method = "initialize",
        @params = new { protocolVersion = "2024-11-05" }
    });
    Check(initLegacy["result"]?["protocolVersion"]?.GetValue<string>() == "2024-11-05", "initialize negotiates 2024-11-05");

    // 2c. notifications/initialized (no id -> must NOT produce stdout response)
    await proc.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new { jsonrpc = "2.0", method = "notifications/initialized" }));
    await proc.StandardInput.FlushAsync();

    // 2d. ping (verifies notification produced no stray line before id=3)
    var pingResp = await SendAsync(new { jsonrpc = "2.0", id = 3, method = "ping" });
    Check(pingResp["id"]?.GetValue<int>() == 3 && pingResp["result"] is JsonObject, "ping returns empty result with id=3");

    // 2e. tools/list -> exact 32 tools
    var listResp = await SendAsync(new { jsonrpc = "2.0", id = 4, method = "tools/list" });
    var tools = listResp["result"]?["tools"] as JsonArray;
    Check(tools is not null && tools.Count == 32, $"tools/list returns 32 tools (got {tools?.Count})");
    var writableSettings = tools!.Single(t => t?["name"]?.GetValue<string>() == "update_settings")!["inputSchema"]!["properties"]!.AsObject();
    Check(!writableSettings.ContainsKey("build"), "Retired source builds are absent from the settings schema");
    Check(!writableSettings.ContainsKey("telemetry"), "Consent is not advertised as a writable setting");

    // 2f. get_launcher_status
    var statusPayload = UnwrapToolResult(await SendAsync(new
    {
        jsonrpc = "2.0",
        id = 5,
        method = "tools/call",
        @params = new { name = "get_launcher_status", arguments = new { } }
    }), out bool statusErr);
    Check(!statusErr && statusPayload["ok"]?.GetValue<bool>() == true, "get_launcher_status ok");
    Check(string.Equals(statusPayload["directories"]?["dataDir"]?.GetValue<string>(), dataDir, StringComparison.OrdinalIgnoreCase),
        "get_launcher_status uses isolated temp dataDir");
    Check(statusPayload["installedPortsCount"]?.GetValue<int>() >= 1, "get_launcher_status sees seeded port");
    Check(statusPayload["activeRepository"]?["selectedEntryPresent"]?.GetValue<bool>() == true,
        "get_launcher_status verifies the selected executable exists");

    Check(statusPayload["hardwareSummary"]?["gpus"] is JsonArray && statusPayload["hardwareSummary"]?["cpu"] is JsonObject,
        "get_launcher_status includes GPU/CPU hardwareSummary even on collection failure");
    Check(tools!.OfType<JsonObject>().Count(t => t["name"]?.GetValue<string>() == "get_local_hardware") == 1,
        "tools/list includes get_local_hardware exactly once");
    var hardwareTimer = Stopwatch.StartNew();
    var hardwarePayload = UnwrapToolResult(await SendAsync(new
    {
        jsonrpc = "2.0", id = 50, method = "tools/call",
        @params = new { name = "get_local_hardware", arguments = new { } }
    }), out bool hardwareErr);
    Check(!hardwareErr && hardwarePayload["ok"]?.GetValue<bool>() == true, "get_local_hardware succeeds or degrades gracefully");
    Check(hardwareTimer.Elapsed < TimeSpan.FromSeconds(9), "get_local_hardware response is bounded");
    LocalHardwareChecks.CheckSchema(hardwarePayload, Check);
    Check(JsonNode.DeepEquals(statusPayload["hardwareSummary"], LocalHardwareReader.Summarize(hardwarePayload)),
        "status hardwareSummary matches cached detailed hardware");
    Check(!hardwarePayload.ToJsonString().Contains(dataDir, StringComparison.OrdinalIgnoreCase),
        "hardware payload does not include isolated launcher data path");

    var fileRead = UnwrapToolResult(await SendAsync(new
    {
        jsonrpc = "2.0", id = 51, method = "tools/call",
        @params = new { name = "file_read", arguments = new { path = fakeShaderFile } }
    }), out bool fileReadError);
    Check(!fileReadError && fileRead["text"]?.GetValue<string>() == File.ReadAllText(fakeShaderFile), "stdio can read ordinary trusted files");
    var fileOutside = UnwrapToolResult(await SendAsync(new
    {
        jsonrpc = "2.0", id = 52, method = "tools/call",
        @params = new { name = "file_read", arguments = new { path = fakeExePath } }
    }), out bool fileOutsideError);
    Check(fileOutsideError && fileOutside["error"]?.GetValue<string>() == "approval_required", "stdio fails closed for external files");
    var fileDelete = UnwrapToolResult(await SendAsync(new
    {
        jsonrpc = "2.0", id = 53, method = "tools/call",
        @params = new { name = "file_delete", arguments = new { path = fakeShaderFile } }
    }), out bool fileDeleteError);
    Check(fileDeleteError && fileDelete["error"]?.GetValue<string>() == "confirmation_required" && File.Exists(fakeShaderFile),
        "stdio does not inherit FullAccess from a stored setting");
    await proc.StandardInput.WriteLineAsync(new string('x', 512 * 1024 + 1));
    await proc.StandardInput.FlushAsync();
    var oversized = JsonNode.Parse((await proc.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(8)))!);
    Check(oversized?["error"]?["code"]?.GetValue<int>() == -32600, "stdio bounds oversized input at the transport boundary");
    var nextRequest = await SendAsync(new { jsonrpc = "2.0", id = 54, method = "ping" });
    Check(nextRequest["id"]?.GetValue<int>() == 54, "stdio continues after rejecting an oversized line");
    if (args.Length == 3 && args[2] == "--files-stdio")
    {
        proc.StandardInput.Close();
        string remaining = await proc.StandardOutput.ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(8));
        Check(remaining.Length == 0 && proc.WaitForExit(5000) && proc.ExitCode == 0, "file stdio exits cleanly on EOF");
        Console.WriteLine($"MCP stdio file checks passed ({passed} assertions including protocol and hardware prechecks).");
        return 0;
    }

    // 2g. get_all_settings
    var settingsPayload = UnwrapToolResult(await SendAsync(new
    {
        jsonrpc = "2.0",
        id = 6,
        method = "tools/call",
        @params = new { name = "get_all_settings", arguments = new { } }
    }), out bool settingsErr);
    Check(!settingsErr && settingsPayload["ok"]?.GetValue<bool>() == true, "get_all_settings ok");
    Check(!settingsPayload.ContainsKey("build"), "Legacy source build preferences stay private");
    Check(!settingsPayload.ToJsonString().Contains("accessToken", StringComparison.OrdinalIgnoreCase), "get_all_settings never leaks tokens");

    // 2h. update_settings -> verifies .bak + persistence + unsafe dir rejection
    var update = JsonSerializer.SerializeToNode(new
    {
        jsonrpc = "2.0",
        id = 7,
        method = "tools/call",
        @params = new
        {
            name = "update_settings",
            arguments = new
            {
                language = "en",
                appearance = new { theme = "Light", material = "MicaAlt" },
                connection = new { proxyUrl = "http://127.0.0.1:8888", automaticSource = false },
                directories = new { shaderRoot = Path.Combine(workRoot, "new-shader-root") },
                precompile = new { autoPruneCache = true, autoPruneMaxGb = 25, clearOnVersionChange = true, cacheMode = "perPort" }
            }
        }
    })!.AsObject();
    bool lowIntegrity = args is [_, _, "--low-integrity"];
    if (lowIntegrity)
    {
        string settingsFile = Path.Combine(dataDir, "settings.json");
        string original = File.ReadAllText(settingsFile);
        var rejectedDirectory = UnwrapToolResult(await SendAsync(update), out bool denied);
        Check(denied && rejectedDirectory["error"]?.GetValue<string>() == "unsafe_directory" &&
            rejectedDirectory["message"]?.GetValue<string>().Contains("Low Integrity", StringComparison.Ordinal) == true &&
            File.ReadAllText(settingsFile) == original, "Low integrity rejects shader relocation without writing");
        update["params"]!["arguments"]!.AsObject().Remove("directories");
        update["id"] = "allowed-settings";
    }
    var updatePayload = UnwrapToolResult(await SendAsync(update), out bool updErr);
    Check(!updErr && updatePayload["ok"]?.GetValue<bool>() == true &&
        updatePayload["persistedVerified"]?.GetValue<bool>() == true &&
        updatePayload["verifiedFiles"]?.AsArray().Count == 3 &&
        updatePayload["guiReloadVerified"]?.GetValue<bool>() == false,
        "update_settings verifies all three files without claiming the GUI reloaded");
    Check(File.Exists(Path.Combine(dataDir, "settings.json.bak")), "update_settings created settings.json.bak");
    Check(updatePayload["appearanceBackupPath"] is null && updatePayload["connectionBackupPath"] is null,
        "Overridden UI paths do not claim nonexistent backups");

    var settingsAfter = UnwrapToolResult(await SendAsync(new
    {
        jsonrpc = "2.0",
        id = 8,
        method = "tools/call",
        @params = new { name = "get_all_settings", arguments = new { } }
    }), out _);
    Check(settingsAfter["language"]?.GetValue<string>() == "en", "language persisted");
    Check(settingsAfter["appearance"]?["theme"]?.GetValue<string>() == "Light", "appearance.theme persisted");
    Check(settingsAfter["connection"]?["proxyPort"]?.GetValue<int>() == 8888, "connection.proxyPort persisted");
    Check(settingsAfter["precompile"]?["autoPruneCache"]?.GetValue<bool>() == true &&
          settingsAfter["precompile"]?["autoPruneMaxGb"]?.GetValue<int>() == 25,
        "precompile auto-prune settings persisted");
    JsonObject persistedSettings = JsonNode.Parse(File.ReadAllText(Path.Combine(dataDir, "settings.json")))!.AsObject();
    Check(persistedSettings["build"]?["sourceMode"]?.GetValue<string>() == "git" &&
          persistedSettings["build"]?["jobs"]?.GetValue<int>() == 7 &&
          persistedSettings["build"]?["autoUpdate"]?.GetValue<bool>() == false,
        "Updating other settings preserves legacy source build preferences");
    Check(settingsAfter["directories"]?["shaderRoot"]?.GetValue<string>() == Path.Combine(workRoot, lowIntegrity ? "old-shader-root" : "new-shader-root") &&
          settingsAfter["precompile"]?["cacheMode"]?.GetValue<string>() == "perPort" &&
          persistedSettings["precompile"]?["compiled"]?.AsObject().Count == 0 &&
          persistedSettings["precompile"]?["pipelineWarm"]?.AsObject().Count == 0,
        "MCP shader path and cache mode changes clear completion state for the previous cache");

    string beforeRejectedChanges = File.ReadAllText(Path.Combine(dataDir, "settings.json"));
    foreach (string key in new[] { "enableSettingsRail", "pinnedSettingsPages" })
    {
        Check(!settingsAfter["appearance"]!.AsObject().ContainsKey(key), "Retired appearance field hidden: " + key);
        var appearance = new JsonObject { [key] = key == "enableSettingsRail" ? JsonValue.Create(true) : new JsonArray("general") };
        var rejected = UnwrapToolResult(await SendAsync(new
        {
            jsonrpc = "2.0", id = "retired-" + key, method = "tools/call",
            @params = new { name = "update_settings", arguments = new { language = "ja", appearance } }
        }), out bool error);
        Check(error && rejected["error"]?.GetValue<string>() == "unsupported_setting" &&
            File.ReadAllText(Path.Combine(dataDir, "settings.json")) == beforeRejectedChanges,
            "Retired field rejects the whole settings update: " + key);
    }
    var deniedBuild = UnwrapToolResult(await SendAsync(new
    {
        jsonrpc = "2.0", id = 74, method = "tools/call",
        @params = new { name = "update_settings", arguments = new { language = "ja", build = new { autoUpdate = true } } }
    }), out bool deniedBuildError);
    Check(deniedBuildError && deniedBuild["error"]?.GetValue<string>() == "unsupported_build_settings"
        && File.ReadAllText(Path.Combine(dataDir, "settings.json")) == beforeRejectedChanges,
        "A retired source build option rejects the entire update");

    var deniedConsent = UnwrapToolResult(await SendAsync(new
    {
        jsonrpc = "2.0", id = 55, method = "tools/call",
        @params = new { name = "update_settings", arguments = new { language = "ja", telemetry = new { consentState = "accepted" } } }
    }), out bool deniedConsentError);
    Check(deniedConsentError && deniedConsent["error"]?.GetValue<string>() == "user_consent_required"
        && File.ReadAllText(Path.Combine(dataDir, "settings.json")) == beforeRejectedChanges,
        "Mixed setting updates cannot change consent or persist a partial update");

    var invalidBatch = UnwrapToolResult(await SendAsync(new
    {
        jsonrpc = "2.0", id = 56, method = "tools/call",
        @params = new { name = "update_repo_config", arguments = new { repoId = "test-owner/other", selectRepository = true, launchParams = new { fps = 10 } } }
    }), out bool invalidBatchError);
    Check(invalidBatchError && invalidBatch["error"]?.GetValue<string>() == "invalid_fps"
        && File.ReadAllText(Path.Combine(dataDir, "settings.json")) == beforeRejectedChanges,
        "Invalid launch parameters do not persist the earlier repository change");

    // Unsafe directory guard
    var unsafeDirPayload = UnwrapToolResult(await SendAsync(new
    {
        jsonrpc = "2.0",
        id = 9,
        method = "tools/call",
        @params = new
        {
            name = "update_settings",
            arguments = new { directories = new { deployRoot = @"C:\Windows\System32\evil" } }
        }
    }), out bool unsafeDirErr);
    Check(unsafeDirErr && unsafeDirPayload["error"]?.GetValue<string>() == "unsafe_directory", "unsafe system dir rejected");

    // 2i. update_repo_config
    var repoCfgPayload = UnwrapToolResult(await SendAsync(new
    {
        jsonrpc = "2.0",
        id = 10,
        method = "tools/call",
        @params = new
        {
            name = "update_repo_config",
            arguments = new
            {
                repoId = "test-owner/test-port",
                selectRepository = true,
                useRepoOverride = true,
                launchParams = new { res = "4k", dlss = "balanced", framegen = 2, fps = 120, extraArgs = new[] { "--mcp-test" } }
            }
        }
    }), out bool repoCfgErr);
    Check(!repoCfgErr && repoCfgPayload["persistedVerified"]?.GetValue<bool>() == true &&
          repoCfgPayload["effectiveParams"]?["res"]?.GetValue<string>() == "4k" &&
          repoCfgPayload["effectiveParams"]?["fps"]?.GetValue<int>() == 120,
        "update_repo_config persists launchParams");
    var wrongRepo = UnwrapToolResult(await SendAsync(new
    {
        jsonrpc = "2.0", id = 71, method = "tools/call",
        @params = new { name = "update_repo_config", arguments = new { repoId = "test-owner/other", selectedVersion = "wrong" } }
    }), out bool wrongRepoErr);
    Check(wrongRepoErr && wrongRepo["error"]?.GetValue<string>() == "inactive_repository",
        "An inactive repository cannot silently change the selected repository's version");

    // Invalid launchParam rejected
    var badRepoCfg = UnwrapToolResult(await SendAsync(new
    {
        jsonrpc = "2.0",
        id = 11,
        method = "tools/call",
        @params = new
        {
            name = "update_repo_config",
            arguments = new { launchParams = new { res = "999p-invalid" } }
        }
    }), out bool badRepoCfgErr);
    Check(badRepoCfgErr && badRepoCfg["error"]?.GetValue<string>() == "invalid_res", "invalid res rejected");

    // 2j. manage_shader_cache inspect & dryRun
    var shaderInspect = UnwrapToolResult(await SendAsync(new
    {
        jsonrpc = "2.0",
        id = 12,
        method = "tools/call",
        @params = new { name = "manage_shader_cache", arguments = new { action = "inspect" } }
    }), out bool shaderInspectErr);
    Check(!shaderInspectErr && shaderInspect["totalBytes"]?.GetValue<long>() >= 2048, "manage_shader_cache inspect finds seeded shader");

    var shaderDryRun = UnwrapToolResult(await SendAsync(new
    {
        jsonrpc = "2.0",
        id = 13,
        method = "tools/call",
        @params = new { name = "manage_shader_cache", arguments = new { action = "clear_repo", repoId = "test-owner/test-port" } }
    }), out bool shaderDryErr);
    Check(!shaderDryErr && shaderDryRun["dryRun"]?.GetValue<bool>() == true && File.Exists(fakeShaderFile),
        "manage_shader_cache defaults to dryRun=true and does not delete file");

    using (File.Open(fakeShaderFile, FileMode.Open, FileAccess.Read, FileShare.Read))
    {
        var partial = UnwrapToolResult(await SendAsync(new
        {
            jsonrpc = "2.0", id = 72, method = "tools/call",
            @params = new { name = "manage_shader_cache", arguments = new { action = "clear_all", dryRun = false } }
        }), out bool partialError);
        Check(partialError && partial["error"]?.GetValue<string>() == "cleanup_incomplete" &&
            partial["details"]?["failedRoots"]?.GetValue<int>() >= 1 && File.Exists(fakeShaderFile),
            "A locked cache file produces partial cleanup counts instead of false success");
    }

    // 2k. delete_repository: ZERO direct deletion + strict validation
    var delMissing = UnwrapToolResult(await SendAsync(new
    {
        jsonrpc = "2.0",
        id = 14,
        method = "tools/call",
        @params = new { name = "delete_repository", arguments = new { repoId = "missing/repo" } }
    }), out bool delMissingErr);
    Check(delMissingErr && delMissing["error"]?.GetValue<string>() == "repo_not_installed", "delete_repository rejects uninstalled repo");

    var delInstalled = UnwrapToolResult(await SendAsync(new
    {
        jsonrpc = "2.0",
        id = 15,
        method = "tools/call",
        @params = new { name = "delete_repository", arguments = new { repoId = "test-owner/test-port" } }
    }), out bool delInstalledErr);
    Check(delInstalledErr &&
          delInstalled["error"]?.GetValue<string>() == "ui_dispatch_failed" &&
          delInstalled["details"]?["estimatedBytes"]?.GetValue<long>() >= 4096 &&
          delInstalled["details"]?["deletionVerified"]?.GetValue<bool>() == false &&
          Directory.Exists(fakeRepoDir) &&
          File.Exists(fakeExePath),
        "Suppressed confirmation does not claim an open dialog and NEVER deletes files directly");

    // 2l. open_launcher_page allowlist & traversal rejection
    var pageOk = UnwrapToolResult(await SendAsync(new
    {
        jsonrpc = "2.0",
        id = 16,
        method = "tools/call",
        @params = new { name = "open_launcher_page", arguments = new { page = "settings/shaders" } }
    }), out bool pageOkErr);
    Check(pageOkErr && pageOk["error"]?.GetValue<string>() == "ui_dispatch_failed" &&
        pageOk["details"]?["uri"]?.GetValue<string>() == "ramirinkovi://open/settings/shaders" &&
        pageOk["details"]?["dispatched"]?.GetValue<bool>() == false,
        "Allowlisted navigation reports suppressed dispatch without claiming the page opened");
    var download = UnwrapToolResult(await SendAsync(new
    {
        jsonrpc = "2.0", id = 73, method = "tools/call",
        @params = new { name = "download_repository", arguments = new { repoId = "test-owner/other" } }
    }), out bool downloadError);
    Check(downloadError && download["error"]?.GetValue<string>() == "ui_dispatch_failed" &&
        download["details"]?["installationVerified"]?.GetValue<bool>() == false,
        "Suppressed download requests never claim an installation");

    var pageBad = UnwrapToolResult(await SendAsync(new
    {
        jsonrpc = "2.0",
        id = 17,
        method = "tools/call",
        @params = new { name = "open_launcher_page", arguments = new { page = "../secret" } }
    }), out bool pageBadErr);
    Check(pageBadErr && pageBad["error"]?.GetValue<string>() == "invalid_page", "open_launcher_page rejects traversal");

    // 2m. JSON-RPC error codes (-32601, -32602, -32700)
    var unknownMethod = await SendAsync(new { jsonrpc = "2.0", id = 18, method = "nonexistent/method" });
    Check(unknownMethod["error"]?["code"]?.GetValue<int>() == -32601, "unknown method returns -32601");

    var unknownTool = await SendAsync(new
    {
        jsonrpc = "2.0",
        id = 19,
        method = "tools/call",
        @params = new { name = "no_such_tool", arguments = new { } }
    });
    Check(unknownTool["error"]?["code"]?.GetValue<int>() == -32602, "unknown tool returns -32602");

    await proc.StandardInput.WriteLineAsync("{not-valid-json");
    await proc.StandardInput.FlushAsync();
    string? parseErrLine = await proc.StandardOutput.ReadLineAsync();
    var parseErrObj = JsonNode.Parse(parseErrLine!) as JsonObject;
    Check(parseErrObj?["error"]?["code"]?.GetValue<int>() == -32700, "malformed JSON returns -32700");

    var switched = UnwrapToolResult(await SendAsync(new
    {
        jsonrpc = "2.0", id = 57, method = "tools/call",
        @params = new { name = "update_repo_config", arguments = new { repoId = "test-owner/next", selectRepository = true } }
    }), out bool switchError);
    var selected = JsonNode.Parse(File.ReadAllText(Path.Combine(dataDir, "settings.json")))!["ui"]!;
    Check(!switchError && switched["activeRepoId"]?.GetValue<string>() == "test-owner/next" &&
        selected["selectedVersion"]?.GetValue<string>() == "", "Switching repositories drops the previous repository's version");

    // Keep this client connected while the user switches to read-only.
    File.WriteAllText(Path.Combine(dataDir, "ai-settings.json"), """{"fileAccessMode":"readOnly"}""");
    var limited = await SendAsync(new { jsonrpc = "2.0", id = 58, method = "tools/list" });
    var names = limited["result"]!["tools"]!.AsArray().Select(t => t!["name"]!.GetValue<string>()).ToHashSet();
    Check(names.Contains("file_read") && names.Contains("manage_shader_cache") && !names.Contains("update_settings")
        && names.Contains("scan_saves_directory") && !names.Contains("import_saves_from_directory")
        && !names.Contains("backup_saves") && !names.Contains("file_write"), "stdio refreshes its read-only catalog");
    string beforeReadOnly = File.ReadAllText(Path.Combine(dataDir, "settings.json"));
    int requestId = 59;
    foreach (var attempt in new (string name, object arguments)[]
    {
        ("update_settings", new { language = "ja" }),
        ("update_repo_config", new { selectedVersion = "v2" }),
        ("manage_shader_cache", new { action = "clear_all", dryRun = false }),
        ("backup_saves", new { }),
        ("import_saves_from_directory", new { sourceRoot = dataDir, slotIds = new[] { "SARC1~0123456789abcdef" } }),
        ("file_delete", new { path = fakeShaderFile }),
    })
    {
        var refused = UnwrapToolResult(await SendAsync(new
        {
            jsonrpc = "2.0", id = requestId++, method = "tools/call", @params = new { attempt.name, attempt.arguments }
        }), out bool refusedError);
        Check(refusedError && refused["error"]?.GetValue<string>() == "read_only", $"Read-only stdio refuses {attempt.name}");
    }
    Check(File.Exists(fakeShaderFile) && beforeReadOnly == File.ReadAllText(Path.Combine(dataDir, "settings.json")),
        "Read-only attempts preserve settings and cache files");

    // 2n. Clean shutdown on stdin EOF & verify ZERO extra stdout lines
    proc.StandardInput.Close();
    string? trailingStdout = await proc.StandardOutput.ReadToEndAsync();
    Check(string.IsNullOrEmpty(trailingStdout), $"zero trailing stdout pollution (got: '{trailingStdout}')");

    bool exited = proc.WaitForExit(5000);
    Check(exited && proc.ExitCode == 0, $"LauncherVI.exe --mcp exited cleanly with code 0 (exited={exited}, code={(exited ? proc.ExitCode : -1)})");
    _ = await stderrTask;

    Console.WriteLine($"ALL {passed} MCP SERVER CHECKS PASSED.");
    return 0;
}
finally
{
    try
    {
        if (Directory.Exists(workRoot))
            Directory.Delete(workRoot, recursive: true);
    }
    catch
    {
    }
}

// The probe only uses the pinned policy. Loading real launcher settings is forbidden here.
namespace LauncherVI.Engine
{
    internal static class LauncherPaths
    {
        internal static string DefaultDataDir => throw new InvalidOperationException("Unexpected settings access");
        internal static string DataDir => throw new InvalidOperationException("Unexpected personal history access");
        internal static void WriteAllTextAtomic(string path, string text) => throw new InvalidOperationException("Unexpected write");
    }
    internal static class LauncherScan { internal const string GameExeName = LauncherGameAssets.ScarlettExecutable; }
}
